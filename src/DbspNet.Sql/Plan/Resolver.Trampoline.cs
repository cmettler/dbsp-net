// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// <c>WITH TRAMPOLINE</c> (docs/design-trampoline.md): a <see cref="RecursiveLoop"/> of two relations, the rows in
/// flight and the results, whose bodies share one hop of the loop.
/// </summary>
public sealed partial class Resolver
{
    /// <summary>Give every trampoline its rounds, also one that is linear and needs none: the same program in the
    /// other mode, for tests and measurements.</summary>
    internal bool ForceTrampolineRounds { get; init; }

    // The passes that let the columns' types settle. A type only widens, so few are needed, but a DECIMAL that
    // grows in every hop never settles.
    private const int TrampolineTypePasses = 8;

    private const string FromName = "$from";

    /// <summary>
    /// Resolve a trampoline <c>T(b, …) BRANCH(b) AS (q0 BRANCH 1: q1 …)</c>. With <c>hop = q0 ∪ q1(T where b = 1) ∪ …</c>,
    /// each row beside the branch that wrote it, the rows in flight are <c>T = hop where b names a branch</c> and the
    /// result is <c>hop where b = 0</c>, <c>b</c> then the branch that wrote it. A trampoline with a branch that
    /// looks at several rows at once keeps the rounds apart by a column of <c>hop</c> and <c>T</c>, 0 for q0 and
    /// one more for each hop (<see cref="PerRound"/>).
    /// </summary>
    private CteRef ResolveTrampoline(CteDefinition cte, IReadOnlyDictionary<string, CteRef> outerScope)
    {
        var clause = cte.Trampoline!;
        if (QueryReferencesName(cte.Query, cte.Name))
        {
            throw new ResolveException(
                $"trampoline '{cte.Name}': the initial query reads '{cte.Name}', which only the branches can");
        }

        var initial = ResolveQuery(cte.Query, outerScope);
        var names = clause.Columns.Select(c => c.Name).ToList();
        CheckTrampolineColumns(cte.Name, names, initial, "the initial query");
        var branchColumn = names.IndexOf(clause.BranchColumn);

        // The columns' types: as declared, else what the queries give, resolved again until they settle.
        var schema = TrampolineSchema(cte.Name, clause.Columns, [initial]);
        List<(CteRef Working, LogicalPlan Query)> branches;
        for (var pass = 1; ; pass++)
        {
            branches = [.. clause.Branches.Select(branch => ResolveTrampolineBranch(cte.Name, branch, schema, outerScope))];
            for (var i = 0; i < branches.Count; i++)
            {
                CheckTrampolineColumns(cte.Name, names, branches[i].Query, $"branch {clause.Branches[i].Label}");
            }

            var settled = TrampolineSchema(cte.Name, clause.Columns, [initial, .. branches.Select(b => b.Query)]);
            if (SameTypes(settled, schema))
            {
                break;
            }

            if (pass == TrampolineTypePasses)
            {
                throw new ResolveException(
                    $"trampoline '{cte.Name}': the types of its columns do not settle ({schema} becomes {settled}); " +
                    "declare them, as in name(b INTEGER, x DECIMAL(38, 2))");
            }

            schema = settled;
        }

        if (schema[branchColumn].Type is not (SqlIntegerType or SqlBigintType))
        {
            throw new ResolveException(
                $"trampoline '{cte.Name}': the branch column '{clause.BranchColumn}' has to be an INTEGER or BIGINT, it is " +
                schema[branchColumn].Type.Display);
        }

        // RETURN AT RECURSION LIMIT n keeps rows by their round.
        var rounds = clause.Limit is { Action: RecursionLimitAction.Return } r ? r.Limit : (int?)null;
        var staged = ForceTrampolineRounds || rounds is not null
            || branches.Any(b => !new TrampolineReads(b.Working).IsLinear(b.Query));
        return BuildTrampoline(cte.Name, schema, branchColumn, staged, rounds, clause, initial, branches);
    }

    private (CteRef Working, LogicalPlan Query) ResolveTrampolineBranch(
        string name, TrampolineBranch branch, Schema schema, IReadOnlyDictionary<string, CteRef> outerScope)
    {
        // The working table of the branch. What it scans is known once the loop is built.
        var working = new CteRef(name, new UnionAllPlan([], schema));
        var scope = new Dictionary<string, CteRef>(outerScope, System.StringComparer.Ordinal) { [name] = working };
        return (working, ResolveQuery(branch.Query, scope));
    }

    private static CteRef BuildTrampoline(
        string name,
        Schema schema,
        int branchColumn,
        bool staged,
        int? rounds,
        TrampolineClause clause,
        LogicalPlan initial,
        List<(CteRef Working, LogicalPlan Query)> branches)
    {
        var labelType = schema[branchColumn].Type;
        var fromType = labelType.WithNullable(false);
        var front = staged ? 1 : 0;
        var inFlight = staged ? PerRound.Widen(schema) : schema;

        // hop: [round,] the branch that wrote the row, its columns.
        var hopSchema = new Schema([.. inFlight.Columns.Take(front), new SchemaColumn(FromName, fromType), .. schema.Columns]);
        ProjectPlan Hop(LogicalPlan query, int label, ResolvedExpression? round) => new(
            query,
            [
                .. round is null ? [] : new[] { new ProjectionItem(round, PerRound.RoundName) },
                new ProjectionItem(Integer(label, fromType), FromName),
                .. schema.Columns.Select((c, i) => new ProjectionItem(ColumnAs(query.Schema, query.Schema.Count - schema.Count + i, c.Type), c.Name)),
            ],
            hopSchema);

        var flight = new CteRef(name, new UnionAllPlan([], inFlight));
        var queries = new List<LogicalPlan> { Hop(initial, 0, staged ? Integer(0, PerRound.RoundType) : null) };
        for (var i = 0; i < branches.Count; i++)
        {
            var (working, query) = branches[i];
            LogicalPlan own = new FilterPlan(
                new CteScanPlan(flight, inFlight), Is(new ResolvedColumn(front + branchColumn, labelType), clause.Branches[i].Label));
            if (staged)
            {
                var table = new CteRef(name, own);
                query = new PerRound(working, new CteScanPlan(table, inFlight)).Lift(query);
            }
            else
            {
                working.Plan = own;
            }

            queries.Add(Hop(
                query,
                clause.Branches[i].Label,
                staged ? new ResolvedBinary(BinaryOperator.Add, new ResolvedColumn(0, PerRound.RoundType), Integer(1, PerRound.RoundType), PerRound.RoundType) : null));
        }

        var hop = new CteRef("$hop", new UnionAllPlan(queries, hopSchema));
        var label = new ResolvedColumn(front + 1 + branchColumn, labelType);
        ProjectPlan From(ResolvedExpression kept, Schema columns, System.Func<int, int> of) => new(
            new FilterPlan(new CteScanPlan(hop, hopSchema), kept),
            [.. columns.Columns.Select((c, i) => new ProjectionItem(new ResolvedColumn(of(i), c.Type), c.Name))],
            columns);

        ResolvedExpression goesOn = new ResolvedInList(
            label, [.. clause.Branches.Select(b => Integer(b.Label, fromType))], IsNegated: false, new SqlBooleanType(labelType.Nullable));
        if (rounds is { } most)
        {
            goesOn = new ResolvedBinary(
                BinaryOperator.And,
                goesOn,
                new ResolvedBinary(BinaryOperator.Less, new ResolvedColumn(0, PerRound.RoundType), Integer(most, PerRound.RoundType), new SqlBooleanType(false)),
                goesOn.Type);
        }

        var result = new CteRef(name, new UnionAllPlan([], schema));
        RecursiveRelation[] relations =
        [
            new(flight, From(goesOn, inFlight, i => i < front ? i : i + 1)),
            new(result, From(Is(label, 0), schema, i => i == branchColumn ? front : front + 1 + i)),
        ];

        // Read as a recursion, the loop needs an iteration for each round of the branches, one for their last
        // results and one that changes nothing.
        var errorAt = clause.Limit is { Action: RecursionLimitAction.Error } e ? e.Limit : (int?)null;
        var loop = new RecursiveLoop(
            relations,
            errorLimit: errorAt is { } n ? (int)System.Math.Min(n + 2L, int.MaxValue) : null,
            trampoline: new TrampolineLoop(staged, errorAt));
        flight.Plan = new RecursivePlan(loop, 0, inFlight);
        result.Plan = new RecursivePlan(loop, 1, schema);
        return result;
    }

    private static ResolvedLiteral Integer(int value, SqlType type) =>
        new(LiteralKind.Integer, type is SqlIntegerType ? value : (object)(long)value, type);

    private static ResolvedBinary Is(ResolvedExpression label, int value) =>
        new(BinaryOperator.Equal, label, Integer(value, label.Type.WithNullable(false)), new SqlBooleanType(label.Type.Nullable));

    private static ResolvedExpression ColumnAs(Schema schema, int index, SqlType type)
    {
        ResolvedExpression column = new ResolvedColumn(index, schema[index].Type);
        return SameTypeIgnoringNullable(column.Type, type) ? column : new ResolvedCast(column, type);
    }

    private static void CheckTrampolineColumns(string name, List<string> names, LogicalPlan query, string what)
    {
        if (names.Distinct(System.StringComparer.Ordinal).Count() != names.Count)
        {
            throw new ResolveException($"trampoline '{name}' names a column twice");
        }

        if (query.Schema.Count != names.Count)
        {
            throw new ResolveException(
                $"trampoline '{name}' has {names.Count} column(s), {what} gives {query.Schema.Count}");
        }
    }

    /// <summary>A trampoline's columns: each of its declared type (nullable), or of the type that
    /// <paramref name="queries"/> give it together, nullable if one of them can give NULL.</summary>
    private static Schema TrampolineSchema(string name, IReadOnlyList<TrampolineColumn> declared, IReadOnlyList<LogicalPlan> queries)
    {
        var columns = new List<SchemaColumn>(declared.Count);
        for (var c = 0; c < declared.Count; c++)
        {
            if (declared[c].Type is { } spec)
            {
                var type = TypeInference.FromSpec(spec, nullable: true);
                foreach (var query in queries)
                {
                    if (!WidensTo(query.Schema[c].Type, type))
                    {
                        throw new ResolveException(
                            $"trampoline '{name}': column '{declared[c].Name}' is declared {type.Display}, a query gives " +
                            $"{query.Schema[c].Type.Display}; a CAST in the query converts it");
                    }
                }

                columns.Add(new SchemaColumn(declared[c].Name, type));
                continue;
            }

            var common = queries[0].Schema[c].Type;
            foreach (var query in queries.Skip(1))
            {
                common = TypeInference.CommonComparableType(common, query.Schema[c].Type);
            }

            columns.Add(new SchemaColumn(declared[c].Name, common.WithNullable(queries.Any(q => q.Schema[c].Type.Nullable))));
        }

        return new Schema(columns);
    }

    private static bool SameTypes(Schema a, Schema b) =>
        a.Columns.Zip(b.Columns).All(p => p.First.Type.Equals(p.Second.Type));
}
