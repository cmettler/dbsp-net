// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;

namespace DbspNet.Core.Operators.Trampoline;

/// <summary>Options of a trampoline (docs/design-trampoline.md).</summary>
internal sealed record TrampolineOptions
{
    /// <summary>The most rounds a step may run (the most hops a row may make, without stages) before it
    /// fails: a trampoline need not end.</summary>
    public int MaxRounds { get; init; } = int.MaxValue;

    /// <summary>Without stages: the rows one tick is fed at most, when more are in flight. What is in
    /// flight is then a block per hop, not a whole round.</summary>
    public int TickRows { get; init; } = 1 << 16;

    /// <summary>When one thread runs a tick for all workers; null: never.</summary>
    public TrampolineTogether? Together { get; init; } = new();

    /// <summary>The name errors give it.</summary>
    public string? Name { get; init; }

    /// <summary>The error of a step that <see cref="MaxRounds"/> stops.</summary>
    internal InvalidOperationException DidNotEnd() => new(
        (Name is null ? "a trampoline" : $"trampoline '{Name}'")
        + string.Create(CultureInfo.InvariantCulture, $" still has rows in flight after {MaxRounds} rounds"));

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxRounds, nameof(MaxRounds));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(TickRows, nameof(TickRows));
    }
}

/// <summary>
/// Builds a trampoline: an ordinary circuit whose output is fed back into it until nothing is in flight
/// (docs/design-trampoline.md). <see cref="Inner"/> builds the inner circuit with every operator there is;
/// <see cref="Import"/>, <see cref="Variable"/> and <see cref="Export"/> are its connections.
/// </summary>
/// <remarks>
/// The variables either all have a stage or none has. With stages (the rounds mode) a row is fed only
/// when every smaller stage is done, and the body may hold any operator, provided each way round the loop
/// raises the stage. Without (the linear mode) the body must be linear in the variables, and in each
/// import monotone or antitone as declared.
/// </remarks>
internal sealed class TrampolineScope
{
    private readonly List<ITrampolineImport> _imports = [];
    private readonly List<ITrampolineVariable> _variables = [];
    private readonly List<ITrampolineExport> _exports = [];
    private readonly TrampolineOptions _options;
    private bool? _staged;

    internal TrampolineScope(CircuitBuilder inner, TrampolineOptions options)
    {
        Inner = inner;
        _options = options;
    }

    /// <summary>The builder of the inner circuit.</summary>
    public CircuitBuilder Inner { get; }

    /// <summary>Where the trampoline is in its step.</summary>
    public TrampolinePhase Phase { get; } = new();

    /// <summary>The outer stream <paramref name="outer"/> in the inner circuit: its change is fed once a step.</summary>
    public Stream<ZSet<TRow, Z64>> Import<TRow>(
        Stream<ZSet<TRow, Z64>> outer, TrampolinePolarity polarity = TrampolinePolarity.Monotone)
        where TRow : notnull
    {
        ArgumentNullException.ThrowIfNull(outer);
        var inner = Input<TRow>();
        inner.Stream.DeltaFormat = outer.DeltaFormat;
        _imports.Add(new TrampolineImport<TRow>(outer, inner, polarity));
        return inner.Stream;
    }

    /// <summary>Rows that go round, by <paramref name="stageOf"/> or, null, in any order. With stages what is built from here on
    /// holds its errors until the step's end (<see cref="HeldErrors"/>).</summary>
    public TrampolineVariable<TRow> Variable<TRow>(Func<TRow, long>? stageOf)
        where TRow : notnull
    {
        if (_staged is { } staged && staged != stageOf is not null)
        {
            throw new InvalidOperationException("a trampoline's variables either all have a stage or none has");
        }

        _staged = stageOf is not null;
        if (stageOf is not null)
        {
            Inner.Held ??= new HeldErrors();
        }

        var variable = new TrampolineVariable<TRow>(Input<TRow>(), stageOf, _options.TickRows);
        _variables.Add(variable);
        return variable;
    }

    /// <summary>The inner stream <paramref name="inner"/> outside: what it summed to over a step's ticks.</summary>
    public Stream<ZSet<TRow, Z64>> Export<TRow>(Stream<ZSet<TRow, Z64>> inner)
        where TRow : notnull
    {
        ArgumentNullException.ThrowIfNull(inner);
        var outer = new Stream<ZSet<TRow, Z64>>(ZSet<TRow, Z64>.Empty) { DeltaFormat = inner.DeltaFormat };
        _exports.Add(new TrampolineExport<TRow>(new InnerOutput<TRow>(inner), outer));
        return outer;
    }

    /// <param name="circuit">The inner circuit.</param>
    /// <param name="exchanges">The exchanges its operators share with the other workers' replicas.</param>
    /// <param name="builder">The outer circuit's builder.</param>
    internal TrampolineOp Seal(RootCircuit circuit, int exchanges, CircuitBuilder builder)
    {
        if (_variables.Count == 0)
        {
            throw new InvalidOperationException("a trampoline needs a variable");
        }

        // A trampoline whose rows all stay where they are runs its ticks alone.
        var (driver, worker) = (exchanges > 0 ? builder.Shared(What(builder), (workers, abort) => new TrampolineDriver(workers, _options, abort)) : null)
            ?? (new TrampolineDriver(1, _options, builder.Abort), 0);
        return new TrampolineOp(circuit, [.. _imports], [.. _variables], [.. _exports], _staged!.Value, Phase, driver, worker, exchanges) { Held = Inner.Held };
    }

    private string What(CircuitBuilder builder) =>
        $"run the trampoline {_options.Name}{(builder.BuildLabel is { } view ? $" of the view {view}" : "")}, whose rows go from worker to worker";

    private InnerInput<TRow> Input<TRow>()
        where TRow : notnull
    {
        var (handle, stream) = Inner.Input(ZSet<TRow, Z64>.Empty, static (a, b) => a.Plus(b));
        return new InnerInput<TRow>(handle, stream);
    }
}

/// <summary>Entry point: <see cref="Trampoline"/>.</summary>
internal static class TrampolineOperators
{
    /// <summary>
    /// Add a trampoline to the circuit: <paramref name="body"/> builds its inner circuit through a
    /// <see cref="TrampolineScope"/> and returns what the outer circuit reads (exported streams).
    /// </summary>
    public static TResult Trampoline<TResult>(
        this CircuitBuilder builder, Func<TrampolineScope, TResult> body, TrampolineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(body);
        options ??= new TrampolineOptions();
        options.Validate();
        TResult result = default!;
        TrampolineScope? scope = null;
        var exchanges = builder.Exchanges;
        var circuit = builder.BuildInner(inner =>
        {
            scope = new TrampolineScope(inner, options);
            result = body(scope);
        });
        builder.AddRawOperator(scope!.Seal(circuit, builder.Exchanges - exchanges, builder));
        return result;
    }
}
