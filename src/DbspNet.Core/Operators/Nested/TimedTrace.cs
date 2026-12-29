// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// One update of a <see cref="TimedTrace{TKey,TValue}"/>: a value, the inner iteration at which it
/// happened, whether it happened in the current outer step or an earlier one, and its weight.
/// </summary>
/// <remarks>
/// The time of an update is the pair (outer step, iteration). Updates of earlier steps are kept
/// folded together (<see cref="Current"/> false): every operator reads the trace at the current
/// step only, where all earlier steps are below it in the outer dimension, so only their iteration
/// still tells them apart — Feldera's compaction to the frontier <c>(t, 0)</c> at the end of each
/// step, which keeps the inner coordinate and folds the outer one.
/// <para>The two are one byte, so that an entry has four fields: the JIT keeps no struct with more in registers.</para>
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TimedEntry<TValue>
{
    private const byte Now = 64;

    private readonly byte _mark;

    public TimedEntry(TValue value, int iteration, bool current, Z64 weight) =>
        (Value, Iteration, _mark, Weight) = (value, iteration, current ? Now : (byte)0, weight);

    public TValue Value { get; }

    public int Iteration { get; }

    public Z64 Weight { get; init; }

    /// <summary>Whether the update was made in the current step.</summary>
    public bool Current
    {
        get => _mark == Now;
        init => _mark = value ? Now : (byte)0;
    }

    /// <summary>In a long history of earlier steps the last six bits of the value's hash code, which save reading a value that can't
    /// be the one looked for; it means nothing in any other. An update given one is of an earlier step.</summary>
    public byte Tag
    {
        get => _mark;
        init => _mark = value;
    }
}

/// <summary>
/// The timed history of a nested operator's input or output: per key, every update of the current
/// outer step and the consolidated updates of earlier steps, each with its inner iteration.
/// </summary>
/// <remarks>
/// <para>At iteration <c>i</c> of the current step, an update is at or before the current time when
/// its iteration is at most <c>i</c>, whatever its step; an update of an earlier step at a later
/// iteration <c>j</c> lies ahead, and joins the current time at <c>(t, j)</c>. Updates of the current
/// step never lie ahead: they were made at iterations up to <c>i</c>.</para>
/// <para>Most keys have one update (a distinct's all have, while rows are only added): it lies in the dictionary itself, and only
/// a second one makes a list.</para>
/// <para>A key's updates are those of earlier steps first, then those of the current step in
/// the order they were made (so by iteration). An ordered trace keeps the first part sorted by
/// iteration too, so a reader can walk a key's history forward with a cursor
/// (<see cref="NestedAggregateOp{TIn,TKey,TValue,TAgg,TOut}"/>, <see cref="NestedJoinOp{TKey,TLeft,TRight,TOut}"/>)
/// and find a bound in it by bisection.</para>
/// <para>A history of more than <see cref="Short"/> updates is sorted by iteration in any trace. The end of a step puts the step's
/// updates into it if they are few: it reads only the earlier ones of the iterations the step changed, and moves the others
/// (<see cref="Merge"/>). If they are many, all are added up again (<see cref="AddUp"/>).</para>
/// <para>A trace that ends a step with more than <see cref="TraceBlocksMode.LoopEntries"/> entries moves to blocks, if it was given
/// some: some 45 bytes an entry instead of 125 (docs/design-nested-circuit-optimizations.md). From then on the dictionary holds only
/// the updates of the current step, and for a key the step asks for also what earlier steps left of it, read from the blocks the
/// first time. A key that only gets updates is not read. At the end of the step its updates are written behind the others and the
/// dictionary is empty again.</para>
/// </remarks>
/// <param name="ordered">Whether a key's updates of earlier steps are kept sorted by iteration.</param>
/// <param name="blocks">What holds the trace once it is large, or null.</param>
internal sealed class TimedTrace<TKey, TValue>(bool ordered = false, ITimedBlocks<TKey, TValue>? blocks = null)
    where TKey : notnull
    where TValue : notnull
{
    /// <summary>Up to this many updates are added up by comparing each with those before it.</summary>
    internal const int Short = 8;

    /// <summary>Up to this many keys or updates, what a trace in blocks needs for a step is cleared and used again.</summary>
    private const int Kept = 256;

    /// <summary>Up to this many updates of a step, what adding them to a long history needs lies on the stack.</summary>
    private const int Stacked = 32;

    /// <summary>More than <see cref="Stacked"/> updates of a step are put into a long history only if it has this many times as
    /// many.</summary>
    private const int Few = 256;

    private readonly long _limit = TraceBlocksMode.LoopEntries;
    private Dictionary<TKey, History> _byKey = [];

    // The earlier steps' updates are in blocks, and _byKey holds this step's: behind the earlier ones for the keys of _asked.
    private bool _inBlocks;
    private HashSet<TKey> _asked = [];

    /// <summary>The updates of one key: one in place, more in a list.</summary>
    private struct History
    {
        private TimedEntry<TValue> _one;
        private List<TimedEntry<TValue>>? _more;

        public readonly bool IsEmpty => _more is null ? Z64.IsZero(_one.Weight) : _more.Count == 0;

        [UnscopedRef]
        public readonly ReadOnlySpan<TimedEntry<TValue>> Entries =>
            _more is not null ? CollectionsMarshal.AsSpan(_more) : IsEmpty ? default : new ReadOnlySpan<TimedEntry<TValue>>(in _one);

        /// <summary>Put <paramref name="earlier"/>, the updates of earlier steps as the blocks gave them, before those of the current
        /// step. Whether the list itself was taken over, as a long one is.</summary>
        public bool Prepend(List<TimedEntry<TValue>> earlier, bool ordered)
        {
            Consolidate(earlier, ordered);
            if (earlier.Count == 0)
            {
                return false;
            }

            if (earlier.Count == 1 && IsEmpty)
            {
                _one = earlier[0];
                return false;
            }

            earlier.AddRange(Entries);
            _one = default;
            var whole = earlier.Count > Kept;
            _more = whole ? earlier : [.. earlier];
            return whole;
        }

        public void Add(TimedEntry<TValue> entry)
        {
            if (_more is not null)
            {
                _more.Add(entry);
            }
            else if (IsEmpty)
            {
                _one = entry;
            }
            else
            {
                _more = [_one, entry];
                _one = default;
            }
        }

        /// <summary>Bring the updates of a saved trace, which are added up, into the form <see cref="Fold"/> leaves them in.</summary>
        public readonly void Restored(bool ordered)
        {
            if (_more is null)
            {
                return;
            }

            if (_more.Count > Short)
            {
                foreach (ref var e in CollectionsMarshal.AsSpan(_more))
                {
                    e = Tagged(e);
                }
            }

            if (ordered || _more.Count > Short)
            {
                Sort(_more);
            }
        }

        /// <summary>Add the updates of the current step to those of earlier steps, sorted by iteration if <paramref name="ordered"/>;
        /// how many are left.</summary>
        public int Fold(bool ordered)
        {
            if (_more is null)
            {
                _one = _one with { Current = false };
                return 1;
            }

            Consolidate(_more, ordered, _more.Count > Short ? FirstCurrent(Entries) : 0);
            if (_more.Count == 1)
            {
                _one = _more[0];
                _more = null;
                return 1;
            }

            return _more.Count;
        }
    }

    // The keys updated in the current step, each once: a history ends with an update of the current step from its first one on.
    private readonly List<TKey> _touched = [];
    private List<TimedEntry<TValue>> _read = [];

    // Of the dictionary; in blocks, only those of the current step.
    private long _count;

    /// <summary>Entries held, current and earlier steps.</summary>
    public long Count => _count + (_inBlocks ? blocks!.Entries : 0);

    /// <summary>The resident-bytes estimate of the entries held.</summary>
    public MemoryEstimate Memory => MemoryEstimate.Managed(_count) + (_inBlocks ? blocks!.Memory : default);

    /// <summary>Whether the updates of earlier steps are held in blocks.</summary>
    internal bool InBlocks => _inBlocks;

    /// <summary>Record an update of the current step at <paramref name="iteration"/>.</summary>
    public void Add(TKey key, TValue value, int iteration, Z64 weight)
    {
        if (Z64.IsZero(weight))
        {
            return;
        }

        ref var history = ref CollectionsMarshal.GetValueRefOrAddDefault(_byKey, key, out _);
        var entries = history.Entries;
        if (entries.IsEmpty || !entries[^1].Current)
        {
            _touched.Add(key);
        }

        history.Add(new TimedEntry<TValue>(value, iteration, current: true, weight));
        _count++;
    }

    /// <summary>The updates of <paramref name="key"/>, none when it has none; to be read before the trace changes.</summary>
    public ReadOnlySpan<TimedEntry<TValue>> Get(TKey key)
    {
        if (_inBlocks)
        {
            return Asked(key).Entries;
        }

        ref var history = ref CollectionsMarshal.GetValueRefOrNullRef(_byKey, key);
        return Unsafe.IsNullRef(ref history) ? default : history.Entries;
    }

    /// <summary>The updates of <paramref name="key"/> with those the blocks hold of it, read when the step asks for the first
    /// time.</summary>
    private ref History Asked(TKey key)
    {
        ref var history = ref CollectionsMarshal.GetValueRefOrAddDefault(_byKey, key, out _);
        if (_asked.Add(key))
        {
            blocks!.Read(key, _read);
            if (history.Prepend(_read, ordered))
            {
                _read = [];
            }
            else
            {
                _read.Clear();
            }
        }

        return ref history;
    }

    /// <summary>
    /// End of the outer step: every key updated in it gets its updates consolidated by value and
    /// iteration, all marked as of an earlier step; weights that cancel are dropped.
    /// </summary>
    public void Fold()
    {
        if (_inBlocks)
        {
            WriteStep();
            return;
        }

        FoldStep();
        if (blocks is not null && _count > _limit)
        {
            blocks.Write(Entries());
            _inBlocks = true;
            Forget();
        }
    }

    /// <summary>Add the current step's updates to those of earlier steps in the dictionary.</summary>
    private void FoldStep()
    {
        foreach (var key in _touched)
        {
            ref var history = ref CollectionsMarshal.GetValueRefOrNullRef(_byKey, key);
            _count -= history.Entries.Length;
            var kept = history.Fold(ordered);
            _count += kept;
            if (kept == 0)
            {
                _byKey.Remove(key);
            }
        }

        _touched.Clear();
    }

    /// <summary>Write the current step's updates to the blocks.</summary>
    private void WriteStep()
    {
        var step = new List<NestedTimedEntry<TKey, TValue>>(checked((int)_count));
        foreach (var key in _touched)
        {
            var entries = CollectionsMarshal.GetValueRefOrNullRef(_byKey, key).Entries;
            foreach (var e in entries[FirstCurrent(entries)..])
            {
                step.Add(new(key, e.Value, e.Iteration, e.Weight));
            }
        }

        if (step.Count > 0)
        {
            blocks!.Write(step);
        }

        Forget();
    }

    /// <summary>Empty the dictionary; one that was large is given up, since clearing it costs its size at every step from then on.</summary>
    private void Forget()
    {
        if (_byKey.Count > Kept)
        {
            _byKey = [];
            _asked = [];
        }
        else
        {
            _byKey.Clear();
            _asked.Clear();
        }

        _touched.Clear();
        if (_touched.Capacity > Kept)
        {
            _touched.Capacity = 0;
        }

        _count = 0;
    }

    /// <summary>Where the updates of the current step begin: they are the last ones.</summary>
    private static int FirstCurrent(ReadOnlySpan<TimedEntry<TValue>> entries)
    {
        var first = entries.Length;
        while (first > 0 && entries[first - 1].Current)
        {
            first--;
        }

        return first;
    }

    /// <summary>Add up the updates of <paramref name="list"/> with one value and iteration and mark them as of an earlier step; those
    /// before <paramref name="first"/> were left by a call before, and the others follow in the order of their iterations. Afterwards
    /// they are sorted by iteration if <paramref name="ordered"/> or more than <see cref="Short"/>. The sums are exact: only a total
    /// that fits no weight is an <see cref="OverflowException"/>, in whatever order the updates came.</summary>
    private static void Consolidate(List<TimedEntry<TValue>> list, bool ordered, int first = 0)
    {
        if (list.Count > Short)
        {
            var step = list.Count - first;
            if (first > Short && (step <= Stacked || step <= first / Few))
            {
                Merge(list, first);
            }
            else
            {
                AddUp(list);
                Sort(list);
            }

            return;
        }

        Span<Int128> totals = stackalloc Int128[Short];
        var kept = 0;
        for (var i = 0; i < list.Count; i++)
        {
            var e = list[i] with { Current = false };
            var at = 0;
            while (at < kept && !(list[at].Iteration == e.Iteration && EqualityComparer<TValue>.Default.Equals(list[at].Value, e.Value)))
            {
                at++;
            }

            if (at == kept)
            {
                list[kept] = e;
                totals[kept++] = e.Weight.Value;
            }
            else
            {
                list[at] = e;
                totals[at] += e.Weight.Value;
            }
        }

        var left = 0;
        for (var i = 0; i < kept; i++)
        {
            if (totals[i] != 0)
            {
                list[left++] = list[i] with { Weight = ExactWeights.Narrow(totals[i]) };
            }
        }

        list.RemoveRange(left, list.Count - left);
        if (ordered)
        {
            Sort(list);
        }
    }

    /// <summary>Add up all updates of <paramref name="list"/>, in the order of the first of each.</summary>
    private static void AddUp(List<TimedEntry<TValue>> list)
    {
        var sums = new Dictionary<(TValue, int), Int128>(list.Count);
        foreach (var e in list)
        {
            CollectionsMarshal.GetValueRefOrAddDefault(sums, (e.Value, e.Iteration), out _) += e.Weight.Value;
        }

        list.Clear();
        foreach (var ((value, iteration), total) in sums)
        {
            if (total != 0)
            {
                list.Add(Tagged(new(value, iteration, current: false, ExactWeights.Narrow(total))));
            }
        }
    }

    private static TimedEntry<TValue> Tagged(TimedEntry<TValue> e) => e with { Tag = (byte)((uint)e.Value.GetHashCode() % 64) };

    /// <summary>Sort by iteration; the updates of one iteration stay in the order they are in, so that a reader goes through memory
    /// in the order in which their values were made.</summary>
    private static void Sort(List<TimedEntry<TValue>> list)
    {
        var all = CollectionsMarshal.AsSpan(list);
        var second = RunEnd(all, 0);
        if (second == all.Length)
        {
            return;
        }

        if (RunEnd(all, second) < all.Length)
        {
            var order = new ulong[all.Length];
            for (var i = 0; i < order.Length; i++)
            {
                order[i] = ((ulong)(uint)all[i].Iteration << 32) | (uint)i;
            }

            Array.Sort(order);
            var unsorted = all.ToArray();
            for (var i = 0; i < order.Length; i++)
            {
                all[i] = unsorted[(int)(uint)order[i]];
            }

            return;
        }

        // Two runs, the earlier steps' updates and this step's: merged from the back, the second one copied out first.
        var tail = all[second..].ToArray();
        int e = second - 1, t = tail.Length - 1;
        for (var to = all.Length - 1; t >= 0; to--)
        {
            all[to] = e >= 0 && all[e].Iteration > tail[t].Iteration ? all[e--] : tail[t--];
        }
    }

    /// <summary>The end of the updates from <paramref name="from"/> on that are sorted by iteration.</summary>
    private static int RunEnd(ReadOnlySpan<TimedEntry<TValue>> entries, int from)
    {
        do
        {
            from++;
        }
        while (from < entries.Length && entries[from - 1].Iteration <= entries[from].Iteration);

        return Math.Min(from, entries.Length);
    }

    /// <summary>Add the updates from <paramref name="first"/> on to the long history before them. Both are sorted by iteration, and the
    /// history holds a value once an iteration.</summary>
    /// <remarks>An update that adds to an earlier one changes its weight or takes it out; any other goes behind those of its iteration.
    /// The earlier ones of an iteration are gone through in turn, those that may be one of the step's looked up among these by hash
    /// code, until all of these are found. Sorted by hash code the earlier ones could be searched, but a reader of the history would
    /// then go through memory at random (docs/design-nested-circuit-optimizations.md).</remarks>
    private static void Merge(List<TimedEntry<TValue>> list, int first)
    {
        var all = CollectionsMarshal.AsSpan(list);
        var earlier = all[..first];
        var step = all[first..];
        var n = step.Length;

        // The step's updates by iteration and hash code: a rank and where the update lies. With their tag they are of an earlier step.
        // And the edits: twice the place in the earlier ones, and one more if the update there is taken out.
        Span<ulong> ranks = n <= Stacked ? stackalloc ulong[Stacked] : new ulong[n];
        Span<int> places = n <= Stacked ? stackalloc int[Stacked] : new int[n];
        Span<int> edits = n <= Stacked ? stackalloc int[Stacked] : new int[n];
        ranks = ranks[..n];
        places = places[..n];
        for (var i = 0; i < n; i++)
        {
            ranks[i] = Rank(step[i].Iteration, step[i].Value);
            places[i] = i;
            step[i] = Tagged(step[i]);
        }

        ranks.Sort(places);
        int put = 0, edited = 0, to = 0;
        for (int i = 0, end = 0; i < n; i = end)
        {
            // The step's updates of one iteration, and their ranks: both are sorted by iteration.
            var iteration = step[i].Iteration;
            while (end < n && step[end].Iteration == iteration)
            {
                end++;
            }

            ulong tags = 0;
            foreach (var rank in ranks[i..end])
            {
                tags |= 1UL << (int)(rank % 64);
            }

            var from = Reaching(earlier, to, iteration);
            to = Reaching(earlier, from, iteration + 1);
            for (var left = end - i; from < to && left > 0; from++)
            {
                if ((tags & (1UL << earlier[from].Tag)) == 0)
                {
                    continue;
                }

                var rank = Rank(iteration, earlier[from].Value);
                var same = i + AtLeast(ranks[i..end], rank);
                if (same == end || ranks[same] != rank)
                {
                    continue;
                }

                Int128 total = earlier[from].Weight.Value;
                if (Take(step, ranks[same..end], places[same..end], earlier[from].Value, ref total) is var taken and > 0)
                {
                    left -= taken;
                    if (total != 0)
                    {
                        earlier[from] = earlier[from] with { Weight = ExactWeights.Narrow(total) };
                    }
                    else
                    {
                        edits[edited++] = (2 * from) + 1;
                    }
                }
            }

            // The others, added up among themselves: what is left of a value goes where its first update found lay.
            for (var k = i; k + 1 < end; k++)
            {
                if (ranks[k + 1] == ranks[k] && step[places[k]] is var e && !Z64.IsZero(e.Weight))
                {
                    Int128 total = 0;
                    Take(step, ranks[k..end], places[k..end], e.Value, ref total);
                    step[places[k]] = e with { Weight = ExactWeights.Narrow(total) };
                }
            }

            for (var k = i; k < end; k++)
            {
                if (!Z64.IsZero(step[k].Weight))
                {
                    step[put++] = step[k];
                    edits[edited++] = 2 * to;
                }
            }
        }

        Edit(all, first, step[..put].ToArray(), edits[..edited]);
        CollectionsMarshal.SetCount(list, first + put - (edited - put));
    }

    private static ulong Rank(int iteration, TValue value) => ((ulong)(uint)iteration << 32) | (uint)value.GetHashCode();

    /// <summary>The first of <paramref name="ranks"/>, which are sorted, that is not below <paramref name="rank"/>.</summary>
    private static int AtLeast(ReadOnlySpan<ulong> ranks, ulong rank)
    {
        int from = 0, to = ranks.Length;
        while (from < to)
        {
            var mid = (from + to) >>> 1;
            if (ranks[mid] < rank)
            {
                from = mid + 1;
            }
            else
            {
                to = mid;
            }
        }

        return from;
    }

    /// <summary>Add the weights of the updates of <paramref name="value"/> under the first of <paramref name="ranks"/> to
    /// <paramref name="total"/> and set them to 0; how many there were.</summary>
    private static int Take(
        Span<TimedEntry<TValue>> step, ReadOnlySpan<ulong> ranks, ReadOnlySpan<int> places, TValue value, ref Int128 total)
    {
        var taken = 0;
        for (var k = 0; k < ranks.Length && ranks[k] == ranks[0]; k++)
        {
            ref var e = ref step[places[k]];
            if (!Z64.IsZero(e.Weight) && EqualityComparer<TValue>.Default.Equals(e.Value, value))
            {
                total += e.Weight.Value;
                e = e with { Weight = Z64.Zero };
                taken++;
            }
        }

        return taken;
    }

    /// <summary>Make the edits <see cref="Merge"/> found in the first <paramref name="first"/> updates of <paramref name="all"/>.</summary>
    /// <remarks>What lies between two edits moves by the updates put in before it less those taken out. What moves to the front goes
    /// first, from the front on; then what moves to the back, from the back on: so nothing is written over before it has
    /// moved.</remarks>
    private static void Edit(Span<TimedEntry<TValue>> all, int first, TimedEntry<TValue>[] put, ReadOnlySpan<int> edits)
    {
        int start = 0, by = 0;
        for (var k = 0; k <= edits.Length; k++)
        {
            var end = k < edits.Length ? edits[k] / 2 : first;
            if (by < 0)
            {
                all[start..end].CopyTo(all[(start + by)..]);
            }

            if (k < edits.Length)
            {
                var takenOut = edits[k] % 2;
                start = end + takenOut;
                by += 1 - (2 * takenOut);
            }
        }

        var left = put.Length;
        for (int k = edits.Length, end = first; k >= 0; k--)
        {
            var takenOut = k > 0 ? edits[k - 1] % 2 : 0;
            start = k > 0 ? (edits[k - 1] / 2) + takenOut : 0;
            if (by > 0)
            {
                all[start..end].CopyTo(all[(start + by)..]);
            }

            if (k > 0)
            {
                end = start - takenOut;
                by -= 1 - (2 * takenOut);
                if (takenOut == 0)
                {
                    all[end + by] = put[--left];
                }
            }
        }
    }

    /// <summary>The first of <paramref name="entries"/> from <paramref name="from"/> on at <paramref name="iteration"/> or
    /// later.</summary>
    private static int Reaching(ReadOnlySpan<TimedEntry<TValue>> entries, int from, int iteration)
    {
        // In steps twice as long each time, then by bisection of the last one: what is near is found soon.
        var to = from;
        for (var by = 1; to < entries.Length && entries[to].Iteration < iteration; by *= 2)
        {
            from = to + 1;
            to += by;
        }

        to = Math.Min(to, entries.Length);
        while (from < to)
        {
            var mid = (from + to) >>> 1;
            if (entries[mid].Iteration < iteration)
            {
                from = mid + 1;
            }
            else
            {
                to = mid;
            }
        }

        return from;
    }

    /// <summary>Save the trace, between outer steps: its blocks as they are, else its entries.</summary>
    public ValueTask SaveAsync(
        INestedKeyedCodec<TKey, TValue> codec, ISnapshotWriter writer, string fileName, CancellationToken cancellationToken) =>
        _inBlocks && (codec as INestedBlockCodec)?.Blocks is { } blockCodec
            ? blocks!.SaveAsync(blockCodec, writer, fileName, cancellationToken)
            : codec.SaveAsync(writer, fileName, Entries(), cancellationToken);

    /// <summary>Replace the trace by what <see cref="SaveAsync"/> wrote, whichever way it was held then: it stays in the file's blocks
    /// if it is large.</summary>
    public async ValueTask LoadAsync(
        INestedKeyedCodec<TKey, TValue> codec, ISnapshotReader reader, string fileName, CancellationToken cancellationToken)
    {
        if (blocks is null || (codec as INestedBlockCodec)?.Blocks is not { } blockCodec)
        {
            Restore(await codec.LoadAsync(reader, fileName, cancellationToken).ConfigureAwait(false));
            return;
        }

        await blocks.LoadAsync(blockCodec, reader, fileName, cancellationToken).ConfigureAwait(false);
        if (blocks.Entries <= _limit)
        {
            Restore(blocks.All());
        }
        else
        {
            Forget();
            _inBlocks = true;
        }
    }

    /// <summary>
    /// Every entry, for a snapshot. Between outer steps all of them are of earlier steps and
    /// consolidated by value and iteration, so the list is the trace.
    /// </summary>
    public List<NestedTimedEntry<TKey, TValue>> Entries()
    {
        if (_touched.Count != 0)
        {
            throw new InvalidOperationException("a nested trace is saved between outer steps only");
        }

        if (_inBlocks)
        {
            return blocks!.All();
        }

        var entries = new List<NestedTimedEntry<TKey, TValue>>(checked((int)_count));
        foreach (var (key, history) in _byKey)
        {
            foreach (var e in history.Entries)
            {
                entries.Add(new(key, e.Value, e.Iteration, e.Weight));
            }
        }

        return entries;
    }

    /// <summary>Replace the trace by <paramref name="entries"/>, all of earlier steps and added up, as a trace is saved (a
    /// restore).</summary>
    public void Restore(IEnumerable<NestedTimedEntry<TKey, TValue>> entries)
    {
        Forget();
        blocks?.Clear();
        _inBlocks = false;
        foreach (var (key, value, iteration, weight) in entries)
        {
            if (iteration < 0)
            {
                throw new InvalidDataException($"a nested trace entry at iteration {iteration}");
            }

            if (!Z64.IsZero(weight))
            {
                CollectionsMarshal.GetValueRefOrAddDefault(_byKey, key, out _).Add(new(value, iteration, current: false, weight));
                _count++;
            }
        }

        foreach (var history in _byKey.Values)
        {
            history.Restored(ordered);
        }
    }

    /// <summary>
    /// The earliest iteration after <paramref name="iteration"/> at which <paramref name="entries"/>
    /// hold an update, or <see cref="int.MaxValue"/>. Only updates of earlier steps can lie there.
    /// </summary>
    public static int NextAfter(ReadOnlySpan<TimedEntry<TValue>> entries, int iteration)
    {
        var next = int.MaxValue;
        foreach (var e in entries)
        {
            if (e.Iteration > iteration && e.Iteration < next)
            {
                next = e.Iteration;
            }
        }

        return next;
    }
}

/// <summary>Per future iteration, a set of keys to re-evaluate then (Feldera's keys of interest).</summary>
internal sealed class KeysOfInterest<TKey>
    where TKey : notnull
{
    private readonly SortedDictionary<int, HashSet<TKey>> _byIteration = [];

    public int Next => _byIteration.Count == 0 ? int.MaxValue : _byIteration.Keys.First();

    public void Schedule(int iteration, TKey key)
    {
        if (iteration == int.MaxValue)
        {
            return;
        }

        if (!_byIteration.TryGetValue(iteration, out var keys))
        {
            _byIteration[iteration] = keys = [];
        }

        keys.Add(key);
    }

    /// <summary>The keys scheduled at <paramref name="iteration"/>, removed from the schedule.</summary>
    public HashSet<TKey>? Take(int iteration) => _byIteration.Take(iteration, out var keys) ? keys : null;

    public void Clear() => _byIteration.Clear();

    public void EnsureEmpty(string op)
    {
        if (_byIteration.Count != 0)
        {
            throw new InvalidOperationException($"{op}: keys scheduled past the end of the outer step");
        }
    }
}

internal static class SortedDictionaryExtensions
{
    /// <summary>Remove <paramref name="key"/>, returning its value when it was present.</summary>
    public static bool Take<TKey, TValue>(
        this SortedDictionary<TKey, TValue> dictionary,
        TKey key,
        [MaybeNullWhen(false)] out TValue value)
        where TKey : notnull
    {
        if (dictionary.TryGetValue(key, out value))
        {
            dictionary.Remove(key);
            return true;
        }

        return false;
    }
}
