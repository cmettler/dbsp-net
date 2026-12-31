// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// A condition in a loop that may raise is asked of the pairs of rows that meet, and not of every row of a table: a row the loop
/// never reaches is in no result, so its error would be one without a cause to be seen.
/// </summary>
public class ErrorsInALoopTests
{
    private static readonly string[] Tables = ["CREATE TABLE e (a INT NOT NULL, b INT NOT NULL, w INT NOT NULL)"];

    private static readonly HashSet<string> Out = new(["v"], StringComparer.Ordinal);

    private const string Start = "WITH RECURSIVE r AS (SELECT a, b FROM e WHERE a = 1 UNION ";

    public static TheoryData<string, int> Loops()
    {
        var data = new TheoryData<string, int>();
        foreach (var body in new[]
        {
            Start + "SELECT r.a, e.b FROM r JOIN e ON r.b = e.a WHERE 10 / e.w > 1) SELECT a, b FROM r",
            Start + "SELECT r.a, e.b FROM r, e WHERE r.b = e.a AND 10 / e.w > 1) SELECT a, b FROM r",
            Start + "SELECT r.a, e.b FROM r, e WHERE 10 / e.w > 1 AND r.b = e.a) SELECT a, b FROM r",
            Start + "SELECT x.a, x.b FROM (SELECT r.a, e.b, e.w FROM r JOIN e ON r.b = e.a) x WHERE 10 / x.w > 1) SELECT a, b FROM r",

            // In an ordinary CTE of the body, which reads the loop.
            "WITH MUTUALLY RECURSIVE r (a INT, b INT) AS (WITH s AS (SELECT r.a, e.b FROM r JOIN e ON r.b = e.a WHERE 10 / e.w > 1) " +
            "SELECT a, b FROM e WHERE a = 1 UNION SELECT a, b FROM s UNION SELECT x.a, y.b FROM s x JOIN s y ON x.a = y.a AND x.b = y.b) SELECT a, b FROM r",
        })
        {
            data.Add(body, 1);
            data.Add(body, 2);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Loops))]
    public void ARowItDoesNotReach_RaisesNothing(string query, int workers)
    {
        string[] program = [.. Tables, "CREATE VIEW v AS " + query];
        Func<string, object> table;
        Action step;
        Func<IEnumerable<KeyValuePair<StructuralRow, Z64>>> rows;
        IDisposable? parallel = null;
        if (workers == 1)
        {
            var one = SqlProgram.Compile(program, Out);
            (table, step, rows) = (one.Table, one.Step, () => one.Outputs["v"].CurrentView);
        }
        else
        {
            Assert.True(SqlProgram.TryCompileParallel(program, Out, workers, out var many));
            (table, step, rows, parallel) = (many!.Table, many.Step, () => many.Outputs["v"].CurrentView, many);
        }

        using (parallel)
        {
            void Push(params (object?[], long)[] edges)
            {
                if (table("e") is TableInput t)
                {
                    t.Push(edges);
                }
                else
                {
                    ((ShardedTableInput)table("e")).Push(edges);
                }

                step();
            }

            string Rows() => string.Join(" ", rows().Where(r => r.Value.Value != 0).Select(r => $"{r.Key[0]}-{r.Key[1]}").Order(StringComparer.Ordinal));

            Push(([1, 2, 1], 1), ([2, 3, 1], 1), ([7, 8, 0], 1));
            Assert.Equal("1-2 1-3", Rows());
            Push(([3, 4, 2], 1), ([8, 9, 0], 1));
            Assert.Equal("1-2 1-3 1-4", Rows());

            // It reaches one.
            var raised = Record.Exception(() => Push(([4, 7, 1], 1)));
            while (raised?.InnerException is { } inner)
            {
                raised = inner;
            }

            Assert.IsType<DivideByZeroException>(raised);
        }
    }

    /// <summary>What cannot raise still goes below the join.</summary>
    [Theory]
    [InlineData("e.w > 1", true)]
    [InlineData("10 / e.w > 1", false)]
    public void AConditionThatCannotRaise_IsAskedOfTheTable(string condition, bool below)
    {
        var plan = SqlProgram.Resolve(
            [.. Tables, $"CREATE VIEW v AS {Start}SELECT r.a, e.b FROM r JOIN e ON r.b = e.a WHERE {condition}) SELECT a, b FROM r"], Out).Views[0].Query;
        var join = Assert.Single(PlanParts.Of(plan).OfType<JoinPlan>());
        Assert.Equal(below, PlanParts.Of(join.Right).OfType<FilterPlan>().Any());
        Assert.Equal(!below, join.Residual is not null);
    }
}
