// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using DbspNet.Sql.Parser;

namespace DbspNet.Sql.Flummi;

/// <summary>A statement of a Flummi program (docs/design-flummi.md).</summary>
internal abstract record FlummiStatement(SourcePosition At);

/// <summary><c>{ s; …; s }</c>.</summary>
internal sealed record BlockStatement(IReadOnlyList<FlummiStatement> Statements, SourcePosition At) : FlummiStatement(At);

/// <summary><c>DECLARE v, …, v : §type§</c>.</summary>
internal sealed record DeclareStatement(IReadOnlyList<FlummiVariable> Variables, SqlBox Type, SourcePosition At) : FlummiStatement(At);

/// <summary><c>LET v = e, …, v = e</c>: all at once, each expression over the values before.</summary>
internal sealed record LetStatement(IReadOnlyList<FlummiAssignment> Assignments, SourcePosition At) : FlummiStatement(At);

/// <summary><c>EMIT v, …, v</c>: a row of the result.</summary>
internal sealed record EmitStatement(IReadOnlyList<FlummiVariable> Variables, SourcePosition At) : FlummiStatement(At);

internal sealed record StopStatement(SourcePosition At) : FlummiStatement(At);

internal sealed record NoopStatement(SourcePosition At) : FlummiStatement(At);

internal sealed record IfStatement(SqlBox Condition, FlummiStatement Then, FlummiStatement? Else, SourcePosition At) : FlummiStatement(At);

internal sealed record LoopStatement(FlummiStatement Body, SourcePosition At) : FlummiStatement(At);

internal sealed record BreakStatement(SourcePosition At) : FlummiStatement(At);

internal sealed record ContinueStatement(SourcePosition At) : FlummiStatement(At);

/// <summary><c>FORK v, …, v = q</c>: the sibling once for each row of a query.</summary>
internal sealed record ForkStatement(IReadOnlyList<FlummiVariable> Variables, SqlBox Query, SourcePosition At) : FlummiStatement(At);

/// <summary><c>GATHER [v = a, …] [BY v, …]</c>: the siblings that are here in the same round become one per group.</summary>
internal sealed record GatherStatement(
    IReadOnlyList<FlummiAssignment> Assignments, IReadOnlyList<FlummiVariable> By, SourcePosition At) : FlummiStatement(At);

/// <summary><c>SYNC [BY v, …]</c>: wait until every sibling of the group is here.</summary>
internal sealed record SyncStatement(IReadOnlyList<FlummiVariable> By, SourcePosition At) : FlummiStatement(At);

internal sealed record FlummiVariable(string Name, SourcePosition At);

internal sealed record FlummiAssignment(FlummiVariable Target, SqlBox Value);

/// <summary>Embedded SQL, <c>§ … §[v, …]</c>: text, and between its pieces the variables it reads.</summary>
/// <param name="Text">The pieces of text, one more than <paramref name="Variables"/>.</param>
/// <param name="Variables">The variables, in the order they are read.</param>
/// <param name="At">Where it begins.</param>
internal sealed record SqlBox(IReadOnlyList<string> Text, IReadOnlyList<FlummiVariable> Variables, SourcePosition At)
{
    /// <summary>The SQL with <paramref name="value"/> for each variable.</summary>
    public string Fill(Func<string, string> value)
    {
        var sql = new System.Text.StringBuilder(Text[0]);
        for (var i = 0; i < Variables.Count; i++)
        {
            sql.Append(value(Variables[i].Name)).Append(Text[i + 1]);
        }

        // What follows must not end in the comment.
        return Text[^1].Contains("--", StringComparison.Ordinal) ? sql.Append('\n').ToString() : sql.ToString();
    }

    public override string ToString() => $"§{Fill(v => "{" + v + "}")}§";
}

/// <summary>A Flummi program that cannot be compiled.</summary>
public sealed class FlummiException : Exception
{
    /// <summary>Create the error of what is at <paramref name="position"/>.</summary>
    public FlummiException(string message, SourcePosition position, Exception? inner = null)
        : base($"{message} (at {position})", inner)
    {
        Position = position;
    }

    /// <summary>Where in the program.</summary>
    public SourcePosition Position { get; }
}
