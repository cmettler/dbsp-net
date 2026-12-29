// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Defaults of <see cref="SqlDialect.DuckDb"/> that the places DuckDB 2.0.1 differs from upstream's (issue #116) found
/// left at the other dialects' (2026-12-22), against DuckDB 2.0.1 through <see cref="DuckDbStepOracle"/>:
/// after every step of random multiset inserts and deletes into <c>a(g, v)</c> and <c>b(g, v)</c>, every
/// compile path and the batch oracle equal DuckDB's rows. The NULL order: DuckDB sorts a NULL last in both
/// directions, so its dialect's collation is <see cref="NullCollation.Last"/> (it was <see cref="NullCollation.High"/>,
/// a NULL first under DESC), in an <c>ORDER BY … LIMIT</c>, a window's ranks, offsets and frames, a <c>ROW_NUMBER</c>
/// filter and an ordered aggregate. Text beside a number: DuckDB casts the text to the number's type in an equality
/// (<c>=</c>, <c>&lt;&gt;</c>, <c>IS DISTINCT FROM</c>, a simple CASE, an IN list, a join's ON, a correlated subquery's
/// equality, a HAVING), and a string literal so in an order too (<c>v &lt; '2'</c>, <c>BETWEEN</c>); DbspNet refused both.
/// <c>FLOAT</c>: DuckDB's is a 4-byte FLOAT, DbspNet's REAL (a DOUBLE PRECISION before); <c>FLOAT4</c>, <c>FLOAT8</c> and
/// <c>FLOAT(p)</c> as DuckDB reads them.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class DialectDefaultsDuckDbTests
{
    public static TheoryData<string, string> NullOrderQueries => new()
    {
        { "order-by-desc-limit", "SELECT g, v FROM a ORDER BY v DESC, g LIMIT 3" },
        { "order-by-limit-offset", "SELECT g, v FROM a ORDER BY v, g DESC LIMIT 4 OFFSET 1" },
        { "rank-desc", "SELECT g, v, rank() OVER (ORDER BY v DESC) FROM a" },
        { "dense-rank-desc-by-partition", "SELECT g, v, dense_rank() OVER (PARTITION BY g ORDER BY v DESC) FROM a" },
        { "row-number-desc", "SELECT g, v, row_number() OVER (ORDER BY v DESC, g) FROM a" },
        { "lag-desc", "SELECT v, lag(v) OVER (ORDER BY v DESC) FROM a" },
        { "range-frame-desc", "SELECT g, v, count(*) OVER (ORDER BY v DESC) FROM a" },
        { "range-frame-desc-by-partition", "SELECT g, v, sum(g) OVER (PARTITION BY g ORDER BY v DESC) FROM a" },
        { "row-number-filter", "SELECT g, v FROM (SELECT g, v, row_number() OVER (PARTITION BY g ORDER BY v DESC) AS rn FROM a) q WHERE rn <= 1" },
        { "ordered-aggregates", "SELECT g, string_agg(COALESCE(CAST(v AS VARCHAR), 'n'), ',' ORDER BY v DESC), list(v ORDER BY v DESC)[1], list(g ORDER BY v DESC)[1] FROM a GROUP BY g" },
    };

    public static TheoryData<string, string> TextBesideANumberQueries => new()
    {
        { "equalities", "SELECT g, v, CAST(v AS VARCHAR) = g, CAST(v AS VARCHAR) <> g, g = CAST(v AS VARCHAR), CAST(v AS VARCHAR) || '.5' = g, " +
            "CAST(v AS VARCHAR) = 1, CAST(g AS VARCHAR) = CAST(v AS DOUBLE) / 2, CAST(v AS VARCHAR) IS DISTINCT FROM g FROM a" },
        { "in-lists", "SELECT g, v, CAST(v AS VARCHAR) IN (g, 2), v IN (CAST(g AS VARCHAR), '1'), CAST(v AS VARCHAR) NOT IN (g, 2), CAST(g AS VARCHAR) IN ('1', 2) FROM a" },
        { "simple-case", "SELECT g, CASE CAST(v AS VARCHAR) WHEN g THEN 'g' WHEN 2 THEN 'two' ELSE 'other' END FROM a" },
        { "string-literals-in-orders", "SELECT g, v, v < '2', v >= '1.5', '1' > g, v BETWEEN '0' AND '1.4' FROM a" },
        { "join-on", "SELECT a.g, a.v, b.g, b.v FROM a JOIN b ON CAST(a.v AS VARCHAR) = b.g" },
        { "left-join-on", "SELECT a.g, b.v FROM a LEFT JOIN b ON a.g = CAST(b.v AS VARCHAR) || '.0'" },
        { "correlated", "SELECT g, v FROM a WHERE EXISTS (SELECT 1 FROM b WHERE CAST(b.v AS VARCHAR) = a.g)" },
        { "having", "SELECT g, COUNT(*) FROM a GROUP BY g HAVING CAST(MAX(v) AS VARCHAR) = g" },
    };

    public static TheoryData<string, string> FloatQueries => new()
    {
        { "float-type-names", "SELECT g, v, CAST(v AS FLOAT) / 3, CAST(v AS FLOAT4) / 3, CAST(v AS FLOAT8) / 3, CAST(v AS FLOAT(24)) / 3, CAST(v AS FLOAT(25)) / 3, " +
            "CAST(CAST(v AS FLOAT) / 3 AS VARCHAR), CAST(CAST(v AS FLOAT) / 3 AS DOUBLE), v::float / 7 FROM a" },
        { "float-aggregates", "SELECT g, SUM(CAST(v AS FLOAT) / 3), MIN(CAST(v AS FLOAT) / 3), MAX(v::float4 / 7) FROM a GROUP BY g" },
        { "float-comparisons", "SELECT g, v, CAST(v AS FLOAT) / 10 = 0.1, CAST(v AS FLOAT) / 10 + CAST(0.2 AS FLOAT) = 0.3 FROM a" },
    };

    [Theory]
    [MemberData(nameof(NullOrderQueries))]
    public void NullOrder_EveryStep_EqualsDuckDb(string name, string sql) =>
        DuckDbStepOracle.EveryStep_EqualsDuckDb(name, sql, dialect: SqlDialect.DuckDb);

    [Theory]
    [MemberData(nameof(TextBesideANumberQueries))]
    public void TextBesideANumber_EveryStep_EqualsDuckDb(string name, string sql) =>
        DuckDbStepOracle.EveryStep_EqualsDuckDb(name, sql, dialect: SqlDialect.DuckDb);

    [Theory]
    [MemberData(nameof(FloatQueries))]
    public void Float_EveryStep_EqualsDuckDb(string name, string sql) =>
        DuckDbStepOracle.EveryStep_EqualsDuckDb(name, sql, dialect: SqlDialect.DuckDb);
}
