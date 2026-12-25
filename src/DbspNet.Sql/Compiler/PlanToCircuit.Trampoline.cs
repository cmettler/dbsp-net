// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Linear;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// Trampolines (docs/design-trampoline.md). The loop's bodies become a closed program, which compiles like any
/// other into the trampoline's inner circuit: its tables are the rows in flight and the imports, the largest
/// subplans that do not read them, which compile in front of the loop.
/// </summary>
public static partial class PlanToCircuit
{
    private static Stream<ZSet<StructuralRow, Z64>>?[] CompileTrampoline(CircuitBuilder builder, RecursiveLoop loop, CompileContext ctx)
    {
        var trampoline = loop.Trampoline!;
        var program = new TrampolineProgram(loop, ctx.Options);
        var options = new TrampolineOptions
        {
            Name = loop.Relations[^1].Ref.Name,
            MaxRounds = trampoline.MaxRounds ?? ctx.Options.ResolvedRecursionLimit,
            TickRows = ctx.Options.TrampolineTickRows,
            Together = ctx.Options.TrampolineTogether,
        };

        if (ctx.Options.TrampolineRuns is { } runs && TrampolineRun.Of(program) is { } run)
        {
            return CompileRun(builder, run, options, runs, ctx);
        }

        var bodies = program.Optimized();
        if (ctx.SnapshotCodecs is not null)
        {
            options = options with { Program = PlanDigest.Of([.. bodies, .. program.Imports.SelectMany(i => new object[] { i.Plan, i.Polarity })]) };
        }

        var imports = program.Imports.Select(i => Settle(builder, CompilePlan(builder, i.Plan, ctx), i.Plan.Schema, ctx)).ToList();
        var inner = ctx.Reshard is null ? null : new ReshardRecorder { Active = ctx.Reshard.Active };
        var mark = ReshardRecorder.Mark(builder);
        var results = builder.Trampoline(
            scope =>
            {
                var streams = new Dictionary<string, Stream<ZSet<StructuralRow, Z64>>>(StringComparer.Ordinal);
                var schemas = new Dictionary<string, Schema>(StringComparer.Ordinal);
                for (var i = 0; i < imports.Count; i++)
                {
                    var import = program.Imports[i];
                    streams[import.Name] = scope.Import(imports[i], import.Polarity);
                    schemas[import.Name] = import.Plan.Schema;
                }

                var flight = loop.Relations[0].Body.Schema;
                var rows = scope.Variable<StructuralRow>(trampoline.RoundColumn is { } round ? row => (long)row[round]! : null);
                AttachDeltaFormat(rows.Stream, flight);
                streams[TrampolineProgram.InFlight] = rows.Stream;
                schemas[TrampolineProgram.InFlight] = flight;

                var whole = new UnionAllPlan(bodies, Schema.Empty); // for what is counted over the program
                var context = new CompileContext(
                    streams,
                    schemas,
                    ctx.Codec,
                    ctx.SnapshotCodecs,
                    ctx.Options,
                    MonotonicityAnalyzer.Analyze(whole),
                    ImmutableDictionary<LatenessSource, IFrontier>.Empty,
                    ctx.Options.ShareArrangements && ctx.Workers == 1 ? CollectShareableArrangements(whole) : ImmutableHashSet<ArrangementKey>.Empty,
                    ctx.Workers)
                {
                    SingleUseCtes = SingleUseCtes(whole, eachNodeOnce: program.SharesLookups),
                    SharedPlans = SharedPlanNodes(whole),
                    Readers = program.SharesLookups ? ReadersOf(whole) : null,
                    Reshard = inner,
                    InTrampoline = true,
                    Phase = program.Staged ? null : scope.Phase,
                };

                // A row enters where it is outside, and leaves where the branch gave it.
                for (var i = 0; i < imports.Count; i++)
                {
                    context.SetPartition(streams[program.Imports[i].Name], ctx.GetPartition(imports[i]));
                }

                // As settled as what is written to them below.
                MarkSettled(context, rows.Stream);
                rows.Define(Settle(scope.Inner, CompilePlan(scope.Inner, bodies[0], context), flight, context));
                var exports = new Stream<ZSet<StructuralRow, Z64>>?[bodies.Count];
                for (var i = 1; i < bodies.Count; i++)
                {
                    var result = CompilePlan(scope.Inner, bodies[i], context);
                    var export = scope.Export(result);
                    ctx.SetPartition(export, context.GetPartition(result));
                    exports[i] = export;
                }

                return exports;
            },
            options);
        ctx.Reshard?.RecordInner(builder, mark, inner!, TrampolineOp.FilePrefix);
        return results;
    }

    /// <summary>
    /// <paramref name="rows"/>, settled (<see cref="PartitionInfo.IsSettled"/>): exchanged by the whole row where
    /// the operators before do not say that they are. A row on one worker and what takes it back on another are no row
    /// anywhere else in a circuit; sent round a trampoline, each goes round on its own, for ever if the way is a circle
    /// (docs/design-trampoline.md, Scaling out).
    /// </summary>
    private static Stream<ZSet<StructuralRow, Z64>> Settle(
        CircuitBuilder builder, Stream<ZSet<StructuralRow, Z64>> rows, Schema schema, CompileContext ctx)
    {
        if (ctx.Workers <= 1 || ctx.GetPartition(rows).IsSettled)
        {
            return rows;
        }

        var settled = builder.Exchange(rows, WholeRowPartition(schema));
        AttachDeltaFormat(settled, schema);
        ctx.SetPartition(settled, new PartitionInfo(ShardDisjoint: true, PartitionKey: null));
        ctx.WholeRowStreams[settled] = schema;
        return settled;
    }

    /// <summary>Notes that <paramref name="rows"/> are settled, unless <paramref name="settled"/> is false.</summary>
    private static Stream<ZSet<StructuralRow, Z64>> MarkSettled(
        CompileContext ctx, Stream<ZSet<StructuralRow, Z64>> rows, bool settled = true)
    {
        if (ctx.Workers > 1 && settled && ctx.GetPartition(rows) is { IsSettled: false } claim)
        {
            ctx.SetPartition(rows, claim with { Settled = true });
        }

        return rows;
    }

    /// <summary>
    /// Where a broadcast join keeps its left rows, which are not exchanged: where <paramref name="left"/> puts them,
    /// if a row says where that is. A join's result claims its left side's partition, so a re-shard has to restore it.
    /// Else anywhere: the join sums to the same, and its result claims nothing.
    /// </summary>
    private static ReshardPlacement KeptWhereItCame(CompileContext ctx, Stream<ZSet<StructuralRow, Z64>> left) =>
        PlacementOf(ctx.GetPartition(left), ctx.WholeRowStreams.GetValueOrDefault(left)) switch
        {
            ReshardPlacement.Hash hash => new ReshardPlacement.HashOfValue(hash.Of),
            { } place => place,
            null => ReshardPlacement.Anywhere,
        };

    /// <summary>What a broadcast join's result claims, its left rows being kept at <paramref name="place"/>.</summary>
    private static PartitionInfo LeftWhereItCame(PartitionInfo left, ReshardPlacement place) =>
        left with { ShardDisjoint = false, Settled = place is not ReshardPlacement.Linear };

    private static Stream<ZSet<StructuralRow, Z64>>?[] CompileRun(
        CircuitBuilder builder, TrampolineRun run, TrampolineOptions options, TrampolineRunOptions runs, CompileContext ctx)
    {
        var parts = run.Results.SelectMany(r => r).ToList();
        var ended = new Stream<ZSet<StructuralRow, Z64>>[parts.Count];
        for (var i = 0; i < ended.Length; i++)
        {
            ended[i] = new Stream<ZSet<StructuralRow, Z64>>(ZSet<StructuralRow, Z64>.Empty);
            AttachDeltaFormat(ended[i], parts[i].Steps.Schema);
        }

        builder.AddRawOperator(new TrampolineRunOp<StructuralRow>(
            Settle(builder, CompilePlan(builder, run.Start, ctx), run.Start.Schema, ctx),
            ended,
            new InterpretedRun(
                [.. run.Branches.Select(b => new InterpretedBranch(b, ctx))],
                new InterpretedBranch(run.GoesOn, ctx).Steps,
                [.. parts.Select(p => new InterpretedBranch(p, ctx).Steps)],
                ctx.Codec,
                TrampolineBurstCompiler.TryCompile(run.GoesOn.Steps.Schema, run.Branches, run.GoesOn.Steps, parts.ConvertAll(p => p.Steps), ctx.Codec)),
            options,
            runs,
            SpillSettings.StepSpillRows is null ? null : TraceBlockFormats.Create(run.GoesOn.Steps.Schema, Schema.Empty),
            builder.Abort));
        var results = new Stream<ZSet<StructuralRow, Z64>>?[1 + run.Results.Count];
        var next = 0;
        for (var i = 0; i < run.Results.Count; i++)
        {
            foreach (var _ in run.Results[i])
            {
                var gave = ended[next++];
                results[i + 1] = results[i + 1] is { } sum ? builder.Union(sum, gave) : gave;
            }
        }

        return results;
    }

    private sealed class InterpretedBranch(TrampolineBranch branch, CompileContext ctx)
    {
        public LinearStage[] Steps { get; } = [.. CollectLinearStages(branch.Steps, ctx).Stages];

        public InterpretedBranch[] Next { get; } = [.. branch.Next.Select(n => new InterpretedBranch(n, ctx))];
    }

    /// <summary>Runs a row through the steps of a <see cref="TrampolineRun"/>'s branches.</summary>
    private sealed class InterpretedRun(
        InterpretedBranch[] branches,
        LinearStage[] goesOn,
        LinearStage[][] results,
        IRowCodec<StructuralRow> codec,
        Func<TrampolineBurst<StructuralRow>>? compile) : ITrampolineRun<StructuralRow>
    {
        public StructuralRow? Arrive(StructuralRow row, ITrampolineGives<StructuralRow> gives)
        {
            for (var i = 0; i < results.Length; i++)
            {
                if (RunStages(results[i], row, codec) is { } result)
                {
                    gives.Result(i, result);
                }
            }

            return RunStages(goesOn, row, codec);
        }

        public StructuralRow? Burst(StructuralRow row, int rounds, ITrampolineGives<StructuralRow> gives)
        {
            var at = row;
            while (at is not null && rounds > 0)
            {
                // It is at one of the branches.
                rounds--;
                StructuralRow? next = null;
                foreach (var branch in branches)
                {
                    Send(branch, at, rounds, gives, ref next);
                }

                at = next;
            }

            return at;
        }

        public TrampolineBurst<StructuralRow>? Faster() => compile?.Invoke();

        // The first row that goes on is the one that runs on.
        private void Send(InterpretedBranch branch, StructuralRow row, int rounds, ITrampolineGives<StructuralRow> gives, ref StructuralRow? next)
        {
            if (RunStages(branch.Steps, row, codec) is not { } sent)
            {
                return;
            }

            foreach (var way in branch.Next)
            {
                Send(way, sent, rounds, gives, ref next);
            }

            if (branch.Next.Length > 0 || Arrive(sent, gives) is not { } on)
            {
                return;
            }

            if (next is null)
            {
                next = on;
            }
            else
            {
                gives.InFlight(on, rounds);
            }
        }
    }

    /// <summary>A trampoline whose branches send what they send for a row from that row alone (docs/design-trampoline.md,
    /// Runs).</summary>
    /// <param name="Start">The rows that arrive from outside.</param>
    /// <param name="Branches">What each branch sends for a row in flight.</param>
    /// <param name="GoesOn">The row in flight that a row sent becomes.</param>
    /// <param name="Results">The results a row sent gives, per relation the parts they are the sum of.</param>
    private sealed record TrampolineRun(
        LogicalPlan Start, List<TrampolineBranch> Branches, TrampolineBranch GoesOn, List<List<TrampolineBranch>> Results)
    {
        /// <summary><paramref name="program"/> as one, null if it is none.</summary>
        public static TrampolineRun? Of(TrampolineProgram program)
        {
            // Both the rows that go on and the results are what the branches and the outside send: $hop.
            if (Sent(program.Bodies[0]) is not { Plan: UnionAllPlan sent } hop)
            {
                return null;
            }

            LogicalPlan? start = null;
            var branches = new List<TrampolineBranch>();
            foreach (var part in sent.Branches)
            {
                if (part is ScanPlan scan && start is null && program.Imports.Find(i => i.Name == scan.TableName).Plan is { } outside)
                {
                    start = outside;
                }
                else if (TrampolineBranch.Of(part, p => p is ScanPlan { TableName: TrampolineProgram.InFlight }) is { } branch)
                {
                    branches.Add(branch);
                }
                else
                {
                    return null;
                }
            }

            // One row for a row.
            TrampolineBranch? OfSent(LogicalPlan plan) =>
                TrampolineBranch.Of(plan, p => p is CteScanPlan c && ReferenceEquals(c.Cte, hop)) is { Forks: false } chain ? chain : null;

            var results = program.Bodies.Skip(1).Select(b => b is UnionAllPlan u ? u.Branches : [b])
                .Select(parts => parts.Select(OfSent).ToList()).ToList();
            return start is null || OfSent(program.Bodies[0]) is not { } goesOn || results.Exists(r => r.Contains(null))
                ? null
                : new(start, branches, goesOn, results.ConvertAll(r => r.ConvertAll(p => p!)));
        }

        private static CteRef? Sent(LogicalPlan plan) => plan switch
        {
            FilterPlan f => Sent(f.Input),
            ProjectPlan p => Sent(p.Input),
            CteScanPlan c => c.Cte,
            _ => null,
        };
    }

    /// <summary>
    /// A trampoline's bodies as plans over tables: <see cref="InFlight"/> and one per import.
    /// </summary>
    internal sealed class TrampolineProgram
    {
        /// <summary>The table of the rows in flight.</summary>
        public const string InFlight = "$flight";

        private readonly CteRef _rows;
        private readonly TrampolineReads _reads;
        private readonly Dictionary<CteRef, CteRef> _ctes = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<RecursiveLoop, RecursiveLoop> _loops = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(LogicalPlan Plan, TrampolinePolarity Polarity), ScanPlan> _scans = new(ByReference.Instance);
        private readonly Dictionary<LogicalPlan, LogicalPlan> _imported = PlanCse.NewInterner();
        private readonly Dictionary<LogicalPlan, LogicalPlan> _sameAs = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CteRef, LogicalPlan> _cteScans = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<LogicalPlan, LogicalPlan> _closed = new(ReferenceEqualityComparer.Instance);
        private readonly List<(List<LogicalPlan> Of, LogicalPlan Row)> _oneRows = [];

        // Whether the loop whose body is at hand, this one or one inside a branch, looks its scalar subqueries up.
        private bool _looksUp;

        public TrampolineProgram(RecursiveLoop loop, CompileOptions options)
        {
            // An outer join takes a table with less than nothing of a row by whether its rows sum to nothing, over the columns that
            // it reads; a shared one reads those of all.
            SharesLookups = options.TrampolineSharesLookups && !SignedInputsMode.Enabled;
            _rows = loop.Relations[0].Ref;
            _reads = new TrampolineReads(_rows);
            Staged = loop.Trampoline!.Staged;
            _looksUp = !Staged;
            Bodies = [.. loop.Relations.Select(r => Close(r.Body, TrampolinePolarity.Monotone))];
        }

        public bool Staged { get; }

        /// <summary>Whether lookups are shared, and what is read for several uses is told apart in one pass
        /// (docs/design-trampoline.md, One lookup for all branches).</summary>
        public bool SharesLookups { get; }

        public List<(string Name, LogicalPlan Plan, TrampolinePolarity Polarity)> Imports { get; } = [];

        /// <summary>The bodies of the loop's relations.</summary>
        public List<LogicalPlan> Bodies { get; }

        /// <summary>The bodies as they compile. To be asked for once: the CTEs they read change with them.</summary>
        public List<LogicalPlan> Optimized()
        {
            var bodies = Bodies.ConvertAll(PlanOptimizer.Optimize);
            return SharesLookups ? SharedLookups.Share(bodies, InFlight, Staged) : bodies;
        }

        private LogicalPlan Close(LogicalPlan plan, TrampolinePolarity polarity)
        {
            if (!_reads.Reads(plan))
            {
                return Import(plan, polarity);
            }

            if (!_closed.TryGetValue(plan, out var closed))
            {
                closed = plan switch
                {
                    CteScanPlan c when ReferenceEquals(c.Cte, _rows) => new ScanPlan(InFlight, c.Schema),
                    CteScanPlan c => c with { Cte = CloseCte(c.Cte) },
                    RecursivePlan r => r with { Loop = CloseLoop(r.Loop) },
                    ScalarSubqueryJoinPlan s when _looksUp => CloseChildren(InOneRow(s)),
                    _ => CloseChildren(plan),
                };
                _closed[plan] = closed;
            }

            return closed;
        }

        private RecursiveLoop CloseLoop(RecursiveLoop loop)
        {
            var around = _looksUp;
            _looksUp = loop.Trampoline is { Staged: false };
            try
            {
                return loop.Over(_loops, NewRelation, body => Close(body, TrampolinePolarity.Monotone));
            }
            finally
            {
                _looksUp = around;
            }
        }

        private LogicalPlan CloseChildren(LogicalPlan plan)
        {
            var antitone = TrampolineReads.Antitone(plan);
            var table = TrampolineReads.LookedUp(plan);
            return RankTopK.MapChildren(plan, child => Close(
                child,
                ReferenceEquals(child, antitone) ? TrampolinePolarity.Antitone
                : ReferenceEquals(child, table) ? TrampolinePolarity.Whole
                : TrampolinePolarity.Monotone));
        }

        // Scalar subqueries that are the same for all rows: one lookup without a key, in one row that has all their values.
        // That row is a constant, so it has to become an import of the outermost trampoline: what a circuit gives in its first
        // tick must not come again after a restore, and only the outermost circuit's ticks are in a checkpoint
        // (CircuitBuilder.FirstTick). So it is made here for the loops in the branches, too, before their bodies are closed.
        private JoinPlan InOneRow(ScalarSubqueryJoinPlan s)
        {
            while (s.Input is ScalarSubqueryJoinPlan before)
            {
                s = new ScalarSubqueryJoinPlan(before.Input, [.. before.Subqueries, .. s.Subqueries], s.Schema);
            }

            return new JoinPlan(
                s.Input,
                s.Subqueries.Count == 1 ? s.Subqueries[0] : RowOf(s.Subqueries, new Schema([.. s.Schema.Columns.Skip(s.Input.Schema.Count)])),
                Parser.Ast.JoinType.LeftOuter,
                [],
                null,
                s.Schema);
        }

        // The same one for the same subqueries, so that it is imported once.
        private LogicalPlan RowOf(IReadOnlyList<LogicalPlan> subqueries, Schema schema)
        {
            LogicalPlan Row() => new ScalarSubqueryJoinPlan(new ValuesPlan([[]], Schema.Empty), subqueries, schema);
            if (!SharesLookups)
            {
                return Row();
            }

            var of = subqueries.Select(TheOne).ToList();
            var known = _oneRows.Find(r => r.Of.SequenceEqual<LogicalPlan>(of, ReferenceEqualityComparer.Instance));
            if (known.Row is null)
            {
                _oneRows.Add(known = (of, Row()));
            }

            return known.Row;
        }

        private CteRef CloseCte(CteRef cte)
        {
            if (!_ctes.TryGetValue(cte, out var closed))
            {
                closed = NewRelation(cte);
                closed.Plan = Close(cte.Plan, TrampolinePolarity.Monotone);
            }

            return closed;
        }

        private CteRef NewRelation(CteRef cte) => _ctes[cte] = new CteRef(cte.Name, new UnionAllPlan([], cte.Plan.Schema));

        // One table per subplan, however often it is written, and per use of it where a step feeds the two uses at different
        // times. It is computed as it stands: the plan around the loop may have the same instance.
        private ScanPlan Import(LogicalPlan plan, TrampolinePolarity polarity)
        {
            var key = (SharesLookups ? TheOne(plan) : plan, Staged ? TrampolinePolarity.Monotone : polarity);
            if (!_scans.TryGetValue(key, out var scan))
            {
                scan = new ScanPlan(string.Create(CultureInfo.InvariantCulture, $"$import{Imports.Count}"), plan.Schema);
                Imports.Add((scan.TableName, plan, key.Item2));
                _scans[key] = scan;
            }

            return scan;
        }

        // One plan for all that are the same. Noted for each instance, since of some kinds PlanCse gives a new one every time.
        private LogicalPlan TheOne(LogicalPlan plan) => _sameAs.TryGetValue(plan, out var one)
            ? one
            : _sameAs[plan] = PlanCse.Canonicalize(AsItIsRead(plan), _imported);

        // What are the same subplan, but not to PlanCse: two scans of a CTE, which it leaves as they are, and a plan with a
        // projection of all its columns as they stand.
        private LogicalPlan AsItIsRead(LogicalPlan plan)
        {
            var done = new Dictionary<LogicalPlan, LogicalPlan>(ReferenceEqualityComparer.Instance);
            return Map(plan);

            LogicalPlan Map(LogicalPlan p)
            {
                if (!done.TryGetValue(p, out var mapped))
                {
                    done[p] = mapped = p switch
                    {
                        CteScanPlan c => _cteScans.TryGetValue(c.Cte, out var scan) ? scan : _cteScans[c.Cte] = c,
                        ProjectPlan pr when pr.Projections.Count == pr.Input.Schema.Count
                            && pr.Projections.Select((i, at) => i.Expression is ResolvedColumn c && c.Index == at).All(same => same) => Map(pr.Input),
                        _ => RankTopK.MapChildren(p, Map),
                    };
                }

                return mapped;
            }
        }

        private sealed class ByReference : IEqualityComparer<(LogicalPlan Plan, TrampolinePolarity Polarity)>
        {
            public static readonly ByReference Instance = new();

            public bool Equals((LogicalPlan Plan, TrampolinePolarity Polarity) a, (LogicalPlan Plan, TrampolinePolarity Polarity) b) =>
                ReferenceEquals(a.Plan, b.Plan) && a.Polarity == b.Polarity;

            public int GetHashCode((LogicalPlan Plan, TrampolinePolarity Polarity) k) =>
                HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(k.Plan), k.Polarity);
        }
    }
}
