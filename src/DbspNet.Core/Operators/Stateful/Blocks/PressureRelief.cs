// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Core.Operators.Stateful.Blocks;

/// <summary>
/// High pressure's push (docs/design-bounded-memory.md §5.28), Feldera's <c>memory_pressure_epoch</c>:
/// one per root circuit, listing (weakly) the state traces that took a managed level while it stepped.
/// At each operator boundary the circuit calls <see cref="AtBoundary"/> on its own thread. If the level is
/// High or above and the epoch is newer than the one it last pushed in, every listed trace freezes its
/// managed levels (and so spills them). Traces belong to their worker's thread, so only the stepping
/// circuit may freeze them. A spilling delta's private trace is never listed.
/// </summary>
internal sealed class PressureRelief
{
    [ThreadStatic]
    private static PressureRelief? _current;

    private readonly List<WeakReference<BlockedIndexedTrace>> _traces = [];
    private int _pruneAt = 64;
    private int _seenEpoch = MemoryPressure.Epoch;

    /// <summary>Pushes done, and managed entries they froze, since start (diagnostics).</summary>
    internal static long Pushes, PushedEntries;

    /// <summary>The circuit stepping on this thread (null outside a step).</summary>
    internal static PressureRelief? Current
    {
        get => _current;
        set => _current = value;
    }

    /// <summary>Traces listed now (tests).</summary>
    internal int Listed => _traces.Count;

    /// <summary>List <paramref name="trace"/> in the stepping circuit's relief; nothing outside a step.</summary>
    internal static void Register(BlockedIndexedTrace trace)
    {
        if (_current is not { } relief)
        {
            return;
        }

        trace.PressureRegistered = true;
        relief._traces.Add(new WeakReference<BlockedIndexedTrace>(trace));
        if (relief._traces.Count >= relief._pruneAt)
        {
            relief._traces.RemoveAll(static w => !w.TryGetTarget(out _));
            relief._pruneAt = Math.Max(64, relief._traces.Count * 2);
        }
    }

    /// <summary>At an operator boundary, on the circuit's own thread: push if a new High epoch began.</summary>
    internal void AtBoundary()
    {
        if (MemoryPressure.Current < PressureLevel.High)
        {
            return;
        }

        var epoch = MemoryPressure.Epoch;
        if (epoch == _seenEpoch)
        {
            return;
        }

        _seenEpoch = epoch;
        Push();
    }

    // While a worker waits, its circuits' traces are for whoever takes them first: the worker, to freeze them, or another
    // thread, to step the circuits (Circuit.RootCircuit.StepTogether). 1: taken.
    private int _taken;

    /// <summary>
    /// Take a waiting worker's circuits, on another thread, until the loan is disposed. A freeze the worker is in ends
    /// first. That may be a long one, or one that never ends (a spill that is stuck): the hang watch has to find that
    /// worker then and not this one, so this one says that it moves, and throws when the step is aborted.
    /// </summary>
    internal Loan Borrow(CancellationToken abort)
    {
        if (Interlocked.CompareExchange(ref _taken, 1, 0) != 0)
        {
            var progress = Circuit.WorkerProgress.Current;
            var spin = default(SpinWait);
            do
            {
                abort.ThrowIfCancellationRequested();
                progress?.Moved();
                spin.SpinOnce();
            }
            while (Interlocked.CompareExchange(ref _taken, 1, 0) != 0);
        }

        return new Loan(this);
    }

    /// <summary>A waiting worker's circuits in another thread's hands. The default one is of nothing.</summary>
    internal readonly ref struct Loan(PressureRelief? relief)
    {
        public void Dispose() => relief?.GiveBack();
    }

    private void GiveBack() => Volatile.Write(ref _taken, 0);

    /// <summary><see cref="AtBoundary"/> of a worker that waits, unless another thread steps for it just now.</summary>
    internal void WhileWaiting()
    {
        if (Interlocked.CompareExchange(ref _taken, 1, 0) != 0)
        {
            return;
        }

        try
        {
            AtBoundary();
        }
        finally
        {
            GiveBack();
        }
    }

    /// <summary>How often a worker waiting at a barrier looks at the pressure (ms). Tests lower it.</summary>
    internal static volatile int WaitSliceMs = 100;

    /// <summary>
    /// <see cref="Barrier.SignalAndWait(CancellationToken)"/>, but a worker that waits longer than
    /// <see cref="WaitSliceMs"/> runs <paramref name="relief"/>'s boundary check between slices: a worker
    /// parked behind a skewed peer is otherwise the one circuit that never reaches an operator boundary
    /// while the pressure lasts (xt82, §5.28). Its own thread, and none of its operators is running, so it
    /// may freeze its traces. A timed-out <c>SignalAndWait</c> withdraws its signal, so the retry is the
    /// same rendezvous.
    /// </summary>
    /// <remarks>
    /// With a parallel worker's <paramref name="progress"/>, the relief runs as work, not as waiting
    /// (docs/design-robustness.md, Phase 3, "Hang detection"): a spill that blocks is a stall the hang
    /// watch can see. A worker it abandoned meanwhile throws <see cref="OperationCanceledException"/>
    /// rather than wait again.
    /// </remarks>
    internal static void WaitRelieving(
        Barrier barrier, PressureRelief? relief, CancellationToken abort, Circuit.WorkerProgress? progress = null)
    {
        if (relief is null || !MemoryPressure.Monitoring && MemoryPressure.Current < PressureLevel.High)
        {
            barrier.SignalAndWait(abort);
            return;
        }

        while (!barrier.SignalAndWait(WaitSliceMs, abort))
        {
            WaitChecks++;
            if (progress is null)
            {
                relief.WhileWaiting();
            }
            else if (!progress.Relieve(relief, barrier))
            {
                throw new OperationCanceledException("this worker was abandoned by the hang watch");
            }
        }
    }

    /// <summary>Barrier wait slices that checked the pressure (diagnostics).</summary>
    internal static long WaitChecks;

    /// <summary>Freeze every listed trace's managed levels, and empty the list.</summary>
    internal void Push()
    {
        long entries = 0;
        foreach (var w in _traces)
        {
            if (w.TryGetTarget(out var trace))
            {
                trace.PressureRegistered = false;
                if (trace.ManagedEntries > 0)
                {
                    entries += trace.ManagedEntries;
                    trace.Freeze();
                }
            }
        }

        _traces.Clear();
        _pruneAt = 64;
        Interlocked.Increment(ref Pushes);
        Interlocked.Add(ref PushedEntries, entries);
    }
}
