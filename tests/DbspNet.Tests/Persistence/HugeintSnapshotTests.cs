// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Persistence;

/// <summary>
/// HUGEINT values through a snapshot (docs/design-hugeint.md): the Arrow codecs write a HUGEINT column as a decimal of
/// scale 0 with all 128 bits (39 digits too, which an export refuses) and read it back, so a circuit restored midway
/// continues exactly as the uninterrupted one: a grouping by a HUGEINT with SUMs (of BIGINTs into a HUGEINT, under
/// <see cref="SqlDialect.DuckDb"/>), a join keyed by HUGEINTs, and a recursive loop that sums HUGEINTs.
/// </summary>
public sealed class HugeintSnapshotTests : IDisposable
{
    private readonly string _snapshotDir = Path.Combine(Path.GetTempPath(), "dbspnet-hugeint-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_snapshotDir))
        {
            Directory.Delete(_snapshotDir, recursive: true);
        }
    }

    private static readonly string[] Ddl =
    [
        "CREATE TABLE t (g INT NOT NULL, b BIGINT, h HUGEINT)",
        "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
    ];

    /// <summary>The HUGEINTs of a row: near both ends of the range, past BIGINT and small.</summary>
    private static readonly Int128?[] Values =
    [
        null, 1, -1, (Int128)long.MaxValue + 1, Int128.MaxValue - 3, Int128.MinValue + 3, Int128.MaxValue / 3,
    ];

    public static TheoryData<string> Queries => new()
    {
        "SELECT h, COUNT(*), SUM(b), SUM(g), MIN(b) FROM t GROUP BY h",
        "SELECT g, SUM(h % 1000), AVG(b) FROM t GROUP BY g",
        "SELECT l.g, r.g, l.h FROM t l JOIN t r ON l.h = r.h AND l.g < r.g",
        "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 5) r (n INT, c HUGEINT) AS (SELECT src, CAST(9223372036854775807 AS HUGEINT) FROM edges " +
        "UNION ALL SELECT e.dst, SUM(r.c) FROM r JOIN edges e ON r.n = e.src GROUP BY e.dst) SELECT n, c FROM r",
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void RestoredMidway_ContinuesAsTheUninterrupted(string sql)
    {
        var plan = SqlProgram.Resolve([.. Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var genOp = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 3], Gen.Int[0, Values.Length - 1], Gen.Int[-1, 2], Gen.Int[0, 4].Select(k => k < 3));
        Gen.Select(genOp.Array[1, 5].Array[2, 7], Gen.Int[0, 6]).Sample((steps, cut) =>
        {
            var t = new HashSet<(int, int, int)>();
            var edges = new HashSet<(int, int)>();
            var uninterrupted = Compile(plan);
            var accumulated = ZSet<StructuralRow, Z64>.Empty;
            CompiledQuery? restored = null;
            var restoredAccumulated = ZSet<StructuralRow, Z64>.Empty;
            for (var s = 0; s < steps.Length; s++)
            {
                var changes = new List<(string Table, object?[] Row, long Weight)>();
                foreach (var (table, g, v, b, insert) in steps[s])
                {
                    if (table == 0 && (insert ? t.Add((g, v, b)) : t.Remove((g, v, b))))
                    {
                        changes.Add(("t", [g, b < 0 ? null : long.MaxValue - b, Values[v]], insert ? 1 : -1));
                    }
                    else if (table == 1 && (insert ? edges.Add((g, b + 1)) : edges.Remove((g, b + 1))))
                    {
                        changes.Add(("edges", [g, b + 1], insert ? 1 : -1));
                    }
                }

                accumulated += Step(uninterrupted, changes);
                if (restored is not null)
                {
                    restoredAccumulated += Step(restored, changes);
                }

                if (s == cut % steps.Length && s < steps.Length - 1)
                {
                    Snapshot.WriteAsync(uninterrupted.Circuit, _snapshotDir).AsTask().GetAwaiter().GetResult();
                    restored = Compile(plan);
                    Snapshot.ReadAsync(restored.Circuit, _snapshotDir).AsTask().GetAwaiter().GetResult();
                    restoredAccumulated = accumulated;
                }
            }

            if (restored is not null)
            {
                Assert.Equal(accumulated.Count, restoredAccumulated.Count);
                Assert.All(accumulated, kv => Assert.Equal(kv.Value, restoredAccumulated.WeightOf(kv.Key)));
            }
        }, iter: 30, threads: 1);
    }

    private static CompiledQuery Compile(LogicalPlan plan) => PlanToCircuit.Compile(plan, ArrowSqlSnapshotCodecs.Instance);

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
