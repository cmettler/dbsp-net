// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Flummi;

/// <summary>
/// The types of a program's variables: as declared, else what the first write in the text gives. The resolver says what
/// that is, and what else is to be known of the embedded SQL.
/// </summary>
internal sealed class FlummiTypes
{
    private readonly Catalog _catalog;
    private readonly Dictionary<string, SqlType> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<SqlBox, (IReadOnlyList<SqlType> Types, bool IsLocal)> _boxes = new(ReferenceEqualityComparer.Instance);

    public FlummiTypes(FlummiListing program, Catalog catalog)
    {
        _catalog = catalog;
        foreach (var (variable, type) in program.Declared)
        {
            _types[variable] = Resolve($"SELECT CAST(NULL AS {type.Fill(v => v)})", type).Schema[0].Type;
        }

        for (var i = 1; i < program.End; i++)
        {
            if (program.IsReached(i))
            {
                Add(program[i]);
            }
        }
    }

    /// <summary>A variable's type, as SQL.</summary>
    public string this[string variable] => _types[variable].Name;

    /// <summary>Whether a box is computed from its variables alone, with no relation read.</summary>
    public bool IsLocal(SqlBox box) => _boxes[box].IsLocal;

    /// <summary><paramref name="sql"/>, a box, as a condition.</summary>
    public string Condition(SqlBox box, string sql) => _boxes[box].Types[0] is SqlBooleanType ? $"({sql})" : $"CAST(({sql}) AS BOOLEAN)";

    /// <summary><paramref name="sql"/>, which is column <paramref name="column"/> of a box, as a value of a variable.</summary>
    public string As(string variable, string sql, SqlBox box, int column = 0) =>
        _boxes[box].Types[column].WithNullable(true).Equals(_types[variable]) ? sql : $"CAST({sql} AS {this[variable]})";

    private void Add(Instruction instruction)
    {
        switch (instruction)
        {
            case Assign a:
                // All at once: a new variable is none to the others.
                foreach (var (target, value) in a.Assignments)
                {
                    AddBox(value, "SELECT ", string.Empty, 1);
                }

                foreach (var (target, value) in a.Assignments)
                {
                    Write(target, _boxes[value].Types[0]);
                }

                break;
            case Unless u:
                AddBox(u.Condition, "SELECT ", string.Empty, 1);
                break;
            case Fork f:
                AddBox(f.Query, null, null, f.Variables.Count);
                for (var i = 0; i < f.Variables.Count; i++)
                {
                    Write(f.Variables[i], _boxes[f.Query].Types[i]);
                }

                break;
            case Gather g:
                foreach (var (target, value) in g.Assignments)
                {
                    AddBox(value, "SELECT ", string.Empty, 1);
                }

                foreach (var (target, value) in g.Assignments)
                {
                    Write(target, _boxes[value].Types[0]);
                }

                break;
        }
    }

    private void Write(FlummiVariable variable, SqlType type)
    {
        if (_types.ContainsKey(variable.Name))
        {
            return;
        }

        _types[variable.Name] = type is not SqlNullType
            ? type.WithNullable(true)
            : throw new FlummiException(
                $"variable '{variable.Name}' gets its type from its first value, which is NULL: DECLARE {variable.Name} : §type§", variable.At);
    }

    // Resolves a box over a row of the variables it reads: before and behind it what makes it a query, null for one that is.
    private void AddBox(SqlBox box, string? before, string? behind, int columns)
    {
        var reads = box.Variables.Select(v => v.Name).Distinct(StringComparer.Ordinal).ToList();
        var row = reads.Count == 0
            ? null
            : $"(SELECT {string.Join(", ", reads.Select(v => $"CAST(NULL AS {this[v]}) AS {FlummiCompiler.Quote(v)}"))}) AS {FlummiCompiler.State}";
        var sql = box.Fill(FlummiCompiler.Column);
        var plan = Resolve(
            before is not null ? $"{before}{sql}{behind}{(row is null ? string.Empty : $" FROM {row}")}"
                : row is null ? $"SELECT * FROM ({sql}) AS \"@q\""
                : $"SELECT \"@q\".* FROM {row}, LATERAL ({sql}) AS \"@q\"",
            box);
        if (plan.Schema.Count != columns)
        {
            throw new FlummiException($"{box} gives {plan.Schema.Count} columns for {columns} variables", box.At);
        }

        _boxes[box] = ([.. plan.Schema.Columns.Select(c => c.Type)], IsLocalPlan(plan));
    }

    private static bool IsLocalPlan(LogicalPlan plan)
    {
        if (plan is not (ProjectPlan or FilterPlan or ValuesPlan))
        {
            return false;
        }

        var local = true;
        PlanToCircuit.ForEachChild(plan, child => local &= IsLocalPlan(child));
        return local;
    }

    private LogicalPlan Resolve(string sql, SqlBox box)
    {
        try
        {
            return ((SelectPlan)new Resolver(_catalog).Resolve(Parser.Parser.ParseStatement(sql))).Query;
        }
        catch (Exception e) when (e is ParseException or ResolveException)
        {
            throw new FlummiException($"{box}: {e.Message}", box.At, e);
        }
    }
}
