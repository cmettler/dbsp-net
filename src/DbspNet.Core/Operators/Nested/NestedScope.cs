// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Aggregators;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// The body of a nested circuit: DBSP's incremental recursion, a loop on an inner clock inside
/// each outer step whose state carries over from step to step, so a step costs what it changes.
/// Built by <see cref="NestedOperators.Nested{TResult}"/>; see
/// <c>docs/design-nested-circuit.md</c>.
/// </summary>
/// <remarks>
/// <para><b>Meaning.</b> Run from scratch over the inputs as they stand after an outer step, the
/// loop computes, for every stream, a value per iteration: imports hold their relation at every
/// iteration, a variable is the empty set at iteration 0 and its definition's previous value
/// after, and an operator applies to its inputs' values. Exports leave with their values at the
/// end of the loop: the fixpoint, or the last of <see cref="NestedLoopOptions.Rounds"/>. What the
/// circuit maintains is exactly that, whatever the body: monotone or not, sets or multisets.</para>
/// <para><b>Incrementality.</b> Every inner stream carries the change of its value in both
/// dimensions, outer step and iteration (<see cref="NestedStream{T}"/>). Linear operators apply to
/// the changes; <see cref="Join{TKey,TLeft,TRight,TOut}"/>, <see cref="Distinct{T}"/> and
/// <see cref="Aggregate{TIn,TKey,TValue,TAgg,TOut}"/> keep timed traces across steps (Feldera's
/// nested <c>JoinTrace</c>, <c>DistinctIncremental</c>, <c>AggregateIncremental</c>).</para>
/// <para><b>Termination.</b> No <c>DISTINCT</c> is implied on a variable: a recursion over
/// multisets converges only where its derivations are finite (an acyclic graph), and a body with
/// negation or aggregation may never reach a fixpoint. <see cref="NestedLoopOptions.Rounds"/>
/// bounds the loop by meaning; <see cref="NestedLoopOptions.MaxIterations"/> fails the step.</para>
/// <para><b>Snapshots.</b> A circuit holding the scope can be saved when every join, distinct and
/// aggregate of the body has its codecs (<see cref="INestedKeyedCodec{TKey,TValue}"/>, built with <see cref="NestedCodecs"/>): the snapshot
/// holds their traces, each entry with its iteration. Without them a snapshot fails.</para>
/// </remarks>
public sealed class NestedScope
{
    private readonly List<INestedOperator> _operators = [];
    private readonly List<INestedImport> _imports = [];
    private readonly List<INestedFeedback> _variables = [];
    private readonly List<INestedExport> _exports = [];
    private bool _sealed;

    internal NestedScope()
    {
    }

    /// <summary>
    /// Bring an outer stream of changes into the loop (<c>δ₀</c>): inside, it holds the outer
    /// relation at every iteration of the step.
    /// </summary>
    public NestedStream<T> Import<T>(Stream<ZSet<T, Z64>> outer)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(outer);
        EnsureOpen();
        var inner = new NestedStream<T>(this);
        _imports.Add(new NestedImport<T>(outer, inner));
        return inner;
    }

    /// <summary>A recursive variable; close its loop with <see cref="NestedVariable{T}.Define"/>.</summary>
    public NestedVariable<T> Variable<T>()
        where T : notnull
    {
        EnsureOpen();
        var variable = new NestedVariable<T>(this);
        _variables.Add(variable);
        return variable;
    }

    /// <summary>
    /// Take a stream out of the loop: the returned outer stream carries, each outer step, the
    /// change of the stream's value at the end of the loop.
    /// </summary>
    public Stream<ZSet<T, Z64>> Export<T>(NestedStream<T> inner)
        where T : notnull
    {
        Own(inner);
        var outer = new Stream<ZSet<T, Z64>>(ZSet<T, Z64>.Empty);
        _exports.Add(new NestedExport<T>(inner, outer));
        return outer;
    }

    /// <summary>Keep the rows that satisfy <paramref name="predicate"/>.</summary>
    public NestedStream<T> Filter<T>(NestedStream<T> input, Func<T, bool> predicate)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return Unary(input, z => z.Filter(predicate));
    }

    /// <summary>Transform every row; rows that map to one row add their weights.</summary>
    public NestedStream<TOut> Map<TIn, TOut>(NestedStream<TIn> input, Func<TIn, TOut> projection)
        where TIn : notnull
        where TOut : notnull
    {
        ArgumentNullException.ThrowIfNull(projection);
        return Unary(input, z => z.MapKeys(projection));
    }

    /// <summary>Transform every row by <paramref name="step"/>, which drops the rows it gives null for; rows that map to one row
    /// add their weights.</summary>
    public NestedStream<TOut> MapFilter<TIn, TOut>(NestedStream<TIn> input, Func<TIn, TOut?> step)
        where TIn : notnull
        where TOut : class
    {
        ArgumentNullException.ThrowIfNull(step);
        return Unary<TIn, TOut>(input, z =>
        {
            var builder = new ZSetBuilder<TOut, Z64>();
            foreach (var (row, w) in z)
            {
                if (step(row) is { } mapped)
                {
                    builder.Add(mapped, w);
                }
            }

            return builder.Build();
        });
    }

    /// <summary>Replace every row by the rows <paramref name="expand"/> gives, each with its weight.</summary>
    public NestedStream<TOut> FlatMap<TIn, TOut>(NestedStream<TIn> input, Func<TIn, IEnumerable<TOut>> expand)
        where TIn : notnull
        where TOut : notnull
    {
        ArgumentNullException.ThrowIfNull(expand);
        return Unary<TIn, TOut>(input, z =>
        {
            var builder = new ZSetBuilder<TOut, Z64>();
            foreach (var (row, w) in z)
            {
                foreach (var produced in expand(row))
                {
                    builder.Add(produced, w);
                }
            }

            return builder.Build();
        });
    }

    /// <summary>Negate every weight.</summary>
    public NestedStream<T> Negate<T>(NestedStream<T> input)
        where T : notnull =>
        Unary(input, z => z.Negate());

    /// <summary>Z-set sum (<c>UNION ALL</c>).</summary>
    public NestedStream<T> Plus<T>(NestedStream<T> left, NestedStream<T> right)
        where T : notnull =>
        Sum(left, right, subtract: false);

    /// <summary>Z-set difference.</summary>
    public NestedStream<T> Minus<T>(NestedStream<T> left, NestedStream<T> right)
        where T : notnull =>
        Sum(left, right, subtract: true);

    /// <summary>
    /// Inner equi-join: for every left row and right row with equal keys,
    /// <paramref name="combine"/> of the two, with the product of their weights.
    /// </summary>
    /// <param name="left">The left input.</param>
    /// <param name="right">The right input.</param>
    /// <param name="leftKey">The join key of a left row.</param>
    /// <param name="rightKey">The join key of a right row.</param>
    /// <param name="combine">The output row of a matching pair.</param>
    /// <param name="leftCodec">Saves the left rows the join keeps; needed for a snapshot.</param>
    /// <param name="rightCodec">Saves the right rows the join keeps; needed for a snapshot.</param>
    public NestedStream<TOut> Join<TKey, TLeft, TRight, TOut>(
        NestedStream<TLeft> left,
        NestedStream<TRight> right,
        Func<TLeft, TKey> leftKey,
        Func<TRight, TKey> rightKey,
        Func<TLeft, TRight, TOut> combine,
        INestedKeyedCodec<TKey, TLeft>? leftCodec = null,
        INestedKeyedCodec<TKey, TRight>? rightCodec = null)
        where TKey : notnull
        where TLeft : notnull
        where TRight : notnull
        where TOut : notnull =>
        Join(left, right, leftKey, rightKey, combine, new(leftCodec, null), new TimedTraceStorage<TKey, TRight>(rightCodec, null));

    /// <summary>As the join above, with where each side's trace is kept.</summary>
    internal NestedStream<TOut> Join<TKey, TLeft, TRight, TOut>(
        NestedStream<TLeft> left,
        NestedStream<TRight> right,
        Func<TLeft, TKey> leftKey,
        Func<TRight, TKey> rightKey,
        Func<TLeft, TRight, TOut> combine,
        TimedTraceStorage<TKey, TLeft> leftStorage,
        TimedTraceStorage<TKey, TRight> rightStorage)
        where TKey : notnull
        where TLeft : notnull
        where TRight : notnull
        where TOut : notnull
    {
        ArgumentNullException.ThrowIfNull(combine);
        return Join<TKey, TLeft, TRight, TOut>(
            left,
            right,
            leftKey,
            rightKey,
            (l, r, wl, wr, changes) => changes.AddProduct(combine(l, r), wl, wr),
            leftStorage,
            rightStorage);
    }

    /// <summary>
    /// Inner equi-join: for every left row and right row with equal keys what <paramref name="addPair"/> makes of the two. A row whose
    /// key is null matches nothing.
    /// </summary>
    /// <param name="left">The left input.</param>
    /// <param name="right">The right input.</param>
    /// <param name="leftKey">The join key of a left row, or null.</param>
    /// <param name="rightKey">The join key of a right row, or null.</param>
    /// <param name="addPair">Adds the output of a matching pair.</param>
    /// <param name="leftCodec">Saves the left rows the join keeps; needed for a snapshot.</param>
    /// <param name="rightCodec">Saves the right rows the join keeps; needed for a snapshot.</param>
    public NestedStream<TOut> Join<TKey, TLeft, TRight, TOut>(
        NestedStream<TLeft> left,
        NestedStream<TRight> right,
        Func<TLeft, TKey?> leftKey,
        Func<TRight, TKey?> rightKey,
        AddPair<TLeft, TRight, TOut> addPair,
        INestedKeyedCodec<TKey, TLeft>? leftCodec = null,
        INestedKeyedCodec<TKey, TRight>? rightCodec = null)
        where TKey : notnull
        where TLeft : notnull
        where TRight : notnull
        where TOut : notnull =>
        Join(left, right, leftKey, rightKey, addPair, new(leftCodec, null), new TimedTraceStorage<TKey, TRight>(rightCodec, null));

    /// <summary>As the join above, with where each side's trace is kept.</summary>
    internal NestedStream<TOut> Join<TKey, TLeft, TRight, TOut>(
        NestedStream<TLeft> left,
        NestedStream<TRight> right,
        Func<TLeft, TKey?> leftKey,
        Func<TRight, TKey?> rightKey,
        AddPair<TLeft, TRight, TOut> addPair,
        TimedTraceStorage<TKey, TLeft> leftStorage,
        TimedTraceStorage<TKey, TRight> rightStorage)
        where TKey : notnull
        where TLeft : notnull
        where TRight : notnull
        where TOut : notnull
    {
        Own(left);
        Own(right);
        ArgumentNullException.ThrowIfNull(leftKey);
        ArgumentNullException.ThrowIfNull(rightKey);
        ArgumentNullException.ThrowIfNull(addPair);
        var output = new NestedStream<TOut>(this);
        _operators.Add(new NestedJoinOp<TKey, TLeft, TRight, TOut>(
            left, right, output, leftKey, rightKey, addPair, leftStorage, rightStorage));
        return output;
    }

    /// <summary>The left rows whose key some right row has (each with its own weight).</summary>
    /// <param name="left">The left input.</param>
    /// <param name="right">The right input.</param>
    /// <param name="leftKey">The key of a left row.</param>
    /// <param name="rightKey">The key of a right row.</param>
    /// <param name="leftCodec">Saves the left rows kept; needed for a snapshot.</param>
    /// <param name="keyCodec">Saves the right keys kept; needed for a snapshot.</param>
    public NestedStream<TLeft> SemiJoin<TKey, TLeft, TRight>(
        NestedStream<TLeft> left,
        NestedStream<TRight> right,
        Func<TLeft, TKey> leftKey,
        Func<TRight, TKey> rightKey,
        INestedKeyedCodec<TKey, TLeft>? leftCodec = null,
        INestedKeyedCodec<TKey, NoValue>? keyCodec = null)
        where TKey : notnull
        where TLeft : notnull
        where TRight : notnull =>
        SemiJoin(left, right, leftKey, rightKey, new(leftCodec, null), new(keyCodec, null), new(keyCodec is null ? null : NestedCodecs.KeysAsValues(keyCodec), null));

    /// <summary>As the semi-join above, with where its traces are kept: the left rows, the right keys as they come, and those a right
    /// row has.</summary>
    internal NestedStream<TLeft> SemiJoin<TKey, TLeft, TRight>(
        NestedStream<TLeft> left,
        NestedStream<TRight> right,
        Func<TLeft, TKey> leftKey,
        Func<TRight, TKey> rightKey,
        TimedTraceStorage<TKey, TLeft> leftStorage,
        TimedTraceStorage<TKey, NoValue> keyStorage,
        TimedTraceStorage<TKey, TKey> presentStorage)
        where TKey : notnull
        where TLeft : notnull
        where TRight : notnull
    {
        ArgumentNullException.ThrowIfNull(rightKey);
        var keys = Distinct(Map(right, rightKey), keyStorage);
        return Join(left, keys, leftKey, static k => k, static (l, _) => l, leftStorage, presentStorage);
    }

    /// <summary>
    /// The left rows whose key no right row has: <c>left − left ⋉ distinct(keys(right))</c>
    /// (Feldera's antijoin, <c>operator/dynamic/join.rs:753-858</c>). Read from a variable, this is
    /// negation inside the recursion; nothing checks that it is stratified.
    /// </summary>
    /// <param name="left">The left input.</param>
    /// <param name="right">The right input.</param>
    /// <param name="leftKey">The key of a left row.</param>
    /// <param name="rightKey">The key of a right row.</param>
    /// <param name="leftCodec">Saves the left rows kept; needed for a snapshot.</param>
    /// <param name="keyCodec">Saves the right keys kept; needed for a snapshot.</param>
    public NestedStream<TLeft> AntiJoin<TKey, TLeft, TRight>(
        NestedStream<TLeft> left,
        NestedStream<TRight> right,
        Func<TLeft, TKey> leftKey,
        Func<TRight, TKey> rightKey,
        INestedKeyedCodec<TKey, TLeft>? leftCodec = null,
        INestedKeyedCodec<TKey, NoValue>? keyCodec = null)
        where TKey : notnull
        where TLeft : notnull
        where TRight : notnull =>
        Minus(left, SemiJoin(left, right, leftKey, rightKey, leftCodec, keyCodec));

    /// <summary>As the anti-join above, with where its traces are kept (<see cref="SemiJoin"/>).</summary>
    internal NestedStream<TLeft> AntiJoin<TKey, TLeft, TRight>(
        NestedStream<TLeft> left,
        NestedStream<TRight> right,
        Func<TLeft, TKey> leftKey,
        Func<TRight, TKey> rightKey,
        TimedTraceStorage<TKey, TLeft> leftStorage,
        TimedTraceStorage<TKey, NoValue> keyStorage,
        TimedTraceStorage<TKey, TKey> presentStorage)
        where TKey : notnull
        where TLeft : notnull
        where TRight : notnull =>
        Minus(left, SemiJoin(left, right, leftKey, rightKey, leftStorage, keyStorage, presentStorage));

    /// <summary>Weight 1 for every row of positive weight; the rest dropped.</summary>
    /// <param name="input">The input.</param>
    /// <param name="codec">Saves the input rows the operator keeps; needed for a snapshot.</param>
    public NestedStream<T> Distinct<T>(NestedStream<T> input, INestedKeyedCodec<T, NoValue>? codec = null)
        where T : notnull =>
        Distinct(input, new TimedTraceStorage<T, NoValue>(codec, null));

    /// <summary>As the distinct above, with where its trace is kept.</summary>
    internal NestedStream<T> Distinct<T>(NestedStream<T> input, TimedTraceStorage<T, NoValue> storage)
        where T : notnull
    {
        Own(input);
        var output = new NestedStream<T>(this);
        _operators.Add(new NestedDistinctOp<T>(input, output, storage));
        return output;
    }

    /// <summary>
    /// Group the rows by <paramref name="key"/> and give, for every group that is not empty, one
    /// row <paramref name="result"/>(key, aggregate of the group's <paramref name="value"/>s).
    /// </summary>
    /// <param name="input">The input.</param>
    /// <param name="key">The group of an input row.</param>
    /// <param name="value">The value an input row contributes to its group.</param>
    /// <param name="aggregator">The aggregate of a group's values.</param>
    /// <param name="result">The output row of a group.</param>
    /// <param name="inputCodec">Saves the groups' values the operator keeps; needed for a snapshot.</param>
    /// <param name="outputCodec">Saves the output rows the operator keeps; needed for a snapshot.</param>
    public NestedStream<TOut> Aggregate<TIn, TKey, TValue, TAgg, TOut>(
        NestedStream<TIn> input,
        Func<TIn, TKey> key,
        Func<TIn, TValue> value,
        IAggregator<TValue, TAgg> aggregator,
        Func<TKey, TAgg, TOut> result,
        INestedKeyedCodec<TKey, TValue>? inputCodec = null,
        INestedKeyedCodec<TKey, TOut>? outputCodec = null)
        where TIn : notnull
        where TKey : notnull
        where TValue : notnull
        where TAgg : notnull
        where TOut : notnull =>
        Aggregate(input, key, value, aggregator, result, new(inputCodec, null), new TimedTraceStorage<TKey, TOut>(outputCodec, null));

    /// <summary>As the aggregate above, with where its traces are kept.</summary>
    internal NestedStream<TOut> Aggregate<TIn, TKey, TValue, TAgg, TOut>(
        NestedStream<TIn> input,
        Func<TIn, TKey> key,
        Func<TIn, TValue> value,
        IAggregator<TValue, TAgg> aggregator,
        Func<TKey, TAgg, TOut> result,
        TimedTraceStorage<TKey, TValue> inputStorage,
        TimedTraceStorage<TKey, TOut> outputStorage)
        where TIn : notnull
        where TKey : notnull
        where TValue : notnull
        where TAgg : notnull
        where TOut : notnull
    {
        Own(input);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(aggregator);
        ArgumentNullException.ThrowIfNull(result);
        var output = new NestedStream<TOut>(this);
        _operators.Add(new NestedAggregateOp<TIn, TKey, TValue, TAgg, TOut>(
            input, output, key, value, aggregator, result, inputStorage, outputStorage));
        return output;
    }

    /// <summary>A test hook: a stream driven per iteration (<see cref="NestedSource{T}.Schedule"/>).</summary>
    internal NestedSource<T> Source<T>()
        where T : notnull
    {
        EnsureOpen();
        var source = new NestedSource<T>(new NestedStream<T>(this));
        _operators.Add(source);
        return source;
    }

    /// <summary>A test hook: report <paramref name="stream"/>'s change at every computed iteration.</summary>
    internal void Inspect<T>(NestedStream<T> stream, Action<int, ZSet<T, Z64>> sink)
        where T : notnull
    {
        Own(stream);
        ArgumentNullException.ThrowIfNull(sink);
        _operators.Add(new NestedInspectOp<T>(stream, sink));
    }

    /// <summary>Check that <paramref name="stream"/> is a stream of this scope, still being built.</summary>
    internal void Own<T>(NestedStream<T> stream)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(stream);
        EnsureOpen();
        if (!ReferenceEquals(stream.Scope, this))
        {
            throw new ArgumentException("the stream belongs to another nested scope", nameof(stream));
        }
    }

    /// <summary>Close the scope: every variable defined; no operator may be added after.</summary>
    internal NestedCircuitOperator Seal(NestedLoopOptions options)
    {
        EnsureOpen();
        options.Validate();
        if (_variables.Any(v => !v.IsDefined))
        {
            throw new InvalidOperationException("a variable of the nested scope is never defined");
        }

        _sealed = true;
        return new NestedCircuitOperator(_operators, _imports, _variables, _exports, options);
    }

    private NestedStream<TOut> Unary<TIn, TOut>(NestedStream<TIn> input, Func<ZSet<TIn, Z64>, ZSet<TOut, Z64>> apply)
        where TIn : notnull
        where TOut : notnull
    {
        Own(input);
        var output = new NestedStream<TOut>(this);
        _operators.Add(new NestedUnaryOp<TIn, TOut>(input, output, apply));
        return output;
    }

    private NestedStream<T> Sum<T>(NestedStream<T> left, NestedStream<T> right, bool subtract)
        where T : notnull
    {
        Own(left);
        Own(right);
        var output = new NestedStream<T>(this);
        _operators.Add(new NestedSumOp<T>(left, right, output, subtract));
        return output;
    }

    private void EnsureOpen()
    {
        if (_sealed)
        {
            throw new InvalidOperationException("the nested scope is closed: its circuit is built");
        }
    }
}
