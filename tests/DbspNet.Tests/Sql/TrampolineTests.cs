// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// Trampolines (docs/design-trampoline.md), worked out by hand. <see cref="EndToEnd.TrampolinePbtTests"/> compares them
/// with their definition over random changes.
/// </summary>
public class TrampolineTests
{
    private const string Reached =
        """
        WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
          SELECT 1, id FROM t
          BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, e.dst FROM w JOIN e ON w.at = e.src)
        SELECT at FROM w
        """;

    /// <summary>A pair of rows met on the way to a round's rows could fail what the round's own rows do not.</summary>
    [Fact]
    public void AnAsofJoinWhoseConditionMayRaise_IsRefused()
    {
        string Query(string condition) =>
            $"WITH TRAMPOLINE w(b, at) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: SELECT 0, e.dst FROM w ASOF JOIN e ON w.at >= e.src AND {condition}) SELECT at FROM w";
        var error = Assert.Throws<ResolveException>(() => TrampolineHarness.Resolve(Query("6 / (w.at + e.dst) > 0")));
        Assert.Contains("an ASOF join over a trampoline's working table whose ON", error.Message, StringComparison.Ordinal);
        Assert.NotNull(TrampolineHarness.Resolve(Query("w.at <> e.dst")));
    }

    /// <summary>Two rows of one key come to a branch in different rounds, the closer one first: the later one's round
    /// does not see it.</summary>
    [Fact]
    public void AnAsofJoin_FindsTheClosestRowOfItsRound()
    {
        var plan = TrampolineHarness.Resolve(
            """
            WITH TRAMPOLINE w(b, x, y) BRANCH(b) AS (
              SELECT id, x, y FROM t
              BRANCH 1: SELECT 2, x, y FROM w
              BRANCH 2: SELECT 0, w.x, w.y FROM f ASOF JOIN w ON f.k = w.x AND f.v < w.y)
            SELECT x, y FROM w
            """);
        var q = PlanToCircuit.Compile(plan);
        q.Table("f").Insert(7, 1);
        q.Table("t").Insert(2, 7, 5);
        q.Table("t").Insert(1, 7, 10);
        q.Step();
        Assert.Equal("(7,10)*1 (7,5)*1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>The same with the edges of a row looked up by a LATERAL subquery.</summary>
    private const string ReachedLaterally =
        """
        WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
          SELECT 1, id FROM t
          BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, o.dst FROM w, LATERAL (SELECT e.dst FROM e WHERE e.src = w.at) o)
        SELECT at FROM w
        """;

    private static void Edges(CompiledQuery q, int weight, params (int, int)[] edges)
    {
        foreach (var (src, dst) in edges)
        {
            if (weight > 0)
            {
                q.Table("e").Insert(src, dst);
            }
            else
            {
                q.Table("e").Delete(src, dst);
            }
        }
    }

    /// <summary>A row taken back must not keep itself alive by a cycle that is out of reach now: 2 was reached and is
    /// not any more, in the step that lets 2 lead to itself.</summary>
    [Theory]
    [InlineData(Reached, false, 1 << 16)]
    [InlineData(Reached, false, 1)]
    [InlineData(Reached, true, 1 << 16)]
    [InlineData(ReachedLaterally, false, 1 << 16)]
    public void ARowTakenBack_IsNotKeptByANewCycle(string query, bool rounds, int tickRows)
    {
        var plan = TrampolineHarness.Resolve(query, rounds);
        Assert.Equal(rounds, Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        var q = PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolineTickRows = tickRows });
        q.Table("t").Insert(1, 0, 0);
        Edges(q, 1, (1, 2), (2, 3));
        q.Step();
        Assert.Equal("(1)*1 (2)*1 (3)*1", TrampolineHarness.Show(q.Current));

        Edges(q, -1, (1, 2), (2, 3));
        Edges(q, 1, (1, 4), (2, 2));
        q.Step();
        Assert.Equal("(2)*-1 (3)*-1 (4)*1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>The same where nothing is taken back but something comes that stops the row on its way: more of what an
    /// anti-join looks at is less of what goes on.</summary>
    [Theory]
    [InlineData(false, 1 << 16)]
    [InlineData(false, 1)]
    [InlineData(true, 1 << 16)]
    public void ARowStoppedBefore_IsNotKeptByANewCycle(bool rounds, int tickRows)
    {
        var plan = TrampolineHarness.Resolve(
            """
            WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
              SELECT 1, id FROM t
              BRANCH 1: SELECT 0, at FROM w
                        UNION ALL
                        SELECT 1, e.dst FROM w JOIN e ON w.at = e.src WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = w.at))
            SELECT at FROM w
            """,
            rounds);
        Assert.Equal(rounds, Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        var q = PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolineTickRows = tickRows });
        q.Table("t").Insert(1, 0, 0);
        Edges(q, 1, (1, 2));
        q.Step();
        Assert.Equal("(1)*1 (2)*1", TrampolineHarness.Show(q.Current));

        q.Table("f").Insert(1, 0);
        Edges(q, 1, (2, 2));
        q.Step();
        Assert.Equal("(2)*-1", TrampolineHarness.Show(q.Current));
    }

    public static TheoryData<string, bool, int> Stops
    {
        get
        {
            var data = new TheoryData<string, bool, int>();
            foreach (var workers in new[] { 2, 5 })
            {
                data.Add("w WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = w.at)", false, workers);
                data.Add("w WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = w.at)", true, workers);
                data.Add("w LEFT JOIN f ON f.k = w.at AND f.v > w.at WHERE f.k IS NULL", true, workers);
            }

            return data;
        }
    }

    /// <summary>On several workers the row that does not go on and what takes it out meet before the next round: on
    /// two workers both would go round for ever.</summary>
    [Theory]
    [MemberData(nameof(Stops))]
    public void ARowThatStops_StopsOnEveryWorker(string from, bool rounds, int workers)
    {
        var plan = TrampolineHarness.Resolve(
            $"WITH TRAMPOLINE w(b, at) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, (at + 1) % 5 FROM {from}) SELECT at FROM w",
            rounds);
        Assert.Equal(rounds, Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        for (var stop = 0; stop < 5; stop++)
        {
            Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled));
            using var q = compiled!;
            q.Table("f").Insert(stop, 9);
            q.Table("t").Insert(stop, 0, 0);
            q.Table("t").Insert((stop + 1) % 5, 0, 0);
            q.Step();
            Assert.Equal(6, q.Current.Sum(r => r.Value.Value));
            Assert.Equal(2, q.Current.WeightOf(new StructuralRow(stop)).Value);

            q.Table("t").Delete((stop + 1) % 5, 0, 0);
            q.Step();
            Assert.Equal(-5, q.Current.Sum(r => r.Value.Value));
        }
    }

    public static TheoryData<string, bool, int> Starts
    {
        get
        {
            var data = new TheoryData<string, bool, int>();
            foreach (var workers in new[] { 2, 3, 5 })
            {
                foreach (var rounds in new[] { false, true })
                {
                    data.Add("SELECT 1, id FROM t WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = t.id)", rounds, workers);
                    data.Add("(SELECT 1, id FROM t EXCEPT SELECT 1, k FROM f)", rounds, workers);
                    data.Add("SELECT 1, t.id FROM t LEFT JOIN f ON f.k = t.id AND f.v > t.x WHERE f.k IS NULL", rounds, workers);
                    data.Add("SELECT 1, t.id FROM t LEFT JOIN f ON t.id = f.k AND f.v <> t.x WHERE f.v IS NULL", rounds, workers);
                }
            }

            return data;
        }
    }

    /// <summary>A row of the start and what takes it out are on one worker before they are sent round: on two, each would
    /// go round the circle of 1 and 2 for ever.</summary>
    [Theory]
    [MemberData(nameof(Starts))]
    public void AStartThatStopsRows_EndsOnEveryWorker(string start, bool rounds, int workers)
    {
        var plan = TrampolineHarness.Resolve(
            $"WITH TRAMPOLINE w(b, at) BRANCH(b) AS ({start} BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, e.dst FROM w JOIN e ON w.at = e.src) SELECT at FROM w",
            rounds);
        Assert.Equal(rounds, Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        for (var x = 0; x < 8; x++)
        {
            // Which worker a row is on depends on the values.
            Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled, options: new CompileOptions { RecursionLimit = 200 }));
            using var q = compiled!;
            q.Table("t").Insert(1, x, x);
            q.Table("t").Insert(3, x, x);
            q.Table("f").Insert(1, 9);
            Edges(q, (1, 2), (2, 1), (3, 4));
            q.Step();
            Assert.Equal("(3)*1 (4)*1", TrampolineHarness.Show(q.Current));

            q.Table("t").Delete(3, x, x);
            q.Step();
            Assert.Equal("(3)*-1 (4)*-1", TrampolineHarness.Show(q.Current));
        }
    }

    /// <summary>Rows are exchanged before they go round only where that is needed.</summary>
    [Theory]
    [InlineData("SELECT 1, id FROM t WHERE x > 1", 0)]
    [InlineData("SELECT 1, t.id FROM t JOIN f ON t.x = f.k", 0)]
    [InlineData("SELECT 1, src FROM e GROUP BY src", 1)] // its own, as the DISTINCT's
    [InlineData("SELECT DISTINCT 1, src FROM e", 1)]
    [InlineData("SELECT 1, id FROM t WHERE EXISTS (SELECT 1 FROM f WHERE f.k = t.id)", 1)]
    [InlineData("SELECT 1, id FROM t WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = t.id)", 2)]
    [InlineData("SELECT 1, c.id FROM (SELECT id + 0 AS id FROM t) c CROSS JOIN (SELECT MAX(k) AS m FROM f) g WHERE c.id > g.m", 2)] // that of MAX, and before they go round
    public void AStart_IsExchangedOnlyIfItMayTakeBackElsewhere(string start, int exchanges)
    {
        var plan = TrampolineHarness.Resolve(
            $"WITH TRAMPOLINE w(b, at) BRANCH(b) AS ({start} BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, e.dst FROM w JOIN e ON w.at = e.src) SELECT at FROM w");
        Assert.True(PlanToCircuit.TryCompileParallel(plan, 3, out var compiled));
        using var q = compiled!;
        Assert.Equal(exchanges, q.Circuit.Replicas[0].Operators.Count(o => o.GetType().Name.Split('`')[0] is "ExchangeOp" or "ExchangeStepOp"));
    }

    /// <summary>The same for what the branches read: an edge on one worker and what takes it out on another are two
    /// changes there, and each sends rows round.</summary>
    [Theory]
    [InlineData("SELECT src, dst FROM e WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = e.src AND f.v = e.dst)", 2)]
    [InlineData("SELECT src, dst FROM e WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = e.src AND f.v = e.dst)", 5)]
    [InlineData("SELECT src, dst FROM e EXCEPT SELECT k, v FROM f", 2)]
    [InlineData("SELECT src, dst FROM e EXCEPT SELECT k, v FROM f", 5)]
    public void EdgesThatAreTakenOut_EndOnEveryWorker(string edges, int workers)
    {
        var plan = TrampolineHarness.Resolve(
            $"WITH g AS ({edges}) SELECT at FROM (WITH TRAMPOLINE w(b, at) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, g.dst FROM w JOIN g ON w.at = g.src) SELECT at FROM w) s");
        for (var shift = 0; shift < 8; shift++)
        {
            Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled, options: new CompileOptions { RecursionLimit = 200 }));
            using var q = compiled!;
            q.Table("t").Insert(shift, 0, 0);
            Edges(q, (shift, shift + 1), (shift + 1, shift), (shift + 1, shift + 2));
            q.Table("f").Insert(shift + 1, shift);
            q.Step();
            Assert.Equal(3, q.Current.Count);
            Assert.Equal(3, q.Current.Sum(r => r.Value.Value));
        }
    }

    private static void Edges(ParallelStructuralCompiledQuery q, params (int, int)[] edges)
    {
        foreach (var (src, dst) in edges)
        {
            q.Table("e").Insert(src, dst);
        }
    }

    /// <summary>Rows that take each other away in the round of the limit are not in flight, also where they are held in
    /// blocks, which are summed for it.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public void AtTheLimit_WhatSumsToNothingIsNotInFlight(int workers, bool spilling)
    {
        // Changed from i → i + 1 to i + 1 → i + 2: in round 2 the rows of the new edges come and go.
        var plan = TrampolineHarness.Resolve(
            "WITH TRAMPOLINE (ERROR AT RECURSION LIMIT 2) w(b, at) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: SELECT DISTINCT 1, e.dst FROM w JOIN e ON w.at = e.src) SELECT at FROM w");
        using var spill = spilling ? SpillSettings.UseStepSpill(rows: 0, forcedChunk: 2) : null;
        Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled));
        using var q = compiled!;
        int[] starts = [.. Enumerable.Range(1, 12).Select(i => 10 * i)];
        foreach (var at in starts)
        {
            q.Table("t").Insert(at, 0, 0);
            Edges(q, (at, at + 1));
        }

        q.Step();
        foreach (var at in starts)
        {
            q.Table("e").Delete(at, at + 1);
            Edges(q, (at + 1, at + 2));
        }

        q.Step();
        Assert.Equal(0, q.Current.Count);

        // One that is.
        Edges(q, (10, 11));
        Assert.Contains("2 rounds", Assert.ThrowsAny<Exception>(q.Step).ToString(), StringComparison.Ordinal);
    }

    /// <summary>A limit of the trampoline's own is on the rounds from the start of a run, however its rows came.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ALimitOfItsOwn_CountsFromTheStart(int workers)
    {
        var plan = TrampolineHarness.Resolve("WITH TRAMPOLINE (ERROR AT RECURSION LIMIT 10) " + Reached["WITH TRAMPOLINE ".Length..].TrimStart());
        Assert.True(Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        foreach (var first in new[] { 12, 8, 4 })
        {
            Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled));
            using var q = compiled!;
            q.Table("t").Insert(1, 0, 0);
            Edges(q, [.. Enumerable.Range(1, first).Select(i => (i, i + 1))]);
            if (first < 10)
            {
                q.Step();
                Assert.Equal(first + 1, q.Current.Count);
                Edges(q, [.. Enumerable.Range(first + 1, 12 - first).Select(i => (i, i + 1))]);
            }

            Assert.Contains("10 rounds", Assert.ThrowsAny<Exception>(q.Step).ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>A type with parentheses in the column list.</summary>
    [Fact]
    public void AColumnListWithTypes_MayHaveParentheses()
    {
        var plan = TrampolineHarness.Resolve(
            "WITH RECURSIVE w(b INTEGER, x DECIMAL(38, 2), y DECIMAL(4, 1)) USING TRAMPOLINE (b) AS (SELECT 1, CAST(id AS DECIMAL(38, 2)), CAST(id AS DECIMAL(4, 1)) FROM t BRANCH 1: SELECT 0, x, y FROM w) SELECT CAST(x AS VARCHAR), CAST(y AS VARCHAR) FROM w");
        var q = PlanToCircuit.Compile(plan);
        q.Table("t").Insert(7, 0, 0);
        q.Step();
        Assert.Equal("(7.00,7.0)*1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>In a branch each of many CTEs reads the one before twice. There are 2⁴⁰ ways through them, and neither the resolver nor
    /// the compiler takes them all.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void CtesThatReadTheOneBeforeTwice_AreReadOnce(int workers)
    {
        const int depth = 40;
        var ctes = string.Concat(Enumerable.Range(1, depth).Select(i =>
            $", c{i} AS (SELECT a.x, e.dst AS y FROM c{i - 1} a JOIN e ON a.y = e.src WHERE a.x > 0 UNION ALL SELECT a.x, a.y FROM c{i - 1} a WHERE a.x = 0)"));
        var plan = TrampolineHarness.Resolve(
            $"WITH TRAMPOLINE w(b, x, y) BRANCH(b) AS (SELECT 1, id, x FROM t BRANCH 1: WITH c0 AS (SELECT x, y FROM w){ctes} SELECT 0, x, y FROM c{depth}) SELECT x, y FROM w");
        Assert.False(Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var q));
        using (q)
        {
            q!.Table("t").Push([([0, 1, 0], 1), ([1, 1, 0], 1)]);
            q.Table("e").Push([([1, 2], 1), ([2, 1], 1)]);
            q.Step();
            Assert.Equal("(0,1)*1 (1,1)*1", TrampolineHarness.Show(q.Current));
        }
    }
}
