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

    /// <summary>
    /// What the loop computes, for messages: a step that fails at <see cref="MaxIterations"/> names it
    /// (the SQL compiler gives the recursive query's relations). Not part of the loop's identity.
    /// </summary>
    public string? Name { get; init; }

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
/// <para><b>Snapshots.</b> Between outer steps the loop's state is its operators' timed traces,
/// all of earlier steps: nothing is computed ahead, nothing scheduled, and the variables are empty.
/// A snapshot saves each trace through its codec, the iteration of every entry with it; an
/// operator without the codecs for what it keeps makes <see cref="SaveAsync"/> and
/// <see cref="LoadAsync"/> throw rather than drop the state. The schema fingerprint names every
/// inner operator, import, variable and export by type, with the codecs' schemas and the rounds,
/// so a snapshot does not load into a different body.</para>
/// </remarks>
internal sealed class NestedCircuitOperator : IOperator, ISnapshotable, IIntrospectable
{
    private readonly INestedOperator[] _operators;
    private readonly INestedImport[] _imports;
    private readonly INestedFeedback[] _variables;
    private readonly INestedExport[] _exports;
    private readonly int _rounds;
    private readonly int _maxIterations;
    private readonly string? _name;
    private readonly int? _roundsOption;
    private string? _fingerprint;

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
        _roundsOption = options.Rounds;
        _maxIterations = options.MaxIterations;
        _name = options.Name;
    }

    /// <summary>The iterations the last outer step computed (iterations skipped as empty not counted).</summary>
    internal int LastIterations { get; private set; }

    public void Step()
    {
        foreach (var export in _exports)
        {
            export.Start();
        }

        // An operator of the loop is one of the circuit's, to the hang watch: it is no hang that there are many, and each many times.
        var progress = WorkerProgress.Current;
        var computed = 0;
        var next = _imports.Any(i => i.HasChange) ? 0 : NextScheduled();
        while (next < _rounds && next != int.MaxValue)
        {
            if (next >= _maxIterations)
            {
                throw new InvalidOperationException(
                    _name is null
                        ? $"nested circuit did not converge after {_maxIterations} iterations"
                        : $"recursive query '{_name}' did not converge after {_maxIterations} iterations");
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
                progress?.Moved();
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
            progress?.Moved();
            op.EndStep();
        }

        foreach (var export in _exports)
        {
            progress?.Moved();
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

    public async ValueTask SaveAsync(ISnapshotWriter writer, CancellationToken cancellationToken = default)
    {
        ThrowIfNotSnapshottable();
        for (var i = 0; i < _operators.Length; i++)
        {
            await _operators[i].SaveAsync(writer, Prefix(i), cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask LoadAsync(ISnapshotReader reader, CancellationToken cancellationToken = default)
    {
        ThrowIfNotSnapshottable();
        for (var i = 0; i < _operators.Length; i++)
        {
            await _operators[i].LoadAsync(reader, Prefix(i), cancellationToken).ConfigureAwait(false);
        }

        foreach (var variable in _variables)
        {
            variable.Reset();
        }
    }

    /// <summary>The files of a snapshot, each with the nested codec that writes it.</summary>
    internal IEnumerable<(string Name, object Codec)> Files =>
        _operators.SelectMany((op, i) => op.Files.Select(f => (Prefix(i) + f.Name, f.Codec)));

    private static string Prefix(int index) => $"nested{index}.";

    private void ThrowIfNotSnapshottable()
    {
        for (var i = 0; i < _operators.Length; i++)
        {
            if (_operators[i].MissingCodec is { } missing)
            {
                throw new NotSupportedException(
                    $"the nested circuit cannot be saved: {missing} (inner operator {i}) has no snapshot codec");
            }
        }
    }

    /// <summary>
    /// The body's structure and schemas: every inner operator, import, variable and export by type,
    /// the codecs' fingerprints and the rounds. Empty when an operator lacks a codec (then
    /// <see cref="SaveAsync"/> throws).
    /// </summary>
    public string SchemaFingerprint => _fingerprint ??= ComputeFingerprint();

    private string ComputeFingerprint()
    {
        if (_operators.Any(op => op.MissingCodec is not null))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder("nested(");
        sb.Append(_roundsOption?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "fixpoint").Append(')');
        Append(sb, 'i', _imports);
        Append(sb, 'v', _variables);
        Append(sb, 'e', _exports);
        for (var i = 0; i < _operators.Length; i++)
        {
            sb.Append(";o").Append(i).Append(':').Append(StableTypeName.Of(_operators[i].GetType()))
                .Append('{').Append(_operators[i].CodecFingerprint).Append('}');
        }

        return sb.ToString();
    }

    private static void Append<T>(System.Text.StringBuilder sb, char kind, T[] items)
        where T : class
    {
        for (var i = 0; i < items.Length; i++)
        {
            sb.Append(';').Append(kind).Append(i).Append(':').Append(StableTypeName.Of(items[i].GetType()));
        }
    }

    public string MetricName => "nested";

    /// <summary>The operators inside the loop (what the loop's body compiled to).</summary>
    internal int OperatorCount => _operators.Length;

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
