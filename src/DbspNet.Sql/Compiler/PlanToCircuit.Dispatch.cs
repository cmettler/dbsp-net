// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Linear;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Plan;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// Dispatch in a trampoline (docs/design-trampoline.md, One lookup for all branches): <c>π₁σ_{c=1}X ∪ π₂σ_{c=2}X</c> takes one pass
/// over <c>X</c>, in which the number in <c>c</c> says what becomes of a row. So it is where the parts are summed, which is a
/// step of a linear chain like a filter or a projection, and where each goes its own way (<see cref="DispatchOp{TIn, TOut}"/>).
/// </summary>
public static partial class PlanToCircuit
{
    /// <summary>What a row becomes by the number in a column; none if there is none for it.</summary>
    private sealed class Dispatch
    {
        private readonly Dictionary<long, int> _at = [];

        public Dispatch(int column, List<(long Number, LinearStage[] Stages)> arms)
        {
            Column = column;
            Arms = arms;
            for (var i = 0; i < arms.Count; i++)
            {
                _at.Add(arms[i].Number, i);
            }
        }

        public int Column { get; }

        public List<(long Number, LinearStage[] Stages)> Arms { get; }

        public LinearStage[]? Of(object? cell) =>
            RowLabel.NumberOf(cell) is { } number && _at.TryGetValue(number, out var at) ? Arms[at].Stages : null;
    }

    /// <summary>A plan as steps over another, each of a row for itself.</summary>
    /// <param name="Input">The other plan.</param>
    /// <param name="Stages">The steps, the first one first.</param>
    /// <param name="First">The filter that is the first step, if that is one.</param>
    /// <param name="Readers">How many plans that read <paramref name="Input"/> these steps stand for: more than one if the first
    /// is a <see cref="Dispatch"/>.</param>
    private readonly record struct LinearChain(LogicalPlan Input, List<LinearStage> Stages, FilterPlan? First, int Readers)
    {
        /// <summary>The columns by a number in which the chain takes its rows, with that number, or numbers, and what it does then.</summary>
        public IEnumerable<(int Column, Func<List<(long Number, LinearStage[] Stages)>> Arms)> Numbers()
        {
            var stages = Stages;
            if (stages.Count > 0 && stages[0].Dispatch is { } dispatch)
            {
                yield return (dispatch.Column, () => dispatch.Arms.ConvertAll(a => (a.Number, (LinearStage[])[.. a.Stages, .. stages.Skip(1)])));
            }
            else if (First is not null)
            {
                foreach (var (column, number, also) in RowLabel.Of(First))
                {
                    yield return (column, () => [(number, [.. also is null ? [] : new[] { FilterStage(also) }, .. stages.Skip(1)])]);
                }
            }
        }
    }

    private static LinearStage FilterStage(ResolvedExpression predicate) =>
        new(LinearStageKind.Filter, ExpressionCompiler.CompilePredicate(predicate), null, null)
        {
            MayRaise = !ScalarPredicatePushdown.CannotRaise(predicate),
        };

    /// <summary>
    /// Who reads each node under <paramref name="root"/>, as <see cref="SharedPlanNodes"/> walks it: null for what reads the body of
    /// a CTE.
    /// </summary>
    private static Dictionary<LogicalPlan, List<LogicalPlan?>> ReadersOf(LogicalPlan root)
    {
        var readers = new Dictionary<LogicalPlan, List<LogicalPlan?>>(ReferenceEqualityComparer.Instance);
        var ctes = new HashSet<CteRef>();
        Walk(root, null);
        return readers;

        void Walk(LogicalPlan plan, LogicalPlan? reader)
        {
            if (readers.TryGetValue(plan, out var known))
            {
                known.Add(reader);
                return;
            }

            readers[plan] = [reader];
            if (plan is CteScanPlan c)
            {
                if (ctes.Add(c.Cte))
                {
                    Walk(OptimizedBody(c.Cte), null);
                }

                return;
            }

            if (plan is RecursivePlan r)
            {
                ctes.UnionWith(r.Loop.Relations.Select(relation => relation.Ref));
            }

            ForEachChild(plan, child => Walk(child, plan));
        }
    }

    private static bool IsReadBySeveral(LogicalPlan plan, CompileContext ctx) =>
        ctx.Readers is { } readers && readers.TryGetValue(plan, out var by) && by.Count > 1;

    /// <summary>
    /// Whether <paramref name="plan"/> is computed once for several who read it, which is so in a trampoline also if it is only a step
    /// over another. Not if there are only such steps down to a lookup in one without rounds: what is found is compared for each
    /// reader, with what became of the row before, and that has to be behind all that the reader does with it
    /// (<see cref="CompiledLookup"/>). A change that another reader sees would else take this one's rows round.
    /// </summary>
    private static bool IsComputedForSeveral(LogicalPlan plan, CompileContext ctx) =>
        IsReadBySeveral(plan, ctx) && !(ctx.Phase is not null && IsMadeOfWhatIsFound(plan));

    private static bool IsMadeOfWhatIsFound(LogicalPlan plan) => plan switch
    {
        FilterPlan f => Lookup.Of(f.Input) is not null || IsMadeOfWhatIsFound(f.Input),
        ProjectPlan p => Lookup.Of(p.Input) is not null || IsMadeOfWhatIsFound(p.Input),
        _ => false,
    };

    /// <summary>
    /// A union as chains whose results it is the sum of: branches that read the same plan and differ by the number they ask for in a
    /// column of it are one.
    /// </summary>
    private static List<LinearChain> ChainsOf(UnionAllPlan union, CompileContext ctx)
    {
        if (ctx.Unions.TryGetValue(union, out var chains))
        {
            return chains;
        }

        chains = [];
        var alike = new List<List<LinearChain>>();
        foreach (var branch in union.Branches)
        {
            var chain = IsComputedForSeveral(branch, ctx) ? new LinearChain(branch, [], null, 1) : CollectLinearStages(branch, ctx);
            if (alike.Find(a => IsSameInput(a[0].Input, chain.Input)) is { } same)
            {
                same.Add(chain);
            }
            else
            {
                alike.Add([chain]);
            }
        }

        foreach (var left in alike)
        {
            while (Together(left) is { } together)
            {
                chains.Add(together);
            }

            chains.AddRange(left);
        }

        return ctx.Unions[union] = chains;

        // As many as one column tells apart, which are then no longer left.
        LinearChain? Together(List<LinearChain> left)
        {
            if (left.Count < 2)
            {
                return null;
            }

            var numbers = left.ConvertAll(chain => chain.Stages is [{ Dispatch: not null }, ..] ? [] : chain.Numbers().ToList());
            var byColumn = numbers.SelectMany((of, i) => of.Select(n => (n.Column, Chain: i, n.Arms))).GroupBy(n => n.Column)
                .Select(g => (Column: g.Key, Arms: g.Select(n => (n.Chain, Arm: n.Arms()[0])).DistinctBy(a => a.Arm.Number).DistinctBy(a => a.Chain).ToList()))
                .OrderByDescending(g => g.Arms.Count).FirstOrDefault();
            if (byColumn.Arms is not { Count: > 1 } arms)
            {
                return null;
            }

            var together = new LinearChain(
                left[0].Input,
                [new LinearStage(LinearStageKind.Dispatch, null, null, union.Schema) { Dispatch = new Dispatch(byColumn.Column, arms.ConvertAll(a => a.Arm)) }],
                null,
                arms.Count);
            var taken = arms.Select(a => a.Chain).ToHashSet();
            var others = left.Where((_, i) => !taken.Contains(i)).ToList();
            left.Clear();
            left.AddRange(others);
            return together;
        }
    }

    private static bool IsSameInput(LogicalPlan a, LogicalPlan b) => ReferenceEquals(a, b) || (a, b) switch
    {
        (ScanPlan x, ScanPlan y) => x.TableName == y.TableName,
        (CteScanPlan x, CteScanPlan y) => ReferenceEquals(x.Cte, y.Cte),
        _ => false,
    };

    /// <summary>
    /// What a chain makes of a plan that it does not read alone, if that is made for all who read it: of a lookup in a trampoline
    /// without rounds, whoever they are, for it compares what each of them makes of a row (<see cref="CompileLookup"/>); of any
    /// other, for those who take their rows by a number in the same column. Null if the chain is to read it whole.
    /// </summary>
    private static Stream<ZSet<StructuralRow, Z64>>? ReadWithOthers(
        CircuitBuilder builder, LinearChain chain, Schema schema, CompileContext ctx)
    {
        if (ctx.Phase is not null && LookupOf(builder, chain.Input, ctx) is { } lookup)
        {
            return lookup.Read(chain, schema, ctx);
        }

        if (ctx.Readers is not { } readers || chain.Input is ScanPlan or CteScanPlan || !readers.TryGetValue(chain.Input, out var all) || all.Count <= chain.Readers)
        {
            return null;
        }

        if (!ctx.Dispatches.TryGetValue(chain.Input, out var dispatches))
        {
            ctx.Dispatches[chain.Input] = dispatches = new DispatchedPlan();
            foreach (var column in all.OfType<FilterPlan>().SelectMany(f => RowLabel.Of(f).Select(n => n.Column).Distinct()))
            {
                dispatches.Readers[column] = dispatches.Readers.GetValueOrDefault(column) + 1;
            }
        }

        var by = chain.Numbers().OrderByDescending(n => dispatches.Readers.GetValueOrDefault(n.Column)).FirstOrDefault();
        if (by.Arms is null || dispatches.Readers.GetValueOrDefault(by.Column) <= chain.Readers)
        {
            return null;
        }

        var input = CompilePlan(builder, chain.Input, ctx);
        if (!dispatches.ByColumn.TryGetValue(by.Column, out var dispatch))
        {
            var column = by.Column;
            dispatches.ByColumn[column] = dispatch = new DispatchOp<StructuralRow, StructuralRow>(input, row => RowLabel.NumberOf(row[column]));
            builder.AddRawOperator(dispatch);
        }

        var codec = ctx.Codec;
        var arms = by.Arms();
        var output = dispatch.Read(arms.Select(a => (a.Number, StepOf(builder, input, a.Stages, codec))));
        AttachDeltaFormat(output, schema);
        if (ctx.Workers > 1)
        {
            var before = ctx.GetPartition(input);
            var after = arms.ConvertAll(a => Through(before, a.Stages));
            ctx.SetPartition(output, after.TrueForAll(p => IsSamePartition(p, after[0])) ? after[0] : default);
            MarkSettled(ctx, output, before.IsSettled);
        }

        return output;
    }

    /// <summary>What is made of a plan for several who read it, by the column they take their rows by.</summary>
    private sealed class DispatchedPlan
    {
        /// <summary>How many there are.</summary>
        public Dictionary<int, int> Readers { get; } = [];

        public Dictionary<int, DispatchOp<StructuralRow, StructuralRow>> ByColumn { get; } = [];
    }

    /// <summary>What <paramref name="partition"/> says of the rows behind <paramref name="stages"/>, which leave each on its worker: the
    /// same, as long as its columns are there as they were.</summary>
    private static PartitionInfo Through(PartitionInfo partition, LinearStage[] stages)
    {
        var key = partition.PartitionKey;
        foreach (var stage in stages)
        {
            if (stage.Kind == LinearStageKind.Dispatch)
            {
                return default;
            }

            if (key is not null && stage.Kind == LinearStageKind.Map)
            {
                key = [.. key.Select(c => Array.IndexOf(stage.Columns!, c))];
                key = key.Contains(-1) ? null : key;
            }
        }

        return key is null ? default : partition with { ShardDisjoint = false, PartitionKey = key };
    }

    private static bool IsSamePartition(PartitionInfo a, PartitionInfo b) =>
        a.PartitionKey is null ? b.PartitionKey is null : b.PartitionKey is not null && a.PartitionKey.SequenceEqual(b.PartitionKey);
}
