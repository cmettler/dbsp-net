// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.EndToEnd;

/// <summary><see cref="TrampolinePbtTests"/> for programs that look rows up in a table that may hold nothing for them
/// (docs/design-trampoline.md, Lookups).</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineLookupPbtTests
{
    /// <summary>The programs, and in how many lookups.</summary>
    public static TheoryData<string, string, int> Lookups => new()
    {
        {
            // What a row gives for nothing found goes on and comes back to the lookup.
            "until-not-padded",
            """
            WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
              SELECT 1, id FROM t
              BRANCH 1: SELECT 0, at FROM w
                        UNION ALL
                        SELECT 1, (at + 1) % 5 FROM w LEFT JOIN f ON f.k = w.at AND f.v >= w.at WHERE f.k IS NULL)
            SELECT * FROM w
            """,
            1
        },
        {
            // Both what is found and what is not go on.
            "left-either-way",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, COALESCE(f.v, w.y + 1), f.k FROM w LEFT JOIN f ON w.x = f.k AND f.v <> w.n)
            SELECT * FROM w
            """,
            1
        },
        {
            // An inner join in effect. If it is ever made one, its table has to be fed as a join's.
            "left-that-drops-what-is-not-found",
            """
            WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
              SELECT 1, id FROM t
              BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, e.dst FROM w LEFT JOIN e ON w.at = e.src WHERE e.dst >= 0)
            SELECT * FROM w
            """,
            1
        },
        {
            // The rows of the round on the right, their columns behind those of the table.
            "right",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, f.v, w.x FROM f RIGHT JOIN w ON f.k = w.x AND f.v >= COALESCE(w.y, 1))
            SELECT * FROM w
            """,
            1
        },
        {
            "without-a-key",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 2, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w LEFT JOIN f ON f.v > w.x
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, COALESCE(g.v, 0) + w.x FROM w LEFT JOIN (SELECT MAX(v) AS v FROM f h HAVING COUNT(*) > 1) g ON TRUE)
            SELECT * FROM w
            """,
            2
        },
        {
            // Of what moves with the bound only what it lets through or stops goes round again.
            "bounds",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1, 4, COALESCE(x, 0) FROM t
              BRANCH 1: SELECT CASE WHEN x > (SELECT MAX(v) FROM f) OR n = 0 THEN 0 ELSE 1 END, n - 1, x + 1
                        FROM w WHERE x < 3 + COALESCE((SELECT MIN(k) FROM f h HAVING COUNT(*) > 1), 2))
            SELECT * FROM w
            """,
            2
        },
        {
            "scalar-of-a-table",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT 1, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, v + (SELECT COUNT(*) FROM f WHERE f.k = w.v) FROM w)
            SELECT * FROM w
            """,
            1
        },
        {
            // One of the value another gives.
            "scalars-of-scalars",
            """
            WITH TRAMPOLINE w(b, n, v, u) BRANCH(b) AS (
              SELECT 1, 2, x, y FROM t
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, a, (SELECT MIN(f.k) FROM f WHERE f.v = c.a) + c.n
                        FROM (SELECT n, u, (SELECT MAX(f.v) FROM f WHERE f.k = w.v) AS a FROM w) c)
            SELECT * FROM w
            """,
            2
        },
        {
            // Over a column that may be NULL, NOT IN asks whether the table holds a NULL at all.
            "not-in",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 3, src FROM e
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src
                          WHERE e.dst NOT IN (SELECT k FROM f))
            SELECT * FROM w
            """,
            1
        },
        {
            "asked-in-the-select-list",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN n = 0 THEN 0 WHEN EXISTS (SELECT 1 FROM f WHERE f.k = w.x) THEN 2 ELSE 1 END, n - 1, (x + 1) % 5 FROM w
              BRANCH 2: SELECT CASE WHEN n = 0 THEN 0 WHEN x NOT IN (SELECT v FROM f) THEN 1 ELSE 2 END, n - 1,
                               CASE WHEN x IN (SELECT k FROM f WHERE f.v = w.n) THEN x ELSE 2 END FROM w)
            SELECT * FROM w
            """,
            6
        },
        {
            // Each looks up what the one before has found; a join and an anti-join between and behind them.
            "one-after-another",
            """
            WITH TRAMPOLINE w(b, n, at, was) BRANCH(b) AS (
              SELECT 1, 2, x, NULL FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, g.v, e.dst
                        FROM w LEFT JOIN f ON w.at = f.k JOIN e ON e.src = COALESCE(f.v, 0) LEFT JOIN f g ON g.k = e.dst AND g.v > 0
                        WHERE NOT EXISTS (SELECT 1 FROM t WHERE t.id = g.v))
            SELECT * FROM w
            """,
            2
        },
        {
            // Two branches that meet: without rounds their rows are one.
            "ways-that-meet",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1 + id % 2, 4, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 + w.n % 2 ELSE 0 END, w.n - 1, COALESCE(e.dst, w.at + 1) FROM w LEFT JOIN e ON w.at = e.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 + e.dst % 2 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src OR w.at = e.dst + 1
                        UNION ALL SELECT 0, w.n, f.v FROM w LEFT JOIN f ON w.at = f.k WHERE f.k IS NULL OR f.v > 1)
            SELECT * FROM w
            """,
            2
        },
    };

    [Theory]
    [MemberData(nameof(Lookups))]
    public void Lookup_EveryStep_IsTheDefinition(string name, string query, int lookups)
    {
        var plan = TrampolineHarness.Resolve(query);
        Assert.False(Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged, name);
        var trampoline = Assert.Single(PlanToCircuit.Compile(plan).Circuit.Operators.OfType<TrampolineOp>());
        Assert.Equal(lookups, trampoline.Circuit.Operators.Count(o => o.GetType().Name.StartsWith("TrampolineLookupOp", StringComparison.Ordinal)));
        TrampolinePbtTests.Check(name, query, linear: true);
    }

    public static TheoryData<string, string, string> Correlated =>
        TrampolineCorrelated.Programs(Lookups);

    /// <summary>The same for each row of a query around them.</summary>
    [Theory]
    [MemberData(nameof(Correlated))]
    public void Lookup_ForEachRow_IsTheDefinition(string name, string query, string filtered) =>
        TrampolineCorrelated.Check(name, query, filtered, linear: true);

    /// <summary>
    /// A row that gives the same after a change of the table as before does not go round again: a bound that moves and stops
    /// no other row, one more row that a NOT IN does not find, another entry that gives what the last one did.
    /// </summary>
    [Theory]
    [InlineData("SELECT CASE WHEN w.at > (SELECT MAX(k) FROM f) THEN 0 ELSE 1 END, w.at + 10 FROM w", 0, 55, 2)]
    [InlineData("SELECT CASE WHEN w.at > 70 THEN 0 ELSE 1 END, w.at + 10 FROM w WHERE w.at NOT IN (SELECT k + 100 FROM f)", 0, 300, 1)]
    [InlineData("SELECT CASE WHEN w.at > 70 OR w.at IN (SELECT k FROM f) THEN 0 ELSE 1 END, w.at + 10 FROM w", 0, 50, 0)]
    [InlineData("SELECT CASE WHEN w.at > 70 OR f.v > 3 THEN 0 ELSE 1 END, w.at + 10 FROM w LEFT JOIN f ON w.at = f.k", 5, 50, 2)]
    public void WhatStaysTheSame_DoesNotGoRound(string branch, int insteadOf, int k, int ticks)
    {
        var plan = TrampolineHarness.Resolve($"WITH TRAMPOLINE w(b, at) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: {branch}) SELECT at FROM w");
        Assert.False(Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        var q = PlanToCircuit.Compile(plan);
        var trampoline = Assert.Single(q.Circuit.Operators.OfType<TrampolineOp>());

        q.Table("t").Push(Enumerable.Range(0, 5).Select(i => (new object?[] { 10 * i, 0, 0 }, 1L)));
        q.Table("f").Push([([50, 5], 1), ([5, null], 1), ([20, 1], 1)]);
        q.Step();
        Assert.True(trampoline.LastTicks > 4);

        // Another row of f, or this one in the place of one that is there.
        q.Table("f").Push(insteadOf == 0 ? [([k, 7], 1)] : [([k, insteadOf], -1), ([k, 7], 1)]);
        q.Step();
        Assert.Equal(ticks, trampoline.LastTicks);
        Assert.Empty(q.Current);
    }

    /// <summary>
    /// A row and what it would fail with come and go in one step, as often as not without ever being there together:
    /// only a pair that is there after a step may fail it.
    /// </summary>
    [Fact]
    public void APairThatNeverIs_MakesNoError()
    {
        const string query =
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1, 2, x FROM t WHERE x IS NOT NULL
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, COALESCE(12 / g.dst, 7 / (w.x - 1))
                        FROM w LEFT JOIN e g ON w.x % 4 = g.src AND 24 / (g.dst + w.x - 5) <> 2)
            SELECT * FROM w
            """;
        var plan = TrampolineHarness.Resolve(query);
        Assert.False(Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);

        // Rows that go, and new entries they cannot be computed with.
        var row = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 3], Gen.Int[0, 4]);
        var (taken, refused) = (0, 0);
        Gen.Select(row, Gen.Int[0, 2]).Array[1, 4].Array[2, 8].Sample(
            steps =>
            {
                using var one = new TrampolineRunning(plan, new CompileOptions { TrampolineTickRows = 1 }, 1, "one");
                using var two = new TrampolineRunning(plan, new CompileOptions(), 2, "two");
                var tables = new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal);
                foreach (var step in steps)
                {
                    var after = new Dictionary<string, ZSet<StructuralRow, Z64>>(tables, StringComparer.Ordinal);
                    foreach (var ((table, a, b), times) in step)
                    {
                        var (name, value) = table == 0 ? ("e", new StructuralRow(a, b)) : ("t", new StructuralRow(a, b, null));
                        var rows = after.GetValueOrDefault(name, ZSet<StructuralRow, Z64>.Empty);
                        after[name] = rows + ZSet.Singleton(value, new Z64((times == 0 ? 0 : 1) - rows.WeightOf(value).Value));
                    }

                    ZSet<StructuralRow, Z64> expected;
                    try
                    {
                        expected = TrampolineHarness.ByDefinition(query, after)!;
                    }
                    catch (DivideByZeroException)
                    {
                        Interlocked.Increment(ref refused);
                        continue;
                    }

                    Interlocked.Increment(ref taken);
                    foreach (var running in new[] { one, two })
                    {
                        foreach (var (name, rows) in after)
                        {
                            foreach (var (changed, weight) in rows - tables.GetValueOrDefault(name, ZSet<StructuralRow, Z64>.Empty))
                            {
                                running.Change(name, changed, weight.Value > 0);
                            }
                        }

                        running.Step();
                        Assert.Equal(TrampolineHarness.Show(expected), TrampolineHarness.Show(running.Sum));
                    }

                    tables = after;
                }
            },
            iter: OracleDepth.Iterations(400));
        Assert.True(taken > 100 && refused > 20, $"{taken} steps taken, {refused} not");
    }

    /// <summary>One that is there after the step does fail it.</summary>
    [Theory]
    [InlineData(1, "e", 1, 0)] // found, and what it gives cannot be computed
    [InlineData(2, "e", 2, 3)] // whether it matches cannot be computed
    [InlineData(1, "t", 7, 1)] // nothing is found, and what that gives cannot be computed
    public void APairThatIs_FailsTheStep(int x, string table, int a, int b)
    {
        using var q = new TrampolineRunning(
            TrampolineHarness.Resolve(
                """
                WITH TRAMPOLINE w(b, x) BRANCH(b) AS (
                  SELECT 1, x FROM t
                  BRANCH 1: SELECT 0, COALESCE(12 / g.dst, 7 / (w.x - 1)) FROM w LEFT JOIN e g ON w.x = g.src AND 24 / (g.dst + w.x - 5) <> 2)
                SELECT * FROM w
                """),
            new CompileOptions(),
            1,
            "one");
        q.Change("e", new StructuralRow(1, 1), true);
        if (table == "e")
        {
            q.Change("t", new StructuralRow(0, x, null), true);
        }

        q.Step();
        if (table == "e")
        {
            q.Change("e", new StructuralRow(a, b), true);
        }
        else
        {
            // The entry goes, and the row that found it is there from now on.
            q.Change("e", new StructuralRow(1, 1), false);
            q.Change("t", new StructuralRow(a, b, null), true);
        }

        Assert.ThrowsAny<ArithmeticException>(q.Step);
    }
}
