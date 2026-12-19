// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Sql.TypeSystem;

/// <summary>
/// The behaviours SQL leaves implementation-defined, as a unit: pick the target engine whose
/// results a program must reproduce. (Named <c>NumericDialect</c> until it covered more than
/// numbers.)
/// </summary>
/// <remarks>
/// <para>What a dialect decides:</para>
/// <list type="bullet">
/// <item><description><b><c>CAST(numeric AS TIMESTAMP)</c>:</b> the unit of the number.
/// <see cref="Default"/> reads microseconds since the epoch (<c>Timestamp</c>'s native
/// unit). <see cref="Feldera"/> reads milliseconds. Integers convert exactly, and
/// floating-point values round half-even to the microsecond, as Feldera's sqllib does.</description></item>
/// <item><description><b>DECIMAL division:</b> how the quotient is cut to the result
/// scale. <see cref="Default"/> rounds half-even. <see cref="Feldera"/> rounds toward
/// zero, so a later <c>ROUND(…, n)</c> sees the truncated digits rather than an
/// already-rounded quotient. With half-even, <c>ROUND(0.05844998…, 4)</c> computed through
/// a scale-6 quotient gives 0.0585. Feldera, and the exact value, give 0.0584.</description></item>
/// <item><description><b><c>AVG</c> of an INTEGER or BIGINT:</b> its type.
/// <see cref="Default"/> makes it DOUBLE, as DuckDB does (the sum still kept exactly, in Int128,
/// and divided once, so it doesn't depend on row order). <see cref="Feldera"/> gives it the
/// argument's type, as Calcite does: the sum, kept in a wider integer so it cannot overflow,
/// divided by the count and truncated toward zero, so <c>AVG</c> of 1 and 2 is 1 and of
/// −1 and −2 is −1. (PostgreSQL's is NUMERIC, which neither dialect follows.) AVG of a
/// DECIMAL or a DOUBLE is the same in both.</description></item>
/// <item><description><b><c>CAST(VARCHAR AS INTEGER / BIGINT)</c>:</b> what text is an integer.
/// <see cref="Default"/> parses any number and rounds it, as DuckDB does (<c>'12.5'</c> is 13).
/// <see cref="Feldera"/> trims surrounding whitespace and accepts only a sign and digits, as
/// Feldera's sqllib does, so <c>'12.5'</c> is an error (docs/design-data-errors.md). The resolver
/// stamps it on the cast (<c>ResolvedCast.StrictIntegerText</c>).</description></item>
/// <item><description><b>Three-argument <c>REGEXP_REPLACE</c>:</b> which matches it replaces and how it
/// reads the replacement. <see cref="Default"/> replaces the first match, with PostgreSQL's
/// <c>\1</c> references, as PostgreSQL and DuckDB do. <see cref="Feldera"/> replaces every match
/// with Rust's <c>$1</c> / <c>${name}</c> references, as Feldera's <c>regexp_replace3___</c> does.
/// The four-argument form, with flags, is PostgreSQL's in both. Decided 2026-12-10; the resolver
/// stamps it on the call (<c>ResolvedFunctionCall.Dialect</c>).</description></item>
/// <item><description><b><c>CAST(DOUBLE / REAL / BOOLEAN AS VARCHAR)</c>:</b> the text.
/// <see cref="Default"/> and <see cref="Feldera"/> write it as Feldera does (ryu: <c>1e-5</c>,
/// <c>1e300</c>, <c>NaN</c>; <c>TRUE</c>); <see cref="DuckDb"/> as DuckDB does (fmt: <c>1e-05</c>,
/// <c>1e+300</c>, <c>nan</c>, an exponent from 10^16 and below 0.0001; <c>true</c>). The resolver
/// stamps it on the cast (<c>ResolvedCast.DuckDbText</c>).</description></item>
/// <item><description><b>Integers past BIGINT:</b> the type of an integer literal past BIGINT and of
/// <c>SUM</c> of an INTEGER or BIGINT. <see cref="DuckDb"/> makes both a HUGEINT
/// (<see cref="SqlHugeintType"/>), as DuckDB 2.0.1 does: <c>9223372036854775808</c> up to 2^127 − 1 is a
/// HUGEINT literal (<c>-9223372036854775808</c> a BIGINT), and the sum of two BIGINT maxima is
/// 18446744073709551614. <see cref="Default"/> and <see cref="Feldera"/> keep such a literal a
/// DECIMAL(38, 0) and the sum a BIGINT, which raises past 2^63. A HUGEINT sums into a HUGEINT in every
/// dialect. Decided with the user on 2026-12-19 (docs/design-hugeint.md); the resolver reads the dialect
/// where it types the literal and the SUM.</description></item>
/// </list>
/// <para>The first two were found by the TPC-DI re-validation against Feldera (issue #6), AVG by
/// the sqllogictest gate, which runs under <see cref="Feldera"/>, and REGEXP_REPLACE beside the
/// DuckDB reference oracle. The ivm-bench models
/// are written against Feldera, so <c>DbspNetEngine</c> compiles with <see cref="Feldera"/>.
/// It sits beside <see cref="NullCollation"/> and numeric-string coercion, the other two
/// Feldera-compatibility switches.</para>
/// </remarks>
public enum SqlDialect
{
    /// <summary>DbspNet's long-standing behaviour: microsecond epoch casts, half-even decimal division,
    /// AVG of an integer as a DOUBLE, REGEXP_REPLACE of the first match.</summary>
    Default,

    /// <summary>Feldera's (Calcite/sqllib) behaviour: millisecond epoch casts, toward-zero decimal division,
    /// AVG of an integer in the integer's type, REGEXP_REPLACE of every match.</summary>
    Feldera,

    /// <summary>DuckDB 2.0.1's behaviour, for programs whose results must be DuckDB's (Logicanet's): as
    /// <see cref="Default"/>, which follows DuckDB already, a DOUBLE, REAL or BOOLEAN cast to VARCHAR
    /// written as DuckDB writes it, and an integer literal past BIGINT and SUM of an integer a HUGEINT.</summary>
    DuckDb,
}

/// <summary>
/// The <see cref="SqlDialect"/> in force while a program is resolved. The resolver
/// stamps it onto the nodes it affects (<c>ResolvedCast.NumericEpochMillis</c>,
/// <c>ResolvedCast.StrictIntegerText</c>,
/// <c>ResolvedBinary.DecimalDivisionTowardZero</c>, <c>ResolvedFunctionCall.Dialect</c>), so both expression compilers read it
/// from the plan and never from this thread-static.
/// </summary>
internal static class SqlDialectMode
{
    [ThreadStatic]
    private static SqlDialect _dialect;

    /// <summary>The active dialect; <see cref="SqlDialect.Default"/> on an unset thread.</summary>
    internal static SqlDialect Dialect
    {
        get => _dialect;
        set => _dialect = value;
    }

    internal static bool IsFeldera => _dialect == SqlDialect.Feldera;

    internal static bool IsDuckDb => _dialect == SqlDialect.DuckDb;
}
