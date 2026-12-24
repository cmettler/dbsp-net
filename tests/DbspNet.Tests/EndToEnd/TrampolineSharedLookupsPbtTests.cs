// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.EndToEnd;

/// <summary><see cref="TrampolinePbtTests"/> for programs that look in the same table under the same key in several places
/// (docs/design-trampoline.md, One lookup for all branches).</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineSharedLookupsPbtTests
{
    /// <summary>The programs, whether they run in the linear mode, and how many lookups they have: each for itself, and shared.</summary>
    public static TheoryData<string, string, bool, int, int> Shared => new()
    {
        {
            // What the branches have in common and what not: a filter on what is found, the columns that are read.
            "ways",
            """
            WITH TRAMPOLINE w(b, n, start, at) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, id, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 + e.dst % 3 ELSE 0 END, w.n - 1, w.start, e.dst FROM w JOIN e ON w.at = e.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 + e.dst % 3 ELSE 0 END, w.n - 1, e.src, e.dst + 1 FROM w JOIN e ON w.at = e.src WHERE e.dst > w.start
              BRANCH 3: SELECT 0, w.n, 7, w.at FROM w JOIN e ON e.src = w.at)
            SELECT * FROM w
            """,
            true, 3, 1
        },
        {
            // More than the number of the branch says which rows a branch takes.
            "some-of-a-branch",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v, w.x FROM w JOIN f ON w.x = f.k WHERE w.y > 1 OR w.x = 2
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, f.v FROM w JOIN f ON w.x = f.k WHERE w.y IS NOT NULL)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // Rows of one branch, which no column tells apart, and by another column.
            "twice-in-a-branch",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, f.v, w.y FROM w JOIN f ON w.x = f.k
                        UNION ALL
                        SELECT CASE WHEN w.n > 1 THEN 1 ELSE 0 END, w.n - 1, w.x, f.v FROM w JOIN f ON w.y = f.k)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // One in the results of the other: these are two.
            "one-after-the-other",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, a.dst, c.dst FROM w JOIN e a ON w.x = a.src JOIN e c ON a.dst = c.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, c.dst, w.x FROM w JOIN e a ON w.y = a.src JOIN e c ON a.dst = c.src)
            SELECT * FROM w
            """,
            true, 4, 2
        },
        {
            // What follows a shared one is shared in its turn, a column of either type.
            "then-another-table",
            """
            WITH TRAMPOLINE w(b, n, x, r) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, CAST(y AS DOUBLE) FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v, w.r + 0.5 FROM w JOIN e ON w.x = e.src JOIN f ON e.dst = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x + f.v, CAST(e.dst AS DOUBLE) FROM w JOIN e ON w.x = e.src JOIN f ON e.dst = f.k WHERE w.r > 1.0)
            SELECT * FROM w
            """,
            true, 4, 2
        },
        {
            // Either of the two tables may be looked in once, but not both.
            "the-other-way-round",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w JOIN e ON w.x = e.src JOIN f ON e.dst = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN f ON w.x = f.k JOIN e ON f.v = e.src)
            SELECT * FROM w
            """,
            true, 4, 3
        },
        {
            // By another column of the table, in some of its rows, and in all: not the same.
            "not-the-same",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.x = e.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, e.src FROM w JOIN e ON w.x = e.dst
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.x = e.src WHERE e.dst > 2)
            SELECT * FROM w
            """,
            true, 3, 3
        },
        {
            // The same rows of a table, and a table that is a query.
            "in-a-query",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, m.v
                        FROM w JOIN e ON w.x = e.src AND e.dst > 1 JOIN (SELECT k, MAX(v) AS v FROM f GROUP BY k) m ON m.k = e.dst
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, m.v + 1
                        FROM w JOIN e ON w.x = e.src AND e.dst > 1 JOIN (SELECT k, MAX(v) AS v FROM f GROUP BY k) m ON m.k = e.dst)
            SELECT * FROM w
            """,
            true, 4, 2
        },
        {
            // By two columns, in either order.
            "by-two-columns",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.y, f.k FROM w JOIN f ON w.x = f.k AND w.y = f.v
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x, f.v FROM w JOIN f ON w.x = f.v AND f.k = w.y)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // By the table's INTEGER and by the same as a BIGINT.
            "of-two-types",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, CAST(y AS BIGINT) FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v, w.y FROM w JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x, CAST(f.v AS BIGINT) FROM w JOIN f ON w.y = f.k)
            SELECT * FROM w
            """,
            true, 2, 2
        },
        {
            // A NULL finds a NULL in one branch only.
            "null-or-not",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON w.x IS NOT DISTINCT FROM f.k
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON f.k IS NOT DISTINCT FROM w.x)
            SELECT * FROM w
            """,
            true, 3, 2
        },
        {
            // The same rows of the same table under the same columns, but a NULL finds a NULL only in the INTERSECT.
            "intersect-or-join",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN c.x > 1 THEN 0 ELSE 2 END, 1, c.x, c.y FROM (SELECT x, y FROM w INTERSECT SELECT k, v FROM f) c
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, d.v FROM w JOIN (SELECT DISTINCT k, v FROM f) d ON w.x = d.k AND w.y = d.v)
            SELECT * FROM w
            """,
            false, 2, 2
        },
        {
            // A query of all columns of a table is that table.
            "all-of-it",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, d.a FROM w JOIN (SELECT k AS b, v AS a FROM f) d ON w.x = d.b)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // Rows that find nothing stay, in one branch only if a pair is as it should be.
            "left",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, COALESCE(f.v, 1), w.y FROM w LEFT JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, f.v, f.k FROM w LEFT JOIN f ON w.x = f.k AND f.v > w.y
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, f.v FROM f RIGHT JOIN w ON w.x = f.k WHERE f.v IS NULL OR w.y > 1)
            SELECT * FROM w
            """,
            true, 3, 1
        },
        {
            // Rows that find nothing stay in one branch and go in the other.
            "left-or-not",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w LEFT JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON w.x = f.k)
            SELECT * FROM w
            """,
            true, 2, 2
        },
        {
            // A value for each row, 0 where there is none.
            "scalar",
            """
            WITH TRAMPOLINE w(b, n, x, c) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, 0 FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.x + 1, (SELECT CAST(COUNT(*) AS INT) FROM f WHERE f.k = w.x) FROM w
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, (SELECT CAST(COUNT(*) AS INT) FROM f WHERE f.k = w.x), w.c FROM w WHERE w.c < 3)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            "exists",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.x + 1, w.y FROM w WHERE EXISTS (SELECT 1 FROM e WHERE e.src = w.x)
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, w.y, w.x FROM w WHERE EXISTS (SELECT 1 FROM e WHERE e.src = w.x)
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, w.x FROM w WHERE NOT EXISTS (SELECT 1 FROM e WHERE e.src = w.x))
            SELECT * FROM w
            """,
            true, 3, 2
        },
        {
            // What is found is read twice, by two unions.
            "read-twice",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: WITH c AS (SELECT w.n AS n, w.y AS y, e.dst AS d FROM w JOIN e ON w.x = e.src)
                        SELECT CASE WHEN n > 0 THEN 2 ELSE 0 END, n - 1, d, y FROM c UNION ALL SELECT 0, n, y, d FROM c WHERE d > 2
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst, w.y FROM w JOIN e ON w.x = e.src)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // Labels that are BIGINT, and a constant that the branches do not have in common.
            "wide-labels",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT CAST(1 + id % 2 AS BIGINT), 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.x = e.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 2, w.b + e.dst FROM w JOIN e ON w.x = e.src)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // In rounds: what is found is counted, in each branch for itself.
            "in-rounds",
            """
            WITH TRAMPOLINE w(b, n, x, c) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, 0 FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, e.dst, CAST(COUNT(*) AS INT) FROM w JOIN e ON w.x = e.src GROUP BY w.n, e.dst
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, MIN(e.dst), w.c FROM w JOIN e ON w.x = e.src GROUP BY w.n, w.c)
            SELECT * FROM w
            """,
            false, 2, 1
        },
    };

    private static readonly string[] Kinds = ["IncrementalJoinOp", "IncrementalLeftJoinOp", "BlockedJoinOp", "TrampolineLookupOp"];

    [Theory]
    [MemberData(nameof(Shared))]
    public void EveryStep_IsTheDefinition(string name, string query, bool linear, int apart, int shared)
    {
        var plan = TrampolineHarness.Resolve(query);
        Assert.Equal(linear, !Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        Assert.Equal((apart, shared), (Lookups(plan, false), Lookups(plan, true)));
        TrampolinePbtTests.Check(name, query, linear);
    }

    /// <summary>With several workers the rows of all branches go to the table's keys together: one exchange for them and one for what
    /// they send, where each branch had its own.</summary>
    [Theory]
    [InlineData(false, 6)]
    [InlineData(true, 2)]
    public void OnSeveralWorkers_TwoExchangesATick(bool shares, int exchanges)
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, start, at) BRANCH(b) AS (
              SELECT 1 + id % 3, id, x FROM t
              BRANCH 1: SELECT e.dst % 4, w.start, e.dst FROM w JOIN e ON w.at = e.src WHERE e.src < e.dst
              BRANCH 2: SELECT e.dst % 4, w.at, e.dst FROM w JOIN e ON w.at = e.src WHERE e.src < e.dst
              BRANCH 3: SELECT e.dst % 4, w.start, e.dst + 1 FROM w JOIN e ON w.at = e.src WHERE e.src < e.dst)
            SELECT * FROM w
            """);
        Assert.True(PlanToCircuit.TryCompileParallel(plan, 4, out var q, options: new CompileOptions { TrampolineSharesLookups = shares }));
        using (q)
        {
            Assert.All(q!.Circuit.Replicas, r => Assert.Equal(
                exchanges,
                Assert.Single(r.Operators.OfType<TrampolineOp>()).Circuit.Operators.Count(o => o.GetType().Name.StartsWith("Exchange", StringComparison.Ordinal))));
        }
    }

    /// <summary>What a branch computes from what it finds, it computes for its own rows: here one divides by what is 0 in those of the
    /// other, which has fewer columns.</summary>
    [Fact]
    public void WhatABranchDividesBy_IsOfItsOwnRows()
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, x, y) BRANCH(b) AS (
              SELECT 1 + id, x, y FROM t
              BRANCH 1: SELECT 0, w.y, e.dst FROM w JOIN f ON w.x = f.k JOIN e ON e.src = 12 / f.v
              BRANCH 2: SELECT 0, g.v, 0 FROM w JOIN f ON w.x = f.k JOIN f g ON g.k = w.y)
            SELECT x, y FROM w
            """);
        Assert.Equal((4, 3), (Lookups(plan, false), Lookups(plan, true)));
        var q = PlanToCircuit.Compile(plan);
        q.Table("e").Push([([4, 9], 1)]);
        q.Table("f").Push([([1, 3], 1), ([2, 0], 1)]);
        q.Table("t").Push([([0, 1, 7], 1), ([1, 2, 1], 1)]);
        q.Step();
        Assert.Equal("(3,0)*1 (7,9)*1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>Random programs, also in others: sharing never makes a lookup more, and often some fewer.</summary>
    [Fact]
    public void OfAnyShape_NoneMore()
    {
        var (programs, share, saved) = (0, 0, 0);
        Gen.Int.Sample(
            seed =>
            {
                var r = new Random(seed);
                var shape = new TrampolineShape(r, errors: false, cyclic: r.Next(3) == 0);
                var sql = shape.Build();
                var plan = TrampolineHarness.Resolve(r.Next(3) == 0 ? shape.Within(sql) : sql, rounds: r.Next(4) == 0, TrampolineShape.G);
                var (apart, shared) = (Lookups(plan, false), Lookups(plan, true));
                Assert.True(shared <= apart, $"{shared} lookups instead of {apart}\n{sql}");
                Interlocked.Increment(ref programs);
                Interlocked.Add(ref share, shared < apart ? 1 : 0);
                Interlocked.Add(ref saved, apart - shared);
            },
            iter: OracleDepth.Iterations(1200));
        Assert.True(share * 6 > programs && saved > 2 * share, $"{share} of {programs} programs share, {saved} lookups less");
    }

    private static int Lookups(LogicalPlan plan, bool shares) =>
        PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolineSharesLookups = shares })
            .Circuit.Operators.OfType<TrampolineOp>().Sum(Lookups);

    private static int Lookups(TrampolineOp trampoline) => trampoline.Circuit.Operators.Sum(o =>
        o is TrampolineOp inner ? Lookups(inner) : Kinds.Any(k => o.GetType().Name.StartsWith(k, StringComparison.Ordinal)) ? 1 : 0);
}
