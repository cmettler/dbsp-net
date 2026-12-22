// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Core.Collections;

/// <summary>Where an item of an <see cref="OrderedRun{T}"/> stands relative to a sought place.</summary>
internal interface IRunProbe<in T>
{
    /// <summary>Negative when <paramref name="item"/> comes before the sought place, zero at it, positive after.</summary>
    int Compare(T item);
}

/// <summary>A place in an <see cref="OrderedRun{T}"/>: a chunk and an index in it. A change to the run
/// invalidates every place taken before it.</summary>
internal readonly record struct RunPosition(int Chunk, int Index)
{
    /// <summary>Whether this place comes before <paramref name="other"/> in the same run.</summary>
    public bool Precedes(RunPosition other) => Chunk < other.Chunk || (Chunk == other.Chunk && Index < other.Index);
}

/// <summary>
/// A sorted sequence, kept in chunks of at most <see cref="MaxChunk"/> items (docs/design-asof-join.md, the
/// state): a small run is one array, a large one a list of chunks found by binary search over their last
/// items. A lookup is O(log n); an insert or a removal moves at most one chunk, so a change in the middle of
/// a large run does not move the whole run, and appending is amortized O(1). The order is the caller's: it
/// inserts at the place its probe finds. The ASOF join (<c>AsofJoinOp</c>) keeps each key's rows of each side
/// in one.
/// </summary>
internal sealed class OrderedRun<T>
{
    /// <summary>The most items a chunk holds; a full chunk splits in two halves.</summary>
    internal const int MaxChunk = 512;

    // A first chunk of one item, grown by doubling: many keys of an ASOF join hold one row a side.
    private const int FirstCapacity = 1;

    // The chunks and their item counts, in plain arrays rather than two lists: a key of the ASOF join holds two
    // runs, mostly of one chunk, and two list objects per run were most of a small key's state
    // (docs/design-asof-join.md, the state).
    private T[][] _chunks = [];
    private int[] _counts = [];
    private int _chunkCount;

    /// <summary>The items held.</summary>
    public int Count { get; private set; }

    /// <summary>The place after the last item.</summary>
    public RunPosition End => new(_chunkCount, 0);

    /// <summary>The first item's place, or <see cref="End"/> when empty.</summary>
    public RunPosition Start => new(0, 0);

    /// <summary>Whether <paramref name="p"/> is past the last item.</summary>
    public bool IsEnd(RunPosition p) => p.Chunk >= _chunkCount;

    /// <summary>The item at <paramref name="p"/>, by reference.</summary>
    public ref T At(RunPosition p) => ref _chunks[p.Chunk][p.Index];

    /// <summary>The first item at or after the sought place (<c>Compare ≥ 0</c>), or <see cref="End"/>.</summary>
    public RunPosition LowerBound<TProbe>(in TProbe probe)
        where TProbe : struct, IRunProbe<T> => Bound(probe, strict: false);

    /// <summary>The first item after the sought place (<c>Compare &gt; 0</c>), or <see cref="End"/>.</summary>
    public RunPosition UpperBound<TProbe>(in TProbe probe)
        where TProbe : struct, IRunProbe<T> => Bound(probe, strict: true);

    /// <summary>Move <paramref name="p"/> to the next item (or <see cref="End"/>).</summary>
    public void Next(ref RunPosition p)
    {
        var index = p.Index + 1;
        p = index < _counts[p.Chunk] ? new RunPosition(p.Chunk, index) : new RunPosition(p.Chunk + 1, 0);
    }

    /// <summary>Move <paramref name="p"/> to the item before it; false (and <paramref name="p"/> unchanged) at the first.</summary>
    public bool TryPrevious(ref RunPosition p)
    {
        if (p.Index > 0)
        {
            p = new RunPosition(p.Chunk, p.Index - 1);
            return true;
        }

        if (p.Chunk == 0)
        {
            return false;
        }

        var chunk = p.Chunk - 1;
        p = new RunPosition(chunk, _counts[chunk] - 1);
        return true;
    }

    /// <summary>Insert <paramref name="item"/> before the item at <paramref name="p"/> (at the end for
    /// <see cref="End"/>). The caller keeps the order.</summary>
    public void InsertAt(RunPosition p, T item)
    {
        if (_chunkCount == 0)
        {
            InsertChunk(0, new T[FirstCapacity], 0);
            p = new RunPosition(0, 0);
        }
        else if (p.Chunk >= _chunkCount)
        {
            // At the end: into the last chunk.
            var last = _chunkCount - 1;
            p = new RunPosition(last, _counts[last]);
        }

        var count = _counts[p.Chunk];
        if (count == MaxChunk)
        {
            // Split the full chunk in two halves, then insert into the half the place falls in.
            var half = MaxChunk / 2;
            var right = new T[MaxChunk];
            Array.Copy(_chunks[p.Chunk], half, right, 0, MaxChunk - half);
            Array.Clear(_chunks[p.Chunk], half, MaxChunk - half);
            _counts[p.Chunk] = half;
            InsertChunk(p.Chunk + 1, right, MaxChunk - half);
            p = p.Index <= half ? p : new RunPosition(p.Chunk + 1, p.Index - half);
            count = _counts[p.Chunk];
        }

        var items = _chunks[p.Chunk];
        if (count == items.Length)
        {
            var grown = new T[Math.Min(MaxChunk, items.Length * 2)];
            Array.Copy(items, grown, count);
            _chunks[p.Chunk] = items = grown;
        }

        Array.Copy(items, p.Index, items, p.Index + 1, count - p.Index);
        items[p.Index] = item;
        _counts[p.Chunk] = count + 1;
        Count++;
    }

    /// <summary>Remove the item at <paramref name="p"/>; an emptied chunk goes.</summary>
    public void RemoveAt(RunPosition p)
    {
        var items = _chunks[p.Chunk];
        var count = _counts[p.Chunk] - 1;
        Array.Copy(items, p.Index + 1, items, p.Index, count - p.Index);
        items[count] = default!;
        Count--;
        if (count == 0)
        {
            _chunkCount--;
            Array.Copy(_chunks, p.Chunk + 1, _chunks, p.Chunk, _chunkCount - p.Chunk);
            Array.Copy(_counts, p.Chunk + 1, _counts, p.Chunk, _chunkCount - p.Chunk);
            _chunks[_chunkCount] = null!;
        }
        else
        {
            _counts[p.Chunk] = count;
        }
    }

    /// <summary>Every item, in order.</summary>
    public IEnumerable<T> Items()
    {
        for (var c = 0; c < _chunkCount; c++)
        {
            var items = _chunks[c];
            var count = _counts[c];
            for (var i = 0; i < count; i++)
            {
                yield return items[i];
            }
        }
    }

    /// <summary>The slots allocated, held items or not: the state's managed size.</summary>
    public long Capacity
    {
        get
        {
            long capacity = 0;
            for (var c = 0; c < _chunkCount; c++)
            {
                capacity += _chunks[c].Length;
            }

            return capacity;
        }
    }

    // The first item whose Compare is ≥ 0 (strict: > 0): the first chunk whose last item qualifies, then
    // the first item in it that does.
    private RunPosition Bound<TProbe>(in TProbe probe, bool strict)
        where TProbe : struct, IRunProbe<T>
    {
        int lo = 0, hi = _chunkCount;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Qualifies(probe.Compare(_chunks[mid][_counts[mid] - 1]), strict))
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        if (lo == _chunkCount)
        {
            return End;
        }

        var items = _chunks[lo];
        int a = 0, b = _counts[lo] - 1;
        while (a < b)
        {
            var mid = (a + b) >>> 1;
            if (Qualifies(probe.Compare(items[mid]), strict))
            {
                b = mid;
            }
            else
            {
                a = mid + 1;
            }
        }

        return new RunPosition(lo, a);
    }

    private static bool Qualifies(int c, bool strict) => strict ? c > 0 : c >= 0;

    // A chunk of `count` items at `index`, the arrays grown by doubling (a run of one chunk holds arrays of one).
    private void InsertChunk(int index, T[] items, int count)
    {
        if (_chunkCount == _chunks.Length)
        {
            var capacity = Math.Max(1, _chunkCount * 2);
            Array.Resize(ref _chunks, capacity);
            Array.Resize(ref _counts, capacity);
        }

        Array.Copy(_chunks, index, _chunks, index + 1, _chunkCount - index);
        Array.Copy(_counts, index, _counts, index + 1, _chunkCount - index);
        _chunks[index] = items;
        _counts[index] = count;
        _chunkCount++;
    }
}
