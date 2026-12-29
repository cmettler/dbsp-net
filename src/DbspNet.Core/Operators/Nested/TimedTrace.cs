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
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TimedEntry<TValue>(TValue Value, int Iteration, bool Current, Z64 Weight);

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
    private static readonly Comparison<TimedEntry<TValue>> ByIteration = (a, b) => a.Iteration.CompareTo(b.Iteration);

    /// <summary>Up to this many updates are added up by comparing each with those before it, not in a dictionary.</summary>
    internal const int Short = 8;

    /// <summary>Up to this many keys or updates, what a trace in blocks needs for a step is cleared and used again.</summary>
    private const int Kept = 256;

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
            Consolidate(earlier);
            if (earlier.Count == 0)
            {
                return false;
            }

            if (earlier.Count == 1 && IsEmpty)
            {
                _one = earlier[0];
                return false;
            }

            if (ordered && !IsSorted(earlier))
            {
                earlier.Sort(ByIteration);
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

        /// <summary>Consolidate the updates as of earlier steps, and sort them by iteration if <paramref name="ordered"/>; how many
        /// are left.</summary>
        public int Fold(bool ordered)
        {
            if (_more is null)
            {
                _one = _one with { Current = false };
                return 1;
            }

            Consolidate(_more);
            if (_more.Count == 1)
            {
                _one = _more[0];
                _more = null;
                return 1;
            }

            if (ordered && _more.Count > 0)
            {
                SortByIteration(_more);
            }

            return _more.Count;
        }

        /// <summary>Sort the updates by iteration, in whatever order they came.</summary>
        public readonly void Sort() => _more?.Sort(ByIteration);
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

        history.Add(new TimedEntry<TValue>(value, iteration, Current: true, weight));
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
        if (blocks is not null && _count > _limit)
        {
            blocks.Write(Entries());
            _inBlocks = true;
            Forget();
        }
    }

    /// <summary>Write the current step's updates to the blocks.</summary>
    private void WriteStep()
    {
        var step = new List<NestedTimedEntry<TKey, TValue>>(checked((int)_count));
        foreach (var key in _touched)
        {
            var entries = CollectionsMarshal.GetValueRefOrNullRef(_byKey, key).Entries;
            var first = entries.Length;
            while (first > 0 && entries[first - 1].Current)
            {
                first--;
            }

            foreach (var e in entries[first..])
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

    /// <summary>Add up the updates of <paramref name="list"/> with one value and iteration, in the order of the first of each, and mark
    /// them as of an earlier step. The sums are exact: only a total that fits no weight is an <see cref="OverflowException"/>, in
    /// whatever order the updates came.</summary>
    private static void Consolidate(List<TimedEntry<TValue>> list)
    {
        if (list.Count <= Short)
        {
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
            return;
        }

        var sums = new Dictionary<(TValue, int), Int128>(list.Count);
        foreach (var e in list)
        {
            ref var w = ref CollectionsMarshal.GetValueRefOrAddDefault(sums, (e.Value, e.Iteration), out _);
            w += e.Weight.Value;
        }

        list.Clear();
        foreach (var ((value, iteration), w) in sums)
        {
            if (w != 0)
            {
                list.Add(new TimedEntry<TValue>(value, iteration, Current: false, ExactWeights.Narrow(w)));
            }
        }
    }

    private static bool IsSorted(List<TimedEntry<TValue>> list)
    {
        for (var i = 1; i < list.Count; i++)
        {
            if (list[i - 1].Iteration > list[i].Iteration)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Sort a folded key's updates by iteration. Consolidated in the order they were held, they are at
    /// most two sorted runs, the earlier steps' and this step's: those are merged in one pass, so a
    /// key with a long history does not pay a sort for each step that touches it.
    /// </summary>
    private static void SortByIteration(List<TimedEntry<TValue>> list)
    {
        var split = 1;
        while (split < list.Count && list[split - 1].Iteration <= list[split].Iteration)
        {
            split++;
        }

        if (split >= list.Count)
        {
            return;
        }

        // Merge [0, split) and [split, Count) from the back, the second run copied out first.
        var tail = list.GetRange(split, list.Count - split);
        int i = split - 1, t = tail.Count - 1, to = list.Count - 1;
        while (t >= 0)
        {
            if (i >= 0 && list[i].Iteration > tail[t].Iteration)
            {
                list[to--] = list[i--];
            }
            else
            {
                list[to--] = tail[t--];
            }
        }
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

    /// <summary>Replace the trace by <paramref name="entries"/>, all of earlier steps (a restore).</summary>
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

            if (Z64.IsZero(weight))
            {
                continue;
            }

            CollectionsMarshal.GetValueRefOrAddDefault(_byKey, key, out _).Add(new TimedEntry<TValue>(value, iteration, Current: false, weight));
            _count++;
        }

        if (ordered)
        {
            foreach (var history in _byKey.Values)
            {
                history.Sort();
            }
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
