// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Concurrent;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// A small tick of a trampoline is run by one thread for all workers (docs/design-trampoline.md, Small ticks on one
/// thread). It is the same tick: the same results, and the same state on every worker to the byte, wherever that thread
/// stops and every worker goes on by itself.
/// </summary>
public class TrampolineTogetherTests
{
    private static readonly string[] Tables = ["CREATE TABLE e (src INT NOT NULL, dst INT NOT NULL)", "CREATE TABLE t (id INT NOT NULL, x INT NOT NULL)"];

    public static TheoryData<string> Programs => [.. Queries.Keys];

    private static readonly Dictionary<string, string> Queries = new(StringComparer.Ordinal)
    {
        // Rows one by one, past a join and one that takes rows away.
        ["linear"] =
            "WITH TRAMPOLINE w(b, n, at, id) BRANCH(b) AS (SELECT 1, 2, x, id FROM t " +
            "BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst, w.id FROM w JOIN e ON w.at = e.src " +
            "WHERE NOT EXISTS (SELECT 1 FROM t WHERE t.id = e.dst + 4)) SELECT * FROM w",

        // Past lookups by a key and without one, which hold what a table's change gives from phase to phase.
        ["lookups"] =
            "WITH TRAMPOLINE w(b, n, at, id) BRANCH(b) AS (SELECT 1, 2, x, id FROM t " +
            "BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, COALESCE(e.dst, w.at + 1), w.id FROM w LEFT JOIN e ON w.at = e.src " +
            "WHERE w.at < 3 + (SELECT MAX(src) FROM e)) SELECT * FROM w",

        // Round by round: waves that meet, an aggregate, DISTINCT.
        ["rounds"] =
            "WITH RECURSIVE w(b, n, at) USING TRAMPOLINE (b) AS ((SELECT 1 + id % 2, 2, x FROM t) " +
            "BRANCH 1: (SELECT 3, w.n, e.dst FROM w JOIN e ON w.at = e.src) BRANCH 2: (SELECT 3, n, at FROM w) " +
            "BRANCH 3 MERGE: (SELECT 4, n - 1, CAST(COUNT(*) AS INT) + at FROM w GROUP BY n, at) " +
            "BRANCH 4 DISTINCT: (SELECT CASE WHEN n > 0 THEN 1 + n % 2 ELSE 0 END, n, at % 6 FROM w)) SELECT * FROM w",

        // One in a branch of another, both with exchanges.
        ["nested"] =
            "WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (SELECT 1, 1, x FROM t BRANCH 1: " +
            "WITH TRAMPOLINE v(c, n, at, d) BRANCH(c) AS (SELECT 1, n, at, 0 FROM w " +
            "BRANCH 1: SELECT CASE WHEN v.d >= v.n THEN 0 ELSE 1 END, v.n, e.dst, v.d + 1 FROM v JOIN e ON v.at = e.src) " +
            "SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, at FROM v) SELECT * FROM w",
    };

    // The first step meets everything new, and on the first tick of a circuit every worker is at its part. Then one row is
    // added, one taken away, and more than one worker gets something at a time.
    internal static readonly (string Table, int[] Row, bool Add)[][] Steps =
    [
        [("e", [0, 1], true), ("e", [1, 2], true), ("e", [2, 3], true), ("e", [3, 0], true), ("e", [1, 4], true), ("t", [1, 0], true), ("t", [2, 1], true)],
        [("t", [3, 2], true)],
        [("e", [1, 4], false), ("e", [4, 0], true), ("t", [2, 1], false), ("t", [7, 1], true), ("t", [8, 3], true)],
        [("t", [1, 0], false), ("e", [2, 3], false)],
    ];

    internal static CompileOptions With(TrampolineTogether? together) => new() { TrampolineTogether = together };

    // No clock: one thread is at it until the test says so.
    internal static TrampolineTogether Until(Func<bool> enough, int rows = int.MaxValue) => new(rows) { Enough = enough };

    internal static ParallelCompiledProgram Compile(string name, int workers, CompileOptions options)
    {
        Assert.True(SqlProgram.TryCompileParallel(
            [.. Tables, "CREATE VIEW v AS " + Queries[name]], new HashSet<string>(["v"], StringComparer.Ordinal), workers, out var p,
            ArrowSqlSnapshotCodecs.Instance, options));
        return p!;
    }

    internal static void Push(ParallelCompiledProgram p, (string Table, int[] Row, bool Add)[] step)
    {
        foreach (var (table, row, add) in step)
        {
            if (add)
            {
                p.Table(table).Insert(row[0], row[1]);
            }
            else
            {
                p.Table(table).Delete(row[0], row[1]);
            }
        }
    }

    internal static string View(ParallelCompiledProgram p) =>
        string.Join("; ", p.Outputs["v"].CurrentView.Select(kv => $"{kv.Key}×{kv.Value.Value}").Order(StringComparer.Ordinal));

    private static List<string> Run(string name, int workers, CompileOptions options, Action<ParallelCompiledProgram> before)
    {
        using var p = Compile(name, workers, options);
        before(p);
        var views = new List<string>();
        foreach (var step in Steps)
        {
            Push(p, step);
            p.Step();
            views.Add(View(p));
        }

        return views;
    }

    private static List<string> ByOne(string name)
    {
        var p = SqlProgram.Compile([.. Tables, "CREATE VIEW v AS " + Queries[name]], new HashSet<string>(["v"], StringComparer.Ordinal));
        var views = new List<string>();
        foreach (var step in Steps)
        {
            foreach (var (table, row, add) in step)
            {
                p.Inputs[table].Push([([row[0], row[1]], add ? 1 : -1)]);
            }

            p.Step();
            views.Add(string.Join("; ", p.Outputs["v"].CurrentView.Select(kv => $"{kv.Key}×{kv.Value.Value}").Order(StringComparer.Ordinal)));
        }

        Assert.All(views, v => Assert.NotEmpty(v));
        return views;
    }

    internal static TrampolineOp Trampoline(ParallelCompiledProgram p, int worker = 0) =>
        Assert.Single(p.Circuit.Replicas[worker].Operators.OfType<TrampolineOp>());

    // The ticks that one thread has begun, of the trampolines in branches too.
    private static long TicksTogether(RootCircuit circuit) =>
        circuit.Operators.OfType<TrampolineOp>().Sum(t => t.Driver.TicksTogether + TicksTogether(t.Circuit));

    /// <summary>One thread stops before each replica's way to each meeting of every tick: a run stops at the same place of
    /// each tick, and there is one for every place. Where it stops in a trampoline in a branch, the one around it has to go
    /// on as well.</summary>
    [Theory]
    [MemberData(nameof(Programs))]
    public void HandedOver_AtEveryPlace_ItIsTheSame(string name)
    {
        var expected = ByOne(name);
        var stops = 0;
        for (var place = 0; ; place++)
        {
            ParallelCompiledProgram? running = null;
            var (tick, asked, stopped) = (-1L, 0, 0);
            bool Here()
            {
                var now = TicksTogether(running!.Circuit.Replicas[0]);
                (tick, asked) = (now, now == tick ? asked + 1 : 0);
                stopped += asked == place ? 1 : 0;
                return asked == place;
            }

            var views = Run(name, 3, With(Until(Here)), p => running = p);
            Assert.True(expected.SequenceEqual(views), $"{name}, handed over at {place}:\n{string.Join("\n", views)}\nnot\n{string.Join("\n", expected)}");
            stops += stopped;
            if (stopped == 0)
            {
                break; // no tick has so many
            }
        }

        Assert.True(stops > 50, $"only {stops} stops");
    }

    /// <summary>Every worker's checkpoint has the same bytes, however the ticks were run.</summary>
    [Theory]
    [MemberData(nameof(Programs))]
    public async Task TheStateOfEveryWorker_IsTheSameToTheByte(string name)
    {
        async Task<Dictionary<string, string>> Files(TrampolineTogether? together)
        {
            var fs = new InMemoryTableFileSystem();
            using var p = Compile(name, 3, With(together));
            foreach (var step in Steps)
            {
                Push(p, step);
                p.Step();
            }

            await ParallelSnapshot.WriteAsync(p.Circuit, fs);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            await foreach (var file in fs.ListAsync(string.Empty))
            {
                files[file.Path] = Convert.ToHexString(await fs.ReadAllBytesAsync(file.Path));
            }

            return files;
        }

        var apart = await Files(null);
        Assert.NotEmpty(apart);
        var asked = 0;
        foreach (var together in new[] { Until(() => false), Until(() => true), Until(() => asked++ % 5 == 4) })
        {
            var files = await Files(together);
            Assert.Equal(apart.Keys.Order(StringComparer.Ordinal), files.Keys.Order(StringComparer.Ordinal));
            Assert.All(apart, f => Assert.True(f.Value == files[f.Key], f.Key));
        }
    }

    /// <summary>One thread cannot step a circuit whose first tick has not been, nor one in which some operator meets its
    /// other replicas without saying so: it would wait for them for ever.</summary>
    [Theory]
    [MemberData(nameof(Programs))]
    public void WhatOneThreadCannotStep(string name)
    {
        using var p = Compile(name, 2, With(Until(() => false)));
        var trampoline = Trampoline(p);
        var said = trampoline.Circuit.Operators.OfType<Core.Circuit.Operators.IMeetingOperator>().Sum(o => o.Coordinators);
        Assert.True(said > 0);
        Assert.False(trampoline.CanTickTogether);
        Push(p, Steps[0]);
        p.Step();
        Assert.True(trampoline.CanTickTogether);

        using var q = Compile(name, 2, With(null));
        Push(q, Steps[0]);
        q.Step();
        Assert.False(Trampoline(q).Circuit.CanStepTogether(said + 1));
    }
}

/// <summary>Which thread is at a tick; the hook that tells is the process's.</summary>
[Collection(nameof(Connectors.FailStopTests))]
public class TrampolineThreadsTests
{
    /// <summary>A tick is one thread's, unless it may not be or there is much for several workers.</summary>
    [Fact]
    public void WhoRunsATick()
    {
        // The ticks of a step that adds rows, and how many of them one thread ran.
        static (long Together, int Ticks) Last(TrampolineTogether? together, int rows, int nodes)
        {
            using var p = TrampolineTogetherTests.Compile("linear", 4, TrampolineTogetherTests.With(together));
            TrampolineTogetherTests.Push(p, TrampolineTogetherTests.Steps[0]);
            p.Step();
            var driver = TrampolineTogetherTests.Trampoline(p).Driver;
            var before = driver.TicksTogether;
            var circuits = Enumerable.Range(0, 4).Select(w => TrampolineTogetherTests.Trampoline(p, w).Circuit).ToHashSet();
            var threads = new ConcurrentDictionary<(long Tick, int Thread), bool>();

            // What the hang watch sees of a worker that is at one tick after another: it moves with each.
            var places = new ConcurrentDictionary<(int Worker, int Version), long>();
            var stood = 0;

            for (var i = 0; i < rows; i++)
            {
                p.Table("t").Insert(10 + i, i % nodes);
            }

            var outer = RootCircuit.AfterOperatorStep;
            RootCircuit.AfterOperatorStep = (c, _) =>
            {
                if (circuits.Contains(c))
                {
                    threads.TryAdd((c.TickCount, Environment.CurrentManagedThreadId), true);
                    var progress = WorkerProgress.Current!;
                    if (places.GetOrAdd((progress.Worker, progress.Version), c.TickCount) != c.TickCount)
                    {
                        Interlocked.Increment(ref stood);
                    }
                }
            };
            try
            {
                p.Step();
            }
            finally
            {
                RootCircuit.AfterOperatorStep = outer;
            }

            var ticks = TrampolineTogetherTests.Trampoline(p).LastTicks;
            var byOne = threads.Keys.GroupBy(k => k.Tick).Count(g => g.Count() == 1);
            Assert.Equal(driver.TicksTogether - before, byOne);
            Assert.Equal(0, stood);
            Assert.All(threads.Keys.GroupBy(k => k.Tick), g => Assert.True(g.Count() is 1 or 4));
            return (byOne, ticks);
        }

        var (together, ticks) = Last(TrampolineTogetherTests.Until(() => false), rows: 64, nodes: 4);
        Assert.True(ticks > 3);
        Assert.Equal(ticks, together);
        Assert.Equal((0, ticks), Last(null, rows: 64, nodes: 4));

        // Every worker has its part from the start where others than the one with most have so many rows.
        Assert.Equal((0, ticks), Last(TrampolineTogetherTests.Until(() => false, rows: 0), rows: 64, nodes: 4));
        Assert.InRange(Last(TrampolineTogetherTests.Until(() => false, rows: 8), rows: 64, nodes: 4).Together, 0, ticks - 1);

        // However many there are, those at one node are one worker's.
        Assert.InRange(Last(TrampolineTogetherTests.Until(() => false, rows: 8), rows: 64, nodes: 1).Together, 1, ticks - 1);
    }
}
