// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// A linear operator of a nested scope (filter, map, flat map, negate): linear operators commute
/// with differentiation in both dimensions, so the change of the output is the operator applied to
/// the change of the input, with no state.
/// </summary>
internal sealed class NestedUnaryOp<TIn, TOut>(
    NestedStream<TIn> input,
    NestedStream<TOut> output,
    Func<ZSet<TIn, Z64>, ZSet<TOut, Z64>> apply) : INestedOperator
    where TIn : notnull
    where TOut : notnull
{
    public int NextScheduled => int.MaxValue;

    public long RetainedEntries => 0;

    public void Step(int iteration) =>
        output.Current = input.Current.IsEmpty ? ZSet<TOut, Z64>.Empty : apply(input.Current);

    public void EndStep()
    {
    }
}

/// <summary>Z-set sum or difference of two streams of a nested scope (linear).</summary>
internal sealed class NestedSumOp<T>(
    NestedStream<T> left,
    NestedStream<T> right,
    NestedStream<T> output,
    bool subtract) : INestedOperator
    where T : notnull
{
    public int NextScheduled => int.MaxValue;

    public long RetainedEntries => 0;

    public void Step(int iteration)
    {
        var l = left.Current;
        var r = right.Current;
        output.Current = r.IsEmpty ? l
            : l.IsEmpty ? (subtract ? r.Negate() : r)
            : subtract ? l - r : l + r;
    }

    public void EndStep()
    {
    }
}

/// <summary>A test hook: reports a stream's change at every iteration the loop computes.</summary>
internal sealed class NestedInspectOp<T>(NestedStream<T> input, Action<int, ZSet<T, Z64>> sink) : INestedOperator
    where T : notnull
{
    public int NextScheduled => int.MaxValue;

    public long RetainedEntries => 0;

    public void Step(int iteration) => sink(iteration, input.Current);

    public void EndStep()
    {
    }
}

/// <summary>
/// A test hook: a stream whose changes are given per iteration for the coming outer step, so an
/// operator can be driven by arbitrary two-dimensional input.
/// </summary>
internal sealed class NestedSource<T> : INestedOperator
    where T : notnull
{
    private readonly SortedDictionary<int, ZSet<T, Z64>> _pending = [];

    internal NestedSource(NestedStream<T> stream) => Stream = stream;

    public NestedStream<T> Stream { get; }

    public int NextScheduled => _pending.Count == 0 ? int.MaxValue : _pending.Keys.First();

    public long RetainedEntries => 0;

    /// <summary>The changes of the next outer step, by iteration.</summary>
    public void Schedule(IReadOnlyDictionary<int, ZSet<T, Z64>> byIteration)
    {
        _pending.Clear();
        foreach (var (iteration, change) in byIteration)
        {
            if (!change.IsEmpty)
            {
                _pending[iteration] = change;
            }
        }
    }

    public void Step(int iteration) =>
        Stream.Current = _pending.Take(iteration, out var change) ? change : ZSet<T, Z64>.Empty;

    public void EndStep() => _pending.Clear();
}
