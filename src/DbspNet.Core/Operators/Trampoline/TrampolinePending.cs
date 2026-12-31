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
    /// <summary>The stage this worker would feed next, of the stages here the least;
    /// <see cref="TrampolinePending.None"/> when nothing is in flight.</summary>
    long Next { get; }

    /// <summary>Rows held now.</summary>
    long Count { get; }

    /// <summary>The rows <see cref="Take"/> would give for <paramref name="stage"/>, or somewhat more.</summary>
    long RowsAt(long stage);

    /// <summary>Add a tick's output. <paramref name="after"/> is what the tick was fed at
    /// (<see cref="long.MinValue"/>: the imports' tick).</summary>
    void Add(ZSet<TRow, Z64> rows, long after);

    /// <summary>Drop the stages whose rows have cancelled to nothing. <see cref="Next"/> does so where it can see it
    /// for nothing; rows held in blocks are summed for it.</summary>
    void DropEmpty();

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

        // Zero only if there is nothing; of rows in blocks at most so many.
        public long Count => Whole?.Count ?? Merged!.Count;
    }

    private readonly SortedDictionary<long, Stage> _stages = [];

    public long Next
    {
        get
        {
            while (true)
            {
                // The enumerator of an ordered dictionary starts at its least key.
                var least = TrampolinePending.None;
                foreach (var (stage, rows) in _stages)
                {
                    if (rows.Count > 0)
                    {
                        return stage;
                    }

                    // What one tick wrote another has taken back.
                    least = stage;
                    break;
                }

                if (!_stages.Remove(least))
                {
                    return TrampolinePending.None;
                }
            }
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

    public long RowsAt(long stage) => _stages.TryGetValue(stage, out var there) ? there.Count : 0;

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

    public void DropEmpty()
    {
        foreach (var stage in _stages.Values)
        {
            if (stage.Merged is { } merged)
            {
                (stage.Whole, stage.Merged) = (merged.Build(), null);
            }
        }

        foreach (var stage in _stages.Where(s => s.Value.Whole!.IsEmpty).Select(s => s.Key).ToList())
        {
            _stages.Remove(stage);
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
/// Rows in flight that a tick may take in any order (the linear mode, docs/design-trampoline.md): the order does
/// not change the sum, so it is chosen for memory. The rows that have gone round most often go first, at most
/// <c>tickRows</c> of them a tick. While a round fits into a tick this is round by round; past that it keeps a
/// block or so per round in flight, not a whole round.
/// </summary>
/// <remarks>The stage of a row is how often it has gone round, negated, so that the least stage is the deepest.
/// A tick that feeds it writes rows one deeper, so the blocks lie on the stack in the order of their stages.</remarks>
internal sealed class LinearPending<TRow>(int tickRows, Func<object?> format) : ITrampolinePending<TRow>
    where TRow : notnull
{
    private readonly Stack<(ZSet<TRow, Z64> Rows, long Stage)> _blocks = [];

    public long Next => _blocks.TryPeek(out var deepest) ? deepest.Stage : TrampolinePending.None;

    public long Count { get; private set; }

    public long RowsAt(long stage)
    {
        long rows = 0;
        foreach (var block in _blocks)
        {
            if (block.Stage != stage || rows >= tickRows)
            {
                break;
            }

            rows += block.Rows.Count;
        }

        return Math.Min(rows, tickRows);
    }

    public void Add(ZSet<TRow, Z64> rows, long after)
    {
        if (rows.IsEmpty)
        {
            return;
        }

        var stage = after == long.MinValue ? 0 : after - 1;
        Count += rows.Count;
        if (rows.Count <= tickRows)
        {
            _blocks.Push((rows, stage));
            return;
        }

        // Blocks of one size: a small rest would go all the way round on its own.
        var blocks = ((rows.Count - 1) / tickRows) + 1;
        var size = ((rows.Count - 1) / blocks) + 1;
        ZSetBuilder<TRow, Z64>? block = null;
        var inBlock = 0;
        foreach (var (row, weight) in rows)
        {
            block ??= new ZSetBuilder<TRow, Z64>(size);
            block.Add(row, weight);
            if (++inBlock == size)
            {
                _blocks.Push((block.Build(), stage));
                block = null;
                inBlock = 0;
            }
        }

        if (block is not null)
        {
            _blocks.Push((block.Build(), stage));
        }
    }

    // Rows are put together only when they are fed.
    public void DropEmpty()
    {
    }

    public ZSet<TRow, Z64> Take(long stage)
    {
        if (!At(stage, tickRows))
        {
            return ZSet<TRow, Z64>.Empty;
        }

        var rows = _blocks.Pop().Rows;
        if (At(stage, tickRows - rows.Count))
        {
            var all = DeltaSpill.For<TRow, Z64>(format(), 2 * rows.Count);
            var count = rows.Count;
            AddTo(all, rows);
            do
            {
                rows = _blocks.Pop().Rows;
                count += rows.Count;
                AddTo(all, rows);
            }
            while (At(stage, tickRows - count));
            Count -= count;
            return all.Build();
        }

        Count -= rows.Count;
        return rows;
    }

    public void Clear()
    {
        _blocks.Clear();
        Count = 0;
    }

    // Whether the next block is of this stage and has no more than so many rows.
    private bool At(long stage, int most) =>
        _blocks.TryPeek(out var next) && next.Stage == stage && next.Rows.Count <= most;

    private static void AddTo(ZSetBuilder<TRow, Z64> all, ZSet<TRow, Z64> rows)
    {
        foreach (var (row, weight) in rows)
        {
            all.Add(row, weight);
        }
    }
}
