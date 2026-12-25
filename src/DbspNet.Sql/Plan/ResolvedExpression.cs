// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Generic;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// A fully name- and type-resolved scalar expression. Column references have
/// been replaced by positional <see cref="ResolvedColumn"/>s; every node
/// carries its inferred <see cref="SqlType"/>. The expression compiler
/// (<c>DbspNet.Sql.Expressions.ExpressionCompiler</c>) walks this tree and
/// emits a <see cref="System.Linq.Expressions.LambdaExpression"/>.
/// </summary>
public abstract record ResolvedExpression(SqlType Type);

public sealed record ResolvedLiteral(LiteralKind Kind, object? Value, SqlType Type) : ResolvedExpression(Type);

public sealed record ResolvedColumn(int Index, SqlType Type) : ResolvedExpression(Type);

/// <summary>
/// A reference to an outer-scope column from inside a correlated subquery.
/// Produced by <see cref="Resolver.ResolveColumn"/> when an identifier misses
/// in the inner schema but hits in an enclosing <c>outerSchema</c>.
/// </summary>
/// <remarks>
/// The decorrelator (see <c>Resolver.LiftInSubqueryToSemiJoin</c>) walks the
/// resolved subquery plan, collects every <see cref="ResolvedCorrelationRef"/>,
/// and rewrites the plan to lift each correlation into an equi-join key
/// against the outer relation. By the time PlanToCircuit sees the plan,
/// every correlation ref has been eliminated; the expression compilers
/// throw if one survives — a defensive invariant.
/// </remarks>
public sealed record ResolvedCorrelationRef(int OuterIndex, SqlType Type)
    : ResolvedExpression(Type);

/// <summary>
/// DuckDB's lambda (docs/design-lambdas.md), as an argument of a lambda function (<c>list_transform</c>,
/// <c>list_filter</c>, <c>list_reduce</c>, <c>invoke</c>, a list comprehension), never a value of its own: its
/// parameters' types and its <see cref="Body"/>, whose <see cref="ResolvedExpression.Type"/> is its own. The body reads
/// the row's columns as any expression does (<see cref="ResolvedColumn"/>, <see cref="ResolvedCorrelationRef"/>), so
/// whatever renumbers, collects or substitutes the columns of an expression does so inside it too; it reads its
/// parameters and those of the lambdas around it as <see cref="ResolvedLambdaParameter"/>s, which are never columns.
/// </summary>
public sealed record ResolvedLambda(IReadOnlyList<SqlType> Parameters, ResolvedExpression Body, SqlType Type)
    : ResolvedExpression(Type);

/// <summary>
/// A lambda's parameter in its body: <see cref="Depth"/> counts the lambdas between the reference and the one that
/// binds it (0 for the innermost around the reference), <see cref="Index"/> is the parameter's position in that
/// lambda. The numbering is relative, so a lambda means the same wherever an expression holding it is moved.
/// </summary>
public sealed record ResolvedLambdaParameter(int Depth, int Index, SqlType Type) : ResolvedExpression(Type);

public sealed record ResolvedBinary(
    BinaryOperator Operator,
    ResolvedExpression Left,
    ResolvedExpression Right,
    SqlType Type) : ResolvedExpression(Type)
{
    /// <summary>
    /// A DECIMAL division cuts its quotient to the result scale toward zero, rather than
    /// half-even (<see cref="SqlDialect.Feldera"/>). Captured from the dialect in force
    /// when the node is built, which is during resolve. Ignored for any other operator or
    /// result type. A rewriter that rebuilds the node must use <c>with</c> to keep it.
    /// </summary>
    public bool DecimalDivisionTowardZero { get; init; } = SqlDialectMode.IsFeldera;

    /// <summary>
    /// <c>DIV_NULL(a, b)</c>, Feldera's: the division is NULL where it would raise an arithmetic
    /// error (a zero divisor, or a quotient past the result type). Only the division's own error:
    /// the operands are evaluated outside it, so an error inside one still raises. A rewriter
    /// that rebuilds the node must use <c>with</c> to keep it.
    /// </summary>
    public bool NullOnArithmeticError { get; init; }

    /// <summary>
    /// DuckDB's division (<see cref="SqlDialect.DuckDb"/>; decided with the user on 2026-12-20): the expression as
    /// DuckDB's error prints it, set by the resolver on <c>//</c>, on <c>%</c> other than of a REAL or DOUBLE, and on an
    /// INTERVAL's <c>/</c>; null on every other node, the <c>/</c> of numbers among them (DuckDB's is a DOUBLE or REAL
    /// division, ±Infinity or NaN by zero). Where set, a zero divisor raises
    /// <see cref="DivideByZeroException"/> <c>Division by zero in expression (x // y).</c>, of a DOUBLE or REAL too;
    /// an integer's <c>MIN // -1</c> raises <see cref="OverflowException"/> <c>Overflow in division of MIN / -1</c> and
    /// its <c>MIN % -1</c> is 0. Both expression compilers call <c>DuckDbDivision</c>. A rewriter that rebuilds the
    /// node must use <c>with</c> to keep it.
    /// </summary>
    public string? DuckDbDivision { get; init; }

    /// <summary>
    /// A comparison the parser made of <c>[NOT] BETWEEN</c> (<c>BinaryExpression.Between</c>). DuckDB keeps a BETWEEN
    /// whole, and its <c>NotNullExpressionAnalyzer</c> takes no BETWEEN as a proof that its operand is not NULL, so the
    /// resolver's mirror of it (<c>Resolver.MarkDuckDbAverages</c>) skips the comparison. Read only there, during
    /// resolve; a rewriter may drop it.
    /// </summary>
    public bool DuckDbBetween { get; init; }
}

public sealed record ResolvedUnary(
    UnaryOperator Operator,
    ResolvedExpression Operand,
    SqlType Type) : ResolvedExpression(Type);

public sealed record ResolvedIsNull(ResolvedExpression Operand, bool Negated, SqlType Type) : ResolvedExpression(Type);

public sealed record ResolvedCast(ResolvedExpression Operand, SqlType Type, bool Safe = false) : ResolvedExpression(Type)
{
    /// <summary>
    /// A numeric-to-TIMESTAMP cast reads its operand as milliseconds since the epoch,
    /// not microseconds (<see cref="SqlDialect.Feldera"/>). Captured from the dialect
    /// in force when the node is built, which is during resolve. Ignored for any other
    /// cast. A rewriter that rebuilds the node must use <c>with</c> to keep it.
    /// </summary>
    public bool NumericEpochMillis { get; init; } = SqlDialectMode.IsFeldera;

    /// <summary>
    /// A cast written to SMALLINT (16) or TINYINT (8), which are stored as INTEGER: the result
    /// is range-checked to that width, and a value outside it is an <see cref="OverflowException"/>.
    /// 64 for a cast written to UBIGINT, stored as HUGEINT: the result is range-checked to 0 to 2^64 - 1,
    /// with DuckDB's message. 0 for every other cast. A rewriter that rebuilds the node must use <c>with</c>
    /// to keep it.
    /// </summary>
    public int NarrowIntegerBits { get; init; }

    /// <summary>
    /// The range checks of the parts of a cast to a LIST or a STRUCT, whose elements or fields are SMALLINT, TINYINT
    /// or UBIGINT (2026-12-21): the <see cref="NarrowIntegerBits"/> of each part, written <c>[e]</c> for a list's element
    /// and <c>{f1,f2}</c> for a struct's fields in order, so <c>CAST(x AS STRUCT(a UBIGINT, b SMALLINT[]))</c> is
    /// <c>{64,[16]}</c> (<see cref="TypeInference.NestedNarrowing"/>); null where no part has one. The compiler gives
    /// each part's cast its share. A rewriter that rebuilds the node must use <c>with</c> to keep it.
    /// </summary>
    public string? NestedNarrowing { get; init; }

    /// <summary>
    /// A VARCHAR-to-integer cast accepts only an optionally signed run of digits, with ASCII
    /// whitespace around it, as Feldera's sqllib does (<see cref="SqlDialect.Feldera"/>); a
    /// fraction or an exponent is a <see cref="FormatException"/>. Otherwise (the default
    /// dialect) the text is read as a number and rounded half away from zero (<c>'12.5'</c> is 13,
    /// <c>'-12.5'</c> is -13), as DuckDB does. Captured
    /// from the dialect in force during resolve, like <see cref="NumericEpochMillis"/>.
    /// </summary>
    public bool StrictIntegerText { get; init; } = SqlDialectMode.IsFeldera;

    /// <summary>
    /// A DOUBLE-, REAL- or BOOLEAN-to-VARCHAR cast writes the text as DuckDB does (<see cref="SqlDialect.DuckDb"/>:
    /// <c>FloatText.FormatDuckDb</c>, <c>true</c> and <c>false</c>) rather than as Feldera does. Captured from the
    /// dialect in force during resolve, like <see cref="NumericEpochMillis"/>.
    /// </summary>
    public bool DuckDbText { get; init; } = SqlDialectMode.IsDuckDb;

    /// <summary>
    /// A cast the resolver put in to a comparison's common type, not one written (2026-12-21). It changes no value:
    /// only the resolver's mirror of DuckDB's AVG decision (<c>Resolver.MarkDuckDbAverages</c>) reads it, to tell its
    /// own common type, which DuckDB's binder may choose otherwise, from a user's cast, which DuckDB keeps. Read only
    /// there, during resolve; a rewriter may drop it.
    /// </summary>
    public bool Coercion { get; init; }

    /// <summary>
    /// A DECIMAL-to-DOUBLE or REAL cast divides the mantissa, as a double, by 10^scale, and a
    /// REAL rounds that quotient again, as Feldera's <c>fxp</c> does (<see cref="SqlDialect.Feldera"/>).
    /// Otherwise (the default dialect) the result is the DOUBLE or REAL nearest the decimal's value,
    /// rounded once, as in PostgreSQL and DuckDB. Captured from the dialect in force during resolve,
    /// like <see cref="NumericEpochMillis"/>.
    /// </summary>
    public bool DecimalToFloatByDivision { get; init; } = SqlDialectMode.IsFeldera;
}

/// <summary>
/// A scalar (non-aggregate) function call: <c>COALESCE</c> in v1. The
/// function name has been lower-cased.
/// </summary>
public sealed record ResolvedFunctionCall(
    string FunctionName,
    IReadOnlyList<ResolvedExpression> Arguments,
    SqlType Type) : ResolvedExpression(Type)
{
    /// <summary>
    /// The <see cref="SqlDialect"/> whose rule this call follows, for a function whose meaning
    /// depends on it; <see cref="SqlDialect.Default"/> for every other call. Set explicitly by the
    /// function's resolve, never taken from the thread's dialect: today only the three-argument
    /// <c>REGEXP_REPLACE</c> under <see cref="SqlDialect.Feldera"/> sets it. Both expression
    /// compilers read it from the plan. A rewriter that rebuilds the node must use <c>with</c>
    /// to keep it.
    /// </summary>
    public SqlDialect Dialect { get; init; }

    /// <summary>
    /// A <c>COALESCE(b, false)</c> or <c>COALESCE(b, true)</c> the parser wrote for <c>b IS TRUE</c> or, under NOT, for
    /// <c>b IS FALSE</c> (<c>FunctionCallExpression.TruthTest</c>), not one written: DuckDB reads such a test of a
    /// comparison at a filter's root as the comparison or its negation, which the resolver's mirror of DuckDB's AVG
    /// decision follows (<c>Resolver.MarkDuckDbAverages</c>). The same value either way; read only there, during resolve.
    /// </summary>
    public bool DuckDbTruthTest { get; init; }
}

/// <summary>
/// <c>probe [NOT] IN (v1, ..., vN)</c> — literal-list form. Probe and every
/// value have been promoted to the same common comparable type by the
/// resolver; equality at compile time is on that common type. Three-valued
/// NULL semantics; see <see cref="DbspNet.Sql.Parser.Ast.InListExpression"/>
/// for the algebra.
/// </summary>
public sealed record ResolvedInList(
    ResolvedExpression Probe,
    IReadOnlyList<ResolvedExpression> Values,
    bool IsNegated,
    SqlType Type) : ResolvedExpression(Type);

/// <summary>
/// A single resolved <c>WHEN <see cref="Condition"/> THEN <see cref="Result"/></c>
/// arm. <see cref="Condition"/> is always BOOLEAN; <see cref="Result"/> has
/// been cast to the CASE expression's common result type.
/// </summary>
public sealed record ResolvedCaseClause(ResolvedExpression Condition, ResolvedExpression Result);

/// <summary>
/// <c>CASE WHEN … THEN … [ELSE …] END</c> — searched form (the resolver
/// only ever sees the searched shape; see
/// <see cref="DbspNet.Sql.Parser.Ast.CaseExpression"/>). Every
/// <see cref="ResolvedCaseClause.Result"/> and the
/// <see cref="ElseResult"/> have been promoted to the same
/// <see cref="ResolvedExpression.Type"/> via
/// <see cref="TypeInference.CommonComparableType"/>. The type is nullable
/// when <see cref="ElseResult"/> is absent (an unmatched CASE yields NULL)
/// or when any branch is nullable. An arm is taken iff its condition is a
/// definite TRUE; evaluation is lazy and left-to-right.
/// </summary>
public sealed record ResolvedCaseWhen(
    IReadOnlyList<ResolvedCaseClause> Whens,
    ResolvedExpression? ElseResult,
    SqlType Type) : ResolvedExpression(Type);
