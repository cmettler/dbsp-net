// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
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
}
