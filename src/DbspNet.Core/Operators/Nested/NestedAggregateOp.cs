// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Aggregators;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// Grouped aggregation in a nested scope, incremental in both dimensions: one output row per
/// non-empty group, <c>result(key, aggregate(values))</c>.
/// </summary>
/// <remarks>
/// <para>At <c>(t, i)</c> a group's output should be the aggregate of its values summed over every
/// update at or before that time. The operator keeps a timed trace of what it has emitted, so the
/// output summed over every emitted change at or before <c>(t, i)</c> is what it holds there; it
/// emits the new row and retracts that sum (Feldera's aggregate followed by <c>upsert</c>,
/// <c>operator/dynamic/aggregate.rs:898-969</c>, <c>operator/dynamic/upsert.rs:286-304</c>). Times
/// are processed in order, so the retracted sum is exactly the corners
/// <c>out(t − 1, i) + out(t, i − 1) − out(t − 1, i − 1)</c>.</para>
/// <para>A group is evaluated when its input changes, and scheduled again at the first later
/// iteration its input history holds, as <see cref="NestedDistinctOp{T}"/> does. Within an outer
/// step a group's evaluations come at increasing iterations, so a cursor per group walks its
/// history forward: the first evaluation in a step folds the group's updates up to that iteration,
/// each later one only the updates since, into the group and the aggregator's incremental state
/// (<see cref="IAggregator{TValue,TOut}.Update"/>, as the outer aggregate uses it). The traces keep
/// earlier steps' updates sorted by iteration for that. A step costs a group its size once plus its
/// changes, not its size at every iteration it is evaluated (a global <c>COUNT</c> over a recursion
/// that grows a row per iteration was quadratic in the depth).</para>
/// </remarks>
internal sealed class NestedAggregateOp<TIn, TKey, TValue, TAgg, TOut>(
    NestedStream<TIn> input,
    NestedStream<TOut> output,
    Func<TIn, TKey> key,
    Func<TIn, TValue> value,
    IAggregator<TValue, TAgg> aggregator,
    Func<TKey, TAgg, TOut> result,
    INestedKeyedCodec<TKey, TValue>? inputCodec,
    INestedKeyedCodec<TKey, TOut>? outputCodec) : INestedOperator
    where TIn : notnull
    where TKey : notnull
    where TValue : notnull
    where TAgg : notnull
    where TOut : notnull
{
    private readonly TimedTrace<TKey, TValue> _inputTrace = new(ordered: true);
    private readonly TimedTrace<TKey, TOut> _outputTrace = new(ordered: true);
    private readonly KeysOfInterest<TKey> _scheduled = new();

    // The groups evaluated in the current outer step, each at the last iteration it was evaluated.
    private readonly Dictionary<TKey, Cursor> _cursors = [];

    public int NextScheduled => _scheduled.Next;

    public long RetainedEntries => _inputTrace.Count + _outputTrace.Count;

    public void Step(int iteration)
    {
        var delta = input.Current;
        HashSet<TKey>? keys = null;
        foreach (var (row, w) in delta)
        {
            var k = key(row);
            _inputTrace.Add(k, value(row), iteration, w);
            (keys ??= []).Add(k);
        }

        if (_scheduled.Take(iteration) is { } due)
        {
            if (keys is null)
            {
                keys = due;
            }
            else
            {
                keys.UnionWith(due);
            }
        }

        ZSetBuilder<TOut, Z64>? changes = null;
        if (keys is not null)
        {
            foreach (var k in keys)
            {
                Evaluate(k, iteration, ref changes);
            }
        }

        output.Current = changes?.Build() ?? ZSet<TOut, Z64>.Empty;
    }

    private void Evaluate(TKey k, int iteration, ref ZSetBuilder<TOut, Z64>? changes)
    {
        var entries = _inputTrace.Get(k);
        if (!_cursors.TryGetValue(k, out var cursor))
        {
            cursor = new Cursor();
            _cursors[k] = cursor;
        }

        var delta = cursor.AdvanceInput(entries, iteration);
        cursor.AdvanceOutput(_outputTrace.Get(k), iteration);

        // The state follows every update, also one that leaves the group empty (an aggregate may
        // track weight transitions); a group with no rows has no output row.
        var aggregate = aggregator.Update(ref cursor.State, cursor.Value, delta, cursor.Group);
        cursor.Value = aggregate;

        var change = new ZSetBuilder<TOut, Z64>();
        if (!cursor.Group.IsEmpty && aggregate.HasValue)
        {
            change.Add(result(k, aggregate.Value), Z64.One);
        }

        foreach (var (row, w) in cursor.Held)
        {
            change.Add(row, -w);
        }

        foreach (var (row, w) in change.Build())
        {
            _outputTrace.Add(k, row, iteration, w);
            cursor.Hold(row, w);
            changes ??= new ZSetBuilder<TOut, Z64>();
            changes.Add(row, w);
        }

        _scheduled.Schedule(cursor.NextInput(entries), k);
    }

    public void EndStep()
    {
        _scheduled.EnsureEmpty("nested aggregate");
        _cursors.Clear();
        _inputTrace.Fold();
        _outputTrace.Fold();
    }

    public string? MissingCodec =>
        inputCodec is null ? "a nested aggregate's input trace"
        : outputCodec is null ? "a nested aggregate's output trace"
        : null;

    public IEnumerable<(string Name, object Codec)> Files => [("input.arrows", inputCodec!), ("output.arrows", outputCodec!)];

    public string CodecFingerprint => $"{inputCodec?.SchemaFingerprint},{outputCodec?.SchemaFingerprint}";

    public async ValueTask SaveAsync(ISnapshotWriter writer, string prefix, CancellationToken cancellationToken)
    {
        await inputCodec!.SaveAsync(writer, prefix + "input.arrows", NestedSnapshots.Entries(_inputTrace), cancellationToken)
            .ConfigureAwait(false);
        await outputCodec!.SaveAsync(writer, prefix + "output.arrows", NestedSnapshots.Entries(_outputTrace), cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask LoadAsync(ISnapshotReader reader, string prefix, CancellationToken cancellationToken)
    {
        var inputs = await inputCodec!.LoadAsync(reader, prefix + "input.arrows", cancellationToken).ConfigureAwait(false);
        var outputs = await outputCodec!.LoadAsync(reader, prefix + "output.arrows", cancellationToken).ConfigureAwait(false);
        _scheduled.Clear();
        _cursors.Clear();
        _inputTrace.Restore(inputs.Select(e => (e.Key, e.Value, e.Iteration, e.Weight)));
        _outputTrace.Restore(outputs.Select(e => (e.Key, e.Value, e.Iteration, e.Weight)));
    }

    /// <summary>
    /// A group within the current outer step, at the last iteration it was evaluated: its values,
    /// the aggregator's state and value there, and what the output holds there. A key's trace list
    /// holds earlier steps' updates sorted by iteration, then the current step's in order, so each
    /// part is consumed by an index that only moves forward.
    /// </summary>
    private sealed class Cursor
    {
        public readonly MutableMultiset<TValue> Group = new();
        public readonly Dictionary<TOut, Z64> Held = [];
        public object? State;
        public Optional<TAgg> Value;
        private int _foldedInput;
        private int _currentInput = -1;
        private int _foldedOutput;

        /// <summary>The input's updates at or before <paramref name="iteration"/> not yet folded,
        /// now folded into <see cref="Group"/>.</summary>
        public ZSet<TValue, Z64> AdvanceInput(ReadOnlySpan<TimedEntry<TValue>> entries, int iteration)
        {
            if (entries.IsEmpty)
            {
                return ZSet<TValue, Z64>.Empty;
            }

            var delta = new ZSetBuilder<TValue, Z64>();
            while (_foldedInput < entries.Length && !entries[_foldedInput].Current && entries[_foldedInput].Iteration <= iteration)
            {
                delta.Add(entries[_foldedInput].Value, entries[_foldedInput].Weight);
                _foldedInput++;
            }

            if (_currentInput < 0)
            {
                // The current step's updates begin after the earlier steps' (a list that only grows
                // within the step): found once.
                _currentInput = _foldedInput;
                while (_currentInput < entries.Length && !entries[_currentInput].Current)
                {
                    _currentInput++;
                }
            }

            for (; _currentInput < entries.Length; _currentInput++)
            {
                delta.Add(entries[_currentInput].Value, entries[_currentInput].Weight);
            }

            var built = delta.Build();
            foreach (var (value, w) in built)
            {
                Group.Add(value, w);
            }

            return built;
        }

        /// <summary>The iteration of the next update not yet folded (one of an earlier step: the
        /// current step's are all folded), or <see cref="int.MaxValue"/>.</summary>
        public int NextInput(ReadOnlySpan<TimedEntry<TValue>> entries) =>
            !entries.IsEmpty && _foldedInput < entries.Length && !entries[_foldedInput].Current
                ? entries[_foldedInput].Iteration
                : int.MaxValue;

        /// <summary>Adds to <see cref="Held"/> the output of earlier steps up to
        /// <paramref name="iteration"/>; the current step's is added as it is emitted.</summary>
        public void AdvanceOutput(ReadOnlySpan<TimedEntry<TOut>> entries, int iteration)
        {
            if (entries.IsEmpty)
            {
                return;
            }

            while (_foldedOutput < entries.Length && !entries[_foldedOutput].Current && entries[_foldedOutput].Iteration <= iteration)
            {
                Hold(entries[_foldedOutput].Value, entries[_foldedOutput].Weight);
                _foldedOutput++;
            }
        }

        public void Hold(TOut row, Z64 weight)
        {
            var w = Held.GetValueOrDefault(row) + weight;
            if (Z64.IsZero(w))
            {
                Held.Remove(row);
            }
            else
            {
                Held[row] = w;
            }
        }
    }
}
