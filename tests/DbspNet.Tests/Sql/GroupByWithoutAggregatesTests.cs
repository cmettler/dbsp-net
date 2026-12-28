// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Nested;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// A GROUP BY without aggregates gives the distinct values of its keys and compiles to that: it holds each once, as
/// <c>SELECT DISTINCT</c> does, not the rows of every group. It keeps what a GROUP BY has over a DISTINCT: no exchange where its input
/// is partitioned by some of its keys, and a frontier through a function of a column.
/// </summary>
public class GroupByWithoutAggregatesTests
{
    private static readonly string[] Tables =
    [
        "CREATE TABLE t (id INT NOT NULL, a INT, b INT NOT NULL, s VARCHAR)",
        "CREATE TABLE u (b INT NOT NULL, c INT NOT NULL)",
    ];

    /// <summary>GROUP BY, and the same as a DISTINCT.</summary>
    private static readonly Dictionary<string, (string Group, string Distinct)> Queries = new(StringComparer.Ordinal)
    {
        ["one"] = ("SELECT a FROM t GROUP BY a", "SELECT DISTINCT a FROM t"),
        ["two"] = ("SELECT b, a FROM t GROUP BY a, b", "SELECT b, a FROM (SELECT DISTINCT a, b FROM t) x"),
        ["text"] = ("SELECT s, b FROM t GROUP BY s, b", "SELECT DISTINCT s, b FROM t"),
        ["expression"] = ("SELECT a + b AS x FROM t GROUP BY a + b", "SELECT DISTINCT a + b AS x FROM t"),
        ["filtered"] = ("SELECT b FROM t WHERE a > 1 GROUP BY b", "SELECT DISTINCT b FROM t WHERE a > 1"),
        ["having"] = ("SELECT a FROM t GROUP BY a, b HAVING b > 1", "SELECT a FROM (SELECT DISTINCT a, b FROM t) x WHERE b > 1"),
        ["joined"] = ("SELECT t.b, u.c FROM t JOIN u ON t.b = u.b GROUP BY t.b, u.c", "SELECT DISTINCT t.b, u.c FROM t JOIN u ON t.b = u.b"),
        ["apart"] = ("SELECT u.c FROM t JOIN u ON t.b = u.b GROUP BY u.c", "SELECT DISTINCT u.c FROM t JOIN u ON t.b = u.b"),
        ["union"] = (
            "SELECT b FROM (SELECT b FROM t UNION ALL SELECT c FROM u) x GROUP BY b",
            "SELECT DISTINCT b FROM (SELECT b FROM t UNION ALL SELECT c FROM u) x"),
        ["together"] = (
            "SELECT u.b, u.c FROM u WHERE u.b IN (SELECT b FROM t) GROUP BY u.b, u.c",
            "SELECT DISTINCT u.b, u.c FROM u WHERE u.b IN (SELECT b FROM t)"),
        ["counted"] = (
            "SELECT b, COUNT(*) AS n FROM (SELECT a, b FROM t GROUP BY a, b) x GROUP BY b",
            "SELECT b, COUNT(*) AS n FROM (SELECT DISTINCT a, b FROM t) x GROUP BY b"),
    };

    public static TheoryData<string, TraceFamily> Shapes()
    {
        var data = new TheoryData<string, TraceFamily>();
        foreach (var query in Queries.Keys)
        {
            data.Add(query, TraceFamily.Flat);
            data.Add(query, TraceFamily.Spine);
        }

        return data;
    }

    private static CompiledProgram Program(string query, CompileOptions? options = null) => SqlProgram.Compile(
        [.. Tables, "CREATE VIEW v AS " + query], new HashSet<string>(["v"], StringComparer.Ordinal), ArrowSqlSnapshotCodecs.Instance, options);

    private static ParallelCompiledProgram Parallel(string query, int workers)
    {
        Assert.True(SqlProgram.TryCompileParallel(
            [.. Tables, "CREATE VIEW v AS " + query], new HashSet<string>(["v"], StringComparer.Ordinal), workers, out var p, ArrowSqlSnapshotCodecs.Instance));
        return p!;
    }

    private static object?[] Row(Random random, int id) =>
        [id, random.Next(4) is var a && a == 0 ? null : a, random.Next(4), random.Next(3) is var s && s == 0 ? null : "s" + s];

    private static string Dump(IEnumerable<KeyValuePair<StructuralRow, Z64>> view, int width) => string.Join("\n", view
        .Where(e => e.Value.Value != 0)
        .Select(e => string.Join("|", Enumerable.Range(0, width).Select(i => FormattableString.Invariant($"{e.Key[i] ?? "NULL"}"))) + "#" + e.Value.Value)
        .Order(StringComparer.Ordinal));

    private static long Held(RootCircuit circuit) => circuit.CollectStats().Sum(s => s.RetainedRows);

    /// <summary>Steps of random inserts and deletes: the changes of each table.</summary>
    private static List<List<(string Table, object?[] Row, long Weight)>> Steps(int steps)
    {
        var random = new Random(11);
        var rows = new List<object?[]>();
        return [.. Enumerable.Range(0, steps).Select(step =>
        {
            var changes = new List<(string, object?[], long)> { ("u", [random.Next(4), step % 3], 1L) };
            for (var i = 0; i < 6; i++)
            {
                if (rows.Count < 5 || random.Next(3) > 0)
                {
                    rows.Add(Row(random, (step * 10) + i));
                    changes.Add(("t", rows[^1], 1L));
                }
                else
                {
                    var at = random.Next(rows.Count);
                    changes.Add(("t", rows[at], -1L));
                    rows.RemoveAt(at);
                }
            }

            return changes;
        })];
    }

    /// <summary>The rows of the DISTINCT after every step, and as many held.</summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void ItIsADistinct(string query, TraceFamily family)
    {
        foreach (var typed in new[] { false, true })
        {
            var options = new CompileOptions { TraceFamily = family, TypeEligibleProgramViews = typed };
            var (group, distinct) = (Program(Queries[query].Group, options), Program(Queries[query].Distinct, options));
            var width = distinct.Outputs["v"].Schema.Count;
            foreach (var changes in Steps(12))
            {
                foreach (var p in new[] { group, distinct })
                {
                    foreach (var (table, row, weight) in changes)
                    {
                        p.Table(table).Push([(row, weight)]);
                    }

                    p.Step();
                }

                Assert.Equal(Dump(distinct.Outputs["v"].CurrentView, width), Dump(group.Outputs["v"].CurrentView, width));
                if (query != "having") // the DISTINCT's filter goes below it
                {
                    Assert.Equal(Held(distinct.Circuit), Held(group.Circuit));
                }
            }

            Assert.NotEmpty(Dump(group.Outputs["v"].CurrentView, width));
            Assert.Equal(query == "counted" ? 1 : 0, group.Circuit.CollectStats().Count(s => s.Name.Contains("Aggregate", StringComparison.Ordinal)));
        }
    }

    /// <summary>On several workers, restored on another number of them in the middle: the rows of one worker. "together" does not
    /// send its rows again, since they lie by one of the group's keys already.</summary>
    [Theory]
    [InlineData("two", 2, 3)]
    [InlineData("text", 3, 2)]
    [InlineData("expression", 2, 4)]
    [InlineData("filtered", 4, 3)]
    [InlineData("joined", 2, 3)]
    [InlineData("apart", 2, 3)]
    [InlineData("apart", 5, 2)]
    [InlineData("union", 2, 3)]
    [InlineData("union", 5, 2)]
    [InlineData("together", 2, 3)]
    [InlineData("together", 3, 2)]
    [InlineData("counted", 2, 3)]
    public async Task OnSeveralWorkers_AndRestoredOnOthers(string query, int from, int to)
    {
        var fs = new InMemoryTableFileSystem();
        var serial = Program(Queries[query].Group);
        var width = serial.Outputs["v"].Schema.Count;
        var parallel = Parallel(Queries[query].Group, from);
        try
        {
            var steps = Steps(10);
            for (var i = 0; i < steps.Count; i++)
            {
                if (i == 5)
                {
                    await ParallelSnapshot.WriteAsync(parallel.Circuit, fs);
                    parallel.Dispose();
                    parallel = Parallel(Queries[query].Group, to);
                    Assert.Equal(from, await ParallelReshard.RewriteAsync(fs, parallel));
                    await ParallelSnapshot.ReadAsync(parallel.Circuit, fs);
                }

                foreach (var (table, row, weight) in steps[i])
                {
                    serial.Table(table).Push([(row, weight)]);
                    parallel.Table(table).Push([(row, weight)]);
                }

                serial.Step();
                parallel.Step();
                var expected = Dump(serial.Outputs["v"].CurrentView, width);
                Assert.NotEmpty(expected);
                Assert.Equal(expected, Dump(parallel.Outputs["v"].CurrentView, width));
            }
        }
        finally
        {
            parallel.Dispose();
        }
    }

    /// <summary>Compiled over typed rows, on one worker and on three.</summary>
    [Theory]
    [InlineData("SELECT b, a FROM t GROUP BY a, b")]
    [InlineData("SELECT a + b AS x FROM t GROUP BY a + b")]
    [InlineData("SELECT t.b, u.c FROM t JOIN u ON t.b = u.b GROUP BY t.b, u.c")]
    public void Typed_OnSeveralWorkers(string query)
    {
        var catalog = new Catalog();
        foreach (var table in Tables)
        {
            new Resolver(catalog).Resolve(Parser.ParseStatement(table));
        }

        var plan = PlanOptimizer.Optimize(((SelectPlan)new Resolver(catalog).Resolve(Parser.ParseStatement(query))).Query);
        Assert.True(TypedPlanCompiler.TryCompileParallel(plan, 1, out var one));
        Assert.True(TypedPlanCompiler.TryCompileParallel(plan, 3, out var three));
        using (one)
        using (three)
        {
            foreach (var changes in Steps(12))
            {
                var deltas = new[] { one!, three! }.Select(q =>
                {
                    foreach (var table in changes.GroupBy(change => change.Table).Where(table => q.Inputs.ContainsKey(table.Key)))
                    {
                        q.Table(table.Key).Push([.. table.Select(change => (change.Row, change.Weight))]);
                    }

                    q.Step();
                    return string.Join("\n", q.Current.Select(e => string.Join("|", e.Values.Select(v => v ?? "NULL")) + "#" + e.Weight).Order(StringComparer.Ordinal));
                }).ToList();
                Assert.Equal(deltas[0], deltas[1]);
            }
        }
    }

    /// <summary>As many exchanges as with an aggregate: one for the group, none where the rows are together already.</summary>
    [Theory]
    [InlineData("SELECT a, b{0} FROM t GROUP BY a, b", 1)]
    [InlineData("SELECT u.b, u.c{0} FROM u WHERE u.b IN (SELECT b FROM t) GROUP BY u.b, u.c", 2)]
    [InlineData("SELECT u.c{0} FROM u WHERE u.b IN (SELECT b FROM t) GROUP BY u.c", 3)]
    public void ItSendsRowsAsAnAggregateDoes(string query, int exchanges)
    {
        int Exchanges(string call)
        {
            using var p = Parallel(string.Format(System.Globalization.CultureInfo.InvariantCulture, query, call), 2);
            return p.Circuit.Replicas[0].Operators.Count(o => o.GetType().Name.StartsWith("Exchange", StringComparison.Ordinal));
        }

        Assert.Equal((exchanges, exchanges), (Exchanges(string.Empty), Exchanges(", COUNT(*) AS n")));
    }

    /// <summary>A key that is a day of a column with LATENESS: the days before the frontier's go, as with an aggregate.</summary>
    [Fact]
    public void DaysBeforeTheFrontier_AreLetGo()
    {
        const long hour = 3_600_000_000L;
        var frontiers = new List<long?>();
        foreach (var call in new[] { string.Empty, ", COUNT(*) AS n" })
        {
            var catalog = new Catalog();
            new Resolver(catalog).Resolve(Parser.ParseStatement("CREATE TABLE e (ts TIMESTAMP NOT NULL LATENESS 172800000000)"));
            var plan = ((SelectPlan)new Resolver(catalog).Resolve(Parser.ParseStatement(
                $"SELECT day{call} FROM (SELECT date_trunc('day', ts) AS day FROM e) x GROUP BY day"))).Query;
            var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(plan));
            for (var i = 0; i < 40; i++)
            {
                q.Table("e").Insert(new DbspNet.Sql.TypeSystem.Timestamp(((i * 6) + 1) * hour));
                q.Step();
            }

            // Ten days, the last at 19:00 of day 9: the frontier is two days earlier, in day 7.
            var state = Assert.Single(q.CollectStats(), s => s.Name is "Distinct" or "LinearAggregate" or "IncrementalAggregate");
            Assert.Equal((call, 3L), (call, state.RetainedRows));
            frontiers.Add(state.GcFrontier);
        }

        Assert.NotNull(frontiers[0]);
        Assert.Equal(frontiers[1], frontiers[0]);
    }

    /// <summary>In a loop too: a relation that is a set, as Logicanet writes it, holds what the DISTINCT holds.</summary>
    [Fact]
    public void InALoop_ItIsADistinct()
    {
        static (long, string) Loop(string select, string by)
        {
            var catalog = new Catalog();
            new Resolver(catalog).Resolve(Parser.ParseStatement("CREATE TABLE e (a INT NOT NULL, b INT NOT NULL)"));
            var plan = ((SelectPlan)new Resolver(catalog).Resolve(Parser.ParseStatement(
                "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 32) r (x INT, y INT) AS (" +
                $"WITH s AS (SELECT a AS x, b AS y FROM e UNION ALL SELECT p.x, q.y FROM r p, r q WHERE q.x = p.y) {select} u.x, u.y FROM s u {by}) " +
                "SELECT x, y FROM r"))).Query;
            var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(plan));
            for (var i = 0; i < 9; i++)
            {
                q.Table("e").Insert(i, (i + 1) % 7);
            }

            q.Step();
            q.Table("e").Delete(3, 4);
            var rows = q.Current;
            q.Step();
            var loop = q.Circuit.Operators.OfType<NestedCircuitOperator>().Single();
            return (loop.RetainedRows, Dump(rows + q.Current, 2));
        }

        Assert.Equal(Loop("SELECT DISTINCT", string.Empty), Loop("SELECT", "GROUP BY u.x, u.y"));
    }
}
