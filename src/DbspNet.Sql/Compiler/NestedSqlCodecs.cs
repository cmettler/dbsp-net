// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Nested;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// The snapshot codecs of a nested circuit's traces over SQL rows: the outer operators' codecs
/// with the inner iteration as one more column, <c>$iteration INTEGER NOT NULL</c>, after the
/// row's own (<see cref="NestedCodecs"/>).
/// </summary>
internal static class NestedSqlCodecs
{
    /// <summary>The column that holds an entry's iteration.</summary>
    internal static readonly SchemaColumn IterationColumn = new("$iteration", new SqlIntegerType(Nullable: false));

    /// <summary>Timed rows of <paramref name="rowSchema"/>: a nested join's side or a nested distinct's input.</summary>
    /// <param name="codecs">The codecs of the outer circuit.</param>
    /// <param name="rowSchema">The rows' schema.</param>
    /// <param name="stored">The codec of what is stored, a row with its iteration.</param>
    public static INestedRowCodec<StructuralRow> Rows(ISqlSnapshotCodecs codecs, Schema rowSchema, out IZSetTraceCodec<StructuralRow, Z64> stored)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        return NestedCodecs.Rows(stored = codecs.CreateZSetTraceCodec(WithIteration(rowSchema)), Attach, Detach);
    }

    /// <summary>Timed values of <paramref name="valueSchema"/> per key of <paramref name="keySchema"/>: a nested aggregate's trace.</summary>
    /// <param name="codecs">The codecs of the outer circuit.</param>
    /// <param name="keySchema">The keys' schema.</param>
    /// <param name="valueSchema">The values' schema.</param>
    /// <param name="stored">The codec of what is stored, a value with its iteration under its key.</param>
    public static INestedKeyedCodec<StructuralRow, StructuralRow> Keyed(
        ISqlSnapshotCodecs codecs, Schema keySchema, Schema valueSchema, out IIndexedZSetTraceCodec<StructuralRow, StructuralRow, Z64> stored)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        return NestedCodecs.Keyed(stored = codecs.CreateIndexedZSetTraceCodec(keySchema, WithIteration(valueSchema)), Attach, Detach);
    }

    private static Schema WithIteration(Schema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return schema.Concat(new Schema([IterationColumn]));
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

        return (new StructuralRow(values), Convert.ToInt32(stored[count], System.Globalization.CultureInfo.InvariantCulture));
    }
}
