// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Persistence.IO.Local;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Persistence;

/// <summary>
/// A parallel program whose LIST and STRUCT values are no partition key keeps the partition fingerprint every program
/// had before nested values could be hashed (2026-12-21, docs/design-structural-parallel.md §11.2): its snapshots,
/// written by older builds, still restore. 964d651 recorded the nested fingerprint for any program with a LIST or STRUCT
/// column anywhere, so such snapshots were refused. <c>tests/parallel-fixtures/nested-payload-a6c4eb4</c> is a snapshot
/// of <see cref="Sql"/> at <see cref="Workers"/> workers after <see cref="Before"/> ticks, written by a6c4eb4 (the
/// commit before 964d651) from this recipe: NEVER CHANGE THE RECIPE, the bytes were written from it.
/// <c>tests/parallel-fixtures/nested-payload-55fc1c3</c> is the same snapshot written by 55fc1c3, which recorded the
/// nested fingerprint for it (<see cref="OlderNestedFingerprint"/>); it restores by the compatibility rule
/// (<see cref="ParallelSnapshotManifest.PlacedAlike"/>, docs/design-structural-parallel.md §11.2).
/// </summary>
public class NestedPayloadSnapshotTests
{
    /// <summary>The fingerprint every SQL parallel snapshot without a nested key records, a6c4eb4's among them.</summary>
    private const int FlatFingerprint = 1117521462;

    /// <summary>The nested fingerprint 964d651 and 55fc1c3 recorded for every program with a LIST or STRUCT column.</summary>
    private const int OlderNestedFingerprint = -130195167;

    private const int Workers = 2;

    private const int Before = 3;

    private const int Total = 6;

    private static readonly string[] Sql =
    [
        "CREATE TABLE t (k INTEGER, x INTEGER)",
        "CREATE VIEW agg_list AS SELECT k, list_sort(list(x)) AS l FROM t GROUP BY k",
        "CREATE VIEW proj AS SELECT k, x, [k, x] AS l FROM t",
        "CREATE VIEW w AS SELECT k, {'a': x, 'b': [x]} AS st FROM t",
        "CREATE VIEW from_struct AS SELECT k, st.a AS a, st.b AS b FROM w",
        "CREATE VIEW join_payload AS SELECT a.k, [a.x, b.x] AS l FROM t AS a JOIN t AS b ON a.k = b.k",
        "CREATE VIEW struct_agg AS SELECT k, {'n': count(*), 's': sum(x)} AS st FROM t GROUP BY k",
        "CREATE VIEW left_join_list AS SELECT t.k, t.x, agg_list.l FROM t LEFT JOIN agg_list ON t.k = agg_list.k",
        "CREATE VIEW over_lists AS SELECT k, count(*) AS n, max(len(l)) AS m FROM proj GROUP BY k",
    ];

    private static readonly string[] Views = ["agg_list", "proj", "from_struct", "join_payload", "struct_agg", "left_join_list", "over_lists"];

    private static HashSet<string> Outputs => new(Views, StringComparer.Ordinal);

    /// <summary>A tick's rows: six inserted, and from tick 2 three of tick − 2's taken back.</summary>
    private static List<(object?[] Row, long Weight)> Tick(int tick)
    {
        var rows = new List<(object?[] Row, long Weight)>();
        for (var i = 0; i < 6; i++)
        {
            rows.Add(([((tick * 7) + i) % 5, (tick * 10) + i], 1));
        }

        if (tick >= 2)
        {
            for (var i = 0; i < 6; i += 2)
            {
                rows.Add(([(((tick - 2) * 7) + i) % 5, ((tick - 2) * 10) + i], -1));
            }
        }

        return rows;
    }

    private static string Fixture(string build)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "global.json")) && Directory.Exists(Path.Combine(dir.FullName, "docs")))
            {
                return Path.Combine(dir.FullName, "tests", "parallel-fixtures", "nested-payload-" + build);
            }
        }

        throw new DirectoryNotFoundException("repository root (global.json) not found above " + AppContext.BaseDirectory);
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.GetDirectories(from))
        {
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
        }
    }

    private static ParallelCompiledProgram CompileParallel(string[] sql, ISet<string> outputs, int workers)
    {
        Assert.True(SqlProgram.TryCompileParallel(sql, outputs, workers, out var p, ArrowSqlSnapshotCodecs.Instance, dialect: SqlDialect.DuckDb));
        return p!;
    }

    /// <summary>The snapshot a6c4eb4 wrote (the flat fingerprint) and the one 55fc1c3 wrote (the nested one, for a
    /// program whose rows those builds placed by flat keys) restore, at their worker count and re-sharded to three, and
    /// the program continues as an uninterrupted serial run.</summary>
    [Theory]
    [InlineData("a6c4eb4", FlatFingerprint, Workers)]
    [InlineData("a6c4eb4", FlatFingerprint, 3)]
    [InlineData("55fc1c3", OlderNestedFingerprint, Workers)]
    [InlineData("55fc1c3", OlderNestedFingerprint, 3)]
    public async Task ASnapshotOfAnOlderBuild_WithNestedPayloads_RestoresAndContinues(string build, int recorded, int workers)
    {
        var copy = Path.Combine(Path.GetTempPath(), "dbspnet-nested-payload-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(Fixture(build), copy);
            var fs = new LocalTableFileSystem(copy);
            Assert.Equal(recorded, (await ParallelSnapshotManifest.ReadAsync(fs, "snap-3/" + ParallelSnapshot.ParallelManifestFile)).PartitionHash);
            var serial = SqlProgram.Compile(Sql, Outputs, dialect: SqlDialect.DuckDb);
            for (var t = 0; t < Before; t++)
            {
                serial.Table("t").Push(Tick(t));
                serial.Step();
            }

            using var restored = CompileParallel(Sql, Outputs, workers);
            Assert.Equal(FlatFingerprint, restored.Circuit.PartitionFingerprint);
            if (workers != Workers)
            {
                Assert.Equal(Workers, await ParallelReshard.RewriteAsync(fs, restored));
            }

            await ParallelSnapshot.ReadAsync(restored.Circuit, fs);
            for (var tick = Before - 1; tick < Total; tick++)
            {
                if (tick >= Before)
                {
                    serial.Table("t").Push(Tick(tick));
                    restored.Table("t").Push(Tick(tick));
                    serial.Step();
                    restored.Step();
                }

                foreach (var view in Views)
                {
                    Assert.True(
                        serial.Outputs[view].CurrentView.Equals(restored.Outputs[view].CurrentView),
                        $"{view} after tick {tick}: serial {serial.Outputs[view].CurrentView.Count} rows, restored {restored.Outputs[view].CurrentView.Count}");
                }
            }
        }
        finally
        {
            if (Directory.Exists(copy))
            {
                Directory.Delete(copy, recursive: true);
            }
        }
    }

    /// <summary>LIST and STRUCT values that no partition hash reads: the fingerprint of every program before.</summary>
    [Theory]
    [InlineData("SELECT k, list(x) AS l FROM t GROUP BY k")]
    [InlineData("SELECT k, x, [k, x] AS l FROM t")]
    [InlineData("SELECT a.k, [a.x, b.x] AS l, {'b': b.x} AS s FROM t AS a JOIN t AS b ON a.k = b.k")]
    [InlineData("SELECT k, {'n': count(*), 's': sum(x)} AS st FROM t GROUP BY k")]
    [InlineData("SELECT k, [x] AS l, sum(x) OVER (PARTITION BY k) AS s FROM t")]
    [InlineData("SELECT k, count(*) AS n FROM (SELECT k, [x] AS l FROM t) AS s WHERE len(l) > 0 GROUP BY k")]
    [InlineData("SELECT DISTINCT k, x FROM (SELECT k, x, {'x': x} AS s FROM t) AS u WHERE s.x > 0")]
    public void NestedValuesThatAreNoKey_KeepTheFingerprint(string select)
    {
        Assert.Equal(FlatFingerprint, StablePartitionHash.Fingerprint);
        using var p = CompileParallel(["CREATE TABLE t (k INTEGER, x INTEGER)", "CREATE VIEW v AS " + select], new HashSet<string>(["v"]), 2);
        Assert.Equal(FlatFingerprint, p.Circuit.PartitionFingerprint);
    }

    /// <summary>A LIST or STRUCT that a partition hash reads (a key, a DISTINCT row, a table's row, which is split by
    /// its whole row): the nested fingerprint.</summary>
    [Theory]
    [InlineData("CREATE TABLE t (k INTEGER, x INTEGER)", "SELECT [k] AS l, count(*) AS n FROM t GROUP BY [k]")]
    [InlineData("CREATE TABLE t (k INTEGER, x INTEGER)", "SELECT DISTINCT {'k': k} AS s FROM t")]
    [InlineData("CREATE TABLE t (k INTEGER, x INTEGER)", "SELECT a.k FROM t AS a JOIN t AS b ON [a.k] = [b.x]")]
    [InlineData("CREATE TABLE t (k INTEGER, x INTEGER)", "SELECT k, sum(x) OVER (PARTITION BY [k]) AS s FROM t")]
    [InlineData("CREATE TABLE t (k INTEGER, l INTEGER[])", "SELECT k FROM t")]
    public void NestedKeys_RecordTheNestedFingerprint(string table, string select)
    {
        using var p = CompileParallel([table, "CREATE VIEW v AS " + select], new HashSet<string>(["v"]), 2);
        Assert.Equal(StablePartitionHash.FingerprintFor(nested: true), p.Circuit.PartitionFingerprint);
    }

    /// <summary>Each partition hash a compile builds tells the watch whether a key column is nested: a key's
    /// (<see cref="StablePartitionHash.Key"/>) as a whole row's.</summary>
    [Fact]
    public void TheWatch_SeesEveryNestedKey()
    {
        var list = new DbspNet.Sql.Plan.Schema([new DbspNet.Sql.Plan.SchemaColumn("l", new SqlListType(new SqlIntegerType(true), true))]);
        var flat = new DbspNet.Sql.Plan.Schema([new DbspNet.Sql.Plan.SchemaColumn("k", new SqlIntegerType(true))]);
        using (var watch = StablePartitionHash.Watch())
        {
            StablePartitionHash.Key([0], flat);
            StablePartitionHash.WholeRow(flat);
            Assert.False(watch.Nested);
            StablePartitionHash.Key([0], list);
            Assert.True(watch.Nested);
        }

        using (var watch = StablePartitionHash.Watch())
        {
            StablePartitionHash.WholeRow(list);
            Assert.True(watch.Nested);
        }
    }

    /// <summary>A refused snapshot's error says what changed: a nested key in this program, none in the snapshot's (here a
    /// snapshot whose program recorded the flat fingerprint, as a build before nested hashing did), on restore and on
    /// re-shard.</summary>
    [Fact]
    public async Task ARefusal_NamesWhatChanged()
    {
        string[] sql = ["CREATE TABLE t (k INTEGER, x INTEGER)", "CREATE VIEW v AS SELECT [k] AS l, count(*) AS n FROM t GROUP BY [k]"];
        var outputs = new HashSet<string>(["v"]);
        var fs = new InMemoryTableFileSystem();
        using (var producer = CompileParallel(sql, outputs, 2))
        {
            producer.Table("t").Push(Tick(0));
            producer.Step();
            producer.Circuit.PartitionFingerprint = StablePartitionHash.Fingerprint;
            await ParallelSnapshot.WriteAsync(producer.Circuit, fs);
        }

        using var restored = CompileParallel(sql, outputs, 2);
        Assert.Equal(StablePartitionHash.FingerprintFor(nested: true), restored.Circuit.PartitionFingerprint);
        var e = await Assert.ThrowsAsync<InvalidDataException>(async () => await ParallelSnapshot.ReadAsync(restored.Circuit, fs));
        Assert.Contains("this program places rows by the hash of a LIST or STRUCT key; the snapshot's program placed none so", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("NaN", e.Message, StringComparison.Ordinal);
        using var resharded = CompileParallel(sql, outputs, 3);
        e = await Assert.ThrowsAsync<InvalidDataException>(async () => await ParallelReshard.RewriteAsync(fs, resharded));
        Assert.Contains("this program places rows by the hash of a LIST or STRUCT key", e.Message, StringComparison.Ordinal);

        var flat = StablePartitionHash.FingerprintFor(nested: false);
        var nested = StablePartitionHash.FingerprintFor(nested: true);
        Assert.Contains("this program places rows by the hash of a LIST or STRUCT key", ParallelSnapshotManifest.PartitionHashChange(flat, nested), StringComparison.Ordinal);
        Assert.Contains("partition hash differs from this build's", ParallelSnapshotManifest.PartitionHashChange(42, flat), StringComparison.Ordinal);
        Assert.Contains("built by hand", ParallelSnapshotManifest.PartitionHashChange(flat, 42), StringComparison.Ordinal);
        Assert.Contains("records no partition function", ParallelSnapshotManifest.PartitionHashChange(null, flat), StringComparison.Ordinal);
    }

    /// <summary>The compatibility rule: a program without a nested key reads a snapshot that recorded the nested
    /// fingerprint (its keys are placed by the flat hash both combine), and nothing else differs that is read.</summary>
    [Fact]
    public void TheNestedFingerprint_IsReadByAProgramWithoutANestedKey_Only()
    {
        var flat = StablePartitionHash.FingerprintFor(nested: false);
        var nested = StablePartitionHash.FingerprintFor(nested: true);
        Assert.Equal(OlderNestedFingerprint, nested);
        Assert.True(ParallelSnapshotManifest.PlacedAlike(nested, flat));
        Assert.False(ParallelSnapshotManifest.PlacedAlike(flat, nested));
        Assert.False(ParallelSnapshotManifest.PlacedAlike(nested, nested));
        Assert.False(ParallelSnapshotManifest.PlacedAlike(42, flat));
        Assert.False(ParallelSnapshotManifest.PlacedAlike(nested, 42));
        Assert.False(ParallelSnapshotManifest.PlacedAlike(null, flat));
        Assert.False(ParallelSnapshotManifest.PlacedAlike(nested, null));
    }

    /// <summary>A snapshot that recorded the nested fingerprint because its program has a nested key, read by a program
    /// without one: the partition check lets it through, the workers' plan fingerprint refuses it.</summary>
    [Fact]
    public async Task ASnapshotWithANestedKey_ReadByAnotherProgram_IsRefusedByItsPlan()
    {
        string[] sql = ["CREATE TABLE t (k INTEGER, x INTEGER)", "CREATE VIEW v AS SELECT [k] AS l, count(*) AS n FROM t GROUP BY [k]"];
        string[] other = ["CREATE TABLE t (k INTEGER, x INTEGER)", "CREATE VIEW v AS SELECT k, count(*) AS n FROM t GROUP BY k"];
        var outputs = new HashSet<string>(["v"]);
        var fs = new InMemoryTableFileSystem();
        using (var producer = CompileParallel(sql, outputs, 2))
        {
            producer.Table("t").Push(Tick(0));
            producer.Step();
            await ParallelSnapshot.WriteAsync(producer.Circuit, fs);
        }

        using var restored = CompileParallel(other, outputs, 2);
        Assert.Equal(FlatFingerprint, restored.Circuit.PartitionFingerprint);
        var e = await Assert.ThrowsAnyAsync<Exception>(async () => await ParallelSnapshot.ReadAsync(restored.Circuit, fs));
        Assert.DoesNotContain("partitioned by a different hash", e.Message, StringComparison.Ordinal);
    }
}
