// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Flummi;

/// <summary>What a Flummi program is compiled to.</summary>
public enum FlummiTarget
{
    /// <summary><c>WITH RECURSIVE … USING TRAMPOLINE</c> (docs/design-trampoline.md).</summary>
    Trampoline,

    /// <summary><c>WITH MUTUALLY RECURSIVE</c>, Materialize's form, for the nested circuit.</summary>
    MutuallyRecursive,

    /// <summary><c>WITH RECURSIVE … UNION ALL</c> over a working table, as DuckDB and PostgreSQL run it. Not for DbspNet,
    /// where a recursive CTE is a set.</summary>
    WorkingTable,
}

/// <summary>
/// Compiles a program of the language Flummi, imperative with embedded SQL (Fischer, Hirn, Grust, "SQL Engines Excel at the
/// Execution of Imperative Programs", PVLDB 17), to one SQL query (docs/design-flummi.md). An implementation of its own from
/// the description of the language; it shares no code with the authors' compiler.
/// </summary>
/// <remarks>
/// A row is a sibling: its variables, and in <c>@pc</c> the instruction it is to run next. A round is one pass over the
/// program's list of instructions (<see cref="FlummiListing"/>), each a query over the rows as the one before left them, that
/// works on the rows whose turn has come (<c>@pc</c> not behind it) and lets the others through. A jump sets <c>@pc</c>.
/// </remarks>
public sealed partial class FlummiCompiler
{
    /// <summary>The alias of the rows in embedded SQL. As every name of ours it is none a program can write.</summary>
    internal const string State = "\"@\"";

    private const string Table = "\"@siblings\"";
    private const string Next = "\"@next\"";
    private const string Pc = "\"@pc\"";
    private const string Round = "\"@round\"";

    private readonly FlummiListing _program;
    private readonly FlummiTypes _types;
    private readonly FlummiTarget _target;

    // The columns of a sibling, and the column each value of a result is in.
    private readonly List<string> _variables;
    private readonly List<(string Column, string Type)> _results;

    // Where a round of the program can begin, each a piece of the list of its own; one piece if siblings notice one another.
    private readonly SortedSet<int> _pieces = [1];

    private FlummiCompiler(FlummiListing program, FlummiTypes types, FlummiTarget target)
    {
        (_program, _types, _target) = (program, types, target);
        CutIntoPieces();
        var live = (_program.IsConcurrent ? _program.Heads : Branches).SelectMany(_program.LiveAt)
            .Concat(_program.Heads.Any() ? _program.Compared : []);
        _variables = [.. live.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        _results = Results();
    }

    /// <summary>
    /// The query <paramref name="source"/> is; its rows are what the program emits, in columns named as the variables of the
    /// first EMIT.
    /// </summary>
    /// <param name="source">The program.</param>
    /// <param name="catalog">The tables and views its SQL reads.</param>
    /// <param name="target">The form of the query.</param>
    /// <param name="dialect">What the embedded SQL is; the query is to be compiled with the same.</param>
    /// <exception cref="FlummiException">The program is not valid.</exception>
    public static string Compile(
        string source, Catalog catalog, FlummiTarget target = FlummiTarget.Trampoline, SqlDialect dialect = SqlDialect.Default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(catalog);
        var previous = SqlDialectMode.Dialect;
        SqlDialectMode.Dialect = dialect;
        try
        {
            var program = FlummiListing.Of(FlummiParser.Parse(source));
            return new FlummiCompiler(program, new FlummiTypes(program, catalog), target).Query();
        }
        finally
        {
            SqlDialectMode.Dialect = previous;
        }
    }

    internal static string Quote(string name) => $"\"{name}\"";

    internal static string Column(string variable) => $"{State}.{Quote(variable)}";

    // The instructions a branch of the query begins with. A program begins with the first one, which is a branch only
    // where a loop begins there too.
    private IEnumerable<int> Branches => _program.IsConcurrent
        ? _program.Heads.Any() ? [1] : []
        : _pieces.Where(p => p > 1 || _program.Heads.Contains(p));

    private bool KeepsRounds => _target == FlummiTarget.MutuallyRecursive && _program.IsConcurrent;

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Cuts the list where a row can come in, so that each piece is a branch that begins at its first instruction. Without
    /// GATHER and SYNC nobody counts rounds, so going from one piece to the next may cost one.
    /// </summary>
    private void CutIntoPieces()
    {
        if (_program.IsConcurrent)
        {
            return;
        }

        _pieces.UnionWith(_program.Heads);
        for (var cut = true; cut;)
        {
            cut = false;
            for (var i = 1; i < _program.End; i++)
            {
                var target = !_program.IsReached(i) ? _program.End
                    : _program[i] is Jump j ? j.Target
                    : _program[i] is Unless u ? u.Target
                    : _program.End;
                cut |= target < _program.End && _pieces.GetViewBetween(i + 1, _program.End).Any(p => p < target) && _pieces.Add(target);
            }
        }
    }

    // A value that is the same variable in every EMIT stays in that variable's column.
    private List<(string Column, string Type)> Results()
    {
        var emits = Enumerable.Range(1, _program.End - 1).Where(_program.IsReached).Select(i => _program[i]).OfType<Emit>().ToList();
        if (emits.Count == 0)
        {
            throw new FlummiException("the program emits nothing", _program[1].At);
        }

        var results = new List<(string Column, string Type)>();
        for (var i = 0; i < emits[0].Variables.Count; i++)
        {
            var first = emits[0].Variables[i].Name;
            foreach (var emit in emits)
            {
                if (emit.Variables.Count != emits[0].Variables.Count)
                {
                    throw new FlummiException($"EMIT gives {emit.Variables.Count} values, the first one {emits[0].Variables.Count}", emit.At);
                }

                if (_types[emit.Variables[i].Name] != _types[first])
                {
                    throw new FlummiException(
                        $"EMIT gives '{emit.Variables[i].Name}', of type {_types[emit.Variables[i].Name]}, where the first one gives '{first}', " +
                        $"of type {_types[first]}: DECLARE one of them",
                        emit.Variables[i].At);
                }
            }

            var own = _variables.Contains(first) && emits.TrueForAll(e => e.Variables[i].Name == first)
                && emits[0].Variables.Take(i).All(v => v.Name != first);
            results.Add((own ? Quote(first) : $"\"@r{Text(i + 1)}\"", _types[first]));
        }

        return results;
    }

    private string Query()
    {
        // The names of the first EMIT, each once.
        var emit = Enumerable.Range(1, _program.End - 1).Where(_program.IsReached).Select(i => _program[i]).OfType<Emit>().First();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = string.Join(", ", emit.Variables.Select((v, i) =>
        {
            var name = v.Name;
            for (var n = 1; !names.Add(name); n++)
            {
                name = $"{v.Name}_{Text(n)}";
            }

            return $"{_results[i].Column} AS {Quote(name)}";
        }));

        var start = new Pass(this, 1).Run();
        var heads = Branches.ToList();
        if (heads.Count == 0)
        {
            return $"SELECT {result}\nFROM (\n{start}\n) AS {Table}\n";
        }

        var columns = Columns().ToList();
        var header = string.Join(", ", columns.Select(c => _target == FlummiTarget.MutuallyRecursive ? $"{c.Name} {c.Type}" : c.Name));
        var with = _target switch
        {
            FlummiTarget.Trampoline => $"WITH RECURSIVE {Table}({header}) USING TRAMPOLINE ({Next}) AS (",
            FlummiTarget.MutuallyRecursive => $"WITH MUTUALLY RECURSIVE {Table}({header}) AS (",
            _ => $"WITH RECURSIVE {Table}({header}) AS (",
        };
        // Of a UNION ALL that is recursive, DuckDB takes only the last arm for the recursion.
        var rounds = _target == FlummiTarget.Trampoline
            ? string.Join('\n', heads.Select(head => $"BRANCH {Text(head)}{(_program.IsConcurrent ? " MERGE" : string.Empty)}: ({new Pass(this, head, Table).Run()})"))
            : $"UNION ALL\n({string.Join("\nUNION ALL\n", heads.Select(head => $"({new Pass(this, head, $"(SELECT * FROM {Table} WHERE {Next} = {Text(head)})").Run()})"))})";
        return $"{with}\n({start})\n{rounds}\n)\nSELECT {result}\nFROM {Table}\nWHERE {Next} = 0\n";
    }

    // The columns of the rows between two rounds.
    private IEnumerable<(string Name, string Type)> Columns()
    {
        yield return (Next, "INTEGER");
        if (KeepsRounds)
        {
            yield return (Round, "BIGINT");
        }

        if (_program.IsConcurrent)
        {
            yield return (Pc, "INTEGER");
        }

        foreach (var variable in _variables)
        {
            yield return (Quote(variable), _types[variable]);
        }

        foreach (var (column, type) in _results)
        {
            if (column.StartsWith("\"@", StringComparison.Ordinal))
            {
                yield return (column, type);
            }
        }
    }
}
