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
    [InlineData(false, 1 << 16)]
    [InlineData(false, 1)]
    [InlineData(true, 1 << 16)]
    public void ARowTakenBack_IsNotKeptByANewCycle(bool rounds, int tickRows)
    {
        var plan = TrampolineHarness.Resolve(Reached, rounds);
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
}
