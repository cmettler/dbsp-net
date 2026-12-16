// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// Inner equi-join of two streams of a nested scope, incremental in both dimensions.
/// </summary>
/// <remarks>
/// <para>The join is bilinear, so its change at time <c>s</c> is the sum, over every pair of an
/// update of the left at <c>s₁</c> and one of the right at <c>s₂</c> whose least upper bound
/// <c>s₁ ⊔ s₂</c> is <c>s</c>, of their joined rows (Feldera, <c>operator/dynamic/join.rs:661-701</c>).
/// Each pair is formed once, when the later of its two updates arrives: at iteration <c>i</c> the
/// left change meets the right's whole trace including the right change, and the right change
/// meets the left's trace before the left change. A pair's time is
/// <c>(t, max(i, j))</c> for a trace update at iteration <c>j</c>: an update of an earlier step at a
/// later iteration puts the pair ahead, and its rows wait in <see cref="_future"/> until the loop
/// reaches that iteration. Several pairs may land on one future iteration; their rows add up.</para>
/// <para>State: the two timed traces (kept across outer steps, folded at the end of each) and the
/// rows computed ahead (empty between steps: every pair lies within the step's iterations). A
/// snapshot saves the traces' rows; their keys are computed again on load.</para>
/// </remarks>
internal sealed class NestedJoinOp<TKey, TLeft, TRight, TOut>(
    NestedStream<TLeft> left,
    NestedStream<TRight> right,
    NestedStream<TOut> output,
    Func<TLeft, TKey> leftKey,
    Func<TRight, TKey> rightKey,
    Func<TLeft, TRight, TOut> combine,
    INestedRowCodec<TLeft>? leftCodec,
    INestedRowCodec<TRight>? rightCodec) : INestedOperator
    where TKey : notnull
    where TLeft : notnull
    where TRight : notnull
    where TOut : notnull
{
    private readonly TimedTrace<TKey, TLeft> _leftTrace = new();
    private readonly TimedTrace<TKey, TRight> _rightTrace = new();
    private readonly SortedDictionary<int, ZSetBuilder<TOut, Z64>> _future = [];

    public int NextScheduled => _future.Count == 0 ? int.MaxValue : _future.Keys.First();

    public long RetainedEntries => _leftTrace.Count + _rightTrace.Count;

    public void Step(int iteration)
    {
        var a = left.Current;
        var b = right.Current;
        var now = _future.Take(iteration, out var ahead) ? ahead : null;

        foreach (var (r, w) in b)
        {
            _rightTrace.Add(rightKey(r), r, iteration, w);
        }

        // Δa ⋈ (B with Δb): every pair of a left change and any right update.
        foreach (var (l, wl) in a)
        {
            if (_rightTrace.Get(leftKey(l)) is { } matches)
            {
                foreach (var e in matches)
                {
                    Emit(combine(l, e.Value), wl * e.Weight, Math.Max(iteration, e.Iteration), iteration, ref now);
                }
            }
        }

        // Δb ⋈ (A without Δa): the pairs of a right change and a left update made before.
        foreach (var (r, wr) in b)
        {
            if (_leftTrace.Get(rightKey(r)) is { } matches)
            {
                foreach (var e in matches)
                {
                    Emit(combine(e.Value, r), e.Weight * wr, Math.Max(iteration, e.Iteration), iteration, ref now);
                }
            }
        }

        foreach (var (l, w) in a)
        {
            _leftTrace.Add(leftKey(l), l, iteration, w);
        }

        output.Current = now?.Build() ?? ZSet<TOut, Z64>.Empty;
    }

    private void Emit(TOut row, Z64 weight, int at, int iteration, ref ZSetBuilder<TOut, Z64>? now)
    {
        if (at == iteration)
        {
            now ??= new ZSetBuilder<TOut, Z64>();
            now.Add(row, weight);
            return;
        }

        if (!_future.TryGetValue(at, out var later))
        {
            _future[at] = later = new ZSetBuilder<TOut, Z64>();
        }

        later.Add(row, weight);
    }

    public void EndStep()
    {
        if (_future.Count != 0)
        {
            throw new InvalidOperationException("nested join: rows computed past the end of the outer step");
        }

        _leftTrace.Fold();
        _rightTrace.Fold();
    }

    public string? MissingCodec =>
        leftCodec is null ? "a nested join's left trace" : rightCodec is null ? "a nested join's right trace" : null;

    public string CodecFingerprint => $"{leftCodec?.SchemaFingerprint},{rightCodec?.SchemaFingerprint}";

    public async ValueTask SaveAsync(ISnapshotWriter writer, string prefix, CancellationToken cancellationToken)
    {
        await leftCodec!.SaveAsync(writer, prefix + "left.arrows", NestedSnapshots.Rows(_leftTrace), cancellationToken)
            .ConfigureAwait(false);
        await rightCodec!.SaveAsync(writer, prefix + "right.arrows", NestedSnapshots.Rows(_rightTrace), cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask LoadAsync(ISnapshotReader reader, string prefix, CancellationToken cancellationToken)
    {
        var lefts = await leftCodec!.LoadAsync(reader, prefix + "left.arrows", cancellationToken).ConfigureAwait(false);
        var rights = await rightCodec!.LoadAsync(reader, prefix + "right.arrows", cancellationToken).ConfigureAwait(false);
        _future.Clear();
        _leftTrace.Restore(lefts.Select(r => (leftKey(r.Row), r.Row, r.Iteration, r.Weight)));
        _rightTrace.Restore(rights.Select(r => (rightKey(r.Row), r.Row, r.Iteration, r.Weight)));
    }
}
