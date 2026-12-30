// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Linear;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Plan;

namespace DbspNet.Sql.Compiler;

public static partial class PlanToCircuit
{
    /// <summary>
    /// An <see cref="AsofJoinPlan"/> (docs/design-asof-join.md) as an <see cref="AsofJoinOp{TKey,TLeft,TRight,TOut}"/>:
    /// <code>
    ///   unmatchable = left rows with a NULL time, a NULL in a key that is not null-safe, or a gate not TRUE
    ///   result      = AsofJoin(left − unmatchable, right − unmatchable) ∪ NULLPAD(unmatchable)   (the pad: LEFT only)
    /// </code>
    /// Both sides are indexed by the keys; in parallel each is exchanged by them, or gathered onto worker 0 when the
    /// join has none. The padded rows bypass the operator, without state, where they are.
    /// </summary>
    private static Stream<ZSet<StructuralRow, Z64>> CompileAsofJoin(
        CircuitBuilder builder,
        AsofJoinPlan plan,
        CompileContext ctx)
    {
        var left = CompilePlan(builder, plan.Left, ctx);
        var right = CompilePlan(builder, plan.Right, ctx);
        var codec = ctx.Codec;
        var schema = plan.Schema;
        var leftCount = plan.Left.Schema.Count;
        var rightCount = plan.Right.Schema.Count;
        var leftIndices = plan.Keys.Select(k => k.LeftIndex).ToArray();
        var rightIndices = plan.Keys.Select(k => k.RightIndex).ToArray();
        var nullSafe = plan.Keys.Select(k => k.NullSafe).ToArray();
        var leftKeySchema = plan.Left.Schema.SubsetByIndex(leftIndices);
        var rightKeySchema = plan.Right.Schema.SubsetByIndex(rightIndices);
        var leftTime = plan.LeftTime;
        var rightTime = plan.RightTime;
        var isLeft = plan.JoinType == DbspNet.Sql.Parser.Ast.JoinType.LeftOuter;

        Func<IReadOnlyList<object?>, bool>? gate = plan.LeftGate is null ? null : ExpressionCompiler.CompilePredicate(plan.LeftGate);
        bool Matchable(StructuralRow row) =>
            row[leftTime] is not null && HasNoNullKey(row, leftIndices, nullSafe) && (gate is null || gate(row));

        Stream<ZSet<StructuralRow, Z64>>? padded = null;
        if (isLeft)
        {
            padded = builder.MapFilterRows<StructuralRow, StructuralRow, Z64>(
                left,
                row => Matchable(row) ? (false, null!) : (true, NullPadRight(codec, schema, row, leftCount, rightCount)));
        }

        var matchable = builder.Filter(left, Matchable);
        var usable = builder.Filter(right, row => row[rightTime] is not null && HasNoNullKey(row, rightIndices, nullSafe));

        // Equal keys have one type on both sides (the resolver hoists them), so they hash alike and co-locate.
        var keyed = leftIndices.Length > 0;
        Func<StructuralRow, int> leftPart = keyed ? StablePartitionHash.Key(leftIndices, leftKeySchema) : static _ => 0;
        Func<StructuralRow, int> rightPart = keyed ? StablePartitionHash.Key(rightIndices, rightKeySchema) : static _ => 0;
        var leftIndexed = builder.ExchangeIndex(
            ExchangeFormats.Attach(builder, matchable, plan.Left.Schema), leftPart, KeyOf(codec, leftKeySchema, leftIndices));
        var rightIndexed = builder.ExchangeIndex(
            ExchangeFormats.Attach(builder, usable, plan.Right.Schema), rightPart, KeyOf(codec, rightKeySchema, rightIndices));

        Func<StructuralRow, StructuralRow, StructuralRow, bool>? residual = null;
        if (plan.Residual is { } residualExpression)
        {
            var predicate = ExpressionCompiler.CompilePredicate(residualExpression);
            residual = (_, l, r) => predicate(new PairRowView(l, r));
        }

        var leftCodec = ctx.SnapshotCodecs?.CreateIndexedZSetTraceCodec(leftKeySchema, plan.Left.Schema);
        var rightCodec = ctx.SnapshotCodecs?.CreateIndexedZSetTraceCodec(rightKeySchema, plan.Right.Schema);
        var leftPlace = ctx.Workers <= 1 ? null : keyed ? ReshardPlacement.WholeRow(leftKeySchema) : ReshardPlacement.OnWorker0;
        var rightPlace = ctx.Workers <= 1 ? null : keyed ? ReshardPlacement.WholeRow(rightKeySchema) : ReshardPlacement.OnWorker0;
        var joined = Recorded(
            builder,
            ctx,
            () => builder.AsofJoin<StructuralRow, StructuralRow, StructuralRow, StructuralRow>(
                leftIndexed,
                rightIndexed,
                plan.Comparison,
                row => row[leftTime],
                row => row[rightTime],
                StructuralRowComparer.Instance,
                StructuralRowComparer.Instance,
                (_, l, r) => MergeRows(codec, schema, l, r, leftCount, rightCount),
                isLeft ? (_, l) => NullPadRight(codec, schema, l, leftCount, rightCount) : null,
                residual,
                timeOrder: null,
                leftCodec,
                rightCodec),
            IZ("left.arrows", leftPlace, leftCodec),
            IZ("right.arrows", rightPlace, rightCodec));

        AttachDeltaFormat(joined, schema);
        if (padded is null)
        {
            // INNER: every output row sits where its left key hashed (or on worker 0 without a key).
            if (ctx.Workers > 1)
            {
                ctx.SetPartition(joined, keyed
                    ? new PartitionInfo(ShardDisjoint: false, PartitionKey: leftIndices, KeySchema: leftKeySchema)
                    : new PartitionInfo(ShardDisjoint: true, PartitionKey: Array.Empty<int>(), Gathered: true));
            }

            return joined;
        }

        var result = builder.Union(joined, padded);
        AttachDeltaFormat(result, schema);
        return result;
    }
}
