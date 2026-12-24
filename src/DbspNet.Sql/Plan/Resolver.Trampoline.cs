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

    // Set while a trampoline's branch is resolved.
    private bool _inTrampolineBranch;

    /// <summary>The name in scope of the rows in flight around a branch of the trampoline <paramref name="name"/>.</summary>
    private static string FrontierOf(string name) => "frontier." + name;

    /// <summary>
    /// Resolve a trampoline, <c>T(b, …) BRANCH(b) AS (q0 BRANCH 1: q1 …)</c> or DuckDB's <c>T(b, …) USING TRAMPOLINE
    /// (b) AS (…)</c>. With <c>hop = q0 ∪ q1(T where b = 1) ∪ …</c>, the rows in flight are <c>T = hop where b &lt;&gt;
    /// 0</c> and the result is <c>hop where b = 0</c>. A trampoline with a branch that looks at several rows at once
    /// keeps the rounds apart by a column of <c>hop</c> and <c>T</c>, 0 for q0 and one more for each hop, and, if two
    /// waves can meet at such a branch, the waves of a round by another (<see cref="PerRound"/>).
    /// </summary>
    private CteRef ResolveTrampoline(CteDefinition cte, IReadOnlyDictionary<string, CteRef> outerScope, OuterScope? outer)
    {
        var clause = cte.Trampoline!;
        if (QueryReferencesName(cte.Query, cte.Name) && !outerScope.ContainsKey(cte.Name) && !_catalog.TryGet(cte.Name, out _))
        {
            throw new ResolveException(
                $"trampoline '{cte.Name}': the initial query reads '{cte.Name}', which only the branches can");
        }

        var start = new Dictionary<string, CteRef>(outerScope, System.StringComparer.Ordinal);
        start.Remove(FrontierOf(cte.Name));
        var initial = ResolveQuery(cte.Query, start, outer);
        var columns = clause.Columns.Count > 0
            ? clause.Columns
            : [.. initial.Schema.Columns.Select(c => new TrampolineColumn(c.Name, null))];
        var names = columns.Select(c => c.Name).ToList();
        CheckTrampolineColumns(cte.Name, names, initial, "the initial query");
        var branchColumn = names.IndexOf(clause.BranchColumn);
        if (branchColumn < 0)
        {
            throw new ResolveException($"trampoline '{cte.Name}' has no column '{clause.BranchColumn}' to branch on");
        }

        // The columns' types: as declared, else what the queries give, resolved again until they settle.
        var schema = TrampolineSchema(cte.Name, columns, branchColumn, [initial]);
        List<ResolvedBranch> branches;
        for (var pass = 1; ; pass++)
        {
            branches = [.. clause.Branches.Select(branch => ResolveTrampolineBranch(cte.Name, branch, schema, outerScope, outer))];
            foreach (var branch in branches)
            {
                CheckTrampolineColumns(cte.Name, names, branch.Query, $"branch {branch.Label}");
            }

            var settled = TrampolineSchema(cte.Name, columns, branchColumn, [initial, .. branches.Select(b => b.Query)]);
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

        if (schema[branchColumn].Type is SqlIntegerType && branches.FirstOrDefault(b => b.Label > int.MaxValue) is { } tooLarge)
        {
            throw new ResolveException(
                $"trampoline '{cte.Name}': the branch column '{clause.BranchColumn}' is an INTEGER, which cannot name branch {tooLarge.Label}");
        }

        // A limit of its own is on the round a row is in. Only the rounds mode knows it: what goes round in the linear
        // one is a change, which may join its run in the middle.
        var staged = ForceTrampolineRounds
            || clause.Limit is not null
            || branches.Any(b => !b.IsOneByOne || b.Arrival == TrampolineArrival.Distinct);
        return new TrampolineBuilder(cte.Name, outer, schema, branchColumn, staged, clause, initial, branches).Build();
    }

    /// <summary>A branch, resolved over <paramref name="Working"/>, the rows that arrive, and <paramref name="Frontier"/>,
    /// all rows of the round.</summary>
    private sealed record ResolvedBranch(
        long Label, TrampolineArrival Arrival, bool Tee, CteRef Working, CteRef Frontier, LogicalPlan Query)
    {
        public bool IsOneByOne { get; } = new TrampolineReads(Working, Frontier).IsLinear(Query);

        public bool ReadsFrontier { get; } = new TrampolineReads(Frontier).Reads(Query);
    }

    private ResolvedBranch ResolveTrampolineBranch(
        string name, TrampolineBranch branch, Schema schema, IReadOnlyDictionary<string, CteRef> outerScope, OuterScope? outer)
    {
        // What the two scan is known once the loop is built.
        var working = new CteRef(name, new UnionAllPlan([], schema)) { Outer = outer };
        var frontier = new CteRef(name, new UnionAllPlan([], schema)) { Outer = outer };
        var scope = new Dictionary<string, CteRef>(outerScope, System.StringComparer.Ordinal)
        {
            [name] = working,
            [FrontierOf(name)] = frontier,
        };
        var isInner = _inTrampolineBranch;
        _inTrampolineBranch = true;
        try
        {
            return new ResolvedBranch(branch.Label, branch.Arrival, branch.Tee, working, frontier, ResolveQuery(branch.Query, scope, outer));
        }
        finally
        {
            _inTrampolineBranch = isInner;
        }
    }

    /// <summary><paramref name="counts"/>, of which only is asked whether the last column, a count, is 0. In a trampoline's
    /// branch it becomes 0 or 1: there a row that gives something else goes round again, and one more row counted is no such
    /// change.</summary>
    private LogicalPlan AskedWhetherAny(LogicalPlan counts)
    {
        if (!_inTrampolineBranch)
        {
            return counts;
        }

        var last = counts.Schema.Count - 1;
        var type = counts.Schema[last].Type;
        return new ProjectPlan(
            counts,
            [.. counts.Schema.Columns.Select((c, i) => new ProjectionItem(
                i < last
                    ? new ResolvedColumn(i, c.Type)
                    : new ResolvedCaseWhen(
                        [new ResolvedCaseClause(Compare(BinaryOperator.Greater, new ResolvedColumn(i, type), 0), Integer(1, type))],
                        Integer(0, type),
                        type),
                c.Name))],
            counts.Schema);
    }

    /// <summary>Builds the loop of a trampoline whose queries are resolved.</summary>
    private sealed class TrampolineBuilder
    {
        private static readonly ResolvedLiteral NoWave = new(LiteralKind.Integer, System.Int128.Zero, PerRound.WaveType);

        private readonly string _name;
        private readonly OuterScope? _outer;
        private readonly Schema _schema;
        private readonly int _branchColumn;
        private readonly SqlType _labelType;
        private readonly bool _staged;
        private readonly TrampolineClause _clause;
        private readonly LogicalPlan _initial;
        private readonly List<ResolvedBranch> _branches;

        // The labels of the branches at which waves are kept apart; null if there is no column for them.
        private readonly HashSet<long>? _tracked;

        // The columns in front of a trampoline's own: the round and the wave, where they are kept.
        private readonly Schema _key;

        public TrampolineBuilder(
            string name,
            OuterScope? outer,
            Schema schema,
            int branchColumn,
            bool staged,
            TrampolineClause clause,
            LogicalPlan initial,
            List<ResolvedBranch> branches)
        {
            _name = name;
            _outer = outer;
            _schema = schema;
            _branchColumn = branchColumn;
            _labelType = schema[branchColumn].Type;
            _staged = staged;
            _clause = clause;
            _initial = initial;
            _branches = branches;
            _tracked = staged ? Tracked() : null;
            _key = staged ? PerRound.Key(_tracked is not null) : Schema.Empty;
        }

        public CteRef Build()
        {
            var inFlight = _key.Concat(_schema);
            var flight = Relation(_name, new UnionAllPlan([], inFlight));
            var tables = _branches.ConvertAll(b => Relation(_name, Arrivals(b, flight, inFlight)));
            var frontier = Relation(_name, Frontier(flight, inFlight, tables));
            var hopSchema = new Schema(
                [.. _key.Columns, .. _clause.NamesProducer ? new[] { new SchemaColumn(FromName, _labelType) } : [], .. _schema.Columns]);
            var hop = Relation("$hop", new UnionAllPlan(
                [Hop(_initial, 0, hopSchema), .. _branches.Select((b, i) => Hop(Run(b, tables[i], frontier, inFlight), b.Label, hopSchema))],
                hopSchema));

            // What goes on, and what has arrived. A result says which branch gave it, or 0.
            var own = hopSchema.Count - _schema.Count;
            var label = new ResolvedColumn(own + _branchColumn, _labelType);
            LogicalPlan Rows(ResolvedExpression kept, Schema columns, System.Func<int, ResolvedExpression> value) => new ProjectPlan(
                new FilterPlan(new CteScanPlan(hop, hopSchema), kept),
                [.. columns.Columns.Select((c, i) => new ProjectionItem(value(i), c.Name))],
                columns);
            LogicalPlan Results(ResolvedExpression kept) => Rows(kept, _schema, i =>
                i != _branchColumn ? new ResolvedColumn(own + i, _schema[i].Type)
                : _clause.NamesProducer ? new ResolvedColumn(own - 1, _labelType)
                : Integer(0, _labelType));

            var goesOn = Compare(BinaryOperator.NotEqual, label, 0);
            if (_clause.Limit is { Action: RecursionLimitAction.Return, Limit: var most })
            {
                goesOn = new ResolvedBinary(
                    BinaryOperator.And, goesOn, Compare(BinaryOperator.Less, new ResolvedColumn(0, PerRound.RoundType), most), goesOn.Type);
            }

            var results = Results(Compare(BinaryOperator.Equal, label, 0));
            if (_branches.Any(b => b.Tee))
            {
                results = new UnionAllPlan([results, Results(IsOneOf(label, _branches.Where(b => b.Tee)))], _schema);
            }

            var result = Relation(_name, new UnionAllPlan([], _schema));
            RecursiveRelation[] relations =
            [
                new(flight, Rows(goesOn, inFlight, i => new ResolvedColumn(i < _key.Count ? i : own - _key.Count + i, inFlight[i].Type))),
                new(result, results),
            ];

            // Read as a recursion, the loop needs an iteration for each round of the branches, one for their last
            // results and one that changes nothing.
            var errorAt = _clause.Limit is { Action: RecursionLimitAction.Error } e ? e.Limit : (int?)null;
            var loop = new RecursiveLoop(
                relations,
                errorLimit: errorAt is { } n ? (int)System.Math.Min(n + 2L, int.MaxValue) : null,
                trampoline: new TrampolineLoop(_staged ? 0 : null, errorAt));
            flight.Plan = new RecursivePlan(loop, 0, inFlight);
            result.Plan = new RecursivePlan(loop, 1, _schema);
            return _clause.EmitDistinct ? Relation(_name, new DistinctPlan(new CteScanPlan(result, _schema))) : result;
        }

        private CteRef Relation(string name, LogicalPlan plan) => new(name, plan) { Outer = _outer };

        // The rows a branch works on, of every round.
        private LogicalPlan Arrivals(ResolvedBranch branch, CteRef flight, Schema inFlight)
        {
            LogicalPlan rows = new FilterPlan(
                new CteScanPlan(flight, inFlight), Compare(BinaryOperator.Equal, new ResolvedColumn(_key.Count + _branchColumn, _labelType), branch.Label));
            if (branch.Arrival != TrampolineArrival.Distinct)
            {
                return rows;
            }

            // Each row in the first round it arrives in.
            var first = new AggregatePlan(
                rows,
                [.. _schema.Columns.Select((c, i) => new ResolvedColumn(_key.Count + i, c.Type))],
                [new AggregateCall(AggregateKind.Min, new ResolvedColumn(0, PerRound.RoundType), PerRound.RoundType)],
                _schema.Concat(PerRound.Key(waves: false)));
            return new ProjectPlan(
                first,
                [
                    new ProjectionItem(new ResolvedColumn(_schema.Count, PerRound.RoundType), PerRound.RoundName),
                    .. _tracked is null ? [] : new[] { new ProjectionItem(NoWave, PerRound.WaveName) },
                    .. _schema.Columns.Select((c, i) => new ProjectionItem(new ResolvedColumn(i, c.Type), c.Name)),
                ],
                inFlight);
        }

        // Everything the branches work on.
        private LogicalPlan Frontier(CteRef flight, Schema inFlight, List<CteRef> tables)
        {
            LogicalPlan all = new CteScanPlan(flight, inFlight);
            var distinct = _branches.Where(b => b.Arrival == TrampolineArrival.Distinct).ToList();
            if (distinct.Count == 0)
            {
                return all;
            }

            var label = new ResolvedColumn(_key.Count + _branchColumn, _labelType);
            return new UnionAllPlan(
                [
                    new FilterPlan(all, IsOneOf(label, distinct, isNegated: true)),
                    .. distinct.Select(b => new CteScanPlan(tables[_branches.IndexOf(b)], inFlight)),
                ],
                inFlight);
        }

        // The branch's query over the rows of every round, the round (and wave) in front.
        private LogicalPlan Run(ResolvedBranch branch, CteRef table, CteRef frontier, Schema inFlight)
        {
            if (!_staged)
            {
                branch.Working.Plan = table.Plan;
                return branch.Query;
            }

            return new PerRound(
                branch.Working,
                new CteScanPlan(table, inFlight),
                _tracked is not null,
                branch.Frontier,
                new CteScanPlan(frontier, inFlight)).Lift(branch.Query);
        }

        // What a query sends out: [the next round, [the wave,]] [the branch,] the columns.
        private ProjectPlan Hop(LogicalPlan query, long label, Schema schema)
        {
            var before = query.Schema.Count - _schema.Count;
            ResolvedExpression Value(int i) => ColumnAs(query.Schema, before + i, _schema[i].Type);
            var to = BranchTargets.Of(query, before + _branchColumn);
            var next = Value(_branchColumn);
            if (to.CanBeNull || to.Labels is null || to.Labels.Any(l => l != 0 && _branches.All(b => b.Label != l)))
            {
                next = new ResolvedFunctionCall(
                    TrampolineBranchFunction.FunctionName, [next, .. _branches.Select(b => Integer(b.Label, _labelType))], _labelType);
            }

            var items = new List<ProjectionItem>();
            if (_staged)
            {
                ResolvedExpression one = Integer(1, PerRound.RoundType);
                items.Add(new ProjectionItem(
                    label == 0
                        ? Integer(0, PerRound.RoundType)
                        : new ResolvedBinary(BinaryOperator.Add, new ResolvedColumn(0, PerRound.RoundType), one, PerRound.RoundType),
                    PerRound.RoundName));
            }

            if (_tracked is not null)
            {
                items.Add(new ProjectionItem(Wave(label, to, Value(_branchColumn)), PerRound.WaveName));
            }

            if (_clause.NamesProducer)
            {
                items.Add(new ProjectionItem(Integer(label, _labelType), FromName));
            }

            items.AddRange(_schema.Columns.Select((c, i) => new ProjectionItem(i == _branchColumn ? next : Value(i), c.Name)));
            return new ProjectPlan(query, items, schema);
        }

        // The wave of a row that branch `label` sends to `to`: only where it matters, else rows of all waves are alike.
        private ResolvedExpression Wave(long label, BranchTargets to, ResolvedExpression next)
        {
            if (label == 0 || (to.Labels is { } all && !all.Overlaps(_tracked!)))
            {
                return NoWave;
            }

            var wave = new ResolvedFunctionCall(
                TrampolineWaveFunction.FunctionName, [new ResolvedColumn(1, PerRound.WaveType), Integer(label, _labelType)], PerRound.WaveType);
            return to.Labels is { } some && !to.CanBeNull && some.All(l => l == 0 || _tracked!.Contains(l))
                ? wave
                : new ResolvedCaseWhen([new ResolvedCaseClause(IsOneOf(next, _branches.Where(b => _tracked!.Contains(b.Label))), wave)], NoWave, PerRound.WaveType);
        }

        private HashSet<long>? Tracked()
        {
            IReadOnlyList<int>? Indices(LogicalPlan query)
            {
                var to = BranchTargets.Of(query, _branchColumn).Labels;
                return to is null ? null : [.. Enumerable.Range(0, _branches.Count).Where(i => to.Contains(_branches[i].Label))];
            }

            var tracked = TrampolineRoutes.Tracked(
                Indices(_initial),
                _branches.ConvertAll(b => Indices(b.Query)),
                _branches.ConvertAll(b => b.Arrival),
                _branches.ConvertAll(b => b.IsOneByOne));
            return tracked is null ? null : [.. _branches.Where((_, i) => tracked[i]).Select(b => b.Label)];
        }

        private static ResolvedExpression IsOneOf(ResolvedExpression label, IEnumerable<ResolvedBranch> branches, bool isNegated = false) => branches
            .Select(b => Compare(isNegated ? BinaryOperator.NotEqual : BinaryOperator.Equal, label, b.Label))
            .Aggregate((a, b) => new ResolvedBinary(isNegated ? BinaryOperator.And : BinaryOperator.Or, a, b, a.Type));
    }

    private static ResolvedBinary Compare(BinaryOperator op, ResolvedExpression label, long value) =>
        new(op, label, Integer(value, label.Type), new SqlBooleanType(label.Type.Nullable));

    private static ResolvedLiteral Integer(long value, SqlType type) =>
        new(LiteralKind.Integer, type is SqlIntegerType ? (object)(int)value : value, type);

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
    /// <paramref name="queries"/> give it together, nullable if one of them can give NULL. The branch column never is: a
    /// NULL there fails the step.</summary>
    private static Schema TrampolineSchema(
        string name, IReadOnlyList<TrampolineColumn> declared, int branchColumn, IReadOnlyList<LogicalPlan> queries)
    {
        var columns = new List<SchemaColumn>(declared.Count);
        for (var c = 0; c < declared.Count; c++)
        {
            if (declared[c].Type is { } spec)
            {
                var type = TypeInference.FromSpec(spec, nullable: c != branchColumn);
                foreach (var query in queries)
                {
                    if (!WidensTo(query.Schema[c].Type, type.WithNullable(true)))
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

            columns.Add(new SchemaColumn(declared[c].Name, common.WithNullable(c != branchColumn && queries.Any(q => q.Schema[c].Type.Nullable))));
        }

        return new Schema(columns);
    }

    private static bool SameTypes(Schema a, Schema b) =>
        a.Columns.Zip(b.Columns).All(p => p.First.Type.Equals(p.Second.Type));
}
