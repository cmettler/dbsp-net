// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Persistence;

/// <summary>
/// A column of NULL AS x, which nothing gives a type, through a checkpoint: it is stored as an INTEGER one, as DuckDB stores
/// it, so a program that holds it in its state and is restored midway goes on as one that never stopped. Until 2026-12-27 it
/// had no Arrow column, so it compiled without checkpoints only, and a stream spread by it was refused on several workers.
/// The rows are those of the same program with CAST(NULL AS INTEGER) in its place, which runs on one worker, uninterrupted.
/// </summary>
public sealed class NullTypeSnapshotTests
{
    private const int Ticks = 7;

    private static readonly HashSet<string> Views = ["v"];

    private static readonly Dictionary<string, string> Queries = new(StringComparer.Ordinal)
    {
        ["column"] = "SELECT g, NULL AS x FROM t",
        ["distinct"] = "SELECT DISTINCT g, NULL AS x FROM t",
        ["group"] = "SELECT x, COUNT(*) AS n, MAX(v) AS m FROM (SELECT v, NULL AS x FROM t) AS q GROUP BY x",
        ["aggregate"] = "SELECT g, COUNT(x) AS n, LIST(x) AS l, MAX(v) AS m FROM (SELECT g, v, NULL AS x FROM t) AS q GROUP BY g",
        ["join"] = "SELECT t.v, q.x FROM t JOIN (SELECT g, v, NULL AS x FROM t) AS q ON q.g = t.g AND q.v <= t.v",
        ["left-join"] = "SELECT t.v, q.x, q.v AS w FROM t LEFT JOIN (SELECT g + 1 AS g, v, NULL AS x FROM t) AS q ON q.g = t.g",
        ["except"] = "SELECT g, NULL AS x FROM t EXCEPT SELECT v, NULL AS x FROM t WHERE v < 2",
        ["nested"] = "SELECT DISTINCT g, [NULL] AS l, {'a': NULL, 'b': g} AS st, [{'c': NULL}] AS ls FROM t",
        ["window"] = "SELECT v, x, SUM(v) OVER (PARTITION BY g ORDER BY v) AS s FROM (SELECT g, v, NULL AS x FROM t) AS q",
        ["first"] = "SELECT g, v, x FROM (SELECT g, v, NULL AS x, ROW_NUMBER() OVER (PARTITION BY g ORDER BY v) AS rn FROM t) AS q WHERE rn = 1",
        ["recursion"] = "WITH RECURSIVE r AS (SELECT g, NULL AS x FROM t UNION SELECT g + 1, x FROM r WHERE g < 5) SELECT g, x FROM r",
        ["trampoline"] = "WITH TRAMPOLINE w(b, g, x) BRANCH(b) AS (SELECT 1, g, NULL FROM t BRANCH 1: SELECT CASE WHEN g < 5 THEN 1 ELSE 0 END, g + 1, x FROM w) SELECT g, x FROM w",
    };

    public static TheoryData<string, bool, int> All()
    {
        var all = new TheoryData<string, bool, int>();
        foreach (var q in Queries.Keys)
        {
            all.Add(q, false, 1);
            all.Add(q, true, 1);
            if (q != "recursion")
            {
                // A recursion runs on one worker.
                all.Add(q, true, 3);
            }
        }

        return all;
    }

    [Theory]
    [MemberData(nameof(All))]
    public async Task RestoredMidway_ContinuesAsWithATypedNull(string query, bool blocks, int workers)
    {
        using var mode = TraceBlocksMode.Use(join: blocks, freezeEntries: 4, blockEntries: 2, window: blocks);
        var sql = Queries[query];
        using var typed = new Program(sql.Replace("NULL", "CAST(NULL AS INTEGER)", StringComparison.Ordinal), 1);
        using var stopped = new Program(sql, workers);
        for (var tick = 0; tick < 4; tick++)
        {
            typed.Step(tick);
            stopped.Step(tick);
            Assert.Equal(typed.Rows(), stopped.Rows());
        }

        var fs = new InMemoryTableFileSystem();
        await stopped.WriteAsync(fs);
        using var restored = new Program(sql, workers);
        await restored.ReadAsync(fs);
        Assert.Equal(typed.Rows(), restored.Rows());
        for (var tick = 4; tick < Ticks; tick++)
        {
            typed.Step(tick);
            restored.Step(tick);
            Assert.Equal(typed.Rows(), restored.Rows());
            Assert.NotEmpty(restored.Rows());
        }
    }

    private sealed class Program : IDisposable
    {
        private readonly CompiledProgram? _one;
        private readonly ParallelCompiledProgram? _many;

        public Program(string view, int workers)
        {
            string[] sql = ["CREATE TABLE t (g INT NOT NULL, v INT NOT NULL)", $"CREATE VIEW v AS {view}"];
            if (workers == 1)
            {
                _one = SqlProgram.Compile(sql, Views, ArrowSqlSnapshotCodecs.Instance, dialect: SqlDialect.DuckDb);
            }
            else
            {
                Assert.True(SqlProgram.TryCompileParallel(sql, Views, workers, out _many, ArrowSqlSnapshotCodecs.Instance, dialect: SqlDialect.DuckDb));
            }
        }

        /// <summary>Six rows a tick, and three of those of two ticks before taken back.</summary>
        public void Step(int tick)
        {
            var rows = Enumerable.Range(0, 6).Select(i => (Row(tick, i), 1L)).ToList();
            if (tick >= 2)
            {
                rows.AddRange(Enumerable.Range(0, 3).Select(i => (Row(tick - 2, i * 2), -1L)));
            }

            if (_one is not null)
            {
                _one.Table("t").Push(rows);
                _one.Step();
            }
            else
            {
                _many!.Table("t").Push(rows);
                _many.Step();
            }
        }

        private static object?[] Row(int tick, int i) => [((tick * 7) + i) % 4, (tick * 10) + i];

        public string[] Rows() => [.. (_one?.Outputs["v"].CurrentView ?? _many!.Outputs["v"].CurrentView).Select(e => $"{e.Key} x{e.Value.Value}").Order(StringComparer.Ordinal)];

        public async Task WriteAsync(InMemoryTableFileSystem fs)
        {
            if (_one is not null)
            {
                await Snapshot.WriteAsync(_one.Circuit, fs);
            }
            else
            {
                await ParallelSnapshot.WriteAsync(_many!.Circuit, fs);
            }
        }

        public async Task ReadAsync(InMemoryTableFileSystem fs)
        {
            if (_one is not null)
            {
                await Snapshot.ReadAsync(_one.Circuit, fs);
            }
            else
            {
                await ParallelSnapshot.ReadAsync(_many!.Circuit, fs);
            }
        }

        public void Dispose() => _many?.Dispose();
    }
}
