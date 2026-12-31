// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Nested;

/// <summary>What a nested operator is given for one of its traces: the codec that saves it, and the blocks that hold it once it is
/// large. Without the first the loop has no snapshot, without the second the trace stays in its dictionary.</summary>
internal readonly record struct TimedTraceStorage<TKey, TValue>(INestedKeyedCodec<TKey, TValue>? Codec, ITimedBlocks<TKey, TValue>? Blocks)
    where TKey : notnull
    where TValue : notnull;

/// <summary>The updates of earlier steps of one <see cref="TimedTrace{TKey,TValue}"/>, held in blocks.</summary>
internal interface ITimedBlocks<TKey, TValue>
    where TKey : notnull
    where TValue : notnull
{
    /// <summary>Entries held; one that a later entry cancels counts until their runs merge.</summary>
    long Entries { get; }

    /// <summary>The resident-bytes estimate of the blocks.</summary>
    MemoryEstimate Memory { get; }

    /// <summary>Append the updates of <paramref name="key"/> to <paramref name="into"/>, in no order and not added up.</summary>
    void Read(TKey key, List<TimedEntry<TValue>> into);

    /// <summary>Add <paramref name="entries"/>, in any order; equal ones are added up.</summary>
    void Write(IReadOnlyList<NestedTimedEntry<TKey, TValue>> entries);

    /// <summary>Every entry, added up.</summary>
    List<NestedTimedEntry<TKey, TValue>> All();

    /// <summary>Forget every entry.</summary>
    void Clear();

    /// <summary>Save the blocks as they are, in the format in which <paramref name="codec"/> saves entries.</summary>
    ValueTask SaveAsync(IBlockedTraceCodec codec, ISnapshotWriter writer, string fileName, CancellationToken cancellationToken);

    /// <summary>Replace the entries by a file of that format, its blocks taken over as they are.</summary>
    ValueTask LoadAsync(IBlockedTraceCodec codec, ISnapshotReader reader, string fileName, CancellationToken cancellationToken);
}

/// <summary>A nested codec whose files blocks can be saved to and loaded from, without decoding them.</summary>
internal interface INestedBlockCodec
{
    /// <summary>The codec of the stored rows if it knows blocks, else null.</summary>
    IBlockedTraceCodec? Blocks { get; }
}

/// <summary>
/// Timed updates in a <see cref="BlockedIndexedTrace"/>: under the key a row of the value's columns, with the iteration as the last.
/// </summary>
/// <param name="format">The encoding of the keys and of those rows.</param>
/// <param name="freezeEntries">As <see cref="BlockedIndexedTrace"/> takes it.</param>
/// <param name="blockEntries">As <see cref="BlockedIndexedTrace"/> takes it.</param>
internal abstract class TimedBlocks<TValue>(ITraceBlockFormat format, int freezeEntries, int blockEntries) : ITimedBlocks<StructuralRow, TValue>
    where TValue : notnull
{
    /// <summary>From this many entries on a write is encoded as a run at once. Below, sorting them as a delta costs less.</summary>
    private const int RunEntries = 512;

    // The iterations most entries have, boxed once.
    private static readonly object[] Iterations = [.. Enumerable.Range(0, 1024).Select(static i => (object)i)];

    private readonly BlockedIndexedTrace _trace = new(format, freezeEntries, blockEntries: blockEntries);
    private readonly int _iterationColumn = format.ValueColumns - 1;

    public long Entries => _trace.Entries;

    public MemoryEstimate Memory => _trace.Memory;

    /// <summary>The value's cells, at the start of a stored row's.</summary>
    protected abstract void Store(TValue value, object?[] cells);

    /// <summary>The value under <paramref name="key"/> with <paramref name="columns"/> cells, each read with
    /// <paramref name="cell"/>.</summary>
    protected abstract TValue Value<TCells>(StructuralRow key, TCells cells, int columns)
        where TCells : struct, IStoredCells;

    public void Read(StructuralRow key, List<TimedEntry<TValue>> into)
    {
        var visitor = new Reader { Blocks = this, Key = key, Into = into };
        _trace.Probe(key, ref visitor);
    }

    public void Write(IReadOnlyList<NestedTimedEntry<StructuralRow, TValue>> entries)
    {
        if (entries.Count >= RunEntries)
        {
            _trace.IntegrateEntries(entries.Count, i => entries[i].Key, i => Stored(entries[i]), i => entries[i].Weight.Value);
            return;
        }

        var delta = new IndexedZSetBuilder<StructuralRow, StructuralRow, Z64>();
        for (var i = 0; i < entries.Count; i++)
        {
            delta.Add(entries[i].Key, Stored(entries[i]), entries[i].Weight);
        }

        _trace.Integrate(delta.Build());
    }

    public List<NestedTimedEntry<StructuralRow, TValue>> All()
    {
        var all = new List<NestedTimedEntry<StructuralRow, TValue>>();
        foreach (var (key, group) in _trace.MaterializeUncached())
        {
            foreach (var (row, weight) in group)
            {
                var cells = new RowCells(row);
                all.Add(new(key, Value(key, cells, _iterationColumn), Iteration(cells), weight));
            }
        }

        return all;
    }

    public void Clear() => _trace.Clear();

    public ValueTask SaveAsync(IBlockedTraceCodec codec, ISnapshotWriter writer, string fileName, CancellationToken cancellationToken) =>
        codec.SaveBlockedAsync(writer, fileName, _trace, cancellationToken);

    public ValueTask LoadAsync(IBlockedTraceCodec codec, ISnapshotReader reader, string fileName, CancellationToken cancellationToken)
    {
        _trace.Clear();
        return codec.LoadBlockedAsync(reader, fileName, _trace, cancellationToken);
    }

    private StructuralRow Stored(NestedTimedEntry<StructuralRow, TValue> entry)
    {
        var cells = new object?[_iterationColumn + 1];
        Store(entry.Value, cells);
        cells[_iterationColumn] = entry.Iteration < Iterations.Length ? Iterations[entry.Iteration] : entry.Iteration;
        return new StructuralRow(cells);
    }

    private int Iteration<TCells>(TCells cells)
        where TCells : struct, IStoredCells => (int)cells[_iterationColumn]!;

    /// <summary>The cells of a stored row, wherever it lies.</summary>
    protected interface IStoredCells
    {
        object? this[int column] { get; }
    }

    private readonly struct RowCells(StructuralRow row) : IStoredCells
    {
        public object? this[int column] => row[column];
    }

    private readonly struct BlockCells(ITraceBlock block, int index) : IStoredCells
    {
        public object? this[int column] => block.ValueCell(index, column);
    }

    private struct Reader : ITraceVisitor
    {
        public TimedBlocks<TValue> Blocks;
        public StructuralRow Key;
        public List<TimedEntry<TValue>> Into;

        public readonly void Row(StructuralRow value, Z64 weight) => Add(new RowCells(value), weight);

        public readonly void Entry(ITraceBlock block, int index, Z64 weight) => Add(new BlockCells(block, index), weight);

        private readonly void Add<TCells>(TCells cells, Z64 weight)
            where TCells : struct, IStoredCells =>
            Into.Add(new TimedEntry<TValue>(Blocks.Value(Key, cells, Blocks._iterationColumn), Blocks.Iteration(cells), current: false, weight));
    }
}

/// <summary>Rows under a key: a join's side, an aggregate's input or output.</summary>
internal sealed class TimedRowBlocks(ITraceBlockFormat format, int freezeEntries, int blockEntries)
    : TimedBlocks<StructuralRow>(format, freezeEntries, blockEntries)
{
    protected override void Store(StructuralRow value, object?[] cells)
    {
        for (var i = 0; i < value.Count; i++)
        {
            cells[i] = value[i];
        }
    }

    protected override StructuralRow Value<TCells>(StructuralRow key, TCells cells, int columns)
    {
        var values = new object?[columns];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = cells[i];
        }

        return new StructuralRow(values);
    }
}

/// <summary>Keys alone: a distinct's rows.</summary>
internal sealed class TimedKeyBlocks(ITraceBlockFormat format, int freezeEntries, int blockEntries)
    : TimedBlocks<NoValue>(format, freezeEntries, blockEntries)
{
    protected override void Store(NoValue value, object?[] cells)
    {
    }

    protected override NoValue Value<TCells>(StructuralRow key, TCells cells, int columns) => default;
}

/// <summary>Keys that are their own values, stored once: the right side of a semi-join.</summary>
internal sealed class TimedOwnKeyBlocks(ITraceBlockFormat format, int freezeEntries, int blockEntries)
    : TimedBlocks<StructuralRow>(format, freezeEntries, blockEntries)
{
    protected override void Store(StructuralRow value, object?[] cells)
    {
    }

    protected override StructuralRow Value<TCells>(StructuralRow key, TCells cells, int columns) => key;
}
