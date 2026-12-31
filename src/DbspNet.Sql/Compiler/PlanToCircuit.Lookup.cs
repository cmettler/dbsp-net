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
    /// <param name="Value">What the result has for the table's column that it names, of the row that is found; null: the column itself.</param>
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
        Func<object?>? IfNone,
        Func<StructuralRow, object?>? Value = null)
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
                s.EmptyValue is null ? null : EmptyScalar(s),
                s.Value is null ? null : ScalarOf(s));
        }
    }

    /// <summary>
    /// A lookup, for those who read it. What each makes of what is found is the operator's part: it compares what a row gives before
    /// and after a change behind these filters and projections, so that a change they do not let through is none.
    /// </summary>
    private sealed class CompiledLookup(
        TrampolineLookupOp<StructuralRow, StructuralRow, StructuralRow, StructuralRow> op, RowLookup rows, bool settled)
    {
        /// <summary>What <paramref name="chain"/>, whose input is the lookup, makes of it.</summary>
        public Stream<ZSet<StructuralRow, Z64>> Read(LinearChain chain, Schema schema, CompileContext ctx)
        {
            var output = op.Read(rows.Add(chain));
            AttachDeltaFormat(output, schema);

            // What a row gives comes and goes where the row does.
            return MarkSettled(ctx, output, settled);
        }
    }

    private static CompiledLookup? LookupOf(CircuitBuilder builder, LogicalPlan plan, CompileContext ctx)
    {
        if (!ctx.Lookups.TryGetValue(plan, out var compiled) && Lookup.Of(plan) is { } lookup)
        {
            ctx.Lookups[plan] = compiled = CompileLookup(builder, lookup, ctx.Phase!, ctx);
        }

        return compiled;
    }

    private static CompiledLookup CompileLookup(CircuitBuilder builder, Lookup plan, TrampolinePhase phase, CompileContext ctx)
    {
        // Without a key, or in a small table, every worker looks up in a copy of its own, and the rows stay where they are.
        var isCopied = ctx.Workers > 1 && (plan.Keys.Length == 0 || ShouldBroadcastRight(plan.Table, ctx));
        var isExchanged = ctx.Workers > 1 && !isCopied;
        var codec = ctx.Codec;

        // A row with a NULL in its key is kept like any other. It finds nothing: the table's rows with one are dropped.
        var (rows, beforeRows, projects, _) = CompileIndexInputCore(builder, plan.Rows, ctx, nullKeyIndices: null);
        var keyOfRow = KeyOf(codec, plan.RowKey, plan.Probes);
        var rowsIndexed = Index(rows, beforeRows, keyOfRow, plan.RowKey, plan.Rows.Schema);

        var (table, beforeTable, _, _) = CompileIndexInputCore(builder, plan.Table, ctx, nullKeyIndices: null);
        if (isCopied)
        {
            // What is sent is the table's rows, so each is filtered and projected once, not on every worker.
            if (beforeTable is { } step)
            {
                table = builder.MapFilterRows<StructuralRow, StructuralRow, Z64>(
                    table, row => step(row) is { } mapped ? (true, mapped) : (false, null!));
                AttachDeltaFormat(table, plan.Table.Schema);
                beforeTable = null;
            }

            table = builder.BroadcastExchange(ExchangeFormats.Attach(builder, table, plan.Table.Schema));
        }

        var (keys, nullSafe) = (plan.Keys, plan.NullSafe);
        var dropsNull = keys.Where((k, i) => !nullSafe[i] && plan.Table.Schema[k].Type.Nullable).Any();
        var tableIndexed = Index(
            table,
            !dropsNull ? beforeTable
            : beforeTable is null ? row => HasNoNullKey(row, keys, nullSafe) ? row : null
            : row => beforeTable(row) is { } mapped && HasNoNullKey(mapped, keys, nullSafe) ? mapped : null,
            KeyOf(codec, plan.TableKey, keys),
            plan.TableKey,
            plan.Table.Schema);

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
        var found = new RowLookup(plan, codec);
        var op = Recorded(
            builder,
            ctx,
            () =>
            {
                var lookup = new TrampolineLookupOp<StructuralRow, StructuralRow, StructuralRow, StructuralRow>(
                    rowsIndexed, tableIndexed, found, phase, Trace(rowsFormat), Trace(tableFormat), rowsCodec, tableCodec);
                builder.AddRawOperator(lookup);
                return lookup;
            },
            IZ("left.arrows", ctx.Workers <= 1 ? null : place ?? ReshardPlacement.WholeRow(plan.RowKey), rowsCodec),
            IZ("right.arrows", ctx.Workers <= 1 ? null : isCopied ? ReshardPlacement.OnEveryWorker : ReshardPlacement.WholeRow(plan.TableKey), tableCodec));
        return new CompiledLookup(op, found, place is null || LeftWhereItCame(projects ? default : ctx.GetPartition(rows), place).IsSettled);

        Stream<IndexedZSet<StructuralRow, StructuralRow, Z64>> Index(
            Stream<ZSet<StructuralRow, Z64>> input, Func<StructuralRow, StructuralRow?>? before, Func<StructuralRow, StructuralRow> keyOf, Schema key,
            Schema schema)
        {
            if (isExchanged)
            {
                var place = StablePartitionHash.WholeRow(key);
                return ExchangeIndexFused(builder, input, before, row => place(keyOf(row)), keyOf, schema);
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
    /// <remarks>A way is what is made of the rows, or of those with a number in a column that the rows in flight have.</remarks>
    private sealed class RowLookup : ITrampolineLookup<StructuralRow, StructuralRow, StructuralRow, StructuralRow>, IReadOnlyList<object?>
    {
        private readonly int[] _layout;
        private readonly Schema _schema;
        private readonly Func<IReadOnlyList<object?>, bool>? _residual;
        private readonly Func<object?>? _ifNone;
        private readonly Func<StructuralRow, object?>? _value;
        private readonly List<LinearStage[]> _after = [];
        private readonly RowWays _ways = new();
        private readonly IRowCodec<StructuralRow> _codec;
        private int _numbers = -1;
        private StructuralRow _row = null!;
        private StructuralRow? _entry;
        private object? _scalar; // what is computed for the row, or stands for an entry where there is none

        public RowLookup(Lookup plan, IRowCodec<StructuralRow> codec)
        {
            _layout = plan.Layout;
            _schema = plan.Schema;
            _residual = plan.Residual is null ? null : ExpressionCompiler.CompilePredicate(plan.Residual);
            _ifNone = plan.IfNone;
            _value = plan.Value;
            _codec = codec;
        }

        /// <summary>The ways of one more reader, and how many they are. All who go by a number go by the same column.</summary>
        public int Add(LinearChain chain)
        {
            var by = chain.Numbers().FirstOrDefault(n => _numbers >= 0 ? _layout[n.Column] == _numbers : _layout[n.Column] >= 0);
            if (by.Arms is null)
            {
                _ways.Add(_after.Count, null);
                _after.Add([.. chain.Stages]);
                return 1;
            }

            _numbers = _layout[by.Column];
            var arms = by.Arms();
            foreach (var (number, stages) in arms)
            {
                _ways.Add(_after.Count, number);
                _after.Add(stages);
            }

            return arms.Count;
        }

        public int[] WaysOf(StructuralRow row) => _ways.Of(_numbers >= 0 ? RowLabel.NumberOf(row[_numbers]) : null);

        public int Count => _layout.Length;

        public object? this[int index] =>
            _layout[index] is >= 0 and var column ? _row[column]
            : _entry is { } entry && _value is null ? entry[~_layout[index]]
            : _scalar;

        public bool Matches(StructuralRow row, StructuralRow entry)
        {
            if (_residual is null)
            {
                return true;
            }

            (_row, _entry) = (row, entry);
            return _residual(this);
        }

        public StructuralRow? Found(int way, StructuralRow row, StructuralRow entry)
        {
            // Computed for every row, as a join does it, also where a CASE above does not read it.
            (_row, _entry, _scalar) = (row, entry, _value?.Invoke(entry));
            return Give(way);
        }

        public StructuralRow? NotFound(int way, StructuralRow row)
        {
            (_row, _entry, _scalar) = (row, null, _ifNone?.Invoke());
            return Give(way);
        }

        public bool IsOfTheData(Exception error) => PlanToCircuit.IsOfTheData(error);

        public IEnumerator<object?> GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private StructuralRow? Give(int way)
        {
            if (!RunStages(_after[way], this, _codec, out var row))
            {
                return null;
            }

            return row as StructuralRow ?? _codec.AdoptRow(_schema, [.. this]);
        }
    }
}
