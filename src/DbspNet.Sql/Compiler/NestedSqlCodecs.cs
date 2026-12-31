// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Nested;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// How a nested circuit's traces over SQL rows are saved and, once they are large, held in blocks: as the outer operators' are,
/// with the inner iteration as one more column, <c>$iteration INTEGER NOT NULL</c>, after the value's own
/// (<see cref="NestedCodecs"/>, <see cref="TimedBlocks{TValue}"/>).
/// </summary>
internal static class NestedSqlCodecs
{
    /// <summary>The column that holds an entry's iteration.</summary>
    internal static readonly SchemaColumn IterationColumn = new("$iteration", new SqlIntegerType(Nullable: false));

    /// <summary>The iteration alone: what is stored under a key without a value.</summary>
    private static readonly Schema IterationOnly = new([IterationColumn]);

    /// <summary>Timed keys of <paramref name="keySchema"/>: a nested distinct's rows.</summary>
    /// <param name="codecs">The codecs of the outer circuit.</param>
    /// <param name="keySchema">The keys' schema.</param>
    /// <param name="stored">The codec of what is stored, the iteration under its key.</param>
    public static INestedKeyedCodec<StructuralRow, NoValue> Keys(
        ISqlSnapshotCodecs codecs, Schema keySchema, out IIndexedZSetTraceCodec<StructuralRow, StructuralRow, Z64> stored)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        return NestedCodecs.Keyed(
            stored = codecs.CreateIndexedZSetTraceCodec(keySchema, IterationOnly),
            static (NoValue _, int iteration) => new StructuralRow([iteration]),
            static (_, row) => (default, Iteration(row)));
    }

    /// <summary>Timed values of <paramref name="valueSchema"/> per key of <paramref name="keySchema"/>: a side of a nested join, a
    /// nested aggregate's input or output.</summary>
    /// <param name="codecs">The codecs of the outer circuit.</param>
    /// <param name="keySchema">The keys' schema.</param>
    /// <param name="valueSchema">The values' schema.</param>
    /// <param name="stored">The codec of what is stored, a value with its iteration under its key.</param>
    public static INestedKeyedCodec<StructuralRow, StructuralRow> Keyed(
        ISqlSnapshotCodecs codecs, Schema keySchema, Schema valueSchema, out IIndexedZSetTraceCodec<StructuralRow, StructuralRow, Z64> stored)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        return NestedCodecs.Keyed(stored = codecs.CreateIndexedZSetTraceCodec(keySchema, WithIteration(valueSchema)), Attach, static (_, row) => Detach(row));
    }

    /// <summary>Blocks for what <see cref="Keys"/> saves, or null if a type of the key has no block encoding.</summary>
    public static ITimedBlocks<StructuralRow, NoValue>? KeyBlocks(Schema keySchema) =>
        TraceBlockFormats.Create(keySchema, IterationOnly) is { } format
            ? new TimedKeyBlocks(format, TraceBlocksMode.FreezeEntries, TraceBlocksMode.BlockEntries)
            : null;

    /// <summary>Blocks for the same, of a trace whose values are its keys (<see cref="NestedCodecs.KeysAsValues"/>).</summary>
    public static ITimedBlocks<StructuralRow, StructuralRow>? OwnKeyBlocks(Schema keySchema) =>
        TraceBlockFormats.Create(keySchema, IterationOnly) is { } format
            ? new TimedOwnKeyBlocks(format, TraceBlocksMode.FreezeEntries, TraceBlocksMode.BlockEntries)
            : null;

    /// <summary>Blocks for what <see cref="Keyed"/> saves, or null if a type of the key or the value has no block encoding.</summary>
    public static ITimedBlocks<StructuralRow, StructuralRow>? RowBlocks(Schema keySchema, Schema valueSchema) =>
        TraceBlockFormats.Create(keySchema, WithIteration(valueSchema)) is { } format
            ? new TimedRowBlocks(format, TraceBlocksMode.FreezeEntries, TraceBlocksMode.BlockEntries)
            : null;

    private static Schema WithIteration(Schema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return schema.Concat(IterationOnly);
    }

    private static StructuralRow Attach(StructuralRow row, int iteration)
    {
        var values = new object?[row.Count + 1];
        for (var i = 0; i < row.Count; i++)
        {
            values[i] = row[i];
        }

        values[row.Count] = iteration;
        return new StructuralRow(values);
    }

    private static (StructuralRow Row, int Iteration) Detach(StructuralRow stored)
    {
        var count = stored.Count - 1;
        var values = new object?[count];
        for (var i = 0; i < count; i++)
        {
            values[i] = stored[i];
        }

        return (new StructuralRow(values), Iteration(stored));
    }

    private static int Iteration(StructuralRow stored) =>
        Convert.ToInt32(stored[stored.Count - 1], System.Globalization.CultureInfo.InvariantCulture);
}
