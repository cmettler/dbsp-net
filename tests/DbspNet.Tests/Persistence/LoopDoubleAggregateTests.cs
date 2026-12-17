// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Persistence;

/// <summary>
/// A DOUBLE aggregate in a recursive loop is a function of its group, bit for bit: after any history of
/// inserts and deletes, the incremental circuit, a fresh circuit loaded with the final tables, the
/// batch oracle and a circuit restored from a snapshot taken midway all give the same bits. A loop
/// folds each group anew in every outer step, in an order its history decides, so a running double sum
/// differed in the last bits (an independent review found 35 of 40 histories); the loop's sums are
/// exact (<see cref="ExactDoubleSum"/>).
/// </summary>
public sealed class LoopDoubleAggregateTests : IDisposable
{
    private readonly string _snapshotDir = Path.Combine(Path.GetTempPath(), "dbspnet-loopdouble-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_snapshotDir))
        {
            Directory.Delete(_snapshotDir, recursive: true);
        }
    }

    private static readonly string[] Ddl =
    [
        "CREATE TABLE starts (x INT NOT NULL)",
        "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
    ];

    public static TheoryData<string> Queries => new()
    {
        "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 6) s (n INT, a DOUBLE) AS (" +
        "SELECT x, CAST(x AS DOUBLE) / 3 FROM starts " +
        "UNION ALL SELECT e.dst, SUM(s.a) / 7 FROM s JOIN edges e ON s.n = e.src GROUP BY e.dst) SELECT n, a FROM s",
        "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 4) s (n INT, a DOUBLE) AS (" +
        "SELECT x, CAST(x AS DOUBLE) / 3 FROM starts " +
        "UNION ALL SELECT e.dst, AVG(s.a) * 1.1 FROM s JOIN edges e ON s.n = e.src GROUP BY e.dst) SELECT n, a FROM s",
        "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 4) s (n INT, a DOUBLE) AS (" +
        "SELECT x, CAST(x AS DOUBLE) / 3 FROM starts " +
        "UNION ALL SELECT e.dst, COALESCE(STDDEV_POP(s.a), 0) + 0.1 FROM s JOIN edges e ON s.n = e.src GROUP BY e.dst) " +
        "SELECT n, a FROM s",
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void IncrementalFreshBatchAndRestored_GiveTheSameBits(string sql)
    {
        var plan = Resolve(sql);
        var genOp = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 5], Gen.Int[0, 5], Gen.Int[0, 4].Select(k => k < 3));
        Gen.Select(genOp.Array[1, 6].Array[2, 8], Gen.Int[0, 7]).Sample((steps, cut) =>
        {
            var starts = new HashSet<int>();
            var edges = new HashSet<(int, int)>();
            var uninterrupted = Compile(plan);
            var accumulated = ZSet<StructuralRow, Z64>.Empty;
            CompiledQuery? restored = null;
            var restoredAccumulated = ZSet<StructuralRow, Z64>.Empty;
            for (var s = 0; s < steps.Length; s++)
            {
                var changes = new List<(string Table, object?[] Row, long Weight)>();
                foreach (var (table, a, b, insert) in steps[s])
                {
                    var changed = table == 0
                        ? (insert ? starts.Add(a) : starts.Remove(a))
                        : (insert ? edges.Add((a, b)) : edges.Remove((a, b)));
                    if (changed)
                    {
                        changes.Add(table == 0 ? ("starts", [a], insert ? 1 : -1) : ("edges", [a, b], insert ? 1 : -1));
                    }
                }

                accumulated += Step(uninterrupted, changes);
                if (restored is not null)
                {
                    restoredAccumulated += Step(restored, changes);
                }

                if (s == cut % steps.Length && s < steps.Length - 1)
                {
                    // Snapshot here; a new circuit restored from it takes the remaining steps.
                    Snapshot.WriteAsync(uninterrupted.Circuit, _snapshotDir).AsTask().GetAwaiter().GetResult();
                    restored = Compile(plan);
                    Snapshot.ReadAsync(restored.Circuit, _snapshotDir).AsTask().GetAwaiter().GetResult();
                    restoredAccumulated = accumulated;
                }
            }

            var fresh = Compile(plan);
            var freshRows = Step(fresh, [
                .. starts.Select(x => ("starts", new object?[] { x }, 1L)),
                .. edges.Select(e => ("edges", new object?[] { e.Item1, e.Item2 }, 1L))]);
            var batch = BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
                new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal)
                {
                    ["starts"] = ZSet.FromEntries(starts.Select(x => (new StructuralRow([x]), Z64.One))),
                    ["edges"] = ZSet.FromEntries(edges.Select(e => (new StructuralRow([e.Item1, e.Item2]), Z64.One))),
                },
                new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));

            var expected = Bits(freshRows);
            Assert.Equal(expected, Bits(accumulated));
            Assert.Equal(expected, Bits(batch));
            if (restored is not null)
            {
                Assert.Equal(expected, Bits(restoredAccumulated));
            }
        }, iter: 40, threads: 1);
    }

    private static LogicalPlan Resolve(string sql)
    {
        var resolver = new Resolver(new Catalog());
        foreach (var ddl in Ddl)
        {
            resolver.Resolve(Parser.ParseStatement(ddl));
        }

        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query;
    }

    private static CompiledQuery Compile(LogicalPlan plan) => PlanToCircuit.Compile(plan, ArrowSqlSnapshotCodecs.Instance);

    private static ZSet<StructuralRow, Z64> Step(CompiledQuery q, List<(string Table, object?[] Row, long Weight)> changes)
    {
        foreach (var group in changes.GroupBy(c => c.Table))
        {
            q.Table(group.Key).Push(group.Select(c => (c.Row, c.Weight)).ToList());
        }

        q.Step();
        return q.Current;
    }

    /// <summary>The rows with their weights, each double as its bits.</summary>
    private static SortedDictionary<string, long> Bits(ZSet<StructuralRow, Z64> rows)
    {
        var result = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var (row, w) in rows)
        {
            var key = string.Join("|", Enumerable.Range(0, row.Count).Select(i => row[i] switch
            {
                double d => BitConverter.DoubleToInt64Bits(d).ToString("X16", CultureInfo.InvariantCulture),
                var v => Convert.ToString(v, CultureInfo.InvariantCulture),
            }));
            result[key] = result.GetValueOrDefault(key) + w.Value;
            if (result[key] == 0)
            {
                result.Remove(key);
            }
        }

        return result;
    }
}
