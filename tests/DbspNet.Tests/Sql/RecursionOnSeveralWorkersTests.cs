// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Nested;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;

namespace DbspNet.Tests.Sql;

/// <summary>
/// A recursive query in a program on several workers: the loop runs on worker 0, what it reads and what reads it on all. The rows
/// are those of one worker after every step, and after a restore on another number of workers.
/// </summary>
public class RecursionOnSeveralWorkersTests
{
    internal static readonly string[] Tables =
    [
        "CREATE TABLE e (a INT NOT NULL, b INT NOT NULL, w INT)",
        "CREATE TABLE n (a INT NOT NULL, g VARCHAR)",
    ];

    internal static readonly Dictionary<string, string[]> Programs = new(StringComparer.Ordinal)
    {
        ["reach"] = ["CREATE VIEW v AS WITH RECURSIVE r AS (SELECT a, b FROM e UNION SELECT r.a, e.b FROM r JOIN e ON r.b = e.a) SELECT a, b FROM r"],

        // Aggregated in front of the loop and behind it, and joined with a table.
        ["between"] =
        [
            "CREATE VIEW s AS SELECT a, b, SUM(w) AS w FROM e GROUP BY a, b",
            "CREATE VIEW r AS WITH RECURSIVE r AS (SELECT a, b FROM s WHERE w > 1 UNION SELECT r.a, s.b FROM r JOIN s ON r.b = s.a) SELECT a, b FROM r",
            "CREATE VIEW v AS SELECT n.g, COUNT(*) AS c, MIN(r.b) AS b FROM r JOIN n ON r.a = n.a GROUP BY n.g",
        ],

        // An aggregate without a key in the loop: its row for the empty input is one, not one a worker.
        ["counted"] =
        [
            "CREATE VIEW v AS WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 4) c (n BIGINT) AS (SELECT COUNT(*) FROM r), " +
            "r (a INT, b INT) AS (SELECT a, b FROM e WHERE (SELECT n FROM c) < 9 UNION SELECT r.a, e.b FROM r JOIN e ON r.b = e.a) " +
            "SELECT r.a, r.b, c.n FROM r CROSS JOIN c",
        ],
        ["shortest"] =
        [
            "CREATE VIEW v AS WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 6) d (a INT, b INT, w BIGINT) AS (" +
            "SELECT a, b, MIN(w) FROM (SELECT a, b, w FROM e UNION ALL SELECT d.a, e.b, d.w + e.w FROM d JOIN e ON d.b = e.a) x GROUP BY a, b) " +
            "SELECT a, b, w FROM d",
        ],
        ["without"] =
        [
            "CREATE VIEW v AS WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 5) r (a INT, b INT) AS (" +
            "SELECT a, b FROM e WHERE a NOT IN (SELECT b FROM r) UNION SELECT r.a, e.b FROM r JOIN e ON r.b = e.a WHERE EXISTS (SELECT 1 FROM n WHERE n.a = e.b)) " +
            "SELECT a, b FROM r",
        ],

        // Two loops, the second of the first.
        ["two"] =
        [
            "CREATE VIEW r AS WITH RECURSIVE r AS (SELECT a, b FROM e UNION SELECT r.a, e.b FROM r JOIN e ON r.b = e.a) SELECT a, b FROM r",
            "CREATE VIEW v AS WITH RECURSIVE q AS (SELECT a, b, 0 AS k FROM r WHERE a < b UNION SELECT q.a, r.b, q.k + 1 FROM q JOIN r ON q.b = r.a WHERE q.k < 2) " +
            "SELECT DISTINCT a, k FROM q",
        ],

        // The rows of the loop stay where they are at a join with a small table, a copy of which is on every worker.
        ["broadcast"] =
        [
            "CREATE VIEW v AS WITH RECURSIVE r AS (SELECT a, b FROM e UNION SELECT r.a, e.b FROM r JOIN e ON r.b = e.a) " +
            "SELECT r.a, r.b, n.g FROM r JOIN n ON r.b = n.a",
        ],

        // The loop reads what is on worker 0 already.
        ["ranked"] =
        [
            "CREATE VIEW t AS SELECT a, b, RANK() OVER (ORDER BY w, a, b) AS k FROM e",
            "CREATE VIEW v AS WITH RECURSIVE r AS (SELECT a, b, k FROM t WHERE k < 4 UNION SELECT r.a, t.b, t.k FROM r JOIN t ON r.b = t.a) SELECT a, MAX(k) AS k FROM r GROUP BY a",
        ],
    };

    public static TheoryData<string, int, int> Shapes()
    {
        var data = new TheoryData<string, int, int>();
        var workers = new[] { (2, 3), (3, 2), (4, 2), (2, 5) };
        foreach (var (program, i) in Programs.Keys.Select((program, i) => (program, i)))
        {
            data.Add(program, workers[i % 4].Item1, workers[i % 4].Item2);
            data.Add(program, workers[(i + 1) % 4].Item1, workers[(i + 1) % 4].Item2);
        }

        return data;
    }

    private static ParallelCompiledProgram Parallel(string program, int workers) => Parallel(
        Programs[program], workers, program == "broadcast"
            ? new CompileOptions { BroadcastMaxRows = 10, RelationRowCounts = new Dictionary<string, long> { ["e"] = 1_000, ["n"] = 8 } }
            : null);

    private static ParallelCompiledProgram Parallel(string[] views, int workers, CompileOptions? options = null)
    {
        Assert.True(SqlProgram.TryCompileParallel(
            [.. Tables, .. views], new HashSet<string>(["v"], StringComparer.Ordinal), workers, out var p, ArrowSqlSnapshotCodecs.Instance, options));
        return p!;
    }

    private static string Dump(IEnumerable<KeyValuePair<StructuralRow, Z64>> view, int width) => string.Join("\n", view
        .Where(e => e.Value.Value != 0)
        .Select(e => string.Join("|", Enumerable.Range(0, width).Select(i => FormattableString.Invariant($"{e.Key[i] ?? "NULL"}"))) + "#" + e.Value.Value)
        .Order(StringComparer.Ordinal));

    /// <summary>As below, the loop's traces in blocks: they are saved and placed on another number of workers as they are.</summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task InBlocks_ItsRowsAreThoseOfOneWorker(string program, int from, int to)
    {
        using var loops = TraceBlocksMode.UseLoops(0);
        await ItsRowsAreThoseOfOneWorker(program, from, to);
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task ItsRowsAreThoseOfOneWorker(string program, int from, int to)
    {
        var fs = new InMemoryTableFileSystem();
        var serial = SqlProgram.Compile([.. Tables, .. Programs[program]], new HashSet<string>(["v"], StringComparer.Ordinal), ArrowSqlSnapshotCodecs.Instance);
        var width = serial.Outputs["v"].Schema.Count;
        var parallel = Parallel(program, from);
        var random = new Random(3);
        var edges = new List<object?[]>();
        var seen = 0;
        try
        {
            for (var step = 0; step < 14; step++)
            {
                if (step == 7)
                {
                    await ParallelSnapshot.WriteAsync(parallel.Circuit, fs);
                    parallel.Dispose();
                    parallel = Parallel(program, to);
                    Assert.Equal(from, await ParallelReshard.RewriteAsync(fs, parallel));
                    await ParallelSnapshot.ReadAsync(parallel.Circuit, fs);
                }

                var changes = new List<(string Table, object?[] Row, long Weight)> { ("n", [step % 8, "g" + (step % 3)], step < 8 ? 1 : -1) };
                for (var i = 0; i < 4; i++)
                {
                    if (edges.Count < 5 || random.Next(3) > 0)
                    {
                        edges.Add([random.Next(8), random.Next(8), random.Next(5)]);
                        changes.Add(("e", edges[^1], 1));
                    }
                    else
                    {
                        var at = random.Next(edges.Count);
                        changes.Add(("e", edges[at], -1));
                        edges.RemoveAt(at);
                    }
                }

                foreach (var (table, row, weight) in changes)
                {
                    serial.Table(table).Push([(row, weight)]);
                    parallel.Table(table).Push([(row, weight)]);
                }

                serial.Step();
                parallel.Step();
                var expected = Dump(serial.Outputs["v"].CurrentView, width);
                seen += expected.Length;
                Assert.Equal(expected, Dump(parallel.Outputs["v"].CurrentView, width));
                foreach (var replica in parallel.Circuit.Replicas.Skip(1))
                {
                    Assert.Equal(0, replica.Operators.OfType<NestedCircuitOperator>().Sum(loop => loop.RetainedRows));
                }
            }

            Assert.True(seen > 0);
        }
        finally
        {
            parallel.Dispose();
        }
    }

    /// <summary>Only the loop is on one worker: the groups in front of it and behind it are on all.</summary>
    [Fact]
    public void WhatIsAroundTheLoop_IsSpread()
    {
        using var p = Parallel(
        [
            "CREATE VIEW s AS SELECT a, b, SUM(w) AS w FROM e GROUP BY a, b",
            "CREATE VIEW v AS WITH RECURSIVE r AS (SELECT a, b FROM s UNION SELECT r.a, s.b FROM r JOIN s ON r.b = s.a) SELECT b, COUNT(*) AS n, MIN(a) AS low FROM r GROUP BY b", // both columns: behind a projection no partition is known
        ],
        3);
        for (var i = 0; i < 40; i++)
        {
            p.Table("e").Push([([i, (i * 7) % 40, 1], 1L)]);
        }

        p.Step();
        var groups = p.Circuit.Replicas.Select(replica => replica.CollectStats()
            .Where(s => s.Name.Contains("Aggregate", StringComparison.Ordinal)).Select(s => s.RetainedRows).ToArray()).ToList();
        Assert.All(groups, held => Assert.Equal(2, held.Count(rows => rows > 0)));
        Assert.Equal([true, false, false], p.Circuit.Replicas.Select(replica => replica.Operators.OfType<NestedCircuitOperator>().Single().RetainedRows > 0));
    }

    /// <summary>A step lets go of a stream after its last reader. A loop reads what it imports and writes what it gives, and
    /// reaches no other stream: one it reached would be kept for it.</summary>
    [Theory]
    [InlineData("reach", 2)]
    [InlineData("counted", 6)] // e, two constant rows, one of them filtered; r and c
    [InlineData("without", 4)] // e, n and a constant row; r
    [InlineData("shortest", 3)] // e, twice; d
    public void TheLoop_ReachesOnlyWhatItReadsAndGives(string program, int streams)
    {
        using var p = Parallel(Programs[program], 3);
        foreach (var replica in p.Circuit.Replicas)
        {
            var at = Enumerable.Range(0, replica.Operators.Count).Single(i => replica.Operators[i] is NestedCircuitOperator);
            Assert.Equal(streams, StreamRelease.ScanReaders(replica.Operators).ByStream.Count(stream => stream.Value.Contains(at)));
        }
    }
}
