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

        // DECIMALs, or a DECIMAL and an integer. With an untyped NULL DuckDB folds the call to a NULL of no type (its
        // DECIMAL remainder has no return type before its operands have one), the other operand not evaluated.
        if (left.Type is SqlNullType || right.Type is SqlNullType)
        {
            return new ResolvedLiteral(LiteralKind.Null, null, SqlNullType.Instance);
        }

        var width = DuckDbRemainderWidth(left, source.Left, right, source.Right, out var scale, out var duckDbs);
        if (width > 38)
        {
            if (duckDbs)
            {
                return Both(BinaryOperator.Modulo, new SqlDoubleType(nullable), raises: true);
            }

            // Past 38 only by DbspNet's widths, which can be wider than DuckDB's (a decimal literal is a DECIMAL(38, s)
            // here, and so is much computed from one): DuckDB's remainder may be exact, so it stays exact, in 38 digits,
            // which hold it (it is no larger than either operand).
            width = 38;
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
    /// the largest scale plus the most digits before the point and the widest operand, each operand read as DuckDB
    /// types it (<see cref="DuckDbDecimalOf"/>). <paramref name="duckDbs"/> says whether both operands' widths are
    /// DuckDB's, so that a width past 38 is DuckDB's fallback to DOUBLE too.
    /// </summary>
    private static int DuckDbRemainderWidth(
        ResolvedExpression left, Expression leftAst, ResolvedExpression right, Expression rightAst, out int scale, out bool duckDbs)
    {
        var l = DuckDbDecimalOf(left, leftAst)!.Value;
        var r = DuckDbDecimalOf(right, rightAst)!.Value;
        scale = Math.Max(l.Scale, r.Scale);
        duckDbs = l.DuckDbs && r.DuckDbs;
        return Math.Max(scale + Math.Max(l.Width - l.Scale, r.Width - r.Scale), Math.Max(l.Width, r.Width));
    }

    /// <summary>A DECIMAL width and scale, and whether they are DuckDB's (<see cref="DuckDbDecimalOf"/>).</summary>
    private readonly record struct DuckDbDecimal(int Width, int Scale, bool DuckDbs);

    /// <summary>
    /// An operand's DECIMAL width and scale as DuckDB 2.0.1 types it in decimal arithmetic; null for an untyped NULL.
    /// DbspNet types a decimal literal <c>DECIMAL(38, s)</c>, and so what it computes from one wider than DuckDB does;
    /// this follows DuckDB's rules through the expression as written: a decimal literal is a <c>DECIMAL(digits, scale)</c>,
    /// its digits as written; <c>+</c>, <c>-</c> and <c>*</c> of DECIMALs are DuckDB's
    /// (<see cref="TypeInference.DuckDbDecimalArithmetic"/>) and <c>%</c> its remainder; <c>COALESCE</c> and <c>CASE</c>
    /// take DuckDB's common type of their values; a cast its type (a SMALLINT 5 digits, a TINYINT 3); an integer counts
    /// as 10 digits, a BIGINT as 19, a HUGEINT as 38. Anything else is DbspNet's type, DuckDB's
    /// (<see cref="DuckDbDecimal.DuckDbs"/>) unless a decimal literal is inside it. A SMALLINT or TINYINT column is an
    /// INTEGER here and counts as 10 digits where DuckDB counts 5 or 3.
    /// </summary>
    private static DuckDbDecimal? DuckDbDecimalOf(ResolvedExpression operand, Expression ast)
    {
        // A cast the resolver put in (to a CASE's or COALESCE's common type) is not DuckDB's.
        while (ast is not CastExpression && operand is ResolvedCast { Safe: false } added)
        {
            operand = added.Operand;
        }

        if (operand.Type is SqlNullType)
        {
            return null;
        }

        if (operand.Type is SqlDecimalType literalType && DecimalLiteralOf(ast) is { } literal)
        {
            return new DuckDbDecimal(Math.Max(literal.DecimalDigits, literal.DecimalScale), literalType.Scale, true);
        }

        switch (ast, operand)
        {
            case (UnaryExpression { Operator: UnaryOperator.Negate } negate, ResolvedUnary { Operator: UnaryOperator.Negate } resolved)
                when operand.Type is SqlDecimalType:
                return DuckDbDecimalOf(resolved.Operand, negate.Operand);
            case (BinaryExpression { Operator: BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply } b, ResolvedBinary rb)
                when operand.Type is SqlDecimalType && DuckDbDecimalOf(rb.Left, b.Left) is { } l && DuckDbDecimalOf(rb.Right, b.Right) is { } r:
                var scale = b.Operator == BinaryOperator.Multiply ? l.Scale + r.Scale : 0;
                if (scale > 38)
                {
                    break;
                }

                var (width, s) = TypeInference.DuckDbDecimalArithmetic(b.Operator, (l.Width, l.Scale), (r.Width, r.Scale));
                return new DuckDbDecimal(width, s, l.DuckDbs && r.DuckDbs);
            case (BinaryExpression { Operator: BinaryOperator.Modulo } b, ResolvedBinary rb)
                when operand.Type is SqlDecimalType && DuckDbDecimalOf(rb.Left, b.Left) is { } l && DuckDbDecimalOf(rb.Right, b.Right) is { } r:
                var remainderScale = Math.Max(l.Scale, r.Scale);
                var remainderWidth = Math.Max(remainderScale + Math.Max(l.Width - l.Scale, r.Width - r.Scale), Math.Max(l.Width, r.Width));
                return remainderWidth > 38
                    ? new DuckDbDecimal(38, remainderScale, false)
                    : new DuckDbDecimal(remainderWidth, remainderScale, l.DuckDbs && r.DuckDbs);
            case (FunctionCallExpression { FunctionName: "coalesce" or "greatest" or "least" } call, ResolvedFunctionCall { FunctionName: "coalesce" or "greatest" or "least" } resolved)
                when operand.Type is SqlDecimalType && call.Arguments.Count == resolved.Arguments.Count:
                return DuckDbCommonDecimal(resolved.Arguments.Zip(call.Arguments));
            case (CaseExpression c, ResolvedCaseWhen resolved)
                when operand.Type is SqlDecimalType && c.Whens.Count == resolved.Whens.Count
                    && (c.ElseResult is null) == (resolved.ElseResult is null):
                return DuckDbCommonDecimal(resolved.Whens.Select(w => w.Result).Zip(c.Whens.Select(w => w.Result))
                    .Concat(c.ElseResult is null ? [] : [(resolved.ElseResult!, c.ElseResult)]));
            case (FunctionCallExpression { FunctionName: "nullif", Arguments: [var first, _] }, ResolvedFunctionCall { FunctionName: "nullif", Arguments: [var value, _] })
                when operand.Type is SqlDecimalType:
                // NULLIF is its first argument's type, as in DuckDB.
                return DuckDbDecimalOf(value, first);
            case (CastExpression, ResolvedCast { NarrowIntegerBits: 16 }):
                return new DuckDbDecimal(5, 0, true);
            case (CastExpression, ResolvedCast { NarrowIntegerBits: 8 }):
                return new DuckDbDecimal(3, 0, true);
        }

        return operand.Type switch
        {
            SqlDecimalType d => new DuckDbDecimal(d.Precision, d.Scale, ast is CastExpression || !HoldsDecimalLiteral(ast)),
            SqlIntegerType => new DuckDbDecimal(10, 0, true),
            SqlBigintType => new DuckDbDecimal(19, 0, true),
            SqlHugeintType => new DuckDbDecimal(38, 0, true),
            _ => null,
        };
    }

    /// <summary>
    /// DuckDB's common type of DECIMAL and integer values (a <c>COALESCE</c>'s, a <c>CASE</c>'s): the most digits before
    /// the point and the largest scale, past 38 digits the scale cut (<c>CombineEqualDecimal</c>), an integer widening a
    /// DECIMAL only before the point (<c>DecimalSizeCheck</c>). Untyped NULLs are skipped.
    /// </summary>
    private static DuckDbDecimal? DuckDbCommonDecimal(IEnumerable<(ResolvedExpression Resolved, Expression Ast)> values)
    {
        DuckDbDecimal? common = null;
        var commonIsDecimal = false;
        foreach (var (resolved, ast) in values)
        {
            if (DuckDbDecimalOf(resolved, ast) is not { } value)
            {
                continue;
            }

            var isDecimal = StripAddedCasts(resolved, ast).Type is SqlDecimalType;
            if (common is not { } c)
            {
                common = value;
                commonIsDecimal = isDecimal;
                continue;
            }

            var digits = Math.Max(c.Width - c.Scale, value.Width - value.Scale);
            var duckDbs = c.DuckDbs && value.DuckDbs;
            if (commonIsDecimal && isDecimal)
            {
                var scale = Math.Max(c.Scale, value.Scale);
                common = digits + scale > 38 ? new DuckDbDecimal(38, 38 - digits, duckDbs) : new DuckDbDecimal(digits + scale, scale, duckDbs);
            }
            else
            {
                // An integer with a DECIMAL keeps the DECIMAL's scale; two integers are the wider integer.
                var scale = commonIsDecimal ? c.Scale : isDecimal ? value.Scale : 0;
                common = new DuckDbDecimal(Math.Min(digits + scale, 38), scale, duckDbs);
                commonIsDecimal |= isDecimal;
            }
        }

        return common;
    }

    /// <summary>
    /// Under <see cref="SqlDialect.DuckDb"/>, DuckDB 2.0.1's common type of <paramref name="values"/> where DbspNet's,
    /// <paramref name="common"/>, is a DECIMAL (2026-12-21): its <c>LogicalType::MaxLogicalType</c>, which a COALESCE, a
    /// CASE, GREATEST and LEAST, a UNION's column and a list's elements take, read from the values as DuckDB types them
    /// (<see cref="DuckDbDecimalOf"/>, a decimal literal by its digits): the most digits before the point and the largest
    /// scale, past 38 digits the scale cut (<c>CombineEqualDecimal</c>: a <c>DECIMAL(20,10)</c> and a <c>DECIMAL(30,1)</c>
    /// make a <c>DECIMAL(38,9)</c>, a <c>DECIMAL(38,0)</c> and <c>0.5</c> a <c>DECIMAL(38,0)</c>), an integer widening the
    /// whole part only (<c>DecimalSizeCheck</c>). The values are then cast to it, rounding half away from zero as DuckDB's
    /// cast does. Null in the other dialects, where DbspNet's is not a DECIMAL, and where DuckDB's type of a value cannot
    /// be told (it holds a decimal literal DbspNet types wider, inside something other than <c>+</c>, <c>-</c>,
    /// <c>*</c>, <c>%</c>, COALESCE, GREATEST, LEAST, NULLIF and CASE): DbspNet's then keeps every value's scale.
    /// </summary>
    internal static SqlDecimalType? DuckDbCommonType(IEnumerable<(ResolvedExpression Resolved, Expression Ast)> values, SqlType common)
    {
        if (!SqlDialectMode.IsDuckDb || common is not SqlDecimalType)
        {
            return null;
        }

        return DuckDbCommonDecimal(values) is { DuckDbs: true } duckDb
            ? new SqlDecimalType(duckDb.Width, duckDb.Scale, common.Nullable)
            : null;
    }

    private static ResolvedExpression StripAddedCasts(ResolvedExpression operand, Expression ast)
    {
        while (ast is not CastExpression && operand is ResolvedCast { Safe: false } added)
        {
            operand = added.Operand;
        }

        return operand;
    }

    /// <summary>Whether <paramref name="ast"/> holds a decimal literal, which DbspNet types wider than DuckDB; true for
    /// anything it cannot look into (a subquery).</summary>
    private static bool HoldsDecimalLiteral(Expression ast) => ast switch
    {
        LiteralExpression { Kind: LiteralKind.Decimal, IntegerText: false } => true,
        LiteralExpression or ColumnReference or LambdaParameterReference or NowExpression => false,
        UnaryExpression u => HoldsDecimalLiteral(u.Operand),
        BinaryExpression b => HoldsDecimalLiteral(b.Left) || HoldsDecimalLiteral(b.Right),
        IsNullExpression n => HoldsDecimalLiteral(n.Operand),
        CastExpression c => HoldsDecimalLiteral(c.Operand),
        FunctionCallExpression f => f.Arguments.Any(HoldsDecimalLiteral),
        CaseExpression c => (c.ElseResult is not null && HoldsDecimalLiteral(c.ElseResult))
            || c.Whens.Any(w => HoldsDecimalLiteral(w.Condition) || HoldsDecimalLiteral(w.Result)),
        InListExpression i => HoldsDecimalLiteral(i.Probe) || i.Values.Any(HoldsDecimalLiteral),
        LambdaExpression l => HoldsDecimalLiteral(l.Body),
        _ => true,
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
            SqlDecimalType => DuckDbDecimalOf(operand, ast) is { } d && (d.Scale != result.Scale || Storage(d.Width) != Storage(result.Precision)),
            _ => false,
        };
    }

    /// <summary>
    /// The text of <paramref name="source"/> as DuckDB's division-by-zero error prints its bound expression:
    /// <c>(l // r)</c>, <c>mod(l, r)</c> where it was written so, an operand DuckDB casts as <c>CAST(x AS DOUBLE)</c> (<paramref name="leftCast"/>,
    /// <paramref name="rightCast"/>: the type it is cast to, or null), a constant folded into its value of that type
    /// (<c>7.5 // 0</c> is <c>(7.5 // 0.0)</c>), a column by its name, a function as <c>name(args)</c>. Close to DuckDB's,
    /// not always equal: DuckDB folds every constant expression and prints its binder's view of the rest.
    /// </summary>
    private static string DuckDbDivisionText(
        BinaryExpression source, ResolvedExpression left, SqlType? leftCast, ResolvedExpression right, SqlType? rightCast) =>
        source.WrittenAsMod
            ? $"mod({DuckDbOperandText(source.Left, left, leftCast)}, {DuckDbOperandText(source.Right, right, rightCast)})"
            : $"({DuckDbOperandText(source.Left, left, leftCast)} {OperatorText(source.Operator)} {DuckDbOperandText(source.Right, right, rightCast)})";

    private static string DuckDbOperandText(Expression ast, ResolvedExpression operand, SqlType? cast)
    {
        (ast, operand) = DuckDbSimplified(ast, operand);
        var target = cast is null || SameTypeIgnoringNullable(operand.Type, cast) || operand.Type is SqlNullType ? null : cast;
        if (DuckDbConstant(ast) is { } constant)
        {
            return DuckDbConstantText(constant, target ?? operand.Type);
        }

        var text = DuckDbText(ast);
        return target is null ? text : $"CAST({text} AS {DuckDbTypeName(target)})";
    }

    /// <summary>
    /// An integer operand as DuckDB's <c>ArithmeticSimplificationRule</c> leaves it before its error prints it: <c>x + 0</c>,
    /// <c>0 + x</c>, <c>x - 0</c>, <c>x * 1</c>, <c>1 * x</c> and <c>x // 1</c> of an integer result are <c>x</c>, so
    /// <c>mod(i // 1, z)</c> prints <c>mod(i, z)</c> (2026-12-21); where <c>x</c> has another type than the result,
    /// DuckDB casts it, and this leaves the operand as it is.
    /// </summary>
    private static (Expression Ast, ResolvedExpression Operand) DuckDbSimplified(Expression ast, ResolvedExpression operand)
    {
        while (ast is BinaryExpression { WrittenAsMod: false } b
            && operand is ResolvedBinary { Type: SqlIntegerType or SqlBigintType or SqlHugeintType } rb
            && (rb.Operator == b.Operator || (b.Operator, rb.Operator) is (BinaryOperator.IntegerDivide, BinaryOperator.Divide)))
        {
            var right = DuckDbConstant(b.Right) is { Float: null, Scale: 0 } r ? r.Mantissa : (Int128?)null;
            var left = DuckDbConstant(b.Left) is { Float: null, Scale: 0 } l ? l.Mantissa : (Int128?)null;
            (Expression, ResolvedExpression)? kept = (b.Operator, left, right) switch
            {
                (BinaryOperator.Add or BinaryOperator.Subtract, _, { } c) when c == 0 => (b.Left, rb.Left),
                (BinaryOperator.Multiply or BinaryOperator.IntegerDivide, _, { } c) when c == 1 => (b.Left, rb.Left),
                (BinaryOperator.Add, { } c, _) when c == 0 => (b.Right, rb.Right),
                (BinaryOperator.Multiply, { } c, _) when c == 1 => (b.Right, rb.Right),
                _ => null,
            };
            if (kept is not { } k || !SameTypeIgnoringNullable(k.Item2.Type, rb.Type))
            {
                break;
            }

            (ast, operand) = k;
        }

        return (ast, operand);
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
        BinaryExpression { WrittenAsMod: true } b => $"mod({DuckDbText(b.Left)}, {DuckDbText(b.Right)})",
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
