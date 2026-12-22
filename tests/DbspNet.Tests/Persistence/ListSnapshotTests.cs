// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Persistence;

/// <summary>
/// LIST values through a snapshot: the Arrow codecs write a list column as an Arrow list of its elements
/// (a NULL list, an empty list and NULL elements kept apart) and read it back, so a circuit restored midway
/// continues exactly as the uninterrupted one, for a grouping keyed by lists, a list aggregate, an UNNEST
/// and a recursive loop whose relation holds a list column.
/// </summary>
public sealed class ListSnapshotTests : IDisposable
{
    private readonly string _snapshotDir = Path.Combine(Path.GetTempPath(), "dbspnet-list-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_snapshotDir))
        {
            Directory.Delete(_snapshotDir, recursive: true);
        }
    }

    private static readonly string[] Ddl =
    [
        "CREATE TABLE t (g INT NOT NULL, s INT[])",
        "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
    ];

    public static TheoryData<string> Queries => new()
    {
        "SELECT s, COUNT(*), MIN(g) FROM t GROUP BY s",
        "SELECT g, ARRAY_AGG(s ORDER BY s NULLS LAST), LIST(s[1] ORDER BY s[1] NULLS FIRST) FROM t GROUP BY g",
        "SELECT u.x, COUNT(*) FROM t, UNNEST(t.s) AS u(x) GROUP BY u.x",
        "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 4) r (n INT, path INT[]) AS (SELECT src, [src] FROM edges " +
        "UNION SELECT e.dst, list_append(r.path, e.dst) FROM r JOIN edges e ON r.n = e.src) SELECT n, path FROM r",
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void RestoredMidway_ContinuesAsTheUninterrupted(string sql)
    {
        var plan = Resolve(sql);
        var genOp = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 3], Gen.Int[-2, 3], Gen.Int[-1, 2], Gen.Int[0, 4].Select(k => k < 3));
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
                foreach (var (table, g, x, y, insert) in steps[s])
                {
                    if (table == 0 && (insert ? t.Add((g, x, y)) : t.Remove((g, x, y))))
                    {
                        // A NULL list (x = -2), or up to three elements, one NULL now and then.
                        object? value = x == -2 ? null : new StructuralRow([.. Enumerable.Range(0, x + 1).Select(i => i == y ? null : (object?)(g + i))]);
                        changes.Add(("t", [g, value], insert ? 1 : -1));
                    }
                    else if (table == 1 && (insert ? edges.Add((g, x + 2)) : edges.Remove((g, x + 2))))
                    {
                        changes.Add(("edges", [g, x + 2], insert ? 1 : -1));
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
        foreach (var group in changes.GroupBy(c => c.Table).Where(g => q.Inputs.ContainsKey(g.Key)))
        {
            q.Table(group.Key).Push(group.Select(c => (c.Row, c.Weight)).ToList());
        }

        q.Step();
        return q.Current;
    }
}
