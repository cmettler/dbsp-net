// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>Which queries have one <see cref="PlanFingerprint"/>: none of two that compute something else.</summary>
public class PlanFingerprintOfQueriesTests
{
    /// <summary>Queries of which each computes something else than all others.</summary>
    private static readonly string[] Different =
    [
        .. new[]
        {
            "1", "2", "-1", "1.0", "1.00", "1e0", "'1'", "'2'", "''", "'ä'", "'a'", "TRUE", "FALSE", "NULL", "CAST(1 AS BIGINT)", "CAST(1 AS SMALLINT)",
            "CAST(NULL AS INT)", "CAST(NULL AS BIGINT)", "CAST('x' AS VARCHAR(3))", "CAST(0 AS DOUBLE)", "-CAST(0 AS DOUBLE)", "0e0", "-0e0", "0.1e0",
            "123456789012345678901234567890.12", "123456789012345678901234567890.13", "DATE '2026-01-01'", "DATE '2026-01-02'",
            "TIMESTAMP '2026-01-01 00:00:00'", "TIMESTAMP '2026-01-01 00:00:01'", "x", "y", "x + y", "y + x", "x - y", "x + 1", "x + 2",
            "CASE WHEN x > 1 THEN 1 ELSE 0 END", "CASE WHEN x > 1 THEN 0 ELSE 1 END", "x IN (1, 2)", "x IN (1, 3)", "x NOT IN (1, 2)", "x BETWEEN 1 AND 2",
            "ABS(x)", "FLOOR(x)", "COALESCE(x, 1)", "COALESCE(x, 2)", "x IS NULL", "x IS NOT NULL", "CAST(x AS VARCHAR) LIKE '1%'", "CAST(x AS VARCHAR) LIKE '2%'",
        }.Select(e => $"SELECT {e} AS a FROM t"),
        "SELECT x, y FROM t",
        "SELECT x FROM t WHERE x > 1",
        "SELECT x FROM t WHERE x > 2",
        "SELECT DISTINCT x FROM t",
        "SELECT k FROM f",
        "SELECT x FROM t LIMIT 1",
        "SELECT x FROM t ORDER BY x LIMIT 1",
        "SELECT x FROM t ORDER BY x DESC LIMIT 1",
        "SELECT x FROM t ORDER BY x LIMIT 2",
        "SELECT t.x FROM t JOIN f ON t.x = f.k",
        "SELECT t.x FROM t LEFT JOIN f ON t.x = f.k",
        "SELECT t.x FROM t JOIN f ON t.x = f.v",
        "SELECT x FROM t UNION ALL SELECT x FROM t",
        "SELECT x FROM t UNION ALL SELECT y FROM t",
        "SELECT x FROM t UNION SELECT y FROM t",
        "SELECT SUM(x) FROM t",
        "SELECT MAX(x) FROM t",
        "SELECT SUM(x) FROM t GROUP BY y",
        "SELECT COUNT(x) FROM t GROUP BY y",
        "SELECT COUNT(DISTINCT x) FROM t GROUP BY y",
        "SELECT RANK() OVER (PARTITION BY x ORDER BY y) FROM t",
        "SELECT RANK() OVER (PARTITION BY y ORDER BY x) FROM t",
        "SELECT DENSE_RANK() OVER (PARTITION BY y ORDER BY x) FROM t",
        "WITH RECURSIVE r AS (SELECT id, x FROM t UNION SELECT r.id, f.v FROM r JOIN f ON r.x = f.k) SELECT * FROM r",
        "WITH RECURSIVE r AS (SELECT id, y FROM t UNION SELECT r.id, f.v FROM r JOIN f ON r.y = f.k) SELECT * FROM r",
        "WITH TRAMPOLINE w(b, x) BRANCH(b) AS (SELECT 1, x FROM t BRANCH 1: SELECT 0, x + 1 FROM w) SELECT * FROM w",
        "WITH TRAMPOLINE w(b, x) BRANCH(b) AS (SELECT 1, x FROM t BRANCH 1: SELECT 0, x + 2 FROM w) SELECT * FROM w",
    ];

    /// <summary>The same by other names of tables, CTEs and what stands in a loop.</summary>
    public static TheoryData<string, string> Same => new()
    {
        { "SELECT u.x FROM t u", "SELECT x FROM t" },
        { "WITH c AS (SELECT x FROM t) SELECT c.x FROM c", "WITH d AS (SELECT x FROM t) SELECT e.x FROM d e" },
        {
            "WITH RECURSIVE r AS (SELECT id, x FROM t UNION SELECT r.id, f.v FROM r JOIN f ON r.x = f.k) SELECT * FROM r",
            "WITH RECURSIVE s AS (SELECT id, x FROM t UNION SELECT s.id, g.v FROM s JOIN f g ON s.x = g.k) SELECT * FROM s"
        },
        {
            "WITH TRAMPOLINE w(b, x) BRANCH(b) AS (SELECT 1, x FROM t BRANCH 1: SELECT 0, f.v FROM w JOIN f ON w.x = f.k) SELECT * FROM w",
            "WITH TRAMPOLINE z(b, x) BRANCH(b) AS (SELECT 1, x FROM t BRANCH 1: SELECT 0, g.v FROM z JOIN f g ON z.x = g.k) SELECT * FROM z"
        },
    };

    [Fact]
    public void WhatComputesSomethingElse_HasAnother()
    {
        var of = Different.ToLookup(FingerprintOf);
        Assert.All(of, same => Assert.Single(same));
        Assert.All(Different, query => Assert.Equal([query], of[FingerprintOf(query)]));
    }

    [Theory]
    [MemberData(nameof(Same))]
    public void NamesOfTables_DoNotCount(string one, string other) => Assert.Equal(FingerprintOf(one), FingerprintOf(other));

    private static string FingerprintOf(string query) => PlanFingerprint.OfQuery(PlanOptimizer.Optimize(TrampolineHarness.Resolve(query)));
}
