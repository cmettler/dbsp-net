// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text;
using Clast.DatabaseDecimal.Values;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// DuckDB 2.0.1's division under <see cref="SqlDialect.DuckDb"/> (decided with the user on 2026-12-20; see
/// <see cref="SqlDialect"/>'s remarks): <c>/</c>, <c>//</c> and <c>%</c> typed as DuckDB types them, and the expression
/// its division-by-zero error names (<see cref="ResolvedBinary.DuckDbDivision"/>).
/// </summary>
public sealed partial class Resolver
{
    /// <summary>
    /// <paramref name="op"/> (<c>/</c>, <c>//</c> or <c>%</c>) of two numbers as DuckDB 2.0.1 types it:
    /// <list type="bullet">
    /// <item><description><c>/</c> divides floating-point numbers, REALs where a REAL meets no DOUBLE and DOUBLEs
    /// otherwise, each operand cast to that type; a zero divisor gives ±Infinity or NaN.</description></item>
    /// <item><description><c>//</c> of integers (INTEGER, BIGINT, HUGEINT) is their quotient in their common type,
    /// truncated toward zero; of other numbers the quotient <c>/</c> gives, not its floor, but a zero divisor
    /// raises.</description></item>
    /// <item><description><c>%</c> of integers is their remainder in their common type; of a REAL or a DOUBLE, IEEE's
    /// (NaN by zero); of DECIMALs (and integers with them) a <c>DECIMAL(w, s)</c> (<see cref="DuckDbRemainderWidth"/>),
    /// exact, and where w would pass 38 the remainder of the two read as DOUBLEs, a zero divisor raising.</description></item>
    /// </list>
    /// Where a zero divisor raises, the node carries the expression's text (<see cref="DuckDbDivisionText"/>).
    /// </summary>
    private static ResolvedExpression ResolveDuckDbDivision(
        BinaryOperator op, ResolvedExpression left, ResolvedExpression right, BinaryExpression source)
    {
        // Numbers or untyped NULLs: the common type raises the usual error for anything else.
        var common = TypeInference.CommonNumericType(left.Type, right.Type);
        var nullable = left.Type.Nullable || right.Type.Nullable;
        var floating = left.Type is SqlDoubleType || right.Type is SqlDoubleType ? new SqlDoubleType(nullable)
            : left.Type is SqlRealType || right.Type is SqlRealType ? (SqlType)new SqlRealType(nullable)
            : null;
        static bool IntegerOrNull(SqlType t) => t is SqlIntegerType or SqlBigintType or SqlHugeintType or SqlNullType;
        SqlType? integer = IntegerOrNull(left.Type) && IntegerOrNull(right.Type)
            ? common is SqlNullType ? new SqlBigintType(true) : common
            : null;

        ResolvedExpression Both(BinaryOperator resolved, SqlType type, bool raises) =>
            new ResolvedBinary(resolved, MaybeCast(left, type), MaybeCast(right, type), type)
            {
                DuckDbDivision = raises ? DuckDbDivisionText(source, left, type, right, type) : null,
            };

        switch (op)
        {
            case BinaryOperator.Divide:
                return Both(BinaryOperator.Divide, floating ?? new SqlDoubleType(nullable), raises: false);
            case BinaryOperator.IntegerDivide:
                return Both(BinaryOperator.Divide, integer ?? floating ?? new SqlDoubleType(nullable), raises: true);
        }

        if (integer is not null)
        {
            return Both(BinaryOperator.Modulo, integer, raises: true);
        }

        if (floating is not null)
        {
            return Both(BinaryOperator.Modulo, floating, raises: false);
        }

        // DECIMALs, or a DECIMAL and an integer.
        var width = DuckDbRemainderWidth(left, source.Left, right, source.Right, out var scale);
        if (width > 38)
        {
            return Both(BinaryOperator.Modulo, new SqlDoubleType(nullable), raises: true);
        }

        // The operands keep their types: the decimal kernels rescale them, and a HUGEINT's remainder with a DECIMAL of
        // scale 0 (a DECIMAL(38, 0)) is exact, 39 digits included.
        var result = new SqlDecimalType(width, scale, nullable);
        return new ResolvedBinary(BinaryOperator.Modulo, left, right, result)
        {
            DuckDbDivision = DuckDbDivisionText(
                source,
                left, DuckDbCastsDecimal(left, source.Left, result) ? result : null,
                right, DuckDbCastsDecimal(right, source.Right, result) ? result : null),
        };
    }

    /// <summary>
    /// The width of DuckDB's remainder of DECIMALs (<c>DecimalArithmeticResultType</c> for a modulo): the larger of
    /// the largest scale plus the most digits before the point and the widest operand. An integer counts as
    /// <c>DECIMAL(10, 0)</c>, a BIGINT as <c>DECIMAL(19, 0)</c> and a HUGEINT as <c>DECIMAL(38, 0)</c>, a decimal
    /// literal as <c>DECIMAL(digits, scale)</c>, its digits as written, as DuckDB types it (DbspNet types it
    /// <c>DECIMAL(38, s)</c> elsewhere). An untyped NULL counts as the other operand.
    /// </summary>
    private static int DuckDbRemainderWidth(
        ResolvedExpression left, Expression leftAst, ResolvedExpression right, Expression rightAst, out int scale)
    {
        var (lw, ls) = DuckDbDecimalOf(left, leftAst) ?? DuckDbDecimalOf(right, rightAst)!.Value;
        var (rw, rs) = DuckDbDecimalOf(right, rightAst) ?? (lw, ls);
        scale = Math.Max(ls, rs);
        return Math.Max(scale + Math.Max(lw - ls, rw - rs), Math.Max(lw, rw));
    }

    /// <summary>An operand's width and scale as DuckDB's decimal arithmetic reads them; null for an untyped NULL.</summary>
    private static (int Width, int Scale)? DuckDbDecimalOf(ResolvedExpression operand, Expression ast) => operand.Type switch
    {
        SqlDecimalType d => DecimalLiteralOf(ast) is { } literal ? (Math.Max(literal.DecimalDigits, literal.DecimalScale), d.Scale) : (d.Precision, d.Scale),
        SqlIntegerType => (10, 0),
        SqlBigintType => (19, 0),
        SqlHugeintType => (38, 0),
        _ => null,
    };

    /// <summary>A decimal literal, negated or not, as written.</summary>
    private static LiteralExpression? DecimalLiteralOf(Expression ast) => ast switch
    {
        LiteralExpression { Kind: LiteralKind.Decimal, IntegerText: false } literal => literal,
        UnaryExpression { Operator: UnaryOperator.Negate } negated => DecimalLiteralOf(negated.Operand),
        _ => null,
    };

    /// <summary>
    /// Whether DuckDB casts a remainder's operand to the result type <paramref name="result"/> (as its error then
    /// prints it): unless its scale and its storage (16, 32, 64 or 128 bits, by width) are the result's.
    /// </summary>
    private static bool DuckDbCastsDecimal(ResolvedExpression operand, Expression ast, SqlDecimalType result)
    {
        static int Storage(int width) => width <= 4 ? 16 : width <= 9 ? 32 : width <= 18 ? 64 : 128;
        return operand.Type switch
        {
            SqlIntegerType => true,
            SqlBigintType => Storage(result.Precision) != 64 || result.Scale != 0,
            SqlHugeintType => result.Scale != 0,
            SqlDecimalType => DuckDbDecimalOf(operand, ast) is var (w, s) && (s != result.Scale || Storage(w) != Storage(result.Precision)),
            _ => false,
        };
    }

    /// <summary>
    /// The text of <paramref name="source"/> as DuckDB's division-by-zero error prints its bound expression:
    /// <c>(l // r)</c>, an operand DuckDB casts as <c>CAST(x AS DOUBLE)</c> (<paramref name="leftCast"/>,
    /// <paramref name="rightCast"/>: the type it is cast to, or null), a constant folded into its value of that type
    /// (<c>7.5 // 0</c> is <c>(7.5 // 0.0)</c>), a column by its name, a function as <c>name(args)</c>. Close to DuckDB's,
    /// not always equal: DuckDB folds every constant expression and prints its binder's view of the rest.
    /// </summary>
    private static string DuckDbDivisionText(
        BinaryExpression source, ResolvedExpression left, SqlType? leftCast, ResolvedExpression right, SqlType? rightCast) =>
        $"({DuckDbOperandText(source.Left, left, leftCast)} {OperatorText(source.Operator)} {DuckDbOperandText(source.Right, right, rightCast)})";

    private static string DuckDbOperandText(Expression ast, ResolvedExpression operand, SqlType? cast)
    {
        var target = cast is null || SameTypeIgnoringNullable(operand.Type, cast) || operand.Type is SqlNullType ? null : cast;
        if (DuckDbConstant(ast) is { } constant)
        {
            return DuckDbConstantText(constant, target ?? operand.Type);
        }

        var text = DuckDbText(ast);
        return target is null ? text : $"CAST({text} AS {DuckDbTypeName(target)})";
    }

    /// <summary>A numeric constant, negated or not: its mantissa and scale, or its DOUBLE for a float literal.</summary>
    private readonly record struct NumericConstant(Int128 Mantissa, int Scale, double? Float);

    /// <summary>
    /// A numeric literal, negated or cast, as DuckDB folds it before it prints it: a cast that keeps its value (an
    /// integer to an integer type or a DECIMAL, a decimal to a DECIMAL of no smaller scale) or reads it as a DOUBLE.
    /// Null for anything else, which prints as written.
    /// </summary>
    private static NumericConstant? DuckDbConstant(Expression ast) => ast switch
    {
        LiteralExpression { Kind: LiteralKind.Integer, Value: long v } => new NumericConstant(v, 0, null),
        LiteralExpression { Kind: LiteralKind.Decimal, Value: Decimal128 d } literal => new NumericConstant(d.Mantissa, literal.IntegerText ? 0 : literal.DecimalScale, null),
        LiteralExpression { Kind: LiteralKind.Float, Value: double f } => new NumericConstant(0, 0, f),
        UnaryExpression { Operator: UnaryOperator.Negate } negated when DuckDbConstant(negated.Operand) is { } c =>
            new NumericConstant(-c.Mantissa, c.Scale, -c.Float),
        CastExpression { Safe: false } cast when DuckDbConstant(cast.Operand) is { } c => DuckDbCast(c, cast.TargetType),
        _ => null,
    };

    private static NumericConstant? DuckDbCast(NumericConstant c, SqlTypeSpec spec)
    {
        SqlType type;
        try
        {
            type = TypeInference.FromSpec(spec, nullable: true);
        }
        catch (ResolveException)
        {
            return null;
        }

        return (type, c.Float) switch
        {
            (SqlIntegerType or SqlBigintType or SqlHugeintType, null) when c.Scale == 0 => c,
            (SqlDecimalType d, null) when d.Scale >= c.Scale => new NumericConstant(c.Mantissa * Int128Pow10(d.Scale - c.Scale), d.Scale, null),
            (SqlDoubleType, _) => new NumericConstant(0, 0, c.Float ?? DecimalRuntime.ToDouble(new Decimal128(c.Mantissa), c.Scale)),
            _ => null,
        };
    }

    private static string DuckDbConstantText(NumericConstant c, SqlType type)
    {
        double AsDouble() => c.Float ?? DecimalRuntime.ToDouble(new Decimal128(c.Mantissa), c.Scale);
        return type switch
        {
            SqlDoubleType => DuckDbFloatText(AsDouble()),
            SqlRealType => DuckDbFloatText((float)AsDouble()),
            SqlDecimalType d when c.Float is null && d.Scale >= c.Scale => DuckDbDecimalText(c.Mantissa * Int128Pow10(d.Scale - c.Scale), d.Scale),
            _ when c.Float is { } f => DuckDbFloatText(f),
            _ => DuckDbDecimalText(c.Mantissa, c.Scale),
        };
    }

    private static Int128 Int128Pow10(int n)
    {
        Int128 p = 1;
        for (var i = 0; i < n; i++)
        {
            p *= 10;
        }

        return p;
    }

    private static string DuckDbDecimalText(Int128 mantissa, int scale)
    {
        var digits = Int128.Abs(mantissa).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        var sign = mantissa < 0 ? "-" : "";
        return scale == 0 ? sign + digits : $"{sign}{digits[..^scale]}.{digits[^scale..]}";
    }

    private static string DuckDbFloatText(double v)
    {
        Span<byte> buffer = stackalloc byte[64];
        return Encoding.ASCII.GetString(buffer[..FloatText.FormatDuckDb(v, buffer)]);
    }

    private static string DuckDbFloatText(float v)
    {
        Span<byte> buffer = stackalloc byte[64];
        return Encoding.ASCII.GetString(buffer[..FloatText.FormatDuckDb(v, buffer)]);
    }

    private static string DuckDbTypeName(SqlType type) => type switch
    {
        SqlIntegerType => "INTEGER",
        SqlBigintType => "BIGINT",
        SqlHugeintType => "HUGEINT",
        SqlRealType => "FLOAT",
        SqlDoubleType => "DOUBLE",
        _ => type.Name,
    };

    private static string OperatorText(BinaryOperator op) => op switch
    {
        BinaryOperator.Add => "+",
        BinaryOperator.Subtract => "-",
        BinaryOperator.Multiply => "*",
        BinaryOperator.Divide => "/",
        BinaryOperator.IntegerDivide => "//",
        BinaryOperator.Modulo => "%",
        BinaryOperator.Equal => "=",
        BinaryOperator.NotEqual => "!=",
        BinaryOperator.Less => "<",
        BinaryOperator.LessEqual => "<=",
        BinaryOperator.Greater => ">",
        BinaryOperator.GreaterEqual => ">=",
        BinaryOperator.And => "AND",
        _ => "OR",
    };

    /// <summary>An expression as DuckDB prints it bound, as far as its text can tell (see <see cref="DuckDbDivisionText"/>).</summary>
    private static string DuckDbText(Expression ast) => ast switch
    {
        _ when DuckDbConstant(ast) is { } constant => DuckDbConstantText(constant, SqlNullType.Instance),
        ColumnReference c => c.Name,
        LambdaParameterReference p => p.Name,
        LiteralExpression { Kind: LiteralKind.String, Value: string s } => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'",
        LiteralExpression { Kind: LiteralKind.Boolean, Value: bool b } => b ? "true" : "false",
        LiteralExpression => "NULL",
        UnaryExpression { Operator: UnaryOperator.Negate } u => $"-({DuckDbText(u.Operand)})",
        UnaryExpression u => $"(NOT {DuckDbText(u.Operand)})",
        BinaryExpression b => $"({DuckDbText(b.Left)} {OperatorText(b.Operator)} {DuckDbText(b.Right)})",
        CastExpression c => $"{(c.Safe ? "TRY_CAST" : "CAST")}({DuckDbText(c.Operand)} AS {DuckDbTypeName(c.TargetType)})",
        FunctionCallExpression { IsStar: true } => "count_star()",
        FunctionCallExpression f => $"{f.FunctionName}({(f.Distinct ? "DISTINCT " : "")}{string.Join(", ", f.Arguments.Select(DuckDbText))})",
        IsNullExpression n => $"({DuckDbText(n.Operand)} IS {(n.Negated ? "NOT " : "")}NULL)",
        CaseExpression c => "CASE " + string.Concat(c.Whens.Select(w => $" WHEN ({DuckDbText(w.Condition)}) THEN ({DuckDbText(w.Result)})"))
            + (c.ElseResult is null ? "" : $" ELSE ({DuckDbText(c.ElseResult)})") + " END",
        _ => "(...)",
    };

    private static string DuckDbTypeName(SqlTypeSpec spec)
    {
        try
        {
            return DuckDbTypeName(TypeInference.FromSpec(spec, nullable: true));
        }
        catch (ResolveException)
        {
            return spec.Name.ToUpperInvariant();
        }
    }
}
