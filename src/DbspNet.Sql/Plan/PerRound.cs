// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// A query over the rows of one round, turned into one over the rows of all rounds at once, each with its
/// round in front (docs/design-trampoline.md, the rounds mode): what the query gives for round <c>r</c> is the
/// rows of the result whose <c>$round</c> is <c>r</c>. It is the decorrelation of the query over the domain
/// of the rounds (docs/design-decorrelation.md), with one difference: the working table itself carries the
/// outer value, so nothing is joined that reads it.
/// </summary>
/// <remarks>
/// The query runs for a round only if the round has rows for it, so the domain is the distinct rounds of the
/// working table. It is needed only where a part of the query that does not read the working table has to be
/// given once per round (a branch of a <c>UNION ALL</c>, a side of an outer join), and for the row a global
/// aggregate has over no rows.
/// </remarks>
internal sealed class PerRound
{
    /// <summary>The name of the round's column.</summary>
    public const string RoundName = "$round";

    /// <summary>The type of the round's column.</summary>
    public static readonly SqlType RoundType = new SqlBigintType(false);

    private static readonly Schema Round = new([new SchemaColumn(RoundName, RoundType)]);
    private static readonly ResolvedColumn RoundRef = new(0, RoundType);

    private readonly CteRef _working;
    private readonly LogicalPlan _staged;
    private readonly DistinctPlan _domain;
    private readonly Dictionary<CteRef, CteRef> _ctes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CteRef, bool> _cteReads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LogicalPlan, bool> _reads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LogicalPlan, LogicalPlan> _lifted = new(ReferenceEqualityComparer.Instance);

    /// <param name="working">The working table, as the query reads it.</param>
    /// <param name="staged">Its rows of every round, the round in front.</param>
    public PerRound(CteRef working, LogicalPlan staged)
    {
        _working = working;
        _staged = staged;
        _domain = new DistinctPlan(new ProjectPlan(staged, [new ProjectionItem(RoundRef, RoundName)], Round));
    }

    /// <summary><paramref name="schema"/> with the round in front.</summary>
    public static Schema Widen(Schema schema) => Round.Concat(schema);

    /// <summary><paramref name="query"/> for every round at once, the round in front of its columns.</summary>
    public LogicalPlan Lift(LogicalPlan query)
    {
        if (!Reads(query))
        {
            return Cross(query);
        }

        if (!_lifted.TryGetValue(query, out var lifted))
        {
            lifted = LiftNode(query);
            _lifted[query] = lifted;
        }

        return lifted;
    }

    private LogicalPlan LiftNode(LogicalPlan p) => p switch
    {
        CteScanPlan c when ReferenceEquals(c.Cte, _working) => _staged,
        CteScanPlan c => new CteScanPlan(LiftCte(c.Cte), Widen(c.Schema)),
        FilterPlan f => new FilterPlan(Lift(f.Input), Shift(f.Predicate)),
        ProjectPlan pr => new ProjectPlan(
            Lift(pr.Input),
            [new ProjectionItem(RoundRef, RoundName), .. pr.Projections.Select(i => i with { Expression = Shift(i.Expression) })],
            Widen(pr.Schema)),
        UnnestPlan u => new UnnestPlan(Lift(u.Input), Shift(u.List), Widen(u.Schema)),
        UnionAllPlan u => new UnionAllPlan([.. u.Branches.Select(Lift)], Widen(u.Schema)),
        DifferencePlan d => new DifferencePlan(Lift(d.Left), Lift(d.Right)),
        DistinctPlan d => new DistinctPlan(Lift(d.Input)),
        AggregatePlan a => Aggregate(a),
        JoinPlan j => Join(j),
        SemiJoinPlan sj => SemiJoin(sj),
        ScalarSubqueryJoinPlan s => Scalars(s),
        CorrelatedScalarSubqueryJoinPlan cs => CorrelatedScalar(cs),

        // An order, a rank or a frame is one of the round's rows.
        TopKPlan t => TopK(t),
        PartitionedTopKPlan t => new PartitionedTopKPlan(Lift(t.Input), Keys(t.PartitionKeys), Sort(t.SortKeys), t.Function, t.Limit),
        PartitionedRankPlan r => new PartitionedRankPlan(
            Lift(r.Input), Keys(r.PartitionKeys), Sort(r.SortKeys), r.Function, Widen(r.Schema)),
        WindowAggregatePlan w => new WindowAggregatePlan(
            Lift(w.Input),
            Keys(w.PartitionKeys),
            w.OrderKey is null ? null : Shift(w.OrderKey),
            w.Frame,
            [.. w.Aggregates.Select(c => c.MapExpressions(Shift))],
            Widen(w.Schema)),
        WindowOffsetPlan w => new WindowOffsetPlan(
            Lift(w.Input),
            Keys(w.PartitionKeys),
            Sort(w.OrderKeys),
            [.. w.Functions.Select(f => f with { Value = Shift(f.Value) })],
            Widen(w.Schema)),
        TemporalFilterPlan => throw new ResolveException("a filter on NOW() over a trampoline's working table is not supported"),
        RecursivePlan => throw new ResolveException(
            "a recursive query or trampoline that reads the working table of the trampoline around it is not supported"),
        _ => throw new ResolveException($"{p.GetType().Name} over a trampoline's working table is not supported"),
    };

    // A CTE of the query that reads the working table: one lifted, shared by its scans.
    private CteRef LiftCte(CteRef cte)
    {
        if (!_ctes.TryGetValue(cte, out var lifted))
        {
            lifted = new CteRef(cte.Name, Lift(cte.Plan));
            _ctes[cte] = lifted;
        }

        return lifted;
    }

    private LogicalPlan Aggregate(AggregatePlan a)
    {
        var grouped = new AggregatePlan(
            Lift(a.Input),
            [RoundRef, .. a.GroupKeys.Select(Shift)],
            [.. a.Aggregates.Select(c => c.MapExpressions(Shift))],
            Widen(a.Schema));

        // A global aggregate has its row over no rows too: for a round whose rows the input filters away.
        if (a.GroupKeys.Count > 0 || InEveryRound(a.Input))
        {
            return grouped;
        }

        var missing = new DifferencePlan(_domain, new ProjectPlan(grouped, [new ProjectionItem(RoundRef, RoundName)], Round));
        var values = Compiler.PlanToCircuit.EmptySetRow(grouped);
        var items = new List<ProjectionItem> { new(RoundRef, RoundName) };
        for (var i = 0; i < values.Length; i++)
        {
            var type = a.Aggregates[i].ResultType;
            items.Add(new ProjectionItem(
                values[i] is null
                    ? new ResolvedLiteral(LiteralKind.Null, null, type.WithNullable(true))
                    : new ResolvedLiteral(LiteralKind.Integer, values[i], type),
                a.Schema[i].Name,
                a.Schema[i].Qualifier));
        }

        return new UnionAllPlan([grouped, new ProjectPlan(missing, items, grouped.Schema)], grouped.Schema);
    }

    /// <summary>Whether <paramref name="p"/> has a row in every round the working table has one in: then a global
    /// aggregate over it never lacks its group.</summary>
    private bool InEveryRound(LogicalPlan p) => p switch
    {
        CteScanPlan c => ReferenceEquals(c.Cte, _working) || (Reads(p) && InEveryRound(c.Cte.Plan)),
        ProjectPlan pr => InEveryRound(pr.Input),
        DistinctPlan d => InEveryRound(d.Input),
        AggregatePlan a => a.GroupKeys.Count == 0 || InEveryRound(a.Input),
        UnionAllPlan u => u.Branches.Any(InEveryRound),
        JoinPlan { JoinType: JoinType.LeftOuter or JoinType.FullOuter } j => InEveryRound(j.Left),
        JoinPlan { JoinType: JoinType.RightOuter } j => InEveryRound(j.Right),
        ScalarSubqueryJoinPlan s => InEveryRound(s.Input),
        CorrelatedScalarSubqueryJoinPlan cs => InEveryRound(cs.Input),
        PartitionedRankPlan r => InEveryRound(r.Input),
        WindowAggregatePlan w => InEveryRound(w.Input),
        WindowOffsetPlan w => InEveryRound(w.Input),
        _ => false,
    };

    private LogicalPlan Join(JoinPlan j)
    {
        var left = Reads(j.Left);
        var right = Reads(j.Right);
        var leftCount = j.Left.Schema.Count;

        // Only the left reads it, and no row of the right stands alone: [r, L, R].
        if (!right && j.JoinType is JoinType.Inner or JoinType.LeftOuter && left)
        {
            return j with
            {
                Left = Lift(j.Left),
                EquiKeys = [.. j.EquiKeys.Select(e => e with { LeftIndex = e.LeftIndex + 1 })],
                Residual = j.Residual is null ? null : Shift(j.Residual),
                Schema = Widen(j.Schema),
            };
        }

        // The mirror: [L, r, R], the round moved to the front.
        if (!left && j.JoinType is JoinType.Inner or JoinType.RightOuter && right)
        {
            var joined = j with
            {
                Right = Lift(j.Right),
                EquiKeys = [.. j.EquiKeys.Select(e => e with { RightIndex = e.RightIndex + 1 })],
                Residual = j.Residual is null ? null : Moved(j.Residual, i => i < leftCount ? i : i + 1),
                Schema = Spliced(j.Schema, leftCount, nullable: false),
            };
            return Columns(joined, Widen(j.Schema), [new ResolvedColumn(leftCount, RoundType), .. Range(joined.Schema, 0, leftCount), .. Range(joined.Schema, leftCount + 1, j.Right.Schema.Count)]);
        }

        // Both sides have a round, each side that does not read it given once per round: [r, L, r', R].
        var padsLeft = j.JoinType is JoinType.RightOuter or JoinType.FullOuter;
        var padsRight = j.JoinType is JoinType.LeftOuter or JoinType.FullOuter;
        var schema = new Schema(
        [
            new SchemaColumn(RoundName, RoundType.WithNullable(padsLeft)),
            .. j.Schema.Columns.Take(leftCount),
            new SchemaColumn(RoundName, RoundType.WithNullable(padsRight)),
            .. j.Schema.Columns.Skip(leftCount),
        ]);
        var both = new JoinPlan(
            Lift(j.Left),
            Lift(j.Right),
            j.JoinType,
            [new JoinEquality(0, 0, RoundType), .. j.EquiKeys.Select(e => new JoinEquality(e.LeftIndex + 1, e.RightIndex + 1, e.KeyType))],
            j.Residual is null ? null : Moved(j.Residual, i => i < leftCount ? i + 1 : i + 2),
            schema,
            j.AllowNullKeys);
        ResolvedExpression leftRound = new ResolvedColumn(0, schema[0].Type);
        ResolvedExpression rightRound = new ResolvedColumn(leftCount + 1, schema[leftCount + 1].Type);
        var round = j.JoinType switch
        {
            JoinType.RightOuter => rightRound,
            JoinType.FullOuter => new ResolvedCaseWhen(
                [new ResolvedCaseClause(new ResolvedIsNull(leftRound, Negated: true, new SqlBooleanType(false)), leftRound)],
                rightRound,
                RoundType),
            _ => leftRound,
        };
        return Columns(both, Widen(j.Schema), [round, .. Range(schema, 1, leftCount), .. Range(schema, leftCount + 2, j.Right.Schema.Count)]);
    }

    private SemiJoinPlan SemiJoin(SemiJoinPlan sj)
    {
        var keys = sj.EquiKeys.Select(k => k with { OuterKey = Shift(k.OuterKey) });
        return Reads(sj.Subquery)
            ? new SemiJoinPlan(Lift(sj.Input), Lift(sj.Subquery), [RoundKey, .. keys.Select(Behind)], sj.IsAnti)
            : new SemiJoinPlan(Lift(sj.Input), sj.Subquery, [.. keys], sj.IsAnti);
    }

    private LogicalPlan CorrelatedScalar(CorrelatedScalarSubqueryJoinPlan cs)
    {
        var keys = cs.CorrelationKeys.Select(k => k with { OuterKey = Shift(k.OuterKey) });
        return Reads(cs.Subquery)
            ? cs with
            {
                Input = Lift(cs.Input),
                Subquery = Lift(cs.Subquery),
                CorrelationKeys = [RoundKey, .. keys.Select(Behind)],
                ScalarColumnIndex = cs.ScalarColumnIndex + 1,
                Schema = Widen(cs.Schema),
            }
            : cs with { Input = Lift(cs.Input), CorrelationKeys = [.. keys], Schema = Widen(cs.Schema) };
    }

    // Uncorrelated scalar subqueries, one column each behind the input's. One that reads the working table has a
    // value per round, so it becomes one correlated by the round.
    private LogicalPlan Scalars(ScalarSubqueryJoinPlan s)
    {
        var current = Lift(s.Input);
        foreach (var subquery in s.Subqueries)
        {
            var schema = current.Schema.Concat(new Schema([s.Schema[current.Schema.Count - 1]]));
            current = Reads(subquery)
                ? new CorrelatedScalarSubqueryJoinPlan(current, Lift(subquery), [RoundKey], ScalarColumnIndex: 1, schema)
                : new ScalarSubqueryJoinPlan(current, [subquery], schema);
        }

        return current;
    }

    // The first rows of each round. An OFFSET counts from the round's first row: a rank and a filter on it.
    private LogicalPlan TopK(TopKPlan t)
    {
        var input = Lift(t.Input);
        if (t.Offset is not > 0)
        {
            return t.Limit is { } limit
                ? new PartitionedTopKPlan(input, [RoundRef], Sort(t.SortKeys), RankFunction.RowNumber, limit)
                : input;
        }

        var rankType = new SqlBigintType(false);
        var ranked = new PartitionedRankPlan(
            input, [RoundRef], Sort(t.SortKeys), RankFunction.RowNumber,
            input.Schema.Concat(new Schema([new SchemaColumn("$rank", rankType)])));
        ResolvedExpression rank = new ResolvedColumn(input.Schema.Count, rankType);
        var boolean = new SqlBooleanType(false);
        ResolvedExpression Literal(long value) => new ResolvedLiteral(LiteralKind.Integer, value, rankType);
        ResolvedExpression keep = new ResolvedBinary(BinaryOperator.Greater, rank, Literal(t.Offset.Value), boolean);
        if (t.Limit is { } count)
        {
            keep = new ResolvedBinary(
                BinaryOperator.And,
                keep,
                new ResolvedBinary(BinaryOperator.LessEqual, rank, Literal(checked(t.Offset.Value + count)), boolean),
                boolean);
        }

        return Columns(new FilterPlan(ranked, keep), input.Schema, [.. Range(ranked.Schema, 0, input.Schema.Count)]);
    }

    /// <summary>Whether <paramref name="p"/> reads the working table.</summary>
    public bool Reads(LogicalPlan p)
    {
        if (!_reads.TryGetValue(p, out var reads))
        {
            reads = p is CteScanPlan c
                ? ReferenceEquals(c.Cte, _working) || CteReads(c.Cte)
                : AnyChild(p);
            _reads[p] = reads;
        }

        return reads;
    }

    private bool CteReads(CteRef cte)
    {
        if (!_cteReads.TryGetValue(cte, out var reads))
        {
            // False while it is computed: a loop's relation read by its own bodies.
            _cteReads[cte] = false;
            reads = Reads(cte.Plan);
            _cteReads[cte] = reads;
        }

        return reads;
    }

    private bool AnyChild(LogicalPlan p)
    {
        var any = false;
        Compiler.PlanToCircuit.ForEachChild(p, child => any |= Reads(child));
        return any;
    }

    /// <summary>Every round with every row of <paramref name="p"/>, which does not read the working table.</summary>
    private JoinPlan Cross(LogicalPlan p) => new(_domain, p, JoinType.Inner, [], null, Widen(p.Schema));

    private static ResolvedExpression Shift(ResolvedExpression e) => ExpressionRewriter.ShiftColumnIndices(e, 1);

    private static SortKey Shift(SortKey key) => key with { Expression = Shift(key.Expression) };

    private static List<ResolvedExpression> Keys(IReadOnlyList<ResolvedExpression> keys) => [RoundRef, .. keys.Select(Shift)];

    private static List<SortKey> Sort(IReadOnlyList<SortKey> keys) => [.. keys.Select(Shift)];

    private static ResolvedExpression Moved(ResolvedExpression e, Func<int, int> to) => ExpressionRewriter.Rewrite(
        e,
        c => new ResolvedColumn(to(c.Index), c.Type),
        _ => throw new InvalidOperationException("internal: a correlation left in a trampoline's branch"));

    private static readonly SemiJoinEqui RoundKey = new(RoundRef, 0, RoundType);

    private static SemiJoinEqui Behind(SemiJoinEqui key) => key with { InnerColumnIndex = key.InnerColumnIndex + 1 };

    private static Schema Spliced(Schema schema, int at, bool nullable) => new(
    [
        .. schema.Columns.Take(at),
        new SchemaColumn(RoundName, RoundType.WithNullable(nullable)),
        .. schema.Columns.Skip(at),
    ]);

    private static IEnumerable<ResolvedExpression> Range(Schema schema, int from, int count) =>
        Enumerable.Range(from, count).Select(i => (ResolvedExpression)new ResolvedColumn(i, schema[i].Type));

    private static ProjectPlan Columns(LogicalPlan input, Schema schema, IReadOnlyList<ResolvedExpression> columns) => new(
        input,
        [.. columns.Select((c, i) => new ProjectionItem(c, schema[i].Name, schema[i].Qualifier))],
        schema);
}
