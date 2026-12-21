// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Sql.TypeSystem;

/// <summary>
/// A SQL data type. Nullability is a property of the type (matching
/// PostgreSQL / Feldera semantics where every column type is either nullable
/// or explicitly NOT NULL).
/// </summary>
public abstract record SqlType(bool Nullable)
{
    /// <summary>The underlying .NET value type for a non-null instance.</summary>
    public abstract Type ClrType { get; }

    /// <summary>Short printable type name (e.g. "INTEGER", "VARCHAR(10)").</summary>
    public abstract string Name { get; }

    public abstract SqlType WithNullable(bool nullable);

    public string Display => Nullable ? Name : Name + " NOT NULL";

    /// <summary>
    /// Whether <paramref name="other"/> is this type with every STRUCT field name spelled the same, byte for byte, inside
    /// LISTs and STRUCTs too. <see cref="SqlStructType.Equals(SqlStructType?)"/> matches field names without regard to
    /// case, as DuckDB's types do, which unification and casts follow; but a value's text shows its type's names as
    /// written (and so a hash of the text), so a plan node or an expression may stand for another only where their types
    /// are equal so
    /// (<c>PlanCse</c>, 2026-12-21).
    /// </summary>
    public bool EqualsExactly(SqlType? other) => Equals(other) && SpelledAlike(this, other!);

    private static bool SpelledAlike(SqlType a, SqlType b) => (a, b) switch
    {
        (SqlStructType x, SqlStructType y) => x.Fields.Count == y.Fields.Count
            && x.Fields.Zip(y.Fields).All(f => string.Equals(f.First.Name, f.Second.Name, StringComparison.Ordinal)
                && SpelledAlike(f.First.Type, f.Second.Type)),
        (SqlListType x, SqlListType y) => SpelledAlike(x.Element, y.Element),
        _ => true,
    };
}

/// <summary>
/// The type of a bare <c>NULL</c> literal before it has been given a context
/// type — SQL's "unknown" type. It unifies with any type (adopting the peer)
/// in <see cref="TypeInference.CommonComparableType"/> /
/// <see cref="TypeInference.CommonNumericType"/>, and materialises to a typed
/// null in <c>ResolveCast</c> / <c>MaybeCast</c>. It should not normally reach
/// the compiler; if a truly context-free <c>NULL</c> survives (e.g.
/// <c>SELECT NULL</c>), it stays a null cell and forces structural compile
/// (its <see cref="ClrType"/> is not in the typed-codec allowlist). Always
/// nullable — a NOT-NULL null is meaningless, so <see cref="WithNullable"/>
/// is a no-op.
/// </summary>
public sealed record SqlNullType() : SqlType(true)
{
    public static SqlNullType Instance { get; } = new();

    public override Type ClrType => typeof(object);

    public override string Name => "NULL";

    public override SqlType WithNullable(bool nullable) => this;
}

public sealed record SqlIntegerType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(int);

    public override string Name => "INTEGER";

    public override SqlType WithNullable(bool nullable) => new SqlIntegerType(nullable);
}

public sealed record SqlBigintType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(long);

    public override string Name => "BIGINT";

    public override SqlType WithNullable(bool nullable) => new SqlBigintType(nullable);
}

/// <summary>
/// DuckDB's <c>HUGEINT</c> (also <c>INT128</c>): a signed 128-bit integer, held as <see cref="Int128"/>. It
/// ranks between BIGINT and DECIMAL in the numeric lattice: with INTEGER, BIGINT or HUGEINT it gives HUGEINT,
/// with a DECIMAL(p, s) a DECIMAL(38, s), with REAL a REAL and with DOUBLE a DOUBLE. Its arithmetic raises on
/// overflow, as BIGINT's does. Under <see cref="SqlDialect.DuckDb"/> an integer literal past BIGINT is a
/// HUGEINT and <c>SUM</c> of an INTEGER or BIGINT is one, as in DuckDB 2.0.1 (decided with the user on
/// 2026-12-19); see <c>docs/design-hugeint.md</c>.
/// </summary>
public sealed record SqlHugeintType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(Int128);

    public override string Name => "HUGEINT";

    public override SqlType WithNullable(bool nullable) => new SqlHugeintType(nullable);
}

public sealed record SqlRealType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(float);

    public override string Name => "REAL";

    public override SqlType WithNullable(bool nullable) => new SqlRealType(nullable);
}

public sealed record SqlDoubleType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(double);

    public override string Name => "DOUBLE PRECISION";

    public override SqlType WithNullable(bool nullable) => new SqlDoubleType(nullable);
}

public sealed record SqlDecimalType(int Precision, int Scale, bool Nullable) : SqlType(Nullable)
{
    // Always Decimal128 regardless of declared precision. Multi-tier
    // selection (Decimal32/64/128/256 by precision) is a future optimisation;
    // 128-bit covers the common SQL Server / Substrait range (precision ≤ 38)
    // with no behavioural difference vs. narrower tiers.
    public override Type ClrType => typeof(Clast.DatabaseDecimal.Values.Decimal128);

    public override string Name => $"DECIMAL({Precision},{Scale})";

    public override SqlType WithNullable(bool nullable) => new SqlDecimalType(Precision, Scale, nullable);
}

public sealed record SqlVarcharType(int? MaxLength, bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(Utf8String);

    public override string Name => MaxLength is null ? "VARCHAR" : $"VARCHAR({MaxLength})";

    public override SqlType WithNullable(bool nullable) => new SqlVarcharType(MaxLength, nullable);
}

public sealed record SqlBooleanType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(bool);

    public override string Name => "BOOLEAN";

    public override SqlType WithNullable(bool nullable) => new SqlBooleanType(nullable);
}

public sealed record SqlDateType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(Date32);

    public override string Name => "DATE";

    public override SqlType WithNullable(bool nullable) => new SqlDateType(nullable);
}

public sealed record SqlTimeType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(Time64);

    public override string Name => "TIME";

    public override SqlType WithNullable(bool nullable) => new SqlTimeType(nullable);
}

public sealed record SqlTimestampType(bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(Timestamp);

    public override string Name => "TIMESTAMP";

    public override SqlType WithNullable(bool nullable) => new SqlTimestampType(nullable);
}

/// <summary>
/// A SQL <c>INTERVAL</c> type. The <see cref="Qualifier"/> records the field
/// range the literal was written with (e.g. <c>DAY</c>, <c>YEAR TO MONTH</c>)
/// and, crucially, which of SQL's two incompatible interval classes the value
/// belongs to: <em>year-month</em> (a count of months — variable real length)
/// or <em>day-time</em> (a fixed count of microseconds). The runtime value is
/// a single <see cref="Interval"/> struct carrying both fields; only the field
/// matching the class is non-zero. The two classes don't mix in arithmetic
/// (you can't add months to microseconds), which is why the class travels on
/// the type, not just the value.
/// </summary>
public sealed record SqlIntervalType(IntervalQualifier Qualifier, bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(Interval);

    public override string Name => "INTERVAL " + IntervalQualifiers.Display(Qualifier);

    public override SqlType WithNullable(bool nullable) => new SqlIntervalType(Qualifier, nullable);

    /// <summary>True for the year-month class (months); false for day-time (microseconds).</summary>
    public bool IsYearMonth => IntervalQualifiers.IsYearMonth(Qualifier);
}

/// <summary>One field of a <see cref="SqlStructType"/>: its name as written and its type, always nullable.</summary>
public sealed record SqlStructField(string Name, SqlType Type);

/// <summary>
/// DuckDB's <c>STRUCT(name type, …)</c>: a record of named fields as one value. The runtime value is a
/// <see cref="DbspNet.Core.Collections.StructuralRow"/> of the field values in order, so equality and
/// hashing are a row's, by content: a NULL field equals a NULL field, as in DuckDB (also for a join key,
/// <c>GROUP BY</c> and <c>DISTINCT</c>). Ordering is by field, a NULL field above every value
/// (<see cref="DbspNet.Core.Collections.SqlValueOrder"/>). Every field is nullable, as in DuckDB. Field
/// names match without regard to case, as DuckDB matches them; two struct types are the same when their
/// fields are, in order. Unlike a <c>ROW(…)</c> column declaration, which is flattened into leaf columns
/// (<c>docs/design-nested-types.md</c>), a STRUCT stays one column; a <c>ROW(…)</c> type anywhere else (a
/// CAST, a field of a STRUCT) is a STRUCT. A struct whose fields have no names (an empty name each) is
/// DuckDB's <c>TUPLE</c>, the value of <c>ROW(a, b)</c>: it casts to a struct by position.
/// </summary>
public sealed record SqlStructType(IReadOnlyList<SqlStructField> Fields, bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(DbspNet.Core.Collections.StructuralRow);

    public override string Name => IsTuple
        ? "TUPLE(" + string.Join(", ", Fields.Select(f => f.Type.Name)) + ")"
        : "STRUCT(" + string.Join(", ", Fields.Select(f => $"{f.Name} {f.Type.Name}")) + ")";

    /// <summary>Whether the fields have no names: DuckDB's <c>TUPLE</c>, the value of <c>ROW(a, b)</c>.</summary>
    public bool IsTuple => Fields.Count > 0 && Fields.All(f => f.Name.Length == 0);

    /// <summary>
    /// Where each field of <paramref name="target"/> is taken from when this struct is cast to it, as DuckDB
    /// 2.0.1 maps the fields: by position when either is a TUPLE, which must then have as many fields; else by
    /// name without regard to case, a field the target lacks dropped and a field this struct lacks NULL
    /// (<c>-1</c>), at least one in common. Null, with <paramref name="error"/>, when they cannot be mapped.
    /// </summary>
    public int[]? CastMapping(SqlStructType target, out string? error)
    {
        error = null;
        var sources = new int[target.Fields.Count];
        if (IsTuple || target.IsTuple)
        {
            if (Fields.Count != target.Fields.Count)
            {
                error = "Cannot cast STRUCTs of different size";
                return null;
            }

            for (var i = 0; i < sources.Length; i++)
            {
                sources[i] = i;
            }

            return sources;
        }

        var any = false;
        for (var i = 0; i < sources.Length; i++)
        {
            sources[i] = IndexOf(target.Fields[i].Name);
            any |= sources[i] >= 0;
        }

        if (!any)
        {
            error = "STRUCT to STRUCT cast must have at least one matching member";
            return null;
        }

        return sources;
    }

    public override SqlType WithNullable(bool nullable) => new SqlStructType(Fields, nullable);

    /// <summary>The index of the field named <paramref name="name"/> (any case), or -1.</summary>
    public int IndexOf(string name)
    {
        for (var i = 0; i < Fields.Count; i++)
        {
            if (string.Equals(Fields[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Whether <paramref name="other"/> has the same field names, in order.</summary>
    public bool SameNames(SqlStructType other) =>
        Fields.Count == other.Fields.Count
        && Fields.Select(f => f.Name).SequenceEqual(other.Fields.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);

    public bool Equals(SqlStructType? other) =>
        other is not null
        && Nullable == other.Nullable
        && SameNames(other)
        && Fields.Select(f => f.Type).SequenceEqual(other.Fields.Select(f => f.Type));

    public override int GetHashCode() => HashCode.Combine(Nullable, Fields.Count);
}

/// <summary>
/// DuckDB's <c>LIST</c>, written <c>T[]</c>: a sequence of values of one type as one value. The runtime value
/// is a <see cref="DbspNet.Core.Collections.StructuralRow"/> of the elements in order, as a STRUCT's is of its
/// fields, so equality, hashing and order are the same: element by element, a NULL element equal to a NULL
/// element and above every value, the shorter list first when one is a prefix of the other (DuckDB's order).
/// Elements are always nullable; an empty or all-NULL literal has elements of <see cref="SqlNullType"/>.
/// </summary>
public sealed record SqlListType(SqlType Element, bool Nullable) : SqlType(Nullable)
{
    public override Type ClrType => typeof(DbspNet.Core.Collections.StructuralRow);

    public override string Name => Element.Name + "[]";

    public override SqlType WithNullable(bool nullable) => new SqlListType(Element, nullable);
}
