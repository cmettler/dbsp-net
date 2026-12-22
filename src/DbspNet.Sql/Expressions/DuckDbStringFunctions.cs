// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// <c>STRLEN(s)</c>, DuckDB's number of UTF-8 bytes of a string (<c>strlen('🦆')</c> is 4): a BIGINT under
/// <see cref="SqlDialect.DuckDb"/>, an INTEGER otherwise, as <c>LENGTH</c> is typed
/// (<see cref="BuiltinScalarFunctions.DuckDbBigint"/>). NULL gives NULL.
/// </summary>
internal sealed class StrlenFunction : IScalarFunction
{
    private static readonly System.Reflection.PropertyInfo ByteLength =
        typeof(Utf8String).GetProperty(nameof(Utf8String.ByteLength))!;

    public string Name => "strlen";

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        BuiltinScalarFunctions.RequireArity(Name, args, 1);
        BuiltinScalarFunctions.RequireString(Name, args[0]);
        return new ResolvedFunctionCall(Name, args, BuiltinScalarFunctions.DuckDbBigint(args[0].Type.Nullable));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        BuiltinScalarFunctions.NullPropagatingUnary(
            BuiltinScalarFunctions.CompileArgs(fn, buildArg)[0], typeof(Utf8String),
            s => BuiltinScalarFunctions.WidenCount(Expression.Property(s, ByteLength), fn.Type));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) =>
        TypedExpressionCompiler.PropagateUnary(t[0], v => BuiltinScalarFunctions.WidenCount(Expression.Property(v, ByteLength), fn.Type));
}

/// <summary>
/// <c>LEFT(s, n)</c> and <c>RIGHT(s, n)</c>, DuckDB's: the first (last) <c>n</c> characters (code points) of
/// <c>s</c>, all of it where it has fewer; a negative <c>n</c> all but the last (first) <c>-n</c>, nothing where it
/// has fewer. <c>n</c> is an INTEGER or BIGINT; a VARCHAR, NULL where either is NULL.
/// </summary>
internal sealed class LeftRightFunction(string name, bool left) : IScalarFunction
{
    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        BuiltinScalarFunctions.RequireArity(Name, args, 2);
        BuiltinScalarFunctions.RequireString(Name, args[0]);
        BuiltinScalarFunctions.RequireInteger(Name, args[1]);
        return new ResolvedFunctionCall(Name, args, new SqlVarcharType(null, BuiltinScalarFunctions.AnyNullable(args)));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg)
    {
        var c = BuiltinScalarFunctions.CompileArgs(fn, buildArg);
        return Expression.Call(
            typeof(DuckDbStringRuntime).GetMethod(left ? nameof(DuckDbStringRuntime.Left) : nameof(DuckDbStringRuntime.Right))!,
            c[0], c[1]);
    }

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>
/// <c>SECOND(x)</c>, DuckDB's: the seconds of a TIMESTAMP's or TIME's minute (0 to 59), 0 of a DATE, of an INTERVAL its
/// microseconds within a minute in whole seconds, the sign kept (<c>second(INTERVAL '-90' SECOND)</c> is -30); a BIGINT
/// in every dialect, NULL for NULL. DbspNet's INTERVAL holds its days in its microseconds, a multiple of a minute, so an
/// interval whose days and time have opposite signs (which DbspNet cannot write) would differ.
/// </summary>
internal sealed class SecondFunction : IScalarFunction
{
    public string Name => "second";

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        BuiltinScalarFunctions.RequireArity(Name, args, 1);
        if (args[0].Type is not (SqlTimestampType or SqlTimeType or SqlDateType or SqlIntervalType))
        {
            throw new ResolveException($"SECOND requires a DATE, TIME, TIMESTAMP or INTERVAL argument, got {args[0].Type.Display}");
        }

        return new ResolvedFunctionCall(Name, args, new SqlBigintType(args[0].Type.Nullable));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(DuckDbStringRuntime).GetMethod(nameof(DuckDbStringRuntime.Second))!,
            BuiltinScalarFunctions.CompileArgs(fn, buildArg)[0]);

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>The runtimes of <see cref="LeftRightFunction"/> and <see cref="SecondFunction"/> (boxed values).</summary>
internal static class DuckDbStringRuntime
{
    public static object? Left(object? s, object? n) =>
        s is null || n is null ? null : LeftCore((Utf8String)s, Count(n));

    public static object? Right(object? s, object? n) =>
        s is null || n is null ? null : RightCore((Utf8String)s, Count(n));

    /// <summary>DuckDB's <c>LeftScalarFunction</c>: the first <paramref name="n"/> code points, or all but the last
    /// <c>-n</c>; more than 2^32 - 1 is past DuckDB's substring range, its error.</summary>
    internal static Utf8String LeftCore(Utf8String s, long n)
    {
        if (n > uint.MaxValue)
        {
            throw new OverflowException("Substring length outside of supported range (> 4294967295)");
        }

        long characters = s.CodePointCount();
        return Slice(s, 0, n >= 0 ? Math.Min(n, characters) : Math.Max(0, characters + n));
    }

    /// <summary>DuckDB's <c>RightScalarFunction</c>: the last <paramref name="n"/> code points, or all but the first
    /// <c>-n</c> (DuckDB's <c>num - min(num, -n)</c>, nothing for the least BIGINT, here without negating it).</summary>
    internal static Utf8String RightCore(Utf8String s, long n)
    {
        long characters = s.CodePointCount();
        var length = n >= 0 ? Math.Min(characters, n) : Math.Max(0, characters + n);
        return Slice(s, characters - length, length);
    }

    /// <summary>The <paramref name="length"/> code points of <paramref name="s"/> from the one at <paramref name="start"/>
    /// (both within it).</summary>
    private static Utf8String Slice(Utf8String s, long start, long length)
    {
        var bytes = s.Span;
        var from = ByteOffset(bytes, start);
        var to = ByteOffset(bytes, start + length);
        return from == 0 && to == bytes.Length ? s : Utf8String.FromBytes(s.Memory[from..to]);
    }

    /// <summary>The byte at which code point <paramref name="index"/> starts, the length past the last one.</summary>
    private static int ByteOffset(ReadOnlySpan<byte> bytes, long index)
    {
        var seen = -1L;
        for (var i = 0; i < bytes.Length; i++)
        {
            if ((bytes[i] & 0xC0) != 0x80 && ++seen == index)
            {
                return i;
            }
        }

        return bytes.Length;
    }

    private static long Count(object n) => n switch
    {
        int i => i,
        long l => l,
        _ => Convert.ToInt64(n, System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>DuckDB's <c>second</c> (<see cref="SecondFunction"/>).</summary>
    public static object? Second(object? value) => value switch
    {
        null => null,
        Timestamp ts => (long)ts.ToDateTime().Second,
        Time64 t => t.Microseconds % 60_000_000 / 1_000_000,
        Date32 => 0L,
        Interval iv => iv.Micros % 60_000_000 / 1_000_000,
        _ => throw new InvalidOperationException($"SECOND: unsupported value {value.GetType().Name}"),
    };
}
