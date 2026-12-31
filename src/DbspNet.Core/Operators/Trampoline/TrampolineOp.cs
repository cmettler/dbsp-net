// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text;
using DbspNet.Core.Circuit;
using DbspNet.Core.Circuit.Operators;
using DbspNet.Core.Operators.Stateful;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>
/// A trampoline (docs/design-trampoline.md): one step of the outer circuit steps the inner circuit until none of its rows
/// are in flight. This is one worker's part of it. What it does when, the <see cref="TrampolineDriver"/> says, which it
/// shares with its replicas on the other workers if rows move between them.
/// </summary>
/// <remarks>State is the inner operators' and nothing else, since a step ends with nothing in flight.</remarks>
internal sealed class TrampolineOp : IMeetingOperator, ISnapshotable, ISnapshotOwner, IIntrospectable
{
    /// <summary>The stage of what the imports are fed: before all others.</summary>
    internal const long Imports = long.MinValue;

    private readonly RootCircuit _circuit;
    private readonly ITrampolineImport[] _imports;
    private readonly ITrampolineVariable[] _variables;
    private readonly ITrampolineExport[] _exports;
    private readonly bool _staged;
    private readonly TrampolinePhase _phase;
    private readonly TrampolineDriver _driver;
    private readonly int _worker;
    private readonly int _exchanges;
    private long _imported;
    private string? _fingerprint;

    /// <param name="circuit">The inner circuit.</param>
    /// <param name="imports">What it is fed from outside.</param>
    /// <param name="variables">What it is fed of its own.</param>
    /// <param name="exports">What it gives.</param>
    /// <param name="staged">Whether it runs by stages (the rounds mode).</param>
    /// <param name="phase">Where its operators read which part of the change they were fed.</param>
    /// <param name="driver">Its control.</param>
    /// <param name="worker">Which of the driver's replicas this is.</param>
    /// <param name="exchanges">The exchanges that the inner circuit's operators share with their replicas; 0 when no row
    /// moves between workers.</param>
    internal TrampolineOp(
        RootCircuit circuit,
        ITrampolineImport[] imports,
        ITrampolineVariable[] variables,
        ITrampolineExport[] exports,
        bool staged,
        TrampolinePhase phase,
        TrampolineDriver driver,
        int worker,
        int exchanges)
    {
        _circuit = circuit;
        _imports = imports;
        _variables = variables;
        _exports = exports;
        _staged = staged;
        _phase = phase;
        _driver = driver;
        _worker = worker;
        _exchanges = exchanges;
        driver.Join(worker, this);
    }

    /// <summary>The inner circuit.</summary>
    internal RootCircuit Circuit => _circuit;

    /// <summary>Whether it runs by stages (the rounds mode).</summary>
    internal bool Staged => _staged;

    /// <summary>The errors of this step so far, with rounds.</summary>
    internal HeldErrors? Held { get; init; }

    /// <summary>Its control (tests, diagnostics).</summary>
    internal TrampolineDriver Driver => _driver;

    /// <summary>What goes round.</summary>
    internal IReadOnlyList<ITrampolineVariable> Variables => _variables;

    /// <summary>Diagnostics only: called after each tick, when the variables have what it wrote.</summary>
    internal Action? AfterTick { get; set; }

    /// <summary>The ticks of the last step.</summary>
    internal int LastTicks { get; private set; }

    /// <summary>The most rows in flight between two ticks of the last step, at this worker.</summary>
    internal long LastPeakInFlight { get; private set; }

    /// <summary>The rows in flight between two ticks of the last step, over all of them, at this worker.</summary>
    internal long LastInFlight { get; private set; }

    public void Step()
    {
        Send();
        Meet();
        Receive();
    }

    // ---- Its step in halves: a trampoline in a branch of one whose replicas one thread steps. ----

    // The inner circuit's and the driver.
    int IMeetingOperator.Exchanges => _exchanges == 0 ? 0 : _exchanges + 1;

    public void Send()
    {
        LastTicks = 0;
        LastPeakInFlight = 0;
        LastInFlight = 0;
        foreach (var export in _exports)
        {
            export.Start();
        }
    }

    public void Meet()
    {
        try
        {
            while (true)
            {
                var turn = _driver.Next(_worker);
                switch (turn.Work)
                {
                    case TrampolineWork.Done:
                        return;
                    case TrampolineWork.Import:
                        Import(turn.Feed);
                        break;
                    case TrampolineWork.Tick:
                        Feed(turn.Stage);
                        _circuit.Step();
                        Collect(turn.Stage);
                        break;
                    case TrampolineWork.RestOfTick:
                        _circuit.GoOn();
                        Collect(turn.Stage);
                        break;
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Not when another worker has failed: a thread that steps for this one may still be at it.
            Forget();
            throw;
        }
    }

    bool IMeetingOperator.MeetHere(long latest) => _driver.GoOnHere(latest);

    void IMeetingOperator.HasMet()
    {
    }

    public void Receive()
    {
        foreach (var export in _exports)
        {
            export.Publish();
        }
    }

    // ---- What the driver asks and does, on the thread of whichever worker decides. ----

    /// <summary>Whether one thread can run a tick for all replicas now.</summary>
    internal bool CanTickTogether => _circuit.CanStepTogether(_exchanges);

    /// <summary>The rows of the imports' change, all parts of it.</summary>
    internal long ImportRows
    {
        get
        {
            long rows = 0;
            foreach (var import in _imports)
            {
                rows += import.Rows;
            }

            return rows;
        }
    }

    /// <summary>The least stage in flight here.</summary>
    internal long Next
    {
        get
        {
            var next = TrampolinePending.None;
            foreach (var variable in _variables)
            {
                next = Math.Min(next, variable.Next);
            }

            return next;
        }
    }

    /// <summary>About how many rows <see cref="Feed"/> has for a tick at <paramref name="stage"/>.</summary>
    internal long RowsAt(long stage)
    {
        if (stage == Imports)
        {
            return _imported;
        }

        long rows = 0;
        foreach (var variable in _variables)
        {
            rows += variable.RowsAt(stage);
        }

        return rows;
    }

    /// <summary>Hand the next tick <paramref name="part"/> of the imports' change.</summary>
    internal void Import(TrampolineFeed part)
    {
        _imported = 0;
        _phase.Now = part;
        foreach (var import in _imports)
        {
            _imported += import.Feed(part);
        }
    }

    /// <summary>Hand the next tick the rows in flight at <paramref name="stage"/>.</summary>
    internal void Feed(long stage)
    {
        if (stage == Imports)
        {
            return;
        }

        foreach (var variable in _variables)
        {
            variable.Feed(stage);
        }
    }

    /// <summary>Take what the tick at <paramref name="stage"/> gave.</summary>
    internal void Collect(long stage)
    {
        LastTicks++;
        long inFlight = 0;
        foreach (var variable in _variables)
        {
            variable.Collect(stage);
            inFlight += variable.Count;
        }

        LastPeakInFlight = Math.Max(LastPeakInFlight, inFlight);
        LastInFlight += inFlight;
        foreach (var export in _exports)
        {
            export.Collect();
        }

        AfterTick?.Invoke();
    }

    internal void DropEmpty()
    {
        foreach (var variable in _variables)
        {
            variable.DropEmpty();
        }
    }

    /// <summary>Drop the rows in flight (a step that failed).</summary>
    internal void Forget()
    {
        foreach (var variable in _variables)
        {
            variable.Clear();
        }

        Held?.Clear();
    }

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
            sb.Append(CultureInfo.InvariantCulture, $";{i}:").Append(StableTypeName.Of(type));
            if (op is IFingerprintPlacement placed)
            {
                sb.Append('@').Append(placed.FingerprintPlacement);
            }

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
