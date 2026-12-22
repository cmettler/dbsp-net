// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Linq.Expressions;
using System.Reflection;
using DbspNet.Core.Algebra;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using AstJoinType = DbspNet.Sql.Parser.Ast.JoinType;

namespace DbspNet.Sql.Compiler;

public static partial class TypedPlanCompiler
{
    /// <summary>
    /// An <see cref="AsofJoinPlan"/> (docs/design-asof-join.md) on emitted rows: the row-opaque
    /// <see cref="AsofJoinOp{TKey,TLeft,TRight,TOut}"/> with each side indexed by its key struct (exchanged by it in
    /// parallel; one key, the empty one, gathers both sides onto one worker), the times read boxed, ties broken by the
    /// emitted rows' own order (the order <c>StructuralRowComparer</c> gives the structural path), and the residual
    /// evaluated on the combined row. Falls back to structural (null) where the structural compile would route left rows
    /// around the operator: a nullable key column (its NULL-key bypass) or a gate (a LEFT join's conjunct of the left side
    /// alone).
    /// </summary>
    private static TypedNode? CompileAsofJoin(AsofJoinPlan plan, CompileContext ctx)
    {
        if (plan.LeftGate is not null)
        {
            return null;
        }

        var left = TryCompileIndexInput(plan.Left, ctx);
        if (left is null)
        {
            return null;
        }

        var right = TryCompileIndexInput(plan.Right, ctx);
        if (right is null)
        {
            return null;
        }

        var leftIndices = plan.Keys.Select(k => k.LeftIndex).ToArray();
        var rightIndices = plan.Keys.Select(k => k.RightIndex).ToArray();
        for (var i = 0; i < leftIndices.Length; i++)
        {
            if (left.Schema[leftIndices[i]].Type.Nullable || right.Schema[rightIndices[i]].Type.Nullable)
            {
                return null;
            }
        }

        var keyed = leftIndices.Length > 0;
        var keySchema = keyed ? left.Schema.SubsetByIndex(leftIndices) : Schema.Empty;
        var keyRowType = TypedRowEmitter.EmitRowType(keySchema);
        var outputRowType = TypedRowEmitter.EmitRowType(plan.Schema);
        if (keyRowType is null || outputRowType is null)
        {
            return null;
        }

        var leftKey = BuildKeyExtractorDelegate(left.RowType, keyRowType, keySchema, leftIndices);
        var rightKey = BuildKeyExtractorDelegate(right.RowType, keyRowType, keySchema, rightIndices);
        var leftTime = BuildBoxedExtractor(new ResolvedColumn(plan.LeftTime, left.Schema[plan.LeftTime].Type), left.RowType);
        var rightTime = BuildBoxedExtractor(new ResolvedColumn(plan.RightTime, right.Schema[plan.RightTime].Type), right.RowType);
        if (leftKey is null || rightKey is null || leftTime is null || rightTime is null)
        {
            return null;
        }

        var leftCount = left.Schema.Count;
        var combine = BuildJoinCombineDelegate(
            keyRowType, left.RowType, right.RowType, outputRowType, plan.Schema, leftCount, right.Schema.Count);
        Delegate? pad = null;
        if (plan.JoinType == AstJoinType.LeftOuter)
        {
            pad = BuildNullPadCombineDelegate(
                keyRowType, left.RowType, outputRowType, plan.Schema, preservedSideOffset: 0, preservedSideCount: leftCount);
            if (pad is null)
            {
                return null;
            }
        }

        Delegate? residual = null;
        if (plan.Residual is { } residualExpression)
        {
            // The residual reads the sides side by side, which is the output row's layout.
            var predicate = BuildTypedPredicateDelegate(residualExpression, outputRowType);
            if (predicate is null)
            {
                return null;
            }

            var k = Expression.Parameter(keyRowType, "k");
            var l = Expression.Parameter(left.RowType, "l");
            var r = Expression.Parameter(right.RowType, "r");
            var combined = Expression.Invoke(Expression.Constant(combine), k, l, r);
            residual = Expression.Lambda(
                typeof(Func<,,,>).MakeGenericType(keyRowType, left.RowType, right.RowType, typeof(bool)),
                Expression.Invoke(Expression.Constant(predicate), combined),
                k,
                l,
                r).Compile();
        }

        var leftIndexed = IndexByKey(
            ctx.Builder, left, keyRowType, BuildKeyHashPartition(left.RowType, keyRowType, leftKey), leftKey);
        var rightIndexed = IndexByKey(
            ctx.Builder, right, keyRowType, BuildKeyHashPartition(right.RowType, keyRowType, rightKey), rightKey);
        var leftCodec = BuildAdaptedIndexedCodec(ctx.SnapshotCodecs, keySchema, left.Schema, keyRowType, left.RowType);
        var rightCodec = BuildAdaptedIndexedCodec(ctx.SnapshotCodecs, keySchema, right.Schema, keyRowType, right.RowType);

        var closed = typeof(StatefulOperators)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(StatefulOperators.AsofJoin) && m.IsGenericMethodDefinition)
            .MakeGenericMethod(keyRowType, left.RowType, right.RowType, outputRowType);

        // Reflection ignores optional-parameter defaults: every parameter is supplied. The time order is SQL's (null).
        var joined = closed.Invoke(null, new object?[]
        {
            ctx.Builder, leftIndexed, rightIndexed, plan.Comparison, leftTime, rightTime,
            DefaultComparer(left.RowType), DefaultComparer(right.RowType), combine, pad, residual, null,
            leftCodec, rightCodec,
        })!;

        // Every output row sits where its left key hashed: partitioned by the left key, carried at its own indices.
        return new TypedNode(outputRowType, plan.Schema, joined, PartitionKey: ctx.Workers > 1 && keyed ? leftIndices : null);
    }

    private static object DefaultComparer(Type rowType) =>
        typeof(Comparer<>).MakeGenericType(rowType).GetProperty(nameof(Comparer<int>.Default))!.GetValue(null)!;
}
