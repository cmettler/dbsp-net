// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// Runs a row on from where it is for <paramref name="rounds"/> rounds, or until nothing of it goes on: the row in
/// flight after them, null when there is none. What it gives on its way goes to <paramref name="results"/>.
/// </summary>
internal delegate TRow? TrampolineBurst<TRow>(TRow row, int rounds, ITrampolineResults<TRow> results)
    where TRow : class;

/// <summary>Where a run leaves its results.</summary>
internal interface ITrampolineResults<TRow>
{
    /// <summary>Add <paramref name="row"/> to the result <paramref name="index"/>, as often as the row that runs is there.</summary>
    void Add(int index, TRow row);
}

/// <summary>The program of a trampoline whose branches look at one row and nothing else.</summary>
internal interface ITrampolineRun<TRow> : IHoldsNoStream
    where TRow : class
{
    /// <summary>What becomes of a row that arrives from outside: its results, and the row in flight, if any.</summary>
    TRow? Arrive(TRow row, ITrampolineResults<TRow> results);

    /// <summary>Rounds of a row (<see cref="TrampolineBurst{TRow}"/>).</summary>
    TRow? Burst(TRow row, int rounds, ITrampolineResults<TRow> results);

    /// <summary>Make a faster <see cref="Burst"/>, at a cost; null when there is none.</summary>
    TrampolineBurst<TRow>? Faster();
}

/// <summary>How runs go.</summary>
/// <param name="Burst">
/// How many rounds a row runs before it is compared with the others. Rows that have become equal go on as one, so runs
/// cost at most this many times what the rounds one by one would; and what a round costs beside the branch itself,
/// building and hashing a Z-set, is paid once in so many.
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
internal sealed class TrampolineRunOp<TRow>(
    Stream<ZSet<TRow, Z64>> input,
    Stream<ZSet<TRow, Z64>>[] outputs,
    ITrampolineRun<TRow> run,
    TrampolineOptions options,
    TrampolineRunOptions runs) : IOperator, ITrampolineResults<TRow>
    where TRow : class
{
    private readonly ZSetBuilder<TRow, Z64>?[] _ended = new ZSetBuilder<TRow, Z64>?[outputs.Length];
    private TrampolineBurst<TRow>? _burst;
    private long _bursts;

    // Of the row that runs now.
    private Z64 _weight;
    private int _expected;

    /// <summary>Whether it has run the faster way.</summary>
    internal bool IsFaster { get; private set; }

    public void Step()
    {
        Array.Clear(_ended);
        ZSetBuilder<TRow, Z64>? next = null;
        var rows = input.Current;
        _expected = rows.Count;
        foreach (var (row, weight) in rows)
        {
            _weight = weight;
            if (run.Arrive(row, this) is { } on)
            {
                (next ??= InFlight(rows.Count)).Add(on, weight);
            }
        }

        for (var done = 0; next?.Build() is { IsEmpty: false } inFlight; done += runs.Burst)
        {
            next = Run(inFlight, done);
        }

        for (var i = 0; i < outputs.Length; i++)
        {
            outputs[i].SetCurrent(_ended[i]?.Build() ?? ZSet<TRow, Z64>.Empty);
            _ended[i] = null;
        }
    }

    void ITrampolineResults<TRow>.Add(int index, TRow row) =>
        (_ended[index] ??= DeltaSpill.For<TRow, Z64>(outputs[index].DeltaFormat, _expected)).Add(row, _weight);

    // A burst of the rows in flight after so many rounds; those that need more.
    private ZSetBuilder<TRow, Z64>? Run(ZSet<TRow, Z64> rows, int done)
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

        var rounds = Math.Min(runs.Burst, options.MaxRounds - done);
        ZSetBuilder<TRow, Z64>? more = null;
        foreach (var (row, weight) in rows)
        {
            _weight = weight;
            if (_burst(row, rounds, this) is { } on)
            {
                (more ??= InFlight(0)).Add(on, weight);
            }
        }

        return more;
    }

    private ZSetBuilder<TRow, Z64> InFlight(int expected) => DeltaSpill.For<TRow, Z64>(input.DeltaFormat, expected);
}
