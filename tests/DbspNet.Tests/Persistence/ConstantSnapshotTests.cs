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
/// Constant relations through a snapshot: their rows enter on the first step only, and a restore restores the
/// tick count, so a circuit restored midway does not emit them again and continues exactly as the uninterrupted
/// one: constants joined with a table, beside it, around a subquery over it, and a loop with a round counter.
/// </summary>
public sealed class ConstantSnapshotTests : IDisposable
{
    private readonly string _snapshotDir = Path.Combine(Path.GetTempPath(), "dbspnet-constant-" + Guid.NewGuid().ToString("N"));

    private int _snapshots;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_snapshotDir))
            {
                Directory.Delete(_snapshotDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // On Windows a restored circuit may still hold a file of its snapshot open; the folder is temporary.
        }
    }

    private static readonly string[] Ddl =
    [
        "CREATE TABLE t (g INT NOT NULL, x INT NOT NULL)",
        "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
    ];

    public static TheoryData<string> Queries => new()
    {
        "SELECT t.g, v.name FROM t JOIN (VALUES (0, 'zero'), (1, 'one'), (1, 'uno')) AS v(k, name) ON t.g = v.k",
        "SELECT g FROM t UNION ALL SELECT 7 UNION ALL SELECT x FROM UNNEST([1, 2]) AS u(x)",
        "SELECT (SELECT COUNT(*) FROM t) AS n, v.k FROM (VALUES (1), (2)) AS v(k)",
        "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 3) " +
        "c (n INT) AS (SELECT 0 WHERE NOT EXISTS (SELECT 1 FROM c) UNION ALL SELECT n + 1 FROM c), " +
        "r (y INT) AS (SELECT src FROM edges UNION SELECT e.dst FROM r JOIN edges e ON r.y = e.src) SELECT y, n FROM r, c",
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void RestoredMidway_ContinuesAsTheUninterrupted(string sql)
    {
        var plan = Resolve(sql);
        var genOp = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 3], Gen.Int[0, 3], Gen.Int[0, 4].Select(k => k < 3));
        Gen.Select(genOp.Array[0, 5].Array[2, 7], Gen.Int[0, 6]).Sample((steps, cut) =>
        {
            var t = new HashSet<(int, int)>();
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
                    if (table == 0 && (insert ? t.Add((a, b)) : t.Remove((a, b))))
                    {
                        changes.Add(("t", [a, b], insert ? 1 : -1));
                    }
                    else if (table == 1 && (insert ? edges.Add((a, b)) : edges.Remove((a, b))))
                    {
                        changes.Add(("edges", [a, b], insert ? 1 : -1));
                    }
                }

                accumulated += Step(uninterrupted, changes);
                if (restored is not null)
                {
                    restoredAccumulated += Step(restored, changes);
                }

                if (s == cut % steps.Length && s < steps.Length - 1)
                {
                    // A folder per snapshot: on Windows an earlier restored circuit may still hold its files open.
                    var dir = Path.Combine(_snapshotDir, (_snapshots++).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    Snapshot.WriteAsync(uninterrupted.Circuit, dir).AsTask().GetAwaiter().GetResult();
                    restored = Compile(plan);
                    Snapshot.ReadAsync(restored.Circuit, dir).AsTask().GetAwaiter().GetResult();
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
