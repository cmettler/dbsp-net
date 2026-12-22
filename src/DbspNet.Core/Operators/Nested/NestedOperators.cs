// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Circuit;

namespace DbspNet.Core.Operators.Nested;

/// <summary>
/// <see cref="CircuitBuilder"/> entry point for the nested circuit, DBSP's incremental recursion. See
/// <see cref="NestedScope"/> for the operators usable in the loop and <c>docs/design-nested-circuit.md</c>.
/// </summary>
public static class NestedOperators
{
    /// <summary>
    /// Wire a nested circuit, DBSP's incremental recursion: <paramref name="body"/> imports outer
    /// streams, declares variables and wires the loop from the scope's operators — joins,
    /// <c>DISTINCT</c>, aggregates, differences, any of them reading the variables — and exports
    /// what leaves the loop. Each outer step runs the loop until a fixpoint (or for
    /// <see cref="NestedLoopOptions.Rounds"/>), and every export carries the change of its stream's
    /// final value. The loop's state persists across steps, so a step costs what it changes. See
    /// <see cref="NestedScope"/> and <c>docs/design-nested-circuit.md</c>.
    /// </summary>
    /// <param name="builder">The owning circuit builder.</param>
    /// <param name="body">Wires the loop; returns whatever the caller needs (typically the exports).</param>
    /// <param name="options">How the loop ends; <see cref="NestedLoopOptions.Default"/> when null.</param>
    /// <typeparam name="TResult">What <paramref name="body"/> returns.</typeparam>
    public static TResult Nested<TResult>(
        this CircuitBuilder builder,
        Func<NestedScope, TResult> body,
        NestedLoopOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(body);

        var scope = new NestedScope();
        var result = body(scope);
        builder.AddRawOperator(scope.Seal(options ?? NestedLoopOptions.Default));
        return result;
    }
}
