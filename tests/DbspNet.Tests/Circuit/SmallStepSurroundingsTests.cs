// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Circuit;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Tests.Connectors;

#pragma warning disable CA2201 // an out of memory is injected, as in MemoryBudgetTests

namespace DbspNet.Tests.Circuit;

/// <summary>
/// What is around a step that one thread runs for all workers (docs/design-trampoline.md, Small steps on one thread): where the
/// workers are, for whoever asks and for a failed step's report; what they free when memory gets short; and what the caller's
/// thread is to others.
/// </summary>
[Collection(nameof(FailStopTests))]
public class SmallStepSurroundingsTests
{
    private const string Joined = "SELECT t.v, SUM(u.w) AS s FROM t JOIN u ON t.k = u.k GROUP BY t.v";

    private static ParallelCompiledProgram Compile(int workers = 4, string view = Joined)
    {
        Assert.True(SqlProgram.TryCompileParallel(
            ["CREATE TABLE t (k INT NOT NULL, v INT NOT NULL)", "CREATE TABLE u (k INT NOT NULL, w INT NOT NULL)", "CREATE VIEW v AS " + view],
            new HashSet<string>(["v"], StringComparer.Ordinal), workers, out var p, ArrowSqlSnapshotCodecs.Instance));
        p!.Step(); // the first one is the workers'
        return p;
    }

    /// <summary>Every worker on its own thread; one thread; one thread to its first place, and then every worker.</summary>
    private static StepTogether? Way(int way) =>
        way switch { 0 => null, 1 => SmallStepsTests.Always, _ => SmallStepsTests.Until(() => true) };

    private static void Hooked(Action<RootCircuit, int, StepFaultPoint> hook, Action step)
    {
        StepFaults.Hook = hook;
        try
        {
            step();
        }
        finally
        {
            StepFaults.Hook = null;
        }
    }

    /// <summary>When a job or a step is over, the workers' places are the caller's to write: they are idle, and no worker
    /// that wakes up later writes its own. If two did at once, a deadlock might never be found again.</summary>
    [Fact]
    public void AfterAStep_NoWorkerWritesItsPlace()
    {
        using var p = Compile();
        p.Circuit.Together = null;
        var places = p.Circuit.Replicas.Select(r => r.Progress).ToArray();
        for (var i = 0; i < 300; i++)
        {
            if (i % 2 == 0)
            {
                p.Circuit.RunDataParallel(static (_, _) => { });
            }
            else
            {
                p.Table("t").Insert(i, 1);
                p.Step();
            }

            var versions = places.Select(w => w.Version).ToArray();
            Assert.All(p.Circuit.Progress, w => Assert.Equal((WorkerState.Idle, -1), (w.State, w.Operator)));
            Thread.SpinWait(2_000);
            Assert.Equal(versions, places.Select(w => w.Version));
            Assert.All(versions, v => Assert.Equal(0, v & 1));
        }
    }

    /// <summary>Where every worker is while one is stuck, and when the step has failed.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void WhereTheWorkersAre(int way)
    {
        using var p = Compile();
        p.Circuit.Together = Way(way);
        IReadOnlyList<WorkerPosition> places = [];
        var others = way == 0 ? WorkerState.AtExchange : WorkerState.AtTurn;
        Hooked(
            (c, op, at) =>
            {
                if (at == StepFaultPoint.BeforeOperator && op == 0 && c.Progress.Worker == 2)
                {
                    HangHarness.WaitUntil(() => p.Circuit.Progress.Count(w => w.State == others) == 3, "the others to wait");
                    places = p.Circuit.Progress;
                    throw new InvalidOperationException("injected");
                }
            },
            () =>
            {
                p.Table("t").Insert(2, 1);
                Assert.Throws<InvalidOperationException>(p.Step);
            });
        Assert.Equal([others, others, WorkerState.Running, others], places.Select(w => w.State));
        Assert.Equal([2, 2, 2, way == 0 ? 2 : 1], places.Select(w => w.Tick)); // the last one has not begun
        if (way == 1)
        {
            Assert.StartsWith("worker 1: tick 2, waiting for the one thread that runs this step for all, at operator 0 exchange", places[1].ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("worker 3: tick 1, waiting for the one thread that runs this step for all, before its first operator, for", places[3].ToString(), StringComparison.Ordinal);
        }

        Assert.All(p.Circuit.Progress, w => Assert.Equal((WorkerState.Idle, -1), (w.State, w.Operator)));
    }

    /// <summary>The ticks of a trampoline that one thread runs are work for every worker.</summary>
    [Fact]
    public void WhereTheWorkersAre_InATrampoline()
    {
        Assert.True(SqlProgram.TryCompileParallel(
            [
                "CREATE TABLE e (src INT NOT NULL, dst INT NOT NULL)", "CREATE TABLE t (id INT NOT NULL, n INT NOT NULL)",
                "CREATE VIEW v AS WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (SELECT 1, n, id FROM t " +
                "BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src) SELECT * FROM w",
            ],
            new HashSet<string>(["v"], StringComparer.Ordinal), 4, out var p, ArrowSqlSnapshotCodecs.Instance,
            new CompileOptions { TrampolineTogether = new TrampolineTogether(int.MaxValue) { Enough = () => false } }));
        using (p)
        {
            for (var i = 0; i < 6; i++)
            {
                p!.Table("e").Insert(i, (i + 1) % 6);
            }

            p!.Step();
            p.Circuit.Together = SmallStepsTests.Always;
            var trampoline = p.Circuit.Replicas[0].Operators.ToList().FindIndex(o => o is TrampolineOp);
            var seen = new List<WorkerPosition>();
            Hooked(
                (c, _, at) =>
                {
                    if (at == StepFaultPoint.BeforeOperator && c.IsInner)
                    {
                        seen.AddRange(p.Circuit.Progress);
                    }
                },
                () =>
                {
                    p.Table("t").Insert(1, 5);
                    p.Step();
                });
            Assert.Equal((1, 0), p.Circuit.StepsHere);
            Assert.Contains(seen, w => w.State == WorkerState.Running);
            Assert.All(seen.Where(w => w.State == WorkerState.Running), w => Assert.Equal(trampoline, w.Operator));
            Assert.True(seen.Chunk(4).Any(at => at.All(w => w.State == WorkerState.Running)), string.Join("\n", seen));
        }
    }

    /// <summary>The report of a step that had not enough memory says where every worker was.</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    public void TheReportOfAFailedStep(int way, int worker)
    {
        using var p = Compile();
        p.Circuit.Together = Way(way);
        var circuits = p.Circuit.Replicas.ToArray();
        var fail = way == 1 ? 0 : circuits[0].Operators.Count - 1;
        Hooked(
            (c, op, at) =>
            {
                if (at == StepFaultPoint.BeforeOperator && op == fail && c.Progress.Worker == worker)
                {
                    throw new OutOfMemoryException("injected");
                }
            },
            () =>
            {
                p.Table("t").Insert(2, 1);
                var e = Assert.Throws<DbspMemoryBudgetException>(p.Step);
                for (var w = 0; w < 4; w++)
                {
                    var line = e.Message.Split('\n').Single(l => l.StartsWith($"  worker {w}: ", StringComparison.Ordinal));
                    if (w == worker)
                    {
                        Assert.StartsWith($"  worker {w}: tick 2, out of memory in operator {fail} ", line, StringComparison.Ordinal);
                    }
                    else if (way == 1)
                    {
                        var where = w < worker ? $"tick 2, stopped by the abort in operator {fail} " : "tick 1, stopped by the abort before its first operator";
                        Assert.StartsWith($"  worker {w}: {where}", line, StringComparison.Ordinal);
                    }
                }
            });
        Assert.Equal((FaultSite.OutOfMemory, fail), (circuits[worker].FaultSite.Kind, circuits[worker].FaultSite.Operator));
    }

    private static long Managed(RootCircuit c) => c.Operators.OfType<BlockedJoinOp>().Sum(j => j.LeftTrace.ManagedEntries + j.RightTrace.ManagedEntries);

    /// <summary>What a trace takes is freed when memory gets short, whoever stepped it; and this thread is nobody's then.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void WhatAStepTakes_IsFreedUnderPressure(int way)
    {
        using var mode = TraceBlocksMode.Use(join: true, freezeEntries: 1 << 24);
        using var spill = SpillSettings.UseStepSpill(null);
        var pressure = new MemoryPressure.Pin();
        using var low = MemoryPressure.Use(pressure, PressureLevel.Low);
        using var p = Compile();
        p.Circuit.Together = Way(way);
        for (var i = 0; i < 100; i++)
        {
            p.Table("t").Insert(i, i);
            p.Table("u").Insert(i, 1);
        }

        p.Step();
        Assert.Null(PressureRelief.Current);
        var circuits = p.Circuit.Replicas.ToArray();
        Assert.All(circuits, c => Assert.True(c.Relief.Listed > 0 && Managed(c) > 0));
        pressure.Move(PressureLevel.High);
        p.Step();
        Assert.All(circuits, c => Assert.Equal(0, Managed(c)));
    }

    /// <summary>Memory gets short in the step: the worker whose turn it is frees its own at its next operator.</summary>
    [Fact]
    public void ThePressureRises_InAStepOnOneThread()
    {
        using var mode = TraceBlocksMode.Use(join: true, freezeEntries: 1 << 24);
        using var spill = SpillSettings.UseStepSpill(null);
        var pressure = new MemoryPressure.Pin();
        using var low = MemoryPressure.Use(pressure, PressureLevel.Low);
        using var p = Compile();
        p.Circuit.Together = SmallStepsTests.Always;
        for (var i = 0; i < 100; i++)
        {
            p.Table("t").Insert(i, i);
            p.Table("u").Insert(i, 1);
        }

        var circuit = p.Circuit.Replicas[0];
        var join = circuit.Operators.ToList().FindIndex(o => o is BlockedJoinOp);
        long? held = null;
        long? then = null;
        Hooked(
            (c, op, at) =>
            {
                if (at != StepFaultPoint.BeforeOperator || !ReferenceEquals(c, circuit))
                {
                    return;
                }

                if (op == join + 1)
                {
                    held = Managed(c);
                    pressure.Move(PressureLevel.High);
                }
                else if (op == join + 2)
                {
                    then = Managed(c);
                }
            },
            p.Step);
        Assert.Equal((1, 0), p.Circuit.StepsHere);
        Assert.True(held > 0);
        Assert.Equal(0, then);
    }

    private sealed class OneThread : SynchronizationContext;

    /// <summary>What a step waits for never has to come back to the caller's thread, which waits for the step.</summary>
    [Fact]
    public async Task TheCallersContext_IsNotTheSteps()
    {
        using var p = Compile();
        p.Circuit.Together = SmallStepsTests.Always;
        var outer = SynchronizationContext.Current;
        var context = new OneThread();
        var others = 0;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            Hooked((_, _, _) => others += SynchronizationContext.Current is null ? 0 : 1, p.Step);
            Assert.Same(context, SynchronizationContext.Current);
            Assert.Equal((1, 0), p.Circuit.StepsHere);
            Assert.Equal(0, others);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(outer);
        }

        // A scheduler of one thread, or of one task at a time, would not run what the step waits for: the workers' step.
        var one = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        await Task.Factory.StartNew(p.Step, default, TaskCreationOptions.None, one);
        Assert.Equal((1, 0), p.Circuit.StepsHere);
        await Task.Run(p.Step);
        Assert.Equal((2, 0), p.Circuit.StepsHere);
    }

    /// <summary>Steps that are always too large are begun here less and less.</summary>
    [Fact]
    public void StepsThatAreTooLarge_AreTheWorkers()
    {
        using var p = Compile();
        p.Circuit.Together = SmallStepsTests.Until(() => true) with { LongestRest = 32 };
        for (var i = 0; i < 40; i++)
        {
            p.Table("t").Insert(i, 1);
            p.Step();
        }

        Assert.Equal((0, 6), p.Circuit.StepsHere); // the 1st, 3rd, 6th, 11th, 20th and 37th
    }
}
