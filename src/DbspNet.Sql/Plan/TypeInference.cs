// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// SQL → CLR type resolution and numeric/string coercion rules used by
/// <see cref="Resolver"/>. These rules follow PostgreSQL where it matters
/// for v1: numeric-promotion up a fixed lattice; strings are comparable only
/// with strings; booleans only with booleans.
/// </summary>
internal static class TypeInference
{
    /// <summary>Convert a parser-level <see cref="SqlTypeSpec"/> to a concrete
    /// <see cref="SqlType"/> with the given nullability.</summary>
    public static SqlType FromSpec(SqlTypeSpec spec, bool nullable) => spec.Name switch
    {
        "INTEGER" => new SqlIntegerType(nullable),
        // No native 8/16-bit type: stored as INTEGER; a CAST to them range-checks
        // (ResolvedCast.NarrowIntegerBits).
        "SMALLINT" or "TINYINT" => new SqlIntegerType(nullable),
        "BIGINT" => new SqlBigintType(nullable),
        "HUGEINT" => new SqlHugeintType(nullable),
        // DuckDB's UBIGINT, the type of its hash: no native unsigned type, so a HUGEINT holding the value, 0 to
        // 2^64 - 1; a CAST to it range-checks (ResolvedCast.NarrowIntegerBits 64). Arithmetic on it is a HUGEINT's,
        // which does not fail where DuckDB's leaves that range (docs/design-hugeint.md, "DuckDB's hash").
        "UBIGINT" => new SqlHugeintType(nullable),
        "REAL" => new SqlRealType(nullable),
        "DOUBLE PRECISION" => new SqlDoubleType(nullable),
        // DECIMAL without a precision: DECIMAL(38, 0), but DuckDB's DECIMAL(18, 3) under its dialect.
        "DECIMAL" when spec.Parameter1 is null && SqlDialectMode.IsDuckDb => new SqlDecimalType(18, 3, nullable),
        "DECIMAL" => new SqlDecimalType(spec.Parameter1 ?? 38, spec.Parameter2 ?? 0, nullable),
        "VARCHAR" => new SqlVarcharType(spec.Parameter1, nullable),
        "CHAR" => new SqlVarcharType(spec.Parameter1, nullable),
        "BOOLEAN" => new SqlBooleanType(nullable),
        "DATE" => new SqlDateType(nullable),
        "TIME" => new SqlTimeType(nullable),
        "TIMESTAMP" => new SqlTimestampType(nullable),
        "INTERVAL" => new SqlIntervalType(
            spec.IntervalQualifier ?? throw new ResolveException("INTERVAL requires a field qualifier"),
            nullable),
        // A ROW(…) type outside a table's columns (which the resolver flattens before it gets here) is a
        // STRUCT, as in DuckDB: CAST(x AS ROW(a INT)), a field of a STRUCT, an element of a LIST.
        "STRUCT" or "ROW" => StructFromSpec(spec, nullable),
        "LIST" => new SqlListType(FromSpec(spec.Fields![0].Type, nullable: true), nullable),
        _ => throw new ResolveException($"unsupported type '{spec.Name}'"),
    };

    private static SqlStructType StructFromSpec(SqlTypeSpec spec, bool nullable)
    {
        var fields = new List<SqlStructField>(spec.Fields!.Count);
        foreach (var f in spec.Fields)
        {
            var name = f.Spelling ?? f.Name;
            // The fields of a TUPLE have no names.
            if (name.Length > 0 && fields.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ResolveException($"duplicate field '{name}' in a STRUCT");
            }

            if (!f.Nullable)
            {
                throw new ResolveException(
                    $"field '{f.Name}' of a ROW type outside a table's columns is a STRUCT field, which cannot be NOT NULL");
            }

            fields.Add(new SqlStructField(name, FromSpec(f.Type, nullable: true)));
        }

        return new SqlStructType(fields, nullable);
    }

    /// <summary>The width a CAST to <paramref name="spec"/> range-checks to: 16 for SMALLINT,
    /// 8 for TINYINT, 64 for UBIGINT (unsigned: 0 to 2^64 - 1, on a HUGEINT), 0 for any other type.</summary>
    public static int NarrowIntegerBits(SqlTypeSpec spec) => spec.Name switch
    {
        "SMALLINT" => 16,
        "TINYINT" => 8,
        "UBIGINT" => 64,
        _ => 0,
    };

    /// <summary>The range checks inside a cast to <paramref name="spec"/> when it is a LIST or a STRUCT with a
    /// SMALLINT, TINYINT or UBIGINT inside (<c>ResolvedCast.NestedNarrowing</c>), or null.</summary>
    public static string? NestedNarrowing(SqlTypeSpec spec)
    {
        if (spec.Name is not ("LIST" or "STRUCT" or "ROW"))
        {
            return null;
        }

        var text = Narrowing(spec);
        return text.Any(c => c is >= '1' and <= '9') ? text : null;
    }

    private static string Narrowing(SqlTypeSpec spec) => spec.Name switch
    {
        "LIST" => "[" + Narrowing(spec.Fields![0].Type) + "]",
        "STRUCT" or "ROW" => "{" + string.Join(",", spec.Fields!.Select(f => Narrowing(f.Type))) + "}",
        _ => NarrowIntegerBits(spec).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    public static bool IsNumeric(SqlType t) =>
        t is SqlIntegerType or SqlBigintType or SqlHugeintType or SqlRealType or SqlDoubleType or SqlDecimalType;

    public static bool IsString(SqlType t) => t is SqlVarcharType;

    public static bool IsBoolean(SqlType t) => t is SqlBooleanType;

    /// <summary>
    /// Whether a value of <paramref name="t"/> casts to BOOLEAN, as DuckDB casts one: a BOOLEAN, a number (nonzero is
    /// true), text (its words), or an untyped NULL. A temporal value, an interval, a LIST or a STRUCT does not.
    /// </summary>
    public static bool CastsToBoolean(SqlType t) =>
        t is SqlBooleanType or SqlNullType or SqlVarcharType || IsNumeric(t);

    /// <summary>DuckDB's message for a value of <paramref name="t"/> cast to BOOLEAN where <see cref="CastsToBoolean"/>
    /// says it does not.</summary>
    public static string NoCastToBoolean(SqlType t) => NoCast(t, new SqlBooleanType(true));

    /// <summary>
    /// Whether DuckDB 2.0.1 has a cast of a value of <paramref name="from"/> to <paramref name="to"/>, among numbers,
    /// BOOLEAN, DATE, TIME, TIMESTAMP and INTERVAL: within each; a number and a BOOLEAN either way; a DATE and a
    /// TIMESTAMP either way; a TIMESTAMP to a TIME. Any other pair of them is DuckDB's "Unimplemented type for cast"
    /// (<see cref="NoCast"/>; an INTEGER to a DATE, a DATE to an INTEGER, a number to a TIMESTAMP, a DATE to a TIME), which
    /// it raises for a value that is not NULL. Text, an untyped NULL, a LIST and a STRUCT are not decided here (true).
    /// </summary>
    public static bool DuckDbCasts(SqlType from, SqlType to)
    {
        static int Family(SqlType t) => t switch
        {
            _ when IsNumeric(t) => 0,
            SqlBooleanType => 1,
            SqlDateType => 2,
            SqlTimeType => 3,
            SqlTimestampType => 4,
            SqlIntervalType => 5,
            _ => -1,
        };

        var (f, g) = (Family(from), Family(to));
        return f < 0 || g < 0 || f == g || (f, g) is (0, 1) or (1, 0) or (2, 4) or (4, 2) or (4, 3);
    }

    /// <summary>DuckDB's message for a cast it has no function for (<see cref="DuckDbCasts"/>), without the
    /// <c>when casting from source column x</c> DuckDB adds: <c>Unimplemented type for cast (INTEGER -&gt; DATE)</c>, each
    /// type by DuckDB's name, a target written SMALLINT, TINYINT or UBIGINT as written
    /// (<paramref name="narrowBits"/>, <see cref="NarrowIntegerBits(SqlTypeSpec)"/>).</summary>
    public static string NoCast(SqlType from, SqlType to, int narrowBits = 0) =>
        $"Unimplemented type for cast ({DuckDbCastName(from, 0)} -> {DuckDbCastName(to, narrowBits)})";

    private static string DuckDbCastName(SqlType t, int narrowBits) => (t, narrowBits) switch
    {
        (SqlIntegerType, 8) => "TINYINT",
        (SqlIntegerType, 16) => "SMALLINT",
        (SqlHugeintType, 64) => "UBIGINT",
        (SqlDoubleType, _) => "DOUBLE",
        (SqlRealType, _) => "FLOAT",
        (SqlIntervalType, _) => "INTERVAL",
        _ => t.Name,
    };

    /// <summary>
    /// True for date/time/timestamp types. Temporal types are comparable and
    /// equatable only with their own kind — DATE with DATE, TIME with TIME,
    /// TIMESTAMP with TIMESTAMP. No implicit promotion across temporal kinds.
    /// </summary>
    public static bool IsTemporal(SqlType t) =>
        t is SqlDateType or SqlTimeType or SqlTimestampType;

    /// <summary>
    /// Promote two numerics to their common supertype for arithmetic /
    /// comparison. Result nullability is <c>a.Nullable || b.Nullable</c>.
    /// </summary>
    public static SqlType CommonNumericType(SqlType a, SqlType b)
    {
        // An untyped NULL adopts the peer type (nullable).
        if (a is SqlNullType)
        {
            return b.WithNullable(true);
        }

        if (b is SqlNullType)
        {
            return a.WithNullable(true);
        }

        if (!IsNumeric(a) || !IsNumeric(b))
        {
            throw new ResolveException($"numeric operand expected; got {a.Display} and {b.Display}");
        }

        var nullable = a.Nullable || b.Nullable;
        var rank = Math.Max(NumericRank(a), NumericRank(b));
        return rank switch
        {
            1 => new SqlIntegerType(nullable),
            2 => new SqlBigintType(nullable),
            3 => new SqlHugeintType(nullable),
            4 => CombineDecimal(a, b, nullable),
            5 => new SqlRealType(nullable),
            6 => new SqlDoubleType(nullable),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>
    /// The type an equality compares <paramref name="a"/> and <paramref name="b"/> in (<c>=</c>, <c>&lt;&gt;</c>, and so
    /// <c>IS [NOT] DISTINCT FROM</c> and a simple CASE's arms, which are written with <c>=</c>; an <c>IN</c> list): their
    /// <see cref="CommonComparableType"/>, but under <see cref="SqlDialect.DuckDb"/> a VARCHAR beside a number is cast to
    /// the number's type, as DuckDB 2.0.1's binder casts it for an equality (<c>TryBindComparison</c>:
    /// <c>ForceMaxLogicalType</c> gives VARCHAR, which a numeric side replaces), so <c>CAST(s AS INTEGER) = i</c>:
    /// <c>'01' = 1</c> is true and <c>'1.5' = 2</c> too (the text is rounded as a cast rounds it), and text that is no
    /// number raises the cast's error. An order (<c>&lt;</c>, <c>BETWEEN</c>) casts only a string literal so
    /// (<see cref="TextLiteralAsNumber"/>); elsewhere text beside a number stays refused, as DuckDB refuses it, or takes
    /// VARCHAR where DuckDB does (a set operation's column), which DbspNet refuses (SqlDialect's remarks).
    /// </summary>
    public static SqlType EqualityComparableType(SqlType a, SqlType b) =>
        TextAsNumber(a, b) ?? CommonComparableType(a, b);

    /// <summary>
    /// Under <see cref="SqlDialect.DuckDb"/>, where one of <paramref name="a"/> and <paramref name="b"/> is a VARCHAR and
    /// the other a number, the number's type (nullable if either is), which DuckDB casts the text to in an equality and
    /// a string literal to in any comparison; else null (and always in the other dialects, where
    /// <see cref="NumericStringCoercionMode"/> alone casts text so, in every comparison and common type).
    /// </summary>
    public static SqlType? TextAsNumber(SqlType a, SqlType b) =>
        !SqlDialectMode.IsDuckDb ? null
        : IsNumeric(a) && IsString(b) ? a.WithNullable(a.Nullable || b.Nullable)
        : IsString(a) && IsNumeric(b) ? b.WithNullable(a.Nullable || b.Nullable)
        : null;

    /// <summary>
    /// The type an order (<c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>, and so <c>BETWEEN</c>) compares in where
    /// one side is a string literal: under <see cref="SqlDialect.DuckDb"/> a string literal beside a number is cast to the
    /// number's type, as DuckDB 2.0.1 binds its STRING_LITERAL (<c>i &lt; '3'</c>); a VARCHAR that is no literal there is
    /// DuckDB's binder error (<c>Cannot compare values of type VARCHAR and type INTEGER</c>), so null.
    /// </summary>
    public static SqlType? TextLiteralAsNumber(SqlType a, bool aIsTextLiteral, SqlType b, bool bIsTextLiteral) =>
        (aIsTextLiteral && IsNumeric(b)) || (bIsTextLiteral && IsNumeric(a)) ? TextAsNumber(a, b) : null;

    public static SqlType CommonComparableType(SqlType a, SqlType b) =>
        CommonComparableType(a, b, NumericStringCoercionMode.Enabled);

    /// <summary>
    /// <see cref="CommonComparableType(SqlType, SqlType)"/> with numeric-string coercion given, not
    /// read from <see cref="NumericStringCoercionMode"/>: for a caller that runs after
    /// <c>SqlProgram.Resolve</c> has restored the thread's switch.
    /// </summary>
    public static SqlType CommonComparableType(SqlType a, SqlType b, bool numericStringCoercion)
    {
        // An untyped NULL is comparable to anything and adopts the peer type
        // (nullable). Two untyped NULLs stay untyped.
        if (a is SqlNullType)
        {
            return b.WithNullable(true);
        }

        if (b is SqlNullType)
        {
            return a.WithNullable(true);
        }

        if (IsNumeric(a) && IsNumeric(b))
        {
            return CommonNumericType(a, b);
        }

        if (IsString(a) && IsString(b))
        {
            var nullable = a.Nullable || b.Nullable;
            // Preserve max length if both sides have one, otherwise leave open.
            int? len = null;
            if (a is SqlVarcharType va && b is SqlVarcharType vb && va.MaxLength is { } la && vb.MaxLength is { } lb)
            {
                len = Math.Max(la, lb);
            }

            return new SqlVarcharType(len, nullable);
        }

        if (IsBoolean(a) && IsBoolean(b))
        {
            return new SqlBooleanType(a.Nullable || b.Nullable);
        }

        if (a is SqlDateType && b is SqlDateType)
        {
            return new SqlDateType(a.Nullable || b.Nullable);
        }

        if (a is SqlTimeType && b is SqlTimeType)
        {
            return new SqlTimeType(a.Nullable || b.Nullable);
        }

        // Two lists: element by element.
        if (a is SqlListType listA && b is SqlListType listB)
        {
            return new SqlListType(CommonComparableType(listA.Element, listB.Element).WithNullable(true), a.Nullable || b.Nullable);
        }

        // Two structs with the same field names, in order: field by field (DuckDB's implicit cast of a
        // struct matches its fields).
        if (a is SqlStructType sa && b is SqlStructType sb)
        {
            if (!sa.SameNames(sb))
            {
                throw new ResolveException($"types {a.Display} and {b.Display} are not comparable: their fields differ");
            }

            var fields = new List<SqlStructField>(sa.Fields.Count);
            for (var i = 0; i < sa.Fields.Count; i++)
            {
                fields.Add(new SqlStructField(sa.Fields[i].Name, CommonComparableType(sa.Fields[i].Type, sb.Fields[i].Type).WithNullable(true)));
            }

            return new SqlStructType(fields, a.Nullable || b.Nullable);
        }

        if (a is SqlTimestampType && b is SqlTimestampType)
        {
            return new SqlTimestampType(a.Nullable || b.Nullable);
        }

        // DATE and TIMESTAMP are comparable — the DATE side coerces to TIMESTAMP
        // (midnight of that day), matching PostgreSQL / Spark. The same-type arms
        // above already handled DATE=DATE and TIMESTAMP=TIMESTAMP, so this fires
        // only for the mixed pair. Used by the TPC-DI temporal-validity joins
        // (`dm_date BETWEEN effective_timestamp AND end_timestamp`).
        if (a is SqlDateType or SqlTimestampType && b is SqlDateType or SqlTimestampType)
        {
            return new SqlTimestampType(a.Nullable || b.Nullable);
        }

        // Two intervals are comparable; the result keeps the left qualifier
        // when both share an interval class, else falls back to a generic
        // day-time qualifier (comparison itself is by (months, micros)).
        if (a is SqlIntervalType ia && b is SqlIntervalType ib)
        {
            var nullable = a.Nullable || b.Nullable;
            return ia.IsYearMonth == ib.IsYearMonth
                ? new SqlIntervalType(ia.Qualifier, nullable)
                : new SqlIntervalType(IntervalQualifier.DayToSecond, nullable);
        }

        // Numeric ↔ string. PostgreSQL rejects this for a column pair (default);
        // SQL Server / Oracle / MySQL / DuckDB / Spark / Calcite (Feldera) coerce
        // the string to the numeric type. Opt in via NumericStringCoercionMode
        // (used by ivm-bench's dim_account USING(broker_id)). MaybeCast then casts
        // the string operand — a non-numeric string fails on the runtime parse.
        if (numericStringCoercion)
        {
            if (IsNumeric(a) && IsString(b))
            {
                return a.WithNullable(a.Nullable || b.Nullable);
            }

            if (IsString(a) && IsNumeric(b))
            {
                return b.WithNullable(a.Nullable || b.Nullable);
            }
        }

        throw new ResolveException($"types {a.Display} and {b.Display} are not comparable");
    }

    // HUGEINT ranks above BIGINT and below DECIMAL, as in DuckDB: HUGEINT with a DECIMAL(p, s) is a
    // DECIMAL(38, s) (CombineDecimal reads an integer as 38 digits), with REAL a REAL.
    private static int NumericRank(SqlType t) => t switch
    {
        SqlIntegerType => 1,
        SqlBigintType => 2,
        SqlHugeintType => 3,
        SqlDecimalType => 4,
        SqlRealType => 5,
        SqlDoubleType => 6,
        _ => 0,
    };

    /// <summary>
    /// The common type of a DECIMAL and another number at most a DECIMAL (2026-12-21), which a comparison, a CASE, a
    /// UNION and the like cast both to. Two DECIMALs: as many digits before the point as the wider of them and the
    /// larger scale, so a value of either fits (DuckDB's <c>CombineEqualDecimal</c> and its comparison type,
    /// <c>BoundComparisonExpression::TryBindComparison</c>); past 38 digits the width is 38 and the scale kept, so a value
    /// with too many digits before the point raises, as in DuckDB's comparison. (DuckDB's union gives way on the scale
    /// there instead; DbspNet keeps it, since its own type of a decimal literal is a <c>DECIMAL(38, s)</c>, which would
    /// otherwise round every other operand to the literal's scale.) It took the larger precision and the larger scale, so
    /// 817.74, a <c>DECIMAL(5,2)</c>, overflowed the <c>DECIMAL(5,3)</c> a comparison with a <c>DECIMAL(4,3)</c> cast it
    /// to. An integer with a <c>DECIMAL(w, s)</c>: a <c>DECIMAL(38, s)</c>, but under <see cref="SqlDialect.DuckDb"/> as
    /// DuckDB counts the integer (INTEGER 10 digits, BIGINT 19, HUGEINT 38; <c>DecimalSizeCheck</c>), the DECIMAL
    /// widened only where the integer has more digits than its whole part, to at most 38 digits with its scale kept.
    /// </summary>
    private static SqlDecimalType CombineDecimal(SqlType a, SqlType b, bool nullable)
    {
        if (a is SqlDecimalType da && b is SqlDecimalType db)
        {
            var whole = Math.Max(da.Precision - da.Scale, db.Precision - db.Scale);
            var scale = Math.Max(da.Scale, db.Scale);
            return new SqlDecimalType(Math.Min(38, whole + scale), scale, nullable);
        }

        var (dec, other) = a is SqlDecimalType d ? (d, b) : ((SqlDecimalType)b, a);
        if (!SqlDialectMode.IsDuckDb)
        {
            return new SqlDecimalType(38, dec.Scale, nullable);
        }

        var digits = other switch
        {
            SqlIntegerType => 10,
            SqlBigintType => 19,
            _ => 38,
        };
        return digits > dec.Precision - dec.Scale
            ? new SqlDecimalType(Math.Min(digits + dec.Scale, 38), dec.Scale, nullable)
            : new SqlDecimalType(dec.Precision, dec.Scale, nullable);
    }

    /// <summary>
    /// Operator-specific result type for decimal arithmetic, following the
    /// SQL Server / Substrait promotion rules implemented in
    /// <see cref="Clast.DatabaseDecimal.Arithmetic.DecimalTypeRules"/>:
    /// addition / subtraction grow precision by one (carry digit), multiplication
    /// grows scale by the sum of operand scales, division extends scale to
    /// preserve fractional precision, all clamped to 38 with scale-borrowing.
    ///
    /// <para>Both operands must be at numeric rank ≤ 4 (INT / BIGINT / HUGEINT / DECIMAL).
    /// Non-decimal numeric operands are promoted to a DECIMAL of matching
    /// precision (INT → DECIMAL(10, 0), BIGINT → DECIMAL(19, 0), HUGEINT → DECIMAL(38, 0)).</para>
    /// <para>Under <see cref="SqlDialect.DuckDb"/>, <c>+</c>, <c>-</c> and <c>*</c> are DuckDB 2.0.1's
    /// (<see cref="DuckDbDecimalArithmetic"/>): the scale is kept and only the width is capped.</para>
    /// </summary>
    public static SqlDecimalType DecimalArithmeticType(
        BinaryOperator op, SqlType a, SqlType b)
    {
        var nullable = a.Nullable || b.Nullable;
        var ad = ToDecimalForArithmetic(a);
        var bd = ToDecimalForArithmetic(b);
        if (SqlDialectMode.IsDuckDb && op is BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply)
        {
            var (width, scale) = DuckDbDecimalArithmetic(op, (ad.Precision, ad.Scale), (bd.Precision, bd.Scale));
            return new SqlDecimalType(width, scale, nullable);
        }

        var result = op switch
        {
            BinaryOperator.Add => Clast.DatabaseDecimal.Arithmetic.DecimalTypeRules.Add(ad, bd),
            BinaryOperator.Subtract => Clast.DatabaseDecimal.Arithmetic.DecimalTypeRules.Subtract(ad, bd),
            BinaryOperator.Multiply => Clast.DatabaseDecimal.Arithmetic.DecimalTypeRules.Multiply(ad, bd),
            BinaryOperator.Divide => Clast.DatabaseDecimal.Arithmetic.DecimalTypeRules.Divide(ad, bd),
            BinaryOperator.Modulo => Clast.DatabaseDecimal.Arithmetic.DecimalTypeRules.Modulus(ad, bd),
            _ => throw new InvalidOperationException(
                $"DecimalArithmeticType called for non-arithmetic operator {op}"),
        };

        return new SqlDecimalType(result.Precision, result.Scale, nullable);
    }

    /// <summary>
    /// The width and scale of DuckDB 2.0.1's <c>+</c>, <c>-</c> and <c>*</c> of two DECIMALs (<c>arithmetic.cpp</c>:
    /// <c>DecimalArithmeticResultType</c> and <c>DecimalMultiplyResultType</c>), an integer counting as its width
    /// (<see cref="ToDecimalForArithmetic"/>). A sum or difference has the larger scale and one digit more than the
    /// larger scale plus the most digits before the point (or the widest operand); a product the sum of the scales and
    /// the sum of the widths, cut to 18 where both operands fit 18 digits and the scale is below 18. Past 38 the width
    /// is 38 and a value that does not fit raises when it is computed; the scale is never cut (SQL Server's rule, the
    /// other dialects', keeps 6 digits of it). A product's scale past 38 is DuckDB's error.
    /// </summary>
    internal static (int Width, int Scale) DuckDbDecimalArithmetic(
        BinaryOperator op, (int Width, int Scale) left, (int Width, int Scale) right)
    {
        if (op == BinaryOperator.Multiply)
        {
            var productScale = left.Scale + right.Scale;
            if (productScale > 38)
            {
                throw new ResolveException(
                    $"Needed scale {productScale} to accurately represent the multiplication result, but this is out of range of "
                    + "the DECIMAL type. Max scale is 38; could not perform an accurate multiplication. Either add a cast to "
                    + "DOUBLE, or add an explicit cast to a decimal with a lower scale.");
            }

            var productWidth = left.Width + right.Width;
            if (productWidth > 18 && Math.Max(left.Width, right.Width) <= 18 && productScale < 18)
            {
                productWidth = 18;
            }

            return (Math.Min(productWidth, 38), productScale);
        }

        var scale = Math.Max(left.Scale, right.Scale);
        var width = Math.Max(scale + Math.Max(left.Width - left.Scale, right.Width - right.Scale), Math.Max(left.Width, right.Width)) + 1;
        return (Math.Min(width, 38), scale);
    }

    /// <summary>
    /// Map a numeric SQL type to its <see cref="Clast.DatabaseDecimal.DecimalType"/>
    /// for arithmetic. INT, BIGINT, and DECIMAL pass through; other numerics
    /// (REAL, DOUBLE) shouldn't reach this path — the resolver routes them
    /// through <see cref="CommonNumericType"/> which returns a float type
    /// instead of a decimal.
    /// </summary>
    private static Clast.DatabaseDecimal.DecimalType ToDecimalForArithmetic(SqlType t) => t switch
    {
        SqlDecimalType d => Clast.DatabaseDecimal.DecimalType.Numeric(d.Precision, d.Scale),
        SqlIntegerType => Clast.DatabaseDecimal.DecimalType.Numeric(10, 0),
        SqlBigintType => Clast.DatabaseDecimal.DecimalType.Numeric(19, 0),
        // 39 digits do not fit a DECIMAL: a HUGEINT counts as DECIMAL(38, 0), as in DuckDB, and a value
        // past 38 digits raises when it is made a decimal.
        SqlHugeintType => Clast.DatabaseDecimal.DecimalType.Numeric(38, 0),
        _ => throw new InvalidOperationException(
            $"non-decimal type {t.Display} reached decimal arithmetic path"),
    };

    /// <summary>
    /// Type returned by a comparison operator on the given operand types —
    /// always BOOLEAN, nullable iff either operand is nullable.
    /// </summary>
    public static SqlType ComparisonResult(SqlType a, SqlType b)
    {
        // Validate comparability eagerly (throws if not).
        _ = CommonComparableType(a, b);
        return new SqlBooleanType(a.Nullable || b.Nullable);
    }
}
