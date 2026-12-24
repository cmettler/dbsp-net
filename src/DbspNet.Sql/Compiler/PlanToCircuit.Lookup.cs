// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Linear;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// Lookups in a trampoline without rounds (docs/design-trampoline.md, Lookups): an outer join that keeps the rows in flight, and a
/// scalar subquery for each of them, as one operator (<see cref="TrampolineLookupOp{TKey,TRow,TEntry,TOut}"/>).
/// </summary>
public static partial class PlanToCircuit
{
    /// <summary>What such a plan looks up.</summary>
    /// <param name="Rows">The rows that are kept.</param>
    /// <param name="Table">What they are looked up in.</param>
    /// <param name="Probes">A row's key.</param>
    /// <param name="RowKey">The key's columns as the rows have them.</param>
    /// <param name="Keys">The columns of the table that are its key.</param>
    /// <param name="TableKey">These, as the table has them.</param>
    /// <param name="NullSafe">Which of them match NULL to NULL.</param>
    /// <param name="Layout">The columns of the result: the row's, or the table's, <c>~i</c> for its column <c>i</c>.</param>
    /// <param name="Schema">Their types.</param>
    /// <param name="Residual">What a pair has to satisfy besides, over the result's columns.</param>
    /// <param name="IfNone">The value of the table's columns where nothing is found; null for NULL.</param>
    private sealed record Lookup(
        LogicalPlan Rows,
        LogicalPlan Table,
        IReadOnlyList<ResolvedExpression> Probes,
        Schema RowKey,
        int[] Keys,
        Schema TableKey,
        bool[] NullSafe,
        int[] Layout,
        Schema Schema,
        ResolvedExpression? Residual,
        Func<object?>? IfNone)
    {
        /// <summary><paramref name="plan"/> as one; null if it is none.</summary>
        public static Lookup? Of(LogicalPlan plan) => plan switch
        {
            JoinPlan { JoinType: JoinType.LeftOuter } j => OfJoin(j, j.Left, j.Right, e => e.LeftIndex, e => e.RightIndex, rowsFirst: true),
            JoinPlan { JoinType: JoinType.RightOuter } j => OfJoin(j, j.Right, j.Left, e => e.RightIndex, e => e.LeftIndex, rowsFirst: false),
            CorrelatedScalarSubqueryJoinPlan s => OfScalar(s),
            _ => null,
        };

        private static Lookup OfJoin(
            JoinPlan j, LogicalPlan rows, LogicalPlan table, Func<JoinEquality, int> ofRow, Func<JoinEquality, int> ofTable, bool rowsFirst)
        {
            int[] probes = [.. j.EquiKeys.Select(ofRow)];
            int[] keys = [.. j.EquiKeys.Select(ofTable)];
            var ofRows = Enumerable.Range(0, rows.Schema.Count);
            var ofEntry = Enumerable.Range(0, table.Schema.Count).Select(i => ~i);
            var nullSafe = new bool[keys.Length];
            Array.Fill(nullSafe, j.AllowNullKeys);
            return new(
                rows,
                table,
                [.. probes.Select(i => new ResolvedColumn(i, rows.Schema[i].Type))],
                rows.Schema.SubsetByIndex(probes),
                keys,
                table.Schema.SubsetByIndex(keys),
                nullSafe,
                [.. rowsFirst ? ofRows.Concat(ofEntry) : ofEntry.Concat(ofRows)],
                j.Schema,
                j.Residual,
                null);
        }

        private static Lookup OfScalar(CorrelatedScalarSubqueryJoinPlan s)
        {
            var key = new Schema([.. s.CorrelationKeys.Select((k, i) => new SchemaColumn("__corr_key_" + i, k.Type, null))]);
            return new(
                s.Input,
                s.Subquery,
                [.. s.CorrelationKeys.Select(k => k.OuterKey)],
                key,
                [.. s.CorrelationKeys.Select(k => k.InnerColumnIndex)],
                key,
                NullSafeKeys(s.CorrelationKeys),
                [.. Enumerable.Range(0, s.Input.Schema.Count), ~s.ScalarColumnIndex],
                s.Schema,
                null,
                s.EmptyValue is null ? null : EmptyScalar(s));
        }
    }

    /// <summary>
    /// The lookup <paramref name="plan"/>, and <paramref name="after"/> it the filters and projections that alone read it: the
    /// operator compares what a row gives before and after a change behind these, so that a change they do not let through is none.
    /// </summary>
    private static Stream<ZSet<StructuralRow, Z64>> CompileLookup(
        CircuitBuilder builder, Lookup plan, LinearStage[] after, TrampolinePhase phase, CompileContext ctx)
    {
        // Without a key, or in a small table, every worker looks up in a copy of its own, and the rows stay where they are.
        var isCopied = ctx.Workers > 1 && (plan.Keys.Length == 0 || ShouldBroadcastRight(plan.Table, ctx));
        var isExchanged = ctx.Workers > 1 && !isCopied;
        var codec = ctx.Codec;

        // A row with a NULL in its key is kept like any other. It finds nothing: the table's rows with one are dropped.
        var (rows, beforeRows, projects) = CompileIndexInputCore(builder, plan.Rows, ctx, nullKeyIndices: null);
        var keyOfRow = KeyOf(codec, plan.RowKey, plan.Probes);
        var rowsIndexed = Index(rows, beforeRows, keyOfRow, plan.RowKey);

        var (table, beforeTable, _) = CompileIndexInputCore(builder, plan.Table, ctx, nullKeyIndices: null);
        var (keys, nullSafe) = (plan.Keys, plan.NullSafe);
        var dropsNull = keys.Where((k, i) => !nullSafe[i] && plan.Table.Schema[k].Type.Nullable).Any();
        var tableIndexed = Index(
            isCopied ? builder.BroadcastExchange(table) : table,
            !dropsNull ? beforeTable
            : beforeTable is null ? row => HasNoNullKey(row, keys, nullSafe) ? row : null
            : row => beforeTable(row) is { } mapped && HasNoNullKey(mapped, keys, nullSafe) ? mapped : null,
            KeyOf(codec, plan.TableKey, keys),
            plan.TableKey);

        var rowsFormat = TraceBlocksMode.Join ? TraceBlockFormats.Create(plan.RowKey, plan.Rows.Schema) : null;
        var tableFormat = TraceBlocksMode.Join ? TraceBlockFormats.Create(plan.TableKey, plan.Table.Schema) : null;
        var isBlocked = rowsFormat is not null && tableFormat is not null;
        if (isBlocked)
        {
            AttachIndexedDeltaFormat(rowsIndexed, rowsFormat!);
            AttachIndexedDeltaFormat(tableIndexed, tableFormat!);
        }

        IGroupTrace<StructuralRow, StructuralRow, Z64> Trace(ITraceBlockFormat? format) =>
            isBlocked ? new BlockedGroupTrace(format!) : new ManagedGroupTrace<StructuralRow, StructuralRow, Z64>();

        var place = !isCopied ? null : projects ? ReshardPlacement.Anywhere : KeptWhereItCame(ctx, rows);
        var rowsCodec = ctx.SnapshotCodecs?.CreateIndexedZSetTraceCodec(plan.RowKey, plan.Rows.Schema);
        var tableCodec = ctx.SnapshotCodecs?.CreateIndexedZSetTraceCodec(plan.TableKey, plan.Table.Schema);
        var output = new Stream<ZSet<StructuralRow, Z64>>(ZSet<StructuralRow, Z64>.Empty);
        Recorded(
            builder,
            ctx,
            () =>
            {
                builder.AddRawOperator(new TrampolineLookupOp<StructuralRow, StructuralRow, StructuralRow, StructuralRow>(
                    rowsIndexed, tableIndexed, output, new RowLookup(plan, after, codec), phase,
                    Trace(rowsFormat), Trace(tableFormat), rowsCodec, tableCodec));
                return output;
            },
            IZ("left.arrows", ctx.Workers <= 1 ? null : place ?? ReshardPlacement.WholeRow(plan.RowKey), rowsCodec),
            IZ("right.arrows", ctx.Workers <= 1 ? null : isCopied ? ReshardPlacement.OnEveryWorker : ReshardPlacement.WholeRow(plan.TableKey), tableCodec));
        AttachDeltaFormat(output, after.LastOrDefault(s => s.Kind == LinearStageKind.Map).OutSchema ?? plan.Schema);

        // What a row gives comes and goes where the row does.
        return MarkSettled(ctx, output, place is null || LeftWhereItCame(projects ? default : ctx.GetPartition(rows), place).IsSettled);

        Stream<IndexedZSet<StructuralRow, StructuralRow, Z64>> Index(
            Stream<ZSet<StructuralRow, Z64>> input, Func<StructuralRow, StructuralRow?>? before, Func<StructuralRow, StructuralRow> keyOf, Schema key)
        {
            if (isExchanged)
            {
                var place = StablePartitionHash.WholeRow(key);
                return ExchangeIndexFused(builder, input, before, row => place(keyOf(row)), keyOf);
            }

            return before is null
                ? builder.GroupProject(input, keyOf, static row => row)
                : builder.MapFilterGroupProject<StructuralRow, StructuralRow, StructuralRow, StructuralRow, Z64>(
                    input, before, keyOf, static row => row);
        }
    }

    private static Func<StructuralRow, StructuralRow> KeyOf(IRowCodec<StructuralRow> codec, Schema key, IReadOnlyList<ResolvedExpression> probes)
    {
        if (probes.All(p => p is ResolvedColumn))
        {
            return KeyOf(codec, key, [.. probes.Select(p => ((ResolvedColumn)p).Index)]);
        }

        Func<IReadOnlyList<object?>, object?>[] values = [.. probes.Select(ExpressionCompiler.CompileScalar)];
        return row =>
        {
            var cells = new object?[values.Length];
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i] = values[i](row);
            }

            return codec.AdoptRow(key, cells);
        };
    }

    /// <summary>A lookup's rows. It is the joined row itself, read in place, so that none is built only to be read once.</summary>
    private sealed class RowLookup : ITrampolineLookup<StructuralRow, StructuralRow, StructuralRow, StructuralRow>, IReadOnlyList<object?>
    {
        private readonly int[] _layout;
        private readonly Schema _schema;
        private readonly Func<IReadOnlyList<object?>, bool>? _residual;
        private readonly Func<object?>? _ifNone;
        private readonly LinearStage[] _after;
        private readonly IRowCodec<StructuralRow> _codec;
        private StructuralRow _row = null!;
        private StructuralRow? _entry;
        private object? _none;

        public RowLookup(Lookup plan, LinearStage[] after, IRowCodec<StructuralRow> codec)
        {
            _layout = plan.Layout;
            _schema = plan.Schema;
            _residual = plan.Residual is null ? null : ExpressionCompiler.CompilePredicate(plan.Residual);
            _ifNone = plan.IfNone;
            _after = after;
            _codec = codec;
        }

        public int Count => _layout.Length;

        public object? this[int index] =>
            _layout[index] is >= 0 and var column ? _row[column] : _entry is { } entry ? entry[~_layout[index]] : _none;

        public bool Matches(StructuralRow row, StructuralRow entry)
        {
            if (_residual is null)
            {
                return true;
            }

            (_row, _entry) = (row, entry);
            return _residual(this);
        }

        public StructuralRow? Found(StructuralRow row, StructuralRow entry)
        {
            (_row, _entry) = (row, entry);
            return Give();
        }

        public StructuralRow? NotFound(StructuralRow row)
        {
            (_row, _entry, _none) = (row, null, _ifNone?.Invoke());
            return Give();
        }

        public bool IsOfTheData(Exception error) => DeferredResidualErrors<Z64>.IsDataError(error) || error is InputContractException;

        public IEnumerator<object?> GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private StructuralRow? Give()
        {
            if (!RunStages(_after, this, _codec, out var row))
            {
                return null;
            }

            return row as StructuralRow ?? _codec.AdoptRow(_schema, [.. this]);
        }
    }
}
