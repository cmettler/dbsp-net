// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Circuit;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Tests.EndToEnd;

namespace DbspNet.Tests.Connectors;

/// <summary>
/// The workers of a trampoline while one of them works, for itself or for all (docs/design-trampoline.md, Small ticks on one
/// thread): those that wait free their memory under pressure, the hang watch finds the one that is stuck and no other, a step
/// that has failed ends, and a profile tells waiting from work.
/// </summary>
[Collection(nameof(FailStopTests))]
public class TrampolineWaitingTests
{
    private static ParallelCompiledProgram Compile(string branch, int workers, CompileOptions options)
    {
        Assert.True(SqlProgram.TryCompileParallel(
            [
                "CREATE TABLE e (src INT NOT NULL, dst INT NOT NULL)",
                "CREATE TABLE t (id INT NOT NULL, n INT NOT NULL)",
                $"CREATE VIEW v AS WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (SELECT 1, n, id FROM t BRANCH 1: {branch}) SELECT * FROM w",
            ],
            new HashSet<string>(["v"], StringComparer.Ordinal), workers, out var p, ArrowSqlSnapshotCodecs.Instance, options));
        p!.Circuit.Together = null; // it is the workers' own threads that wait here
        return p;
    }

    // Past a join, so that rows go from worker to worker.
    private const string Joined = "SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src";

    // Rows that stay where they are: in a circuit, and without one.
    private const string Alone = "SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.at FROM w, UNNEST(ARRAY[1]) AS u(z)";
    private const string Runs = "SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.at FROM w";

    private static readonly TrampolineTogether Always = new(int.MaxValue) { Enough = () => false };

    private static void Load(ParallelCompiledProgram p, int from, int rows, int n = 3)
    {
        for (var i = from; i < from + rows; i++)
        {
            p.Table("t").Insert(i, n);
            p.Table("e").Insert(i, (i * 7) % 300);
        }
    }

    private static TrampolineOp Trampoline(RootCircuit c) => Assert.Single(c.Operators.OfType<TrampolineOp>());

    private static int Me() => int.Parse(Thread.CurrentThread.Name!["DbspWorker-".Length..], System.Globalization.CultureInfo.InvariantCulture);

    private static long Managed(RootCircuit c) =>
        Trampoline(c).Circuit.Operators.OfType<BlockedJoinOp>().Sum(j => j.LeftTrace.ManagedEntries + j.RightTrace.ManagedEntries);

    /// <summary>The pressure rises while one worker's operator takes long: all others free what they hold, except the one
    /// whose thread that is.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePressureRises_InALongOperator(bool together)
    {
        using var mode = TraceBlocksMode.Use(join: true, freezeEntries: 1 << 24);
        using var spill = SpillSettings.UseStepSpill(null);
        var pressure = new MemoryPressure.Pin();
        using var low = MemoryPressure.Use(pressure, PressureLevel.Low);
        using var p = Compile(Joined, 3, new CompileOptions { TrampolineTogether = together ? Always : null });
        Load(p, 0, 300);
        p.Step();
        var circuits = p.Circuit.Replicas.ToArray();
        var joins = 0;
        long[]? before = null;
        var freed = false;
        StepFaults.Hook = (c, op, at) =>
        {
            // In the third tick of the step they all hold something new.
            if (at != StepFaultPoint.BeforeOperator || !ReferenceEquals(c, Trampoline(circuits[0]).Circuit) || c.Operators[op] is not BlockedJoinOp || ++joins != 3)
            {
                return;
            }

            var others = circuits.Where((_, w) => w != 0 && w != Me()).ToArray();
            before = [.. others.Select(Managed)];
            pressure.Move(PressureLevel.High);
            freed = SpinWait.SpinUntil(() => others.All(o => Managed(o) == 0), TimeSpan.FromSeconds(20));
        };
        try
        {
            Load(p, 300, 90);
            p.Step();
        }
        finally
        {
            StepFaults.Hook = null;
        }

        Assert.Equal(together, Trampoline(circuits[0]).Driver.TicksTogether > 0);
        Assert.NotNull(before);
        Assert.NotEmpty(before);
        Assert.All(before, b => Assert.True(b > 0));
        Assert.True(freed);
    }

    public static TheoryData<string> Programs => TrampolineTogetherTests.Programs;

    /// <summary>It rises and falls all the time, and whoever waits looks at it all the time: a worker's memory is freed between the
    /// steps that another thread makes for it, never during one.</summary>
    [Theory]
    [MemberData(nameof(Programs))]
    public void ThePressureComesAndGoes_AndChangesNothing(string name)
    {
        using var mode = TraceBlocksMode.Use(join: true, freezeEntries: 1 << 24);
        var pressure = new MemoryPressure.Pin();
        using var low = MemoryPressure.Use(pressure, PressureLevel.Low);
        var asked = 0;
        using var p = TrampolineTogetherTests.Compile(
            name, 3, TrampolineTogetherTests.With(TrampolineTogetherTests.Until(() => Interlocked.Increment(ref asked) % 50 == 0)));
        using var q = TrampolineTogetherTests.Compile(name, 2, TrampolineTogetherTests.With(null));
        var pushes = PressureRelief.Pushes;
        var there = new HashSet<(string Table, int A, int B)>();
        var r = new Random(1);
        PressureRelief.WaitSliceMs = 0;
        using var over = new CancellationTokenSource();
        var weather = new Thread(() =>
        {
            while (!over.IsCancellationRequested)
            {
                pressure.Move(PressureLevel.High);
                Thread.SpinWait(200);
                pressure.Move(PressureLevel.Low);
                Thread.SpinWait(200);
            }
        });
        weather.Start();
        try
        {
            for (var step = 0; step < 150; step++)
            {
                var changes = Enumerable.Range(0, r.Next(1, 5))
                    .Select(_ => (Table: r.Next(2) == 0 ? "e" : "t", A: r.Next(12), B: r.Next(6)))
                    .Distinct()
                    .Select(c => (c.Table, new[] { c.A, c.B }, there.Add(c) || !there.Remove(c)))
                    .ToArray();
                TrampolineTogetherTests.Push(p, changes);
                TrampolineTogetherTests.Push(q, changes);
                p.Step();
                q.Step();
                Assert.Equal(TrampolineTogetherTests.View(q), TrampolineTogetherTests.View(p));
            }
        }
        finally
        {
            PressureRelief.WaitSliceMs = 100;
            over.Cancel();
            weather.Join();
        }

        Assert.True(PressureRelief.Pushes - pushes > 100, $"{PressureRelief.Pushes - pushes}");
    }

    private sealed class StuckSpiller : IRunSpiller, IDisposable
    {
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _release = new();

        /// <summary>The worker whose next freeze gets stuck.</summary>
        public volatile int Worker = -1;

        public long StreamAtBytes => long.MaxValue;

        public void AfterCompact(BlockedIndexedTrace trace)
        {
            if (Worker >= 0 && Me() == Worker)
            {
                _entered.Set();
                _release.Wait();
            }
        }

        public IRunSink? BeginRun(BlockedIndexedTrace trace) => null;

        public void WaitEntered() => Assert.True(_entered.Wait(TimeSpan.FromMinutes(2)), "no freeze");

        public void Release() => _release.Set();

        public void Dispose() => _release.Set();
    }

    /// <summary>A waiting worker frees memory, and that gets stuck. The worker that arrives then and wants to step for both waits
    /// for it; the hang watch gives up the one that is stuck, and only that one.</summary>
    [Fact]
    public async Task AStuckSpill_CostsTheWorkerItIs()
    {
        var abandonedBefore = ParallelCircuit.AbandonedWorkers;
        using var harness = new HangHarness();
        using var mode = TraceBlocksMode.Use(join: true, freezeEntries: 1 << 20);
        using var step = SpillSettings.UseStepSpill(null);
        var pressure = new MemoryPressure.Pin();
        using var low = MemoryPressure.Use(pressure, PressureLevel.Low);
        using var stuck = new StuckSpiller();
        using var late = new HangHarness.Block();
        var spiller = BlockAccess.Spiller;
        BlockAccess.Spiller = stuck;
        var p = Compile(Joined, 2, new CompileOptions { TrampolineTogether = Always });
        Task? running = null;
        try
        {
            Load(p, 0, 300);
            p.Step();
            var ops = p.Circuit.Replicas[0].Operators.ToList();
            late.Arm(p.Circuit.Replicas[1].TickCount, ops.FindIndex(o => o is TrampolineOp), worker: 1, StepFaultPoint.BeforeOperator, ops.Count);
            HangWatch.StallTimeoutOverride = TimeSpan.FromSeconds(30);
            Load(p, 300, 10);
            running = Task.Run(p.Step);
            late.WaitEntered();
            stuck.Worker = 0;
            pressure.Move(PressureLevel.High);
            stuck.WaitEntered();
            late.Release();

            // A stall timeout passes whenever worker 1 has said that it moves.
            var progress = p.Circuit.Replicas[1].Progress;
            var (now, seen) = (0L, progress.Version);
            HangWatch.Now = () =>
            {
                if (progress.Version != seen)
                {
                    seen = progress.Version;
                    now += 31 * System.Diagnostics.Stopwatch.Frequency;
                }

                return now;
            };
            var e = await Assert.ThrowsAnyAsync<Exception>(() => HangHarness.Bounded(running));
            var hang = Assert.IsType<DbspHangException>(e is AggregateException all ? all.InnerExceptions[0] : e);
            Assert.Equal([0], hang.Abandoned);
            stuck.Release();
            HangHarness.WaitUntil(() => ParallelCircuit.AbandonedWorkers == abandonedBefore, "the abandoned worker to exit");
        }
        finally
        {
            stuck.Release();
            late.Release();
            BlockAccess.Spiller = spiller;
            if (running is not null)
            {
                await HangHarness.Bounded(Task.WhenAny(running));
            }

            p.Dispose();
        }
    }

    /// <summary>However many ticks a worker runs without meeting the others, or rounds without a tick, the hang watch sees it move.</summary>
    [Theory]
    [InlineData(Alone, 1000)]
    [InlineData(Runs, 1000 / 64)]
    [InlineData(Joined, 1000)]
    public void ManyTicks_AreManySignsOfLife(string branch, int least)
    {
        using var p = Compile(branch, 2, new CompileOptions { TrampolineTogether = Always });
        p.Table("e").Insert(1, 1);
        p.Step();
        var circuits = p.Circuit.Replicas.ToArray();
        var at = circuits[0].Operators.ToList().FindIndex(o => o is TrampolineOp or ITrampolineGives<Core.Collections.StructuralRow>);
        Assert.True(at >= 0);
        var began = new int[2];
        var moves = new int[2];
        var outer = RootCircuit.AfterOperatorStep;
        StepFaults.Hook = (c, op, point) =>
        {
            if (point == StepFaultPoint.BeforeOperator && op == at && circuits.Contains(c))
            {
                began[c.Progress.Worker] = c.Progress.Version;
            }
        };
        RootCircuit.AfterOperatorStep = (c, op) =>
        {
            if (op == at && circuits.Contains(c))
            {
                moves[c.Progress.Worker] = (c.Progress.Version - began[c.Progress.Worker]) / 2;
            }
        };
        try
        {
            p.Table("t").Insert(1, 1000);
            p.Step();
        }
        finally
        {
            StepFaults.Hook = null;
            RootCircuit.AfterOperatorStep = outer;
        }

        // The other worker has nothing to do, or waits.
        Assert.True(moves.Max() >= least, $"{moves[0]} and {moves[1]}");
        Assert.Equal(1, p.Outputs["v"].CurrentView.Sum(r => r.Value.Value));
    }

    /// <summary>A worker that meets nobody stops when another one has failed.</summary>
    [Theory]
    [InlineData(Alone, 5_000_000)]
    [InlineData(Runs, 2_000_000_000)]
    public void AnotherWorkerFails_InTheMiddleOfManyRounds(string branch, int rounds)
    {
        using var p = Compile(branch, 2, new CompileOptions { RecursionLimit = int.MaxValue });
        p.Step();
        var circuits = p.Circuit.Replicas.ToArray();
        var at = circuits[0].Operators.ToList().FindIndex(o => o is TrampolineOp or ITrampolineGives<Core.Collections.StructuralRow>);
        for (var i = 0; i < 8; i++)
        {
            p.Table("t").Insert(i, rounds);
        }

        StepFaults.Hook = (c, op, point) =>
        {
            if (point == StepFaultPoint.BeforeOperator && op == at && ReferenceEquals(c, circuits[1]))
            {
                HangHarness.WaitUntil(() => circuits[0].Progress.OperatorIndex == at, "worker 0 to get there");
                var seen = circuits[0].Progress.Version;
                HangHarness.WaitUntil(() => circuits[0].Progress.Version - seen > 100, "worker 0 to run");
                throw new FormatException("worker 1 fails");
            }
        };
        try
        {
            var e = Assert.ThrowsAny<Exception>(p.Step);
            Assert.IsType<FormatException>(e is AggregateException all ? all.InnerExceptions[0] : e);
        }
        finally
        {
            StepFaults.Hook = null;
        }

        Assert.IsAssignableFrom<OperationCanceledException>(circuits[0].Fault);
    }

    /// <summary>While operators are timed every worker is at its own part, and what it waits for the others is no work.</summary>
    [Fact]
    public void Profiled_WaitingIsNoWork()
    {
        using var p = Compile(Joined, 2, new CompileOptions { TrampolineTogether = Always });
        Load(p, 0, 50);
        p.Step();
        p.Circuit.ProfileOperators = true;
        var circuits = p.Circuit.Replicas.ToArray();
        var at = circuits[0].Operators.ToList().FindIndex(o => o is TrampolineOp);
        var driver = Trampoline(circuits[0]).Driver;
        var before = driver.TicksTogether;
        Assert.True(before > 0);
        StepFaults.Hook = (c, op, point) =>
        {
            if (point == StepFaultPoint.BeforeOperator && op == at && ReferenceEquals(c, circuits[1]))
            {
                Thread.Sleep(200);
            }
        };
        try
        {
            Load(p, 50, 1);
            p.Step();
        }
        finally
        {
            StepFaults.Hook = null;
        }

        Assert.Equal(before, driver.TicksTogether);
        Assert.InRange(circuits[0].CollectOperatorProfile()[at].WaitMs, 100, double.MaxValue);
        p.Circuit.ProfileOperators = false;
        Load(p, 51, 1);
        p.Step();
        Assert.True(driver.TicksTogether > before);
    }
}
