// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Defaults of <see cref="SqlDialect.DuckDb"/> that the places DuckDB 2.0.1 differs from upstream's (issue #116) found
/// left at the other dialects' (2026-12-22), against DuckDB 2.0.1 through <see cref="OuterJoinFiltersDuckDbTests"/>'
/// check: after every step of random multiset inserts and deletes into <c>a(g, v)</c> and <c>b(g, v)</c>, every
/// compile path and the batch oracle equal DuckDB's rows. The NULL order: DuckDB sorts a NULL last in both
/// directions, so its dialect's collation is <see cref="NullCollation.Last"/> (it was <see cref="NullCollation.High"/>,
/// a NULL first under DESC), in an <c>ORDER BY … LIMIT</c>, a window's ranks, offsets and frames, a <c>ROW_NUMBER</c>
/// filter and an ordered aggregate.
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

    [Theory]
    [MemberData(nameof(NullOrderQueries))]
    public void NullOrder_EveryStep_EqualsDuckDb(string name, string sql) =>
        OuterJoinFiltersDuckDbTests.EveryStep(name, sql, SqlDialect.DuckDb);
}
