// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
// Re-sharding a parallel snapshot to another worker count (docs/design-durable-state.md §1d): the
// rewritten snapshot restores into a program at the new W, which then carries on exactly as an
// uninterrupted run — for every kind of stateful operator the parallel compile builds, including
// the placements that are not a plain hash of the stored key.
using DbspNet.Core.Circuit;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;

namespace DbspNet.Tests.Persistence;

public class ParallelReshardTests
{
    private static readonly string[] Sql =
    [
        "CREATE TABLE t (a INT NOT NULL, b INT NOT NULL)",
        "CREATE TABLE u (a INT NOT NULL, c INT NOT NULL)",
        "CREATE TABLE d (a INT NOT NULL, name VARCHAR NOT NULL)",
        // hash join, then an aggregate keyed differently (its exchange is kept)
        "CREATE VIEW by_c AS SELECT u.c, SUM(t.b) AS s FROM t JOIN u ON t.a = u.a GROUP BY u.c",
        // grouped by the join key — a projection sits between join and aggregate, so the exchange stays
        "CREATE VIEW by_a AS SELECT t.a, u.c, COUNT(*) AS n FROM t JOIN u ON t.a = u.a GROUP BY t.a, u.c",
        // an aggregate over an aggregate, grouped by a superset of its key: its exchange IS elided,
        // so its groups sit where the inner aggregate hashed them, not on OfWholeRow(its own key)
        "CREATE VIEW nested AS SELECT k, s2, COUNT(*) AS n FROM (SELECT a AS k, SUM(b) AS s2 FROM t GROUP BY a) x GROUP BY k, s2",
        "CREATE VIEW dist AS SELECT DISTINCT b FROM t",
        "CREATE VIEW lo AS SELECT t.a, t.b, d.name FROM t LEFT JOIN d ON t.a = d.a",
        "CREATE VIEW ro AS SELECT t.b, d.a, d.name FROM t RIGHT JOIN d ON t.a = d.a",
        "CREATE VIEW fo AS SELECT t.b, d.name FROM t FULL OUTER JOIN d ON t.a = d.a",
        // outer join with a residual: NonZeroSet distincts placed by the left key of the joined row
        "CREATE VIEW lor AS SELECT t.a, t.b, u.c FROM t LEFT JOIN u ON t.a = u.a AND t.b > u.c",
        "CREATE VIEW semi AS SELECT a, b FROM t WHERE a IN (SELECT a FROM u)",
        "CREATE VIEW anti AS SELECT a, b FROM t WHERE NOT EXISTS (SELECT 1 FROM u WHERE u.a = t.a)",
        // global aggregate (empty key), and a broadcast cross join against a one-row side
        "CREATE VIEW total AS SELECT COUNT(*) AS n, SUM(b) AS s FROM t",
        "CREATE VIEW share AS SELECT t.a, t.b, g.n FROM t CROSS JOIN (SELECT COUNT(*) AS n FROM u) g",
        "CREATE VIEW top2 AS SELECT a, b FROM (" +
        "  SELECT a, b, ROW_NUMBER() OVER (PARTITION BY a ORDER BY b DESC) AS rn FROM t) s WHERE rn <= 2",
        "CREATE VIEW ranked AS SELECT a, b, RANK() OVER (PARTITION BY a ORDER BY b) AS r FROM t",
        "CREATE VIEW running AS SELECT a, b, SUM(b) OVER (PARTITION BY a ORDER BY b) AS rs FROM t",
        "CREATE VIEW prev AS SELECT a, b, LAG(b) OVER (PARTITION BY a ORDER BY b) AS pb FROM t",
        // gathered to worker 0: a global TOP-K and an unpartitioned window
        "CREATE VIEW best AS SELECT a, b FROM t ORDER BY b DESC, a LIMIT 3",
        "CREATE VIEW grun AS SELECT a, b, SUM(b) OVER (ORDER BY b) AS rs FROM t",
        "CREATE VIEW exc AS SELECT a FROM t EXCEPT SELECT a FROM u",
        // a scalar on every worker, its outer rows anywhere; a correlated one by its key
        "CREATE VIEW scal AS SELECT a, b, (SELECT MAX(c) FROM u) AS m FROM t",
        "CREATE VIEW corr AS SELECT a, b, (SELECT COUNT(*) FROM u WHERE u.a = t.b) AS n FROM t",
        "CREATE VIEW vals AS SELECT t.a, t.b, f.n FROM t JOIN (VALUES (1, 'one'), (3, 'three')) f(k, n) ON f.k = t.a",
        // trampolines: the state of the operators inside, placed like any other
        "CREATE VIEW walk AS WITH TRAMPOLINE w(b, n, start, at) BRANCH(b) AS (SELECT 1, 3, a, a FROM t " +
        "BRANCH 1: SELECT CASE WHEN w.n > 1 THEN 1 ELSE 0 END, w.n - 1, w.start, u.c % 6 FROM w JOIN u ON w.at = u.a " +
        "WHERE NOT EXISTS (SELECT 1 FROM d WHERE d.a = u.c)) SELECT start, at FROM w",
        // lookups by a key, which is the rows' or the table's own, and without one: in a table that every worker has
        "CREATE VIEW found AS WITH TRAMPOLINE w(b, n, a, v) BRANCH(b) AS (SELECT 1, 3, a, b FROM t " +
        "BRANCH 1: SELECT 2, w.n, w.a, COALESCE(u.c, w.v + 1) % 40 FROM w LEFT JOIN u ON w.v % 6 = u.a AND u.c > w.v " +
        "BRANCH 2: SELECT CASE WHEN n = 0 THEN 0 WHEN v > (SELECT AVG(b) FROM t) THEN 3 ELSE 1 END, n - 1, a, v FROM w " +
        "BRANCH 3: SELECT 1, w.n, w.a, w.v + CAST((SELECT COUNT(*) FROM u WHERE u.a = w.a) % 5 AS INT) FROM w) SELECT a, v FROM w",
        "CREATE VIEW rounds AS WITH RECURSIVE w(b, n, a, v) USING TRAMPOLINE (b) AS ((SELECT 1 + b % 2, 3, a, b FROM t) " +
        "BRANCH 1: (SELECT 3, n, a, CAST(SUM(v) AS INT) FROM w GROUP BY n, a) " +
        "BRANCH 2: (SELECT 3, w.n, w.a, u.c FROM w LEFT JOIN u ON w.v = u.c) " +
        "BRANCH 3 MERGE: (SELECT CASE WHEN n > 0 THEN 1 + n % 2 ELSE 0 END, n - 1, a, v % 10 FROM w)) SELECT a, v FROM w",
        "CREATE VIEW reach AS WITH RECURSIVE w(b, start, at) USING TRAMPOLINE (b) AS ((SELECT 1, a, a FROM t) " +
        "BRANCH 1 DISTINCT: (SELECT 0, start, at FROM w UNION ALL SELECT 1, w.start, u.c FROM w JOIN u ON w.at = u.a)) SELECT start, at FROM w",
        // a trampoline in each round of another, and one for each row of t
        "CREATE VIEW within AS WITH TRAMPOLINE w(b, n, a, v) BRANCH(b) AS (SELECT 1, 2, a, b FROM t " +
        "BRANCH 1: WITH TRAMPOLINE x(c, n, a, v, k) BRANCH(c) AS (SELECT 1, n, a, v, 2 FROM w " +
        "BRANCH 1: SELECT CASE WHEN x.k > 0 THEN 1 ELSE 0 END, x.n, x.a, u.c, x.k - 1 FROM x JOIN u ON u.a = x.v % 6) " +
        "SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, a, CAST(SUM(v) % 40 AS INT) FROM x GROUP BY n, a) SELECT a, v, n FROM w",
        "CREATE VIEW each AS SELECT t.a, t.b, l.at, l.n FROM t, LATERAL (" +
        "WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (SELECT 1, 0, t.a " +
        "BRANCH 1: SELECT CASE WHEN w.n < 3 THEN 1 ELSE 0 END, w.n + 1, u.c % 6 FROM w JOIN u ON u.a = w.at AND u.c < t.b) SELECT at, n FROM w) l",
        "CREATE VIEW full_each AS SELECT t.a, t.b, l.c, l.name FROM t, LATERAL (SELECT x.c, y.name FROM (SELECT * FROM u WHERE u.c < t.b) x " +
        "FULL JOIN (SELECT * FROM d WHERE d.a <> t.a) y ON x.a = y.a) l",
        // operators in a trampoline that keep their state in an order or a store of their own; a broadcast join there
        "CREATE VIEW within_windows AS WITH TRAMPOLINE w(b, n, a, v, r) BRANCH(b) AS (SELECT 1, 2, a, b, 0 FROM t " +
        "BRANCH 1: SELECT 2, n, a, v, CAST(RANK() OVER (PARTITION BY n, a ORDER BY v) AS INT) FROM w " +
        "BRANCH 2: SELECT 3, n, a, CAST(SUM(v) OVER (PARTITION BY n, a ORDER BY v) % 40 AS INT), r FROM w " +
        "BRANCH 3: SELECT 4, n, a, COALESCE(LAG(v) OVER (PARTITION BY n, a ORDER BY v), 0), r FROM w " +
        "BRANCH 4: SELECT 5, n, a, v, r FROM (SELECT * FROM w ORDER BY v DESC, a, r LIMIT 9) z " +
        "BRANCH 5: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.a, (w.v + CAST(g.c AS INT)) % 40, w.r FROM w CROSS JOIN (SELECT COUNT(*) AS c FROM u) g) " +
        "SELECT a, v, r FROM w",
        // grouped by the key their rows are already placed by, so with no exchange behind a join that broadcasts its other side
        "CREATE VIEW cross_grouped AS SELECT x.a, SUM(x.s + g.n) AS s FROM (SELECT a, SUM(b) AS s FROM t GROUP BY a) x CROSS JOIN (SELECT COUNT(*) AS n FROM u) g GROUP BY x.a",
        "CREATE VIEW left_grouped AS SELECT x.a, SUM(x.s + g.n) AS s FROM (SELECT a, SUM(b) AS s FROM t GROUP BY a) x LEFT JOIN (SELECT COUNT(*) AS n FROM u) g ON TRUE GROUP BY x.a",
        "CREATE VIEW scal_grouped AS SELECT x.a, SUM(x.s) AS s FROM (SELECT a, SUM(b) AS s FROM t GROUP BY a) x WHERE x.s > (SELECT AVG(b) FROM t) GROUP BY x.a",
        "CREATE VIEW scal_joined AS SELECT t.a, SUM(t.b) AS s FROM t JOIN u ON t.a = u.a WHERE t.b > (SELECT AVG(b) FROM t) GROUP BY t.a",
        // ASOF joins (docs/design-asof-join.md): placed by the key, and gathered to worker 0 without one
        "CREATE VIEW asof_k AS SELECT t.a, t.b, u.c FROM t ASOF LEFT JOIN u ON t.a = u.a AND t.b >= u.c",
        "CREATE VIEW asof_g AS SELECT t.a, t.b, u.c FROM t ASOF JOIN u ON t.b < u.c",
    ];

    private static readonly HashSet<string> Views =
        new(["by_c", "by_a", "nested", "dist", "lo", "ro", "fo", "lor", "semi", "anti", "total", "share", "top2", "ranked",
             "running", "prev", "best", "grun", "exc", "scal", "corr", "vals", "walk", "found", "rounds", "reach",
             "within", "each", "full_each", "within_windows", "cross_grouped", "left_grouped", "scal_grouped", "scal_joined",
             "asof_k", "asof_g"],
            StringComparer.Ordinal);

    // Enough of them for a rewrite of many files: crashing at every write costs the square of their number.
    private static readonly HashSet<string> CrashedViews =
        new(["by_c", "nested", "dist", "lo", "lor", "anti", "total", "share", "ranked", "best", "scal", "walk"], StringComparer.Ordinal);

    private static ParallelCompiledProgram Compile(int workers, TraceFamily family = TraceFamily.Flat, HashSet<string>? views = null)
    {
        Assert.True(
            SqlProgram.TryCompileParallel(
                Sql, views ?? Views, workers, out var p, ArrowSqlSnapshotCodecs.Instance,
                new CompileOptions { TraceFamily = family }),
            "parallel compile refused: " + string.Join("; ", SqlProgram.ParallelBlockers(Sql, views ?? Views)
                .Select(b => b.View + " [" + string.Join(", ", b.Blockers) + "]")));
        return p!;
    }

    // A deterministic feed with inserts and deletes; tick k is the same in every run.
    private sealed class Feed(int seed)
    {
        private readonly Random _rng = new(seed);
        private readonly List<object?[]> _t = [];
        private readonly List<object?[]> _d = [];

        public void Tick(Action<string, object?[], bool> push)
        {
            for (var i = 0; i < 8; i++)
            {
                var row = new object?[] { _rng.Next(0, 6), _rng.Next(0, 40) };
                _t.Add(row);
                push("t", row, true);
            }

            if (_t.Count > 4 && _rng.Next(2) == 0)
            {
                var victim = _t[_rng.Next(_t.Count)];
                _t.Remove(victim);
                push("t", victim, false);
            }

            push("u", [_rng.Next(0, 6), _rng.Next(0, 30)], true);
            var drow = new object?[] { _rng.Next(0, 8), "n" + _rng.Next(0, 4) };
            _d.Add(drow);
            push("d", drow, true);
            if (_d.Count > 3 && _rng.Next(3) == 0)
            {
                var victim = _d[_rng.Next(_d.Count)];
                _d.Remove(victim);
                push("d", victim, false);
            }
        }
    }

    private static void Tick(ParallelCompiledProgram p, Feed feed)
    {
        feed.Tick((table, row, insert) =>
        {
            if (insert)
            {
                p.Table(table).Insert(row);
            }
            else
            {
                p.Table(table).Delete(row);
            }
        });
        p.Step();
    }

    private static void Tick(CompiledProgram p, Feed feed)
    {
        feed.Tick((table, row, insert) =>
        {
            if (insert)
            {
                p.Table(table).Insert(row);
            }
            else
            {
                p.Table(table).Delete(row);
            }
        });
        p.Step();
    }

    private static string Digest(IEnumerable<string> views, Func<string, IEnumerable<string>> rows) =>
        string.Join("\n", views.OrderBy(v => v, StringComparer.Ordinal)
            .Select(v => v + ": " + string.Join("; ", rows(v).OrderBy(s => s, StringComparer.Ordinal))));

    private static string Digest(ParallelCompiledProgram p) =>
        Digest(p.Outputs.Keys, v => p.Outputs[v].CurrentView.Select(e => Row(e.Key, p.Outputs[v].Schema.Count) + "#" + e.Value.Value));

    private static string Digest(CompiledProgram p) =>
        Digest(p.Outputs.Keys, v => p.Outputs[v].CurrentView.Select(e => Row(e.Key, p.Outputs[v].Schema.Count) + "#" + e.Value.Value));

    private static string Row(DbspNet.Core.Collections.StructuralRow r, int n) =>
        string.Join("|", Enumerable.Range(0, n).Select(i => FormattableString.Invariant($"{r[i]}")));

    [Fact]
    public void EveryStatefulOperator_HasAStatedPlacement()
    {
        using var p = Compile(3);
        var replica = p.Circuit.Replicas[0];
        var stateful = Enumerable.Range(0, replica.Operators.Count).Where(i => replica.Operators[i] is ISnapshotable).ToList();
        Assert.NotEmpty(stateful);
        foreach (var i in stateful)
        {
            Assert.True(p.ReshardSpecs.TryGetValue(i, out var spec), $"operator {i} ({replica.Operators[i].GetType().Name}) has no spec");
            Assert.Null(spec!.Unsupported);
            Assert.NotEmpty(spec.Files);
        }

        Assert.Equal(stateful.Count, p.ReshardSpecs.Count);
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    [InlineData(4, 12)]
    [InlineData(12, 4)]
    [InlineData(5, 2)]
    public async Task Reshard_ThenContinue_MatchesAnUninterruptedRun(int oldW, int newW)
    {
        var fs = new DbspNet.Persistence.IO.InMemoryTableFileSystem();
        var reference = SqlProgram.Compile(Sql, Views, ArrowSqlSnapshotCodecs.Instance);
        var refFeed = new Feed(11);
        var feed = new Feed(11);
        using (var producer = Compile(oldW))
        {
            for (var tick = 0; tick < 6; tick++)
            {
                Tick(producer, feed);
                Tick(reference, refFeed);
            }

            Assert.Equal(Digest(reference), Digest(producer));
            await ParallelSnapshot.WriteAsync(producer.Circuit, fs);
        }

        using var restored = Compile(newW);
        Assert.Equal(oldW, await ParallelReshard.RewriteAsync(fs, restored));
        Assert.Equal(newW, await ParallelSnapshot.RecordedWorkersAsync(fs));
        await ParallelSnapshot.ReadAsync(restored.Circuit, fs);
        Assert.Equal(Digest(reference), Digest(restored));

        for (var tick = 6; tick < 11; tick++)
        {
            Tick(reference, refFeed);
            Tick(restored, feed);
            Assert.True(Digest(reference) == Digest(restored), $"tick {tick}: the re-sharded run differs");
        }
    }

    // Window operators as block stores checkpoint as their own files (docs/design-bounded-memory.md
    // §3g): the rewrite reads those back as rows and writes the rows at the new W, which restore
    // reads as before. Partitions past 4 rows are chunked, so both the record and chunks move.
    [Theory]
    [InlineData(3, 2)]
    [InlineData(2, 4)]
    public async Task Reshard_FromWindowStoreFiles_ThenContinue_MatchesAnUninterruptedRun(int oldW, int newW)
    {
        using var layout = DbspNet.Persistence.Runs.StateLayout.Use(true);
        using var windows = DbspNet.Core.Operators.Stateful.Blocks.TraceBlocksMode.Use(join: true, window: true);
        using var chunks = DbspNet.Core.Operators.Stateful.Blocks.TraceBlocksMode.UseChunks(promoteRows: 4, chunkRows: 2);
        var fs = new DbspNet.Persistence.IO.InMemoryTableFileSystem();
        var reference = SqlProgram.Compile(Sql, Views, ArrowSqlSnapshotCodecs.Instance);
        var refFeed = new Feed(23);
        var feed = new Feed(23);
        using (var producer = Compile(oldW))
        {
            for (var tick = 0; tick < 6; tick++)
            {
                Tick(producer, feed);
                Tick(reference, refFeed);
            }

            await ParallelSnapshot.WriteAsync(producer.Circuit, fs);
        }

        var storeFiles = 0;
        await foreach (var f in fs.ListAsync(DbspNet.Persistence.Runs.RunSweep.RunsPrefix))
        {
            storeFiles += f.Path.EndsWith("/store.chunks.manifest", StringComparison.Ordinal) ? 1 : 0;
        }

        Assert.True(storeFiles >= 3 * oldW, $"{storeFiles} window store files at W={oldW}");

        using var restored = Compile(newW);
        Assert.Equal(oldW, await ParallelReshard.RewriteAsync(fs, restored));
        await ParallelSnapshot.ReadAsync(restored.Circuit, fs);
        Assert.Equal(Digest(reference), Digest(restored));

        for (var tick = 6; tick < 11; tick++)
        {
            Tick(reference, refFeed);
            Tick(restored, feed);
            Assert.True(Digest(reference) == Digest(restored), $"tick {tick}: the re-sharded run differs");
        }
    }

    // A join in a trampoline with a relation that every worker has keeps its left rows where they came, which no column
    // tells: the rewrite puts them anywhere, and what takes one back arrives elsewhere. What the join writes for the two must meet before it goes
    // round: here a row goes from i to i + 1 and back until it is at the last digit that u says, so once that is one
    // no row comes by, each of the two would go round for ever. The same for what the first rows come from.
    [Theory]
    [InlineData("s", 24, "w WHERE w.at % 10 <> (SELECT MAX(a) FROM u)", 2, 3)]
    [InlineData("s", 24, "w WHERE w.at % 10 <> (SELECT MAX(a) FROM u)", 4, 2)]
    [InlineData("s", 24, "w CROSS JOIN (SELECT MAX(a) AS m FROM u) g WHERE w.at % 10 <> g.m", 2, 3)]
    [InlineData("s", 24, "w CROSS JOIN (SELECT MAX(a) AS m FROM u) g WHERE w.at % 10 <> g.m", 4, 2)]
    [InlineData("s", 24, "w CROSS JOIN (SELECT MAX(a) AS m FROM u) g WHERE w.at % 10 <> g.m BRANCH 2: SELECT DISTINCT 0, w.at + g.m FROM w CROSS JOIN (SELECT MAX(a) AS m FROM u) g", 2, 3)]
    [InlineData("s", 24, "w CROSS JOIN (SELECT MAX(a) AS m FROM u) g WHERE w.at % 10 <> g.m BRANCH 2: SELECT DISTINCT 0, w.at + g.m FROM w CROSS JOIN (SELECT MAX(a) AS m FROM u) g", 4, 2)]
    [InlineData("(SELECT at + 0 AS at FROM s) s0 CROSS JOIN (SELECT MAX(a) AS m FROM u) g WHERE g.m <> 1", 0, "w WHERE w.at % 10 <> 7", 2, 3)]
    [InlineData("(SELECT at + 0 AS at FROM s) s0 CROSS JOIN (SELECT MAX(a) AS m FROM u) g WHERE g.m <> 1", 0, "w WHERE w.at % 10 <> 7", 4, 2)]
    public async Task Reshard_RowsKeptAnywhereInATrampoline_DoNotGoRoundOnTheirOwn(string start, int rows, string from, int oldW, int newW)
    {
        string[] sql =
        [
            "CREATE TABLE s (at INT NOT NULL)",
            "CREATE TABLE u (a INT NOT NULL)",
            "CREATE VIEW v AS WITH TRAMPOLINE w(b, at) BRANCH(b) AS (SELECT 1, at FROM " + start + " BRANCH 1: SELECT 0, at FROM w UNION ALL " +
            "SELECT 1, CASE WHEN w.at % 2 = 0 THEN w.at + 1 ELSE w.at - 1 END FROM " + from + ") SELECT at FROM w",
        ];
        ParallelCompiledProgram Compiled(int workers)
        {
            Assert.True(SqlProgram.TryCompileParallel(
                sql, new HashSet<string>(["v"], StringComparer.Ordinal), workers, out var p, ArrowSqlSnapshotCodecs.Instance,
                new CompileOptions { RecursionLimit = 50, BroadcastSmallDimensionJoins = true }));
            return p!;
        }

        var fs = new DbspNet.Persistence.IO.InMemoryTableFileSystem();
        var starts = Enumerable.Range(1, 12).Select(i => 10 * i).ToList();
        using (var producer = Compiled(oldW))
        {
            producer.Table("u").Insert(1);
            foreach (var at in starts)
            {
                producer.Table("s").Insert(at);
            }

            producer.Step();
            Assert.Equal(rows, producer.Outputs["v"].CurrentView.Count);
            await ParallelSnapshot.WriteAsync(producer.Circuit, fs);
        }

        using var restored = Compiled(newW);
        await ParallelReshard.RewriteAsync(fs, restored);
        await ParallelSnapshot.ReadAsync(restored.Circuit, fs);
        starts.ForEach(at => restored.Table("s").Delete(at));
        restored.Step();
        Assert.Equal(0, restored.Outputs["v"].CurrentView.Count);

        restored.Table("u").Insert(5);
        restored.Step();
        Assert.Equal(0, restored.Outputs["v"].CurrentView.Count);
    }

    [Fact]
    public async Task Rewrite_IsANoOp_AtTheSameWorkerCount_OrWithoutASnapshot()
    {
        var fs = new DbspNet.Persistence.IO.InMemoryTableFileSystem();
        using var p = Compile(3);
        Assert.Null(await ParallelReshard.RewriteAsync(fs, p));
        Tick(p, new Feed(1));
        await ParallelSnapshot.WriteAsync(p.Circuit, fs);
        Assert.Null(await ParallelReshard.RewriteAsync(fs, p));
    }

    [Fact]
    public async Task AWrongPlacement_IsCaughtOnTheOldData_AndNothingIsCommitted()
    {
        var fs = new DbspNet.Persistence.IO.InMemoryTableFileSystem();
        using (var producer = Compile(3))
        {
            var feed = new Feed(5);
            for (var tick = 0; tick < 4; tick++)
            {
                Tick(producer, feed);
            }

            await ParallelSnapshot.WriteAsync(producer.Circuit, fs);
        }

        using var target = Compile(2);
        // Claim every hash-placed file hashes to the constant 0: entries on workers 1 and 2 contradict it.
        var wrong = target.ReshardSpecs.ToDictionary(
            kv => kv.Key,
            kv => kv.Value with
            {
                Files = kv.Value.Files.Select(f => f.Placement is ReshardPlacement.Hash
                    ? f switch
                    {
                        ZSetReshardFile z => (ReshardFile)(z with { Placement = new ReshardPlacement.Hash(_ => 0) }),
                        IndexedReshardFile i => i with { Placement = new ReshardPlacement.Hash(_ => 0) },
                        KeyedBlobsReshardFile k => k with { Placement = new ReshardPlacement.Hash(_ => 0) },
                        _ => f,
                    }
                    : f).ToList(),
            });
        var lying = new ParallelCompiledProgram(target.Circuit, target.Inputs, target.Outputs, wrong);

        var pointer = await fs.ReadAllBytesAsync("current.txt");
        var ex = await Assert.ThrowsAsync<InvalidDataException>(async () => await ParallelReshard.RewriteAsync(fs, lying));
        Assert.Contains("does not match where the state actually is", ex.Message, StringComparison.Ordinal);
        Assert.Equal(pointer, await fs.ReadAllBytesAsync("current.txt"));
        Assert.Equal(3, await ParallelSnapshot.RecordedWorkersAsync(fs));
    }

    [Fact]
    public async Task SpineTraces_AreRefused()
    {
        var fs = new DbspNet.Persistence.IO.InMemoryTableFileSystem();
        using (var producer = Compile(2, TraceFamily.Spine))
        {
            Tick(producer, new Feed(3));
            await ParallelSnapshot.WriteAsync(producer.Circuit, fs);
        }

        using var target = Compile(3, TraceFamily.Spine);
        var ex = await Assert.ThrowsAsync<NotSupportedException>(async () => await ParallelReshard.RewriteAsync(fs, target));
        Assert.Contains("spine", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACrashAnywhereInTheRewrite_LeavesARestorableSnapshot()
    {
        // Counts mutations: the cleanup a checkpoint defers must happen inside the count.
        using var inlineCleanup = CheckpointCleanup.Inline();
        // Build the source snapshot once, then crash the rewrite at every mutation in turn. After
        // each crash (process crash and power loss), the store must restore either at the old W
        // (before the commit) or at the new W (after it), and either way equal the reference.
        var source = new CrashSimulatingFileSystem();
        var reference = SqlProgram.Compile(Sql, CrashedViews, ArrowSqlSnapshotCodecs.Instance);
        var refFeed = new Feed(21);
        var feed = new Feed(21);
        using (var producer = Compile(3, views: CrashedViews))
        {
            for (var tick = 0; tick < 3; tick++)
            {
                Tick(producer, feed);
                Tick(reference, refFeed);
            }

            await ParallelSnapshot.WriteAsync(producer.Circuit, source);
        }

        var expected = Digest(reference);
        var sawOld = false;
        var sawNew = false;
        for (var k = 0; ; k++)
        {
            var fs = await source.AfterProcessCrashAsync();
            fs.CrashAt = fs.Mutations + k;
            using var target = Compile(2, views: CrashedViews);
            var completed = true;
            try
            {
                await ParallelReshard.RewriteAsync(fs, target);
            }
            catch (SimulatedCrashException)
            {
                completed = false;
            }

            foreach (var after in new[] { await fs.AfterProcessCrashAsync(), await fs.AfterPowerLossAsync() })
            {
                var w = await ParallelSnapshot.RecordedWorkersAsync(after);
                Assert.True(w is 3 or 2, $"crash point {k}: recorded W {w}");
                sawOld |= w == 3;
                sawNew |= w == 2;
                using var restored = Compile(w!.Value, views: CrashedViews);
                await ParallelSnapshot.ReadAsync(restored.Circuit, after);
                Assert.True(expected == Digest(restored), $"crash point {k}: restored state differs (W={w})");
            }

            if (completed)
            {
                break;
            }
        }

        Assert.True(sawOld && sawNew);
    }
}
