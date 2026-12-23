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
using DbspNet.Core.Operators.Stateful;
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
        var program = new TrampolineProgram(loop);
        var imports = program.Imports.Select(i => CompilePlan(builder, i.Plan, ctx)).ToList();
        var inner = ctx.Reshard is null ? null : new ReshardRecorder { Active = ctx.Reshard.Active };
        var options = new TrampolineOptions
        {
            Name = loop.Relations[^1].Ref.Name,
            MaxRounds = trampoline.MaxRounds ?? ctx.Options.ResolvedRecursionLimit,
            TickRows = ctx.Options.TrampolineTickRows,
        };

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
                var rows = scope.Variable<StructuralRow>(trampoline.Staged ? static row => (long)row[0]! : null);
                AttachDeltaFormat(rows.Stream, flight);
                streams[TrampolineProgram.InFlight] = rows.Stream;
                schemas[TrampolineProgram.InFlight] = flight;

                var bodies = program.Bodies.Select(PlanOptimizer.Optimize).ToList();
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
                    SingleUseCtes = SingleUseCtes(whole),
                    SharedPlans = SharedPlanNodes(whole),
                    Reshard = inner,
                    InTrampoline = true,
                };

                // A row enters where it is outside, and leaves where the branch gave it.
                for (var i = 0; i < imports.Count; i++)
                {
                    context.SetPartition(streams[program.Imports[i].Name], ctx.GetPartition(imports[i]));
                }

                rows.Define(CompilePlan(scope.Inner, bodies[0], context));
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
    /// A trampoline's bodies as plans over tables: <see cref="InFlight"/> and one per import.
    /// </summary>
    internal sealed class TrampolineProgram
    {
        /// <summary>The table of the rows in flight.</summary>
        public const string InFlight = "$flight";

        private readonly CteRef _rows;
        private readonly TrampolineReads _reads;
        private readonly Dictionary<CteRef, CteRef> _ctes = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(LogicalPlan Plan, TrampolinePolarity Polarity), ScanPlan> _scans = new(ByReference.Instance);
        private readonly Dictionary<LogicalPlan, LogicalPlan> _closed = new(ReferenceEqualityComparer.Instance);

        public TrampolineProgram(RecursiveLoop loop)
        {
            _rows = loop.Relations[0].Ref;
            _reads = new TrampolineReads(_rows);
            Staged = loop.Trampoline!.Staged;
            Bodies = [.. loop.Relations.Select(r => Close(r.Body, TrampolinePolarity.Monotone))];
        }

        public bool Staged { get; }

        public List<(string Name, LogicalPlan Plan, TrampolinePolarity Polarity)> Imports { get; } = [];

        /// <summary>The bodies of the loop's relations.</summary>
        public List<LogicalPlan> Bodies { get; }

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
                    RecursivePlan => throw new InvalidOperationException(
                        "a recursive query inside a trampoline that reads the trampoline is not supported"),
                    _ => CloseChildren(plan),
                };
                _closed[plan] = closed;
            }

            return closed;
        }

        private LogicalPlan CloseChildren(LogicalPlan plan)
        {
            var antitone = TrampolineReads.Antitone(plan);
            return RankTopK.MapChildren(plan, child => Close(
                child, ReferenceEquals(child, antitone) ? TrampolinePolarity.Antitone : TrampolinePolarity.Monotone));
        }

        private CteRef CloseCte(CteRef cte)
        {
            if (!_ctes.TryGetValue(cte, out var closed))
            {
                closed = new CteRef(cte.Name, Close(cte.Plan, TrampolinePolarity.Monotone));
                _ctes[cte] = closed;
            }

            return closed;
        }

        // One table per subplan, and per use of it where a step feeds the two uses at different times.
        private ScanPlan Import(LogicalPlan plan, TrampolinePolarity polarity)
        {
            var key = (plan, Staged ? TrampolinePolarity.Monotone : polarity);
            if (!_scans.TryGetValue(key, out var scan))
            {
                scan = new ScanPlan(string.Create(CultureInfo.InvariantCulture, $"$import{Imports.Count}"), plan.Schema);
                Imports.Add((scan.TableName, plan, key.Item2));
                _scans[key] = scan;
            }

            return scan;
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
