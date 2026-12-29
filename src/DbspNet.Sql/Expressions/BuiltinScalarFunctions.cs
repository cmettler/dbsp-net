// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DbspNet.Core.Collections;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// Implementation library for the non-temporal builtin scalar functions:
/// per-function resolve (type inference) + structural <see cref="Expression"/>
/// construction. Dispatch lives in <see cref="ScalarFunctionRegistry"/> — each
/// registry entry in <c>ScalarFunctionLibrary</c> delegates to the
/// <c>ResolveXxx</c> / <c>BuildXxx</c> helpers here, so resolve and build for a
/// function stay co-located and can't drift. Runtime helpers invoked from the
/// generated expression trees are in <see cref="SqlBuiltinRuntime"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>NULL handling.</b> Most functions propagate NULL (any NULL arg ⇒
/// NULL result). Variadic <c>CONCAT</c>, <c>GREATEST</c>, and <c>LEAST</c>
/// follow PostgreSQL: NULL args are skipped. <c>NULLIF(x, y)</c> returns
/// <c>NULL</c> when the two operands are equal and <c>x</c> otherwise (with
/// its own NULL-handling rules; see the case below).
/// </para>
/// </remarks>
internal static class BuiltinScalarFunctions
{
    internal static readonly ConstantExpression NullObject = Expression.Constant(null, typeof(object));

    /// <summary>Compile a function call's arguments against the enclosing row.</summary>
    internal static Expression[] CompileArgs(
        ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg)
    {
        var compiled = new Expression[fn.Arguments.Count];
        for (var i = 0; i < fn.Arguments.Count; i++)
        {
            compiled[i] = buildArg(fn.Arguments[i]);
        }

        return compiled;
    }

    // ---- Per-function resolve (one internal method per builtin; the registry
    // entry for each name in ScalarFunctionLibrary delegates here, so the
    // single source of truth for "which functions exist" is the registry). ----

    internal static ResolvedFunctionCall ResolveUpperLower(string name, IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity(name, args, 1);
        RequireString(name, args[0]);
        return new ResolvedFunctionCall(name, args, args[0].Type);
    }

    internal static ResolvedFunctionCall ResolveLength(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("length", args, 1);
        RequireString("length", args[0]);
        return new ResolvedFunctionCall("length", args, DuckDbBigint(args[0].Type.Nullable));
    }

    internal static ResolvedFunctionCall ResolveConcat(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count < 1)
        {
            throw new ResolveException("CONCAT requires at least one argument");
        }

        foreach (var a in args)
        {
            RequireString("concat", a);
        }

        // PG semantics: CONCAT never returns NULL. NULL args are skipped.
        return new ResolvedFunctionCall("concat", args, new SqlVarcharType(null, Nullable: false));
    }

    internal static ResolvedFunctionCall ResolveConcatWs(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count < 2)
        {
            throw new ResolveException("CONCAT_WS requires a separator and at least one value argument");
        }

        foreach (var a in args)
        {
            RequireString("concat_ws", a);
        }

        // PG semantics: NULL value args are skipped; a NULL separator yields
        // NULL, so the result is nullable exactly when the separator is.
        return new ResolvedFunctionCall("concat_ws", args, new SqlVarcharType(null, args[0].Type.Nullable));
    }

    internal static ResolvedFunctionCall ResolveMd5(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("md5", args, 1);
        RequireString("md5", args[0]);
        // 32-char lowercase hex; NULL propagates.
        return new ResolvedFunctionCall("md5", args, new SqlVarcharType(null, args[0].Type.Nullable));
    }

    internal static ResolvedFunctionCall ResolveConcatStrict(IReadOnlyList<ResolvedExpression> args)
    {
        // The `||` operator: unlike CONCAT it PROPAGATES NULL (any NULL operand
        // → NULL result), per the SQL standard.
        if (args.Count < 2)
        {
            throw new ResolveException("|| requires at least two operands");
        }

        foreach (var a in args)
        {
            RequireString("||", a);
        }

        var concatNullable = false;
        foreach (var a in args)
        {
            concatNullable |= a.Type.Nullable;
        }

        return new ResolvedFunctionCall("||", args, new SqlVarcharType(null, concatNullable));
    }

    /// <summary>
    /// <c>value {LIKE|ILIKE|SIMILAR TO} pattern [ESCAPE esc]</c> — all operands
    /// are VARCHAR; the result is BOOLEAN, NULL iff any operand is NULL (each
    /// arg is a NULL-propagating operand, so the predicate is NULL when any of
    /// value / pattern / escape is NULL).
    /// </summary>
    internal static ResolvedFunctionCall ResolveLike(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count is not (2 or 3))
        {
            throw new ResolveException($"{LikeDisplayName(name)} takes 2 or 3 arguments");
        }

        foreach (var a in args)
        {
            RequireString(name, a);
        }

        var nullable = false;
        foreach (var a in args)
        {
            nullable |= a.Type.Nullable;
        }

        return new ResolvedFunctionCall(name, args, new SqlBooleanType(nullable));
    }

    private static string LikeDisplayName(string name) =>
        name == "similar_to" ? "SIMILAR TO" : name.ToUpperInvariant();

    /// <summary>
    /// <c>REGEXP_LIKE(value, pattern [, flags])</c> — POSIX-regex containment
    /// test (not anchored, unlike LIKE). Result is BOOLEAN, NULL iff any
    /// operand is NULL.
    /// </summary>
    internal static ResolvedFunctionCall ResolveRegexpLike(IReadOnlyList<ResolvedExpression> args)
    {
        RequireRegexpArgs("regexp_like", args, min: 2, max: 3);
        return new ResolvedFunctionCall("regexp_like", args, new SqlBooleanType(AnyNullable(args)));
    }

    /// <summary>
    /// <c>REGEXP_REPLACE(value, pattern, replacement [, flags])</c>. Result is VARCHAR, NULL iff
    /// any operand is NULL. The three-argument form depends on the <see cref="SqlDialect"/>:
    /// <see cref="SqlDialect.Default"/> replaces the first match, as PostgreSQL and DuckDB do,
    /// with <c>\1</c>-style references in the replacement; <see cref="SqlDialect.Feldera"/>
    /// replaces every match, with Rust's <c>$1</c>-style references, as Feldera's
    /// <c>regexp_replace3___</c> does (see <see cref="SqlBuiltinRuntime.RegexpReplaceFeldera"/>).
    /// The decision is stamped on the call (<see cref="ResolvedFunctionCall.Dialect"/>). The
    /// four-argument form is PostgreSQL's in both: first match, all with the <c>g</c> flag.
    /// </summary>
    internal static ResolvedFunctionCall ResolveRegexpReplace(IReadOnlyList<ResolvedExpression> args)
    {
        RequireRegexpArgs("regexp_replace", args, min: 3, max: 4);
        return new ResolvedFunctionCall("regexp_replace", args, new SqlVarcharType(null, AnyNullable(args)))
        {
            Dialect = args.Count == 3 && SqlDialectMode.IsFeldera ? SqlDialect.Feldera : SqlDialect.Default,
        };
    }

    /// <summary>
    /// <c>REGEXP_SUBSTR(value, pattern [, flags])</c> — the first matching
    /// substring, or NULL when there is no match. Always nullable.
    /// </summary>
    internal static ResolvedFunctionCall ResolveRegexpSubstr(IReadOnlyList<ResolvedExpression> args)
    {
        RequireRegexpArgs("regexp_substr", args, min: 2, max: 3);
        return new ResolvedFunctionCall("regexp_substr", args, new SqlVarcharType(null, Nullable: true));
    }

    private static void RequireRegexpArgs(string name, IReadOnlyList<ResolvedExpression> args, int min, int max)
    {
        if (args.Count < min || args.Count > max)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes {min} to {max} arguments");
        }

        foreach (var a in args)
        {
            RequireString(name, a);
        }
    }

    internal static ResolvedFunctionCall ResolveAbs(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("abs", args, 1);
        RequireNumeric("abs", args[0]);
        return new ResolvedFunctionCall("abs", args, args[0].Type);
    }

    internal static ResolvedFunctionCall ResolveFloorCeil(string name, IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity(name, args, 1);
        RequireNumeric(name, args[0]);
        if (SqlDialectMode.IsDuckDb)
        {
            // DuckDB's types: a DECIMAL(w, s)'s is a DECIMAL(w, 0); an integer, which DuckDB has no FLOOR or CEIL
            // of, is cast to a DOUBLE.
            switch (args[0].Type)
            {
                case SqlDecimalType d:
                    return new ResolvedFunctionCall(name, args, new SqlDecimalType(d.Precision, 0, d.Nullable));
                case SqlIntegerType or SqlBigintType or SqlHugeintType:
                    var dbl = new SqlDoubleType(args[0].Type.Nullable);
                    return new ResolvedFunctionCall(name, [MaybeCast(args[0], dbl)], dbl);
            }
        }

        return new ResolvedFunctionCall(name, args, args[0].Type);
    }

    internal static ResolvedFunctionCall ResolvePower(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("power", args, 2);
        RequireNumeric("power", args[0]);
        RequireNumeric("power", args[1]);

        return new ResolvedFunctionCall(
            "power", [DecimalAsDouble(args[0]), DecimalAsDouble(args[1])], new SqlDoubleType(args[0].Type.Nullable || args[1].Type.Nullable));
    }

    internal static ResolvedFunctionCall ResolveSqrt(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("sqrt", args, 1);
        RequireNumeric("sqrt", args[0]);
        return new ResolvedFunctionCall("sqrt", [DecimalAsDouble(args[0])], new SqlDoubleType(args[0].Type.Nullable));
    }

    /// <summary>
    /// A DECIMAL or HUGEINT argument of a function computed in DOUBLE (POWER, SQRT), cast to DOUBLE here, as
    /// LN, EXP and LOG cast theirs: the builders convert the argument's CLR value, and a DECIMAL's
    /// value is its mantissa and scale, which no conversion of the mantissa alone reads; a HUGEINT's cast is the
    /// nearest DOUBLE. The other numeric types the builders convert themselves, so their plans are unchanged.
    /// </summary>
    internal static ResolvedExpression DecimalAsDouble(ResolvedExpression e) =>
        e.Type is SqlDecimalType or SqlHugeintType ? new ResolvedCast(e, new SqlDoubleType(e.Type.Nullable)) : e;

    internal static ResolvedFunctionCall ResolveReplace(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("replace", args, 3);
        RequireString("replace", args[0]);
        RequireString("replace", args[1]);
        RequireString("replace", args[2]);
        return new ResolvedFunctionCall("replace", args, new SqlVarcharType(null, AnyNullable(args)));
    }

    internal static ResolvedFunctionCall ResolveSplitIndex(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("split_index", args, 3);
        RequireString("split_index", args[0]);
        RequireString("split_index", args[1]);
        RequireInteger("split_index", args[2]);

        // An out-of-range (or negative) index yields NULL even for non-NULL
        // inputs, so the result is always nullable (Flink/Feldera semantics).
        return new ResolvedFunctionCall("split_index", args, new SqlVarcharType(null, Nullable: true));
    }

    internal static ResolvedFunctionCall ResolveSplitPart(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("split_part", args, 3);
        RequireString("split_part", args[0]);
        RequireString("split_part", args[1]);
        RequireInteger("split_part", args[2]);

        // An out-of-range field yields the empty string (PostgreSQL), so the
        // result is NULL only when an argument is NULL.
        return new ResolvedFunctionCall("split_part", args, new SqlVarcharType(null, AnyNullable(args)));
    }

    internal static ResolvedFunctionCall ResolvePosition(string name, IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity(name, args, 2);
        RequireString(name, args[0]);
        RequireString(name, args[1]);
        return new ResolvedFunctionCall(name, args, DuckDbBigint(AnyNullable(args)));
    }

    /// <summary>The type of a string's length or position: an INTEGER, but DuckDB's BIGINT under its dialect
    /// (<see cref="SqlDialect.DuckDb"/>). The builders widen the count to it (<see cref="WidenCount"/>).</summary>
    internal static SqlType DuckDbBigint(bool nullable) =>
        SqlDialectMode.IsDuckDb ? new SqlBigintType(nullable) : new SqlIntegerType(nullable);

    /// <summary>An unboxed INTEGER count, widened to a long where the call is typed BIGINT (<see cref="DuckDbBigint"/>).</summary>
    internal static Expression WidenCount(Expression count, SqlType type) =>
        type is SqlBigintType ? Expression.Convert(count, typeof(long)) : count;

    // ---- Build wrappers for the arms that were inline in the old dispatch ----

    internal static Expression BuildReplace(Expression[] c) =>
        Expression.Call(ReplaceRuntime, c[0], c[1], c[2]);

    internal static Expression BuildSplitIndex(Expression[] c) =>
        Expression.Call(SplitIndexRuntime, c[0], c[1], c[2]);

    internal static Expression BuildSplitPart(Expression[] c) =>
        Expression.Call(SplitPartRuntime, c[0], c[1], c[2]);

    // POSITION(sub IN str) → (needle=sub, haystack=str); STRPOS(str, sub) is the
    // same with the arguments swapped.
    internal static Expression BuildPosition(Expression[] c, bool swapped, SqlType type)
    {
        var call = swapped
            ? Expression.Call(PositionRuntime, c[1], c[0])
            : Expression.Call(PositionRuntime, c[0], c[1]);
        return type is SqlBigintType ? Expression.Call(typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.WidenBoxedInt))!, call) : call;
    }

    internal static readonly MethodInfo RegexMatchRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RegexMatch))!;
    internal static readonly MethodInfo LiteralLikeRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.LiteralLike))!;
    internal static readonly MethodInfo PatternMatchRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.PatternMatch))!;
    internal static readonly MethodInfo PatternMatchEscRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.PatternMatchEsc))!;

    /// <summary>
    /// Lower a LIKE / ILIKE / SIMILAR TO predicate. The common case — a
    /// constant pattern with a constant (or absent) escape — compiles the
    /// regex once at build time and bakes it in; otherwise the pattern is
    /// translated and matched per row through a cached runtime helper.
    /// </summary>
    internal static Expression BuildLike(
        ResolvedFunctionCall fn, Expression[] c, bool caseInsensitive, bool similar)
    {
        var escapeArg = fn.Arguments.Count == 3 ? fn.Arguments[2] : null;

        // Fast path: constant pattern + constant/absent escape → precompile.
        if (fn.Arguments[1] is ResolvedLiteral { Value: Utf8String patLit }
            && TryConstEscape(escapeArg, out var escChar))
        {
            var pattern = patLit.ToStringDecoded();
            var regex = SqlPatternMatch.Compile(pattern, escChar, caseInsensitive, similar);
            if (!caseInsensitive && !similar && SqlPatternMatch.LiteralLike(pattern, escChar, regex) is { } literal)
            {
                // Literals and '%' only: matched on the UTF-8 bytes (SqlPatternMatch.LiteralLikePattern).
                return NullPropagatingUnary(c[0], typeof(Utf8String),
                    s => Expression.Call(LiteralLikeRuntime, Expression.Constant(literal), s));
            }

            return NullPropagatingUnary(c[0], typeof(Utf8String),
                s => Expression.Call(RegexMatchRuntime, Expression.Constant(regex), s));
        }

        // General path: NULL-propagating runtime translate-and-match.
        var ci = Expression.Constant(caseInsensitive);
        var sim = Expression.Constant(similar);
        return escapeArg is null
            ? Expression.Call(PatternMatchRuntime, c[0], c[1], ci, sim)
            : Expression.Call(PatternMatchEscRuntime, c[0], c[1], c[2], ci, sim);
    }

    // The escape clause defaults to backslash (PostgreSQL-aligned); a literal
    // empty escape string disables escaping. Only a single-BMP-char literal (or
    // empty) can be folded at build time — anything else (non-literal, multi
    // char, surrogate pair) falls to the runtime path, which validates it.
    private static bool TryConstEscape(ResolvedExpression? escapeArg, out char? escChar)
    {
        if (escapeArg is null)
        {
            escChar = SqlPatternMatch.DefaultEscape;
            return true;
        }

        if (escapeArg is ResolvedLiteral { Value: Utf8String escLit })
        {
            var s = escLit.ToStringDecoded();
            switch (s.Length)
            {
                case 0: escChar = null; return true;   // ESCAPE '' disables it
                case 1: escChar = s[0]; return true;
            }
        }

        escChar = null;
        return false;
    }

    internal static readonly MethodInfo RegexpLikeRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RegexpLike))!;
    internal static readonly MethodInfo RegexpLikeFlagsRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RegexpLikeFlags))!;
    internal static readonly MethodInfo RegexpReplaceRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RegexpReplace))!;
    internal static readonly MethodInfo RegexpReplaceFlagsRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RegexpReplaceFlags))!;
    internal static readonly MethodInfo RegexpReplaceFelderaRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RegexpReplaceFeldera))!;
    internal static readonly MethodInfo RegexpSubstrRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RegexpSubstr))!;
    internal static readonly MethodInfo RegexpSubstrFlagsRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RegexpSubstrFlags))!;

    /// <summary>
    /// <c>REGEXP_LIKE</c>: a constant pattern (+ constant/absent flags) is
    /// compiled once at build time and baked in; otherwise the pattern is
    /// compiled (and cached) at runtime. NULL-propagating in every operand.
    /// </summary>
    internal static Expression BuildRegexpLike(ResolvedFunctionCall fn, Expression[] c)
    {
        var flagsArg = fn.Arguments.Count == 3 ? fn.Arguments[2] : null;
        if (TryConstRegex(fn.Arguments[1], flagsArg, out var regex, out _))
        {
            return NullPropagatingUnary(c[0], typeof(Utf8String),
                s => Expression.Call(RegexMatchRuntime, Expression.Constant(regex), s));
        }

        return flagsArg is null
            ? Expression.Call(RegexpLikeRuntime, c[0], c[1])
            : Expression.Call(RegexpLikeFlagsRuntime, c[0], c[1], c[2]);
    }

    // REGEXP_REPLACE / REGEXP_SUBSTR are projection functions (less hot than a
    // WHERE predicate) and the replacement may itself be non-constant, so they
    // take the runtime path unconditionally — the per-pattern Regex cache means
    // a constant pattern is still compiled only once.
    internal static Expression BuildRegexpReplace(ResolvedFunctionCall fn, Expression[] c) =>
        fn.Arguments.Count == 4
            ? Expression.Call(RegexpReplaceFlagsRuntime, c[0], c[1], c[2], c[3])
            : fn.Dialect == SqlDialect.Feldera
                ? Expression.Call(RegexpReplaceFelderaRuntime, c[0], c[1], c[2])
                : Expression.Call(RegexpReplaceRuntime, c[0], c[1], c[2]);

    internal static Expression BuildRegexpSubstr(ResolvedFunctionCall fn, Expression[] c) =>
        fn.Arguments.Count == 3
            ? Expression.Call(RegexpSubstrFlagsRuntime, c[0], c[1], c[2])
            : Expression.Call(RegexpSubstrRuntime, c[0], c[1]);

    // Build-time regex fold for REGEXP_LIKE: succeeds only when the pattern and
    // (if present) the flags are non-NULL string literals. A non-literal or
    // NULL flags/pattern falls to the runtime path, which NULL-propagates.
    private static bool TryConstRegex(
        ResolvedExpression patternArg, ResolvedExpression? flagsArg, out Regex? regex, out bool global)
    {
        regex = null;
        global = false;
        if (patternArg is not ResolvedLiteral { Value: Utf8String pat })
        {
            return false;
        }

        string? flags = null;
        if (flagsArg is not null)
        {
            if (flagsArg is ResolvedLiteral { Value: Utf8String f })
            {
                flags = f.ToStringDecoded();
            }
            else
            {
                return false;
            }
        }

        regex = SqlPatternMatch.CompileRegex(pat.ToStringDecoded(), SqlPatternMatch.ParseFlags(flags, out global));
        return true;
    }

    internal static Expression BuildSign(Expression arg, SqlType argType, SqlType type) =>
        NullPropagatingUnary(arg, ClrOf(argType), v => SignOf(v, argType, type));

    /// <summary>
    /// <c>SIGN</c> over an unboxed value, in the argument's own type (both compilers):
    /// <see cref="SqlCasts.Sign(double)"/> and its overloads, or
    /// <see cref="DecimalRuntime.Sign"/> with the precision and scale baked in.
    /// </summary>
    internal static Expression SignOf(Expression v, SqlType argType, SqlType type)
    {
        // DuckDB's (an INTEGER result of another argument type): SqlCasts.DuckDbSign.
        if (type is SqlIntegerType && argType is not SqlIntegerType)
        {
            return Expression.Call(
                typeof(SqlCasts).GetMethod(nameof(SqlCasts.DuckDbSign), [v.Type])
                    ?? throw new InvalidOperationException($"no SqlCasts.DuckDbSign({v.Type.Name}) overload"),
                v);
        }

        if (argType is SqlDecimalType d)
        {
            return Expression.Call(
                typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.Sign))!,
                v, Expression.Constant((byte)d.Precision), Expression.Constant((byte)d.Scale));
        }

        var method = typeof(SqlCasts).GetMethod(nameof(SqlCasts.Sign), new[] { v.Type })
            ?? throw new InvalidOperationException($"no SqlCasts.Sign({v.Type.Name}) overload");
        return Expression.Call(method, v);
    }

    internal static Expression BuildLnExp(Expression arg, bool exp) =>
        NullPropagatingUnary(arg, typeof(double), v => Expression.Call(exp ? MathExp : MathLog, v));

    // ---------------- Resolver helpers ----------------

    internal static void RequireArity(string name, IReadOnlyList<ResolvedExpression> args, int expected)
    {
        if (args.Count != expected)
        {
            throw new ResolveException(
                $"{name.ToUpperInvariant()} takes exactly {expected} argument{(expected == 1 ? "" : "s")}");
        }
    }

    internal static void RequireString(string name, ResolvedExpression arg)
    {
        if (arg.Type is not SqlVarcharType)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} requires a VARCHAR argument");
        }
    }

    internal static void RequireNumeric(string name, ResolvedExpression arg)
    {
        if (!TypeInference.IsNumeric(arg.Type))
        {
            throw new ResolveException($"{name.ToUpperInvariant()} requires a numeric argument");
        }
    }

    internal static ResolvedFunctionCall ResolveCoalesce(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count < 1)
        {
            throw new ResolveException("COALESCE requires at least one argument");
        }

        var common = args[0].Type;
        for (var i = 1; i < args.Count; i++)
        {
            common = TypeInference.CommonComparableType(common, args[i].Type);
        }

        // COALESCE is NOT NULL iff any argument is NOT NULL.
        var resultNullable = true;
        foreach (var a in args)
        {
            if (!a.Type.Nullable)
            {
                resultNullable = false;
                break;
            }
        }

        common = common.WithNullable(resultNullable);
        var cast = new List<ResolvedExpression>(args.Count);
        foreach (var a in args)
        {
            cast.Add(MaybeCast(a, common));
        }

        return new ResolvedFunctionCall("coalesce", cast, common);
    }

    internal static ResolvedFunctionCall ResolveRound(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count is < 1 or > 2)
        {
            throw new ResolveException("ROUND takes 1 or 2 arguments");
        }

        RequireNumeric(name, args[0]);

        // A string literal as the precision is cast to DuckDB's INTEGER when DuckDB binds the call, as its STRING_LITERAL
        // casts implicitly ('2' is 2, '2.5' 3; 'x' DuckDB's cast error); a VARCHAR column matches no function (below).
        if (args.Count == 2 && SqlDialectMode.IsDuckDb && args[1] is ResolvedLiteral { Kind: DbspNet.Sql.Parser.Ast.LiteralKind.String } text)
        {
            args = [args[0], DuckDbStringLiteralAsInteger(text)];
        }

        // DuckDB's ROUND takes an INTEGER precision only (round(x T, "precision" INTEGER)): a SMALLINT or TINYINT widens
        // to it, which DbspNet holds as one, and so does an integer literal within INTEGER (-2147483648 too, which DuckDB
        // reads as one literal); a BIGINT, a HUGEINT or a literal past INTEGER matches no function.
        if (args.Count == 2 && SqlDialectMode.IsDuckDb && args[1].Type is not SqlIntegerType and not SqlNullType)
        {
            if (IntegerLiteralValue(args[1]) is { } v && v >= int.MinValue && v <= int.MaxValue)
            {
                args = [args[0], new ResolvedLiteral(DbspNet.Sql.Parser.Ast.LiteralKind.Integer, (int)v, new SqlIntegerType(false))];
            }
            else
            {
                throw new ResolveException(
                    $"No function matches the given name and argument types '{name}({DuckDbTypeName(args[0].Type)}, " +
                    $"{(IntegerLiteralValue(args[1]) is null ? DuckDbTypeName(args[1].Type) : "INTEGER_LITERAL")})'. You might need to add explicit type casts.");
            }
        }

        if (args.Count == 2 && !(args[1].Type is SqlIntegerType or SqlBigintType))
        {
            throw new ResolveException("ROUND second argument must be an integer");
        }

        if (!SqlDialectMode.IsDuckDb)
        {
            // The value's type. NULL digits make a DOUBLE, REAL or DECIMAL NULL, so it is nullable when
            // they are; an integer is returned as it is (nothing to round, as in Feldera).
            var type = args[0].Type is SqlIntegerType or SqlBigintType or SqlHugeintType ? args[0].Type : args[0].Type.WithNullable(AnyNullable(args));
            return new ResolvedFunctionCall(name, args, type);
        }

        // DuckDB's ROUND (SqlDialect.DuckDb, stamped on the call): an integer rounds to a negative number of digits
        // (ROUND(15, -1) is 20), a DOUBLE or REAL as DuckDB's RoundOperatorPrecision, and a DECIMAL(w, s) gets the scale
        // it is rounded to (RoundFun in DuckDB's numeric.cpp).
        // NULL digits make every value NULL.
        var call = new ResolvedFunctionCall(name, args, args[0].Type.WithNullable(AnyNullable(args))) { Dialect = SqlDialect.DuckDb };
        if (args[0].Type is not SqlDecimalType dec)
        {
            return call;
        }

        if (args.Count == 1)
        {
            return call with { Type = new SqlDecimalType(dec.Precision, 0, dec.Nullable) };
        }

        // The precision of a DECIMAL's ROUND decides its type, so DuckDB folds it to a constant when it binds the call:
        // the call keeps the folded value.
        var digits = DuckDbRoundDigits(args[1]);
        return call with
        {
            Arguments = [args[0], new ResolvedLiteral(DbspNet.Sql.Parser.Ast.LiteralKind.Integer, digits, new SqlIntegerType(false))],
            Type = DuckDbRoundType(dec, digits),
        };
    }

    /// <summary>A string literal cast to an INTEGER literal as DuckDB casts it where it binds a call (its implicit cast of a
    /// STRING_LITERAL); one that is no integer is DuckDB's error, <c>Failed to cast value: Could not convert string 'x' to
    /// INT32</c>.</summary>
    private static ResolvedLiteral DuckDbStringLiteralAsInteger(ResolvedLiteral text)
    {
        try
        {
            var value = ExpressionCompiler.CompileScalar(new ResolvedCast(text, new SqlIntegerType(false)))([]);
            return new ResolvedLiteral(DbspNet.Sql.Parser.Ast.LiteralKind.Integer, (int)value!, new SqlIntegerType(false));
        }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            throw new ResolveException("Failed to cast value: " + e.Message, e);
        }
    }

    /// <summary>DuckDB's name of a type in a binder error (<c>DOUBLE</c>, <c>FLOAT</c>, <c>DECIMAL(5,2)</c>).</summary>
    internal static string DuckDbTypeName(SqlType type) => type switch
    {
        SqlRealType => "FLOAT",
        SqlDoubleType => "DOUBLE",
        _ => type.Name,
    };

    /// <summary>The value of <paramref name="e"/> if it is an integer literal, negated or not (DuckDB's
    /// <c>INTEGER_LITERAL</c>), else null.</summary>
    private static Int128? IntegerLiteralValue(ResolvedExpression e) => e switch
    {
        ResolvedLiteral { Value: int i } => i,
        ResolvedLiteral { Value: long l } => l,
        ResolvedLiteral { Value: Int128 h } => h,
        ResolvedUnary { Operator: DbspNet.Sql.Parser.Ast.UnaryOperator.Negate, Operand: var o } => -IntegerLiteralValue(o),
        _ => null,
    };

    /// <summary>DuckDB's message for a DECIMAL's ROUND whose precision is no constant.</summary>
    internal const string RoundPrecisionNotConstant = "The \"precision\" argument in function \"round\" must be a constant expression";

    /// <summary>
    /// The number of digits of DuckDB's <c>ROUND(DECIMAL, n)</c>, an INTEGER expression of no column, folded as DuckDB
    /// folds it before it binds the call (<c>1 + 1</c>, <c>CAST(1 AS INTEGER)</c>, <c>-(1)</c>, <c>-2147483647 - 1</c>); one
    /// that reads a column or a volatile function is no constant. A literal is read as it is.
    /// </summary>
    internal static int DuckDbRoundDigits(ResolvedExpression digits)
    {
        switch (digits)
        {
            case ResolvedLiteral { Value: int i }:
                return i;
            case ResolvedLiteral { Value: long l }:
                return checked((int)l);
        }

        if (!IsFoldable(digits))
        {
            throw new ResolveException(RoundPrecisionNotConstant);
        }

        return ExpressionCompiler.CompileScalar(digits)([]) switch
        {
            int i => i,
            long l => checked((int)l),
            _ => throw new ResolveException(RoundPrecisionNotConstant),
        };
    }

    /// <summary>Whether DuckDB folds <paramref name="e"/> into a constant: literals combined by operators, casts and
    /// functions that are not volatile. A column, an enclosing query's column, a subquery or a lambda is no constant.</summary>
    private static bool IsFoldable(ResolvedExpression e) => e switch
    {
        ResolvedLiteral => true,
        ResolvedFunctionCall { FunctionName: "random" or "rand" or "uuid" or "gen_random_uuid" or "nextval" } => false,
        ResolvedFunctionCall f => f.Arguments.All(IsFoldable),
        ResolvedBinary b => IsFoldable(b.Left) && IsFoldable(b.Right),
        ResolvedUnary u => IsFoldable(u.Operand),
        ResolvedCast c => IsFoldable(c.Operand),
        ResolvedCaseWhen w => w.Whens.All(c => IsFoldable(c.Condition) && IsFoldable(c.Result))
            && (w.ElseResult is null || IsFoldable(w.ElseResult)),
        ResolvedIsNull n => IsFoldable(n.Operand),
        ResolvedInList l => IsFoldable(l.Probe) && l.Values.All(IsFoldable),
        _ => false, // a column, an outer column, a subquery, a lambda
    };

    /// <summary>
    /// DuckDB's type of <c>ROUND(x, n)</c> of a <c>DECIMAL(w, s)</c> (<c>ResolveDecimalRoundPrecision</c>): n at or past
    /// s leaves it; n from 0 below s makes it a <c>DECIMAL(w, n)</c>; a negative n a <c>DECIMAL(w, 0)</c>, one digit wider
    /// where s is 0 and n reaches no further than w digits, since the value can carry into a new digit there.
    /// </summary>
    internal static SqlDecimalType DuckDbRoundType(SqlDecimalType dec, int digits) =>
        digits >= dec.Scale ? dec
        : digits >= 0 ? new SqlDecimalType(dec.Precision, digits, dec.Nullable)
        : new SqlDecimalType(
            dec.Scale == 0 && digits >= -dec.Precision ? Math.Min(dec.Precision + 1, 38) : dec.Precision, 0, dec.Nullable);

    internal static ResolvedFunctionCall ResolveGreatestLeast(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count < 1)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} requires at least one argument");
        }

        var common = args[0].Type;
        for (var i = 1; i < args.Count; i++)
        {
            common = TypeInference.CommonComparableType(common, args[i].Type);
        }

        // All-NULL input → NULL output, so result is always nullable.
        var resultType = common.WithNullable(true);
        var cast = new List<ResolvedExpression>(args.Count);
        foreach (var a in args)
        {
            cast.Add(MaybeCast(a, resultType));
        }

        return new ResolvedFunctionCall(name, cast, resultType);
    }

    internal static ResolvedFunctionCall ResolveNullIf(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("nullif", args, 2);
        var common = NullIfComparisonType(args[0].Type, args[1].Type);

        // NULLIF(a, b) is CASE WHEN a = b THEN NULL ELSE a END, of a's type (Calcite's, so
        // Feldera's). The arguments stay as written: the builders compare in the common type
        // and return a itself, so a value the common type cannot hold exactly (BIGINT beside
        // DOUBLE) comes back unchanged. An untyped NULL first argument takes the common type.
        var type = args[0].Type is SqlNullType ? common : args[0].Type;

        // The compilers cast the arguments to the common type after Resolve has restored the
        // thread's dialect, and a cast can depend on it (how text is read as a number, under
        // numeric-string coercion), so a call that casts carries it.
        var casts = !SameTypeIgnoringNullable(args[0].Type, common) || !SameTypeIgnoringNullable(args[1].Type, common);
        return new ResolvedFunctionCall("nullif", [args[0], args[1]], type.WithNullable(true))
        {
            Dialect = casts ? SqlDialectMode.Dialect : SqlDialect.Default,
        };
    }

    /// <summary>The type NULLIF compares its arguments in.</summary>
    private static SqlType NullIfComparisonType(SqlType a, SqlType b) =>
        TypeInference.CommonComparableType(a, b);

    /// <summary>
    /// The casts of a resolved NULLIF's arguments to the type it compares them in, for the
    /// compilers. They run after <c>SqlProgram.Resolve</c> has restored the thread's switches, so
    /// the casts are built from the call alone: a string beside a number reached them only because
    /// numeric-string coercion was on, and each cast takes the dialect decisions of the call's
    /// <see cref="ResolvedFunctionCall.Dialect"/>, as the resolver stamps a cast it builds. Asking
    /// the switch again made <c>NULLIF(s, 5)</c> fail to compile with "types VARCHAR and INTEGER
    /// are not comparable".
    /// </summary>
    internal static (ResolvedCast X, ResolvedCast Y) NullIfComparison(ResolvedFunctionCall fn)
    {
        var a = fn.Arguments[0];
        var b = fn.Arguments[1];
        var common = TypeInference.CommonComparableType(a.Type, b.Type, numericStringCoercion: true);
        var prior = SqlDialectMode.Dialect;
        SqlDialectMode.Dialect = fn.Dialect;
        try
        {
            return (new ResolvedCast(a, common), new ResolvedCast(b, common));
        }
        finally
        {
            SqlDialectMode.Dialect = prior;
        }
    }

    internal static bool AnyNullable(IReadOnlyList<ResolvedExpression> args)
    {
        foreach (var a in args)
        {
            if (a.Type.Nullable)
            {
                return true;
            }
        }

        return false;
    }

    internal static void RequireInteger(string name, ResolvedExpression arg)
    {
        if (arg.Type is not (SqlIntegerType or SqlBigintType))
        {
            throw new ResolveException($"{name.ToUpperInvariant()} requires integer position/length arguments");
        }
    }

    internal static ResolvedFunctionCall ResolveSubstring(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count is < 2 or > 3)
        {
            throw new ResolveException("SUBSTRING takes 2 or 3 arguments");
        }

        RequireString("substring", args[0]);
        RequireInteger("substring", args[1]);
        if (args.Count == 3)
        {
            RequireInteger("substring", args[2]);
        }

        // Result type is VARCHAR; NULL in any argument yields NULL.
        return new ResolvedFunctionCall("substring", args, new SqlVarcharType(null, AnyNullable(args)));
    }

    internal static ResolvedFunctionCall ResolveTrim(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count is < 1 or > 2)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes 1 or 2 arguments");
        }

        RequireString(name, args[0]);
        if (args.Count == 2)
        {
            // Second argument is the set of characters to strip.
            RequireString(name, args[1]);
        }

        return new ResolvedFunctionCall(name, args, new SqlVarcharType(null, AnyNullable(args)));
    }

    internal static ResolvedFunctionCall ResolveSign(IReadOnlyList<ResolvedExpression> args)
    {
        RequireArity("sign", args, 1);
        RequireNumeric("sign", args[0]);

        // Typed by the argument, as Calcite (ReturnTypes.ARG0) and Feldera: -1 / 0 / 1 in
        // INTEGER, BIGINT, REAL, DOUBLE or the argument's DECIMAL(p, s); NaN gives NaN.
        // An untyped NULL is refused above, as ABS / LN / EXP refuse it. Under DuckDB's dialect
        // DuckDB's TINYINT, which DbspNet holds as an INTEGER, NaN 0 (SignOperator).
        return new ResolvedFunctionCall("sign", args, SqlDialectMode.IsDuckDb ? new SqlIntegerType(args[0].Type.Nullable) : args[0].Type);
    }

    internal static ResolvedFunctionCall ResolveUnaryDouble(string name, IReadOnlyList<ResolvedExpression> args)
    {
        // LN / EXP: widen the operand to DOUBLE and return DOUBLE.
        RequireArity(name, args, 1);
        RequireNumeric(name, args[0]);
        var d = new SqlDoubleType(args[0].Type.Nullable);
        return new ResolvedFunctionCall(name, new[] { MaybeCast(args[0], d) }, d);
    }

    internal static ResolvedFunctionCall ResolveLog(IReadOnlyList<ResolvedExpression> args)
    {
        // LOG(x) — base-10 logarithm; LOG(b, x) — logarithm of x to base b.
        if (args.Count is < 1 or > 2)
        {
            throw new ResolveException("LOG takes 1 or 2 arguments");
        }

        var cast = new List<ResolvedExpression>(args.Count);
        foreach (var a in args)
        {
            RequireNumeric("log", a);
            cast.Add(MaybeCast(a, new SqlDoubleType(a.Type.Nullable)));
        }

        return new ResolvedFunctionCall("log", cast, new SqlDoubleType(AnyNullable(args)));
    }

    internal static ResolvedExpression MaybeCast(ResolvedExpression e, SqlType target)
    {
        // A null literal becomes a typed null of the target (a ResolvedCast over
        // SqlNullType has no compile path). Mirrors Resolver.MaybeCast.
        if (e is ResolvedLiteral { Kind: Parser.Ast.LiteralKind.Null })
        {
            return new ResolvedLiteral(Parser.Ast.LiteralKind.Null, null, target.WithNullable(true));
        }

        if (SameTypeIgnoringNullable(e.Type, target))
        {
            return e;
        }

        return new ResolvedCast(e, target);
    }

    internal static bool SameTypeIgnoringNullable(SqlType a, SqlType b) =>
        a.WithNullable(false).Equals(b.WithNullable(false));

    // ---------------- Compiler helpers ----------------

    internal static Expression BuildCoalesce(Expression[] args)
    {
        // Right-to-left fold: COALESCE(a, b, c) ≡ a ?? (b ?? c). Each argument is
        // bound to a local inside its own fold step (it is read twice: its NULL
        // test and its value), so a later argument is still evaluated only when
        // every earlier one is NULL.
        Expression result = NullObject;
        for (var i = args.Length - 1; i >= 0; i--)
        {
            var rest = result;
            result = ExpressionCompiler.Once(args[i], arg =>
                Expression.Condition(Expression.Equal(arg, NullObject), rest, arg));
        }

        return result;
    }

    internal static readonly MethodInfo Utf8ToUpperInvariant =
        typeof(Utf8String).GetMethod(nameof(Utf8String.ToUpperInvariant))!;
    internal static readonly MethodInfo Utf8ToLowerInvariant =
        typeof(Utf8String).GetMethod(nameof(Utf8String.ToLowerInvariant))!;

    internal static Expression BuildUpperLower(Expression arg, bool isUpper)
    {
        // Native UTF-8 case fold on Utf8String — no decode/encode round-trip.
        var method = isUpper ? Utf8ToUpperInvariant : Utf8ToLowerInvariant;
        return NullPropagatingUnary(arg, typeof(Utf8String), s =>
            Expression.Call(s, method));
    }

    internal static readonly MethodInfo Utf8CodePointCount =
        typeof(Utf8String).GetMethod(nameof(Utf8String.CodePointCount))!;

    internal static Expression BuildLength(Expression arg, SqlType type)
    {
        // PG semantics: LENGTH = number of code points (not bytes); a BIGINT under DuckDB's dialect.
        return NullPropagatingUnary(arg, typeof(Utf8String),
            s => WidenCount(Expression.Call(s, Utf8CodePointCount), type));
    }

    internal static readonly MethodInfo ConcatRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.Concat))!;

    internal static Expression BuildConcat(Expression[] args)
    {
        // PG-style CONCAT: skip NULL args, concatenate the rest. Dispatched
        // at runtime since arity is variable.
        var argArray = Expression.NewArrayInit(typeof(object), args);
        return Expression.Convert(Expression.Call(ConcatRuntime, argArray), typeof(object));
    }

    internal static readonly MethodInfo ConcatWsRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.ConcatWs))!;

    internal static Expression BuildConcatWs(Expression[] args)
    {
        // CONCAT_WS(sep, a, b, …): join non-NULL value args with the separator;
        // NULL separator → NULL result. Variadic ⇒ runtime dispatch.
        var argArray = Expression.NewArrayInit(typeof(object), args);
        return Expression.Convert(Expression.Call(ConcatWsRuntime, argArray), typeof(object));
    }

    /// <summary>Whether a <c>CONCAT_WS</c> with a literal separator writes its arguments into one buffer
    /// (<see cref="Utf8TextBuffer"/>, docs/design-bounded-memory.md §5.36). Off for A/B.</summary>
    internal static bool FusedConcatWs { get; set; } = true;

    /// <summary>Whether <c>MD5</c> over a <c>||</c> chain writes the chain's parts into one buffer and hashes it
    /// there (docs/design-tpcdi-batch1.md §8h), and whether a buffer formats timestamps, times and decimals
    /// itself. Always on; tests turn it off to compare against the string path.</summary>
    internal static bool FusedMd5Concat { get; set; } = true;

    private static readonly MethodInfo BufferMark = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.Mark))!;
    private static readonly MethodInfo BufferRollback = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.Rollback))!;
    private static readonly MethodInfo BufferAppendDecimal = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.AppendDecimal))!;

    private static readonly MethodInfo BufferRent = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.Rent))!;
    private static readonly MethodInfo BufferReturn = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.Return))!;
    private static readonly MethodInfo BufferOpen = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.Open))!;
    private static readonly MethodInfo BufferClose = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.Close))!;
    private static readonly MethodInfo BufferAppendUtf8 = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.AppendUtf8))!;
    private static readonly MethodInfo BufferAppendCast = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.AppendCast))!;
    private static readonly MethodInfo BufferToUtf8 = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.ToUtf8String))!;
    private static readonly MethodInfo BufferMd5 = typeof(Utf8TextBuffer).GetMethod(nameof(Utf8TextBuffer.Md5Hex))!;

    /// <summary>
    /// <c>CONCAT_WS(sep, a, ...)</c> with a non-NULL literal separator, each argument writing its text into
    /// one <see cref="Utf8TextBuffer"/> (§5.36); with <paramref name="md5"/>, <c>MD5</c> of it, hashed in the
    /// buffer. Null when the separator is not such a literal (the runtime-dispatched form is used).
    /// </summary>
    internal static Expression? BuildConcatWsFused(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg, bool md5)
    {
        if (!FusedConcatWs || fn.Arguments[0] is not ResolvedLiteral { Value: var sepValue } || sepValue is null)
        {
            return null;
        }

        Utf8String? sep = sepValue switch
        {
            Utf8String u => u,
            string str => Utf8String.Of(str),
            _ => null,
        };
        if (sep is null)
        {
            return null;
        }

        var buf = Expression.Variable(typeof(Utf8TextBuffer), "text");
        var result = Expression.Variable(typeof(Utf8String), "joined");
        var body = new List<Expression> { Expression.Assign(buf, Expression.Call(BufferRent)) };
        for (var i = 1; i < fn.Arguments.Count; i++)
        {
            var mark = Expression.Variable(typeof(int), "mark" + i);
            body.Add(Expression.Block(
                [mark],
                Expression.Assign(mark, Expression.Call(buf, BufferOpen, Expression.Constant(sep))),
                Expression.Call(buf, BufferClose, mark, BuildAppend(fn.Arguments[i], buildArg, buf))));
        }

        body.Add(Expression.Assign(result, Expression.Call(buf, md5 ? BufferMd5 : BufferToUtf8)));
        body.Add(Expression.Call(buf, BufferReturn));
        body.Add(Expression.Convert(result, typeof(object)));
        return Expression.Block([buf, result], body);
    }

    /// <summary>
    /// <c>MD5(a || b || ...)</c>, optionally under casts to text of text: each part writes its text into one
    /// <see cref="Utf8TextBuffer"/> and the buffer is hashed (§8h). dbt's surrogate key,
    /// <c>md5(cast(coalesce(cast(x as varchar), '...') || '-' || ... as varchar))</c>, otherwise builds each
    /// cast's .NET string, its UTF-8 copy and the joined string. Null when the argument is not such a chain.
    /// </summary>
    internal static Expression? BuildMd5ConcatFused(ResolvedExpression arg, Func<ResolvedExpression, Expression> buildArg)
    {
        if (!FusedMd5Concat || StripTextCasts(arg) is not ResolvedFunctionCall { FunctionName: "||" })
        {
            return null;
        }

        var buf = Expression.Variable(typeof(Utf8TextBuffer), "text");
        var result = Expression.Variable(typeof(object), "digest");
        return Expression.Block(
            [buf, result],
            Expression.Assign(buf, Expression.Call(BufferRent)),
            Expression.Assign(result, Expression.Condition(
                BuildAppend(arg, buildArg, buf),
                Expression.Convert(Expression.Call(buf, BufferMd5), typeof(object)),
                NullObject)),
            Expression.Call(buf, BufferReturn),
            result);
    }

    // CAST(text AS VARCHAR) is the identity (BuildCastValue returns its operand), so it can be looked through.
    private static ResolvedExpression StripTextCasts(ResolvedExpression e)
    {
        while (e is ResolvedCast { Type: SqlVarcharType, Operand.Type: SqlVarcharType } cast)
        {
            e = cast.Operand;
        }

        return e;
    }

    // Write e's text into buf; true unless e is NULL (nothing is written then). A cast to text of a type
    // the buffer formats, a COALESCE (its first non-NULL argument), a || (all of its parts, or nothing if
    // one is NULL), and a string literal write directly; anything else is evaluated and its string copied.
    private static Expression BuildAppend(ResolvedExpression e, Func<ResolvedExpression, Expression> buildArg, ParameterExpression buf)
    {
        switch (e)
        {
            case ResolvedCast { Type: SqlVarcharType, Operand.Type: SqlVarcharType } cast when FusedMd5Concat:
                return BuildAppend(cast.Operand, buildArg, buf);
            case ResolvedCast { Type: SqlVarcharType, Operand.Type: SqlDecimalType dec } cast when FusedMd5Concat:
                return Expression.Call(buf, BufferAppendDecimal,
                    Expression.Convert(buildArg(cast.Operand), typeof(object)),
                    Expression.Constant(Clast.DatabaseDecimal.DecimalType.Numeric(dec.Precision, dec.Scale)));
            case ResolvedFunctionCall { FunctionName: "||" } concat when FusedMd5Concat:
            {
                // NULL if any part is NULL. Every part is evaluated (a non-short-circuit AND), as the runtime
                // form evaluates its argument array, so a part that throws still throws.
                var mark = Expression.Variable(typeof(int), "concatMark");
                var kept = Expression.Variable(typeof(bool), "concatKept");
                Expression all = BuildAppend(concat.Arguments[0], buildArg, buf);
                for (var i = 1; i < concat.Arguments.Count; i++)
                {
                    all = Expression.And(all, BuildAppend(concat.Arguments[i], buildArg, buf));
                }

                return Expression.Block(
                    [mark, kept],
                    Expression.Assign(mark, Expression.Call(buf, BufferMark)),
                    Expression.Assign(kept, all),
                    Expression.IfThen(Expression.Not(kept), Expression.Call(buf, BufferRollback, mark)),
                    kept);
            }

            case ResolvedCast { Type: SqlVarcharType } cast when FormatsDirectly(cast.Operand.Type):
                return Expression.Call(buf, BufferAppendCast,
                    Expression.Convert(buildArg(cast.Operand), typeof(object)), Expression.Constant(cast.Safe),
                    Expression.Constant(cast.DuckDbText));
            case ResolvedFunctionCall { FunctionName: "coalesce" } coalesce when coalesce.Arguments.Count > 0:
            {
                Expression? any = null;
                for (var i = coalesce.Arguments.Count - 1; i >= 0; i--)
                {
                    var one = BuildAppend(coalesce.Arguments[i], buildArg, buf);
                    any = any is null ? one : Expression.OrElse(one, any);
                }

                return any!;
            }

            default:
                return Expression.Call(buf, BufferAppendUtf8, Expression.Convert(buildArg(e), typeof(object)));
        }
    }

    // The source types Utf8TextBuffer.AppendCast formats exactly as BuildCastValue's cast to text does.
    private static bool FormatsDirectly(SqlType source) =>
        source is not SqlDecimalType and not SqlNullType
        && (source.ClrType == typeof(int) || source.ClrType == typeof(long) || source.ClrType == typeof(float)
            || source.ClrType == typeof(double) || source.ClrType == typeof(bool) || source.ClrType == typeof(Date32)
            || source.ClrType == typeof(Utf8String)
            || (FusedMd5Concat && (source.ClrType == typeof(Timestamp) || source.ClrType == typeof(Time64))));

    internal static readonly MethodInfo Md5Runtime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.Md5))!;

    internal static Expression BuildMd5(Expression arg)
    {
        return NullPropagatingUnary(arg, typeof(Utf8String), s => Expression.Call(Md5Runtime, s));
    }

    internal static readonly MethodInfo ConcatStrictRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.ConcatStrict))!;

    internal static Expression BuildConcatStrict(Expression[] args)
    {
        // The `||` operator: NULL-propagating concat. The runtime helper
        // already returns object? (null when any arg is null), so no boxing
        // conversion is needed here.
        var argArray = Expression.NewArrayInit(typeof(object), args);
        return Expression.Call(ConcatStrictRuntime, argArray);
    }

    internal static Expression BuildAbs(Expression arg, SqlType argType)
    {
        if (argType is SqlDecimalType)
        {
            var method = typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.Abs))!;
            return NullPropagatingUnary(arg, typeof(Clast.DatabaseDecimal.Values.Decimal128),
                unboxed => Expression.Call(method, unboxed));
        }

        if (argType is SqlHugeintType)
        {
            // Int128.Abs's error is .NET's: DuckDB's names the value.
            return NullPropagatingUnary(arg, typeof(Int128),
                unboxed => Expression.Call(typeof(HugeintRuntime).GetMethod(nameof(HugeintRuntime.Abs))!, unboxed));
        }

        var clr = ClrOf(argType);
        var mathMethod = typeof(Math).GetMethod(nameof(Math.Abs), new[] { clr })
            ?? throw new InvalidOperationException($"no Math.Abs({clr.Name}) overload");
        return NullPropagatingUnary(arg, clr, unboxed => Expression.Call(mathMethod, unboxed));
    }

    internal static Expression BuildFloorCeil(Expression arg, SqlType argType, SqlType type, bool floor)
    {
        // Integer types: no-op (FLOOR(5) = 5, CEIL(5) = 5).
        if (argType is SqlIntegerType or SqlBigintType or SqlHugeintType)
        {
            return arg;
        }

        // DuckDB's: a DECIMAL(w, 0) of a DECIMAL(w, s).
        if (argType is SqlDecimalType ds && type is SqlDecimalType { Scale: 0 } && ds.Scale > 0)
        {
            return NullPropagatingUnary(arg, typeof(Clast.DatabaseDecimal.Values.Decimal128), unboxed => DuckDbFloorCeil(unboxed, ds, floor));
        }

        if (argType is SqlDecimalType d)
        {
            // Decimal path: scale baked in as a constant; runtime helper
            // walks the mantissa with sign-aware rounding toward ±∞.
            var methodName = floor ? nameof(DecimalRuntime.Floor) : nameof(DecimalRuntime.Ceil);
            var method = typeof(DecimalRuntime).GetMethod(methodName)!;
            return NullPropagatingUnary(arg, typeof(Clast.DatabaseDecimal.Values.Decimal128),
                unboxed => Expression.Call(typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.CheckPrecision))!, Expression.Call(method, unboxed, Expression.Constant((byte)d.Scale)), Expression.Constant(d.Precision)));
        }

        var clr = ClrOf(argType);
        var fallbackName = floor ? nameof(SqlBuiltinRuntime.Floor) : nameof(SqlBuiltinRuntime.Ceil);
        var fallback = typeof(SqlBuiltinRuntime).GetMethod(fallbackName, new[] { clr })
            ?? throw new InvalidOperationException($"no runtime {fallbackName} for {clr.Name}");
        return NullPropagatingUnary(arg, clr, unboxed => Expression.Call(fallback, unboxed));
    }

    internal static Expression BuildRound(Expression[] args, ResolvedFunctionCall fn) =>
        ExpressionCompiler.Once(args, a => BuildRoundOver(a, fn));

    /// <summary>DuckDB's <c>FLOOR</c> or <c>CEIL</c> of an unboxed <c>DECIMAL(w, s)</c>, a <c>DECIMAL(w, 0)</c> (both compilers).</summary>
    internal static Expression DuckDbFloorCeil(Expression v, SqlDecimalType argType, bool floor) =>
        Expression.Call(
            typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.DuckDbFloorCeil))!, v, Expression.Constant((byte)argType.Scale), Expression.Constant(floor));

    /// <summary>
    /// DuckDB's <c>ROUND</c> of an unboxed value (both compilers; <c>fn.Dialect</c> is <see cref="SqlDialect.DuckDb"/>):
    /// an integer by <see cref="SqlBuiltinRuntime.DuckDbRound(int, int)"/> (a SMALLINT or TINYINT, which DbspNet holds as an
    /// INTEGER, by <see cref="SqlBuiltinRuntime.DuckDbRoundNarrow"/> where the argument is the cast that makes it one), a
    /// DOUBLE or REAL by <see cref="SqlBuiltinRuntime.DuckDbRound(double, int)"/>, a DECIMAL by
    /// <see cref="DecimalRuntime.DuckDbRound"/> into the call's type; null for any other type.
    /// </summary>
    internal static Expression? DuckDbRound(Expression value, Expression? digits, ResolvedFunctionCall fn)
    {
        var argType = fn.Arguments[0].Type;
        if (argType is SqlIntegerType or SqlBigintType or SqlHugeintType)
        {
            if (digits is null)
            {
                return value;
            }

            // DuckDB's ROUND of a SMALLINT or TINYINT is one, so a result past its range raises (2026-12-21).
            return fn.Arguments[0] is ResolvedCast { NarrowIntegerBits: 16 or 8 } narrow && value.Type == typeof(int)
                ? Expression.Call(typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.DuckDbRoundNarrow))!, value, digits, Expression.Constant(narrow.NarrowIntegerBits))
                : Expression.Call(typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.DuckDbRound), [value.Type, typeof(int)])!, value, digits);
        }

        if (argType is SqlDoubleType or SqlRealType)
        {
            return Expression.Call(
                typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.DuckDbRound), [value.Type, typeof(int)])!,
                value, digits ?? Expression.Constant(0));
        }

        if (argType is not SqlDecimalType dec || fn.Type is not SqlDecimalType result)
        {
            return null;
        }

        var n = fn.Arguments.Count > 1 ? DuckDbRoundDigits(fn.Arguments[1]) : 0;
        return Expression.Call(
            typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.DuckDbRound))!,
            value, Expression.Constant((byte)dec.Scale), Expression.Constant(dec.Precision), Expression.Constant(n),
            Expression.Constant(result.Scale), Expression.Constant(result.Precision));
    }

    private static Expression BuildRoundOver(Expression[] args, ResolvedFunctionCall fn)
    {
        var argTypes = fn.Arguments;
        var argType = argTypes[0].Type;
        if (fn.Dialect == SqlDialect.DuckDb)
        {
            var valueClr = ClrOf(argType);
            if (args.Length == 1)
            {
                return NullPropagatingUnary(args[0], valueClr, v => DuckDbRound(v, null, fn)!);
            }

            var digitsType = ClrOf(argTypes[1].Type);
            var digits = digitsType == typeof(int) || digitsType == typeof(long)
                ? RoundDigitsAsInt(args[1], argTypes[1].Type)
                : Expression.Convert(Expression.Convert(args[1], digitsType), typeof(int));
            return Expression.Condition(
                Expression.OrElse(Expression.Equal(args[0], NullObject), Expression.Equal(args[1], NullObject)),
                NullObject,
                Expression.Convert(DuckDbRound(Expression.Convert(args[0], valueClr), digits, fn)!, typeof(object)));
        }

        if (argType is SqlIntegerType or SqlBigintType or SqlHugeintType)
        {
            return args[0];
        }

        if (argType is SqlDecimalType decType)
        {
            // Decimal path: ROUND rounds half away from zero (the SQL
            // convention) and returns the same DecimalType — fractional
            // digits beyond the requested precision become trailing zeros.
            var roundMethod = typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.Round))!;
            var scaleConst = Expression.Constant((byte)decType.Scale);

            if (args.Length == 1)
            {
                return NullPropagatingUnary(args[0], typeof(Clast.DatabaseDecimal.Values.Decimal128),
                    unboxed => Expression.Call(typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.CheckPrecision))!, Expression.Call(roundMethod, unboxed, scaleConst, Expression.Constant(0)), Expression.Constant(decType.Precision)));
            }

            var isNullDec = Expression.OrElse(
                Expression.Equal(args[0], NullObject),
                Expression.Equal(args[1], NullObject));
            var unboxedXDec = Expression.Convert(args[0], typeof(Clast.DatabaseDecimal.Values.Decimal128));
            var digitsAsIntDec = RoundDigitsAsInt(args[1], argTypes[1].Type);
            var callDec = Expression.Call(typeof(DecimalRuntime).GetMethod(nameof(DecimalRuntime.CheckPrecision))!, Expression.Call(roundMethod, unboxedXDec, scaleConst, digitsAsIntDec), Expression.Constant(decType.Precision));
            return Expression.Condition(isNullDec, NullObject, Expression.Convert(callDec, typeof(object)));
        }

        var clr = ClrOf(argType);
        var method = typeof(SqlBuiltinRuntime).GetMethod(
            nameof(SqlBuiltinRuntime.Round), new[] { clr, typeof(int) })
            ?? throw new InvalidOperationException($"no runtime Round for {clr.Name}");

        // digits: default 0 if absent; else unbox second arg to int (with NULL propagation).
        if (args.Length == 1)
        {
            return NullPropagatingUnary(args[0], clr, unboxed =>
                Expression.Call(method, unboxed, Expression.Constant(0)));
        }

        var isNull = Expression.OrElse(
            Expression.Equal(args[0], NullObject),
            Expression.Equal(args[1], NullObject));
        var unboxedX = Expression.Convert(args[0], clr);
        var call = Expression.Call(method, unboxedX, RoundDigitsAsInt(args[1], argTypes[1].Type));
        return Expression.Condition(isNull, NullObject, Expression.Convert(call, typeof(object)));
    }

    /// <summary>ROUND's boxed number of digits, an INTEGER or a BIGINT, as an <see cref="int"/>
    /// (<see cref="SqlBuiltinRuntime.RoundDigits"/>).</summary>
    private static Expression RoundDigitsAsInt(Expression digits, SqlType digitsType) =>
        ClrOf(digitsType) == typeof(int)
            ? Expression.Convert(digits, typeof(int))
            : Expression.Call(
                typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.RoundDigits))!,
                Expression.Convert(digits, typeof(long)));

    internal static Expression BuildPower(Expression x, Expression y, SqlType xType, SqlType yType) =>
        ExpressionCompiler.Once([x, y], o => BuildPowerOver(o[0], o[1], xType, yType));

    private static Expression BuildPowerOver(Expression x, Expression y, SqlType xType, SqlType yType)
    {
        // Both operands widen to double; Math.Pow returns double. A negative exponent divides by x.
        var isNull = Expression.OrElse(
            Expression.Equal(x, NullObject),
            Expression.Equal(y, NullObject));
        var xd = Expression.Convert(Expression.Convert(x, ClrOf(xType)), typeof(double));
        var yd = Expression.Convert(Expression.Convert(y, ClrOf(yType)), typeof(double));
        var call = Expression.Call(typeof(Math).GetMethod(nameof(Math.Pow))!, ExpressionCompiler.CanonicalDivisor(xd), yd);
        return Expression.Condition(isNull, NullObject, Expression.Convert(call, typeof(object)));
    }

    internal static Expression BuildSqrt(Expression arg, SqlType argType)
    {
        return NullPropagatingUnary(arg, typeof(double), unboxed =>
            Expression.Call(typeof(Math).GetMethod(nameof(Math.Sqrt))!, unboxed),
            // Non-double CLR types need a widening conversion first.
            intermediateClr: ClrOf(argType) == typeof(double) ? null : ClrOf(argType));
    }

    internal static readonly MethodInfo GreatestRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.Greatest))!;
    internal static readonly MethodInfo LeastRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.Least))!;

    internal static Expression BuildGreatestLeast(Expression[] args, bool greatest)
    {
        var argArray = Expression.NewArrayInit(typeof(object), args);
        return Expression.Call(greatest ? GreatestRuntime : LeastRuntime, argArray);
    }

    internal static Expression BuildNullIf(Expression x, Expression y, ResolvedFunctionCall fn) =>
        ExpressionCompiler.Once([x, y], o => BuildNullIfOver(o[0], o[1], fn));

    private static Expression BuildNullIfOver(Expression x, Expression y, ResolvedFunctionCall fn)
    {
        var a = fn.Arguments[0];
        var b = fn.Arguments[1];
        if (a.Type is SqlNullType)
        {
            return NullObject;
        }

        var (xCast, yCast) = NullIfComparison(fn);
        var argType = xCast.Type;
        var xCommon = ExpressionCompiler.CastValue(xCast, x);
        var yCommon = ExpressionCompiler.CastValue(yCast, y);
        if (argType is SqlStructType or SqlListType)
        {
            // A LIST or STRUCT compares in DuckDB's order of values (2026-12-21): element by element, a NULL inside equal
            // to a NULL, so NULLIF([1, NULL], [1, NULL]) is NULL.
            var same = Expression.Equal(
                Expression.Call(
                    typeof(DbspNet.Core.Collections.SqlValueOrder).GetMethod(
                        nameof(DbspNet.Core.Collections.SqlValueOrder.Compare), [typeof(object), typeof(object)])!,
                    xCommon,
                    yCommon),
                Expression.Constant(0));
            return Expression.Condition(
                Expression.Equal(x, NullObject),
                NullObject,
                Expression.Condition(Expression.Equal(y, NullObject), x, Expression.Condition(same, NullObject, x)));
        }

        // Semantics (matches PG):
        //   x IS NULL            → NULL
        //   y IS NULL            → x
        //   x = y (definite eq)  → NULL
        //   else                 → x
        var clr = ClrOf(argType);
        var xIsNull = Expression.Equal(x, NullObject);
        var yIsNull = Expression.Equal(y, NullObject);

        // Compare in the common type; return x as written.
        var xUnboxed = Expression.Convert(xCommon, clr);
        var yUnboxed = Expression.Convert(yCommon, clr);

        // All NULLIF-typed operands are value types in the current type
        // system; Expression.Equal resolves to op_Equality on the value
        // type when one is defined.
        var equal = Expression.Equal(xUnboxed, yUnboxed);

        var inner = Expression.Condition(equal, NullObject, x);
        var yIsNullBranch = Expression.Condition(yIsNull, x, inner);
        return Expression.Condition(xIsNull, NullObject, yIsNullBranch);
    }

    // ---------------- String / numeric builders ----------------

    internal enum TrimSide
    {
        Left = 0,
        Right = 1,
        Both = 2,
    }

    internal static readonly MethodInfo SubstringRuntime2 =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.Substring), new[] { typeof(object), typeof(object) })!;
    internal static readonly MethodInfo SubstringRuntime3 =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.Substring), new[] { typeof(object), typeof(object), typeof(object) })!;
    internal static readonly MethodInfo TrimRuntime1 =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.TrimString), new[] { typeof(object), typeof(int) })!;
    internal static readonly MethodInfo TrimRuntime2 =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.TrimString), new[] { typeof(object), typeof(object), typeof(int) })!;
    internal static readonly MethodInfo ReplaceRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.Replace))!;
    internal static readonly MethodInfo SplitIndexRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.SplitIndex))!;
    internal static readonly MethodInfo SplitPartRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.SplitPart))!;
    internal static readonly MethodInfo PositionRuntime =
        typeof(SqlBuiltinRuntime).GetMethod(nameof(SqlBuiltinRuntime.Position))!;
    internal static readonly MethodInfo MathLog =
        typeof(Math).GetMethod(nameof(Math.Log), new[] { typeof(double) })!;
    internal static readonly MethodInfo MathLog2 =
        typeof(Math).GetMethod(nameof(Math.Log), new[] { typeof(double), typeof(double) })!;
    internal static readonly MethodInfo MathLog10 =
        typeof(Math).GetMethod(nameof(Math.Log10), new[] { typeof(double) })!;
    internal static readonly MethodInfo MathExp =
        typeof(Math).GetMethod(nameof(Math.Exp), new[] { typeof(double) })!;

    internal static Expression BuildSubstring(Expression[] args) =>
        args.Length == 2
            ? Expression.Call(SubstringRuntime2, args[0], args[1])
            : Expression.Call(SubstringRuntime3, args[0], args[1], args[2]);

    internal static Expression BuildTrim(Expression[] args, TrimSide side)
    {
        var sideConst = Expression.Constant((int)side);
        return args.Length == 1
            ? Expression.Call(TrimRuntime1, args[0], sideConst)
            : Expression.Call(TrimRuntime2, args[0], args[1], sideConst);
    }

    internal static Expression BuildLog(Expression[] args) =>
        ExpressionCompiler.Once(args, BuildLogOver);

    private static Expression BuildLogOver(Expression[] args)
    {
        if (args.Length == 1)
        {
            return NullPropagatingUnary(args[0], typeof(double), v => Expression.Call(MathLog10, v));
        }

        // LOG(b, x) = log_b(x) = Math.Log(x, b). Both operands are already
        // DOUBLE (the resolver cast them); NULL in either propagates.
        var isNull = Expression.OrElse(
            Expression.Equal(args[0], NullObject),
            Expression.Equal(args[1], NullObject));
        var b = Expression.Convert(args[0], typeof(double));
        var x = Expression.Convert(args[1], typeof(double));
        var call = Expression.Call(MathLog2, x, b);
        return Expression.Condition(isNull, NullObject, Expression.Convert(call, typeof(object)));
    }

    // ---------------- Misc helpers ----------------

    /// <summary>
    /// Build <c>operand == null ? null : (object)f((clr)operand)</c>.
    /// </summary>
    internal static Expression NullPropagatingUnary(
        Expression operand,
        Type clr,
        Func<Expression, Expression> f,
        Type? intermediateClr = null) =>
        ExpressionCompiler.Once(operand, o => NullPropagatingUnaryOver(o, clr, f, intermediateClr));

    private static Expression NullPropagatingUnaryOver(
        Expression operand,
        Type clr,
        Func<Expression, Expression> f,
        Type? intermediateClr)
    {
        var isNull = Expression.Equal(operand, NullObject);
        Expression unboxed = Expression.Convert(operand, intermediateClr ?? clr);
        if (intermediateClr is not null && intermediateClr != clr)
        {
            unboxed = Expression.Convert(unboxed, clr);
        }

        var result = f(unboxed);
        return Expression.Condition(isNull, NullObject, Expression.Convert(result, typeof(object)));
    }

    internal static Type ClrOf(SqlType t) => t switch
    {
        SqlIntegerType => typeof(int),
        SqlBigintType => typeof(long),
        SqlHugeintType => typeof(Int128),
        SqlRealType => typeof(float),
        SqlDoubleType => typeof(double),
        SqlDecimalType => typeof(Clast.DatabaseDecimal.Values.Decimal128),
        SqlVarcharType => typeof(Utf8String),
        SqlBooleanType => typeof(bool),
        SqlDateType => typeof(Date32),
        SqlTimeType => typeof(Time64),
        SqlTimestampType => typeof(Timestamp),
        _ => throw new InvalidOperationException($"no CLR mapping for {t.Display}"),
    };
}

/// <summary>
/// Runtime helpers invoked from expression trees built by
/// <see cref="BuiltinScalarFunctions"/>. Kept as plain static methods so
/// <c>Expression.Call</c> can reach them by overload resolution on arg types.
/// </summary>
internal static class SqlBuiltinRuntime
{
    // ---- String ----

    /// <summary>
    /// PG-style CONCAT: NULL args are skipped; result is never NULL. Uses
    /// byte-wise concat over UTF-8 — no decode pass.
    /// </summary>
    public static Utf8String Concat(object?[] args)
    {
        // Single allocating pass: sum byte lengths, then copy.
        var totalBytes = 0;
        foreach (var a in args)
        {
            if (a is Utf8String u)
            {
                totalBytes += u.ByteLength;
            }
        }

        if (totalBytes == 0)
        {
            return Utf8String.Empty;
        }

        var buf = new byte[totalBytes];
        var offset = 0;
        foreach (var a in args)
        {
            if (a is not Utf8String u)
            {
                continue;
            }

            u.Span.CopyTo(buf.AsSpan(offset));
            offset += u.ByteLength;
        }

        return Utf8String.FromBytes(buf);
    }

    /// <summary>
    /// <c>CONCAT_WS(sep, a, b, …)</c>: join the non-NULL value args with the
    /// separator between adjacent kept values (no leading/trailing separator,
    /// and skipped NULLs collapse — <c>CONCAT_WS('-', 'a', NULL, 'b') = 'a-b'</c>).
    /// A NULL separator yields NULL. Byte-wise over UTF-8, single pass.
    /// </summary>
    public static object? ConcatWs(object?[] args)
    {
        if (args[0] is not Utf8String sep)
        {
            return null;   // NULL separator ⇒ NULL result
        }

        var totalBytes = 0;
        var kept = 0;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is Utf8String u)
            {
                totalBytes += u.ByteLength;
                kept++;
            }
        }

        if (kept == 0)
        {
            return Utf8String.Empty;
        }

        var buf = new byte[totalBytes + sep.ByteLength * (kept - 1)];
        var offset = 0;
        var written = 0;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is not Utf8String u)
            {
                continue;
            }

            if (written > 0)
            {
                sep.Span.CopyTo(buf.AsSpan(offset));
                offset += sep.ByteLength;
            }

            u.Span.CopyTo(buf.AsSpan(offset));
            offset += u.ByteLength;
            written++;
        }

        return Utf8String.FromBytes(buf);
    }

    private static ReadOnlySpan<byte> HexDigits => "0123456789abcdef"u8;

    /// <summary>
    /// <c>MD5(x)</c>: the 32-character lowercase hex MD5 digest of the argument's
    /// UTF-8 bytes (matching PostgreSQL / Spark, which hash the text's byte
    /// encoding). Not cryptographically meaningful here — this is dbt's
    /// surrogate-key hashing.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "SQL MD5() is a deterministic content hash (dbt surrogate keys), " +
            "not a security primitive. Its digest must match other engines' MD5().")]
    public static Utf8String Md5(Utf8String s)
    {
        Span<byte> digest = stackalloc byte[16];
        MD5.HashData(s.Span, digest);
        return HexOf(digest);
    }

    /// <summary>A digest as lowercase hex.</summary>
    public static Utf8String HexOf(ReadOnlySpan<byte> digest)
    {
        var hex = new byte[digest.Length * 2];
        for (var i = 0; i < digest.Length; i++)
        {
            hex[i * 2] = HexDigits[digest[i] >> 4];
            hex[i * 2 + 1] = HexDigits[digest[i] & 0xF];
        }

        return Utf8String.FromBytes(hex);
    }

    /// <summary>
    /// The <c>||</c> operator: concatenate UTF-8 args, but PROPAGATE NULL —
    /// if any arg is NULL the whole result is NULL (SQL standard, unlike the
    /// PG-style NULL-skipping <see cref="Concat"/>).
    /// </summary>
    public static object? ConcatStrict(object?[] args)
    {
        foreach (var a in args)
        {
            if (a is null)
            {
                return null;
            }
        }

        return Concat(args);
    }

    /// <summary>
    /// <c>SUBSTRING(s, start)</c> — 1-based, code-point semantics, to the end
    /// of the string. NULL in any argument yields NULL.
    /// </summary>
    public static object? Substring(object? s, object? start) =>
        s is null || start is null ? null : SubstringCore((Utf8String)s, AsInt(start), null);

    /// <summary>
    /// <c>SUBSTRING(s, start, length)</c> — 1-based start, <paramref name="length"/>
    /// code points. Positions below 1 are clipped to the string, counting
    /// toward the length window (SQL standard). NULL in any argument → NULL.
    /// </summary>
    public static object? Substring(object? s, object? start, object? length) =>
        s is null || start is null || length is null
            ? null
            : SubstringCore((Utf8String)s, AsInt(start), AsInt(length));

    /// <summary><c>LTRIM/RTRIM/TRIM(s)</c> — strip leading/trailing spaces.</summary>
    public static object? TrimString(object? s, int side) =>
        s is null ? null : TrimCore((Utf8String)s, chars: null, side);

    /// <summary>
    /// <c>LTRIM/RTRIM/TRIM(s, chars)</c> — strip any leading/trailing code
    /// point that appears in <paramref name="chars"/>.
    /// </summary>
    public static object? TrimString(object? s, object? chars, int side) =>
        s is null || chars is null ? null : TrimCore((Utf8String)s, (Utf8String)chars, side);

    /// <summary><c>REPLACE(s, from, to)</c> — replace every occurrence of
    /// <c>from</c> with <c>to</c>. NULL in any argument → NULL.</summary>
    public static object? Replace(object? s, object? from, object? to) =>
        s is null || from is null || to is null
            ? null
            : ReplaceCore((Utf8String)s, (Utf8String)from, (Utf8String)to);

    /// <summary>
    /// <c>SPLIT_INDEX(s, delim, n)</c> — split <paramref name="s"/> on
    /// <paramref name="delim"/> and return the <c>n</c>-th (0-based) part, or
    /// NULL if <c>n</c> is negative or past the last part (Flink/Feldera).
    /// NULL in any argument → NULL.
    /// </summary>
    public static object? SplitIndex(object? s, object? delim, object? n)
    {
        if (s is null || delim is null || n is null)
        {
            return null;
        }

        var result = SplitIndexCore((Utf8String)s, (Utf8String)delim, AsInt(n));
        return result.HasValue ? result.Value : null;
    }

    /// <summary>
    /// <c>SPLIT_PART(s, delim, n)</c> — split <paramref name="s"/> on
    /// <paramref name="delim"/> and return the <c>n</c>-th (1-based) part; a
    /// negative <c>n</c> counts from the end (PostgreSQL 14+). An out-of-range
    /// field (including <c>n = 0</c>) yields the empty string. NULL in any
    /// argument → NULL.
    /// </summary>
    public static object? SplitPart(object? s, object? delim, object? n) =>
        s is null || delim is null || n is null
            ? null
            : (object)SplitPartCore((Utf8String)s, (Utf8String)delim, AsInt(n));

    /// <summary>
    /// <c>POSITION(needle IN haystack)</c> — 1-based code-point index of the
    /// first occurrence of <paramref name="needle"/>, or 0 if absent. An empty
    /// needle is at position 1. NULL in either argument → NULL.
    /// </summary>
    public static object? Position(object? needle, object? haystack) =>
        needle is null || haystack is null
            ? null
            : (object)PositionCore((Utf8String)haystack, (Utf8String)needle);

    /// <summary>A boxed INTEGER as a boxed BIGINT (a position typed as DuckDB's BIGINT); NULL stays NULL.</summary>
    public static object? WidenBoxedInt(object? value) => value is int i ? (long)i : value;

    /// <summary>
    /// Match against a pattern compiled at build time (the constant-pattern fast
    /// path). The caller's <see cref="BuiltinScalarFunctions.NullPropagatingUnary"/>
    /// has already guaranteed a non-NULL value.
    /// </summary>
    public static bool RegexMatch(Regex re, Utf8String value) => IsMatchDecoded(re, value);

    /// <summary>A constant LIKE pattern of literals and '%' (<see cref="SqlPatternMatch.LiteralLikePattern"/>).</summary>
    public static bool LiteralLike(SqlPatternMatch.LiteralLikePattern pattern, Utf8String value) => pattern.IsMatch(value);

    /// <summary>
    /// <paramref name="re"/> against <paramref name="value"/> decoded into a stack (or pooled) buffer:
    /// the same characters <see cref="Utf8String.ToStringDecoded"/> gives, with no string.
    /// </summary>
    internal static bool IsMatchDecoded(Regex re, Utf8String value)
    {
        var bytes = value.Span;
        if (bytes.Length <= 256)
        {
            Span<char> chars = stackalloc char[256];
            var n = Encoding.UTF8.GetChars(bytes, chars);
            return re.IsMatch(chars[..n]);
        }

        var rented = System.Buffers.ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(bytes.Length));
        try
        {
            var n = Encoding.UTF8.GetChars(bytes, rented);
            return re.IsMatch(rented.AsSpan(0, n));
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// LIKE / ILIKE / SIMILAR TO with a runtime (non-constant) pattern and the
    /// default backslash escape. NULL in either operand → NULL.
    /// </summary>
    public static object? PatternMatch(object? value, object? pattern, bool caseInsensitive, bool similar) =>
        value is null || pattern is null
            ? null
            : (object)IsMatchDecoded(SqlPatternMatch.Compile(
                ((Utf8String)pattern).ToStringDecoded(), SqlPatternMatch.DefaultEscape, caseInsensitive, similar),
                (Utf8String)value);

    /// <summary>
    /// LIKE / ILIKE / SIMILAR TO with an explicit ESCAPE clause. The escape
    /// string must be empty (escaping disabled) or a single character; NULL in
    /// any operand → NULL.
    /// </summary>
    public static object? PatternMatchEsc(
        object? value, object? pattern, object? escape, bool caseInsensitive, bool similar)
    {
        if (value is null || pattern is null || escape is null)
        {
            return null;
        }

        return IsMatchDecoded(
            SqlPatternMatch.Compile(
                ((Utf8String)pattern).ToStringDecoded(),
                SqlPatternMatch.EscapeCharOf((Utf8String)escape),
                caseInsensitive,
                similar),
            (Utf8String)value);
    }

    // ---- POSIX regex functions (runtime path; the build-time fold for a
    // constant REGEXP_LIKE pattern uses RegexMatch above instead). ----

    public static object? RegexpLike(object? value, object? pattern) =>
        RegexpLikeCore(value, pattern, null);

    public static object? RegexpLikeFlags(object? value, object? pattern, object? flags) =>
        flags is null ? null : RegexpLikeCore(value, pattern, ((Utf8String)flags).ToStringDecoded());

    private static object? RegexpLikeCore(object? value, object? pattern, string? flags) =>
        value is null || pattern is null
            ? null
            : (object)IsMatchDecoded(RegexOf(pattern, flags), (Utf8String)value);

    public static object? RegexpReplace(object? value, object? pattern, object? replacement) =>
        RegexpReplaceCore(value, pattern, replacement, null);

    public static object? RegexpReplaceFlags(object? value, object? pattern, object? replacement, object? flags) =>
        flags is null ? null : RegexpReplaceCore(value, pattern, replacement, ((Utf8String)flags).ToStringDecoded());

    private static object? RegexpReplaceCore(object? value, object? pattern, object? replacement, string? flags)
    {
        if (value is null || pattern is null || replacement is null)
        {
            return null;
        }

        var re = SqlPatternMatch.CompileRegex(
            ((Utf8String)pattern).ToStringDecoded(), SqlPatternMatch.ParseFlags(flags, out var global));
        var input = ((Utf8String)value).ToStringDecoded();
        var net = SqlPatternMatch.TranslateReplacement(((Utf8String)replacement).ToStringDecoded());

        // Regex.Replace's own iteration, less any empty match inside a surrogate pair: .NET searches
        // UTF-16 code units, so `\B` in 'a😀b' matches between the halves, and replacing there would
        // split the character. PostgreSQL matches characters and never reports one there.
        StringBuilder? sb = null;
        var copied = 0;
        for (var m = re.Match(input); m.Success; m = m.NextMatch())
        {
            if (m.Length == 0
                && SqlPatternMatch.IsInsideSurrogatePair(input, m.Index))
            {
                continue;
            }

            sb ??= new StringBuilder(input.Length + net.Length);
            sb.Append(input, copied, m.Index - copied).Append(m.Result(net));
            copied = m.Index + m.Length;

            // PostgreSQL: without the `g` flag, only the first match is replaced.
            if (!global)
            {
                break;
            }
        }

        if (sb is null)
        {
            return Utf8String.Of(input);
        }

        sb.Append(input, copied, input.Length - copied);
        return Utf8String.Of(sb.ToString());
    }

    /// <summary>
    /// The three-argument <c>REGEXP_REPLACE</c> under <see cref="SqlDialect.Feldera"/>: Feldera's
    /// <c>regexp_replace3___</c>, which is Rust's <c>Regex::replace_all</c> (regex crate 1.12).
    /// Every match is replaced, and the replacement is read with Rust's syntax (see
    /// <see cref="SqlPatternMatch.ExpandRustReplacement"/>). Two details follow Rust rather
    /// than .NET's <c>Regex.Replace</c>: an empty match that starts where the previous match
    /// ended is skipped (<c>'baaac' ~ 'a*' → '-'</c> gives <c>-b-c-</c>, not .NET's
    /// <c>-b--c-</c>), and a reference to a group that doesn't exist is empty rather than
    /// literal text; and an empty match between the halves of a surrogate pair is skipped, since
    /// Rust matches code points. The pattern itself is still .NET syntax.
    /// </summary>
    public static object? RegexpReplaceFeldera(object? value, object? pattern, object? replacement)
    {
        if (value is null || pattern is null || replacement is null)
        {
            return null;
        }

        var re = SqlPatternMatch.CompileRegex(
            ((Utf8String)pattern).ToStringDecoded(), SqlPatternMatch.ParseFlags(null, out _));
        var input = ((Utf8String)value).ToStringDecoded();
        var repl = ((Utf8String)replacement).ToStringDecoded();

        StringBuilder? sb = null;
        var copied = 0;     // input[..copied] is already in sb
        var lastEnd = -1;   // end of the previous reported match
        var start = 0;
        while (start <= input.Length)
        {
            var m = re.Match(input, start);
            if (!m.Success)
            {
                break;
            }

            var end = m.Index + m.Length;
            if (m.Length == 0
                && SqlPatternMatch.IsInsideSurrogatePair(input, m.Index))
            {
                // .NET searches UTF-16 code units, so an empty match can fall between the halves of
                // a surrogate pair (`\B` in 'a😀b'). Rust searches code points and never reports a
                // match inside one; replacing there would also split the pair.
                start = m.Index + 1;
                continue;
            }

            if (m.Length == 0 && end == lastEnd)
            {
                // Rust's iterator never reports an empty match at the previous match's end:
                // step one code point past it and search again.
                if (m.Index >= input.Length)
                {
                    break;
                }

                start = m.Index + (char.IsHighSurrogate(input[m.Index]) && m.Index + 1 < input.Length ? 2 : 1);
                continue;
            }

            sb ??= new StringBuilder(input.Length + repl.Length);
            sb.Append(input, copied, m.Index - copied);
            SqlPatternMatch.ExpandRustReplacement(re, m, repl, sb);
            copied = end;
            lastEnd = end;
            start = end;
        }

        if (sb is null)
        {
            return value;
        }

        sb.Append(input, copied, input.Length - copied);
        return Utf8String.Of(sb.ToString());
    }

    public static object? RegexpSubstr(object? value, object? pattern) =>
        RegexpSubstrCore(value, pattern, null);

    public static object? RegexpSubstrFlags(object? value, object? pattern, object? flags) =>
        flags is null ? null : RegexpSubstrCore(value, pattern, ((Utf8String)flags).ToStringDecoded());

    private static object? RegexpSubstrCore(object? value, object? pattern, string? flags)
    {
        if (value is null || pattern is null)
        {
            return null;
        }

        var m = RegexOf(pattern, flags).Match(((Utf8String)value).ToStringDecoded());
        return m.Success ? Utf8String.Of(m.Value) : null;
    }

    private static Regex RegexOf(object pattern, string? flags) =>
        SqlPatternMatch.CompileRegex(((Utf8String)pattern).ToStringDecoded(), SqlPatternMatch.ParseFlags(flags, out _));

    internal static int AsInt(object o) => o switch
    {
        int i => i,
        long l => checked((int)l),
        _ => Convert.ToInt32(o, CultureInfo.InvariantCulture),
    };

    internal static Utf8String SubstringCore(Utf8String s, int start1, int? length)
    {
        var span = s.Span;

        // All ASCII (the usual case, checked vectorised): a code point is a byte, so positions are
        // byte offsets and nothing needs walking.
        var ascii = System.Text.Ascii.IsValid(span);
        var n = ascii ? span.Length : CodePointCount(span);

        // First selected code point (1-based, clipped to the string start).
        var first = Math.Max(1, start1);
        int lastExclusive;
        if (length is null)
        {
            lastExclusive = n + 1;
        }
        else
        {
            // Positions strictly below start1 + length are in the window.
            lastExclusive = start1 + length.Value;
            lastExclusive = Math.Min(lastExclusive, n + 1);
        }

        if (lastExclusive <= first)
        {
            return Utf8String.Empty;
        }

        var byteStart = ascii ? first - 1 : CpToByte(span, first - 1);
        var byteEnd = ascii ? lastExclusive - 1 : CpToByte(span, lastExclusive - 1);
        if (byteStart >= byteEnd)
        {
            return Utf8String.Empty;
        }

        return Utf8String.FromBytes(span[byteStart..byteEnd].ToArray());
    }

    internal static Utf8String TrimCore(Utf8String s, Utf8String? chars, int side)
    {
        // Trimming only ASCII characters (TRIM(s), or a character list that is all ASCII) works on
        // bytes, whatever s holds: in UTF-8 a byte below 0x80 is always a whole code point, and every
        // byte of a multi-byte one is 0x80 or above, so it is never in the set and stops the trim
        // exactly where the decoding loop below would (invalid bytes too: they decode to U+FFFD).
        if (chars is null || System.Text.Ascii.IsValid(chars.Value.Span))
        {
            return TrimAscii(s, chars is null ? " "u8 : chars.Value.Span, side);
        }

        return TrimDecoded(s, chars, side);
    }

    // The general trim: decode s and test each code point against the set (tests compare
    // TrimAscii against it).
    internal static Utf8String TrimDecoded(Utf8String s, Utf8String? chars, int side)
    {
        var set = new HashSet<Rune>();
        if (chars is null)
        {
            set.Add(new Rune(' '));
        }
        else
        {
            var cs = chars.Value.Span;
            var cp = 0;
            while (cp < cs.Length)
            {
                Rune.DecodeFromUtf8(cs[cp..], out var r, out var consumed);
                set.Add(r);
                cp += consumed;
            }
        }

        var span = s.Span;
        var offsets = new List<int>();
        var runes = new List<Rune>();
        var p = 0;
        while (p < span.Length)
        {
            offsets.Add(p);
            Rune.DecodeFromUtf8(span[p..], out var r, out var consumed);
            runes.Add(r);
            p += consumed;
        }

        offsets.Add(span.Length);

        var lo = 0;
        var hi = runes.Count;
        if (side is 0 or 2)
        {
            while (lo < hi && set.Contains(runes[lo]))
            {
                lo++;
            }
        }

        if (side is 1 or 2)
        {
            while (hi > lo && set.Contains(runes[hi - 1]))
            {
                hi--;
            }
        }

        if (lo == 0 && hi == runes.Count)
        {
            return s;
        }

        var byteStart = offsets[lo];
        var byteEnd = offsets[hi];
        return byteStart >= byteEnd ? Utf8String.Empty : Utf8String.FromBytes(span[byteStart..byteEnd].ToArray());
    }

    private static Utf8String TrimAscii(Utf8String s, ReadOnlySpan<byte> set, int side)
    {
        var span = s.Span;
        var lo = 0;
        var hi = span.Length;
        if (side is 0 or 2)
        {
            while (lo < hi && set.Contains(span[lo]))
            {
                lo++;
            }
        }

        if (side is 1 or 2)
        {
            while (hi > lo && set.Contains(span[hi - 1]))
            {
                hi--;
            }
        }

        if (lo == 0 && hi == span.Length)
        {
            return s;
        }

        return lo >= hi ? Utf8String.Empty : Utf8String.FromBytes(span[lo..hi].ToArray());
    }

    internal static Utf8String ReplaceCore(Utf8String s, Utf8String from, Utf8String to)
    {
        var sp = s.Span;
        var f = from.Span;
        if (f.Length == 0 || f.Length > sp.Length)
        {
            return s;
        }

        var t = to.Span;
        var result = new List<byte>(sp.Length);
        var i = 0;
        while (i <= sp.Length - f.Length)
        {
            if (sp.Slice(i, f.Length).SequenceEqual(f))
            {
                foreach (var b in t)
                {
                    result.Add(b);
                }

                i += f.Length;
            }
            else
            {
                result.Add(sp[i]);
                i++;
            }
        }

        while (i < sp.Length)
        {
            result.Add(sp[i]);
            i++;
        }

        return Utf8String.FromBytes(result.ToArray());
    }

    internal static Utf8String? SplitIndexCore(Utf8String s, Utf8String delim, int n)
    {
        if (n < 0)
        {
            return null;
        }

        return TryNthPart(s.Span, delim.Span, n, out var start, out var end)
            ? Utf8String.FromBytes(s.Span[start..end].ToArray())
            : null;
    }

    internal static Utf8String SplitPartCore(Utf8String s, Utf8String delim, int n)
    {
        // 1-based from the start; a negative n counts back from the end.
        // n == 0 (and any out-of-range field) yields the empty string.
        int idx;
        if (n > 0)
        {
            idx = n - 1;
        }
        else if (n < 0)
        {
            idx = CountParts(s.Span, delim.Span) + n;
        }
        else
        {
            return Utf8String.Empty;
        }

        return idx >= 0 && TryNthPart(s.Span, delim.Span, idx, out var start, out var end)
            ? Utf8String.FromBytes(s.Span[start..end].ToArray())
            : Utf8String.Empty;
    }

    // Byte-wise split (correct for valid UTF-8, like ReplaceCore/PositionCore —
    // UTF-8 is self-synchronizing, so a valid delimiter only matches at code-point
    // boundaries). Sets the [start, end) byte range of the n-th (0-based) part and
    // returns true, or returns false when n is past the last part. An empty
    // delimiter yields the whole string as the single part 0 (matching
    // PostgreSQL's split_part). Only the chosen part is materialized.
    private static bool TryNthPart(
        ReadOnlySpan<byte> s, ReadOnlySpan<byte> delim, int n, out int start, out int end)
    {
        start = 0;
        if (delim.Length == 0)
        {
            end = s.Length;
            return n == 0;
        }

        var partStart = 0;
        var index = 0;
        var i = 0;
        while (i <= s.Length - delim.Length)
        {
            if (s.Slice(i, delim.Length).SequenceEqual(delim))
            {
                if (index == n)
                {
                    start = partStart;
                    end = i;
                    return true;
                }

                index++;
                i += delim.Length;
                partStart = i;
            }
            else
            {
                i++;
            }
        }

        // The final part runs from the last delimiter to the end (or is the whole
        // string when no delimiter occurs).
        if (index == n)
        {
            start = partStart;
            end = s.Length;
            return true;
        }

        end = 0;
        return false;
    }

    // Number of parts a byte-wise split on delim produces (≥ 1).
    private static int CountParts(ReadOnlySpan<byte> s, ReadOnlySpan<byte> delim)
    {
        if (delim.Length == 0)
        {
            return 1;
        }

        var count = 1;
        var i = 0;
        while (i <= s.Length - delim.Length)
        {
            if (s.Slice(i, delim.Length).SequenceEqual(delim))
            {
                count++;
                i += delim.Length;
            }
            else
            {
                i++;
            }
        }

        return count;
    }

    internal static int PositionCore(Utf8String haystack, Utf8String needle)
    {
        var h = haystack.Span;
        var ndl = needle.Span;
        if (ndl.Length == 0)
        {
            return 1;
        }

        var byteIdx = h.IndexOf(ndl);
        if (byteIdx < 0)
        {
            return 0;
        }

        // Byte offset → 1-based code-point index.
        var cp = 0;
        for (var i = 0; i < byteIdx; i++)
        {
            if ((h[i] & 0xC0) != 0x80)
            {
                cp++;
            }
        }

        return cp + 1;
    }

    internal static int CodePointCount(ReadOnlySpan<byte> span)
    {
        var count = 0;
        for (var i = 0; i < span.Length; i++)
        {
            if ((span[i] & 0xC0) != 0x80)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>Byte offset where the <paramref name="cp"/>-th (0-based) code
    /// point starts; <c>span.Length</c> if past the end.</summary>
    internal static int CpToByte(ReadOnlySpan<byte> span, int cp)
    {
        if (cp <= 0)
        {
            return 0;
        }

        var seen = 0;
        for (var i = 0; i < span.Length; i++)
        {
            if ((span[i] & 0xC0) != 0x80)
            {
                if (seen == cp)
                {
                    return i;
                }

                seen++;
            }
        }

        return span.Length;
    }

    // ---- FLOOR / CEIL / ROUND per-type ----

    public static decimal Floor(decimal x) => Math.Floor(x);
    public static double Floor(double x) => Math.Floor(x);
    public static float Floor(float x) => (float)Math.Floor((double)x);

    public static decimal Ceil(decimal x) => Math.Ceiling(x);
    public static double Ceil(double x) => Math.Ceiling(x);
    public static float Ceil(float x) => (float)Math.Ceiling((double)x);

    // SQL ROUND rounds half away from zero (ROUND(2.5) = 3, ROUND(-2.5) = -3) —
    // the de-facto convention shared by Calcite, PostgreSQL (on numeric), SQL
    // Server, Oracle, DuckDB and Spark. .NET's Math.Round defaults to banker's
    // (ToEven), so the midpoint mode must be set explicitly.
    // Math.Round takes 0 to 15 digits; past them (a negative number of digits, or more than a DOUBLE holds) DuckDB's
    // rounding, which never raises (2026-12-21: such a ROUND failed the step).
    public static decimal Round(decimal x, int digits) => Math.Round(x, digits, MidpointRounding.AwayFromZero);

    /// <summary>
    /// <c>ROUND(x, digits)</c> of a DOUBLE: <c>x · 10^digits</c> rounded half away from zero and divided
    /// by <c>10^digits</c>, as <see cref="Math.Round(double, int, MidpointRounding)"/> computes it for 0
    /// to 15 digits, and Feldera's sqllib for any number. A negative number divides by
    /// <c>10^-digits</c> and multiplies back instead, since that power is exact up to 10^22:
    /// <c>ROUND(1234.5, -2)</c> is 1200, and 0 once the power is past what a DOUBLE holds. Where
    /// <c>x · 10^digits</c> is 2^52 or more, every DOUBLE is a whole number, so x has no digit to round
    /// and is its own value, as are NaN and the infinities.
    /// </summary>
    public static double Round(double x, int digits)
    {
        const double WholeNumbersFrom = 4503599627370496.0; // 2^52
        if (digits is >= 0 and <= 15)
        {
            return Math.Round(x, digits, MidpointRounding.AwayFromZero);
        }

        if (!double.IsFinite(x))
        {
            return x;
        }

        if (digits < 0)
        {
            var unit = Math.Pow(10, -(double)digits);
            if (double.IsInfinity(unit))
            {
                return 0.0;
            }

            var units = x / unit;
            return Math.Abs(units) < WholeNumbersFrom ? Math.Round(units, MidpointRounding.AwayFromZero) * unit : x;
        }

        var scale = Math.Pow(10, digits);
        var scaled = x * scale;
        return double.IsFinite(scaled) && Math.Abs(scaled) < WholeNumbersFrom
            ? Math.Round(scaled, MidpointRounding.AwayFromZero) / scale
            : x;
    }

    /// <summary><c>ROUND(x, digits)</c> of a REAL: the DOUBLE's, as a REAL.</summary>
    public static float Round(float x, int digits) => (float)Round((double)x, digits);

    /// <summary>
    /// A BIGINT number of digits for <c>ROUND</c>, as an <see cref="int"/>: one past INTEGER fails
    /// the step, as Feldera's cast of it to INTEGER does. It was narrowed unchecked, so 4294967298
    /// rounded to 2 digits.
    /// </summary>
    public static int RoundDigits(long digits) => checked((int)digits);

    /// <summary>
    /// DuckDB's <c>ROUND(x, precision)</c> of a DOUBLE (<see cref="SqlDialect.DuckDb"/>; <c>RoundOperatorPrecision</c> in
    /// DuckDB 2.0.1's numeric.cpp): to a negative precision, <c>x / 10^-p</c> rounded half away from zero, times
    /// <c>10^-p</c> (0 where <c>10^-p</c> is infinite); else <c>x · 10^p</c> rounded and divided by <c>10^p</c>, where a
    /// product that lands on a half is decided by its exact value (Dekker's error of the product), so
    /// <c>ROUND(2.675, 2)</c> is 2.67 as the DOUBLE 2.675 lies below 2.675. A result that is not finite is
    /// <paramref name="x"/> itself.
    /// </summary>
    public static double DuckDbRound(double x, int digits)
    {
        double rounded;
        if (digits < 0)
        {
            var modifier = Math.Pow(10, -(double)digits);
            if (double.IsInfinity(modifier))
            {
                return double.IsFinite(x) ? 0 : x;
            }

            rounded = NearestAwayFromZero(x / modifier) * modifier;
        }
        else
        {
            var modifier = Math.Pow(10, digits);
            var scaled = x * modifier;
            var error = digits is > 0 and <= 22 && Math.Abs(scaled - Math.Truncate(scaled)) == 0.5
                ? ProductError(x, modifier, scaled)
                : 0;
            var nearest = error == 0 ? NearestAwayFromZero(scaled) : error < 0 ? Math.Floor(scaled) : Math.Ceiling(scaled);
            rounded = nearest / modifier;
        }

        return double.IsInfinity(rounded) || double.IsNaN(rounded) ? x : rounded;
    }

    /// <summary>DuckDB's <c>ROUND</c> of a REAL: the DOUBLE's (DuckDB computes it in DOUBLE), as a REAL.</summary>
    public static float DuckDbRound(float x, int digits) => (float)DuckDbRound((double)x, digits);

    /// <summary>DuckDB's <c>RoundToNearestAwayFromZero</c>: halves away from zero, the fraction compared exactly.</summary>
    private static double NearestAwayFromZero(double v)
    {
        if (!double.IsFinite(v))
        {
            return v;
        }

        var truncated = Math.Truncate(v);
        return Math.Abs(v - truncated) < 0.5 ? truncated : v < 0 ? truncated - 1 : truncated + 1;
    }

    /// <summary>The error of the rounded product <paramref name="product"/> of <paramref name="a"/> and
    /// <paramref name="b"/>, by Dekker's algorithm, as DuckDB's <c>ProductError</c> computes it.</summary>
    private static double ProductError(double a, double b, double product)
    {
        const double Splitter = 134217729.0; // 2^27 + 1
        var aScaled = Splitter * a;
        var aHigh = aScaled - (aScaled - a);
        var aLow = a - aHigh;
        var bScaled = Splitter * b;
        var bHigh = bScaled - (bScaled - b);
        var bLow = b - bHigh;
        return ((aHigh * bHigh - product) + (aHigh * bLow) + (aLow * bHigh)) + (aLow * bLow);
    }

    /// <summary>
    /// DuckDB's <c>ROUND</c> of an integer to <paramref name="digits"/> (<see cref="SqlDialect.DuckDb"/>,
    /// <c>RoundIntegerOperator</c>): a negative number of digits rounds half away from zero to that power of ten
    /// (<c>ROUND(15, -1)</c> is 20), past 38 digits to 0; a result past the type raises DuckDB's
    /// <c>Overflow in ROUND of integer</c>.
    /// </summary>
    public static Int128 DuckDbRoundInteger(Int128 x, int digits, Int128 min, Int128 max)
    {
        if (digits >= 0)
        {
            return x;
        }

        if (digits <= -39)
        {
            return Int128.Zero;
        }

        Int128 power = 1;
        for (var i = 0; i < -digits; i++)
        {
            power *= 10;
        }

        var half = power / 2;
        var rounded = x / power;
        var remainder = x % power;
        if (remainder >= half && remainder > 0)
        {
            rounded += 1;
        }
        else if (remainder <= -half && remainder < 0)
        {
            rounded -= 1;
        }

        // |rounded| * power past Int128 is past every type's range too.
        var fits = Int128.Abs(rounded) <= Int128.MaxValue / power;
        var result = fits ? rounded * power : Int128.Zero;
        return !fits || result < min || result > max ? throw new OverflowException("Overflow in ROUND of integer") : result;
    }

    public static int DuckDbRound(int x, int digits) => (int)DuckDbRoundInteger(x, digits, int.MinValue, int.MaxValue);

    /// <summary>DuckDB's <c>ROUND</c> of a SMALLINT (<paramref name="bits"/> 16) or TINYINT (8), which DbspNet holds as an
    /// INTEGER: a result past that type raises <c>Overflow in ROUND of integer</c>, as DuckDB's does.</summary>
    public static int DuckDbRoundNarrow(int x, int digits, int bits) =>
        bits == 8
            ? (int)DuckDbRoundInteger(x, digits, sbyte.MinValue, sbyte.MaxValue)
            : (int)DuckDbRoundInteger(x, digits, short.MinValue, short.MaxValue);

    public static long DuckDbRound(long x, int digits) => (long)DuckDbRoundInteger(x, digits, long.MinValue, long.MaxValue);

    public static Int128 DuckDbRound(Int128 x, int digits) => DuckDbRoundInteger(x, digits, Int128.MinValue, Int128.MaxValue);

    // ---- GREATEST / LEAST (PG semantics: NULLs skipped, all-NULL → NULL) ----

    public static object? Greatest(object?[] args)
    {
        object? best = null;
        foreach (var a in args)
        {
            if (a is null)
            {
                continue;
            }

            if (best is null || SqlValueOrder.Compare(a, best) > 0)
            {
                best = a;
            }
        }

        return best;
    }

    public static object? Least(object?[] args)
    {
        object? best = null;
        foreach (var a in args)
        {
            if (a is null)
            {
                continue;
            }

            if (best is null || SqlValueOrder.Compare(a, best) < 0)
            {
                best = a;
            }
        }

        return best;
    }

    // Dummy reference so CultureInfo import isn't flagged as unused even when
    // this file's Math.Round / Math.Floor overloads don't directly need it.
    // Left in place for when future number parsing helpers move here.
    internal static CultureInfo Invariant => CultureInfo.InvariantCulture;
}

/// <summary>
/// Translates SQL <c>LIKE</c> / <c>ILIKE</c> / <c>SIMILAR TO</c> patterns into
/// .NET regular expressions and caches the compiled result. Both forms are
/// whole-string matches (implicitly anchored), so the body is wrapped in
/// <c>\A(?:…)\z</c>; <see cref="RegexOptions.Singleline"/> makes <c>_</c>
/// (→ <c>.</c>) match any character including newline, matching SQL semantics.
/// </summary>
/// <remarks>
/// The escape character defaults to backslash (<see cref="DefaultEscape"/>),
/// matching PostgreSQL; an explicit <c>ESCAPE ''</c> disables it. The cache is
/// a pure memoization — a translated pattern is a deterministic function of its
/// inputs — so it does not affect incremental correctness.
/// <para>
/// <b>Scope note (v1).</b> <c>SIMILAR TO</c> covers the SQL-regex
/// metacharacters <c>% _ | * + ? ( ) { } [ ]</c>; bracket expressions are
/// passed through to .NET, so POSIX class names (<c>[[:alpha:]]</c>) are not
/// supported yet.
/// </para>
/// </remarks>
internal static class SqlPatternMatch
{
    /// <summary>PostgreSQL-aligned default escape character.</summary>
    public const char DefaultEscape = '\\';

    private static readonly ConcurrentDictionary<(string Pattern, char? Escape, bool Ci, bool Similar), Regex> Cache =
        new();

    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> PosixCache = new();

    // A pattern can come from a column, so a bad one is a data error: FormatException (a SQL data
    // error, docs/design-data-errors.md), never the engine's ArgumentException.
    public static Regex Compile(string pattern, char? escape, bool caseInsensitive, bool similar) =>
        Cache.GetOrAdd(
            (pattern, escape, caseInsensitive, similar),
            static k => InvalidPatternIsFormatError(k.Pattern, () => Build(k.Pattern, k.Escape, k.Ci, k.Similar)));

    private static Regex InvalidPatternIsFormatError(string pattern, Func<Regex> build)
    {
        try
        {
            return build();
        }
        catch (ArgumentException e)
        {
            throw new FormatException($"invalid regular expression '{pattern}': {e.Message}", e);
        }
    }

    /// <summary>Whether UTF-16 index <paramref name="i"/> falls between the halves of a surrogate
    /// pair: a position no code-point regex engine (PostgreSQL, Rust) can match at.</summary>
    public static bool IsInsideSurrogatePair(string s, int i) =>
        i > 0 && i < s.Length && char.IsHighSurrogate(s[i - 1]) && char.IsLowSurrogate(s[i]);

    /// <summary>
    /// Compile (and cache) a POSIX-style regex for the <c>REGEXP_*</c>
    /// functions. Unlike LIKE / SIMILAR TO these are substring matches, so the
    /// pattern is <b>not</b> anchored; it is handed to .NET's engine directly
    /// (POSIX ERE is, for the common constructs, a subset of .NET's syntax).
    /// </summary>
    public static Regex CompileRegex(string pattern, RegexOptions options) =>
        PosixCache.GetOrAdd((pattern, options),
            static k => InvalidPatternIsFormatError(k.Pattern, () => new Regex(k.Pattern, k.Options)));

    /// <summary>
    /// Parse a <c>REGEXP_*</c> flags string. Supported: <c>i</c> (ignore case),
    /// <c>c</c> (case-sensitive — the default; clears a prior <c>i</c>),
    /// <c>m</c> (multiline <c>^</c>/<c>$</c>), <c>s</c> (dot matches newline),
    /// <c>g</c> (global, only meaningful for <c>REGEXP_REPLACE</c>). Unknown
    /// flags raise an error.
    /// </summary>
    public static RegexOptions ParseFlags(string? flags, out bool global)
    {
        var options = RegexOptions.CultureInvariant;
        global = false;
        if (flags is null)
        {
            return options;
        }

        foreach (var ch in flags)
        {
            switch (ch)
            {
                case 'i': options |= RegexOptions.IgnoreCase; break;
                case 'c': options &= ~RegexOptions.IgnoreCase; break;
                case 'm': options |= RegexOptions.Multiline; break;
                case 's': options |= RegexOptions.Singleline; break;
                case 'g': global = true; break;
                default: throw new FormatException($"unsupported regexp flag '{ch}'");
            }
        }

        return options;
    }

    /// <summary>
    /// Append <paramref name="replacement"/> for match <paramref name="m"/>, read as the Rust regex
    /// crate reads it (<c>Captures::expand</c>, the syntax Feldera documents for
    /// <c>REGEXP_REPLACE</c>): <c>$$</c> is a literal <c>$</c>; <c>$name</c> takes the longest run
    /// of letters, digits and underscores, so <c>$1a</c> names the group <c>1a</c>, not group 1
    /// then <c>a</c>; <c>${name}</c> ends at the brace; a name that parses as a number is a group
    /// index (0 is the whole match), any other is a group name. A group that doesn't exist, or
    /// didn't take part in the match, is empty. A <c>$</c> that starts no reference, and every
    /// backslash, is literal.
    /// </summary>
    public static void ExpandRustReplacement(Regex re, Match m, string replacement, StringBuilder sb)
    {
        var i = 0;
        while (i < replacement.Length)
        {
            var dollar = replacement.IndexOf('$', i);
            if (dollar < 0)
            {
                break;
            }

            sb.Append(replacement, i, dollar - i);
            i = dollar;
            if (i + 1 < replacement.Length && replacement[i + 1] == '$')
            {
                sb.Append('$');
                i += 2;
                continue;
            }

            string? name = null;
            int next;
            if (i + 1 < replacement.Length && replacement[i + 1] == '{')
            {
                var close = replacement.IndexOf('}', i + 2);
                if (close >= 0)
                {
                    name = replacement.Substring(i + 2, close - i - 2);
                }

                next = close + 1;
            }
            else
            {
                next = i + 1;
                while (next < replacement.Length && IsRustCaptureLetter(replacement[next]))
                {
                    next++;
                }

                if (next > i + 1)
                {
                    name = replacement.Substring(i + 1, next - i - 1);
                }
            }

            if (name is null)
            {
                sb.Append('$');
                i++;
                continue;
            }

            sb.Append(RustGroupValue(re, m, name));
            i = next;
        }

        sb.Append(replacement, i, replacement.Length - i);
    }

    private static bool IsRustCaptureLetter(char ch) =>
        ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_';

    // Rust parses the name with usize::from_str: optional '+', then ASCII digits; a value past
    // usize (or past any group we can have) names no group.
    private static string RustGroupValue(Regex re, Match m, string name)
    {
        var digits = name.StartsWith('+') ? name.AsSpan(1) : name.AsSpan();
        if (digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9'))
        {
            // A number that names no group gives a failed Group, whose Value is empty.
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                ? m.Groups[index].Value
                : string.Empty;
        }

        return re.GroupNumberFromName(name) >= 0 ? m.Groups[name].Value : string.Empty;
    }

    /// <summary>
    /// Translate a PostgreSQL <c>REGEXP_REPLACE</c> replacement string into .NET
    /// substitution syntax: <c>\1</c>…<c>\9</c> → <c>$1</c>…<c>$9</c>, <c>\&amp;</c>
    /// (whole match) → <c>$0</c>, <c>\\</c> → <c>\</c>; a literal <c>$</c> is
    /// escaped to <c>$$</c> so .NET does not read it as a group reference.
    /// </summary>
    public static string TranslateReplacement(string replacement)
    {
        var sb = new StringBuilder(replacement.Length + 4);
        for (var i = 0; i < replacement.Length; i++)
        {
            var ch = replacement[i];
            if (ch == '$')
            {
                sb.Append("$$");
                continue;
            }

            if (ch == '\\')
            {
                if (i + 1 >= replacement.Length)
                {
                    sb.Append('\\');
                    break;
                }

                var next = replacement[++i];
                if (next is >= '1' and <= '9')
                {
                    sb.Append('$').Append(next);
                }
                else if (next == '&')
                {
                    sb.Append("$0");
                }
                else if (next == '\\')
                {
                    sb.Append('\\');
                }
                else
                {
                    sb.Append(next); // \x → literal x (PostgreSQL leniency)
                }

                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    /// <summary>
    /// The single-character escape carried by an explicit <c>ESCAPE</c> clause:
    /// empty disables escaping (<c>null</c>); anything longer than one .NET char
    /// is an error.
    /// </summary>
    public static char? EscapeCharOf(Utf8String escape)
    {
        var s = escape.ToStringDecoded();
        return s.Length switch
        {
            0 => null,
            1 => s[0],
            _ => throw new FormatException("ESCAPE must be a single-character string"),
        };
    }

    /// <summary>
    /// A case-sensitive LIKE pattern made only of literals and '%': its literal pieces as UTF-8 bytes.
    /// It matches a value that starts with the first piece, ends with the last, and holds the middle
    /// ones in order between them, all compared on bytes. For valid UTF-8 that is exactly what the
    /// regex decides: a UTF-8 encoding can match another only at character boundaries, and the regex
    /// compares characters ordinally. That holds for malformed values too. The decoder restarts at
    /// every byte that isn't a continuation byte, so a valid piece found in the bytes decodes to the
    /// same characters, and a malformed run decodes to U+FFFD, which no piece contains. The exception
    /// is a pattern with U+FFFD in it: then a malformed value goes to the regex, which sees its bad
    /// bytes as U+FFFD. ('_' is one UTF-16 unit to the regex, so a pattern with '_' isn't here.)
    /// </summary>
    internal sealed class LiteralLikePattern
    {
        private readonly byte[][] _pieces;   // the pattern split at each '%' (so one piece: no '%')
        private readonly Regex _fallback;
        private readonly bool _hasReplacementChar;

        internal LiteralLikePattern(byte[][] pieces, Regex fallback, bool hasReplacementChar)
        {
            _pieces = pieces;
            _fallback = fallback;
            _hasReplacementChar = hasReplacementChar;
        }

        public bool IsMatch(Utf8String value)
        {
            var s = value.Span;
            if (_hasReplacementChar && !System.Text.Unicode.Utf8.IsValid(s))
            {
                return SqlBuiltinRuntime.IsMatchDecoded(_fallback, value);
            }

            if (_pieces.Length == 1)
            {
                return s.SequenceEqual(_pieces[0]);
            }

            var first = _pieces[0];
            var last = _pieces[^1];
            if (s.Length < first.Length + last.Length || !s.StartsWith(first) || !s.EndsWith(last))
            {
                return false;
            }

            var rest = s[first.Length..^last.Length];
            for (var i = 1; i < _pieces.Length - 1; i++)
            {
                var at = rest.IndexOf(_pieces[i]);
                if (at < 0)
                {
                    return false;
                }

                rest = rest[(at + _pieces[i].Length)..];
            }

            return true;
        }
    }

    /// <summary>The byte matcher for <paramref name="pattern"/>, or null when it has a '_' (or ends
    /// in the escape character, an error the regex reports).</summary>
    internal static LiteralLikePattern? LiteralLike(string pattern, char? escape, Regex fallback)
    {
        var pieces = new List<byte[]>();
        var piece = new StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            var ch = pattern[i];
            if (escape is char e && ch == e)
            {
                if (++i >= pattern.Length)
                {
                    return null;
                }

                piece.Append(pattern[i]);
                continue;
            }

            switch (ch)
            {
                case '_':
                    return null;
                case '%':
                    pieces.Add(Encoding.UTF8.GetBytes(piece.ToString()));
                    piece.Clear();
                    break;
                default:
                    piece.Append(ch);
                    break;
            }
        }

        pieces.Add(Encoding.UTF8.GetBytes(piece.ToString()));
        return new LiteralLikePattern([.. pieces], fallback, pattern.Contains('\uFFFD'));
    }

    private static Regex Build(string pattern, char? escape, bool caseInsensitive, bool similar)
    {
        var body = similar ? TranslateSimilar(pattern, escape) : TranslateLike(pattern, escape);
        var options = RegexOptions.Singleline | RegexOptions.CultureInvariant;
        if (caseInsensitive)
        {
            options |= RegexOptions.IgnoreCase;
        }

        return new Regex(@"\A(?:" + body + @")\z", options);
    }

    private static string TranslateLike(string pattern, char? escape)
    {
        var sb = new StringBuilder(pattern.Length + 8);
        for (var i = 0; i < pattern.Length; i++)
        {
            var ch = pattern[i];
            if (escape is char e && ch == e)
            {
                i++;
                if (i >= pattern.Length)
                {
                    throw new FormatException("LIKE pattern may not end with the escape character");
                }

                sb.Append(Regex.Escape(pattern[i].ToString()));
                continue;
            }

            switch (ch)
            {
                case '%': sb.Append(".*"); break;
                case '_': sb.Append('.'); break;
                default: sb.Append(Regex.Escape(ch.ToString())); break;
            }
        }

        return sb.ToString();
    }

    private static string TranslateSimilar(string pattern, char? escape)
    {
        var sb = new StringBuilder(pattern.Length + 8);
        var inBracket = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var ch = pattern[i];
            if (escape is char e && ch == e)
            {
                i++;
                if (i >= pattern.Length)
                {
                    throw new FormatException("SIMILAR TO pattern may not end with the escape character");
                }

                sb.Append(Regex.Escape(pattern[i].ToString()));
                continue;
            }

            if (inBracket)
            {
                // Bracket expressions pass through to .NET verbatim until ']'.
                sb.Append(ch);
                if (ch == ']')
                {
                    inBracket = false;
                }

                continue;
            }

            switch (ch)
            {
                case '%': sb.Append(".*"); break;
                case '_': sb.Append('.'); break;
                case '[': sb.Append('['); inBracket = true; break;

                // SQL-regex metacharacters that coincide with .NET's.
                case '|':
                case '*':
                case '+':
                case '?':
                case '(':
                case ')':
                case '{':
                case '}':
                    sb.Append(ch);
                    break;

                // Everything else — including '.', '^', '$', '\' — is literal.
                default:
                    sb.Append(Regex.Escape(ch.ToString()));
                    break;
            }
        }

        if (inBracket)
        {
            throw new FormatException("SIMILAR TO pattern has an unterminated bracket expression");
        }

        return sb.ToString();
    }
}
