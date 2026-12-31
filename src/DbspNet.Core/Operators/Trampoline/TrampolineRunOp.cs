// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// Runs a row on from where it is for <paramref name="rounds"/> rounds, or until nothing of it goes on: the row in
/// flight after them, null when there is none. What else it gives on its way goes to <paramref name="gives"/>.
/// </summary>
internal delegate TRow? TrampolineBurst<TRow>(TRow row, int rounds, ITrampolineGives<TRow> gives)
    where TRow : class;

/// <summary>What a row that runs leaves behind, as often as the row is there.</summary>
internal interface ITrampolineGives<TRow>
{
    /// <summary>A row of the result <paramref name="index"/>.</summary>
    void Result(int index, TRow row);

    /// <summary>Another row in flight, beside the one that runs on, when <paramref name="rounds"/> rounds of the burst
    /// are left.</summary>
    void InFlight(TRow row, int rounds);
}

/// <summary>The program of a trampoline whose branches look at one row and nothing else.</summary>
internal interface ITrampolineRun<TRow> : IHoldsNoStream
    where TRow : class
{
    /// <summary>What becomes of a row that arrives from outside: its results, and the row in flight, if any.</summary>
    TRow? Arrive(TRow row, ITrampolineGives<TRow> gives);

    /// <summary>Rounds of a row (<see cref="TrampolineBurst{TRow}"/>).</summary>
    TRow? Burst(TRow row, int rounds, ITrampolineGives<TRow> gives);

    /// <summary>Make a faster <see cref="Burst"/>, at a cost; null when there is none.</summary>
    TrampolineBurst<TRow>? Faster();
}

/// <summary>How runs go.</summary>
/// <param name="Burst">
/// The rounds at whose multiples the rows are compared. Rows that have become equal go on as one, so runs cost at most
/// this many times what the rounds one by one would; and what a round costs beside the branch itself, building and hashing
/// a Z-set, is paid once in so many.
/// </param>
/// <param name="BurstsBeforeFaster">The bursts run before the faster way is made: about what making it costs.</param>
internal sealed record TrampolineRunOptions(int Burst = 64, int BurstsBeforeFaster = 256);

/// <summary>
/// A trampoline whose branches look at one row and nothing else (docs/design-trampoline.md, Runs): a row needs no
/// circuit to go round in, it just runs. The operator is linear and keeps nothing between steps.
/// </summary>
/// <param name="input">The rows that arrive from outside.</param>
/// <param name="outputs">The results.</param>
/// <param name="run">The program.</param>
/// <param name="options">The most rounds, and the trampoline's name.</param>
/// <param name="runs">How runs go.</param>
/// <param name="inFlightFormat">How the rows in flight are written as blocks when there are too many of them; null where
/// steps do not spill. They are not the rows of <paramref name="input"/>: those become rows in flight as they arrive.</param>
/// <param name="abort">Says that another worker has failed.</param>
internal sealed class TrampolineRunOp<TRow>(
    Stream<ZSet<TRow, Z64>> input,
    Stream<ZSet<TRow, Z64>>[] outputs,
    ITrampolineRun<TRow> run,
    TrampolineOptions options,
    TrampolineRunOptions runs,
    ITraceBlockFormat? inFlightFormat,
    CancellationToken abort) : IOperator, ITrampolineGives<TRow>
    where TRow : class
{
    private readonly ZSetBuilder<TRow, Z64>?[] _ended = new ZSetBuilder<TRow, Z64>?[outputs.Length];

    // The rows in flight, by the rounds they have behind them.
    private readonly SortedDictionary<int, ZSetBuilder<TRow, Z64>> _inFlight = [];
    private TrampolineBurst<TRow>? _burst;
    private long _bursts;

    // Of the row that runs now.
    private Z64 _weight;
    private int _expected;

    // The rounds behind a row at the end of the burst.
    private int _until;

    /// <summary>Whether it has run the faster way.</summary>
    internal bool IsFaster { get; private set; }

    public void Step()
    {
        // What a step that failed has left.
        Array.Clear(_ended);
        _inFlight.Clear();
        var rows = input.Current;
        _expected = rows.Count;
        foreach (var (row, weight) in rows)
        {
            _weight = weight;
            if (run.Arrive(row, this) is { } on)
            {
                Add(on, 0, rows.Count);
            }
        }

        // The least first: every row that can become equal to one of them is among them.
        while (_inFlight.Count > 0)
        {
            var (done, next) = _inFlight.First();
            _inFlight.Remove(done);
            if (next.Build() is { IsEmpty: false } some)
            {
                Run(some, done);
            }
        }

        for (var i = 0; i < outputs.Length; i++)
        {
            outputs[i].SetCurrent(_ended[i]?.Build() ?? ZSet<TRow, Z64>.Empty);
            _ended[i] = null;
        }
    }

    void ITrampolineGives<TRow>.Result(int index, TRow row) =>
        (_ended[index] ??= DeltaSpill.For<TRow, Z64>(outputs[index].DeltaFormat, _expected)).Add(row, _weight);

    void ITrampolineGives<TRow>.InFlight(TRow row, int rounds) => Add(row, _until - rounds, 0);

    private void Add(TRow row, int done, int expected)
    {
        if (!_inFlight.TryGetValue(done, out var rows))
        {
            _inFlight[done] = rows = DeltaSpill.For<TRow, Z64>(inFlightFormat, expected);
        }

        rows.Add(row, _weight);
    }

    // A burst of the rows that have so many rounds behind them.
    private void Run(ZSet<TRow, Z64> rows, int done)
    {
        if (done >= options.MaxRounds)
        {
            throw options.DidNotEnd();
        }

        _burst ??= run.Burst;
        if (_bursts <= runs.BurstsBeforeFaster)
        {
            _bursts += rows.Count;
            if (_bursts > runs.BurstsBeforeFaster && run.Faster() is { } faster)
            {
                _burst = faster;
                IsFaster = true;
            }
        }

        var rounds = Math.Min(runs.Burst - (done % runs.Burst), options.MaxRounds - done);
        _until = done + rounds;
        var progress = WorkerProgress.Current;
        foreach (var (row, weight) in rows)
        {
            // Nothing else in here says so, however many rounds it is.
            abort.ThrowIfCancellationRequested();
            progress?.Moved();
            _weight = weight;
            if (_burst(row, rounds, this) is { } on)
            {
                Add(on, _until, 0);
            }
        }
    }
}
