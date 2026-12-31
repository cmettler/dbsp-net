// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Parser.Ast;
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
    public string this[string variable] => Sql(_types[variable]);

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
                    AddBox(value, BoxKind.Value);
                }

                foreach (var (target, value) in a.Assignments)
                {
                    Write(target, _boxes[value].Types[0]);
                }

                break;
            case Unless u:
                AddBox(u.Condition, BoxKind.Value);
                break;
            case Fork f:
                AddBox(f.Query, BoxKind.Query, f.Variables.Count);
                for (var i = 0; i < f.Variables.Count; i++)
                {
                    Write(f.Variables[i], _boxes[f.Query].Types[i]);
                }

                break;
            case Gather g:
                foreach (var (target, value) in g.Assignments)
                {
                    AddBox(value, BoxKind.ValueOfGroup);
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

        _types[variable.Name] = !IsOpen(type)
            ? type.WithNullable(true)
            : throw new FlummiException(
                $"variable '{variable.Name}' gets its type from its first value, which is {(type is SqlNullType ? "NULL" : $"a {type.Display}")}: " +
                $"DECLARE {variable.Name} : §type§",
                variable.At);
    }

    // Whether a type has a part that only a NULL or an empty list gave.
    private static bool IsOpen(SqlType type) => type switch
    {
        SqlNullType => true,
        SqlListType l => IsOpen(l.Element),
        SqlStructType s => s.Fields.Any(f => IsOpen(f.Type)),
        _ => false,
    };

    // A type as the parser reads it: SqlType.Name does not quote the names of fields.
    private static string Sql(SqlType type) => type switch
    {
        SqlStructType { IsTuple: true } t => $"TUPLE({string.Join(", ", t.Fields.Select(f => Sql(f.Type)))})",
        SqlStructType s => $"STRUCT({string.Join(", ", s.Fields.Select(f => $"\"{f.Name.Replace("\"", "\"\"", StringComparison.Ordinal)}\" {Sql(f.Type)}"))})",
        SqlListType l => Sql(l.Element) + "[]",
        _ => type.Name,
    };

    // What the SQL in a box is: a value for a sibling, for a group of them, or a query.
    private enum BoxKind
    {
        Value,
        ValueOfGroup,
        Query,
    }

    // Resolves a box over a row of the variables it reads.
    private void AddBox(SqlBox box, BoxKind kind, int columns = 1)
    {
        var reads = box.Variables.Select(v => v.Name).Distinct(StringComparer.Ordinal).ToList();
        var row = reads.Count == 0
            ? null
            : $"(SELECT {string.Join(", ", reads.Select(v => $"CAST(NULL AS {this[v]}) AS {FlummiCompiler.Quote(v)}"))}) AS {FlummiCompiler.State}";
        var sql = box.Fill(FlummiCompiler.Column);
        if (kind == BoxKind.Value && InBox(box, () => Parser.Parser.ParseStatement($"SELECT {sql}")) is SelectStatement value
            && !Resolver.IsRowByRow(value))
        {
            // All siblings are rows of one query, so it would see them all.
            throw new FlummiException(
                $"{box} is a value of one sibling: an aggregate, a window function or an UNNEST in it needs a subquery, (SELECT ...)", box.At);
        }

        var plan = Resolve(
            kind != BoxKind.Query ? $"SELECT {sql}{(row is null ? string.Empty : $" FROM {row}")}"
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

    private LogicalPlan Resolve(string sql, SqlBox box) =>
        InBox(box, () => ((SelectPlan)new Resolver(_catalog).Resolve(Parser.Parser.ParseStatement(sql))).Query);

    private static T InBox<T>(SqlBox box, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is ParseException or ResolveException)
        {
            throw new FlummiException($"{box}: {e.Message}", box.At, e);
        }
    }
}
