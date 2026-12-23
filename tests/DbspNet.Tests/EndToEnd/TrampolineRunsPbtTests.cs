// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Compiler;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Trampolines that look nothing up, whose rows run many rounds at a time: interpreted, compiled and round by round
/// they are what the definition gives (<see cref="TrampolinePbtTests"/>).
/// </summary>
public class TrampolineRunsPbtTests
{
    /// <summary>Programs, and whether their runs can be compiled.</summary>
    public static TheoryData<string, bool, string> Programs => new()
    {
        {
            "gcd", true,
            """
            WITH TRAMPOLINE g(b, id, x, y) BRANCH(b) AS (
              SELECT 1, id, COALESCE(x, 0), COALESCE(y, 0) FROM t
              BRANCH 1: SELECT CASE WHEN y = 0 THEN 0 ELSE 1 END, id, CASE WHEN y = 0 THEN x ELSE y END,
                               CASE WHEN y = 0 THEN 0 ELSE x % y END FROM g)
            SELECT * FROM g
            """
        },
        {
            // Rows that become equal on their way.
            "converging", true,
            """
            WITH TRAMPOLINE w(b, n, r) BRANCH(b) AS (
              SELECT 1, id, 0 FROM t
              BRANCH 1: SELECT CASE WHEN r = 11 THEN 0 ELSE 1 END, n / 2, r + 1 FROM w)
            SELECT * FROM w
            """
        },
        {
            // NULLs in columns, predicates and results; rows dropped on the way.
            "nulls", true,
            """
            WITH TRAMPOLINE w(b, r, x, y) BRANCH(b) AS (
              SELECT 1, 0, x, y FROM t WHERE x IS NULL OR x < 4
              BRANCH 1: SELECT CASE WHEN r > 3 THEN 0 ELSE 2 END, r + 1, y, CASE WHEN x < y THEN x + 1 END FROM w
              BRANCH 2: SELECT CASE WHEN x = y THEN 0 ELSE 1 END, r + 1, x, COALESCE(y, r) FROM w WHERE x < 3 OR x IS NULL)
            SELECT * FROM w
            """
        },
        {
            "types", true,
            """
            WITH TRAMPOLINE w(b, r, s, d, c, f) BRANCH(b) AS (
              SELECT 1, 0, CAST(id AS VARCHAR), CAST(x AS DOUBLE PRECISION), CAST(id AS DECIMAL(12, 3)), y IS NULL FROM t
              BRANCH 1: SELECT CASE WHEN r = 4 THEN 0 ELSE 1 END, r + 1, s || CAST(r AS VARCHAR), d * 0.5E0 + r,
                               CAST(c * 1.5 AS DECIMAL(12, 3)), NOT f OR d > 2 FROM w)
            SELECT * FROM w
            """
        },
        {
            // A column computed once and used three times.
            "derived", true,
            """
            WITH TRAMPOLINE w(b, a, c) BRANCH(b) AS (
              SELECT 1, id, 3 FROM t
              BRANCH 1: SELECT CASE WHEN s > 20 OR c = 0 THEN 0 ELSE 1 END, s, c - 1
                        FROM (SELECT a * a + c AS s, c FROM w) q WHERE s <> 7)
            SELECT * FROM w
            """
        },
        {
            "computed-labels", true,
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT COALESCE(y % 3, 0), 4, id FROM t
              BRANCH 2: SELECT v % 3, n - 1, v + 1 FROM w WHERE n > 0
              BRANCH 1: SELECT 2 * (n % 2), n - 1, v FROM w WHERE n > 0)
            SELECT * FROM w
            """
        },
        {
            "tee", true,
            """
            WITH RECURSIVE w(b, n, v) USING TRAMPOLINE (b) AS (
              (SELECT 1 + id % 3, 5, x FROM t)
              BRANCH 1 TEE: (SELECT CASE WHEN n > 1 THEN 2 ELSE 0 END, n - 1, v FROM w)
              BRANCH 2: (SELECT 3, n, v + n FROM w)
              BRANCH 3 TEE: (SELECT 1, n - 1, v FROM w WHERE n > 0))
            SELECT * FROM w
            """
        },
        {
            // The round is a column: what has not come out by the limit is forgotten.
            "return-at", true,
            """
            WITH TRAMPOLINE (RETURN AT RECURSION LIMIT 3) w(b, n, id) BRANCH(b) AS (
              SELECT 1, id, id FROM t
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, id FROM w)
            SELECT * FROM w
            """
        },
        {
            // A type that is not compiled.
            "lists", false,
            """
            WITH TRAMPOLINE w(b, n, l) BRANCH(b) AS (
              SELECT 1, id, [x] FROM t
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, [l[1] + n] FROM w)
            SELECT * FROM w
            """
        },
    };

    [Theory]
    [MemberData(nameof(Programs))]
    public void Runs_EveryStep_AreTheDefinition(string name, bool compiled, string query)
    {
        var q = PlanToCircuit.Compile(TrampolineHarness.Resolve(query), options: new CompileOptions { TrampolineRuns = new(BurstsBeforeFaster: 0) });
        var run = Assert.Single(q.Circuit.Operators.OfType<TrampolineRunOp<StructuralRow>>());
        q.Table("t").Insert(1, 2, 4);
        q.Step();
        Assert.Equal(compiled, run.IsFaster);
        TrampolinePbtTests.Check(name, query, linear: !query.Contains("LIMIT", StringComparison.Ordinal), runs: true);
    }

    /// <summary>What looks something up, sends out several rows or looks at several goes round in a circuit.</summary>
    [Theory]
    [InlineData("SELECT 0, w.n FROM w JOIN e ON e.src = w.n")]
    [InlineData("SELECT 0, n FROM w UNION ALL SELECT 0, n + 1 FROM w")]
    [InlineData("SELECT 0, MAX(n) FROM w")]
    [InlineData("SELECT 0, n FROM w WHERE n > (SELECT MAX(src) FROM e)")]
    public void OtherPrograms_DoNotRun(string branch)
    {
        var q = PlanToCircuit.Compile(TrampolineHarness.Resolve(
            $"WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: {branch}) SELECT * FROM w"));
        Assert.Empty(q.Circuit.Operators.OfType<TrampolineRunOp<StructuralRow>>());
        Assert.Single(q.Circuit.Operators.OfType<TrampolineOp>());
    }
}
