// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Circuit;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// How a <see cref="NestedScope"/>'s loop ends within an outer step.
/// </summary>
public sealed record NestedLoopOptions
{
    /// <summary>The defaults: until a fixpoint, failing after 10,000 iterations.</summary>
    public static NestedLoopOptions Default { get; } = new();

    /// <summary>
    /// When set, the loop computes at most this many iterations, <c>0 … Rounds − 1</c>, and its
    /// exports hold the streams' values at iteration <c>Rounds − 1</c> (or at the fixpoint, if one
    /// comes first): with a variable's definition exported, <c>Rounds</c> applications of the body
    /// to the empty set. This is a meaning, not a guard: every outer step runs the same rounds, so
    /// the result is the bounded iteration's, maintained incrementally. Null: until a fixpoint.
    /// </summary>
    public int? Rounds { get; init; }

    /// <summary>
    /// The most iterations a loop may take in one outer step before the step fails (a divergent
    /// recursion); <see cref="int.MaxValue"/> lifts it. A loop bounded by <see cref="Rounds"/> at or
    /// below it never fails.
    /// </summary>
    public int MaxIterations { get; init; } = 10_000;

    internal void Validate()
    {
        if (Rounds is { } rounds)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rounds, nameof(Rounds));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxIterations, nameof(MaxIterations));
    }
}

/// <summary>
/// The outer operator that runs a <see cref="NestedScope"/>: once per outer step, the scope's
/// operators on the inner clock until the loop ends, then the exports' changes out.
/// </summary>
/// <remarks>
/// <para><b>Iterations.</b> At iteration 0 the imports carry the outer step's changes; after it
/// they carry nothing. Each variable carries its definition's change of the previous iteration.
/// The loop goes on to iteration <c>i + 1</c> while a definition changed at <c>i</c>; otherwise it
/// goes to the earliest iteration at which an operator has work scheduled, since every iteration
/// in between changes nothing; with nothing scheduled it has reached the fixpoint. Rounds stop it
/// at <see cref="NestedLoopOptions.Rounds"/>. An outer step in which no import changed and nothing
/// is scheduled changes nothing at any iteration, and computes none.</para>
/// <para><b>End of the step.</b> Every operator folds the step's changes into the past (Feldera's
/// compaction to <c>(t, 0)</c>, <c>operator/dynamic/trace.rs:1070-1077</c>), and the variables
/// start the next step from the empty set again.</para>
/// <para><b>Snapshots</b> are not supported yet: <see cref="SaveAsync"/> and
/// <see cref="LoadAsync"/> throw, so a checkpoint of a circuit holding a nested scope fails rather
/// than drop the scope's state.</para>
/// </remarks>
internal sealed class NestedCircuitOperator : IOperator, ISnapshotable, IIntrospectable
{
    private readonly INestedOperator[] _operators;
    private readonly INestedImport[] _imports;
    private readonly INestedFeedback[] _variables;
    private readonly INestedExport[] _exports;
    private readonly int _rounds;
    private readonly int _maxIterations;

    public NestedCircuitOperator(
        IReadOnlyList<INestedOperator> operators,
        IReadOnlyList<INestedImport> imports,
        IReadOnlyList<INestedFeedback> variables,
        IReadOnlyList<INestedExport> exports,
        NestedLoopOptions options)
    {
        _operators = [.. operators];
        _imports = [.. imports];
        _variables = [.. variables];
        _exports = [.. exports];
        _rounds = options.Rounds ?? int.MaxValue;
        _maxIterations = options.MaxIterations;
    }

    /// <summary>The iterations the last outer step computed (iterations skipped as empty not counted).</summary>
    internal int LastIterations { get; private set; }

    public void Step()
    {
        foreach (var export in _exports)
        {
            export.Start();
        }

        var computed = 0;
        var next = _imports.Any(i => i.HasChange) ? 0 : NextScheduled();
        while (next < _rounds && next != int.MaxValue)
        {
            if (next >= _maxIterations)
            {
                throw new InvalidOperationException(
                    $"nested circuit did not converge after {_maxIterations} iterations");
            }

            var iteration = next;
            foreach (var import in _imports)
            {
                import.Feed(iteration);
            }

            foreach (var variable in _variables)
            {
                variable.Feed();
            }

            foreach (var op in _operators)
            {
                op.Step(iteration);
            }

            foreach (var export in _exports)
            {
                export.Collect();
            }

            var changed = false;
            foreach (var variable in _variables)
            {
                changed |= variable.Capture();
            }

            computed++;
            next = changed ? iteration + 1 : NextScheduled();
        }

        foreach (var variable in _variables)
        {
            variable.Reset();
        }

        foreach (var op in _operators)
        {
            op.EndStep();
        }

        foreach (var export in _exports)
        {
            export.Publish();
        }

        LastIterations = computed;
    }

    private int NextScheduled()
    {
        var next = int.MaxValue;
        foreach (var op in _operators)
        {
            next = Math.Min(next, op.NextScheduled);
        }

        return next;
    }

    public ValueTask SaveAsync(ISnapshotWriter writer, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("a nested circuit is not snapshottable yet");

    public ValueTask LoadAsync(ISnapshotReader reader, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("a nested circuit is not snapshottable yet");

    public string SchemaFingerprint => string.Empty;

    public string MetricName => "nested";

    public long RetainedRows => _operators.Sum(op => op.RetainedEntries);

    public long LastOutputRows => _exports.Sum(e => e.LastCount);

    public long? GcFrontier => null;

    public long GcDroppedTotal => 0;

    /// <summary>
    /// The resident-bytes estimate (docs/design-memory-limits.md, D4): the inner operators' timed entries,
    /// managed, at the default bytes per entry. Counts the traces keep; allocates nothing.
    /// </summary>
    public MemoryEstimate Memory
    {
        get
        {
            long entries = 0;
            foreach (var op in _operators)
            {
                entries += op.RetainedEntries;
            }

            return MemoryEstimate.Managed(entries);
        }
    }
}
