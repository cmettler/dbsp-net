// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;

namespace DbspNet.Core.Operators.Stateful;

/// <summary>The comparison of an ASOF join's inequality, left time first: <c>l.t &gt;= r.t</c> is
/// <see cref="GreaterEqual"/>.</summary>
public enum AsofComparison
{
    /// <summary><c>l.t &gt;= r.t</c>: the latest right time at or before the left's.</summary>
    GreaterEqual,

    /// <summary><c>l.t &gt; r.t</c>: the latest right time before the left's.</summary>
    Greater,

    /// <summary><c>l.t &lt;= r.t</c>: the earliest right time at or after the left's.</summary>
    LessEqual,

    /// <summary><c>l.t &lt; r.t</c>: the earliest right time after the left's.</summary>
    Less,
}

/// <summary>
/// Incremental ASOF join (docs/design-asof-join.md): each left row with the one right row of its key whose
/// time is the closest one the inequality admits, among the right rows the residual (if any) passes; under a
/// LEFT join a left row without one is padded (<paramref name="pad"/>), under an INNER join it is dropped.
/// </summary>
/// <remarks>
/// <para><b>Semantics (DuckDB 2.0.1's).</b> A left row's weight is its output's weight. A right row is
/// present while its integrated weight is positive and counts once whatever its weight (DuckDB counts a
/// duplicated right row once; Feldera multiplies the weights). Among the right rows at the best time the
/// greatest in the right row order wins (DuckDB's pick is arbitrary). A row whose time is NULL never matches:
/// a left one is padded or dropped without state, a right one is ignored.</para>
/// <para><b>State.</b> Per key, each side's integrated rows in an <see cref="OrderedRun{T}"/>, ordered by
/// (time in the direction D of the comparison, row); D is ascending for <c>&gt;</c> and <c>&gt;=</c>,
/// descending for <c>&lt;</c> and <c>&lt;=</c>. A left row's candidates are then a prefix of the right run (the
/// times at or before its own in D, strictly before for <c>&gt;</c> and <c>&lt;</c>) and its match is the last
/// present entry of that prefix: the best time, and among its rows the greatest. Each left entry also holds
/// the match it was last emitted with, so a retraction never recomputes it.</para>
/// <para><b>A tick, per touched key.</b> The right delta is applied first, recording the rows whose presence
/// flipped. The left delta retracts each changed left row's emitted output and marks the row to be matched again.
/// Then the left rows whose match can have changed are matched again. Without a residual, for each flipped time s,
/// those in <c>[s, N(s))</c> (<c>(s, N(s)]</c> when strict), N(s) the next present right time after s, all of which
/// take the last present right entry at or before s; the flipped times are taken in order and no row is passed
/// twice. With one, each row at or after the first flipped entry whose match turned absent is matched again, and
/// each other one takes the last row turned present between its match and its time that passes the residual, if
/// any. Last, the marked left rows are matched and emitted. Outside those rows a left row's candidates did not
/// change above its match, so neither did the match (the proof is in the design).</para>
/// <para><b>Cost.</b> A left change is one lookup; a right change whose presence flips re-matches the left rows
/// of its range, at one lookup for the whole range. A residual makes a flip walk the key's left rows after it, at
/// two lookups among the flipped rows each and one residual test per row turned present above its match; a row
/// whose match turned absent scans down until the residual holds.</para>
/// </remarks>
internal sealed class AsofJoinOp<TKey, TLeft, TRight, TOut> : IOperator, ISnapshotable, IIntrospectable
    where TKey : notnull
    where TLeft : notnull
    where TRight : notnull
    where TOut : notnull
{
    private const string LeftFile = "left.arrows";
    private const string RightFile = "right.arrows";

    // Per entry besides the row: a left entry's object (header, row, time, weight, match, stamp), a right
    // entry's slot. A ranking estimate for the memory report, not a measurement.
    private const int LeftEntryBytes = 64 + MemoryEstimate.DefaultEntryBytes;
    private const int RightEntryBytes = 24 + MemoryEstimate.DefaultEntryBytes;

    // The most entries a tick's scratch list keeps between ticks; one a burst grew past it goes back to empty.
    private const int ScratchKept = 1024;

    private readonly Stream<IndexedZSet<TKey, TLeft, Z64>> _leftIn;
    private readonly Stream<IndexedZSet<TKey, TRight, Z64>> _rightIn;
    private readonly Stream<ZSet<TOut, Z64>> _output;
    private readonly Func<TLeft, object?> _leftTime;
    private readonly Func<TRight, object?> _rightTime;
    private readonly IComparer<object> _timeOrder;
    private readonly IComparer<TLeft> _leftOrder;
    private readonly IComparer<TRight> _rightOrder;
    private readonly EqualityComparer<TRight> _rightEquality = EqualityComparer<TRight>.Default;
    private readonly AsofComparison _comparison;
    private readonly bool _descending;
    private readonly bool _strict;
    private readonly Func<TKey, TLeft, TRight, TOut> _combine;
    private readonly Func<TKey, TLeft, TOut>? _pad;
    private readonly Func<TKey, TLeft, TRight, bool>? _residual;
    private readonly IIndexedZSetTraceCodec<TKey, TLeft, Z64>? _leftCodec;
    private readonly IIndexedZSetTraceCodec<TKey, TRight, Z64>? _rightCodec;

    private readonly Dictionary<TKey, KeyState> _keys;
    private readonly List<Flip> _flipped = [];
    private readonly List<Flip> _added = [];
    private readonly List<Flip> _removed = [];
    private readonly FlipOrder _flipOrder;
    private readonly List<LeftEntry> _marked = [];
    private int _tick;
    private long _leftRows;
    private long _rightRows;
    private int _lastOutputSize;

    public AsofJoinOp(
        Stream<IndexedZSet<TKey, TLeft, Z64>> leftIn,
        Stream<IndexedZSet<TKey, TRight, Z64>> rightIn,
        Stream<ZSet<TOut, Z64>> output,
        AsofComparison comparison,
        Func<TLeft, object?> leftTime,
        Func<TRight, object?> rightTime,
        IComparer<TLeft> leftOrder,
        IComparer<TRight> rightOrder,
        Func<TKey, TLeft, TRight, TOut> combine,
        Func<TKey, TLeft, TOut>? pad,
        Func<TKey, TLeft, TRight, bool>? residual = null,
        IComparer<object>? timeOrder = null,
        IEqualityComparer<TKey>? keyComparer = null,
        IIndexedZSetTraceCodec<TKey, TLeft, Z64>? leftCodec = null,
        IIndexedZSetTraceCodec<TKey, TRight, Z64>? rightCodec = null)
    {
        _leftIn = leftIn;
        _rightIn = rightIn;
        _output = output;
        _comparison = comparison;
        _descending = comparison is AsofComparison.LessEqual or AsofComparison.Less;
        _strict = comparison is AsofComparison.Greater or AsofComparison.Less;
        _leftTime = leftTime;
        _rightTime = rightTime;
        _leftOrder = leftOrder;
        _rightOrder = rightOrder;
        _timeOrder = timeOrder ?? SqlTimeOrder.Instance;
        _combine = combine;
        _pad = pad;
        _residual = residual;
        _leftCodec = leftCodec;
        _rightCodec = rightCodec;
        _keys = new Dictionary<TKey, KeyState>(keyComparer);
        _flipOrder = new FlipOrder(this);
    }

    /// <summary>Keys held (tests).</summary>
    internal int KeyCount => _keys.Count;

    public void Step()
    {
        var dl = _leftIn.Current;
        var dr = _rightIn.Current;
        if (dl.IsEmpty && dr.IsEmpty)
        {
            _lastOutputSize = 0;
            _output.SetCurrent(ZSet<TOut, Z64>.Empty);
            return;
        }

        unchecked
        {
            _tick++;
        }

        var output = new ZSetBuilder<TOut, Z64>(_lastOutputSize);
        foreach (var (key, dlK, drK) in TouchedKeys.Of(dl, dr))
        {
            if (!_keys.TryGetValue(key, out var state))
            {
                state = new KeyState();
                _keys[key] = state;
            }

            _flipped.Clear();
            foreach (var (row, w) in drK)
            {
                ApplyRight(state, row, w.Value);
            }

            _marked.Clear();
            foreach (var (row, w) in dlK)
            {
                ApplyLeft(output, key, state, row, w.Value);
            }

            if (_flipped.Count > 0)
            {
                if (_residual is null)
                {
                    Rematch(output, key, state);
                }
                else
                {
                    RematchWithResidual(output, key, state);
                }
            }

            foreach (var entry in _marked)
            {
                if (entry.Weight == 0)
                {
                    continue;
                }

                var (has, match) = Match(key, state, entry.Row, entry.Time);
                entry.HasMatch = has;
                entry.Match = match;
                Emit(output, key, entry.Row, has, match, entry.Weight);
            }

            if (state.Left.Count == 0 && state.Right.Count == 0)
            {
                _keys.Remove(key);
            }
        }

        Release(_flipped);
        Release(_added);
        Release(_removed);
        Release(_marked);
        var result = output.Build();
        _lastOutputSize = result.Count;
        _output.SetCurrent(result);
    }

    // A scratch list emptied for the next tick; a burst's capacity is not kept as state.
    private static void Release<T>(List<T> scratch)
    {
        scratch.Clear();
        if (scratch.Capacity > ScratchKept)
        {
            scratch.TrimExcess();
        }
    }

    // A right row's weight changes; record it when its presence (weight > 0) flips.
    private void ApplyRight(KeyState state, TRight row, long w)
    {
        if (w == 0 || _rightTime(row) is not { } time)
        {
            return;
        }

        var run = state.Right;
        var probe = new RightExact(this, time, row);
        var p = run.LowerBound(probe);
        long old = 0;
        if (!run.IsEnd(p) && probe.Compare(run.At(p)) == 0)
        {
            ref var entry = ref run.At(p);
            old = entry.Weight;
            entry.Weight = checked(old + w);
            if (entry.Weight == 0)
            {
                run.RemoveAt(p);
                _rightRows--;
            }
        }
        else
        {
            run.InsertAt(p, new RightEntry(row, time, w));
            _rightRows++;
        }

        if ((old > 0) != (old + w > 0))
        {
            _flipped.Add(new Flip(time, row, old + w > 0));
        }
    }

    // A left row's weight changes: retract what it emitted, and mark it to be matched and emitted again
    // once the key's right side and the other left rows are settled.
    private void ApplyLeft(ZSetBuilder<TOut, Z64> output, TKey key, KeyState state, TLeft row, long w)
    {
        if (w == 0)
        {
            return;
        }

        if (_leftTime(row) is not { } time)
        {
            // Never matches: padded (LEFT) or dropped (INNER), as the delta comes.
            Emit(output, key, row, false, default, w);
            return;
        }

        var run = state.Left;
        var probe = new LeftExact(this, time, row);
        var p = run.LowerBound(probe);
        if (!run.IsEnd(p) && probe.Compare(run.At(p)) == 0)
        {
            var entry = run.At(p);
            Emit(output, key, entry.Row, entry.HasMatch, entry.Match, -entry.Weight);
            entry.Weight = checked(entry.Weight + w);
            if (entry.Weight == 0)
            {
                run.RemoveAt(p);
                _leftRows--;
                return;
            }

            entry.Marked = _tick;
            _marked.Add(entry);
            return;
        }

        var created = new LeftEntry(row, time, w) { Marked = _tick };
        run.InsertAt(p, created);
        _leftRows++;
        _marked.Add(created);
    }

    // No residual: the left rows each flipped time s can reach, R(s) = [s, N(s)) or (s, N(s)] in D, take the last
    // present right entry at or before s.
    //
    // The flipped times are taken in D, each once, and a walk never goes back: it starts where the last one stopped
    // when that is further. Nothing is lost. For consecutive flipped times s < s', either s' lies at or past N(s), so
    // R(s') starts after every row of R(s); or s' lies inside R(s), before N(s), so no right time in (s, s'] is
    // present: then N(s') = N(s), R(s') is the tail of R(s), and its rows take what R(s)'s take, the last present
    // entry at or before s. The rows of R(s') that the walk over R(s) passed are re-matched already. So each left row
    // of the key is passed at most once per tick, at a lookup per distinct flipped time; a walk per flipped time
    // passed the rows of nested ranges again and again, quadratic in a block of consecutive right rows deleted in one
    // tick.
    private void Rematch(ZSetBuilder<TOut, Z64> output, TKey key, KeyState state)
    {
        if (_flipped.Count > 1)
        {
            _flipped.Sort(_flipOrder);
        }

        var run = state.Left;
        var walked = run.Start;
        object? previous = null;
        foreach (var flip in _flipped)
        {
            var s = flip.Time;
            if (previous is not null && CompareTimes(s, previous) == 0)
            {
                continue;
            }

            previous = s;
            var p = _strict ? run.UpperBound(new LeftTime(this, s)) : run.LowerBound(new LeftTime(this, s));
            if (p.Precedes(walked))
            {
                p = walked;
            }

            var next = NextPresentTime(state.Right, s);
            (bool Has, TRight? Match)? floor = null;
            for (; !run.IsEnd(p); run.Next(ref p))
            {
                var entry = run.At(p);
                if (next is not null)
                {
                    var c = CompareTimes(entry.Time, next);
                    if (_strict ? c > 0 : c >= 0)
                    {
                        break;
                    }
                }

                if (entry.Marked == _tick)
                {
                    continue;
                }

                floor ??= Floor(key, state.Right, s, strict: false, left: default, useResidual: false);
                Rematched(output, key, entry, floor.Value.Has, floor.Value.Match);
            }

            walked = p;
        }
    }

    // A residual. A left row's candidates are the present right rows of its prefix that pass the residual with it,
    // and its match M is the last of them. After the tick they are the old ones, less the rows turned absent, plus
    // the rows turned present that pass. Where M stayed present, the candidates turned absent lay before it, and the
    // rows it beat stay beaten: the new match is the last row turned present after M within the prefix that passes
    // the residual, or M. Where M turned absent, the row is matched again from its own time down, as a new row is. Only
    // the left rows at or after the first flipped entry can be touched. Each costs two lookups among the flipped rows
    // and one residual test per row turned present between its match and its time; matching every row there again
    // scanned the right run below each, O(L_k × R_k) for one right row inserted in the middle.
    private void RematchWithResidual(ZSetBuilder<TOut, Z64> output, TKey key, KeyState state)
    {
        if (_flipped.Count > 1)
        {
            _flipped.Sort(_flipOrder);
        }

        _added.Clear();
        _removed.Clear();
        foreach (var flip in _flipped)
        {
            (flip.Present ? _added : _removed).Add(flip);
        }

        var first = _flipped[0].Time;
        var run = state.Left;
        var p = _strict ? run.UpperBound(new LeftTime(this, first)) : run.LowerBound(new LeftTime(this, first));
        for (; !run.IsEnd(p); run.Next(ref p))
        {
            var entry = run.At(p);
            if (entry.Marked == _tick)
            {
                continue;
            }

            var matchTime = entry.HasMatch ? _rightTime(entry.Match!) : null;
            if (matchTime is not null && IsFlipped(_removed, matchTime, entry.Match!))
            {
                var (has, match) = Match(key, state, entry.Row, entry.Time);
                Rematched(output, key, entry, has, match);
                continue;
            }

            if (LastAddedCandidate(key, entry, matchTime) is { Has: true } better)
            {
                Rematched(output, key, entry, true, better.Match);
            }
        }

        _added.Clear();
        _removed.Clear();
    }

    // The last row turned present that is a candidate of a left entry: within its prefix, after its match M (at
    // matchTime) when it has one, and passing the residual with it.
    private (bool Has, TRight? Match) LastAddedCandidate(TKey key, LeftEntry entry, object? matchTime)
    {
        // The rows turned present within the prefix: at or before the left time in D, before it when strict.
        int lo = 0, hi = _added.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            var c = CompareTimes(_added[mid].Time, entry.Time);
            if (_strict ? c < 0 : c <= 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        for (var i = lo - 1; i >= 0; i--)
        {
            var flip = _added[i];
            if (matchTime is not null && _flipOrder.Compare(flip, matchTime, entry.Match!) < 0)
            {
                break;
            }

            if (_residual!(key, entry.Row, flip.Row))
            {
                return (true, flip.Row);
            }
        }

        return (false, default);
    }

    // Whether the right entry (time, row) is among the flips, sorted in the right run's order.
    private bool IsFlipped(List<Flip> flips, object time, TRight row)
    {
        if (flips.Count == 0 || CompareTimes(time, flips[0].Time) < 0 || CompareTimes(time, flips[^1].Time) > 0)
        {
            return false;
        }

        int lo = 0, hi = flips.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var c = _flipOrder.Compare(flips[mid], time, row);
            if (c == 0)
            {
                return true;
            }

            if (c < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return false;
    }

    private void Rematched(ZSetBuilder<TOut, Z64> output, TKey key, LeftEntry entry, bool has, TRight? match)
    {
        if (entry.HasMatch == has && (!has || _rightEquality.Equals(entry.Match!, match!)))
        {
            return;
        }

        Emit(output, key, entry.Row, entry.HasMatch, entry.Match, -entry.Weight);
        entry.HasMatch = has;
        entry.Match = match;
        Emit(output, key, entry.Row, has, match, entry.Weight);
    }

    // A left row's match in the right run as it stands.
    private (bool Has, TRight? Match) Match(TKey key, KeyState state, TLeft row, object time) =>
        Floor(key, state.Right, time, _strict, row, useResidual: _residual is not null);

    // The last present right entry at or before time (before it when strict) in D, passing the residual
    // with left when asked.
    private (bool Has, TRight? Match) Floor(
        TKey key, OrderedRun<RightEntry> run, object time, bool strict, TLeft? left, bool useResidual)
    {
        var probe = new RightTime(this, time);
        var p = strict ? run.LowerBound(probe) : run.UpperBound(probe);
        while (run.TryPrevious(ref p))
        {
            ref var entry = ref run.At(p);
            if (entry.Weight <= 0)
            {
                continue;
            }

            if (useResidual && !_residual!(key, left!, entry.Row))
            {
                continue;
            }

            return (true, entry.Row);
        }

        return (false, default);
    }

    // The first present right time after s in D, or null.
    private object? NextPresentTime(OrderedRun<RightEntry> run, object s)
    {
        var p = run.UpperBound(new RightTime(this, s));
        for (; !run.IsEnd(p); run.Next(ref p))
        {
            ref var entry = ref run.At(p);
            if (entry.Weight > 0)
            {
                return entry.Time;
            }
        }

        return null;
    }

    private void Emit(ZSetBuilder<TOut, Z64> output, TKey key, TLeft left, bool has, TRight? match, long weight)
    {
        if (weight == 0)
        {
            return;
        }

        if (has)
        {
            output.Add(_combine(key, left, match!), new Z64(weight));
        }
        else if (_pad is not null)
        {
            output.Add(_pad(key, left), new Z64(weight));
        }
    }

    // Two times in the direction D.
    private int CompareTimes(object a, object b)
    {
        var c = _timeOrder.Compare(a, b);
        return _descending ? -c : c;
    }

    public async ValueTask SaveAsync(ISnapshotWriter writer, CancellationToken cancellationToken = default)
    {
        if (_leftCodec is null || _rightCodec is null)
        {
            throw new NotSupportedException(
                "AsofJoinOp was constructed without snapshot codecs; pass them to CircuitBuilder.AsofJoin " +
                "to enable Snapshot.WriteAsync/ReadAsync.");
        }

        var left = new IndexedZSetBuilder<TKey, TLeft, Z64>();
        var right = new IndexedZSetBuilder<TKey, TRight, Z64>();
        foreach (var (key, state) in _keys)
        {
            foreach (var entry in state.Left.Items())
            {
                left.Add(key, entry.Row, new Z64(entry.Weight));
            }

            foreach (var entry in state.Right.Items())
            {
                right.Add(key, entry.Row, new Z64(entry.Weight));
            }
        }

        await _leftCodec.SaveAsync(writer, LeftFile, left.Build(), cancellationToken).ConfigureAwait(false);
        await _rightCodec.SaveAsync(writer, RightFile, right.Build(), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask LoadAsync(ISnapshotReader reader, CancellationToken cancellationToken = default)
    {
        if (_leftCodec is null || _rightCodec is null)
        {
            throw new NotSupportedException("AsofJoinOp was constructed without snapshot codecs.");
        }

        var left = await _leftCodec.LoadAsync(reader, LeftFile, cancellationToken).ConfigureAwait(false);
        var right = await _rightCodec.LoadAsync(reader, RightFile, cancellationToken).ConfigureAwait(false);
        _keys.Clear();
        _leftRows = 0;
        _rightRows = 0;

        // The integrals, then each left row's match: derived, never written.
        _flipped.Clear();
        foreach (var (key, group) in right)
        {
            var state = StateOf(key);
            foreach (var (row, w) in group)
            {
                ApplyRight(state, row, w.Value);
            }
        }

        Release(_flipped);
        foreach (var (key, group) in left)
        {
            var state = StateOf(key);
            foreach (var (row, w) in group)
            {
                if (w.Value == 0 || _leftTime(row) is not { } time)
                {
                    continue;
                }

                var run = state.Left;
                var probe = new LeftExact(this, time, row);
                var p = run.LowerBound(probe);
                var (has, match) = Match(key, state, row, time);
                run.InsertAt(p, new LeftEntry(row, time, w.Value) { HasMatch = has, Match = match });
                _leftRows++;
            }
        }
    }

    private KeyState StateOf(TKey key)
    {
        if (!_keys.TryGetValue(key, out var state))
        {
            state = new KeyState();
            _keys[key] = state;
        }

        return state;
    }

    public string SchemaFingerprint =>
        $"asof({_comparison},{(_pad is null ? "inner" : "left")},{(_residual is null ? "plain" : "residual")},tie=row-max);" +
        $"left={_leftCodec?.SchemaFingerprint ?? ""};right={_rightCodec?.SchemaFingerprint ?? ""}";

    public string MetricName => "AsofJoin";

    public long RetainedRows => _leftRows + _rightRows;

    public long LastOutputRows => _output.LastCount;

    public long? GcFrontier => null;

    public long GcDroppedTotal => 0;

    public MemoryEstimate Memory =>
        MemoryEstimate.ManagedBytesOf(_leftRows + _rightRows, (_leftRows * LeftEntryBytes) + (_rightRows * RightEntryBytes));

    private sealed class KeyState
    {
        public readonly OrderedRun<LeftEntry> Left = new();
        public readonly OrderedRun<RightEntry> Right = new();
    }

    private struct RightEntry(TRight row, object time, long weight)
    {
        public readonly TRight Row = row;
        public readonly object Time = time;
        public long Weight = weight;
    }

    private sealed class LeftEntry(TLeft row, object time, long weight)
    {
        public readonly TLeft Row = row;
        public readonly object Time = time;
        public long Weight = weight;
        public bool HasMatch;
        public TRight? Match;

        // The tick it was marked to be matched again in.
        public int Marked;
    }

    // A right row whose presence flipped in this tick: its time, the row, and whether it is present now.
    private readonly struct Flip(object time, TRight row, bool present)
    {
        public readonly object Time = time;
        public readonly TRight Row = row;
        public readonly bool Present = present;
    }

    // Flips in the right run's order: time in D, then the right row.
    private sealed class FlipOrder(AsofJoinOp<TKey, TLeft, TRight, TOut> op) : IComparer<Flip>
    {
        public int Compare(Flip x, Flip y) => Compare(x, y.Time, y.Row);

        public int Compare(Flip x, object time, TRight row)
        {
            var c = op.CompareTimes(x.Time, time);
            return c != 0 ? c : op._rightOrder.Compare(x.Row, row);
        }
    }

    // Probes: an entry against a (time, row) or a time, in D.
    private readonly struct RightExact(AsofJoinOp<TKey, TLeft, TRight, TOut> op, object time, TRight row) : IRunProbe<RightEntry>
    {
        public int Compare(RightEntry item)
        {
            var c = op.CompareTimes(item.Time, time);
            return c != 0 ? c : op._rightOrder.Compare(item.Row, row);
        }
    }

    private readonly struct RightTime(AsofJoinOp<TKey, TLeft, TRight, TOut> op, object time) : IRunProbe<RightEntry>
    {
        public int Compare(RightEntry item) => op.CompareTimes(item.Time, time);
    }

    private readonly struct LeftExact(AsofJoinOp<TKey, TLeft, TRight, TOut> op, object time, TLeft row) : IRunProbe<LeftEntry>
    {
        public int Compare(LeftEntry item)
        {
            var c = op.CompareTimes(item.Time, time);
            return c != 0 ? c : op._leftOrder.Compare(item.Row, row);
        }
    }

    private readonly struct LeftTime(AsofJoinOp<TKey, TLeft, TRight, TOut> op, object time) : IRunProbe<LeftEntry>
    {
        public int Compare(LeftEntry item) => op.CompareTimes(item.Time, time);
    }
}

/// <summary>SQL's order of two non-null values of one type (<see cref="SqlValueOrder"/>), as a comparer.</summary>
internal sealed class SqlTimeOrder : IComparer<object>
{
    public static readonly SqlTimeOrder Instance = new();

    private SqlTimeOrder()
    {
    }

    public int Compare(object? x, object? y) => SqlValueOrder.Compare(x!, y!);
}
