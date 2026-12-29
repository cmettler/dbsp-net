// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// <c>FROM a, LATERAL (query) t</c>: a subquery that reads the FROM items before it, evaluated for each of their rows
/// (docs/design-decorrelation.md, LATERAL).
/// </summary>
public sealed partial class Resolver
{
    private LogicalPlan ResolveLateralJoin(
        JoinClause join, DerivedTableReference lateral, IReadOnlyDictionary<string, CteRef> cteScope, OuterScope? outer)
    {
        if (join.Type is not (JoinType.Inner or JoinType.LeftOuter) || join.UsingColumns is not null)
        {
            throw new ResolveException(
                "LATERAL joins only as CROSS JOIN, a comma, JOIN … ON or LEFT JOIN … ON: it reads the rows on its left");
        }

        var left = ResolveFrom(join.Left, cteScope, outer);
        var scope = new OuterScope(left.Schema, outer);
        var right = ResolveDerivedTable(lateral, cteScope, scope);
        CheckNoDuplicateQualifiers(left.Schema, right.Schema);
        var on = ResolveScalarExpression(join.OnCondition!, left.Schema.Concat(right.Schema), outer: outer);
        EnsureBooleanCoercible(on, "JOIN ON");

        var rows = new DependentJoin(left, scope);
        return join.Type == JoinType.Inner ? rows.With(right, on) : rows.LeftWith(right, on);
    }

    /// <summary>
    /// The rows of <paramref name="rows"/>, each with the rows a plan that reads it has for it (the dependent join of
    /// Neumann and Kemper, "Unnesting Arbitrary Queries"), as ordinary nodes.
    /// </summary>
    /// <param name="rows">The rows, a multiset.</param>
    /// <param name="scope">What a correlation reference of the plan reads (<see cref="OuterScope.Value"/>): a column of
    /// <paramref name="rows"/>, or what the query around reads from outside itself.</param>
    /// <remarks>
    /// Where the plan treats its rows one by one, <paramref name="rows"/> themselves go through it: a filter, a
    /// projection, a join are the same for a row with others beside it. So the result is linear in them, with no state
    /// but the joins' own, and an equality with one of their columns keys a join. <see cref="Domain"/> does the same with
    /// the distinct values read, which an aggregate, a DISTINCT or a LIMIT needs, since they would count a row that is
    /// there twice; those go through it, and are joined back to the rows. An ordinary subquery is always joined back, so
    /// it uses only <see cref="Domain"/>.
    /// </remarks>
    private sealed class DependentJoin(LogicalPlan rows, OuterScope scope)
    {
        private readonly int _width = rows.Schema.Count;

        /// <summary>
        /// The rows' columns and, behind them, <paramref name="p"/>'s; those that meet <paramref name="on"/>, a condition
        /// over both.
        /// </summary>
        public LogicalPlan With(LogicalPlan p, ResolvedExpression? on)
        {
            if (!Correlated(p))
            {
                return BuildJoin(rows, p, JoinType.Inner, on ?? True);
            }

            // A CTE is computed once, for all that read it.
            if (ReadsThroughCte(p))
            {
                return Whole(p, on);
            }

            switch (p)
            {
                case FilterPlan f:
                    // What reads the rows joins them to the input; the rest filters an input that does not read them.
                    var (input, conditions) = Split(f);
                    return With(input, And([.. conditions, .. Conjuncts(on)]));

                case ProjectPlan pr:
                    return new ProjectPlan(
                        With(pr.Input, on is null ? null : Through(pr, on)),
                        [.. RowItems(), .. pr.Projections.Select(i => i with { Expression = Shift(i.Expression) })],
                        Widen(pr.Schema));

                case UnionAllPlan u:
                    return new UnionAllPlan([.. u.Branches.Select(b => With(b, on))], Widen(u.Schema));

                case UnnestPlan u:
                    return Where(new UnnestPlan(With(u.Input, null), Shift(u.List), Widen(u.Schema)), on);

                case ValuesPlan v:
                    var values = v.Rows
                        .Select(row => (LogicalPlan)new ProjectPlan(
                            rows,
                            [.. RowItems(), .. row.Select((e, i) => new ProjectionItem(Shift(e), v.Schema[i].Name, v.Schema[i].Qualifier))],
                            Widen(v.Schema)))
                        .ToList();
                    return Where(values.Count == 1 ? values[0] : new UnionAllPlan(values, Widen(v.Schema)), on);

                case JoinPlan { JoinType: JoinType.Inner, AllowNullKeys: false } j:
                    return Join(j, on);

                // Its padded side the same for every row.
                case JoinPlan { JoinType: JoinType.LeftOuter } j when !Correlated(j.Right):
                    return Where(
                        new JoinPlan(
                            With(j.Left, null),
                            j.Right,
                            j.JoinType,
                            [.. j.EquiKeys.Select(e => e with { LeftIndex = e.LeftIndex + _width })],
                            j.Residual is null ? null : Shift(j.Residual),
                            Widen(j.Schema),
                            j.AllowNullKeys),
                        on);

                case SemiJoinPlan sj:
                    var keys = sj.EquiKeys.Select(k => k with { OuterKey = Shift(k.OuterKey) });
                    var (subquery, all) = Subquery(sj.Subquery, keys);
                    return new SemiJoinPlan(With(sj.Input, on), subquery, all, sj.IsAnti);

                case ScalarSubqueryJoinPlan s when !s.Subqueries.Any(Correlated):
                    return Where(new ScalarSubqueryJoinPlan(With(s.Input, null), s.Subqueries, Widen(s.Schema)), on);

                case CorrelatedScalarSubqueryJoinPlan cs when !Correlated(cs.EmptyValue) && !Correlated(cs.Value):
                    var (scalar, correlation) = Subquery(cs.Subquery, cs.CorrelationKeys.Select(k => k with { OuterKey = Shift(k.OuterKey) }));
                    var before = scalar.Schema.Count - cs.Subquery.Schema.Count;
                    return Where(
                        cs with
                        {
                            Input = With(cs.Input, null),
                            Subquery = scalar,
                            CorrelationKeys = correlation,
                            ScalarColumnIndex = cs.ScalarColumnIndex + before,
                            Value = cs.Value is null ? null : ExpressionRewriter.ShiftColumnIndices(cs.Value, before),
                            Schema = Widen(cs.Schema),
                        },
                        on);

                default:
                    return Whole(p, on);
            }
        }

        /// <summary>As <see cref="With"/>, and a row for which <paramref name="p"/> has none that meets
        /// <paramref name="on"/> once, with NULLs for its columns.</summary>
        public LogicalPlan LeftWith(LogicalPlan p, ResolvedExpression on)
        {
            // Most often what reads the rows is a condition on something that does not: then that is the condition of an
            // ordinary outer join.
            if (Uncorrelated(p, [.. Enumerable.Range(0, p.Schema.Count)]) is { } plain)
            {
                var read = ExpressionRewriter.Rewrite(
                    on,
                    c => c.Index < _width ? c : new ResolvedColumn(_width + plain.Columns[c.Index - _width], c.Type),
                    static r => r);
                var joined = BuildJoin(rows, plain.Plan, JoinType.LeftOuter, And([.. plain.On, .. ExpressionRewriter.SplitAnd(read)])!);
                return new ProjectPlan(
                    joined,
                    [
                        .. RowItems(),
                        .. plain.Columns.Select((c, i) => new ProjectionItem(
                            new ResolvedColumn(_width + c, joined.Schema[_width + c].Type), p.Schema[i].Name, p.Schema[i].Qualifier)),
                    ],
                    Padded(p.Schema));
            }

            // The rows with a match are in the join; the others are those that are not in it, whole. A match depends on
            // the row's values alone, so a row that is there twice has one both times or never.
            var matched = With(p, on);
            var others = new SemiJoinPlan(
                rows,
                matched,
                [.. rows.Schema.Columns.Select((c, i) => new NullSafeSemiJoinEqui(new ResolvedColumn(i, c.Type), i, c.Type))],
                IsAnti: true);
            var padded = new ProjectPlan(
                others,
                [
                    .. RowItems(),
                    .. p.Schema.Columns.Select(c => new ProjectionItem(
                        new ResolvedLiteral(LiteralKind.Null, null, c.Type.WithNullable(true)), c.Name, c.Qualifier)),
                ],
                Padded(p.Schema));
            return new UnionAllPlan([matched, padded], Padded(p.Schema));
        }

        /// <summary>
        /// <paramref name="p"/> as conditions on a plan that does not read the rows, and the columns
        /// <paramref name="columns"/> of it; null if it is not of that shape.
        /// </summary>
        private (LogicalPlan Plan, List<ResolvedExpression> On, int[] Columns)? Uncorrelated(LogicalPlan p, int[] columns)
        {
            if (!Correlated(p))
            {
                return (p, [], columns);
            }

            switch (p)
            {
                case ProjectPlan pr when columns.All(c => pr.Projections[c].Expression is ResolvedColumn):
                    return Uncorrelated(pr.Input, [.. columns.Select(c => ((ResolvedColumn)pr.Projections[c].Expression).Index)]);
                case FilterPlan f when !Correlated(f.Input):
                    var (input, conditions) = Split(f);
                    return (input, conditions, columns);
                default:
                    return null;
            }
        }

        // A filter as conditions over [rows, its input], less those that can stay on an input that does not read the rows.
        private (LogicalPlan Input, List<ResolvedExpression> Conditions) Split(FilterPlan f)
        {
            var conjuncts = ExpressionRewriter.SplitAnd(f.Predicate);
            var own = Correlated(f.Input) ? [] : conjuncts.Where(c => !Correlated(c)).ToList();
            return (
                own.Count == 0 ? f.Input : new FilterPlan(f.Input, ExpressionRewriter.AndAll(own)),
                [.. conjuncts.Except(own).Select(Shift)]);
        }

        /// <summary>An inner join of which a side or the condition reads the rows: they are joined to one side, the
        /// result to the other.</summary>
        private LogicalPlan Join(JoinPlan j, ResolvedExpression? on)
        {
            var leftCount = j.Left.Schema.Count;
            var rightCount = j.Right.Schema.Count;
            var split = _width + leftCount;

            // Every condition, over [rows, left, right].
            var conditions = new List<ResolvedExpression>(Conjuncts(on));
            conditions.AddRange(j.EquiKeys.Select(e => new ResolvedBinary(
                BinaryOperator.Equal,
                new ResolvedColumn(_width + e.LeftIndex, j.Left.Schema[e.LeftIndex].Type),
                new ResolvedColumn(split + e.RightIndex, j.Right.Schema[e.RightIndex].Type),
                new SqlBooleanType(j.Left.Schema[e.LeftIndex].Type.Nullable || j.Right.Schema[e.RightIndex].Type.Nullable))));
            if (j.Residual is { } residual)
            {
                conditions.AddRange(ExpressionRewriter.SplitAnd(residual).Select(Shift));
            }

            bool Reads(ResolvedExpression e, int from, int to) => ExpressionRewriter.CollectColumnIndices(e).Any(c => c >= from && c < to);
            bool Tied(LogicalPlan side, int from, int to, int other, int otherEnd) =>
                Correlated(side) || conditions.Exists(c => Reads(c, 0, _width) && Reads(c, from, to) && !Reads(c, other, otherEnd));

            // The left first, unless only the right has to do with the rows: every row with every row of the left is what
            // joining them in the other order avoids.
            var end = split + rightCount;
            if (Tied(j.Left, _width, split, split, end) || !Tied(j.Right, split, end, _width, split))
            {
                var first = With(j.Left, And([.. conditions.Where(c => !Reads(c, split, end))]));
                return new DependentJoin(first, scope).With(j.Right, And([.. conditions.Where(c => Reads(c, split, end))]));
            }

            ResolvedExpression Swapped(ResolvedExpression e) => ExpressionRewriter.Rewrite(
                e,
                c => c.Index < _width ? c : new ResolvedColumn(c.Index < split ? c.Index + rightCount : c.Index - leftCount, c.Type),
                static r => r);
            var right = With(j.Right, And([.. conditions.Where(c => !Reads(c, _width, split)).Select(Swapped)]));
            var both = new DependentJoin(right, scope).With(j.Left, And([.. conditions.Where(c => Reads(c, _width, split)).Select(Swapped)]));
            return ProjectColumns(
                both,
                [.. Enumerable.Range(0, _width), .. Enumerable.Range(_width + rightCount, leftCount), .. Enumerable.Range(_width, rightCount)]);
        }

        /// <summary>A plan that looks at several rows at once: for each combination of the values it reads, joined to
        /// the rows that have them.</summary>
        private LogicalPlan Whole(LogicalPlan p, ResolvedExpression? on)
        {
            var domain = Values(p);
            var width = domain.Schema.Count;
            var pushed = domain.Push(p);
            var joined = new JoinPlan(
                rows,
                pushed,
                JoinType.Inner,
                [.. domain.Keys.Select(k => new JoinEquality(((ResolvedColumn)k.OuterKey).Index, k.InnerColumnIndex, k.Type))],
                on is null
                    ? null
                    : ExpressionRewriter.Rewrite(on, c => c.Index < _width ? c : new ResolvedColumn(c.Index + width, c.Type), static r => r),
                rows.Schema.Concat(pushed.Schema),
                AllowNullKeys: true);
            return ProjectColumns(joined, [.. Enumerable.Range(0, _width), .. Enumerable.Range(_width + width, p.Schema.Count)]);
        }

        // A subquery of a semi-join or a scalar join, which keeps or widens a row, and the keys that find a row's.
        private (LogicalPlan Plan, List<SemiJoinEqui> Keys) Subquery(LogicalPlan subquery, IEnumerable<SemiJoinEqui> keys)
        {
            if (!Correlated(subquery))
            {
                return (subquery, [.. keys]);
            }

            var domain = Values(subquery);
            return (
                domain.Push(subquery),
                [.. domain.Keys, .. keys.Select(k => k with { InnerColumnIndex = k.InnerColumnIndex + domain.Schema.Count })]);
        }

        // The combinations of the rows' values that `p` reads.
        private Domain Values(LogicalPlan p) =>
            new([.. FindAllCorrelations(p, scope).Where(i => scope.Value(i) is ResolvedColumn)], rows, scope);

        private bool Correlated(LogicalPlan p) => FindAllCorrelations(p, scope).Count > 0;

        // Whether it reads the rows through a CTE.
        private bool ReadsThroughCte(LogicalPlan p) =>
            p is CteScanPlan ? Correlated(p) : PlanColumnLiveness.Children(p).Any(ReadsThroughCte);

        private static bool Correlated(ResolvedExpression? e) => e is not null && ExpressionRewriter.CollectCorrelationIndices(e).Count > 0;

        // An expression over p, over [rows, p].
        private ResolvedExpression Shift(ResolvedExpression e) => ExpressionRewriter.Rewrite(
            e, c => new ResolvedColumn(c.Index + _width, c.Type), r => scope.Value(r.OuterIndex));

        // A condition over [rows, a projection], over [rows, its input].
        private ResolvedExpression Through(ProjectPlan pr, ResolvedExpression on) => ExpressionRewriter.Rewrite(
            on, c => c.Index < _width ? c : Shift(pr.Projections[c.Index - _width].Expression), static r => r);

        private Schema Widen(Schema schema) => rows.Schema.Concat(schema);

        private Schema Padded(Schema schema) => rows.Schema.Concat(new Schema(
            [.. schema.Columns.Select(c => new SchemaColumn(c.Name, c.Type.WithNullable(true), c.Qualifier))]));

        private IEnumerable<ProjectionItem> RowItems() =>
            rows.Schema.Columns.Select((c, i) => new ProjectionItem(new ResolvedColumn(i, c.Type), c.Name, c.Qualifier));

        private static readonly ResolvedLiteral True = new(LiteralKind.Boolean, true, new SqlBooleanType(false));

        private static List<ResolvedExpression> Conjuncts(ResolvedExpression? e) => e is null ? [] : ExpressionRewriter.SplitAnd(e);

        private static ResolvedExpression? And(IReadOnlyList<ResolvedExpression> conjuncts) =>
            conjuncts.Count == 0 ? null : ExpressionRewriter.AndAll(conjuncts);

        private static LogicalPlan Where(LogicalPlan p, ResolvedExpression? on) => on is null ? p : new FilterPlan(p, on);
    }
}
