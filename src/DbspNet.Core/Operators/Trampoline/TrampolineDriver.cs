// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Diagnostics;
using DbspNet.Core.Circuit;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>When one thread runs a tick of a trampoline for all workers, which wait at a meeting then.</summary>
/// <param name="Rows">
/// With so many rows to feed at other workers than the one that has most, every worker runs its part from the start: one
/// thread would hardly be done with them before the workers have met.
/// </param>
/// <param name="Microseconds"><inheritdoc cref="Together" path="/param[@name='Microseconds']"/></param>
internal sealed record TrampolineTogether(int Rows = 256, double Microseconds = 100) : Together(Microseconds);

/// <summary>What every worker has to do next, and after it ask again.</summary>
internal enum TrampolineWork
{
    /// <summary>Nothing: the step has ended.</summary>
    Done,

    /// <summary>Feed its part of the imports' change.</summary>
    Import,

    /// <summary>Run its part of a tick.</summary>
    Tick,

    /// <summary>Go on with its part of a tick that has begun.</summary>
    RestOfTick,
}

/// <param name="Work">What to do.</param>
/// <param name="Feed">Of the imports' change, which part.</param>
/// <param name="Stage">Of the rows in flight, which.</param>
internal readonly record struct TrampolineTurn(TrampolineWork Work, TrampolineFeed Feed = TrampolineFeed.All, long Stage = 0);

/// <summary>
/// The control of a trampoline, one for all its replicas: which tick is next, and who runs it. It is one sequential
/// program (<see cref="Control"/>). The worker that arrives last at a meeting runs it, since all others wait for that one
/// anyway, and on it goes through every tick small enough for one thread. It stops where all have to work, and says what.
/// </summary>
/// <remarks>
/// The meeting is the end of a tick too: none starts before every worker has read what the last one's exchanges sent it
/// (<see cref="LocalExchange{TBatch}"/>). A trampoline alone in its circuit, or in which no row moves between workers,
/// has a driver of its own on every worker, which meets nobody.
/// </remarks>
internal sealed class TrampolineDriver : IExchange, IHoldsNoStream
{
    private readonly TrampolineOp[] _replicas;
    private readonly RootCircuit[] _circuits;
    private readonly TrampolineOptions _options;
    private readonly Barrier? _barrier;
    private readonly BarrierWait? _wait; // _barrier, as a worker waits at it
    private readonly CancellationToken _abort;
    private readonly IEnumerator<TrampolineTurn> _control;
    private readonly TogetherClock? _clock;
    private int _arrived;
    private TrampolineTurn _turn;

    // The workers that have a turn already without meeting for it (MeetHere).
    private readonly bool[] _hasTurn;

    // From when on every worker has to run its part, if one thread steps the circuit around (GoOnHere).
    private long _latest = long.MaxValue;

    internal TrampolineDriver(int workers, TrampolineOptions options, CancellationToken abort)
    {
        _replicas = new TrampolineOp[workers];
        _circuits = new RootCircuit[workers];
        _hasTurn = new bool[workers];
        _options = options;
        _abort = abort;
        if (workers > 1)
        {
            _barrier = new Barrier(workers);
            _wait = new BarrierWait(_barrier);
        }

        _control = Control();
        _clock = options.Together is { } together ? new TogetherClock(together) : null;
    }

    public int Id { get; set; } = -1;

    public string Label => "trampoline";

    public ExchangeCensusMatrix? Census => null;

    /// <summary>The ticks that one thread ran for several workers, to the end or to where they went on.</summary>
    internal long TicksTogether { get; private set; }

    internal void Join(int worker, TrampolineOp replica)
    {
        _replicas[worker] = replica;
        _circuits[worker] = replica.Circuit;
    }

    /// <summary>What worker <paramref name="worker"/> has to do next: the same for all.</summary>
    internal TrampolineTurn Next(int worker)
    {
        if (_hasTurn[worker])
        {
            _hasTurn[worker] = false;
            return _turn;
        }

        if (_wait is null)
        {
            return Decide();
        }

        StepFaults.InExchange();
        if (Interlocked.Increment(ref _arrived) == _replicas.Length)
        {
            _arrived = 0;
            _turn = Decide();
        }

        var start = StepProfiler.Active ? Stopwatch.GetTimestamp() : 0;
        var progress = WorkerProgress.Current;
        progress?.EnterWait(WorkerState.AtExchange, _wait);
        try
        {
            PressureRelief.WaitRelieving(_wait, PressureRelief.Current, _abort, progress);
        }
        finally
        {
            progress?.ExitWait();
        }

        if (start != 0)
        {
            StepProfiler.RecordWait(worker, Stopwatch.GetTimestamp() - start);
        }

        return _turn;
    }

    /// <summary>All workers are here, on this thread, which steps the circuit around for them: go on until the step has
    /// ended, or false: until all have to work, or until <paramref name="latest"/>. They take that turn when they next ask,
    /// and meet from then on.</summary>
    internal bool GoOnHere(long latest)
    {
        _latest = latest;
        try
        {
            _turn = Decide();
        }
        finally
        {
            _latest = long.MaxValue;
        }

        if (_turn.Work == TrampolineWork.Done)
        {
            return true;
        }

        Array.Fill(_hasTurn, true);
        return false;
    }

    private TrampolineTurn Decide()
    {
        try
        {
            // It has no end: a program that has ended is one that failed.
            return _control.MoveNext()
                ? _control.Current
                : throw new InvalidOperationException("The trampoline's control has failed in an earlier step.");
        }
        catch
        {
            foreach (var replica in _replicas)
            {
                replica.Forget();
            }

            throw;
        }
    }

    // Step after step. Every tick is fed the least stage in flight at any worker. With stages that is the first round not
    // run yet, whose change is complete then. Without, any order will do, and the least stage is the deepest; a step
    // has two phases there, first what takes rows away, then what adds some, so that a row taken back cannot keep itself
    // alive by a loop that only the new input closes.
    private IEnumerator<TrampolineTurn> Control()
    {
        TrampolineFeed[] phases = _replicas[0].Staged ? [TrampolineFeed.All] : [TrampolineFeed.Down, TrampolineFeed.Up];
        while (true)
        {
            foreach (var phase in phases)
            {
                if (ForAll(TrampolineWork.Import, 0))
                {
                    yield return new(TrampolineWork.Import, phase);
                }
                else
                {
                    for (var worker = 0; worker < _replicas.Length; worker++)
                    {
                        using var _ = Borrow(worker);
                        _replicas[worker].Import(phase);
                    }
                }

                if (!HaveImported())
                {
                    continue;
                }

                for (var stage = TrampolineOp.Imports; stage != TrampolinePending.None; stage = Least())
                {
                    if (stage != TrampolineOp.Imports && RoundsBefore(stage) >= _options.MaxRounds)
                    {
                        // Unless there is nothing in flight after all.
                        foreach (var replica in _replicas)
                        {
                            replica.DropEmpty();
                        }

                        if (Least() == TrampolinePending.None)
                        {
                            break;
                        }

                        ThrowHeld();
                        throw _options.DidNotEnd();
                    }

                    if (ForAll(TrampolineWork.Tick, stage))
                    {
                        yield return new(TrampolineWork.Tick, Stage: stage);
                    }
                    else if (!TickHere(stage))
                    {
                        yield return new(TrampolineWork.RestOfTick, Stage: stage);
                    }
                }
            }

            ThrowHeld();
            yield return new(TrampolineWork.Done);
        }
    }

    // An error counts by what is left of its row after all rounds, at all workers.
    private void ThrowHeld() => HeldErrors.ThrowIfAny(_replicas.Select(r => r.Held));

    private long RoundsBefore(long stage) => _replicas[0].Staged ? stage : -stage;

    private bool HaveImported()
    {
        foreach (var replica in _replicas)
        {
            if (replica.RowsAt(TrampolineOp.Imports) > 0)
            {
                return true;
            }
        }

        return false;
    }

    private long Least()
    {
        var least = TrampolinePending.None;
        foreach (var replica in _replicas)
        {
            least = Math.Min(least, replica.Next);
        }

        return least;
    }

    // Whether that is work for all workers: there is much of it at more than one.
    private bool ForAll(TrampolineWork work, long stage)
    {
        if (_replicas.Length == 1)
        {
            return false;
        }

        if (_options.Together is not { } together || (work == TrampolineWork.Tick && !_replicas[0].CanTickTogether)
            || (_latest != long.MaxValue && Stopwatch.GetTimestamp() >= _latest))
        {
            return true;
        }

        long sum = 0;
        long most = 0;
        foreach (var replica in _replicas)
        {
            var rows = work == TrampolineWork.Import ? replica.ImportRows : replica.RowsAt(stage);
            sum += rows;
            most = Math.Max(most, rows);
        }

        return sum - most >= together.Rows;
    }

    // Run a tick for all workers; false when every one has to go on with its part.
    private bool TickHere(long stage)
    {
        // When nothing goes on between workers, nothing else says that another one has failed.
        _abort.ThrowIfCancellationRequested();
        for (var worker = 0; worker < _replicas.Length; worker++)
        {
            using var _ = Borrow(worker);
            _replicas[worker].Feed(stage);
        }

        if (_replicas.Length == 1)
        {
            _circuits[0].Step();
        }
        else
        {
            TicksTogether++;
            _clock!.Start(_latest);
            if (!RootCircuit.StepTogether(_circuits, _clock, _abort))
            {
                return false;
            }
        }

        for (var worker = 0; worker < _replicas.Length; worker++)
        {
            using var _ = Borrow(worker);
            _replicas[worker].Collect(stage);
        }

        return true;
    }

    // A worker's rows and traces, which are its own again as soon as this thread is done with them: it relieves the pressure
    // while it waits. The one replica of a driver of its own is with whoever steps it.
    private PressureRelief.Loan Borrow(int worker) => _replicas.Length == 1 ? default : _circuits[worker].Relief.Borrow(_abort);

    public void Dispose()
    {
        // A worker abandoned by the hang watch may still hold this.
        Array.Clear(_replicas);
        Array.Clear(_circuits);
        _barrier?.Dispose();
    }
}
