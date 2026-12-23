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
/// rows of the result whose <c>$round</c> is <c>r</c>. Where the waves of a round are kept apart, "round" here is
/// the round and the wave, two columns. It is the decorrelation of the query over the domain of the rounds
/// (docs/design-decorrelation.md), with one difference: the working table itself carries the outer value, so
/// nothing is joined that reads it.
/// </summary>
/// <remarks>
/// The query runs for a round only if the round has rows for it, so the domain is the distinct rounds of the
/// working table. It is needed only where a part of the query that does not read the working table has to be
/// given once per round (a branch of a <c>UNION ALL</c>, a side of an outer join, the frontier), and for the row a
/// global aggregate has over no rows.
/// </remarks>
internal sealed class PerRound
{
    /// <summary>The name of the round's column.</summary>
    public const string RoundName = "$round";

    /// <summary>The type of the round's column.</summary>
    public static readonly SqlType RoundType = new SqlBigintType(false);

    /// <summary>The name of the wave's column.</summary>
    public const string WaveName = "$wave";

    /// <summary>The type of the wave's column.</summary>
    public static readonly SqlType WaveType = new SqlHugeintType(false);

    private readonly CteRef _working;
    private readonly LogicalPlan _staged;
    private readonly CteRef? _frontier;
    private readonly LogicalPlan? _stagedFrontier;
    private readonly Schema _key;
    private readonly int _width;
    private readonly DistinctPlan _domain;
    private readonly Dictionary<CteRef, CteRef> _ctes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CteRef, bool> _cteReads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LogicalPlan, bool> _reads = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LogicalPlan, LogicalPlan> _lifted = new(ReferenceEqualityComparer.Instance);

    /// <param name="working">The working table, as the query reads it.</param>
    /// <param name="staged">Its rows of every round, the round (and the wave) in front.</param>
    /// <param name="waves">Whether the wave is behind the round.</param>
    /// <param name="frontier">The rows of the whole round, as the query reads them.</param>
    /// <param name="stagedFrontier">Its rows of every round, the round (and the wave) in front.</param>
    public PerRound(CteRef working, LogicalPlan staged, bool waves, CteRef? frontier = null, LogicalPlan? stagedFrontier = null)
    {
        _working = working;
        _staged = staged;
        _frontier = frontier;
        _stagedFrontier = stagedFrontier;
        _key = Key(waves);
        _width = _key.Count;
        _domain = new DistinctPlan(new ProjectPlan(staged, KeyItems(), _key));
    }

    /// <summary>The columns in front: the round, with <paramref name="waves"/> the wave too.</summary>
    public static Schema Key(bool waves) => new(
    [
        new SchemaColumn(RoundName, RoundType),
        .. waves ? new[] { new SchemaColumn(WaveName, WaveType) } : [],
    ]);

    private Schema Widen(Schema schema) => _key.Concat(schema);

    private IEnumerable<ResolvedColumn> KeyRefs(int at = 0) => _key.Columns.Select((c, i) => new ResolvedColumn(at + i, c.Type));

    private List<ProjectionItem> KeyItems() => [.. _key.Columns.Select((c, i) => new ProjectionItem(new ResolvedColumn(i, c.Type), c.Name))];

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
        CteScanPlan c when ReferenceEquals(c.Cte, _frontier) => Frontier(),
        CteScanPlan c => new CteScanPlan(LiftCte(c.Cte), Widen(c.Schema)),
        FilterPlan f => new FilterPlan(Lift(f.Input), Shift(f.Predicate)),
        ProjectPlan pr => new ProjectPlan(
            Lift(pr.Input),
            [.. KeyItems(), .. pr.Projections.Select(i => i with { Expression = Shift(i.Expression) })],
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
        TopKPlan t => FirstRows(Lift(t.Input), Keys([]), Sort(t.SortKeys), t.Limit, t.Offset),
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

    // The rows of the whole round, for every round (and wave) the query runs for: [r, w, r', w', F].
    private LogicalPlan Frontier()
    {
        var rows = _stagedFrontier!;
        var joined = new JoinPlan(
            _domain, rows, JoinType.Inner, [new JoinEquality(0, 0, RoundType)], null, _key.Concat(rows.Schema));
        return Columns(joined, rows.Schema, [.. KeyRefs(), .. Range(joined.Schema, 2 * _width, rows.Schema.Count - _width)]);
    }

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
            [.. KeyRefs(), .. a.GroupKeys.Select(Shift)],
            [.. a.Aggregates.Select(c => c.MapExpressions(Shift))],
            Widen(a.Schema));

        // A global aggregate has its row over no rows too: for a round whose rows the input filters away.
        if (a.GroupKeys.Count > 0 || InEveryRound(a.Input))
        {
            return grouped;
        }

        var missing = new DifferencePlan(_domain, new ProjectPlan(grouped, KeyItems(), _key));
        var values = Compiler.PlanToCircuit.EmptySetRow(grouped);
        var items = KeyItems();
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
        CteScanPlan c => ReferenceEquals(c.Cte, _working) || ReferenceEquals(c.Cte, _frontier)
            || (Reads(p) && InEveryRound(c.Cte.Plan)),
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
                EquiKeys = [.. j.EquiKeys.Select(e => e with { LeftIndex = e.LeftIndex + _width })],
                Residual = j.Residual is null ? null : Shift(j.Residual),
                Schema = Widen(j.Schema),
            };
        }

        // The mirror: [L, r, R], the round to be moved to the front.
        if (!left && j.JoinType is JoinType.Inner or JoinType.RightOuter && right)
        {
            var joined = j with
            {
                Right = Lift(j.Right),
                EquiKeys = [.. j.EquiKeys.Select(e => e with { RightIndex = e.RightIndex + _width })],
                Residual = j.Residual is null ? null : Moved(j.Residual, i => i < leftCount ? i : i + _width),
                Schema = new Schema([.. j.Schema.Columns.Take(leftCount), .. _key.Columns, .. j.Schema.Columns.Skip(leftCount)]),
            };
            return Columns(
                joined,
                Widen(j.Schema),
                [.. KeyRefs(leftCount), .. Range(joined.Schema, 0, leftCount), .. Range(joined.Schema, leftCount + _width, j.Right.Schema.Count)]);
        }

        // Both sides have a round, each side that does not read it given once per round: [r, L, r', R].
        var padsLeft = j.JoinType is JoinType.RightOuter or JoinType.FullOuter;
        var padsRight = j.JoinType is JoinType.LeftOuter or JoinType.FullOuter;
        var schema = new Schema(
        [
            .. _key.Columns.Select(c => c with { Type = c.Type.WithNullable(padsLeft) }),
            .. j.Schema.Columns.Take(leftCount),
            .. _key.Columns.Select(c => c with { Type = c.Type.WithNullable(padsRight) }),
            .. j.Schema.Columns.Skip(leftCount),
        ]);
        var both = new JoinPlan(
            Lift(j.Left),
            Lift(j.Right),
            j.JoinType,
            [
                .. _key.Columns.Select((c, i) => new JoinEquality(i, i, c.Type)),
                .. j.EquiKeys.Select(e => new JoinEquality(e.LeftIndex + _width, e.RightIndex + _width, e.KeyType)),
            ],
            j.Residual is null ? null : Moved(j.Residual, i => i < leftCount ? i + _width : i + (2 * _width)),
            schema,
            j.AllowNullKeys);
        var round = Enumerable.Range(0, _width).Select(i =>
        {
            ResolvedExpression left = new ResolvedColumn(i, schema[i].Type);
            ResolvedExpression right = new ResolvedColumn(_width + leftCount + i, schema[_width + leftCount + i].Type);
            return j.JoinType switch
            {
                JoinType.RightOuter => right,
                JoinType.FullOuter => new ResolvedCaseWhen(
                    [new ResolvedCaseClause(new ResolvedIsNull(left, Negated: true, new SqlBooleanType(false)), left)],
                    right,
                    _key[i].Type),
                _ => left,
            };
        });
        return Columns(
            both,
            Widen(j.Schema),
            [.. round, .. Range(schema, _width, leftCount), .. Range(schema, (2 * _width) + leftCount, j.Right.Schema.Count)]);
    }

    private SemiJoinPlan SemiJoin(SemiJoinPlan sj)
    {
        var keys = sj.EquiKeys.Select(k => k with { OuterKey = Shift(k.OuterKey) });
        return Reads(sj.Subquery)
            ? new SemiJoinPlan(Lift(sj.Input), Lift(sj.Subquery), [.. SameRound(), .. keys.Select(Behind)], sj.IsAnti)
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
                CorrelationKeys = [.. SameRound(), .. keys.Select(Behind)],
                ScalarColumnIndex = cs.ScalarColumnIndex + _width,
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
            var schema = current.Schema.Concat(new Schema([s.Schema[current.Schema.Count - _width]]));
            current = Reads(subquery)
                ? new CorrelatedScalarSubqueryJoinPlan(current, Lift(subquery), [.. SameRound()], ScalarColumnIndex: _width, schema)
                : new ScalarSubqueryJoinPlan(current, [subquery], schema);
        }

        return current;
    }

    /// <summary>
    /// <c>ORDER BY … LIMIT … OFFSET</c> of the rows of <paramref name="input"/> with the same
    /// <paramref name="partition"/>. An OFFSET counts from the partition's first row: a rank and a filter on it.
    /// </summary>
    internal static LogicalPlan FirstRows(
        LogicalPlan input, IReadOnlyList<ResolvedExpression> partition, IReadOnlyList<SortKey> order, long? limit, long? offset)
    {
        if (offset is not > 0)
        {
            return limit is { } first ? new PartitionedTopKPlan(input, partition, order, RankFunction.RowNumber, first) : input;
        }

        var rankType = new SqlBigintType(false);
        var ranked = new PartitionedRankPlan(
            input, partition, order, RankFunction.RowNumber,
            input.Schema.Concat(new Schema([new SchemaColumn("$rank", rankType)])));
        ResolvedExpression rank = new ResolvedColumn(input.Schema.Count, rankType);
        var boolean = new SqlBooleanType(false);
        ResolvedExpression Literal(long value) => new ResolvedLiteral(LiteralKind.Integer, value, rankType);
        ResolvedExpression keep = new ResolvedBinary(BinaryOperator.Greater, rank, Literal(offset.Value), boolean);
        if (limit is { } count)
        {
            keep = new ResolvedBinary(
                BinaryOperator.And,
                keep,
                new ResolvedBinary(BinaryOperator.LessEqual, rank, Literal(checked(offset.Value + count)), boolean),
                boolean);
        }

        return Columns(new FilterPlan(ranked, keep), input.Schema, [.. Range(ranked.Schema, 0, input.Schema.Count)]);
    }

    /// <summary>Whether <paramref name="p"/> reads the working table or the frontier.</summary>
    public bool Reads(LogicalPlan p)
    {
        if (!_reads.TryGetValue(p, out var reads))
        {
            reads = p is CteScanPlan c
                ? ReferenceEquals(c.Cte, _working) || ReferenceEquals(c.Cte, _frontier) || CteReads(c.Cte)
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

    private ResolvedExpression Shift(ResolvedExpression e) => ExpressionRewriter.ShiftColumnIndices(e, _width);

    private SortKey Shift(SortKey key) => key with { Expression = Shift(key.Expression) };

    private List<ResolvedExpression> Keys(IReadOnlyList<ResolvedExpression> keys) => [.. KeyRefs(), .. keys.Select(Shift)];

    private List<SortKey> Sort(IReadOnlyList<SortKey> keys) => [.. keys.Select(Shift)];

    private static ResolvedExpression Moved(ResolvedExpression e, Func<int, int> to) => ExpressionRewriter.Rewrite(
        e,
        c => new ResolvedColumn(to(c.Index), c.Type),
        _ => throw new InvalidOperationException("internal: a correlation left in a trampoline's branch"));

    private IEnumerable<SemiJoinEqui> SameRound() => KeyRefs().Select((c, i) => new SemiJoinEqui(c, i, c.Type));

    private SemiJoinEqui Behind(SemiJoinEqui key) => key with { InnerColumnIndex = key.InnerColumnIndex + _width };

    private static IEnumerable<ResolvedExpression> Range(Schema schema, int from, int count) =>
        Enumerable.Range(from, count).Select(i => (ResolvedExpression)new ResolvedColumn(i, schema[i].Type));

    private static ProjectPlan Columns(LogicalPlan input, Schema schema, IReadOnlyList<ResolvedExpression> columns) => new(
        input,
        [.. columns.Select((c, i) => new ProjectionItem(c, schema[i].Name, schema[i].Qualifier))],
        schema);
}
