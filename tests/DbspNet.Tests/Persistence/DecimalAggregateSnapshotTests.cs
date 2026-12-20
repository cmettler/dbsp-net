// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using Clast.DatabaseDecimal.Values;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Persistence;

/// <summary>
/// SUM and AVG of a DECIMAL under <see cref="SqlDialect.DuckDb"/> through a snapshot: a mean that is a DOUBLE keeps its
/// exact state (the sum of the mantissas and the count, which folding the restored group gives again), so a circuit
/// restored midway continues as the uninterrupted one, bit for bit: grouped (the linear aggregate, the traced typed
/// one and the structural one), without GROUP BY, over a window, and in a recursive loop. The structural aggregate
/// keeps per-group state only for a group of more than eight entries (smaller ones it refolds), so one query puts
/// every row in one group. Both the circuit that wrote the snapshot (a write demotes its caches to the written
/// state) and the restored one must give what a circuit that never wrote one gives.
/// </summary>
public sealed class DecimalAggregateSnapshotTests : IDisposable
{
    private readonly string _snapshotDir = Path.Combine(Path.GetTempPath(), "dbspnet-decimal-agg-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_snapshotDir))
        {
            Directory.Delete(_snapshotDir, recursive: true);
        }
    }

    private static readonly string[] Ddl =
    [
        "CREATE TABLE t (g INT NOT NULL, x DECIMAL(9,2) NOT NULL, y DECIMAL(38,4))",
        "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
    ];

    /// <summary>The mantissas of a row's decimals: digits whose means differ in the two ways DuckDB computes them,
    /// and values near the ends of the precision (the last only in <c>y</c>).</summary>
    private static readonly Int128?[] Mantissas =
    [
        null, 81774, 2066, 69355, -4273, 999999999, -999999999, 1, Int128.Parse("12345678901234567890123456789012", System.Globalization.CultureInfo.InvariantCulture),
    ];

    public static TheoryData<string, string> Queries => new()
    {
        { "linear", "SELECT g, AVG(x) AS ax, SUM(x) AS sx, AVG(y) AS ay, SUM(y) AS sy FROM t GROUP BY g" },
        { "traced", "SELECT g, AVG(x) AS ax, SUM(x) AS sx, AVG(y) AS ay, SUM(y) AS sy FROM t GROUP BY g" },
        { "structural", "SELECT g, AVG(x) AS ax, SUM(x) AS sx, AVG(y) AS ay, MIN(y) AS my FROM t GROUP BY g" },
        { "structural", "SELECT AVG(x) AS ax, AVG(y) AS ay, MIN(y) AS my FROM t" },
        { "linear", "SELECT AVG(x) AS ax, SUM(y) AS sy, AVG(y) AS ay FROM t" },
        { "linear", "SELECT g, AVG(y) OVER (PARTITION BY g) AS ay, SUM(x) OVER (PARTITION BY g) AS sx FROM t" },
        { "linear", "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 4) r (n INT, s DECIMAL(38,2)) AS (SELECT src, CAST(0.17 AS DECIMAL(9,2)) FROM edges " +
            "UNION ALL SELECT e.dst, SUM(r.s) + 0.01 FROM r JOIN edges e ON r.n = e.src GROUP BY e.dst) SELECT n, AVG(s) AS a, SUM(s) AS t FROM r GROUP BY n" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void RestoredMidway_ContinuesAsTheUninterrupted(string compile, string sql)
    {
        var plan = SqlProgram.Resolve([.. Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var genOp = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 3], Gen.Int[1, 7], Gen.Int[0, Mantissas.Length - 1], Gen.Int[0, 4].Select(k => k < 3));
        Gen.Select(genOp.Array[2, 8].Array[3, 8], Gen.Int[0, 6]).Sample((steps, cut) =>
        {
            var t = new HashSet<(int, int, int)>();
            var edges = new HashSet<(int, int)>();
            var reference = Compile(plan, compile);
            var expected = ZSet<StructuralRow, Z64>.Empty;
            var uninterrupted = Compile(plan, compile);
            var accumulated = ZSet<StructuralRow, Z64>.Empty;
            CompiledQuery? restored = null;
            var restoredAccumulated = ZSet<StructuralRow, Z64>.Empty;
            for (var s = 0; s < steps.Length; s++)
            {
                var changes = new List<(string Table, object?[] Row, long Weight)>();
                foreach (var (table, g, x, y, insert) in steps[s])
                {
                    if (table == 0 && (insert ? t.Add((g, x, y)) : t.Remove((g, x, y))))
                    {
                        changes.Add(("t", [g, new Decimal128(Mantissas[x]!.Value), Mantissas[y] is { } m ? new Decimal128(m) : null], insert ? 1 : -1));
                    }
                    else if (table == 1 && (insert ? edges.Add((g, y % 4)) : edges.Remove((g, y % 4))))
                    {
                        changes.Add(("edges", [g, y % 4], insert ? 1 : -1));
                    }
                }

                expected += Step(reference, changes);
                accumulated += Step(uninterrupted, changes);
                if (restored is not null)
                {
                    restoredAccumulated += Step(restored, changes);
                }

                if (s == cut % steps.Length && s < steps.Length - 1)
                {
                    Snapshot.WriteAsync(uninterrupted.Circuit, _snapshotDir).AsTask().GetAwaiter().GetResult();
                    restored = Compile(plan, compile);
                    Snapshot.ReadAsync(restored.Circuit, _snapshotDir).AsTask().GetAwaiter().GetResult();
                    restoredAccumulated = accumulated;
                }
            }

            Assert.Equal(expected.Count, accumulated.Count);
            Assert.All(expected, kv => Assert.Equal(kv.Value, accumulated.WeightOf(kv.Key)));
            if (restored is not null)
            {
                Assert.Equal(expected.Count, restoredAccumulated.Count);
                Assert.All(expected, kv => Assert.Equal(kv.Value, restoredAccumulated.WeightOf(kv.Key)));
            }
        }, iter: 30, threads: 1);
    }

    private static CompiledQuery Compile(LogicalPlan plan, string compile)
    {
        var prior = LinearAggregateMode.Enabled;
        LinearAggregateMode.Enabled = compile != "traced";
        try
        {
            return compile == "structural"
                ? PlanToCircuit.Compile(plan, ArrowSqlSnapshotCodecs.Instance, new CompileOptions { ShareArrangements = true })
                : PlanToCircuit.Compile(plan, ArrowSqlSnapshotCodecs.Instance);
        }
        finally
        {
            LinearAggregateMode.Enabled = prior;
        }
    }

    private static ZSet<StructuralRow, Z64> Step(CompiledQuery q, List<(string Table, object?[] Row, long Weight)> changes)
    {
        foreach (var group in changes.GroupBy(c => c.Table).Where(g => q.Inputs.ContainsKey(g.Key)))
        {
            q.Table(group.Key).Push(group.Select(c => (c.Row, c.Weight)).ToList());
        }

        q.Step();
        return q.Current;
    }
}
