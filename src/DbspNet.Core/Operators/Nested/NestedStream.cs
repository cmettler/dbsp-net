// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// A stream inside a <see cref="NestedScope"/>. At iteration <c>i</c> of outer step <c>t</c> it
/// carries the change of its value in both dimensions,
/// <c>δ(t, i) = v(t, i) − v(t, i − 1) − v(t − 1, i) + v(t − 1, i − 1)</c>, where <c>v(t, i)</c> is
/// what the stream would hold at iteration <c>i</c> if the loop ran from scratch over the inputs as
/// they stand after step <c>t</c>. Only the scope's operators read it; it is a type of its own so an
/// inner stream cannot be handed to an outer operator, nor an outer stream to an inner one.
/// </summary>
/// <typeparam name="T">The row type.</typeparam>
public sealed class NestedStream<T>
    where T : notnull
{
    internal NestedStream(NestedScope scope) => Scope = scope;

    internal NestedScope Scope { get; }

    /// <summary>The change at the iteration being computed (set by its producer, read by its readers).</summary>
    internal ZSet<T, Z64> Current = ZSet<T, Z64>.Empty;
}

/// <summary>
/// A recursive variable of a <see cref="NestedScope"/>: a feedback edge through the inner delay
/// <c>z⁻¹</c>. <see cref="Stream"/> holds, at iteration <c>i</c>, what <see cref="Define"/>'s stream
/// held at iteration <c>i − 1</c>, and the empty relation at iteration 0, so its value is
/// <c>x(0) = ∅</c>, <c>x(i + 1) = d(i)</c>: the naive iteration of the definition from the empty set.
/// No <c>DISTINCT</c> is implied: a body that wants set semantics applies
/// <see cref="NestedScope.Distinct{T}"/> itself.
/// </summary>
/// <typeparam name="T">The row type.</typeparam>
public sealed class NestedVariable<T> : INestedFeedback
    where T : notnull
{
    private readonly NestedScope _scope;
    private ZSet<T, Z64> _captured = ZSet<T, Z64>.Empty;

    internal NestedVariable(NestedScope scope)
    {
        _scope = scope;
        Stream = new NestedStream<T>(scope);
    }

    /// <summary>The variable as the body reads it: its definition one iteration earlier.</summary>
    public NestedStream<T> Stream { get; }

    /// <summary>The stream that defines the variable, once <see cref="Define"/> has been called.</summary>
    internal NestedStream<T>? Definition { get; private set; }

    /// <summary>Close the feedback loop: the variable's next value is <paramref name="definition"/>'s value.</summary>
    /// <param name="definition">A stream of the same scope.</param>
    public void Define(NestedStream<T> definition)
    {
        _scope.Own(definition);
        if (Definition is not null)
        {
            throw new InvalidOperationException("the variable is already defined");
        }

        Definition = definition;
    }

    bool INestedFeedback.IsDefined => Definition is not null;

    void INestedFeedback.Feed() => Stream.Current = _captured;

    bool INestedFeedback.Capture()
    {
        _captured = Definition!.Current;
        return !_captured.IsEmpty;
    }

    void INestedFeedback.Reset() => _captured = ZSet<T, Z64>.Empty;
}

/// <summary>The driver's view of a <see cref="NestedVariable{T}"/>.</summary>
internal interface INestedFeedback
{
    bool IsDefined { get; }

    /// <summary>Before an iteration: the variable's stream takes the captured definition.</summary>
    void Feed();

    /// <summary>After an iteration: capture the definition's change; true when it is not empty.</summary>
    bool Capture();

    /// <summary>At the end of an outer step: the next step starts from <c>x(0) = ∅</c>.</summary>
    void Reset();
}

/// <summary>An operator of a <see cref="NestedScope"/>, driven by <see cref="NestedCircuitOperator"/>.</summary>
internal interface INestedOperator
{
    /// <summary>Compute the output's change at <paramref name="iteration"/> of the current outer step.</summary>
    void Step(int iteration);

    /// <summary>
    /// The earliest later iteration of the current outer step at which this operator has work
    /// regardless of its inputs (outputs computed ahead, keys to re-evaluate), or
    /// <see cref="int.MaxValue"/>.
    /// </summary>
    int NextScheduled { get; }

    /// <summary>
    /// The outer step is over: fold its changes into the past, so the next step reads them as
    /// changes of earlier steps (Feldera's compaction frontier <c>(t, 0)</c>).
    /// </summary>
    void EndStep();

    /// <summary>Timed entries the operator retains across outer steps.</summary>
    long RetainedEntries { get; }

    /// <summary>The resident-bytes estimate of those entries.</summary>
    MemoryEstimate Memory => MemoryEstimate.Managed(RetainedEntries);

    /// <summary>
    /// What the operator lacks to be saved (a trace without a codec), or null. An operator that
    /// keeps nothing across outer steps lacks nothing.
    /// </summary>
    string? MissingCodec => null;

    /// <summary>The files of <see cref="SaveAsync"/>, each with the codec that writes it.</summary>
    IEnumerable<(string Name, object Codec)> Files => [];

    /// <summary>The fingerprints of the operator's codecs, for the loop's schema fingerprint.</summary>
    string CodecFingerprint => string.Empty;

    /// <summary>Save what the operator keeps across outer steps, in files named from <paramref name="prefix"/>.</summary>
    ValueTask SaveAsync(ISnapshotWriter writer, string prefix, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <summary>Replace what the operator keeps across outer steps by what <see cref="SaveAsync"/> wrote.</summary>
    ValueTask LoadAsync(ISnapshotReader reader, string prefix, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}

/// <summary>An outer stream brought into the loop with <c>δ₀</c>: its change enters at iteration 0.</summary>
internal sealed class NestedImport<T>(Stream<ZSet<T, Z64>> outer, NestedStream<T> inner) : INestedImport
    where T : notnull
{
    public bool HasChange => !outer.Current.IsEmpty;

    public void Feed(int iteration) =>
        inner.Current = iteration == 0 ? outer.Current : ZSet<T, Z64>.Empty;
}

internal interface INestedImport
{
    bool HasChange { get; }

    void Feed(int iteration);
}

/// <summary>
/// An inner stream leaving the loop: the sum of its changes over the iterations of the outer
/// step, which is the change of its value at the end of the loop against the previous step's.
/// </summary>
internal sealed class NestedExport<T>(NestedStream<T> inner, Stream<ZSet<T, Z64>> outer) : INestedExport
    where T : notnull
{
    private ZSetBuilder<T, Z64>? _sum;

    public long LastCount => outer.LastCount;

    public void Start() => _sum = null;

    public void Collect()
    {
        if (inner.Current.IsEmpty)
        {
            return;
        }

        _sum ??= new ZSetBuilder<T, Z64>();
        foreach (var (row, w) in inner.Current)
        {
            _sum.Add(row, w);
        }
    }

    public void Publish() => outer.SetCurrent(_sum?.Build() ?? ZSet<T, Z64>.Empty);
}

internal interface INestedExport
{
    long LastCount { get; }

    void Start();

    void Collect();

    void Publish();
}
