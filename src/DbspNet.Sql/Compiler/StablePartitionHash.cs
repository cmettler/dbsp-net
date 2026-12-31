// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using Clast.DatabaseDecimal.Values;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// Process-independent hashing for SQL partition keys, one overload per
/// supported typed-row column type. Reduces each value to a primitive the
/// Core <see cref="StableHash"/> can hash deterministically — unlike
/// <see cref="object.GetHashCode"/>, which for strings (and any
/// <see cref="HashCode"/>-based emitted row) is randomized per process.
/// </summary>
/// <remarks>
/// <para>
/// Stability is the whole point: data-parallel sharding places each key on
/// <c>hash(key) % W</c>, and a circuit recovered from a snapshot must place
/// every key on the same worker it held before — otherwise group-by /
/// join / distinct state would re-shard onto the wrong replica. The
/// per-column projection here is what makes the SQL exchange placement
/// (Phase 4) and per-worker recovery (Phase 5) agree across runs.
/// </para>
/// <para>
/// Each overload must be consistent with the emitted row's equality: two
/// values the typed <c>Equals</c> treats as equal must hash identically, or
/// equal keys could split across workers. NULL columns collapse to a single
/// sentinel (<see cref="NullHash"/>) so two null keys co-locate, matching
/// the typed Nullable equality (both <c>HasValue == false</c> ⇒ equal).
/// </para>
/// </remarks>
internal static class StablePartitionHash
{
    /// <summary>
    /// The hash assigned to a NULL column value. Arbitrary but fixed; only
    /// distribution (not correctness) depends on the exact constant.
    /// </summary>
    internal const int NullHash = unchecked((int)0x9E3779B1);

    /// <summary>
    /// The hashes of one value of each kind, a NaN and -0.0 among them, combined. A parallel
    /// snapshot records it (<c>ParallelSnapshotManifest.PartitionHash</c>), so a snapshot written
    /// under a different partition hash is refused instead of restored with keys on workers the
    /// new hash would not send them to. The NaN is not <see cref="double.NaN"/>'s payload, so a
    /// change to how NaN payloads collapse changes it too.
    /// </summary>
    internal static int Fingerprint { get; } = ComputeFingerprint();

    /// <summary>
    /// The hashes of nested values (<see cref="OfNested"/>) combined: a list of a NULL, an INTEGER, a BIGINT and a
    /// HUGEINT, a struct of a string, a NaN and a list, and the empty list. A program that places rows by the hash of a
    /// LIST or STRUCT value (a nested key: <see cref="Watch"/>) records <see cref="FingerprintFor"/> of it, so a
    /// snapshot of one is refused if the nested hash changes; every other program records <see cref="Fingerprint"/>
    /// as before (2026-12-20), so their snapshots, all written before nested values could be hashed, still restore,
    /// LIST and STRUCT columns that are no key among them.
    /// </summary>
    internal static int NestedFingerprint { get; } = StableHash.Combine(
        OfNested(new StructuralRow([null, 1, 2L, (Int128)3 << 70])),
        OfNested(new StructuralRow([Utf8String.Of("a"), BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0001), new StructuralRow([-0.0])])),
        OfNested(new StructuralRow([])));

    /// <summary>The partition fingerprint a parallel circuit records: <see cref="Fingerprint"/>, combined with
    /// <see cref="NestedFingerprint"/> when <paramref name="nested"/> (it places rows by the hash of a LIST or STRUCT
    /// value).</summary>
    internal static int FingerprintFor(bool nested) =>
        nested ? StableHash.Combine(Fingerprint, NestedFingerprint) : Fingerprint;

    /// <summary>The watch of the parallel compile running on this thread (<see cref="Watch"/>), or null.</summary>
    [ThreadStatic]
    private static NestedKeyWatch? t_watch;

    /// <summary>
    /// Start watching the partition hashes a parallel compile builds on this thread (<see cref="Key"/>,
    /// <see cref="WholeRow"/>): <see cref="NestedKeyWatch.Nested"/> says whether any of them hashes a LIST or STRUCT
    /// column, which decides the fingerprint (<see cref="FingerprintFor"/>). Dispose it when the compile ends. A
    /// LIST or STRUCT column that no hash reads (a payload, an aggregate's result) does not count: the fingerprint
    /// says how keys are placed, and a payload is placed by its row's key.
    /// </summary>
    internal static NestedKeyWatch Watch() => t_watch = new NestedKeyWatch(t_watch);

    /// <summary>What <see cref="Watch"/> saw: whether a partition hash over a LIST or STRUCT column was built.</summary>
    internal sealed class NestedKeyWatch : IDisposable
    {
        private readonly NestedKeyWatch? _outer;

        internal NestedKeyWatch(NestedKeyWatch? outer) => _outer = outer;

        /// <summary>Whether a partition hash built under this watch reads a LIST or STRUCT column.</summary>
        public bool Nested { get; internal set; }

        public void Dispose() => t_watch = _outer;
    }

    /// <summary>Tell the watch, if any, that a partition hash reads the columns of <paramref name="schema"/>.</summary>
    private static void Note(Schema schema)
    {
        if (t_watch is { Nested: false } watch && schema.Columns.Any(c => c.Type is SqlListType or SqlStructType))
        {
            watch.Nested = true;
        }
    }

    /// <summary>The partition hash of a row's key columns (<see cref="OfRow"/>): <paramref name="keyIndices"/> select
    /// them, <paramref name="keySchema"/> types them. Every partition hash a compiler builds comes from here or from
    /// <see cref="WholeRow"/>, so the watch sees each one.</summary>
    internal static Func<StructuralRow, int> Key(int[] keyIndices, Schema keySchema)
    {
        Note(keySchema);
        return row => OfRow(row, keyIndices, keySchema);
    }

    /// <summary>The partition hash of a whole row of <paramref name="schema"/> (<see cref="OfWholeRow"/>).</summary>
    internal static Func<StructuralRow, int> WholeRow(Schema schema)
    {
        Note(schema);
        return row => OfWholeRow(row, schema);
    }

    private static int ComputeFingerprint()
    {
        int[] hashes =
        [
            Of(7), Of(1L), Of(true), Of(1.5), Of(-0.0), Of(BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0000)),
            Of(Utf8String.Of("a")), Of(new Decimal128((Int128)1)), Of(new Date32(1)), Of(new Time64(1)),
            Of(new Timestamp(1)), NullHash,
        ];
        var h = 17;
        foreach (var x in hashes)
        {
            h = unchecked((h * 31) + x);
        }

        return h;
    }

    public static int Of(int value) => StableHash.Of(value);

    public static int Of(long value) => StableHash.Of(value);

    /// <summary>Hash a HUGEINT by both halves; one that fits a long hashes as the long does.</summary>
    public static int Of(Int128 value) =>
        value >= long.MinValue && value <= long.MaxValue
            ? StableHash.Of((long)value)
            : StableHash.Combine(StableHash.Of((long)value), StableHash.Of((long)(value >> 64)));

    public static int Of(bool value) => StableHash.Of(value ? 1 : 0);

    /// <summary>
    /// Hash a double by its IEEE-754 bits. <c>-0.0</c> is normalised to
    /// <c>+0.0</c> and every NaN payload to <see cref="double.NaN"/>, so values
    /// that compare equal co-locate: row equality treats NaN as equal to itself
    /// (<see cref="double.Equals(double)"/>, as Feldera's <c>F64</c> does).
    /// </summary>
    public static int Of(double value) =>
        StableHash.Of(BitConverter.DoubleToInt64Bits(StructuralRowHash.Canonical(value)));

    /// <summary>Hash a REAL as the double it widens to, exactly — equal floats hash equal.</summary>
    public static int Of(float value) => Of((double)value);

    public static int Of(string? value) => value is null ? NullHash : StableHash.Of(value);

    /// <summary>Hash a UTF-8 string by its bytes (Utf8String equality is byte-wise).</summary>
    public static int Of(Utf8String value) => StableHash.Of(value.Span);

    /// <summary>Hash a fixed-scale decimal by its library-provided stable digest.</summary>
    public static int Of(Decimal128 value) => StableHash.Of(unchecked((long)value.StableHash64()));

    public static int Of(Date32 value) => StableHash.Of(value.Days);

    public static int Of(Time64 value) => StableHash.Of(value.Microseconds);

    public static int Of(Timestamp value) => StableHash.Of(value.Microseconds);

    public static int Of(Interval value) =>
        unchecked((StableHash.Of(value.Months) * 31) + StableHash.Of(value.Micros));

    /// <summary>
    /// Hash a boxed structural-row slot value against its declared
    /// <see cref="SqlType"/>. The structural pipeline carries every column as a
    /// boxed <see cref="object"/> (<see cref="StructuralRow.this"/>), so it has no
    /// static CLR field type to overload on — this is the structural counterpart
    /// of the typed <see cref="Of(int)"/>… overloads and MUST reduce to the very
    /// same <see cref="StableHash"/> primitive for each type, so a value hashes to
    /// the same worker whether it arrives typed or structural (typed↔structural
    /// A/B parity and snapshot/restore co-location, see docs §4).
    /// </summary>
    /// <remarks>
    /// NULL (a <see langword="null"/> slot) collapses to <see cref="NullHash"/>,
    /// matching the typed Nullable path, and so does every value of the untyped
    /// NULL literal. A column type outside the stable-hash surface throws
    /// <see cref="NotSupportedException"/> — mirroring the typed compiler, which
    /// refuses the parallel compile rather than shard on an unstable key.
    /// </remarks>
    public static int OfBoxed(object? value, SqlType type)
    {
        if (value is null)
        {
            return NullHash;
        }

        return type switch
        {
            SqlIntegerType => Of((int)value),
            SqlBigintType => Of((long)value),
            SqlHugeintType => Of((Int128)value),
            SqlBooleanType => Of((bool)value),
            SqlRealType => Of((float)value),
            SqlDoubleType => Of((double)value),
            SqlDecimalType => Of((Decimal128)value),
            SqlVarcharType => Of((Utf8String)value),
            SqlDateType => Of((Date32)value),
            SqlTimeType => Of((Time64)value),
            SqlTimestampType => Of((Timestamp)value),
            SqlIntervalType => Of((Interval)value),
            SqlListType or SqlStructType => OfNested((StructuralRow)value),
            _ => throw new NotSupportedException(
                $"no stable partition hash for SQL column type {type.GetType().Name}"),
        };
    }

    /// <summary>The seed of a nested value's hash, before its arity: arbitrary, apart from the scalars'.</summary>
    private const int NestedSeed = 0x4E455354;

    /// <summary>
    /// Hash a LIST or a STRUCT (a <see cref="StructuralRow"/> of its elements or fields, docs/design-nested-types.md)
    /// by its content: its arity, then each element in order, recursively (2026-12-20). Consistent with its
    /// equality, a row's (element by element, NULL equal to NULL): an element hashes by its value, not by which CLR
    /// type holds it where two can hold one value, so an INTEGER, a BIGINT and a HUGEINT of one value hash alike, a
    /// REAL as the DOUBLE it widens to, -0.0 as 0.0 and every NaN as one. The element's declared type is not needed,
    /// so a list of an untyped NULL literal hashes as well.
    /// </summary>
    public static int OfNested(StructuralRow value)
    {
        var hashes = new int[value.Count + 1];
        hashes[0] = NestedSeed ^ value.Count;
        for (var i = 0; i < value.Count; i++)
        {
            hashes[i + 1] = OfElement(value[i]);
        }

        return StableHash.Combine(hashes);
    }

    private static int OfElement(object? value) => value switch
    {
        null => NullHash,
        int i => Of((long)i),
        long l => Of(l),
        Int128 h => Of(h),
        bool b => Of(b),
        double d => Of(d),
        float r => Of(r),
        Utf8String s => Of(s),
        string s => Of(Utf8String.Of(s)),
        Decimal128 m => Of(m),
        Date32 d => Of(d),
        Time64 t => Of(t),
        Timestamp t => Of(t),
        Interval i => Of(i),
        StructuralRow r => OfNested(r),
        _ => throw new NotSupportedException($"no stable partition hash for a nested value of type {value.GetType().Name}"),
    };

    /// <summary>
    /// Stable partition hash of a structural row's key columns:
    /// <paramref name="keyIndices"/> selects the slots and the parallel
    /// <paramref name="keySchema"/> supplies each slot's <see cref="SqlType"/>.
    /// Single-column keys hash the one slot directly; composite keys fold the
    /// per-column hashes through <see cref="StableHash.Combine(int[])"/> — the
    /// exact reduction the typed <c>BuildStableRowHash</c> uses, so a typed and a
    /// structural build place the same key on the same worker.
    /// </summary>
    private static int OfRow(StructuralRow row, int[] keyIndices, Schema keySchema)
    {
        if (keyIndices.Length == 1)
        {
            return OfBoxed(row[keyIndices[0]], keySchema[0].Type);
        }

        var hashes = new int[keyIndices.Length];
        for (var k = 0; k < keyIndices.Length; k++)
        {
            hashes[k] = OfBoxed(row[keyIndices[k]], keySchema[k].Type);
        }

        return StableHash.Combine(hashes);
    }

    /// <summary>
    /// Stable partition hash over every column of a structural row (the whole-row
    /// key used by DISTINCT and by the table-input shard split). Equal rows hash
    /// identically, so they co-locate on one worker.
    /// </summary>
    private static int OfWholeRow(StructuralRow row, Schema schema)
    {
        if (schema.Count == 1)
        {
            return OfBoxed(row[0], schema[0].Type);
        }

        var hashes = new int[schema.Count];
        for (var i = 0; i < schema.Count; i++)
        {
            hashes[i] = OfBoxed(row[i], schema[i].Type);
        }

        return StableHash.Combine(hashes);
    }
}
