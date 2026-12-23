// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// The rows in flight of one variable of a trampoline between two ticks of its inner circuit: what the
/// circuit has produced and not been fed yet.
/// </summary>
internal interface ITrampolinePending<TRow>
    where TRow : notnull
{
    /// <summary>The stage the next <see cref="Take"/> at this worker would feed; <see cref="None"/> when
    /// nothing is in flight.</summary>
    long Next { get; }

    /// <summary>Rows held now.</summary>
    long Count { get; }

    /// <summary>Add a tick's output. <paramref name="after"/> is what the tick was fed at
    /// (<see cref="long.MinValue"/>: the imports' tick).</summary>
    void Add(ZSet<TRow, Z64> rows, long after);

    /// <summary>The rows to feed at <paramref name="stage"/>, the least <see cref="Next"/> over the
    /// workers; empty when this one holds none for it.</summary>
    ZSet<TRow, Z64> Take(long stage);

    /// <summary>Drop everything (a failed step, a restore).</summary>
    void Clear();
}

/// <summary>What the implementations share.</summary>
internal static class TrampolinePending
{
    /// <summary>Nothing in flight.</summary>
    public const long None = long.MaxValue;
}

/// <summary>
/// Rows in flight by stage (the rounds mode, docs/design-trampoline.md): a row waits until every
/// smaller stage has been fed, so that what a stage is fed is complete and consolidated.
/// </summary>
internal sealed class StagedPending<TRow>(Func<TRow, long> stageOf, Func<object?> format) : ITrampolinePending<TRow>
    where TRow : notnull
{
    // One stage's rows: a tick's output as it came while it is the only one (nearly always, since a
    // tick at round r mostly writes round r + 1), a builder once a second one joins it.
    private sealed class Stage
    {
        public ZSet<TRow, Z64>? Whole;
        public ZSetBuilder<TRow, Z64>? Merged;

        public long Count => Whole?.Count ?? Merged!.Count;
    }

    private readonly SortedDictionary<long, Stage> _stages = [];

    public long Next
    {
        get
        {
            // The enumerator of an ordered dictionary starts at its least key.
            foreach (var (stage, _) in _stages)
            {
                return stage;
            }

            return TrampolinePending.None;
        }
    }

    public long Count
    {
        get
        {
            long count = 0;
            foreach (var (_, stage) in _stages)
            {
                count += stage.Count;
            }

            return count;
        }
    }

    public void Add(ZSet<TRow, Z64> rows, long after)
    {
        if (rows.IsEmpty)
        {
            return;
        }

        if (Uniform(rows) is { } only)
        {
            Check(only, after);
            if (!_stages.TryGetValue(only, out var there))
            {
                _stages[only] = new Stage { Whole = rows };
                return;
            }

            var into = Builder(there, rows.Count);
            foreach (var (row, weight) in rows)
            {
                into.Add(row, weight);
            }

            return;
        }

        var current = long.MinValue;
        ZSetBuilder<TRow, Z64>? builder = null;
        foreach (var (row, weight) in rows)
        {
            var stage = stageOf(row);
            if (builder is null || stage != current)
            {
                Check(stage, after);
                if (!_stages.TryGetValue(stage, out var there))
                {
                    _stages[stage] = there = new Stage { Merged = DeltaSpill.For<TRow, Z64>(format(), 0) };
                }

                builder = Builder(there, 0);
                current = stage;
            }

            builder.Add(row, weight);
        }
    }

    public ZSet<TRow, Z64> Take(long stage)
    {
        if (!_stages.Remove(stage, out var there))
        {
            return ZSet<TRow, Z64>.Empty;
        }

        return there.Whole ?? there.Merged!.Build();
    }

    public void Clear() => _stages.Clear();

    private ZSetBuilder<TRow, Z64> Builder(Stage stage, int more)
    {
        if (stage.Merged is { } merged)
        {
            return merged;
        }

        var whole = stage.Whole!;
        merged = DeltaSpill.For<TRow, Z64>(format(), whole.Count + more);
        foreach (var (row, weight) in whole)
        {
            merged.Add(row, weight);
        }

        stage.Whole = null;
        return stage.Merged = merged;
    }

    // The stage every row has, or null when they differ.
    private long? Uniform(ZSet<TRow, Z64> rows)
    {
        long? only = null;
        foreach (var (row, _) in rows)
        {
            var stage = stageOf(row);
            if (only is { } o && o != stage)
            {
                return null;
            }

            only = stage;
        }

        return only;
    }

    // The mode rests on this: a row written while stage s was fed belongs to a later stage. A plan that
    // breaks it would silently give rows a stage already closed.
    private static void Check(long stage, long after)
    {
        if (stage <= after || stage == TrampolinePending.None)
        {
            throw new InvalidOperationException(
                $"internal: a trampoline fed at stage {after} produced a row of stage {stage}; every way round the loop has to raise the stage");
        }
    }
}

/// <summary>
/// Rows in flight without a stage (the linear mode, docs/design-trampoline.md): the order of feeding does
/// not change the sum, so it is chosen for memory. As long as a tick can take everything, it does (breadth
/// first: rows that meet are fed as one); past <c>tickRows</c> a tick takes the newest block only (depth
/// first), which keeps what is in flight to a block per hop, not a whole round.
/// </summary>
/// <remarks>The stage of a block is the hops its rows have made; it serves the limit only.</remarks>
internal sealed class LinearPending<TRow>(int tickRows, Func<object?> format) : ITrampolinePending<TRow>
    where TRow : notnull
{
    private readonly Stack<(ZSet<TRow, Z64> Rows, long Hops)> _blocks = [];
    private long _count;
    private long _fedHops;

    public long Next => _blocks.Count == 0 ? TrampolinePending.None : 0;

    public long Count => _count;

    /// <summary>The most hops a row in flight has made.</summary>
    public long Hops { get; private set; }

    public void Add(ZSet<TRow, Z64> rows, long after)
    {
        if (rows.IsEmpty)
        {
            return;
        }

        var hops = after == long.MinValue ? 0 : _fedHops + 1;
        Hops = Math.Max(Hops, hops);
        _count += rows.Count;
        if (rows.Count <= tickRows)
        {
            _blocks.Push((rows, hops));
            return;
        }

        var block = new ZSetBuilder<TRow, Z64>(tickRows);
        var inBlock = 0;
        foreach (var (row, weight) in rows)
        {
            block.Add(row, weight);
            if (++inBlock == tickRows)
            {
                _blocks.Push((block.Build(), hops));
                block = new ZSetBuilder<TRow, Z64>(tickRows);
                inBlock = 0;
            }
        }

        if (inBlock > 0)
        {
            _blocks.Push((block.Build(), hops));
        }
    }

    public ZSet<TRow, Z64> Take(long stage)
    {
        if (_blocks.Count == 0)
        {
            return ZSet<TRow, Z64>.Empty;
        }

        if (_blocks.Count == 1 || _count > tickRows)
        {
            var (rows, hops) = _blocks.Pop();
            _count -= rows.Count;
            _fedHops = hops;
            return rows;
        }

        var all = DeltaSpill.For<TRow, Z64>(format(), (int)_count);
        _fedHops = 0;
        while (_blocks.TryPop(out var block))
        {
            foreach (var (row, weight) in block.Rows)
            {
                all.Add(row, weight);
            }

            _fedHops = Math.Max(_fedHops, block.Hops);
        }

        _count = 0;
        return all.Build();
    }

    public void Clear()
    {
        _blocks.Clear();
        _count = 0;
        _fedHops = 0;
        Hops = 0;
    }
}
