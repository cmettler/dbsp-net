// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Buffers.Binary;
using System.Linq.Expressions;
using Clast.DatabaseDecimal.Values;
using DbspNet.Core.Collections;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// <c>hash(value, …)</c>, DuckDB 2.0.1's (2026-12-20, docs/design-hugeint.md "DuckDB's hash"): its bits for every
/// value DbspNet has, computed as DuckDB computes them (<see cref="DuckDbHash"/>). DuckDB's result is a UBIGINT,
/// which DbspNet does not have; DbspNet's is a HUGEINT holding the same unsigned value, 0 to 2^64 - 1, so
/// <c>hash(x) // 2</c>, <c>hash(x) % n</c>, a comparison and the text of it are DuckDB's (Logica's
/// <c>Fingerprint</c> is <c>CAST(hash(CAST(x AS string)) // CAST(2 AS ubigint) AS BIGINT)</c>). A BIGINT of the same
/// bits would be negative for half the values, and a DECIMAL would divide as a DECIMAL. Never NULL: DuckDB hashes a
/// NULL to a constant.
/// </summary>
internal sealed class HashFunction : IScalarFunction
{
    public string Name => "hash";

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count == 0)
        {
            throw new ResolveException("HASH takes at least one value");
        }

        foreach (var a in args)
        {
            if (!DuckDbHash.Hashes(a.Type))
            {
                throw new ResolveException($"HASH does not hash a value of type {a.Type.Display}");
            }
        }

        return new ResolvedFunctionCall(Name, args, new SqlHugeintType(false));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(DuckDbHash).GetMethod(nameof(DuckDbHash.Apply))!,
            Expression.NewArrayInit(typeof(object), BuiltinScalarFunctions.CompileArgs(fn, buildArg)),
            Expression.Constant(fn.Arguments.Select(a => a.Type).ToArray()));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>
/// DuckDB 2.0.1's hash of a value (<c>src/common/types/hash.cpp</c>, <c>src/common/vector_operations/vector_hash.cpp</c>,
/// <c>DataChunk::Hash</c>): its type decides how, as DuckDB's physical type does.
/// <list type="bullet">
/// <item><description>An integer of 32 bits or less (INTEGER, and so SMALLINT and TINYINT, which DbspNet holds as
/// INTEGER; BOOLEAN; DATE, its days): <c>MurmurHash64</c> of its bits as an unsigned 32-bit integer; one of 64 bits
/// (BIGINT; TIME and TIMESTAMP, their microseconds) of its bits; a HUGEINT the hash of its low half XOR that of its
/// high half. So a negative INTEGER and the same BIGINT hash apart.</description></item>
/// <item><description>A REAL or DOUBLE by its bits, -0.0 as 0.0 and every NaN as the quiet NaN; a DECIMAL by its
/// unscaled value in its storage width: 16 or 32 bits up to precision 9, 64 bits up to 18, else 128.</description></item>
/// <item><description>A VARCHAR by its UTF-8 bytes, eight at a time; an INTERVAL normalized (microseconds carried into
/// days, days into months of 30), the hashes of its days, months and microseconds XORed.</description></item>
/// <item><description>NULL is <see cref="NullHash"/>. A STRUCT is its fields: the first one's hash, each other one
/// combined into it (<see cref="Combine(ulong, ulong)"/>); a NULL struct as one whose fields are NULL. A LIST is its
/// first element's hash with each other one combined in; an empty or NULL list is <see cref="NullHash"/>.</description></item>
/// <item><description>Several values: the first one's hash, each other one combined in as a struct's field is; a
/// STRUCT among them adds its fields one by one, a LIST its elements, and an empty or NULL list nothing.</description></item>
/// </list>
/// </summary>
internal static class DuckDbHash
{
    /// <summary>DuckDB's hash of NULL (<c>HashOp::NULL_HASH</c>).</summary>
    public const ulong NullHash = 0xbf58476d1ce4e5b9UL;

    private const ulong Multiplier = 0xd6e8feb86659fd93UL;

    /// <summary>The bits of C++'s <c>quiet_NaN()</c>, which DuckDB hashes every NaN as (not .NET's NaN constants,
    /// whose sign bit is set).</summary>
    private const uint QuietNaNSingle = 0x7FC0_0000U;

    private const ulong QuietNaNDouble = 0x7FF8_0000_0000_0000UL;

    /// <summary>The hash of a struct with no fields (DuckDB's arbitrary constant; DbspNet has no such value).</summary>
    private const ulong EmptyStructHash = 0x9e3779b97f4a7c15UL;

    /// <summary>Whether <c>hash</c> takes a value of <paramref name="type"/>.</summary>
    public static bool Hashes(SqlType type) => type switch
    {
        SqlNullType or SqlIntegerType or SqlBigintType or SqlHugeintType or SqlBooleanType or SqlRealType or SqlDoubleType
            or SqlDecimalType or SqlVarcharType or SqlDateType or SqlTimeType or SqlTimestampType or SqlIntervalType => true,
        SqlListType l => Hashes(l.Element),
        SqlStructType s => s.Fields.All(f => Hashes(f.Type)),
        _ => false,
    };

    /// <summary><c>hash(values…)</c> of values of <paramref name="types"/>, as a HUGEINT.</summary>
    public static object Apply(object?[] values, SqlType[] types)
    {
        var h = First(values[0], types[0]);
        for (var i = 1; i < values.Length; i++)
        {
            h = CombineInto(h, values[i], types[i]);
        }

        return (Int128)h;
    }

    /// <summary>DuckDB's <c>MurmurHash64</c>.</summary>
    public static ulong Murmur(ulong x)
    {
        x ^= x >> 32;
        x *= Multiplier;
        x ^= x >> 32;
        x *= Multiplier;
        x ^= x >> 32;
        return x;
    }

    /// <summary>DuckDB's <c>CombineHashScalar</c>: the hash so far, mixed, XOR the next one.</summary>
    public static ulong Combine(ulong a, ulong b)
    {
        a ^= a >> 32;
        a *= Multiplier;
        return a ^ b;
    }

    /// <summary>The hash of a value on its own (a first argument, a list's element): DuckDB's <c>Hash</c> of a
    /// vector.</summary>
    private static ulong First(object? value, SqlType type)
    {
        switch (type)
        {
            case SqlStructType s:
            {
                if (s.Fields.Count == 0)
                {
                    return EmptyStructHash;
                }

                var row = value as StructuralRow;
                var h = First(row?[0], s.Fields[0].Type);
                for (var i = 1; i < s.Fields.Count; i++)
                {
                    h = CombineInto(h, row?[i], s.Fields[i].Type);
                }

                return h;
            }

            case SqlListType l:
            {
                if (value is not StructuralRow list || list.Count == 0)
                {
                    return NullHash;
                }

                var h = First(list[0], l.Element);
                for (var i = 1; i < list.Count; i++)
                {
                    h = Combine(h, First(list[i], l.Element));
                }

                return h;
            }

            default:
                return value is null ? NullHash : OfScalar(value, type);
        }
    }

    /// <summary>A value combined into the hash so far: DuckDB's <c>CombineHash</c> of a vector. A STRUCT's fields
    /// and a LIST's elements are combined one by one; an empty or NULL list adds nothing.</summary>
    private static ulong CombineInto(ulong h, object? value, SqlType type)
    {
        switch (type)
        {
            case SqlStructType s:
            {
                var row = value as StructuralRow;
                for (var i = 0; i < s.Fields.Count; i++)
                {
                    h = CombineInto(h, row?[i], s.Fields[i].Type);
                }

                return h;
            }

            case SqlListType l:
            {
                if (value is StructuralRow list)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        h = Combine(h, First(list[i], l.Element));
                    }
                }

                return h;
            }

            default:
                return Combine(h, value is null ? NullHash : OfScalar(value, type));
        }
    }

    private static ulong OfScalar(object value, SqlType type) => unchecked(value switch
    {
        int i => Murmur((uint)i),
        long l => Murmur((ulong)l),
        Int128 h => Murmur((ulong)h) ^ Murmur((ulong)(h >> 64)),
        bool b => Murmur(b ? 1UL : 0UL),
        float f => Murmur(f == 0f ? 0U : float.IsNaN(f) ? QuietNaNSingle : BitConverter.SingleToUInt32Bits(f)),
        double d => Murmur(d == 0.0 ? 0UL : double.IsNaN(d) ? QuietNaNDouble : BitConverter.DoubleToUInt64Bits(d)),
        Decimal128 m => ((SqlDecimalType)type).Precision switch
        {
            <= 9 => Murmur((uint)(int)m.Mantissa),
            <= 18 => Murmur((ulong)(long)m.Mantissa),
            _ => Murmur((ulong)m.Mantissa) ^ Murmur((ulong)(m.Mantissa >> 64)),
        },
        Utf8String s => OfBytes(s.Span),
        Date32 d => Murmur((uint)d.Days),
        Time64 t => Murmur((ulong)t.Microseconds),
        Timestamp t => Murmur((ulong)t.Microseconds),
        Interval iv => OfInterval(iv),
        _ => throw new InvalidOperationException($"HASH of a {value.GetType().Name} as {type.Display}"),
    });

    /// <summary>DuckDB's <c>HashBytes</c>: a seed of the length, each 8 bytes (little-endian, the last ones padded with
    /// zeros) mixed in, then <see cref="Murmur"/>.</summary>
    public static ulong OfBytes(ReadOnlySpan<byte> bytes)
    {
        var h = 0xe17a1465UL ^ ((ulong)bytes.Length * 0xc6a4a7935bd1e995UL);
        var i = 0;
        for (; i + 8 <= bytes.Length; i += 8)
        {
            h ^= BinaryPrimitives.ReadUInt64LittleEndian(bytes[i..]);
            h *= Multiplier;
        }

        if (i < bytes.Length)
        {
            Span<byte> rest = stackalloc byte[8];
            rest.Clear();
            bytes[i..].CopyTo(rest);
            h ^= BinaryPrimitives.ReadUInt64LittleEndian(rest);
            h *= Multiplier;
        }

        return Murmur(h);
    }

    /// <summary>An INTERVAL as DuckDB hashes one (<c>interval_t::Normalize</c>): DbspNet's months and microseconds,
    /// whole days of the microseconds carried into days and whole 30 days into months, the remainders never
    /// negative.</summary>
    private static ulong OfInterval(Interval value)
    {
        var micros = value.Micros;
        var carryDays = micros / Interval.MicrosPerDay;
        micros -= carryDays * Interval.MicrosPerDay;
        if (micros < 0)
        {
            carryDays--;
            micros += Interval.MicrosPerDay;
        }

        var days = carryDays;
        var carryMonths = days / 30;
        days -= carryMonths * 30;
        if (days < 0)
        {
            carryMonths--;
            days += 30;
        }

        var months = value.Months + carryMonths;
        return unchecked(Murmur((ulong)days) ^ Murmur((ulong)months) ^ Murmur((ulong)micros));
    }
}
