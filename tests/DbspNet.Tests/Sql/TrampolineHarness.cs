// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// Runs trampolines (docs/design-trampoline.md) and says what they mean: <see cref="ByDefinition"/> evaluates each
/// branch as an ordinary query over a table of the rows a round directs to it, round after round. It shares neither
/// the plan of the loop nor the driver with what is tested.
/// </summary>
internal static class TrampolineHarness
{
    /// <summary><c>e</c> are edges, <c>f</c> pairs with NULLs, <c>t</c> rows with an identity.</summary>
    public static readonly string[] Tables =
    [
        "CREATE TABLE e (src INT NOT NULL, dst INT NOT NULL)",
        "CREATE TABLE f (k INT, v INT)",
        "CREATE TABLE t (id INT NOT NULL, x INT, y INT)",
    ];

    public static Catalog Catalog(params string[] more)
    {
        var catalog = new Catalog();
        var resolver = new Resolver(catalog);
        foreach (var table in Tables.Concat(more))
        {
            resolver.Resolve(Parser.ParseStatement(table));
        }

        return catalog;
    }

    public static LogicalPlan Resolve(string query, bool rounds = false, params string[] more) =>
        ((SelectPlan)new Resolver(Catalog(more)) { ForceTrampolineRounds = rounds }.Resolve(Parser.ParseStatement(query))).Query;

    /// <summary>The trampolines in <paramref name="plan"/>.</summary>
    public static List<RecursiveLoop> Loops(LogicalPlan plan)
    {
        var loops = new List<RecursiveLoop>();
        var seen = new HashSet<LogicalPlan>(ReferenceEqualityComparer.Instance);
        void Walk(LogicalPlan p)
        {
            if (!seen.Add(p))
            {
                return;
            }

            if (p is CteScanPlan c)
            {
                Walk(c.Cte.Plan);
            }

            if (p is RecursivePlan { Loop.Trampoline: not null } r && !loops.Contains(r.Loop))
            {
                loops.Add(r.Loop);
            }

            PlanToCircuit.ForEachChild(p, Walk);
        }

        Walk(plan);
        return loops;
    }

    public static ZSet<StructuralRow, Z64> Batch(LogicalPlan plan, IReadOnlyDictionary<string, ZSet<StructuralRow, Z64>> tables) =>
        BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(tables, []));

    /// <summary>The rows of the trampoline of <paramref name="query"/>, <c>WITH … t(…) … SELECT * FROM t</c>; null if it
    /// still has rows in flight after <paramref name="maxRounds"/>. A round runs every wave that has arrived, each on
    /// its own: the rows that one run of a query sent to one branch.</summary>
    public static ZSet<StructuralRow, Z64>? ByDefinition(
        string query, IReadOnlyDictionary<string, ZSet<StructuralRow, Z64>> tables, int maxRounds = 1000)
    {
        var statement = (SelectStatement)Parser.ParseStatement(query);
        var cte = statement.Ctes.Single(c => c.Trampoline is not null);
        var clause = cte.Trampoline!;
        var schema = Resolve(query).Schema;
        var b = clause.Columns.Select(c => c.Name).ToList().IndexOf(clause.BranchColumn);
        var frontierName = "frontier." + cte.Name;
        var catalog = Catalog();
        catalog.Register(cte.Name, schema);
        catalog.Register(frontierName, schema);
        LogicalPlan Plan(SqlQuery q) => ((SelectPlan)new Resolver(catalog).Resolve(q)).Query;

        var plans = clause.Branches.ToDictionary(x => x.Label, x => Plan(x.Query));
        var branches = clause.Branches.ToDictionary(x => x.Label);
        var seen = clause.Branches.ToDictionary(x => x.Label, _ => new HashSet<StructuralRow>());
        var result = ZSet<StructuralRow, Z64>.Empty;
        void Emit(StructuralRow row, Z64 w, long from)
        {
            var values = Values(row);
            values[b] = As(clause.NamesProducer ? from : 0L, schema[b].Type);
            result += ZSet.Singleton(new StructuralRow(values), w);
        }

        // What one run of a query sends out: a wave for each branch.
        void Send(ZSet<StructuralRow, Z64> rows, long from, List<(long Label, ZSet<StructuralRow, Z64> Rows)> next)
        {
            var waves = new Dictionary<long, ZSet<StructuralRow, Z64>>();
            foreach (var (row, w) in rows)
            {
                var values = Enumerable.Range(0, schema.Count).Select(i => As(row[i], schema[i].Type)).ToArray();
                var sent = new StructuralRow(values);
                var to = Convert.ToInt64(values[b], CultureInfo.InvariantCulture);
                if (to == 0 || branches[to].Tee)
                {
                    Emit(sent, w, from);
                }

                if (to != 0)
                {
                    waves[to] = waves.GetValueOrDefault(to, ZSet<StructuralRow, Z64>.Empty) + ZSet.Singleton(sent, w);
                }
            }

            next.AddRange(waves.Select(w => (w.Key, w.Value)));
        }

        var flight = new List<(long Label, ZSet<StructuralRow, Z64> Rows)>();
        Send(Batch(Plan(cte.Query), tables), 0, flight);
        for (var round = 0; flight.Count > 0; round++)
        {
            if (round == maxRounds)
            {
                return null;
            }

            if (clause.Limit is { Action: RecursionLimitAction.Return } limit && round == limit.Limit)
            {
                break;
            }

            var waves = flight.Where(w => branches[w.Label].Arrival == TrampolineArrival.Wave).ToList();
            foreach (var arrived in flight.Where(w => branches[w.Label].Arrival != TrampolineArrival.Wave).GroupBy(w => w.Label))
            {
                var all = arrived.Aggregate(ZSet<StructuralRow, Z64>.Empty, (sum, w) => sum + w.Rows);
                if (branches[arrived.Key].Arrival == TrampolineArrival.Distinct)
                {
                    all = ZSet.FromEntries(all.Select(r => r.Key).Where(seen[arrived.Key].Add).ToList().Select(r => (r, Z64.One)));
                }

                if (all.Count > 0)
                {
                    waves.Add((arrived.Key, all));
                }
            }

            var frontier = waves.Aggregate(ZSet<StructuralRow, Z64>.Empty, (sum, w) => sum + w.Rows);
            var next = new List<(long Label, ZSet<StructuralRow, Z64> Rows)>();
            foreach (var (label, rows) in waves)
            {
                var over = new Dictionary<string, ZSet<StructuralRow, Z64>>(tables, StringComparer.Ordinal)
                {
                    [cte.Name] = rows,
                    [frontierName] = frontier,
                };
                Send(Batch(plans[label], over), label, next);
            }

            flight = next;
        }

        return clause.EmitDistinct ? ZSet.FromEntries(result.Select(r => (r.Key, Z64.One))) : result;
    }

    public static object?[] Values(StructuralRow row) => [.. Enumerable.Range(0, row.Count).Select(i => row[i])];

    /// <summary><paramref name="row"/> with its integers in the types of <paramref name="schema"/>.</summary>
    public static StructuralRow As(StructuralRow row, Schema schema) =>
        new([.. Enumerable.Range(0, schema.Count).Select(i => As(row[i], schema[i].Type))]);

    private static object? As(object? value, SqlType type) => value is null ? null : type switch
    {
        SqlIntegerType => Convert.ToInt32(value, CultureInfo.InvariantCulture),
        SqlBigintType => Convert.ToInt64(value, CultureInfo.InvariantCulture),
        SqlDoubleType => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        _ => value,
    };

    public static string Show(ZSet<StructuralRow, Z64> rows) => string.Join(
        " ", rows.Select(r => $"({string.Join(",", Enumerable.Range(0, r.Key.Count).Select(i => r.Key[i] ?? "NULL"))})*{r.Value.Value}").Order(StringComparer.Ordinal));
}
