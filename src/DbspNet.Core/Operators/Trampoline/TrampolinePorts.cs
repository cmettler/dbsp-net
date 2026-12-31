// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>How a trampoline's body uses an import, for the linear mode's two phases.</summary>
internal enum TrampolinePolarity
{
    /// <summary>More rows of the import make more rows of the body (a join, a semi-join).</summary>
    Monotone,

    /// <summary>More rows of the import make fewer rows of the body (the right side of an anti-join).</summary>
    Antitone,

    /// <summary>They may do either. The operator that reads it has the whole change at once and keeps to the phases itself
    /// (<see cref="TrampolinePhase"/>).</summary>
    Whole,
}

/// <summary>What of an import's change a tick is fed.</summary>
internal enum TrampolineFeed
{
    /// <summary>All of it (the rounds mode).</summary>
    All,

    /// <summary>What makes the body smaller (the linear mode's first phase).</summary>
    Down,

    /// <summary>What makes it larger (its second phase).</summary>
    Up,
}

/// <summary>Where a trampoline is in its step, for the operators of its inner circuit that ask.</summary>
internal sealed class TrampolinePhase
{
    /// <summary>What the imports have been fed last.</summary>
    public TrampolineFeed Now { get; internal set; }
}

/// <summary>An outer stream fed into the inner circuit.</summary>
internal interface ITrampolineImport
{
    /// <summary>The rows of the change.</summary>
    long Rows { get; }

    /// <summary>Hand the inner circuit's next tick <paramref name="part"/> of the change; how many rows it is.</summary>
    long Feed(TrampolineFeed part);
}

/// <summary>Rows that go round: read by the body, written by it.</summary>
internal interface ITrampolineVariable
{
    long Next { get; }

    long Count { get; }

    long RowsAt(long stage);

    void DropEmpty();

    void Feed(long stage);

    void Collect(long after);

    void Clear();
}

/// <summary>An inner stream summed over a step's ticks into an outer one.</summary>
internal interface ITrampolineExport
{
    long LastCount { get; }

    void Start();

    void Collect();

    void Publish();
}

/// <inheritdoc cref="ITrampolineImport"/>
internal sealed class TrampolineImport<TRow>(
    Stream<ZSet<TRow, Z64>> outer, InnerInput<TRow> inner, TrampolinePolarity polarity) : ITrampolineImport
    where TRow : notnull
{
    public long Rows => outer.Current.Count;

    public long Feed(TrampolineFeed part)
    {
        var change = outer.Current;
        if (change.IsEmpty)
        {
            return 0;
        }

        if (polarity == TrampolinePolarity.Whole && part == TrampolineFeed.Up)
        {
            // It is there already. But there is a tick to run for it.
            return change.Count;
        }

        if (part != TrampolineFeed.All && polarity != TrampolinePolarity.Whole)
        {
            change = Signed(change, positive: part == TrampolineFeed.Up == (polarity == TrampolinePolarity.Monotone));
            if (change.IsEmpty)
            {
                return 0;
            }
        }

        inner.Push(change);
        return change.Count;
    }

    // The rows of one sign; the change itself when it has only those.
    private static ZSet<TRow, Z64> Signed(ZSet<TRow, Z64> change, bool positive)
    {
        var count = 0;
        foreach (var (_, weight) in change)
        {
            if (Z64.IsPositive(weight) == positive)
            {
                count++;
            }
        }

        if (count == 0)
        {
            return ZSet<TRow, Z64>.Empty;
        }

        if (count == change.Count)
        {
            return change;
        }

        var builder = new ZSetBuilder<TRow, Z64>(count);
        foreach (var (row, weight) in change)
        {
            if (Z64.IsPositive(weight) == positive)
            {
                builder.Add(row, weight);
            }
        }

        return builder.Build();
    }
}

/// <summary>
/// A variable of a trampoline (docs/design-trampoline.md): <see cref="Stream"/> is what the inner circuit
/// reads, <see cref="Define"/> says what it writes to go round again.
/// </summary>
internal sealed class TrampolineVariable<TRow> : ITrampolineVariable
    where TRow : notnull
{
    private readonly InnerInput<TRow> _input;
    private readonly ITrampolinePending<TRow> _pending;
    private readonly bool _clone = DeltaPoolMode.Enabled;
    private InnerOutput<TRow>? _output;

    internal TrampolineVariable(InnerInput<TRow> input, Func<TRow, long>? stageOf, int tickRows)
    {
        _input = input;
        object? Format() => _output?.Format;
        _pending = stageOf is null ? new LinearPending<TRow>(tickRows, Format) : new StagedPending<TRow>(stageOf, Format);
    }

    /// <summary>The rows fed to the current tick, in the inner circuit.</summary>
    public Stream<ZSet<TRow, Z64>> Stream => _input.Stream;

    internal bool IsDefined => _output is not null;

    /// <summary>What the last tick wrote to go round.</summary>
    internal ZSet<TRow, Z64> Written => _output!.Current;

    public long Next => _pending.Next;

    public long Count => _pending.Count;

    long ITrampolineVariable.RowsAt(long stage) => _pending.RowsAt(stage);

    /// <summary>Close the loop: what the inner stream <paramref name="written"/> holds after a tick is in flight.</summary>
    public void Define(Stream<ZSet<TRow, Z64>> written)
    {
        ArgumentNullException.ThrowIfNull(written);
        if (_output is not null)
        {
            throw new InvalidOperationException("the trampoline's variable is defined already");
        }

        _output = new InnerOutput<TRow>(written);
    }

    void ITrampolineVariable.DropEmpty() => _pending.DropEmpty();

    void ITrampolineVariable.Feed(long stage)
    {
        var rows = _pending.Take(stage);
        if (!rows.IsEmpty)
        {
            _input.Push(rows);
        }
    }

    void ITrampolineVariable.Collect(long after)
    {
        var rows = _output!.Current;
        if (!rows.IsEmpty)
        {
            _pending.Add(_clone ? rows.Clone() : rows, after);
        }
    }

    void ITrampolineVariable.Clear() => _pending.Clear();
}

/// <inheritdoc cref="ITrampolineExport"/>
internal sealed class TrampolineExport<TRow>(InnerOutput<TRow> inner, Stream<ZSet<TRow, Z64>> outer) : ITrampolineExport
    where TRow : notnull
{
    private readonly bool _clone = DeltaPoolMode.Enabled;
    private ZSet<TRow, Z64>? _only;
    private ZSetBuilder<TRow, Z64>? _sum;

    public long LastCount { get; private set; }

    public void Start()
    {
        _only = null;
        _sum = null;
    }

    public void Collect()
    {
        var rows = inner.Current;
        if (rows.IsEmpty)
        {
            return;
        }

        if (_sum is null && _only is null)
        {
            _only = _clone ? rows.Clone() : rows;
            return;
        }

        if (_sum is null)
        {
            _sum = DeltaSpill.For<TRow, Z64>(outer.DeltaFormat, _only!.Count + rows.Count);
            Add(_only);
            _only = null;
        }

        Add(rows);
    }

    public void Publish()
    {
        var sum = _only ?? _sum?.Build() ?? ZSet<TRow, Z64>.Empty;
        LastCount = sum.Count;
        outer.SetCurrent(sum);
        Start();
    }

    private void Add(ZSet<TRow, Z64> rows)
    {
        foreach (var (row, weight) in rows)
        {
            _sum!.Add(row, weight);
        }
    }
}

/// <summary>
/// The inner circuit's side of a port. The outer circuit's release planner does not walk into it
/// (<see cref="IInnerCircuitPort"/>): these streams are the inner circuit's to release.
/// </summary>
internal sealed class InnerInput<TRow>(InputHandle<ZSet<TRow, Z64>> handle, Stream<ZSet<TRow, Z64>> stream) : IInnerCircuitPort
    where TRow : notnull
{
    public Stream<ZSet<TRow, Z64>> Stream { get; } = stream;

    public void Push(ZSet<TRow, Z64> rows) => handle.Push(rows);

    public void Discard() => handle.Discard();
}

/// <inheritdoc cref="InnerInput{TRow}"/>
internal sealed class InnerOutput<TRow>(Stream<ZSet<TRow, Z64>> stream) : IInnerCircuitPort
    where TRow : notnull
{
    // Read after the inner step, so the handle keeps the inner circuit from releasing the stream.
    private readonly OutputHandle<ZSet<TRow, Z64>> _handle = new(stream);

    public ZSet<TRow, Z64> Current => _handle.Current;

    public object? Format => stream.DeltaFormat;
}
