// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text;
using DbspNet.Sql.Flummi;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// What a Flummi program means (docs/design-flummi.md, The language), statement by statement over lists of siblings.
/// Nothing is translated: a statement takes the siblings that come to it in a round and gives those that leave it, and
/// DuckDB only computes the SQL between the boxes. So this shares the parser with the compiler and nothing else.
/// </summary>
internal sealed class FlummiByDefinition
{
    private const int MostRounds = 1000;

    private readonly DuckDBConnection _duck;
    private readonly List<string> _emitted = [];

    // The variables read behind a GATHER.
    private readonly Dictionary<GatherStatement, HashSet<string>> _read = new(ReferenceEqualityComparer.Instance);

    // The siblings that a round begins with, at the head of a loop or at a SYNC; and those of the next.
    private Dictionary<FlummiStatement, List<Sibling>> _here = new(ReferenceEqualityComparer.Instance);
    private Dictionary<FlummiStatement, List<Sibling>> _next = new(ReferenceEqualityComparer.Instance);

    private FlummiByDefinition(DuckDBConnection duck) => _duck = duck;

    /// <summary>The rows the program gives over the tables of <paramref name="duck"/>, each as its values with commas.</summary>
    public static List<string> Run(string program, DuckDBConnection duck)
    {
        var run = new FlummiByDefinition(duck);
        var root = FlummiParser.Parse(program);
        run.Reads(root, [], [], []);
        List<Sibling> begin = [new Sibling()];
        for (var round = 0; begin.Count > 0 || run._here.Count > 0; round++)
        {
            Assert.True(round < MostRounds, $"after {MostRounds} rounds the program goes on:\n{program}");
            run.Do(root, begin, [], []);
            begin = [];
            (run._here, run._next) = (run._next, new(ReferenceEqualityComparer.Instance));
        }

        return run._emitted;
    }

    /// <summary>What a round does at <paramref name="statement"/> and in it. It is asked in every round, whether a sibling
    /// comes or not: one may be in a loop in it.</summary>
    /// <returns>The siblings that go on behind it.</returns>
    private List<Sibling> Do(FlummiStatement statement, List<Sibling> come, List<Sibling> broken, List<Sibling> continued)
    {
        switch (statement)
        {
            case BlockStatement block:
                return block.Statements.Aggregate(come, (siblings, s) => Do(s, siblings, broken, continued));

            case DeclareStatement or NoopStatement:
                return come;

            case StopStatement:
                return [];

            case BreakStatement:
                broken.AddRange(come);
                return [];

            case ContinueStatement:
                continued.AddRange(come);
                return [];

            case EmitStatement emit:
                _emitted.AddRange(come.Select(s => string.Join(",", emit.Variables.Select(v => Text(s[v.Name])))));
                return come;

            case LetStatement let:
                foreach (var (i, values) in Ask(
                    come, s => $"SELECT s.\"@i\", {string.Join(", ", let.Assignments.Select(a => Cast(a.Target, $"({a.Value.Fill(Column)})")))} FROM {s}"))
                {
                    come[i] = come[i].With(let.Assignments.Select(a => a.Target), values);
                }

                return come;

            case IfStatement choice:
                var holds = Ask(come, s => $"SELECT s.\"@i\" FROM {s} WHERE {choice.Condition.Fill(Column)}").Select(r => r.Index).ToHashSet();
                List<Sibling> then = [.. come.Where((_, i) => holds.Contains(i))];
                List<Sibling> otherwise = [.. come.Where((_, i) => !holds.Contains(i))];
                return [
                    .. Do(choice.Then, then, broken, continued),
                    .. choice.Else is { } other ? Do(other, otherwise, broken, continued) : otherwise];

            case LoopStatement loop:
                // Going in takes no time and leaving takes none; going round does.
                List<Sibling> left = [];
                List<Sibling> round = [];
                round.AddRange(Do(loop.Body, [.. come, .. Here(loop)], left, round));
                Later(loop, round);
                return left;

            case ForkStatement fork:
                return [
                    .. Ask(come, s =>
                            $"SELECT s.\"@i\", {string.Join(", ", fork.Variables.Select(v => Cast(v, $"q.\"{v.Name}\"")))} "
                            + $"FROM {s}, LATERAL ({fork.Query.Fill(Column)}) AS q({string.Join(", ", fork.Variables.Select(v => $"\"{v.Name}\""))})")
                        .Select(r => come[r.Index].With(fork.Variables, r.Values))];

            case GatherStatement gather:
                // Nobody is no group.
                if (come.Count == 0)
                {
                    return [];
                }

                // Siblings meet by what is read of them further on, too, unless they are given it here.
                List<string> by = [.. gather.By.Select(v => v.Name).Union(_read[gather].Except(gather.Assignments.Select(a => a.Target.Name)))];
                var items = by.Select(Column).Concat(gather.Assignments.Select(a => Cast(a.Target, $"({a.Value.Fill(Column)})")));
                var groups = by.Count == 0 ? string.Empty : $" GROUP BY {string.Join(", ", by.Select(Column))}";
                return [
                    .. Ask(come, s => $"SELECT {string.Join(", ", items.Prepend("0"))} FROM {s}{groups}")
                        .Select(r => new Sibling().With([.. by.Select(v => new FlummiVariable(v, gather.At)), .. gather.Assignments.Select(a => a.Target)], r.Values))];

            case SyncStatement sync:
                Later(sync, come);
                var waiting = Here(sync).ToLookup(w => _here.Any(place => place.Key != (FlummiStatement)sync
                    && place.Value.Exists(o => sync.By.All(v => Equals(o.GetValueOrDefault(v.Name), w[v.Name])))));
                Later(sync, waiting[true]);
                return [.. waiting[false]];

            default:
                throw new InvalidOperationException(statement.GetType().Name);
        }
    }

    /// <summary>The variables that are read from <paramref name="statement"/> on before they are written, on some way.</summary>
    /// <param name="statement">The statement.</param>
    /// <param name="behind">Those that are behind it.</param>
    /// <param name="atBreak">Those that are behind the loop it is in.</param>
    /// <param name="atContinue">Those that are at the head of that loop.</param>
    private HashSet<string> Reads(FlummiStatement statement, HashSet<string> behind, HashSet<string> atBreak, HashSet<string> atContinue)
    {
        static IEnumerable<string> Names(IEnumerable<FlummiVariable> variables) => variables.Select(v => v.Name);
        switch (statement)
        {
            case BlockStatement block:
                return block.Statements.Reverse().Aggregate(behind, (reads, s) => Reads(s, reads, atBreak, atContinue));
            case StopStatement:
                return [];
            case BreakStatement:
                return atBreak;
            case ContinueStatement:
                return atContinue;
            case EmitStatement emit:
                return [.. behind, .. Names(emit.Variables)];
            case LetStatement let:
                return [.. behind.Except(let.Assignments.Select(a => a.Target.Name)), .. let.Assignments.SelectMany(a => Names(a.Value.Variables))];
            case ForkStatement fork:
                return [.. behind.Except(Names(fork.Variables)), .. Names(fork.Query.Variables)];
            case GatherStatement gather:
                _read[gather] = behind;
                return [
                    .. behind.Except(gather.Assignments.Select(a => a.Target.Name)), .. Names(gather.By),
                    .. gather.Assignments.SelectMany(a => Names(a.Value.Variables))];
            case SyncStatement sync:
                return [.. behind, .. Names(sync.By)];
            case IfStatement choice:
                return [
                    .. Names(choice.Condition.Variables), .. Reads(choice.Then, behind, atBreak, atContinue),
                    .. choice.Else is { } other ? Reads(other, behind, atBreak, atContinue) : behind];
            case LoopStatement loop:
                HashSet<string> head = [];
                while (true)
                {
                    var again = Reads(loop.Body, head, behind, head);
                    if (again.SetEquals(head))
                    {
                        return head;
                    }

                    head = again;
                }

            default:
                return behind;
        }
    }

    private List<Sibling> Here(FlummiStatement at) => _here.GetValueOrDefault(at) ?? [];

    private void Later(FlummiStatement at, IEnumerable<Sibling> siblings)
    {
        foreach (var sibling in siblings)
        {
            if (!_next.TryGetValue(at, out var there))
            {
                _next[at] = there = [];
            }

            there.Add(sibling);
        }
    }

    // The rows of a query over the siblings, s: a sibling's number, and values.
    private List<(int Index, object?[] Values)> Ask(List<Sibling> siblings, Func<string, string> query)
    {
        var rows = new List<(int, object?[])>();
        if (siblings.Count == 0)
        {
            return rows;
        }

        var names = siblings.SelectMany(s => s.Keys).Distinct().Order(StringComparer.Ordinal).ToList();
        var values = new StringBuilder("(VALUES ");
        for (var i = 0; i < siblings.Count; i++)
        {
            values.Append(i == 0 ? "(" : ", (").Append(i);
            foreach (var name in names)
            {
                values.Append(", ").Append(siblings[i].GetValueOrDefault(name) switch
                {
                    null => $"CAST(NULL AS {Type(name)})",
                    string text => $"'{text.Replace("'", "''", StringComparison.Ordinal)}'",
                    var number => Text(number),
                });
            }

            values.Append(')');
        }

        values.Append(") AS s(\"@i\"").Append(string.Concat(names.Select(n => $", \"{n}\""))).Append(')');
        using var command = _duck.CreateCommand();
        command.CommandText = query(values.ToString());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add((
                Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                [.. Enumerable.Range(1, reader.FieldCount - 1).Select(c => reader.IsDBNull(c) ? null : reader.GetValue(c))]));
        }

        return rows;
    }

    // In these tests the variables are integers, but for s.
    private static string Type(string variable) => variable == "s" ? "VARCHAR" : "INT";

    private static string Cast(FlummiVariable variable, string value) => $"CAST({value} AS {Type(variable.Name)})";

    private static string Column(string variable) => $"s.\"{variable}\"";

    private static string Text(object? value) => value is null ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    /// <summary>A sibling's variables. It does not change.</summary>
    private sealed class Sibling : Dictionary<string, object?>
    {
        public Sibling()
        {
        }

        private Sibling(Sibling before)
            : base(before)
        {
        }

        public Sibling With(IEnumerable<FlummiVariable> variables, object?[] values)
        {
            var sibling = new Sibling(this);
            foreach (var (variable, value) in variables.Zip(values))
            {
                sibling[variable.Name] = value;
            }

            return sibling;
        }
    }
}
