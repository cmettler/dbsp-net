// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text;
using DbspNet.Core.Circuit;
using DbspNet.Core.Operators.Stateful;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// Runs a trampoline (docs/design-trampoline.md): one step of the outer circuit steps the inner circuit
/// until none of its rows are in flight. Every tick is fed the least stage in flight. In the rounds mode that is
/// the first round not run yet, whose change is complete then. In the linear mode any order will do, and the least
/// stage is the deepest (<see cref="LinearPending{TRow}"/>); the step has two phases there, first what takes rows
/// away, then what adds some, so that a row taken back cannot keep itself alive by a loop that only the new input
/// closes.
/// </summary>
/// <remarks>
/// On several workers every replica runs the same ticks: after each the workers agree on the least stage in
/// flight anywhere. Where no operator of the inner circuit exchanges rows, each runs its own. State is the inner operators' and nothing else, since a step ends with nothing in flight.
/// </remarks>
internal sealed class TrampolineOp : IOperator, ISnapshotable, ISnapshotOwner, IIntrospectable
{
    private readonly RootCircuit _circuit;
    private readonly ITrampolineImport[] _imports;
    private readonly ITrampolineVariable[] _variables;
    private readonly ITrampolineExport[] _exports;
    private readonly bool _staged;
    private readonly TrampolineOptions _options;
    private readonly TrampolinePeers? _peers;
    private string? _fingerprint;

    internal TrampolineOp(
        RootCircuit circuit,
        ITrampolineImport[] imports,
        ITrampolineVariable[] variables,
        ITrampolineExport[] exports,
        bool staged,
        TrampolineOptions options,
        TrampolinePeers? peers)
    {
        _circuit = circuit;
        _imports = imports;
        _variables = variables;
        _exports = exports;
        _staged = staged;
        _options = options;
        _peers = peers;
    }

    /// <summary>The inner circuit (tests, diagnostics).</summary>
    internal RootCircuit Circuit => _circuit;

    /// <summary>Whether it runs by stages (the rounds mode).</summary>
    internal bool Staged => _staged;

    /// <summary>The ticks of the last step.</summary>
    internal int LastTicks { get; private set; }

    /// <summary>The most rows in flight between two ticks of the last step, at this worker.</summary>
    internal long LastPeakInFlight { get; private set; }

    public void Step()
    {
        LastTicks = 0;
        LastPeakInFlight = 0;
        foreach (var export in _exports)
        {
            export.Start();
        }

        try
        {
            if (_staged)
            {
                Run(TrampolineFeed.All);
            }
            else
            {
                Run(TrampolineFeed.Down);
                Run(TrampolineFeed.Up);
            }
        }
        finally
        {
            foreach (var variable in _variables)
            {
                variable.Clear();
            }
        }

        foreach (var export in _exports)
        {
            export.Publish();
        }
    }

    // Feed the imports' part, then what goes round, until nothing does.
    private void Run(TrampolineFeed part)
    {
        var changed = false;
        foreach (var import in _imports)
        {
            changed |= import.Feed(part);
        }

        if (Agreed(changed ? 0 : TrampolinePending.None) == TrampolinePending.None)
        {
            return;
        }

        Tick(long.MinValue);
        while (true)
        {
            var next = Next();
            if (next == TrampolinePending.None)
            {
                return;
            }

            if ((_staged ? next : -next) >= _options.MaxRounds)
            {
                // Unless there is nothing in flight after all.
                foreach (var variable in _variables)
                {
                    variable.DropEmpty();
                }

                if (Next() == TrampolinePending.None)
                {
                    return;
                }

                throw _options.DidNotEnd();
            }

            foreach (var variable in _variables)
            {
                variable.Feed(next);
            }

            Tick(next);
        }
    }

    // The least stage in flight, of all workers.
    private long Next()
    {
        var next = TrampolinePending.None;
        foreach (var variable in _variables)
        {
            next = Math.Min(next, variable.Next);
        }

        return Agreed(next);
    }

    private void Tick(long stage)
    {
        _circuit.Step();
        LastTicks++;
        long inFlight = 0;
        foreach (var variable in _variables)
        {
            variable.Collect(stage);
            inFlight += variable.Count;
        }

        LastPeakInFlight = Math.Max(LastPeakInFlight, inFlight);
        foreach (var export in _exports)
        {
            export.Collect();
        }
    }

    private long Agreed(long mine) => _peers?.Least(mine) ?? mine;

    // ---- Checkpoints: between steps nothing is in flight, so the state is the inner operators'. ----

    public async ValueTask SaveAsync(ISnapshotWriter writer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _circuit.ThrowIfPoisoned();
        for (var i = 0; i < _circuit.Operators.Count; i++)
        {
            if (_circuit.Operators[i] is ISnapshotable inner)
            {
                await inner.SaveAsync(writer.Scoped(FilePrefix(i)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask LoadAsync(ISnapshotReader reader, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        for (var i = 0; i < _circuit.Operators.Count; i++)
        {
            if (_circuit.Operators[i] is ISnapshotable inner)
            {
                await inner.LoadAsync(reader.Scoped(FilePrefix(i)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private const string Inner = "inner";

    /// <summary>What the files of the inner operator at <paramref name="index"/> begin with.</summary>
    internal static string FilePrefix(int index) => string.Create(CultureInfo.InvariantCulture, $"{Inner}{index}.");

    (IOperator Operator, string Prefix) ISnapshotOwner.OwnerOf(string fileName)
    {
        var end = fileName.IndexOf('.', StringComparison.Ordinal);
        return fileName.StartsWith(Inner, StringComparison.Ordinal)
            && int.TryParse(fileName.AsSpan(Inner.Length, end - Inner.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? (_circuit.Operators[index], fileName[..(end + 1)])
            : throw new InvalidOperationException($"internal: '{fileName}' is no file of a trampoline");
    }

    public string SchemaFingerprint => _fingerprint ??= Fingerprint();

    private string Fingerprint()
    {
        var sb = new StringBuilder("trampoline(").Append(_staged ? "rounds" : "linear");
        sb.Append(CultureInfo.InvariantCulture, $",{_imports.Length},{_variables.Length},{_exports.Length})");
        for (var i = 0; i < _circuit.Operators.Count; i++)
        {
            var op = _circuit.Operators[i];
            var type = op is IFingerprintIdentity identity ? identity.FingerprintType : op.GetType();
            sb.Append(CultureInfo.InvariantCulture, $";{i}:").Append(type.FullName);
            if (op is ISnapshotable inner)
            {
                sb.Append('{').Append(inner.SchemaFingerprint).Append('}');
            }
        }

        return sb.ToString();
    }

    // ---- Introspection ----

    public string MetricName => "trampoline";

    public long RetainedRows
    {
        get
        {
            long rows = 0;
            foreach (var op in _circuit.Operators)
            {
                rows += op is IIntrospectable inner ? inner.RetainedRows : 0;
            }

            return rows;
        }
    }

    public long LastOutputRows => _exports.Sum(e => e.LastCount);

    public long? GcFrontier => null;

    public long GcDroppedTotal
    {
        get
        {
            long dropped = 0;
            foreach (var op in _circuit.Operators)
            {
                dropped += op is IIntrospectable inner ? inner.GcDroppedTotal : 0;
            }

            return dropped;
        }
    }

    public MemoryEstimate Memory
    {
        get
        {
            var memory = default(MemoryEstimate);
            foreach (var op in _circuit.Operators)
            {
                if (op is IIntrospectable inner)
                {
                    memory += inner.Memory;
                }
            }

            return memory;
        }
    }
}
