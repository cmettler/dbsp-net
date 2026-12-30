// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Linear;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// The errors of a trampoline with rounds (<see cref="HeldErrors"/>). They are held where a filter or a projection takes a row; a
/// join holds those of its residual itself, or the filter behind it does (<see cref="FilterPairs"/>). Any other node that evaluates an expression of its input's rows has a filter
/// before it that evaluates the expression first, so that no row comes to it that raises.
/// </summary>
public static partial class PlanToCircuit
{
    private static bool IsHeld(CircuitBuilder builder, IEnumerable<LinearStage> stages) => builder.Held is not null && stages.Any(MayRaise);

    private static bool MayRaise(LinearStage stage) =>
        stage.MayRaise || (stage.Dispatch is { } dispatch && dispatch.Arms.Exists(a => a.Stages.Any(MayRaise)));

    /// <summary><see cref="RunStages(LinearStage[], StructuralRow, IRowCodec{StructuralRow})"/> for the rows of
    /// <paramref name="input"/>, whose errors are held where <paramref name="builder"/>'s circuit does that.</summary>
    private static Func<StructuralRow, StructuralRow?> StepOf(
        CircuitBuilder builder, Stream<ZSet<StructuralRow, Z64>> input, LinearStage[] stages, IRowCodec<StructuralRow> codec)
    {
        Func<StructuralRow, StructuralRow?> step = row => RunStages(stages, row, codec);
        return IsHeld(builder, stages) ? builder.Held!.Hold(input, step, IsOfTheData) : step;
    }

    /// <summary>The pairs of <paramref name="joined"/> that <paramref name="residual"/> takes, behind a join that does not ask it
    /// itself. Its errors are held where <paramref name="builder"/>'s circuit does that.</summary>
    private static Stream<ZSet<StructuralRow, Z64>> FilterPairs(
        CircuitBuilder builder, Stream<ZSet<StructuralRow, Z64>> joined, Func<StructuralRow, bool> residual)
    {
        if (builder.Held is null)
        {
            return builder.Filter(joined, residual);
        }

        var taken = builder.Held.Hold(joined, pair => residual(pair) ? pair : null, IsOfTheData);
        return builder.Filter(joined, pair => taken(pair) is not null);
    }

    private static bool IsOfTheData(Exception error) => DeferredResidualErrors<Z64>.IsDataError(error) || error is InputContractException;

    /// <summary><paramref name="plan"/> with a filter before it that evaluates what it evaluates of a row and may raise.</summary>
    private static LogicalPlan EvaluatedBefore(LogicalPlan plan)
    {
        return plan switch
        {
            AggregatePlan a => a with { Input = Evaluating(a.Input, a.GroupKeys.Concat(a.Aggregates.SelectMany(c => c.Expressions()))) },
            SemiJoinPlan s => s with { Input = Evaluating(s.Input, s.EquiKeys.Select(k => k.OuterKey)) },
            CorrelatedScalarSubqueryJoinPlan s => s with { Input = Evaluating(s.Input, s.CorrelationKeys.Select(k => k.OuterKey)) },
            AsofJoinPlan { LeftGate: { } gate } a => a with { Left = Evaluating(a.Left, [gate]) },
            UnnestPlan u => u with { Input = Evaluating(u.Input, [u.List]) },
            TemporalFilterPlan t => t with { Input = Evaluating(t.Input, [t.TimeKey]) },
            TopKPlan t => t with { Input = Evaluating(t.Input, KeysOf(t.SortKeys)) },
            PartitionedTopKPlan t => t with { Input = Evaluating(t.Input, t.PartitionKeys.Concat(KeysOf(t.SortKeys))) },
            PartitionedRankPlan r => r with { Input = Evaluating(r.Input, r.PartitionKeys.Concat(KeysOf(r.SortKeys))) },
            WindowAggregatePlan w => w with
            {
                Input = Evaluating(
                    w.Input, [.. w.PartitionKeys, .. w.OrderKey is { } o ? KeysOf([o]) : [], .. w.Aggregates.SelectMany(c => c.Expressions())]),
            },
            WindowOffsetPlan w => w with
            {
                Input = Evaluating(w.Input, [.. w.PartitionKeys, .. KeysOf(w.OrderKeys), .. w.Functions.Select(f => f.Value)]),
            },
            _ => plan,
        };

        static IEnumerable<ResolvedExpression> KeysOf(IEnumerable<SortKey> keys) => keys.Select(k => k.Expression);
    }

    // The rows for which each expression has a value or is NULL: all that do not raise.
    private static LogicalPlan Evaluating(LogicalPlan input, IEnumerable<ResolvedExpression> expressions)
    {
        var boolean = new SqlBooleanType(false);
        var yes = new ResolvedLiteral(LiteralKind.Boolean, true, boolean);
        ResolvedExpression? all = null;
        foreach (var e in expressions)
        {
            if (!ScalarPredicatePushdown.CannotRaise(e))
            {
                var one = new ResolvedBinary(BinaryOperator.Or, new ResolvedIsNull(e, false, boolean), yes, boolean);
                all = all is null ? one : new ResolvedBinary(BinaryOperator.And, all, one, boolean);
            }
        }

        return all is null ? input : new FilterPlan(input, all);
    }
}
