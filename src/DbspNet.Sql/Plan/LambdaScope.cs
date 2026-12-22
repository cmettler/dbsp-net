// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// The lambdas whose bodies the resolver is in, the innermost last (docs/design-lambdas.md): each lambda's parameters
/// with the types its function gave them. A <see cref="LambdaParameterReference"/> resolves against it to a
/// <see cref="ResolvedLambdaParameter"/>. A barrier stands where an expression inside a lambda is evaluated outside it,
/// in an aggregate's arguments and in a window function: a parameter of a lambda beyond the barrier is refused there
/// with the barrier's message, as DuckDB refuses it.
/// </summary>
/// <remarks>
/// Thread-static, like <see cref="SqlDialectMode"/>: resolution runs on one thread, and every entry is left in a
/// <c>finally</c>, so a failed resolution leaves the scope as it found it.
/// </remarks>
internal static class LambdaScope
{
    /// <summary>A lambda's parameters (<see cref="Barrier"/> null), or a barrier (its message).</summary>
    private sealed record Frame(IReadOnlyList<string>? Names, IReadOnlyList<SqlType>? Types, string? Barrier);

    [ThreadStatic]
    private static List<Frame>? _frames;

    private static List<Frame> Frames => _frames ??= [];

    /// <summary>The DuckDB message for an aggregate over a lambda's parameter.</summary>
    public const string AggregateBarrier = "aggregate functions cannot reference lambda parameters";

    /// <summary>The message for a window function over a lambda's parameter (DuckDB fails with an internal error).</summary>
    public const string WindowBarrier = "window functions cannot reference lambda parameters";

    /// <summary>Within a lambda's body: its <paramref name="names"/> typed <paramref name="types"/>.</summary>
    public static Exit Enter(IReadOnlyList<string> names, IReadOnlyList<SqlType> types) => Push(new Frame(names, types, null));

    /// <summary>Beyond here, a parameter of a lambda around is refused with <paramref name="message"/>.</summary>
    public static Exit Barrier(string message) => Push(new Frame(null, null, message));

    private static Exit Push(Frame frame)
    {
        Frames.Add(frame);
        return new Exit(Frames.Count);
    }

    /// <summary>Leaves the frame its <see cref="Enter"/> or <see cref="Barrier"/> entered.</summary>
    public readonly struct Exit(int depth) : IDisposable
    {
        public void Dispose()
        {
            if (Frames.Count != depth)
            {
                throw new InvalidOperationException("internal: a lambda scope left out of order");
            }

            Frames.RemoveAt(depth - 1);
        }
    }

    /// <summary>
    /// The parameter <paramref name="name"/> names, numbered from the innermost lambda (the parser made the name a
    /// parameter's). Beyond a barrier, or with none around but a barrier standing, it is refused with the barrier's
    /// message: an aggregate or a window function is resolved before the lambdas around it are, so its lambda's
    /// parameter is out of scope then.
    /// </summary>
    public static ResolvedLambdaParameter Resolve(string name) =>
        Find(name, out var barrier)
        ?? throw new ResolveException(barrier ?? $"the lambda parameter '{name}' is read outside its lambda");

    /// <summary>The lambda parameter <paramref name="name"/> names, or null where no lambda around has one; refused
    /// beyond a barrier.</summary>
    private static ResolvedLambdaParameter? Find(string name, out string? barrier)
    {
        var frames = Frames;
        var depth = 0;
        barrier = null;
        for (var f = frames.Count - 1; f >= 0; f--)
        {
            var frame = frames[f];
            if (frame.Barrier is not null)
            {
                barrier ??= frame.Barrier;
                continue;
            }

            for (var i = 0; i < frame.Names!.Count; i++)
            {
                if (string.Equals(frame.Names[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return barrier is null
                        ? new ResolvedLambdaParameter(depth, i, frame.Types![i])
                        : throw new ResolveException(barrier);
                }
            }

            depth++;
        }

        return null;
    }

    /// <summary>
    /// A dotted name read as a lambda parameter's field: <c>s.a.b</c> (the parser's qualifier <c>s</c>, name
    /// <c>a.b</c>) is the field <c>b</c> of the field <c>a</c> of the parameter <c>s</c>, an error where the STRUCT has
    /// no such field. Null where no lambda around has a parameter named by the qualifier, or where that parameter is no
    /// STRUCT: DuckDB then reads the name as an enclosing query's column. With <paramref name="strict"/> such a
    /// parameter is DuckDB's error instead, for a name nothing else answers to.
    /// </summary>
    public static ResolvedExpression? TryField(ColumnReference cr, bool strict = false)
    {
        if (cr.Qualifier is null || Find(cr.Qualifier, out _) is not { } parameter
            || (parameter.Type is not SqlStructType && !strict))
        {
            return null;
        }

        ResolvedExpression value = parameter;
        foreach (var field in cr.Name.Split('.'))
        {
            value = DbspNet.Sql.Expressions.StructValues.Access(value, field);
        }

        return value;
    }
}
