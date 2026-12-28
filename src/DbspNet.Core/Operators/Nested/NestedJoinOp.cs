// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Runtime.InteropServices;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// Adds what a join makes of a pair of rows with equal keys, if anything, to <paramref name="changes"/>, with the product of the two
/// weights (<see cref="ZSetBuilder{TKey,TWeight}.AddProduct"/>). What it adds depends on the two rows alone.
/// </summary>
/// <param name="left">The left row.</param>
/// <param name="right">The right row.</param>
/// <param name="leftWeight">The weight of the left row.</param>
/// <param name="rightWeight">The weight of the right row.</param>
/// <param name="changes">The join's output.</param>
/// <typeparam name="TLeft">The type of a left row.</typeparam>
/// <typeparam name="TRight">The type of a right row.</typeparam>
/// <typeparam name="TOut">The type of an output row.</typeparam>
public delegate void AddPair<in TLeft, in TRight, TOut>(
    TLeft left, TRight right, Z64 leftWeight, Z64 rightWeight, ZSetBuilder<TOut, Z64> changes)
    where TOut : notnull;

/// <summary>
/// Inner equi-join of two streams of a nested scope, incremental in both dimensions.
/// </summary>
/// <remarks>
/// <para>The join is bilinear, so its change at time <c>s</c> is the sum, over every pair of an
/// update of the left at <c>s₁</c> and one of the right at <c>s₂</c> whose least upper bound
/// <c>s₁ ⊔ s₂</c> is <c>s</c>, of their joined rows (Feldera, <c>operator/dynamic/join.rs:661-701</c>).
/// At iteration <c>i</c> of outer step <c>t</c> those pairs are, per key:</para>
/// <list type="number">
/// <item><description>the left change at <c>(t, i)</c> with every right update at or before it: the
/// right's updates of earlier steps at iterations up to <c>i</c> and of this step up to and including
/// <c>i</c>;</description></item>
/// <item><description>the right change at <c>(t, i)</c> with every left update before the left change:
/// of earlier steps up to <c>i</c> and of this step before <c>i</c> (the pair of the two changes is
/// formed once, in 1);</description></item>
/// <item><description>the left's updates of this step before <c>i</c> with the right's updates of
/// earlier steps at exactly <c>i</c>;</description></item>
/// <item><description>the right's updates of this step before <c>i</c> with the left's updates of
/// earlier steps at exactly <c>i</c>.</description></item>
/// </list>
/// <para>Within an outer step a key is read at increasing iterations, so a cursor per key and side
/// walks its history forward, as <see cref="NestedAggregateOp{TIn,TKey,TValue,TAgg,TOut}"/>'s does:
/// the side's updates of earlier steps up to the iteration, and those of this step. A part that has
/// retracted a row is summed by value from its second read on and then kept up to date with the
/// updates since, a value whose weight cancels dropped; it is read as its sum when the sum holds at
/// most half as many values as the part has updates. So a change meets the other side as it stands,
/// not every update its key had in the step: a row replaced in every iteration (a counter, a loop's
/// control row, an aggregate's output) costs a join each iteration the rows it holds, not the
/// iterations so far, which made such a loop quadratic in its iterations. Parts that only grow (a
/// closure's rows, added once each) are read as they are: summing them saves nothing.</para>
/// <para>Pairs 3 and 4 lie where the earlier step's update does, ahead of the change that forms them.
/// While a side's changes in the step only add rows, each change meets the other side's updates of
/// earlier steps ahead at once and the rows wait for their iteration. From the first iteration at
/// which a side's change retracts a row, that side's later updates of the step are summed instead,
/// and the key is scheduled at the first later iteration at which the other side has an update of
/// an earlier step (Feldera's keys of interest, as <see cref="NestedDistinctOp{T}"/> and the aggregate
/// schedule theirs): there the sum meets those updates. A counter's change, one row out and one in,
/// then costs its earlier step's updates once each, not once per iteration before them.</para>
/// <para>State: the two timed traces (kept across outer steps, folded at the end of each, the
/// earlier steps' updates of a key sorted by iteration for the cursors). The cursors, the schedule
/// and the rows computed ahead live for one step. A snapshot saves the traces' rows; their keys are
/// computed again on load.</para>
/// <para>A row whose key is null has none: it matches nothing and is not kept.</para>
/// <para>The pairs of one iteration may cancel: a step that deletes a left row and inserts a right one with its key joins the two
/// at 1 and at −1, though they never stood side by side. So an error of the data that a pair raises is held, and thrown at the end
/// of the pair's iteration if the pair is left (<see cref="DeferredResidualErrors{TWeight}"/>).</para>
/// </remarks>
internal sealed class NestedJoinOp<TKey, TLeft, TRight, TOut>(
    NestedStream<TLeft> left,
    NestedStream<TRight> right,
    NestedStream<TOut> output,
    Func<TLeft, TKey?> leftKey,
    Func<TRight, TKey?> rightKey,
    AddPair<TLeft, TRight, TOut> addPair,
    INestedRowCodec<TLeft>? leftCodec,
    INestedRowCodec<TRight>? rightCodec) : INestedOperator
    where TKey : notnull
    where TLeft : notnull
    where TRight : notnull
    where TOut : notnull
{
    private readonly TimedTrace<TKey, TLeft> _leftTrace = new(ordered: true);
    private readonly TimedTrace<TKey, TRight> _rightTrace = new(ordered: true);
    private readonly Dictionary<TKey, KeyState> _keys = [];
    private readonly List<(TKey Key, KeyState State)> _touched = [];
    private readonly KeysOfInterest<TKey> _scheduled = new();
    private readonly SortedDictionary<int, ZSetBuilder<TOut, Z64>> _future = [];
    private readonly SortedDictionary<int, DeferredResidualErrors<Z64>> _errors = [];

    public int NextScheduled => Math.Min(_scheduled.Next, _future.Count == 0 ? int.MaxValue : _future.Keys.First());

    public long RetainedEntries => _leftTrace.Count + _rightTrace.Count;

    public void Step(int iteration)
    {
        var a = left.Current;
        var b = right.Current;
        var changes = _future.Take(iteration, out var ahead) ? ahead : null;

        // 3 and 4 of the summed sides, before this iteration's changes enter the traces.
        if (_scheduled.Take(iteration) is { } due)
        {
            foreach (var k in due)
            {
                var leftEntries = _leftTrace.Get(k);
                var rightEntries = _rightTrace.Get(k);
                if (leftEntries.IsEmpty || rightEntries.IsEmpty)
                {
                    continue;
                }

                var state = State(k);
                var l = state.LeftAt(leftEntries, iteration);
                var r = state.RightAt(rightEntries, iteration);
                if (state.LeftSummedFrom >= 0 && l.SummedSince(leftEntries, state.LeftSummedFrom) is { } leftSum)
                {
                    for (var j = r.EarlierAt(rightEntries, iteration); j < r.FoldedEarlier; j++)
                    {
                        foreach (var (value, w) in leftSum)
                        {
                            Emit(ref changes, iteration, value, rightEntries[j].Value, w, rightEntries[j].Weight);
                        }
                    }
                }

                if (state.RightSummedFrom >= 0 && r.SummedSince(rightEntries, state.RightSummedFrom) is { } rightSum)
                {
                    for (var j = l.EarlierAt(leftEntries, iteration); j < l.FoldedEarlier; j++)
                    {
                        foreach (var (value, w) in rightSum)
                        {
                            Emit(ref changes, iteration, leftEntries[j].Value, value, leftEntries[j].Weight, w);
                        }
                    }
                }

                _touched.Add((k, state));
            }
        }

        foreach (var (row, w) in b)
        {
            if (rightKey(row) is { } k)
            {
                _rightTrace.Add(k, row, iteration, w);
            }
        }

        // A side whose change retracts a row is summed for pairs 3 and 4 from this iteration on.
        var leftRetracts = Retracts(a);
        var rightRetracts = Retracts(b);

        // 1: the left change with the right as it stands, the right change included; and with the
        // right's updates of earlier steps ahead (3).
        foreach (var (row, wl) in a)
        {
            if (leftKey(row) is not { } k)
            {
                continue;
            }

            var entries = _rightTrace.Get(k);
            if (entries.IsEmpty)
            {
                continue;
            }

            var state = State(k);
            var r = state.RightAt(entries, iteration);
            if (r.FoldedEarlier > 0)
            {
                if (r.EarlierSum(entries) is { } sum)
                {
                    foreach (var (value, w) in sum)
                    {
                        Emit(ref changes, iteration, row, value, wl, w);
                    }
                }
                else
                {
                    for (var j = 0; j < r.FoldedEarlier; j++)
                    {
                        Emit(ref changes, iteration, row, entries[j].Value, wl, entries[j].Weight);
                    }
                }
            }

            if (r.CurrentStart < entries.Length)
            {
                if (r.CurrentSum(entries) is { } sum)
                {
                    foreach (var (value, w) in sum)
                    {
                        Emit(ref changes, iteration, row, value, wl, w);
                    }
                }
                else
                {
                    for (var j = r.CurrentStart; j < entries.Length; j++)
                    {
                        Emit(ref changes, iteration, row, entries[j].Value, wl, entries[j].Weight);
                    }
                }
            }

            if (r.HasEarlierAhead)
            {
                if (leftRetracts || state.LeftSummedFrom >= 0)
                {
                    state.SumLeftFrom(iteration);
                    Touch(k, state, iteration);
                }
                else
                {
                    for (var j = r.FoldedEarlier; j < r.CurrentStart; j++)
                    {
                        Ahead(entries[j].Iteration, row, entries[j].Value, wl, entries[j].Weight);
                    }
                }
            }
        }

        // 2: the right change with the left as it stood before the left change; and with the left's
        // updates of earlier steps ahead (4).
        foreach (var (row, wr) in b)
        {
            if (rightKey(row) is not { } k)
            {
                continue;
            }

            var entries = _leftTrace.Get(k);
            if (entries.IsEmpty)
            {
                continue;
            }

            var state = State(k);
            var l = state.LeftAt(entries, iteration);
            if (l.FoldedEarlier > 0)
            {
                if (l.EarlierSum(entries) is { } sum)
                {
                    foreach (var (value, w) in sum)
                    {
                        Emit(ref changes, iteration, value, row, w, wr);
                    }
                }
                else
                {
                    for (var j = 0; j < l.FoldedEarlier; j++)
                    {
                        Emit(ref changes, iteration, entries[j].Value, row, entries[j].Weight, wr);
                    }
                }
            }

            if (l.CurrentStart < entries.Length)
            {
                if (l.CurrentSum(entries) is { } sum)
                {
                    foreach (var (value, w) in sum)
                    {
                        Emit(ref changes, iteration, value, row, w, wr);
                    }
                }
                else
                {
                    for (var j = l.CurrentStart; j < entries.Length; j++)
                    {
                        Emit(ref changes, iteration, entries[j].Value, row, entries[j].Weight, wr);
                    }
                }
            }

            if (l.HasEarlierAhead)
            {
                if (rightRetracts || state.RightSummedFrom >= 0)
                {
                    state.SumRightFrom(iteration);
                    Touch(k, state, iteration);
                }
                else
                {
                    for (var j = l.FoldedEarlier; j < l.CurrentStart; j++)
                    {
                        Ahead(entries[j].Iteration, entries[j].Value, row, entries[j].Weight, wr);
                    }
                }
            }
        }

        foreach (var (row, w) in a)
        {
            if (leftKey(row) is { } k)
            {
                _leftTrace.Add(k, row, iteration, w);
            }
        }

        foreach (var (k, state) in _touched)
        {
            Schedule(k, state, iteration);
        }

        _touched.Clear();
        if (_errors.Take(iteration, out var errors))
        {
            errors.ThrowIfAny();
        }

        output.Current = changes?.Build() ?? ZSet<TOut, Z64>.Empty;
    }

    private static bool Retracts<T>(ZSet<T, Z64> changes)
        where T : notnull
    {
        foreach (var (_, w) in changes)
        {
            if (w.Value < 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Schedule <paramref name="k"/> at the first later iteration at which pair 3 or 4 of a summed side
    /// may have rows: an update of an earlier step on the other side, while the summed updates do not
    /// cancel.
    /// </summary>
    private void Schedule(TKey k, KeyState state, int iteration)
    {
        var leftEntries = _leftTrace.Get(k);
        var rightEntries = _rightTrace.Get(k);
        if (leftEntries.IsEmpty || rightEntries.IsEmpty)
        {
            return;
        }

        var next = int.MaxValue;
        if (state.LeftSummedFrom >= 0 && !rightEntries[0].Current)
        {
            var at = state.RightAt(rightEntries, iteration).NextEarlier(rightEntries);
            if (at < next && state.LeftAt(leftEntries, iteration).SummedSince(leftEntries, state.LeftSummedFrom) is not null)
            {
                next = at;
            }
        }

        if (state.RightSummedFrom >= 0 && !leftEntries[0].Current)
        {
            var at = state.LeftAt(leftEntries, iteration).NextEarlier(leftEntries);
            if (at < next && state.RightAt(rightEntries, iteration).SummedSince(rightEntries, state.RightSummedFrom) is not null)
            {
                next = at;
            }
        }

        _scheduled.Schedule(next, k);
    }

    /// <summary>The cursors of <paramref name="k"/> in this step.</summary>
    private KeyState State(TKey k)
    {
        ref var state = ref CollectionsMarshal.GetValueRefOrAddDefault(_keys, k, out _);
        return state ??= new KeyState();
    }

    /// <summary>Remember <paramref name="k"/> for scheduling at the end of the iteration, once.</summary>
    private void Touch(TKey k, KeyState state, int iteration)
    {
        if (state.TouchedAt != iteration)
        {
            state.TouchedAt = iteration;
            _touched.Add((k, state));
        }
    }

    // A pair's weight is the product of its sides' (AddProduct: exact, only a row whose total doesn't fit
    // a long overflows, #49).
    private void Emit(ref ZSetBuilder<TOut, Z64>? changes, int iteration, TLeft left, TRight right, Z64 leftWeight, Z64 rightWeight)
    {
        try
        {
            addPair(left, right, leftWeight, rightWeight, changes ??= new ZSetBuilder<TOut, Z64>());
        }
        catch (Exception e) when (DeferredResidualErrors<Z64>.IsDataError(e))
        {
            if (!_errors.TryGetValue(iteration, out var errors))
            {
                _errors[iteration] = errors = new DeferredResidualErrors<Z64>();
            }

            errors.Defer((left, right), leftWeight, rightWeight, e);
        }
    }

    /// <summary>A row of a later iteration of this step; several pairs may land on one, their rows add up.</summary>
    private void Ahead(int at, TLeft left, TRight right, Z64 leftWeight, Z64 rightWeight)
    {
        if (!_future.TryGetValue(at, out var later))
        {
            _future[at] = later = new ZSetBuilder<TOut, Z64>();
        }

        Emit(ref later, at, left, right, leftWeight, rightWeight);
    }

    public void EndStep()
    {
        if (_future.Count != 0)
        {
            throw new InvalidOperationException("nested join: rows computed past the end of the outer step");
        }

        _scheduled.EnsureEmpty("nested join");
        _keys.Clear();
        _leftTrace.Fold();
        _rightTrace.Fold();
    }

    public string? MissingCodec =>
        leftCodec is null ? "a nested join's left trace" : rightCodec is null ? "a nested join's right trace" : null;

    public IEnumerable<(string Name, object Codec)> Files => [("left.arrows", leftCodec!), ("right.arrows", rightCodec!)];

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
        _scheduled.Clear();
        _future.Clear();
        _errors.Clear();
        _keys.Clear();
        _leftTrace.Restore(lefts.Select(r => (leftKey(r.Row)!, r.Row, r.Iteration, r.Weight)));
        _rightTrace.Restore(rights.Select(r => (rightKey(r.Row)!, r.Row, r.Iteration, r.Weight)));
    }

    /// <summary>
    /// A key in the current outer step: its cursors, the iteration from which each side's updates are
    /// summed for pairs 3 and 4 (−1 while each change meets the other side's updates ahead at once),
    /// and the last iteration it was touched in.
    /// </summary>
    private sealed class KeyState
    {
        private Cursor<TLeft>? _left;
        private Cursor<TRight>? _right;

        public int LeftSummedFrom { get; private set; } = -1;

        public int RightSummedFrom { get; private set; } = -1;

        public int TouchedAt { get; set; } = -1;

        public Cursor<TLeft> LeftAt(ReadOnlySpan<TimedEntry<TLeft>> entries, int iteration)
        {
            _left ??= new Cursor<TLeft>();
            _left.Advance(entries, iteration);
            return _left;
        }

        public Cursor<TRight> RightAt(ReadOnlySpan<TimedEntry<TRight>> entries, int iteration)
        {
            _right ??= new Cursor<TRight>();
            _right.Advance(entries, iteration);
            return _right;
        }

        /// <summary>Sum the left's updates from <paramref name="iteration"/> on (for the rest of the step).</summary>
        public void SumLeftFrom(int iteration)
        {
            if (LeftSummedFrom < 0)
            {
                LeftSummedFrom = iteration;
            }
        }

        /// <summary>Sum the right's updates from <paramref name="iteration"/> on (for the rest of the step).</summary>
        public void SumRightFrom(int iteration)
        {
            if (RightSummedFrom < 0)
            {
                RightSummedFrom = iteration;
            }
        }
    }

    /// <summary>
    /// One side of a key within the current outer step, at the last iteration it was moved to. A
    /// key's trace list holds the earlier steps' updates sorted by iteration, then this step's in the
    /// order they were made, so the cursor keeps positions that only move forward: the updates of
    /// earlier steps up to the iteration (<c>[0, FoldedEarlier)</c>) and this step's
    /// (<c>[CurrentStart, Count)</c>). A part read a second time in the step, once it has retracted a
    /// row, is summed by value, a value whose weight cancels dropped, and from then on kept up to date
    /// with the updates since.
    /// </summary>
    private sealed class Cursor<T>
        where T : notnull
    {
        private Dictionary<T, Z64>? _earlierSum;
        private Dictionary<T, Z64>? _currentSum;
        private Dictionary<T, Z64>? _sinceSum;
        private int _summedEarlier;
        private int _summedCurrent;
        private int _summedSince = -1;
        private int _scannedEarlier;
        private int _scannedCurrent;
        private bool _earlierRead;
        private bool _currentRead;
        private bool _earlierRetracts;
        private bool _currentRetracts;

        /// <summary>The updates of earlier steps at or before the iteration: the list's first ones.</summary>
        public int FoldedEarlier { get; private set; }

        /// <summary>Where this step's updates begin in the list (its end while there are none).</summary>
        public int CurrentStart { get; private set; } = -1;

        /// <summary>Move to <paramref name="iteration"/>: take in the updates of earlier steps at or before
        /// it.</summary>
        public void Advance(ReadOnlySpan<TimedEntry<T>> entries, int iteration)
        {
            if (CurrentStart >= 0)
            {
                while (FoldedEarlier < CurrentStart && entries[FoldedEarlier].Iteration <= iteration)
                {
                    FoldedEarlier++;
                }

                return;
            }

            // The first move in the step. The earlier steps' updates come first, sorted by iteration,
            // and this step's follow (a list that only grows within the step): both bounds are found
            // by bisection, so a key with a long history read once in a step does not pay a walk
            // through it on top of the read.
            int lo = 0, hi = entries.Length;
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                if (entries[mid].Current)
                {
                    hi = mid;
                }
                else
                {
                    lo = mid + 1;
                }
            }

            CurrentStart = lo;
            _summedCurrent = lo;
            _scannedCurrent = lo;
            (lo, hi) = (0, CurrentStart);
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                if (entries[mid].Iteration <= iteration)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            FoldedEarlier = lo;
        }

        /// <summary>Whether an update of an earlier step lies after the iteration.</summary>
        public bool HasEarlierAhead => FoldedEarlier < CurrentStart;

        /// <summary>The updates of earlier steps up to the iteration summed by value, or null when they
        /// are read as they are (the first read, no retraction, or a sum that would not save reading):
        /// then the caller reads <c>[0, FoldedEarlier)</c> of the list.</summary>
        public Dictionary<T, Z64>? EarlierSum(ReadOnlySpan<TimedEntry<T>> entries)
        {
            if (_earlierSum is null)
            {
                if (!_earlierRead)
                {
                    _earlierRead = true;
                    return null;
                }

                for (; _scannedEarlier < FoldedEarlier; _scannedEarlier++)
                {
                    _earlierRetracts |= entries[_scannedEarlier].Weight.Value < 0;
                }

                if (!_earlierRetracts)
                {
                    return null;
                }

                _earlierSum = [];
            }

            for (; _summedEarlier < FoldedEarlier; _summedEarlier++)
            {
                Add(_earlierSum, entries[_summedEarlier]);
            }

            return Worth(_earlierSum, FoldedEarlier);
        }

        /// <summary>This step's updates so far summed by value, or null when they are read as they are
        /// (as <see cref="EarlierSum"/>): then the caller reads <c>[CurrentStart, Count)</c> of the
        /// list.</summary>
        public Dictionary<T, Z64>? CurrentSum(ReadOnlySpan<TimedEntry<T>> entries)
        {
            if (_currentSum is null)
            {
                if (!_currentRead)
                {
                    _currentRead = true;
                    return null;
                }

                for (; _scannedCurrent < entries.Length; _scannedCurrent++)
                {
                    _currentRetracts |= entries[_scannedCurrent].Weight.Value < 0;
                }

                if (!_currentRetracts)
                {
                    return null;
                }

                _currentSum = [];
            }

            for (; _summedCurrent < entries.Length; _summedCurrent++)
            {
                Add(_currentSum, entries[_summedCurrent]);
            }

            return Worth(_currentSum, entries.Length - CurrentStart);
        }

        /// <summary>This step's updates from iteration <paramref name="from"/> on, summed by value, or null
        /// when they cancel.</summary>
        public Dictionary<T, Z64>? SummedSince(ReadOnlySpan<TimedEntry<T>> entries, int from)
        {
            if (_summedSince < 0)
            {
                _summedSince = CurrentStart;
            }

            for (; _summedSince < entries.Length; _summedSince++)
            {
                if (entries[_summedSince].Iteration >= from)
                {
                    Add(_sinceSum ??= [], entries[_summedSince]);
                }
            }

            return _sinceSum is { Count: > 0 } ? _sinceSum : null;
        }

        /// <summary>The index of the first update of an earlier step at exactly
        /// <paramref name="iteration"/>, the cursor moved there: they are the last ones taken in, up to
        /// <see cref="FoldedEarlier"/>.</summary>
        public int EarlierAt(ReadOnlySpan<TimedEntry<T>> entries, int iteration)
        {
            var j = FoldedEarlier;
            while (j > 0 && entries[j - 1].Iteration == iteration)
            {
                j--;
            }

            return j;
        }

        /// <summary>The iteration of the first update of an earlier step not yet taken in, or
        /// <see cref="int.MaxValue"/>.</summary>
        public int NextEarlier(ReadOnlySpan<TimedEntry<T>> entries) =>
            FoldedEarlier < CurrentStart ? entries[FoldedEarlier].Iteration : int.MaxValue;

        /// <summary>The sum, when it holds at most half as many values as the updates it sums: else the
        /// updates are read as they are (a list reads faster than a dictionary).</summary>
        private static Dictionary<T, Z64>? Worth(Dictionary<T, Z64> sum, int updates) =>
            sum.Count * 2 <= updates ? sum : null;

        private static void Add(Dictionary<T, Z64> values, TimedEntry<T> entry)
        {
            ref var w = ref CollectionsMarshal.GetValueRefOrAddDefault(values, entry.Value, out _);
            w += entry.Weight;
            if (Z64.IsZero(w))
            {
                values.Remove(entry.Value);
            }
        }
    }
}
