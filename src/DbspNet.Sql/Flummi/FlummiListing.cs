// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Parser;

namespace DbspNet.Sql.Flummi;

/// <summary>An instruction of a <see cref="FlummiListing"/>.</summary>
internal abstract record Instruction(SourcePosition At);

/// <summary>Assign, all at once.</summary>
internal sealed record Assign(IReadOnlyList<FlummiAssignment> Assignments, SourcePosition At) : Instruction(At);

/// <summary>Give a row of the result.</summary>
internal sealed record Emit(IReadOnlyList<FlummiVariable> Variables, SourcePosition At) : Instruction(At);

/// <summary>Go to <see cref="Target"/> unless <paramref name="Condition"/> holds.</summary>
internal sealed record Unless(SqlBox Condition, SourcePosition At) : Instruction(At)
{
    public int Target { get; set; }
}

/// <summary>Go to <see cref="Target"/>.</summary>
internal sealed record Jump(SourcePosition At) : Instruction(At)
{
    public int Target { get; set; }

    /// <summary>Whether the sibling goes on there in the next round only: a jump back, and the arrival at a SYNC.</summary>
    public bool EndsRound { get; init; }
}

/// <summary>Become a sibling for each row of a query.</summary>
internal sealed record Fork(IReadOnlyList<FlummiVariable> Variables, SqlBox Query, SourcePosition At) : Instruction(At);

/// <summary>Become one sibling per group.</summary>
internal sealed record Gather(
    IReadOnlyList<FlummiAssignment> Assignments, IReadOnlyList<FlummiVariable> By, SourcePosition At) : Instruction(At);

/// <summary>Stay here for another round unless every other sibling of the group is here.</summary>
internal sealed record Wait(IReadOnlyList<FlummiVariable> By, SourcePosition At) : Instruction(At);

/// <summary>
/// A Flummi program as a list of instructions, numbered from 1 in the order of the text, and what is known of each: whether
/// a sibling can get there, and which variables are read from there on.
/// </summary>
/// <remarks>
/// All control is a jump: forward within a round, back to the head of a loop from one round to the next. So a round is
/// one pass over the list, in which every instruction is met once, with all siblings that are there.
/// </remarks>
internal sealed class FlummiListing
{
    private readonly List<Instruction> _instructions = [];
    private readonly Stack<(int Head, List<Jump> Breaks)> _loops = new();
    private readonly List<Jump> _stops = [];
    private HashSet<string>[] _live = [];
    private bool[] _reached = [];

    private FlummiListing()
    {
    }

    /// <summary>The number behind the last instruction: a sibling there has ended.</summary>
    public int End => _instructions.Count + 1;

    /// <summary>The types the program declares.</summary>
    public Dictionary<string, SqlBox> Declared { get; } = new(StringComparer.Ordinal);

    /// <summary>The variables a SYNC compares: a sibling's values matter to others for as long as it goes on.</summary>
    public HashSet<string> Compared { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether siblings notice one another.</summary>
    public bool IsConcurrent { get; private set; }

    public Instruction this[int number] => _instructions[number - 1];

    /// <summary>Whether a sibling can get to an instruction.</summary>
    public bool IsReached(int number) => number == End || _reached[number];

    /// <summary>The variables that are read from an instruction on, before they are written.</summary>
    public IReadOnlySet<string> LiveAt(int number) => _live[number];

    /// <summary>Where siblings begin a round, but for the first.</summary>
    public IEnumerable<int> Heads =>
        Enumerable.Range(1, End - 1).Where(IsReached).Select(i => this[i]).OfType<Jump>().Where(j => j.EndsRound).Select(j => j.Target)
            .Distinct().Order();

    public static FlummiListing Of(FlummiStatement program)
    {
        var listing = new FlummiListing();
        listing.Add(program);
        foreach (var stop in listing._stops)
        {
            stop.Target = listing.End;
        }

        listing.Reach();
        listing.CheckWritten();
        listing.FindLive();
        return listing;
    }

    private void Add(FlummiStatement statement)
    {
        switch (statement)
        {
            case BlockStatement s:
                foreach (var inner in s.Statements)
                {
                    Add(inner);
                }

                break;
            case DeclareStatement s:
                foreach (var variable in s.Variables)
                {
                    if (!Declared.TryAdd(variable.Name, s.Type))
                    {
                        throw new FlummiException($"variable '{variable.Name}' is declared twice", variable.At);
                    }
                }

                break;
            case LetStatement s:
                _instructions.Add(new Assign(s.Assignments, s.At));
                break;
            case EmitStatement s:
                _instructions.Add(new Emit(s.Variables, s.At));
                break;
            case StopStatement s:
                var stop = new Jump(s.At);
                _instructions.Add(stop);
                _stops.Add(stop);
                break;
            case IfStatement s:
                var unless = new Unless(s.Condition, s.At);
                _instructions.Add(unless);
                Add(s.Then);
                if (s.Else is null)
                {
                    unless.Target = End;
                    break;
                }

                var over = new Jump(s.Else.At);
                _instructions.Add(over);
                unless.Target = End;
                Add(s.Else);
                over.Target = End;
                break;
            case LoopStatement s:
                var head = End;
                _loops.Push((head, []));
                Add(s.Body);
                _instructions.Add(new Jump(s.At) { Target = head, EndsRound = true });
                foreach (var exit in _loops.Pop().Breaks)
                {
                    exit.Target = End;
                }

                break;
            case BreakStatement s:
                var leave = new Jump(s.At);
                _instructions.Add(leave);
                _loops.Peek().Breaks.Add(leave);
                break;
            case ContinueStatement s:
                _instructions.Add(new Jump(s.At) { Target = _loops.Peek().Head, EndsRound = true });
                break;
            case ForkStatement s:
                _instructions.Add(new Fork(s.Variables, s.Query, s.At));
                break;
            case GatherStatement s:
                IsConcurrent = true;
                _instructions.Add(new Gather(s.Assignments, s.By, s.At));
                break;
            case SyncStatement s:
                IsConcurrent = true;
                _instructions.Add(new Jump(s.At) { Target = End + 1, EndsRound = true });
                _instructions.Add(new Wait(s.By, s.At));
                Compared.UnionWith(s.By.Select(v => v.Name));
                break;
            case NoopStatement:
                break;
            default:
                throw new InvalidOperationException($"unexpected statement {statement.GetType().Name}");
        }
    }

    private IEnumerable<int> After(int number) => this[number] switch
    {
        Jump j => [j.Target],
        Unless u => [number + 1, u.Target],
        _ => [number + 1],
    };

    /// <summary>The variables an instruction reads.</summary>
    private static IEnumerable<FlummiVariable> Reads(Instruction instruction) => instruction switch
    {
        Assign a => a.Assignments.SelectMany(x => x.Value.Variables),
        Emit e => e.Variables,
        Unless u => u.Condition.Variables,
        Fork f => f.Query.Variables,
        Gather g => g.Assignments.SelectMany(x => x.Value.Variables).Concat(g.By),
        Wait w => w.By,
        _ => [],
    };

    /// <summary>The variables an instruction writes.</summary>
    public static IEnumerable<FlummiVariable> Writes(Instruction instruction) => instruction switch
    {
        Assign a => a.Assignments.Select(x => x.Target),
        Fork f => f.Variables,
        Gather g => g.Assignments.Select(x => x.Target),
        _ => [],
    };

    private void Reach()
    {
        _reached = new bool[End + 1];
        var next = new Stack<int>([1]);
        while (next.TryPop(out var number))
        {
            if (number < End && !_reached[number])
            {
                _reached[number] = true;
                foreach (var after in After(number))
                {
                    next.Push(after);
                }
            }
        }
    }

    // On every way to a read there is a write.
    private void CheckWritten()
    {
        var written = new HashSet<string>?[End + 1];
        written[1] = new HashSet<string>(StringComparer.Ordinal);
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 1; i < End; i++)
            {
                if (written[i] is not { } before)
                {
                    continue;
                }

                var behind = new HashSet<string>(before, StringComparer.Ordinal);
                behind.UnionWith(Writes(this[i]).Select(v => v.Name));
                foreach (var after in After(i))
                {
                    if (written[after] is not { } known)
                    {
                        written[after] = new HashSet<string>(behind, StringComparer.Ordinal);
                        changed = true;
                    }
                    else if (!known.IsSubsetOf(behind))
                    {
                        known.IntersectWith(behind);
                        changed = true;
                    }
                }
            }
        }

        for (var i = 1; i < End; i++)
        {
            if (written[i] is { } before && Reads(this[i]).FirstOrDefault(v => !before.Contains(v.Name)) is { } unwritten)
            {
                throw new FlummiException($"variable '{unwritten.Name}' is read before it is written", unwritten.At);
            }
        }
    }

    private void FindLive()
    {
        _live = [.. Enumerable.Range(0, End + 1).Select(_ => new HashSet<string>(StringComparer.Ordinal))];
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = End - 1; i > 0; i--)
            {
                if (!_reached[i])
                {
                    continue;
                }

                var live = new HashSet<string>(After(i).SelectMany(a => _live[a]), StringComparer.Ordinal);
                live.ExceptWith(Writes(this[i]).Select(v => v.Name));
                live.UnionWith(Reads(this[i]).Select(v => v.Name));
                if (!live.SetEquals(_live[i]))
                {
                    _live[i] = live;
                    changed = true;
                }
            }
        }
    }
}
