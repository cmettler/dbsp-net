// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// Decorrelation of a subquery that reads columns of the queries it is nested in (docs/design-decorrelation.md).
/// </summary>
public sealed partial class Resolver
{
    /// <summary>
    /// A subquery of an <c>EXISTS</c> or an <c>IN</c> in the query whose plan so far is <paramref name="outerPlan"/>,
    /// resolved in <paramref name="scope"/>, as a plan that reads no column outside itself: its correlation columns
    /// (the outer values it reads) in front of its own, and the keys that join each back to its outer value. An
    /// uncorrelated subquery is returned as it is, with no key.
    /// </summary>
    private static (LogicalPlan Plan, IReadOnlyList<SemiJoinEqui> CorrelationKeys) DecorrelateSubqueryPlan(
        LogicalPlan subPlan, LogicalPlan outerPlan, OuterScope scope)
    {
        var correlations = FindAllCorrelations(subPlan, scope);
        if (correlations.Count == 0)
        {
            return (subPlan, []);
        }

        if (TryDecorrelateOnEqualities(subPlan, scope, correlations) is { } onEqualities)
        {
            return onEqualities;
        }

        var domain = new Domain(subPlan, outerPlan, scope);
        return (domain.Push(subPlan), domain.Keys);
    }

    /// <summary>
    /// A correlated scalar subquery (one column) of the query whose plan so far is <paramref name="outerPlan"/>,
    /// resolved in <paramref name="scope"/>, as a plan that reads no column outside itself: its correlation columns
    /// in front of its value, and the keys that join it back.
    /// </summary>
    private static DecorrelatedScalar
        DecorrelateScalarSubqueryPlan(LogicalPlan subPlan, LogicalPlan outerPlan, OuterScope scope)
    {
        if (TryDecorrelateScalarOnEqualities(subPlan, scope) is { } onEqualities)
        {
            return onEqualities;
        }

        var domain = new Domain(subPlan, outerPlan, scope);

        // The common shape, a global aggregate and a projection of it that reads no outer value, is grouped by the
        // domain and no more: an outer value with no group gets the projection over the empty-set row at the join
        // back (EmptyValue), as on the fast path. Any other shape is pushed whole, a global aggregate inside it
        // giving each value of the domain its row itself.
        if (subPlan is ProjectPlan { Input: AggregatePlan { GroupKeys.Count: 0 } aggregate } project
            && project.Projections.All(p => ExpressionRewriter.CollectCorrelationIndices(p.Expression).Count == 0))
        {
            var grouped = (AggregatePlan)domain.PushAggregate(aggregate, withEmptyGroups: false);

            // The empty-set row is the aggregators' empty values, built from the pushed calls: the original ones
            // read the outer values.
            var value = ScalarValue.Of(aggregate with { Aggregates = grouped.Aggregates }, project.Projections[^1].Expression);
            List<ProjectionItem> items = [.. project.Projections];
            items[^1] = items[^1] with { Expression = value.Joined };
            var columns = project.Schema.Columns.ToList();
            columns[^1] = columns[^1] with { Type = value.Joined.Type };
            var projected = domain.PushProjectOver(new ProjectPlan(aggregate, items, new Schema(columns)), grouped);
            return new(projected, domain.Keys, projected.Schema.Count - 1, value);
        }

        var pushed = domain.Push(subPlan);
        return new(pushed, domain.Keys, pushed.Schema.Count - 1);
    }

    /// <summary>
    /// The domain of a correlated subquery: the distinct combinations of the outer values it reads, one column
    /// each, over the plan of the query it is nested in. <see cref="Push"/> evaluates the subquery for every
    /// combination at once, as a plan of ordinary nodes, each value in front of the subquery's rows for it (the
    /// "dependent join" of Neumann and Kemper, "Unnesting Arbitrary Queries", pushed down to where the values are
    /// read); <see cref="Keys"/> join the result back to the outer rows, NULL matching NULL, since a subquery is
    /// evaluated for a NULL outer value as for any other.
    /// </summary>
    /// <remarks>
    /// Cost: the domain is a DISTINCT over the outer plan, and every leaf of the subquery that reads no outer value
    /// below a node that does is crossed with it, so the subquery's state is the domain times what it reads. An
    /// equality between an outer value and an expression of the subquery's rows joins on it instead of crossing
    /// (<see cref="Join"/>); any other comparison is a cross product and a filter, as in DuckDB and Feldera.
    /// Incrementally, a change of the outer rows touches the subquery's rows for the values it changes.
    /// <para>A CTE of the subquery is computed once, for every value of the domain, however often it is read; so is a
    /// recursion or a trampoline, whose rows carry the value round the loop with them. Each value's rows go their own way:
    /// what a query of the loop groups, counts or compares, it does for each value by itself.</para>
    /// </remarks>
    private sealed class Domain
    {
        private readonly Dictionary<int, int> _column = [];
        private readonly OuterScope _scope;
        private readonly Dictionary<LogicalPlan, bool> _correlated = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CteRef, CteRef> _ctes = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<RecursiveLoop, RecursiveLoop> _loops = new(ReferenceEqualityComparer.Instance);

        public Domain(LogicalPlan subPlan, LogicalPlan outerPlan, OuterScope scope)
            : this([.. FindAllCorrelations(subPlan, scope)], outerPlan, scope)
        {
        }

        /// <param name="read">The outer values that are the domain's columns, as correlation references index them.</param>
        /// <param name="outerPlan">The rows that have them.</param>
        /// <param name="scope">What the subquery sees: an outer value is an expression over <paramref name="outerPlan"/>
        /// (<see cref="OuterScope.Value"/>). One that is not among <paramref name="read"/> is what the query around reads
        /// from outside itself, and stays that.</param>
        public Domain(int[] read, LogicalPlan outerPlan, OuterScope scope)
        {
            _scope = scope;
            int[] outer = [.. read.Order()];
            var items = new List<ProjectionItem>(outer.Length);
            var columns = new List<SchemaColumn>(outer.Length);
            var keys = new List<SemiJoinEqui>(outer.Length);
            for (var m = 0; m < outer.Length; m++)
            {
                _column[outer[m]] = m;
                var key = scope.Value(outer[m]);
                items.Add(new ProjectionItem(key, "$d" + m));
                columns.Add(new SchemaColumn("$d" + m, key.Type));
                keys.Add(new SemiJoinEqui(key, m, key.Type, NullSafe: true));
            }

            Schema = new Schema(columns);
            Plan = new DistinctPlan(new ProjectPlan(outerPlan, items, Schema));
            Keys = keys;
        }

        /// <summary>The domain's rows: each combination of the outer values once.</summary>
        public LogicalPlan Plan { get; }

        public Schema Schema { get; }

        /// <summary>Each domain column against the outer value it holds, null-safe.</summary>
        public IReadOnlyList<SemiJoinEqui> Keys { get; }

        private int Width => Schema.Count;

        /// <summary>
        /// <paramref name="p"/> for every value of the domain: the value's columns in front of <paramref name="p"/>'s,
        /// each correlation reference reading the value.
        /// </summary>
        public LogicalPlan Push(LogicalPlan p)
        {
            if (!Correlated(p))
            {
                return Cross(p);
            }

            return p switch
            {
                FilterPlan f => Correlated(f.Input) ? new FilterPlan(Push(f.Input), Shift(f.Predicate)) : Join(f.Input, f.Predicate),
                ProjectPlan pr => PushProjectOver(pr, Push(pr.Input)),
                AggregatePlan a => PushAggregate(a, withEmptyGroups: a.GroupKeys.Count == 0),
                DistinctPlan d => new DistinctPlan(Push(d.Input)),
                UnionAllPlan u => new UnionAllPlan([.. u.Branches.Select(Push)], Widen(u.Schema)),
                DifferencePlan diff => new DifferencePlan(Push(diff.Left), Push(diff.Right)),
                JoinPlan j => PushJoin(j),
                UnnestPlan u => new UnnestPlan(Push(u.Input), Shift(u.List), Widen(u.Schema)),
                ValuesPlan v => PushValues(v),
                CteScanPlan c => new CteScanPlan(Pushed(c.Cte), Widen(c.Schema)),
                RecursivePlan r => new RecursivePlan(r.Loop.Over(_loops, NewRelation, Push, Width), r.Index, Widen(r.Schema)),
                ScalarSubqueryJoinPlan s => PushScalars(s),
                SemiJoinPlan sj => PushSemiJoin(sj),
                CorrelatedScalarSubqueryJoinPlan cs => PushScalarJoin(cs),
                // An order, a rank or a frame is one of the value's rows.
                TopKPlan t => PerRound.FirstRows(Push(t.Input), Partition([]), Sort(t.SortKeys), t.Limit, t.Offset),
                PartitionedTopKPlan t => new PartitionedTopKPlan(Push(t.Input), Partition(t.PartitionKeys), Sort(t.SortKeys), t.Function, t.Limit),
                PartitionedRankPlan r => new PartitionedRankPlan(
                    Push(r.Input), Partition(r.PartitionKeys), Sort(r.SortKeys), r.Function, Widen(r.Schema)),
                WindowAggregatePlan w => new WindowAggregatePlan(
                    Push(w.Input),
                    Partition(w.PartitionKeys),
                    w.OrderKey is null ? null : Shift(w.OrderKey),
                    w.Frame,
                    [.. w.Aggregates.Select(c => c.MapExpressions(Shift))],
                    Widen(w.Schema)),
                WindowOffsetPlan w => new WindowOffsetPlan(
                    Push(w.Input),
                    Partition(w.PartitionKeys),
                    Sort(w.OrderKeys),
                    [.. w.Functions.Select(f => f with { Value = Shift(f.Value) })],
                    Widen(w.Schema)),
                AsofJoinPlan => throw new ResolveException(
                    "a correlated subquery that reads an outer column below an ASOF join is not supported"),
                _ => throw new ResolveException(
                    $"a correlated subquery that reads an outer column below {p.GetType().Name} is not supported"),
            };
        }

        /// <summary>
        /// <paramref name="project"/>'s projection over <paramref name="input"/>, its input pushed: the domain's
        /// columns, then each item reading them for its correlation references.
        /// </summary>
        public ProjectPlan PushProjectOver(ProjectPlan project, LogicalPlan input) => new(
            input,
            [.. DomainItems(), .. project.Projections.Select(i => i with { Expression = Shift(i.Expression) })],
            Widen(project.Schema));

        /// <summary>
        /// <paramref name="a"/> grouped by the domain's columns too. A global aggregate has a row over no rows (COUNT
        /// 0, the rest NULL), which a group by the domain does not have for a value with no rows: with
        /// <paramref name="withEmptyGroups"/> those values get that row (the domain less the values that have a
        /// group, each with the empty-set row).
        /// </summary>
        public LogicalPlan PushAggregate(AggregatePlan a, bool withEmptyGroups)
        {
            // Grouped by the domain now, as DuckDB plans a correlated subquery before it optimizes
            // (Resolver.MarkDuckDbAverages).
            var input = Push(a.Input);
            var grouped = new AggregatePlan(
                input,
                [.. DomainRefs(), .. a.GroupKeys.Select(Shift)],
                MarkDuckDbAverages([.. a.Aggregates.Select(c => c.MapExpressions(Shift))], grouped: true, input),
                Widen(a.Schema));
            if (!withEmptyGroups)
            {
                return grouped;
            }

            var present = new ProjectPlan(grouped, DomainItems(), Schema);
            var missing = new DifferencePlan(Plan, present);
            var values = PlanToCircuit.EmptySetRow(grouped);
            var items = DomainItems();
            for (var i = 0; i < values.Length; i++)
            {
                var type = a.Aggregates[i].ResultType;
                var literal = values[i] is null
                    ? new ResolvedLiteral(LiteralKind.Null, null, type.WithNullable(true))
                    : new ResolvedLiteral(LiteralKind.Integer, values[i], type);
                items.Add(new ProjectionItem(literal, a.Schema[i].Name, a.Schema[i].Qualifier));
            }

            return new UnionAllPlan([grouped, new ProjectPlan(missing, items, grouped.Schema)], grouped.Schema);
        }

        // What it reads outside itself after this is what the query around does.
        private CteRef Pushed(CteRef cte)
        {
            if (!_ctes.TryGetValue(cte, out var pushed))
            {
                pushed = NewRelation(cte);
                pushed.Plan = Push(cte.Plan);
            }

            return pushed;
        }

        private CteRef NewRelation(CteRef cte) =>
            _ctes[cte] = new CteRef(cte.Name, new UnionAllPlan([], Widen(cte.Plan.Schema))) { Outer = _scope.Parent };

        /// <summary>Whether <paramref name="p"/> reads an outer value anywhere.</summary>
        private bool Correlated(LogicalPlan p)
        {
            if (!_correlated.TryGetValue(p, out var correlated))
            {
                correlated = FindAllCorrelations(p, _scope).Count > 0;
                _correlated[p] = correlated;
            }

            return correlated;
        }

        private static bool Correlated(ResolvedExpression e) => ExpressionRewriter.CollectCorrelationIndices(e).Count > 0;

        /// <summary>Every value of the domain with every row of <paramref name="p"/>, which reads none.</summary>
        private JoinPlan Cross(LogicalPlan p) => new(Plan, p, JoinType.Inner, [], null, Widen(p.Schema));

        /// <summary>
        /// <c>Filter(predicate, input)</c> for every value of the domain, <paramref name="input"/> reading none: the
        /// conjuncts that read no outer value filter the input, the others join it to the domain (an equality of an
        /// outer value and an expression of the input keys the join).
        /// </summary>
        private LogicalPlan Join(LogicalPlan input, ResolvedExpression predicate)
        {
            var conjuncts = ExpressionRewriter.SplitAnd(predicate);
            var own = conjuncts.Where(c => !Correlated(c)).ToList();
            var filtered = own.Count == 0 ? input : new FilterPlan(input, ExpressionRewriter.AndAll(own));
            var on = Shift(ExpressionRewriter.AndAll([.. conjuncts.Where(Correlated)]));
            return BuildJoin(Plan, filtered, JoinType.Inner, on);
        }

        private LogicalPlan PushJoin(JoinPlan j)
        {
            // An inner join's ON conjuncts that read an outer value are a filter above it: pushed as one, an equality
            // of an outer value and a side's expression keys the domain's join instead of crossing the domain with a
            // side.
            if (j.JoinType == JoinType.Inner && j.Residual is { } on)
            {
                var conjuncts = ExpressionRewriter.SplitAnd(on);
                var outerConjuncts = conjuncts.Where(Correlated).ToList();
                if (outerConjuncts.Count > 0)
                {
                    var own = conjuncts.Where(c => !Correlated(c)).ToList();
                    var join = j with { Residual = own.Count == 0 ? null : ExpressionRewriter.AndAll(own) };
                    return Push(new FilterPlan(join, ExpressionRewriter.AndAll(outerConjuncts)));
                }
            }

            var w = Width;
            var leftCount = j.Left.Schema.Count;
            var left = Correlated(j.Left);
            var right = Correlated(j.Right);

            // Only the left reads the domain (or only the residual does): it goes on the left, [D, L, R].
            if (!right && j.JoinType is JoinType.Inner or JoinType.LeftOuter)
            {
                return new JoinPlan(
                    Push(j.Left),
                    j.Right,
                    j.JoinType,
                    [.. j.EquiKeys.Select(e => e with { LeftIndex = e.LeftIndex + w })],
                    j.Residual is null ? null : Shift(j.Residual),
                    Widen(j.Schema),
                    j.AllowNullKeys);
            }

            // Only the right reads it: it goes on the right, [L, D, R], and is moved to the front.
            if (!left && j.JoinType is JoinType.Inner or JoinType.RightOuter)
            {
                var residual = j.Residual is null
                    ? null
                    : ExpressionRewriter.Rewrite(
                        j.Residual,
                        c => c.Index < leftCount ? c : new ResolvedColumn(c.Index + w, c.Type),
                        r => Value(r, leftCount));
                var joined = new JoinPlan(
                    j.Left,
                    Push(j.Right),
                    j.JoinType,
                    [.. j.EquiKeys.Select(e => e with { RightIndex = e.RightIndex + w })],
                    residual,
                    Spliced(j.Schema, leftCount, Schema),
                    j.AllowNullKeys);
                return ProjectColumns(joined, [.. Enumerable.Range(leftCount, w), .. Enumerable.Range(0, leftCount), .. Enumerable.Range(leftCount + w, j.Right.Schema.Count)]);
            }

            // Both read it, or the side that is padded with NULLs, for each value by itself: each side gets the domain,
            // [D, L, D, R], and the join matches the domain values too, NULL to NULL. A join keeps NULL keys for all its
            // keys or for none, so the join's own keys, SQL equalities, drop NULL keys by a filter first: on both sides,
            // or on the padded side, where it is enough for a row of the other with a NULL to find none. A FULL JOIN
            // keeps every row: those with a NULL are padded beside the join.
            var full = j.JoinType == JoinType.FullOuter;
            var pushedLeft = Push(j.Left);
            var pushedRight = Push(j.Right);
            var alone = new List<LogicalPlan>();
            if (!j.AllowNullKeys && j.EquiKeys.Count > 0)
            {
                if (full)
                {
                    alone.AddRange(Padded(pushedLeft, [.. j.EquiKeys.Select(e => e.LeftIndex + w)], j.Schema, 0));
                    alone.AddRange(Padded(pushedRight, [.. j.EquiKeys.Select(e => e.RightIndex + w)], j.Schema, leftCount));
                }

                pushedLeft = j.JoinType == JoinType.LeftOuter ? pushedLeft : NonNull(pushedLeft, j.EquiKeys.Select(e => e.LeftIndex + w));
                pushedRight = j.JoinType == JoinType.RightOuter ? pushedRight : NonNull(pushedRight, j.EquiKeys.Select(e => e.RightIndex + w));
            }

            // The value of a row that is padded is that of the other side.
            var at = j.JoinType == JoinType.RightOuter ? w + leftCount : 0;
            Schema Domain(bool padded) => padded ? new Schema([.. Schema.Columns.Select(c => c with { Type = c.Type.WithNullable(true) })]) : Schema;
            var both = new JoinPlan(
                pushedLeft,
                pushedRight,
                j.JoinType,
                [.. Enumerable.Range(0, w).Select(m => new JoinEquality(m, m, Schema[m].Type)), .. j.EquiKeys.Select(e => new JoinEquality(e.LeftIndex + w, e.RightIndex + w, e.KeyType))],
                j.Residual is null
                    ? null
                    : ExpressionRewriter.Rewrite(
                        j.Residual,
                        c => new ResolvedColumn(c.Index + (c.Index < leftCount ? w : 2 * w), c.Type),
                        r => Value(r, at)),
                Domain(j.JoinType is JoinType.RightOuter or JoinType.FullOuter)
                    .Concat(Spliced(j.Schema, leftCount, Domain(j.JoinType is JoinType.LeftOuter or JoinType.FullOuter))),
                AllowNullKeys: true);
            int[] columns = [.. Enumerable.Range(w, leftCount), .. Enumerable.Range(2 * w + leftCount, j.Right.Schema.Count)];
            if (!full)
            {
                return ProjectColumns(both, [.. Enumerable.Range(at, w), .. columns]);
            }

            // Either side may be the padded one.
            var values = Enumerable.Range(0, w).Select(m =>
            {
                ResolvedExpression left = new ResolvedColumn(m, both.Schema[m].Type);
                ResolvedExpression right = new ResolvedColumn(w + leftCount + m, both.Schema[w + leftCount + m].Type);
                return new ProjectionItem(
                    new ResolvedCaseWhen(
                        [new ResolvedCaseClause(new ResolvedIsNull(left, Negated: true, new SqlBooleanType(false)), left)], right, Schema[m].Type),
                    Schema[m].Name);
            });
            var joinedRows = new ProjectPlan(
                both,
                [.. values, .. columns.Select(i => new ProjectionItem(new ResolvedColumn(i, both.Schema[i].Type), both.Schema[i].Name, both.Schema[i].Qualifier))],
                Widen(j.Schema));
            return alone.Count == 0 ? joinedRows : new UnionAllPlan([joinedRows, .. alone], joinedRows.Schema);
        }

        /// <summary>The rows of one side of a FULL JOIN, pushed, that have a NULL among <paramref name="keys"/>, the other
        /// side's columns NULL; none if they cannot have one. The side's columns are <paramref name="joined"/>'s from
        /// <paramref name="at"/> on.</summary>
        private IEnumerable<LogicalPlan> Padded(LogicalPlan side, int[] keys, Schema joined, int at)
        {
            var nullable = keys.Where(i => side.Schema[i].Type.Nullable).Select(i => (ResolvedExpression)new ResolvedIsNull(
                new ResolvedColumn(i, side.Schema[i].Type), Negated: false, new SqlBooleanType(false))).ToList();
            if (nullable.Count == 0)
            {
                return [];
            }

            var rows = new FilterPlan(side, nullable.Aggregate((a, b) => new ResolvedBinary(BinaryOperator.Or, a, b, new SqlBooleanType(false))));
            var count = side.Schema.Count - Width;
            var items = joined.Columns.Select((c, i) => new ProjectionItem(
                i >= at && i < at + count
                    ? new ResolvedColumn(i - at + Width, side.Schema[i - at + Width].Type)
                    : new ResolvedLiteral(LiteralKind.Null, null, c.Type),
                c.Name,
                c.Qualifier));
            return [new ProjectPlan(rows, [.. DomainItems(), .. items], Widen(joined))];
        }

        private LogicalPlan PushValues(ValuesPlan v)
        {
            var rows = v.Rows
                .Select(row => (LogicalPlan)new ProjectPlan(
                    Plan,
                    [.. DomainItems(), .. row.Select((e, i) => new ProjectionItem(Shift(e), v.Schema[i].Name, v.Schema[i].Qualifier))],
                    Widen(v.Schema)))
                .ToList();
            return rows.Count == 1 ? rows[0] : new UnionAllPlan(rows, Widen(v.Schema));
        }

        private SemiJoinPlan PushSemiJoin(SemiJoinPlan sj)
        {
            var keys = sj.EquiKeys.Select(k => k with { OuterKey = Shift(k.OuterKey) }).ToList();
            if (!Correlated(sj.Subquery))
            {
                return new SemiJoinPlan(Push(sj.Input), sj.Subquery, keys, sj.IsAnti);
            }

            return new SemiJoinPlan(
                Push(sj.Input),
                Push(sj.Subquery),
                [.. DomainKeys(), .. keys.Select(k => k with { InnerColumnIndex = k.InnerColumnIndex + Width })],
                sj.IsAnti);
        }

        // Subqueries that read no column of the query they are in. One that reads the domain, through a CTE, has a value for
        // each of its values.
        private LogicalPlan PushScalars(ScalarSubqueryJoinPlan s)
        {
            var plan = Push(s.Input);
            if (!s.Subqueries.Any(Correlated))
            {
                return new ScalarSubqueryJoinPlan(plan, s.Subqueries, Widen(s.Schema));
            }

            foreach (var subquery in s.Subqueries)
            {
                var schema = new Schema([.. plan.Schema.Columns, Widen(s.Schema)[plan.Schema.Count]]);
                plan = Correlated(subquery)
                    ? new CorrelatedScalarSubqueryJoinPlan(plan, Push(subquery), [.. DomainKeys()], Width, schema)
                    : new ScalarSubqueryJoinPlan(plan, [subquery], schema);
            }

            return plan;
        }

        private CorrelatedScalarSubqueryJoinPlan PushScalarJoin(CorrelatedScalarSubqueryJoinPlan cs)
        {
            if (cs.EmptyValue is { } empty && Correlated(empty))
            {
                throw new InvalidOperationException("internal: a correlated scalar subquery's empty value reads an outer value");
            }

            var keys = cs.CorrelationKeys.Select(k => k with { OuterKey = Shift(k.OuterKey) }).ToList();
            if (!Correlated(cs.Subquery))
            {
                return cs with { Input = Push(cs.Input), CorrelationKeys = keys, Schema = Widen(cs.Schema) };
            }

            return cs with
            {
                Input = Push(cs.Input),
                Subquery = Push(cs.Subquery),
                CorrelationKeys = [.. DomainKeys(), .. keys.Select(k => k with { InnerColumnIndex = k.InnerColumnIndex + Width })],
                ScalarColumnIndex = cs.ScalarColumnIndex + Width,
                Schema = Widen(cs.Schema),
            };
        }

        /// <summary><paramref name="e"/> over a pushed plan: its columns after the domain's, its correlation
        /// references the domain's columns.</summary>
        private ResolvedExpression Shift(ResolvedExpression e) => ExpressionRewriter.Rewrite(
            e,
            c => new ResolvedColumn(c.Index + Width, c.Type),
            r => Value(r));

        /// <summary>What a correlation reference reads, the domain's column at <paramref name="at"/> on.</summary>
        private ResolvedExpression Value(ResolvedCorrelationRef r, int at = 0) =>
            _column.TryGetValue(r.OuterIndex, out var column) ? new ResolvedColumn(at + column, r.Type) : _scope.Value(r.OuterIndex);

        private SortKey Shift(SortKey key) => key with { Expression = Shift(key.Expression) };

        private List<ResolvedExpression> Partition(IReadOnlyList<ResolvedExpression> keys) => [.. DomainRefs(), .. keys.Select(Shift)];

        private List<SortKey> Sort(IReadOnlyList<SortKey> keys) => [.. keys.Select(Shift)];

        private Schema Widen(Schema schema) => Schema.Concat(schema);

        private List<ProjectionItem> DomainItems() =>
            [.. Schema.Columns.Select((c, m) => new ProjectionItem(new ResolvedColumn(m, c.Type), c.Name))];

        private IEnumerable<ResolvedExpression> DomainRefs() =>
            Schema.Columns.Select((c, m) => (ResolvedExpression)new ResolvedColumn(m, c.Type));

        /// <summary>A pushed input's domain columns against the pushed subquery's, null-safe.</summary>
        private IEnumerable<SemiJoinEqui> DomainKeys() =>
            Schema.Columns.Select((c, m) => new SemiJoinEqui(new ResolvedColumn(m, c.Type), m, c.Type, NullSafe: true));

        /// <summary><paramref name="schema"/> with <paramref name="inserted"/> at <paramref name="at"/>.</summary>
        private static Schema Spliced(Schema schema, int at, Schema inserted) => new(
            [.. schema.Columns.Take(at), .. inserted.Columns, .. schema.Columns.Skip(at)]);

        /// <summary>The rows of <paramref name="p"/> whose columns <paramref name="indices"/> are all non-NULL.</summary>
        private static FilterPlan NonNull(LogicalPlan p, IEnumerable<int> indices) => new(
            p,
            ExpressionRewriter.AndAll([.. indices.Select(i => (ResolvedExpression)new ResolvedIsNull(
                new ResolvedColumn(i, p.Schema[i].Type), Negated: true, new SqlBooleanType(false)))]));
    }
}
