// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// <c>DISTINCT</c> in a nested scope, incremental in both dimensions: weight 1 for every row whose
/// accumulated weight is positive.
/// </summary>
/// <remarks>
/// <para>With <c>f(s) = [W(s) &gt; 0]</c>, where <c>W(s)</c> is the row's weight summed over every
/// update at or before time <c>s</c>, the output's change at <c>(t, i)</c> is the four-corner
/// difference <c>f(t, i) − f(t, i − 1) − f(t − 1, i) + f(t − 1, i − 1)</c> (Feldera,
/// <c>operator/dynamic/distinct.rs:787-872</c>). <c>W(t, ·)</c> sums every update up to the
/// iteration, <c>W(t − 1, ·)</c> only those of earlier steps.</para>
/// <para>A row can change at <c>(t, j)</c> only if it changes in the input there, or if an update
/// of the current step at an earlier iteration meets one of an earlier step at <c>j</c>
/// (their upper bound is <c>(t, j)</c>). So each evaluated row is scheduled again at the first later
/// iteration its history holds, and the chain follows the row through its history.</para>
/// </remarks>
internal sealed class NestedDistinctOp<T>(NestedStream<T> input, NestedStream<T> output, TimedTraceStorage<T, NoValue> storage)
    : INestedOperator
    where T : notnull
{
    private readonly TimedTrace<T, NoValue> _trace = new(ordered: false, storage.Blocks);
    private readonly KeysOfInterest<T> _scheduled = new();

    public int NextScheduled => _scheduled.Next;

    public long RetainedEntries => _trace.Count;

    public MemoryEstimate Memory => _trace.Memory;

    public void Step(int iteration)
    {
        var delta = input.Current;
        foreach (var (row, w) in delta)
        {
            _trace.Add(row, default, iteration, w);
        }

        ZSetBuilder<T, Z64>? changes = null;
        foreach (var (row, _) in delta)
        {
            Evaluate(row, iteration, ref changes);
        }

        if (_scheduled.Take(iteration) is { } due)
        {
            foreach (var row in due)
            {
                if (!delta.Contains(row))
                {
                    Evaluate(row, iteration, ref changes);
                }
            }
        }

        output.Current = changes?.Build() ?? ZSet<T, Z64>.Empty;
    }

    private void Evaluate(T row, int iteration, ref ZSetBuilder<T, Z64>? changes)
    {
        var entries = _trace.Get(row);
        if (entries.IsEmpty)
        {
            return;
        }

        long now = 0, nowBefore = 0, past = 0, pastBefore = 0;
        foreach (var e in entries)
        {
            if (e.Iteration <= iteration)
            {
                now += e.Weight.Value;
                if (!e.Current)
                {
                    past += e.Weight.Value;
                }

                if (e.Iteration < iteration)
                {
                    nowBefore += e.Weight.Value;
                    if (!e.Current)
                    {
                        pastBefore += e.Weight.Value;
                    }
                }
            }
        }

        var change = Set(now) - Set(nowBefore) - Set(past) + Set(pastBefore);
        if (change != 0)
        {
            changes ??= new ZSetBuilder<T, Z64>();
            changes.Add(row, change);
        }

        _scheduled.Schedule(TimedTrace<T, NoValue>.NextAfter(entries, iteration), row);
    }

    private static long Set(long weight) => weight > 0 ? 1 : 0;

    public void EndStep()
    {
        _scheduled.EnsureEmpty("nested distinct");
        _trace.Fold();
    }

    public string? MissingCodec => storage.Codec is null ? "a nested distinct's trace" : null;

    public IEnumerable<(string Name, object Codec)> Files => [("trace.arrows", storage.Codec!)];

    public string CodecFingerprint => storage.Codec?.SchemaFingerprint ?? string.Empty;

    public ValueTask SaveAsync(ISnapshotWriter writer, string prefix, CancellationToken cancellationToken) =>
        _trace.SaveAsync(storage.Codec!, writer, prefix + "trace.arrows", cancellationToken);

    public async ValueTask LoadAsync(ISnapshotReader reader, string prefix, CancellationToken cancellationToken)
    {
        await _trace.LoadAsync(storage.Codec!, reader, prefix + "trace.arrows", cancellationToken).ConfigureAwait(false);
        _scheduled.Clear();
    }
}
