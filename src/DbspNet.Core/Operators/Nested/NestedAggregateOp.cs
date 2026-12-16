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
/// iteration its input history holds, as <see cref="NestedDistinctOp{T}"/> does. The aggregate is
/// computed from scratch over the group (<see cref="IAggregator{TValue,TOut}.Compute"/>).</para>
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
    private readonly TimedTrace<TKey, TValue> _inputTrace = new();
    private readonly TimedTrace<TKey, TOut> _outputTrace = new();
    private readonly KeysOfInterest<TKey> _scheduled = new();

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
        var group = new ZSetBuilder<TValue, Z64>();
        if (entries is not null)
        {
            foreach (var e in entries)
            {
                if (e.Iteration <= iteration)
                {
                    group.Add(e.Value, e.Weight);
                }
            }
        }

        var values = group.Build();
        var change = new ZSetBuilder<TOut, Z64>();
        if (!values.IsEmpty && aggregator.Compute(values) is { HasValue: true } aggregate)
        {
            change.Add(result(k, aggregate.Value), Z64.One);
        }

        if (_outputTrace.Get(k) is { } emitted)
        {
            foreach (var e in emitted)
            {
                if (e.Iteration <= iteration)
                {
                    change.Add(e.Value, -e.Weight);
                }
            }
        }

        foreach (var (row, w) in change.Build())
        {
            _outputTrace.Add(k, row, iteration, w);
            changes ??= new ZSetBuilder<TOut, Z64>();
            changes.Add(row, w);
        }

        if (entries is not null)
        {
            _scheduled.Schedule(TimedTrace<TKey, TValue>.NextAfter(entries, iteration), k);
        }
    }

    public void EndStep()
    {
        _scheduled.EnsureEmpty("nested aggregate");
        _inputTrace.Fold();
        _outputTrace.Fold();
    }

    public string? MissingCodec =>
        inputCodec is null ? "a nested aggregate's input trace"
        : outputCodec is null ? "a nested aggregate's output trace"
        : null;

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
        _inputTrace.Restore(inputs.Select(e => (e.Key, e.Value, e.Iteration, e.Weight)));
        _outputTrace.Restore(outputs.Select(e => (e.Key, e.Value, e.Iteration, e.Weight)));
    }
}
