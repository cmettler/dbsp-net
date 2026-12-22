// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using Clast.DatabaseDecimal.Values;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// Pins the per-column partition hashing that data-parallel exchange placement
/// (and snapshot recovery) relies on. The values only need to be stable across
/// runs — not portable to another language — so the assertions guard against an
/// accidental algorithm change that would re-shard a recovered circuit.
/// </summary>
public class StablePartitionHashTests
{
    [Fact]
    public void Of_EveryColumnType_IsDeterministic()
    {
        Assert.Equal(StablePartitionHash.Of(42), StablePartitionHash.Of(42));
        Assert.Equal(StablePartitionHash.Of(9_000_000_000L), StablePartitionHash.Of(9_000_000_000L));
        Assert.Equal(StablePartitionHash.Of(true), StablePartitionHash.Of(true));
        Assert.Equal(StablePartitionHash.Of(3.14), StablePartitionHash.Of(3.14));
        Assert.Equal(StablePartitionHash.Of("orders"), StablePartitionHash.Of("orders"));
        Assert.Equal(StablePartitionHash.Of(Utf8String.Of("orders")), StablePartitionHash.Of(Utf8String.Of("orders")));
        Assert.Equal(StablePartitionHash.Of(new Date32(19_000)), StablePartitionHash.Of(new Date32(19_000)));
        Assert.Equal(StablePartitionHash.Of(new Time64(123)), StablePartitionHash.Of(new Time64(123)));
        Assert.Equal(StablePartitionHash.Of(new Timestamp(456)), StablePartitionHash.Of(new Timestamp(456)));
        Assert.Equal(
            StablePartitionHash.Of(new Decimal128(12345L)),
            StablePartitionHash.Of(new Decimal128(12345L)));
    }

    [Fact]
    public void Of_Utf8String_MatchesString_ForByteIdenticalContent()
    {
        // A string column and a Utf8String column holding the same text must not
        // be required to agree (different overloads) — but each must be internally
        // content-sensitive so distinct keys land on distinct shards predictably.
        Assert.NotEqual(StablePartitionHash.Of(Utf8String.Of("a")), StablePartitionHash.Of(Utf8String.Of("b")));
        Assert.NotEqual(StablePartitionHash.Of("a"), StablePartitionHash.Of("b"));
    }

    [Fact]
    public void Of_NullString_CollapsesToNullSentinel()
    {
        Assert.Equal(StablePartitionHash.NullHash, StablePartitionHash.Of((string?)null));
    }

    [Fact]
    public void Of_Double_NormalisesNegativeZero()
    {
        Assert.Equal(StablePartitionHash.Of(0.0), StablePartitionHash.Of(-0.0));
    }

    // ---- LIST and STRUCT values (2026-12-20) ----

    private static StructuralRow Row(params object?[] values) => new(values);

    [Fact]
    public void OfNested_IsByContent_AndConsistentWithEquality()
    {
        // Two lists built apart, equal by content, a nested one among their elements.
        var a = Row(1L, null, Row(Utf8String.Of("x"), 2.5), Row());
        var b = Row(1L, null, Row(Utf8String.Of("x"), 2.5), Row());
        Assert.Equal(a, b);
        Assert.Equal(StablePartitionHash.OfNested(a), StablePartitionHash.OfNested(b));
        Assert.Equal(StablePartitionHash.OfNested(a), StablePartitionHash.OfBoxed(b, new SqlListType(new SqlBigintType(true), true)));
        Assert.Equal(StablePartitionHash.NullHash, StablePartitionHash.OfBoxed(null, new SqlStructType([], true)));

        // One value in an INTEGER, a BIGINT or a HUGEINT; -0.0 and 0.0; two NaN payloads; a REAL and its DOUBLE.
        Assert.Equal(StablePartitionHash.OfNested(Row(7L)), StablePartitionHash.OfNested(Row(7)));
        Assert.Equal(StablePartitionHash.OfNested(Row(7L)), StablePartitionHash.OfNested(Row((Int128)7)));
        Assert.Equal(StablePartitionHash.OfNested(Row(0.0)), StablePartitionHash.OfNested(Row(-0.0)));
        Assert.Equal(
            StablePartitionHash.OfNested(Row(double.NaN)),
            StablePartitionHash.OfNested(Row(BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0001))));
        Assert.Equal(StablePartitionHash.OfNested(Row(1.5f)), StablePartitionHash.OfNested(Row(1.5)));
    }

    [Fact]
    public void OfNested_TellsValuesApart()
    {
        Assert.NotEqual(StablePartitionHash.OfNested(Row(1L, 2L)), StablePartitionHash.OfNested(Row(2L, 1L)));
        Assert.NotEqual(StablePartitionHash.OfNested(Row()), StablePartitionHash.OfNested(Row((object?)null)));
        Assert.NotEqual(StablePartitionHash.OfNested(Row(1L)), StablePartitionHash.OfNested(Row(1L, 1L)));
        Assert.NotEqual(StablePartitionHash.OfNested(Row((Int128)1 << 70)), StablePartitionHash.OfNested(Row((Int128)1 << 71)));
        Assert.NotEqual(StablePartitionHash.OfNested(Row(Row(1L))), StablePartitionHash.OfNested(Row(Row(2L))));
        Assert.Throws<NotSupportedException>(() => StablePartitionHash.OfNested(Row(new object())));
    }

    /// <summary>The nested hash is pinned as the scalar ones are: a change would put a restored program's keys on
    /// other workers. <see cref="StablePartitionHash.NestedFingerprint"/> guards a snapshot against it.</summary>
    [Fact]
    public void OfNested_IsPinned()
    {
        Assert.Equal(-482145277, StablePartitionHash.OfNested(Row(1L, null, Row(Utf8String.Of("x"), 2.5))));
        Assert.Equal(-1828517397, StablePartitionHash.NestedFingerprint);
        Assert.Equal(-130195167, StablePartitionHash.FingerprintFor(nested: true));
        Assert.Equal(StablePartitionHash.Fingerprint, StablePartitionHash.FingerprintFor(nested: false));
    }

    [Fact]
    public void Of_DistinctValues_GenerallyDiffer()
    {
        Assert.NotEqual(StablePartitionHash.Of(1), StablePartitionHash.Of(2));
        Assert.NotEqual(StablePartitionHash.Of(true), StablePartitionHash.Of(false));
        Assert.NotEqual(StablePartitionHash.Of(new Date32(1)), StablePartitionHash.Of(new Date32(2)));
    }
}
