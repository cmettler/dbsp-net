// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Concurrent;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Tests.Connectors;

namespace DbspNet.Tests.Circuit;

/// <summary>
/// The thread that asks a parallel circuit for a small step runs it for all workers (docs/design-trampoline.md, Small ticks
/// on one thread). It is the same step: the same results, and the same state on every worker to the byte, wherever that
/// thread stops and the workers go on by themselves.
/// </summary>
public class SmallStepsTests
{
    internal static readonly StepTogether Always = new(int.MaxValue, double.PositiveInfinity) { Longest = double.PositiveInfinity, LongestRest = 0 };

    internal static StepTogether Until(Func<bool> enough) => Always with { Enough = enough };

    /// <summary>A way to step a circuit, by turns: as it is by default, on the workers' threads only, on this one only, and on
    /// this one to somewhere in the step.</summary>
    internal static void Way(ParallelCircuit circuit, int way)
    {
        var asked = 0;
        switch (way % 4)
        {
            case 1:
                circuit.Together = null;
                break;
            case 2:
                circuit.Together = Always;
                break;
            case 3:
                circuit.Together = Until(() => ++asked % 7 == 0);
                break;
        }
    }

    public static TheoryData<string> Programs => [.. StepFaultInjectionTests.AllCases().Select(c => c.Name), "windows, no global rank"];

    // A global rank meets its other replicas unsaid, so no step of the case that has one is run by one thread.
    private static StepFaultInjectionTests.Case Case(string name) =>
        name == "windows, no global rank"
            ? StepFaultInjectionTests.Named("windows") is var c ? c with { Views = [.. c.Views.Where(v => !v.Contains(" grnk ", StringComparison.Ordinal))] } : null!
            : StepFaultInjectionTests.Named(name);

    private static List<(string Table, List<(object?[] Row, long Weight)> Rows)> Changes(ParallelCompiledProgram p, Dictionary<string, List<object?[]>> there, int step, Random rng)
    {
        var changes = new List<(string, List<(object?[], long)>)>();
        foreach (var (table, input) in p.Inputs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!there.TryGetValue(table, out var live))
            {
                there[table] = live = [];
            }

            var rows = new List<(object?[], long)>();
            for (var i = step == 0 ? 5 : rng.Next(0, 3); i > 0; i--)
            {
                if (live.Count > 0 && (live.Count >= 8 || rng.Next(3) == 0))
                {
                    var at = rng.Next(live.Count);
                    rows.Add((live[at], -1));
                    live.RemoveAt(at);
                    continue;
                }

                var row = input.Schema.Columns.Select(c => StepFaultInjectionTests.Value(table, c, step, rng)).ToArray();
                if (table == "edges")
                {
                    row[1] = (int)row[0]! + 1 + rng.Next(3); // acyclic: the UNION ALL closure is finite
                }

                rows.Add((row, 1));
                live.Add(row);
            }

            changes.Add((table, rows));
        }

        return changes;
    }

    private static string Views(ParallelCompiledProgram p) =>
        string.Join("\n", p.Outputs.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => o.Key + ": " +
            string.Join("; ", o.Value.CurrentView.Select(kv => $"{kv.Key}×{kv.Value.Value}").Order(StringComparer.Ordinal))));

    private static async Task<Dictionary<string, string>> Files(ParallelCompiledProgram p)
    {
        var fs = new InMemoryTableFileSystem();
        await ParallelSnapshot.WriteAsync(p.Circuit, fs);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var file in fs.ListAsync(string.Empty))
        {
            files[file.Path] = Convert.ToHexString(await fs.ReadAllBytesAsync(file.Path));
        }

        return files;
    }

    /// <summary>Programs with every kind of operator, step by step: one thread runs the whole step; or it stops at a place that
    /// is another one in every step; or it leaves a trampoline's ticks to the workers. Beside them one whose workers run it.</summary>
    [Theory]
    [MemberData(nameof(Programs))]
    public async Task HoweverAStepIsRun_ItIsTheSame(string name)
    {
        var c = Case(name);
        using var mode = StepFaultInjectionTests.Mode(c);
        var programs = Enumerable.Range(0, 4).Select(_ => StepFaultInjectionTests.Parallel(c, 3)).ToArray();
        if (programs[0] is null)
        {
            return; // a serial-only program
        }

        var asked = 0;
        var most = 0;
        var place = 0;
        programs[0]!.Circuit.Together = null;
        programs[1]!.Circuit.Together = Until(() => ++asked < 0);
        programs[2]!.Circuit.Together = Until(() => asked++ == place);
        programs[3]!.Circuit.Together = Always with { Longest = 0 };
        try
        {
            var there = new Dictionary<string, List<object?[]>>(StringComparer.Ordinal);
            var rng = new Random(StableHash.Of(name));
            var steps = 0;
            for (; steps < 40 || (place < most && steps < 400); steps++)
            {
                var changes = Changes(programs[0]!, there, steps, rng);
                string? expected = null;
                foreach (var p in programs)
                {
                    foreach (var (table, rows) in changes)
                    {
                        p!.Table(table).Push(rows);
                    }

                    asked = 0;
                    p!.Circuit.AdvanceTime(StepFaultInjectionTests.ClockAt + (steps * 1_000_000L));
                    p.Step();
                    most = Math.Max(most, ReferenceEquals(p, programs[1]) ? asked : 0);
                    var views = Views(p);
                    expected ??= views;
                    Assert.True(expected == views, $"{name}, step {steps}, program {Array.IndexOf(programs, p)}, place {place}:\n{views}\nnot\n{expected}");
                }

                place = most == 0 ? 0 : (place + 1) % (most + 1);
            }

            // The first step tells when each stream can be let go: every worker runs its part of it.
            var here = programs.Select(p => p!.Circuit.StepsHere).ToArray();
            Assert.Equal((0, 0), here[0]);
            var never = name.StartsWith("windows", StringComparison.Ordinal) && name != "windows, no global rank";
            Assert.All(here.Skip(1), h => Assert.Equal(never ? 0 : steps - 1, h.Done + h.Begun));
            if (!never && !name.StartsWith("trampoline", StringComparison.Ordinal))
            {
                Assert.Equal((steps - 1, 0), here[1]);
                Assert.Equal((steps - 1, 0), here[3]);
                Assert.True(here[2].Begun >= most, $"{here[2]}, {most} places");
            }

            // A trampoline leaves its first ticks to the workers, or all of them.
            Assert.True(name != "trampoline" || (here[1].Done > 0 && here[1].Done > here[3].Done), $"{here[1]}, {here[3]}");

            if (c.Codecs)
            {
                var files = await Files(programs[0]!);
                Assert.NotEmpty(files);
                foreach (var p in programs.Skip(1))
                {
                    var other = await Files(p!);
                    Assert.Equal(files.Keys.Order(StringComparer.Ordinal), other.Keys.Order(StringComparer.Ordinal));
                    Assert.All(files, f => Assert.True(f.Value == other[f.Key], $"program {Array.IndexOf(programs, p)}: {f.Key}"));
                }
            }
        }
        finally
        {
            foreach (var p in programs)
            {
                p!.Dispose();
            }
        }
    }

    /// <summary>Which steps are begun: none with many rows, and after one that was too large fewer and fewer of those as large.</summary>
    [Fact]
    public void TooLarge_RestsLongerAndLonger()
    {
        var rule = new SmallSteps(new StepTogether(64, 100));
        Assert.False(rule.Begin(64));
        Assert.False(rule.Begin(1000));

        // How many steps of so many rows are not begun before the next one that is.
        int Rest(long rows)
        {
            var rest = 0;
            for (; !rule.Begin(rows); rest++)
            {
            }

            return rest;
        }

        Assert.Equal(0, Rest(63));
        foreach (var rest in new[] { 1, 2, 4, 8, 16, 32, 32 })
        {
            rule.End(20, done: false);

            // A smaller one is another matter.
            Assert.True(rule.Begin(19));
            rule.End(19, done: true);
            Assert.Equal(rest, Rest(20));
        }

        // Too large with fewer rows, too, and so it stays after one with more.
        rule.End(5, done: false);
        rule.End(20, done: false);
        Assert.False(rule.Begin(5));
        Assert.True(rule.Begin(4));

        // One as large that is done, or a larger one, halves the next rest.
        Assert.Equal(31, Rest(5));
        rule.End(5, done: true);
        Assert.Equal(0, Rest(20));
        rule.End(20, done: false);
        Assert.Equal(16, Rest(5));
        foreach (var next in new[] { 16, 8, 4, 2 })
        {
            _ = next;
            rule.End(21, done: true);
            Assert.Equal(0, Rest(5));
        }

        // Then all is forgotten, also with how many rows it was too large.
        rule.End(5, done: true);
        rule.End(20, done: false);
        Assert.Equal(0, Rest(19));
        Assert.Equal(1, Rest(20));
    }

    /// <summary>About what waking the workers and their meetings cost.</summary>
    [Fact]
    public void TheTimeGrowsWithTheWorkersAndTheirMeetings()
    {
        Assert.Equal((64, 200.0, 10_000.0), (StepTogether.For(8, 0).Rows, StepTogether.For(8, 0).Microseconds, StepTogether.For(8, 0).Longest));
        Assert.Equal(2 * (25 + 20), StepTogether.For(2, 10).Microseconds);

        var clock = new TogetherClock(new StepTogether(64, 1));
        clock.Start(long.MaxValue);
        Assert.True(SpinWait.SpinUntil(() => clock.IsUp, TimeSpan.FromSeconds(20)));
        clock = new TogetherClock(Always);
        clock.Start(long.MaxValue);
        Assert.False(clock.IsUp);
    }

    /// <summary>What a trampoline takes is not counted, and it hears when to stop.</summary>
    [Fact]
    public void TheClockStandsStill_InAMeeting()
    {
        var clock = new TogetherClock(new StepTogether(64, 20_000));
        var meeting = new SlowMeeting();
        clock.Start(latest: 42);
        Assert.True(clock.MeetHere(meeting));
        Assert.False(clock.IsUp);
        Assert.Equal(42, meeting.Latest);
    }

    private sealed class SlowMeeting : Core.Circuit.Operators.IMeetingOperator
    {
        public long Latest { get; private set; }

        public int Exchanges => 1;

        public void Step() => throw new NotSupportedException();

        public void Send() => throw new NotSupportedException();

        public void Meet() => throw new NotSupportedException();

        public void HasMet() => throw new NotSupportedException();

        public void Receive() => throw new NotSupportedException();

        public bool MeetHere(long latest)
        {
            Latest = latest;
            Thread.Sleep(50);
            return true;
        }
    }

    /// <summary>The rows pushed since the last step, however they are merged.</summary>
    [Fact]
    public void PendingRows_AreThoseOfEveryPush()
    {
        InputHandle<ZSet<int, Core.Algebra.Z64>>? one = null;
        InputHandle<ZSet<int, Core.Algebra.Z64>>? many = null;
        var circuit = RootCircuit.Build(b =>
        {
            var zero = ZSet<int, Core.Algebra.Z64>.Empty;
            (one, _) = b.Input(zero, (x, y) => x + y);
            (many, _) = b.Input(zero, (x, y) => x + y, all => all.Aggregate((x, y) => x + y), "many");
        });
        Assert.Equal(0, circuit.PendingRows);
        var two = ZSet.FromEntries([(1, new Core.Algebra.Z64(1)), (2, new Core.Algebra.Z64(1))]);
        one!.Push(two);
        one.Push(two);
        many!.Push(two);
        Assert.Equal(6, circuit.PendingRows);
        circuit.Step();
        Assert.Equal(0, circuit.PendingRows);
        many.Push(two);
        many.Discard();
        Assert.Equal(0, circuit.PendingRows);
    }
}

/// <summary>Which thread is at a step; the hooks and settings that tell are the process's.</summary>
[Collection(nameof(FailStopTests))]
public class SmallStepThreadsTests
{
    private static ParallelCompiledProgram Compile(string view)
    {
        Assert.True(SqlProgram.TryCompileParallel(
            ["CREATE TABLE t (k INT NOT NULL, v INT NOT NULL)", "CREATE TABLE u (k INT NOT NULL, w INT NOT NULL)", "CREATE VIEW v AS " + view],
            new HashSet<string>(["v"], StringComparer.Ordinal), 4, out var p, ArrowSqlSnapshotCodecs.Instance));
        p!.Table("t").Insert(1, 1);
        p.Table("u").Insert(1, 1);
        p.Step();
        return p;
    }

    private const string Joined = "SELECT t.v, SUM(u.w) AS s FROM t JOIN u ON t.k = u.k GROUP BY t.v";

    // The threads that stepped an operator of p in a step that adds rows.
    private static HashSet<int> Threads(ParallelCompiledProgram p, int rows = 1)
    {
        var circuits = p.Circuit.Replicas.ToHashSet();
        var threads = new ConcurrentDictionary<int, bool>();
        var outer = RootCircuit.AfterOperatorStep;
        RootCircuit.AfterOperatorStep = (c, _) =>
        {
            if (circuits.Contains(c))
            {
                threads[Environment.CurrentManagedThreadId] = true;
            }
        };
        try
        {
            for (var i = 0; i < rows; i++)
            {
                p.Table("t").Insert(2 + i, 1);
            }

            p.Step();
        }
        finally
        {
            RootCircuit.AfterOperatorStep = outer;
        }

        return [.. threads.Keys];
    }

    /// <summary>One thread, this one, unless it may not: then all others.</summary>
    [Fact]
    public void WhoRunsAStep()
    {
        HashSet<int> me = [Environment.CurrentManagedThreadId];

        void Workers(ParallelCompiledProgram p, int rows = 1)
        {
            var before = p.Circuit.StepsHere;
            var threads = Threads(p, rows);
            Assert.Equal(4, threads.Count);
            Assert.DoesNotContain(me.Single(), threads);
            Assert.Equal(before, p.Circuit.StepsHere);
        }

        // As it comes: a step of one row is begun here, and done if the machine is not too busy.
        using var low = MemoryPressure.Use(PressureLevel.Low);
        using var p = Compile(Joined);
        Assert.Equal((0, 0), p.Circuit.StepsHere);
        Assert.Contains(me.Single(), Threads(p));
        Assert.Equal(1, p.Circuit.StepsHere.Done + p.Circuit.StepsHere.Begun);

        var (done, begun) = p.Circuit.StepsHere;
        p.Circuit.Together = SmallStepsTests.Always;
        Assert.Equal(me, Threads(p));
        Assert.Equal((done + 1, begun), p.Circuit.StepsHere);

        // Many rows.
        p.Circuit.Together = SmallStepsTests.Always with { Rows = 8 };
        Assert.Equal(me, Threads(p, 7));
        Workers(p, 8);

        // An operator that is stuck is found only at a worker.
        using (new HangHarness())
        {
            HangWatch.StallTimeoutOverride = TimeSpan.FromMinutes(10);
            Workers(p);
            HangWatch.StallTimeoutOverride = null;
            Assert.Equal(me, Threads(p));
        }

        // Each worker's time is measured.
        StepProfiler.Configure(4);
        StepProfiler.Enabled = true;
        try
        {
            Workers(p);
        }
        finally
        {
            StepProfiler.Enabled = false;
        }

        p.Circuit.ProfileOperators = true;
        Workers(p);
        p.Circuit.ProfileOperators = false;
        Assert.Equal(me, Threads(p));

        // Memory is short.
        using (MemoryPressure.Use(PressureLevel.Moderate))
        {
            Workers(p);
        }

        Assert.Equal(me, Threads(p));

        // An operator meets the other replicas unsaid.
        using var q = Compile("SELECT k, RANK() OVER (ORDER BY v, k) AS r FROM t");
        q.Circuit.Together = SmallStepsTests.Always;
        Workers(q);

        // One that is found to be too large: this thread, and then the workers.
        var asked = 0;
        p.Circuit.Together = SmallStepsTests.Until(() => ++asked == 6);
        var before = p.Circuit.StepsHere;
        var all = Threads(p);
        Assert.Equal(5, all.Count);
        Assert.Contains(me.Single(), all);
        Assert.Equal((before.Done, before.Begun + 1), p.Circuit.StepsHere);
    }

    /// <summary>A row that fails its step does so in the same way, whoever runs it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AStepThatFails(int way)
    {
        using var p = Compile("SELECT t.k, 10 / SUM(u.w) AS q FROM t JOIN u ON t.k = u.k GROUP BY t.k");
        var asked = 0;
        p.Circuit.Together = way switch { 0 => null, 1 => SmallStepsTests.Always, _ => SmallStepsTests.Until(() => ++asked == 2) };
        p.Table("t").Insert(7, 1);
        p.Table("u").Insert(7, 0);
        var e = Assert.Throws<DivideByZeroException>(p.Step);
        Assert.Same(e, Assert.Single(Assert.IsType<AggregateException>(p.Circuit.Fault).InnerExceptions));
        Assert.Throws<DbspPoisonedException>(p.Step);
    }

    /// <summary>A trampoline goes on for long on the thread that steps for all workers, and then leaves its ticks to them.</summary>
    [Fact]
    public void ALongTrampoline_IsForTheWorkers()
    {
        static (long Together, (long Done, long Begun) Here) Run(double longest)
        {
            using var p = TrampolineTogetherProgram();
            var trampoline = Assert.Single(p.Circuit.Replicas[0].Operators.OfType<TrampolineOp>());
            p.Circuit.Together = SmallStepsTests.Always with { Longest = longest };
            var before = trampoline.Driver.TicksTogether;
            p.Table("t").Insert(5, 2000);
            p.Step();
            Assert.Equal(1, p.Outputs["v"].CurrentView.Count);
            return (trampoline.Driver.TicksTogether - before, p.Circuit.StepsHere);
        }

        var (ticks, here) = Run(double.PositiveInfinity);
        Assert.True(ticks >= 2000, $"{ticks}");
        Assert.Equal((1, 0), here);

        // They all feed what is new, and whichever worker decides runs the ticks for all.
        (var after, here) = Run(0);
        Assert.Equal(ticks, after);
        Assert.Equal((0, 1), here);
    }

    private static ParallelCompiledProgram TrampolineTogetherProgram()
    {
        Assert.True(SqlProgram.TryCompileParallel(
            [
                "CREATE TABLE e (src INT NOT NULL, dst INT NOT NULL)", "CREATE TABLE t (id INT NOT NULL, n INT NOT NULL)",
                "CREATE VIEW v AS WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (SELECT 1, n, id FROM t " +
                "BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src) SELECT * FROM w",
            ],
            new HashSet<string>(["v"], StringComparer.Ordinal), 4, out var p, ArrowSqlSnapshotCodecs.Instance,
            new CompileOptions { RecursionLimit = 10_000, TrampolineTogether = new TrampolineTogether(int.MaxValue) { Enough = () => false } }));
        for (var i = 0; i < 6; i++)
        {
            p!.Table("e").Insert(i, (i + 1) % 6);
        }

        p!.Step();
        return p;
    }
}
