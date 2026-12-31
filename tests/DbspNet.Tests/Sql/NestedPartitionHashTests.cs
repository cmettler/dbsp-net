// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Collections;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// A parallel program over LIST and STRUCT columns (2026-12-20, docs/design-structural-parallel.md §11.2):
/// its tables are sharded by the whole row, and a list or a struct is a GROUP BY key, a join key, a DISTINCT row and
/// a COUNT(DISTINCT) argument, so <see cref="StablePartitionHash"/> hashes it by its content. After every step of
/// random inserts and deletes the parallel program, at two and three workers, gives the serial program's rows, also
/// after a checkpoint is restored.
/// </summary>
public class NestedPartitionHashTests
{
    private static readonly string[] Sql =
    [
        "CREATE TABLE t (k INT, l INT[], s STRUCT(a BIGINT, b VARCHAR, c DOUBLE[]))",
        "CREATE TABLE u (k INT, l BIGINT[], m HUGEINT)",
        "CREATE VIEW whole AS SELECT k, l, s FROM t",
        "CREATE VIEW by_list AS SELECT l, COUNT(*) AS n, SUM(k) AS sk FROM t GROUP BY l",
        "CREATE VIEW by_struct AS SELECT s, COUNT(*) AS n FROM t GROUP BY s",
        "CREATE VIEW distinct_list AS SELECT DISTINCT l, s.b AS b FROM t",
        "CREATE VIEW list_join AS SELECT x.k AS xk, y.k AS yk, x.l FROM t AS x JOIN t AS y ON x.l = y.l",
        "CREATE VIEW struct_join AS SELECT x.k AS xk, y.k AS yk FROM t AS x JOIN t AS y ON x.s = y.s AND x.k <> y.k",
        // A BIGINT list against an INT list, the HUGEINT in u beside it.
        "CREATE VIEW widened_join AS SELECT t.k, u.m FROM t JOIN u ON t.l = u.l",
        "CREATE VIEW left_residual AS SELECT t.k, t.s, u.m FROM t LEFT JOIN u ON t.k = u.k AND t.l <> u.l",
        "CREATE VIEW count_distinct AS SELECT k, COUNT(DISTINCT l) AS n, COUNT(DISTINCT s) AS m FROM t GROUP BY k",
        "CREATE VIEW nested_key AS SELECT [l, l] AS ll, {'s': s, 'k': k % 2} AS w, COUNT(*) AS n FROM t GROUP BY [l, l], {'s': s, 'k': k % 2}",
    ];

    private static readonly string[] Views =
        ["whole", "by_list", "by_struct", "distinct_list", "list_join", "struct_join", "widened_join", "left_residual", "count_distinct", "nested_key"];

    private static HashSet<string> Outputs => new(Views, StringComparer.Ordinal);

    private static object?[] TRow(Random rng)
    {
        StructuralRow? List(int max) => rng.Next(6) == 0 ? null
            : new StructuralRow([.. Enumerable.Range(0, rng.Next(3)).Select(_ => rng.Next(5) == 0 ? null : (object?)rng.Next(max))]);
        var c = rng.Next(5) switch
        {
            0 => null,
            1 => new StructuralRow([0.0]),
            2 => new StructuralRow([-0.0]),
            3 => new StructuralRow([double.NaN, null]),
            _ => new StructuralRow([1.5]),
        };
        var s = rng.Next(6) == 0 ? null
            : new StructuralRow([rng.Next(4) == 0 ? null : (object?)(long)rng.Next(3), Utf8String.Of(rng.Next(2) == 0 ? "x" : "y"), c]);
        return [rng.Next(6), List(3), s];
    }

    private static object?[] URow(Random rng) =>
    [
        rng.Next(6),
        rng.Next(6) == 0 ? null : new StructuralRow([.. Enumerable.Range(0, rng.Next(3)).Select(_ => (object?)(long)rng.Next(3))]),
        rng.Next(3) == 0 ? null : (Int128)rng.Next(100) << 70,
    ];

    // Each tick: new rows into both tables, and some of an earlier tick's taken back.
    private static List<(string Table, object?[] Row, long Weight)> Tick(int seed, int tick)
    {
        var pushes = new List<(string, object?[], long)>();
        var rng = new Random((seed * 7919) + tick);
        for (var i = 0; i < 12; i++)
        {
            pushes.Add(("t", TRow(rng), 1));
        }

        for (var i = 0; i < 5; i++)
        {
            pushes.Add(("u", URow(rng), 1));
        }

        if (tick > 0)
        {
            var old = new Random((seed * 7919) + tick - 1);
            for (var i = 0; i < 4; i++)
            {
                pushes.Add(("t", TRow(old), -1));
            }
        }

        return pushes;
    }

    private static void Push(Func<string, Action<IEnumerable<(object?[], long)>>> table, List<(string Table, object?[] Row, long Weight)> pushes)
    {
        foreach (var group in pushes.GroupBy(p => p.Table))
        {
            table(group.Key)([.. group.Select(p => (p.Row, p.Weight))]);
        }
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public void AParallelProgram_OverListsAndStructs_GivesTheSerialRows(int seed, int workers)
    {
        Assert.Empty(SqlProgram.ParallelBlockers(Sql, Outputs));
        var serial = SqlProgram.Compile(Sql, Outputs);
        Assert.True(SqlProgram.TryCompileParallel(Sql, Outputs, workers, out var parallel));
        using (parallel)
        {
            for (var tick = 0; tick < 8; tick++)
            {
                var pushes = Tick(seed, tick);
                Push(name => rows => serial.Inputs[name].Push(rows), pushes);
                Push(name => rows => parallel!.Table(name).Push(rows), pushes);
                serial.Step();
                parallel!.Step();
                foreach (var view in Views)
                {
                    Assert.True(
                        serial.Outputs[view].CurrentView.Equals(parallel.Outputs[view].CurrentView),
                        $"{view} at tick {tick}: serial {serial.Outputs[view].CurrentView.Count} rows, parallel {parallel.Outputs[view].CurrentView.Count}");
                }
            }
        }
    }

    [Fact]
    public async Task AParallelCheckpoint_OfNestedKeys_RestoresAndContinues()
    {
        var fs = new InMemoryTableFileSystem();
        var serial = SqlProgram.Compile(Sql, Outputs);
        Assert.True(SqlProgram.TryCompileParallel(Sql, Outputs, 3, out var producer, ArrowSqlSnapshotCodecs.Instance));
        using (producer)
        {
            for (var tick = 0; tick < 4; tick++)
            {
                var pushes = Tick(5, tick);
                Push(name => rows => serial.Inputs[name].Push(rows), pushes);
                Push(name => rows => producer!.Table(name).Push(rows), pushes);
                serial.Step();
                producer!.Step();
            }

            // A program with nested columns records a fingerprint of its own (the nested hash's), not the one of
            // every other program.
            Assert.NotEqual(StablePartitionHash.Fingerprint, producer!.Circuit.PartitionFingerprint);
            await ParallelSnapshot.WriteAsync(producer.Circuit, fs);
        }

        Assert.True(SqlProgram.TryCompileParallel(Sql, Outputs, 3, out var restored, ArrowSqlSnapshotCodecs.Instance));
        using (restored)
        {
            await ParallelSnapshot.ReadAsync(restored!.Circuit, fs);
            for (var tick = 4; tick < 8; tick++)
            {
                var pushes = Tick(5, tick);
                Push(name => rows => serial.Inputs[name].Push(rows), pushes);
                Push(name => rows => restored.Table(name).Push(rows), pushes);
                serial.Step();
                restored.Step();
                foreach (var view in Views)
                {
                    Assert.True(serial.Outputs[view].CurrentView.Equals(restored.Outputs[view].CurrentView), $"{view} at tick {tick}");
                }
            }
        }
    }

    [Fact]
    public void AProgramWithoutNestedColumns_KeepsTheFingerprint()
    {
        // The fingerprint every parallel snapshot so far recorded (tests/checkpoint-corpus): unchanged.
        Assert.Equal(1117521462, StablePartitionHash.Fingerprint);
        string[] flat = ["CREATE TABLE f (k INT, v BIGINT)", "CREATE VIEW g AS SELECT k, SUM(v) AS s FROM f GROUP BY k"];
        Assert.True(SqlProgram.TryCompileParallel(flat, new HashSet<string>(["g"]), 2, out var p));
        using (p)
        {
            Assert.Equal(StablePartitionHash.Fingerprint, p!.Circuit.PartitionFingerprint);
        }

        // A list made in a view, not read from a table: the program records the nested fingerprint.
        string[] made = [flat[0], "CREATE VIEW g AS SELECT [k, k + 1] AS l, COUNT(*) AS n FROM f GROUP BY [k, k + 1]"];
        Assert.True(SqlProgram.TryCompileParallel(made, new HashSet<string>(["g"]), 2, out var q));
        using (q)
        {
            Assert.Equal(StablePartitionHash.FingerprintFor(nested: true), q!.Circuit.PartitionFingerprint);
        }
    }
}
