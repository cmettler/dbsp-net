// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;

namespace DbspNet.Sql.Flummi;

public sealed partial class FlummiCompiler
{
    /// <summary>
    /// The query of a round: one pass over a piece of the list. Each instruction becomes a CTE over the one before.
    /// </summary>
    /// <remarks>
    /// <c>@pc</c> is there once a jump makes a difference. A jump within the pass sets it to its target, so the instructions
    /// between are not the row's turn; a jump that leaves the pass sets it to the target behind the end of the program,
    /// <c>End + target</c>; and a row at <c>End</c> itself has stopped.
    /// </remarks>
    private sealed class Pass
    {
        private const string PcOf = State + "." + Pc;

        private readonly FlummiCompiler _compiler;
        private readonly FlummiListing _program;
        private readonly FlummiTypes _types;
        private readonly string? _source;
        private readonly int _first;
        private readonly int _end;
        private readonly List<string> _steps = [];
        private readonly List<string> _queries = [];

        // The rows as the instructions so far left them, and their columns.
        private string? _rows;
        private HashSet<string> _columns = new(StringComparer.Ordinal);
        private bool _hasPc;

        // Where rows are: at the instruction whose turn it is, before one further on, gone to one in the next round.
        private bool _here = true;
        private readonly SortedSet<int> _ahead = [];
        private readonly SortedSet<int> _left = [];

        // Of the instruction whose turn it is: whether there are rows it does not concern.
        private bool _guarded;

        /// <param name="compiler">The program.</param>
        /// <param name="first">The first instruction of the piece.</param>
        /// <param name="source">The siblings that begin here; null for the one a program begins with, which has no
        /// variables.</param>
        public Pass(FlummiCompiler compiler, int first, string? source = null)
        {
            (_compiler, _program, _types, _first) = (compiler, compiler._program, compiler._types, first);
            _end = compiler._pieces.GetViewBetween(first + 1, int.MaxValue).FirstOrDefault(_program.End);
            _source = _rows = source;
            if (source is null)
            {
                return;
            }

            _columns.UnionWith(_program.IsConcurrent ? compiler._variables : _program.LiveAt(first));
            if (_program.IsConcurrent)
            {
                _hasPc = true;
                _here = false;
                _ahead.UnionWith(_program.Heads);
            }
        }

        public string Run()
        {
            for (var i = _first; i < _end; i++)
            {
                if (_ahead.Remove(i) | _here)
                {
                    _here = true;
                    _guarded = _ahead.Count > 0 || _left.Count > 0;
                    i = Add(i, _program[i]);
                }
            }

            GoOn();
            if (_queries.Count == 0)
            {
                _queries.Add(Row("0", null, _ => null, _ => null) + " WHERE FALSE");
            }

            var body = string.Join("\nUNION ALL\n", _queries);
            return _steps.Count == 0 ? body : $"WITH {string.Join(",\n", _steps)}\n{body}";
        }

        // Adds an instruction; the number of the last one done.
        private int Add(int number, Instruction instruction)
        {
            switch (instruction)
            {
                case Assign a:
                    var values = a.Assignments.ToDictionary(x => x.Target.Name, x => _types.As(x.Target.Name, $"({x.Value.Fill(Column)})", x.Value), StringComparer.Ordinal);
                    if (a.Assignments.All(x => _types.IsLocal(x.Value)))
                    {
                        Step(number, Kept(number), v => values.TryGetValue(v, out var value) ? InTurn(number, value, v) : Old(v), PcOf);
                    }
                    else
                    {
                        StepOfSome(number, kept => Select(kept, v => values.GetValueOrDefault(v) ?? Old(v), PcOf));
                    }

                    return number;

                case Emit e:
                    var results = e.Variables.Select((v, i) => (_compiler._results[i].Column, Value: Column(v.Name))).ToDictionary(r => r.Column, r => r.Value, StringComparer.Ordinal);
                    _queries.Add(Row("0", null, v => results.GetValueOrDefault(Quote(v)), results.GetValueOrDefault) + From(_guarded ? $"{PcOf} <= {number}" : null));
                    return number;

                case Unless u:
                    // IF c THEN BREAK is one jump, on c.
                    var (holds, fails, last) = (PcOr("0"), PcOr("0"), number);
                    if (u.Target == number + 2 && number + 1 < _end && !_ahead.Contains(number + 1) && _program[number + 1] is Jump then)
                    {
                        (holds, last) = (To(then.Target, then.EndsRound), number + 1);
                    }
                    else
                    {
                        fails = To(u.Target, false);
                    }

                    var condition = _types.Condition(u.Condition, u.Condition.Fill(Column));
                    if (_types.IsLocal(u.Condition))
                    {
                        Step(number, Kept(last), Old, $"CASE {(_guarded ? $"WHEN {PcOf} > {number} THEN {PcOf} " : string.Empty)}WHEN {condition} THEN {holds} ELSE {fails} END");
                    }
                    else
                    {
                        StepOfSome(number, kept => Select(kept, Old, $"CASE WHEN {condition} THEN {holds} ELSE {fails} END"), last);
                    }

                    _hasPc = true;
                    return last;

                case Jump j:
                    _here = false;
                    var target = To(j.Target, j.EndsRound);
                    Step(number, Kept(number), Old, _guarded ? $"CASE WHEN {PcOf} <= {number} THEN {target} ELSE {PcOf} END" : target);
                    _hasPc = true;
                    return number;

                case Fork f:
                    AddFork(number, f);
                    return number;

                case Gather g:
                    AddGather(number, g);
                    return number;

                case Wait w:
                    AddWait(number, w);
                    return number;

                default:
                    throw new InvalidOperationException($"unexpected instruction {instruction.GetType().Name}");
            }
        }

        private void AddFork(int number, Fork fork)
        {
            var columns = fork.Variables.Select((v, i) => (v.Name, Value: _types.As(v.Name, $"\"@q\".\"@{i + 1}\"", fork.Query, i))).ToDictionary(c => c.Name, c => c.Value, StringComparer.Ordinal);
            var query = $"({fork.Query.Fill(Column)}) AS \"@q\"({string.Join(", ", fork.Variables.Select((_, i) => $"\"@{i + 1}\""))})";
            StepOfSome(
                number,
                kept => Select(kept, v => columns.GetValueOrDefault(v) ?? Old(v), PcOf),
                join: _rows is null ? query : fork.Query.Variables.Count == 0 ? $" CROSS JOIN {query}" : $", LATERAL {query}");
        }

        private void AddGather(int number, Gather gather)
        {
            // A variable read further on that is not gathered tells the groups apart too.
            var values = gather.Assignments.ToDictionary(a => a.Target.Name, a => _types.As(a.Target.Name, $"({a.Value.Fill(Column)})", a.Value), StringComparer.Ordinal);
            var keys = _program.LiveAt(number + 1).Where(v => !values.ContainsKey(v)).Concat(gather.By.Select(v => v.Name))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var columns = keys.Select(Column).ToList();
            if (HasRound)
            {
                columns.Add($"{State}.{Round}");
            }

            // No sibling here is no group, not an empty one.
            StepOfSome(
                number,
                kept => Select(kept, v => values.GetValueOrDefault(v) ?? (keys.Contains(v) ? Column(v) : Null(v)), _hasPc ? Text(number) : PcOf),
                group: columns.Count > 0 ? $" GROUP BY {string.Join(", ", columns)}" : _rows is null ? string.Empty : " HAVING COUNT(*) > 0");
        }

        private void AddWait(int number, Wait wait)
        {
            var others = $"\"@o\".{Pc} <> {number}" + string.Concat(wait.By.Select(v => $" AND \"@o\".{Quote(v.Name)} IS NOT DISTINCT FROM {Column(v.Name)}"));
            if (HasRound)
            {
                others += $" AND \"@o\".{Round} = {State}.{Round}";
            }

            var stay = To(number, true);
            StepOfSome(number, kept => Select(
                kept, Old, $"CASE WHEN EXISTS (SELECT 1 FROM {_source} AS \"@o\" WHERE {others}) THEN {stay} ELSE {number} END"));
        }

        // The rows that go on in the next round, or in the next piece.
        private void GoOn()
        {
            var falls = _here || _ahead.Contains(_end);
            var end = _program.End;
            var arms = new List<(string If, int Target)>();
            if (falls && _end < end)
            {
                arms.Add(($"{PcOf} <= {_end}", _end));
            }

            arms.AddRange(_left.Select(t => ($"{PcOf} = {end + t}", t)));
            if (arms.Count == 0)
            {
                return;
            }

            var only = arms.Count == 1 ? Text(arms[0].Target) : null;
            var target = only ?? $"CASE {string.Concat(arms.SkipLast(1).Select(a => $"WHEN {a.If} THEN {a.Target} "))}ELSE {arms[^1].Target} END";
            var stopped = _ahead.Contains(end) || (falls && _end == end);
            var where = !stopped || !_hasPc ? null
                : only is not null ? arms[0].If
                : falls && _end < end ? $"{PcOf} <> {end}"
                : $"{PcOf} > {end}";
            _queries.Add(Row(
                _program.IsConcurrent ? "1" : target,
                target,
                v =>
                {
                    var read = arms.Where(a => _program.LiveAt(a.Target).Contains(v) || _program.Compared.Contains(v)).ToList();
                    return !_columns.Contains(v) || read.Count == 0 ? null
                        : read.Count == arms.Count ? Column(v)
                        : $"CASE WHEN {string.Join(" OR ", read.Select(a => a.If))} THEN {Column(v)} END";
                },
                _ => null) + From(where));
        }

        private bool HasRound => _compiler.KeepsRounds && _source is not null;

        // Notes that rows go to `target`; the value of @pc that says so.
        private string To(int target, bool nextRound)
        {
            if (nextRound || target > _end && target < _program.End)
            {
                _left.Add(target);
                return Text(_program.End + target);
            }

            _ahead.Add(target);
            return Text(target);
        }

        // The variables read after the instruction `number`, wherever a row is then.
        private HashSet<string> Kept(int number)
        {
            var kept = new HashSet<string>(_ahead.Concat(_left).SelectMany(t => _program.LiveAt(t)), StringComparer.Ordinal);
            if (_here)
            {
                kept.UnionWith(_program.LiveAt(number + 1));
            }

            if (_program.Heads.Any())
            {
                kept.UnionWith(_program.Compared);
            }

            kept.IntersectWith(_columns.Concat(FlummiListing.Writes(_program[number]).Select(v => v.Name)));
            return kept;
        }

        private string PcOr(string none) => _hasPc ? PcOf : none;

        private string Old(string variable) => _columns.Contains(variable) ? Column(variable) : Null(variable);

        private string Null(string variable) => $"CAST(NULL AS {_types[variable]})";

        // The new value of a variable where it is the row's turn, else the old one.
        private string InTurn(int number, string value, string variable) => !_guarded ? value
            : $"CASE WHEN {PcOf} <= {number} THEN {value}{(_columns.Contains(variable) ? $" ELSE {Column(variable)}" : string.Empty)} END";

        // SELECT with the columns of a step: @pc if there is or will be one, the round, and the variables kept.
        private string Select(HashSet<string> kept, Func<string, string> value, string pc)
        {
            var columns = new List<string>();
            if (_hasPc || pc != PcOf)
            {
                columns.Add($"{pc} AS {Pc}");
            }

            if (HasRound)
            {
                columns.Add($"{State}.{Round}");
            }

            columns.AddRange(kept.Order(StringComparer.Ordinal).Select(v => $"{value(v)} AS {Quote(v)}"));
            return $"SELECT {(columns.Count == 0 ? "1 AS \"@one\"" : string.Join(", ", columns))}";
        }

        // A step that is a value per row.
        private void Step(int number, HashSet<string> kept, Func<string, string> value, string pc) =>
            Add(number, kept, Select(kept, value, pc) + From(null));

        private void Add(int number, HashSet<string> columns, string query)
        {
            _steps.Add($"\"@{number}\" AS ({query})");
            _rows = $"\"@{number}\"";
            _columns = columns;
        }

        // A step that is more than a value per row: done for the rows whose turn it is, the others pass by it.
        private void StepOfSome(int number, Func<HashSet<string>, string> select, int? last = null, string? join = null, string? group = null)
        {
            var kept = Kept(last ?? number);
            var some = select(kept) + (_rows is null && join is not null ? $" FROM {join}" : From(null) + join);
            if (_guarded)
            {
                some += $" WHERE {PcOf} <= {number}{group}\nUNION ALL {Select(kept, Old, PcOf)}{From($"{PcOf} > {number}")}";
            }
            else
            {
                some += group;
            }

            Add(number, kept, some);
        }

        private string From(string? where) =>
            (_rows is null ? string.Empty : $" FROM {_rows} AS {State}") + (where is null ? string.Empty : $" WHERE {where}");

        // A row between two rounds; null for what it does not have.
        private string Row(string next, string? pc, Func<string, string?> variable, Func<string, string?> result)
        {
            var columns = new List<string> { $"{next} AS {Next}" };
            if (_compiler.KeepsRounds)
            {
                columns.Add($"{(HasRound ? $"{State}.{Round} + 1" : "CAST(0 AS BIGINT)")} AS {Round}");
            }

            if (_program.IsConcurrent)
            {
                columns.Add($"{pc ?? "CAST(NULL AS INTEGER)"} AS {Pc}");
            }

            columns.AddRange(_compiler._variables.Select(v => $"{variable(v) ?? Null(v)} AS {Quote(v)}"));
            columns.AddRange(_compiler._results.Where(r => r.Column.StartsWith("\"@", StringComparison.Ordinal))
                .Select(r => $"{result(r.Column) ?? $"CAST(NULL AS {r.Type})"} AS {r.Column}"));
            return $"SELECT {string.Join(", ", columns)}";
        }
    }
}
