// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Numerics;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// The digits DuckDB 2.0.1 writes for a REAL (<c>duckdb_fmt::format("{}", v)</c>, the fmt library's version 6.1.2):
/// Grisu's shortest digits within the REAL's rounding interval, computed on the value read as a DOUBLE; where Grisu
/// cannot decide, fmt's fallback, which reads the value as a DOUBLE with a DOUBLE's rounding interval, so its digits
/// are the DOUBLE's shortest ones (<c>395609.125</c>, where the REAL's shortest are <c>395609.12</c>). The arithmetic
/// follows fmt's <c>format_float</c>, <c>grisu_gen_digits</c> and <c>grisu_shortest_handler</c> step by step, on
/// 64-bit integers. The cached powers of ten are computed as fmt's table is: 10^k for k = -348, -340, …, 340, each a
/// 64-bit significand rounded half up and a binary exponent.
/// </summary>
internal static class RealDigits
{
    private const ulong ImplicitBit = 1UL << 52;

    private static readonly ulong[] PowersOfTen = Powers();

    private static readonly (ulong F, int E)[] CachedPowers = Cached();

    /// <summary>The text of a REAL's digits and exponent (<c>395609125E-3</c>), with its sign, for the layout of
    /// <see cref="FloatText"/>; finite and not zero.</summary>
    public static string Text(float value)
    {
        var magnitude = Math.Abs(value);
        var sign = value < 0 ? "-" : "";
        if (TryGrisu(magnitude, out var digits, out var exponent))
        {
            return sign + digits + "E" + exponent.ToString(CultureInfo.InvariantCulture);
        }

        // fmt's fallback_format reads the value as a DOUBLE: the DOUBLE's shortest digits.
        return sign + ((double)magnitude).ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>Grisu's shortest digits of a positive REAL with its rounding interval, or false where Grisu cannot
    /// decide.</summary>
    internal static bool TryGrisu(float value, out string digits, out int exponent)
    {
        // fp::assign of the value as a DOUBLE.
        var u = BitConverter.DoubleToUInt64Bits(value);
        var f = u & (ImplicitBit - 1);
        var biased = (int)((u >> 52) & 0x7FF);
        if (biased != 0)
        {
            f += ImplicitBit;
        }
        else
        {
            biased = 1;
        }

        var e = biased - 1023 - 52;

        // fp::assign_float_with_boundaries: the REAL's half ulp around it.
        const int minNormalE = -125 - 53;
        var halfUlp = 1UL << (53 - 24 - 1);
        if (minNormalE > e)
        {
            halfUlp <<= minNormalE - e;
        }

        var upper = Normalize(f + halfUlp, e);
        var lowerF = f - (halfUlp >> (f == ImplicitBit && e > minNormalE ? 1 : 0));
        lowerF <<= e - upper.E;

        var v = Normalize(f, e);
        const int minExp = -60;
        var cached = CachedPower(minExp - (v.E + 64), out var cachedExp10);
        v = (Multiply(v.F, cached.F), v.E + cached.E + 64);
        var lower = Multiply(lowerF, cached.F) - 1;
        var high = Multiply(upper.F, cached.F) + 1;
        var diff = high - v.F;

        var buffer = new char[24];
        var size = 0;
        var ok = GenerateDigits(high, v.E, high - lower, diff, buffer, ref size, out var exp);
        digits = new string(buffer, 0, size);
        exponent = exp - cachedExp10;
        return ok;
    }

    /// <summary>grisu_gen_digits with the shortest handler: true when it is done, false on its error.</summary>
    private static bool GenerateDigits(ulong f, int e, ulong error, ulong diff, char[] buffer, ref int size, out int exp)
    {
        var shift = -e;
        var one = 1UL << shift;
        var integral = (uint)(f >> shift);
        var fractional = f & (one - 1);
        exp = CountDigits(integral);
        do
        {
            uint divisor = exp switch
            {
                10 => 1000000000,
                9 => 100000000,
                8 => 10000000,
                7 => 1000000,
                6 => 100000,
                5 => 10000,
                4 => 1000,
                3 => 100,
                2 => 10,
                _ => 1,
            };
            var digit = integral / divisor;
            integral %= divisor;
            --exp;
            var remainder = ((ulong)integral << shift) + fractional;
            var result = OnDigit((char)('0' + digit), PowersOfTen[exp] << shift, remainder, error, exp, true, diff, buffer, ref size);
            if (result is not null)
            {
                return result.Value;
            }
        }
        while (exp > 0);

        while (true)
        {
            fractional *= 10;
            error *= 10;
            var digit = (char)('0' + (char)(fractional >> shift));
            fractional &= one - 1;
            --exp;
            var result = OnDigit(digit, one, fractional, error, exp, false, diff, buffer, ref size);
            if (result is not null)
            {
                return result.Value;
            }
        }
    }

    /// <summary>grisu_shortest_handler::on_digit (Grisu's round_weed): null for more digits, true when done, false
    /// on an error.</summary>
    private static bool? OnDigit(char digit, ulong divisor, ulong remainder, ulong error, int exp, bool integral, ulong diff, char[] buffer, ref int size)
    {
        buffer[size++] = digit;
        if (remainder >= error)
        {
            return null;
        }

        var unit = integral ? 1UL : PowersOfTen[-exp];
        var up = (diff - 1) * unit;
        while (remainder < up && error - remainder >= divisor
            && (remainder + divisor < up || up - remainder >= remainder + divisor - up))
        {
            --buffer[size - 1];
            remainder += divisor;
        }

        var down = (diff + 1) * unit;
        if (remainder < down && error - remainder >= divisor
            && (remainder + divisor < down || down - remainder > remainder + divisor - down))
        {
            return false;
        }

        return 2 * unit <= remainder && remainder <= error - (4 * unit);
    }

    /// <summary>fmt's normalize&lt;0&gt;: the significand shifted so its top bit is set.</summary>
    private static (ulong F, int E) Normalize(ulong f, int e)
    {
        while ((f & ImplicitBit) == 0)
        {
            f <<= 1;
            e--;
        }

        const int offset = 64 - 52 - 1;
        return (f << offset, e - offset);
    }

    /// <summary>lhs · rhs / 2^64, rounded half up.</summary>
    private static ulong Multiply(ulong lhs, ulong rhs)
    {
        var product = (UInt128)lhs * rhs;
        var f = (ulong)(product >> 64);
        return ((ulong)product & (1UL << 63)) != 0 ? f + 1 : f;
    }

    /// <summary>fmt's get_cached_power: a power of ten whose binary exponent lies in [minExponent, minExponent + 28].</summary>
    private static (ulong F, int E) CachedPower(int minExponent, out int pow10Exponent)
    {
        const long oneOverLog2Of10 = 0x4d104d42;
        var index = (int)((((long)(minExponent + 64 - 1) * oneOverLog2Of10) + ((1L << 32) - 1)) >> 32);
        const int firstDecimalExponent = -348;
        const int step = 8;
        index = ((index - firstDecimalExponent - 1) / step) + 1;
        pow10Exponent = firstDecimalExponent + (index * step);
        return CachedPowers[index];
    }

    private static int CountDigits(uint n)
    {
        var count = 1;
        while (n >= 10)
        {
            n /= 10;
            count++;
        }

        return count;
    }

    private static ulong[] Powers()
    {
        var powers = new ulong[20];
        powers[0] = 1;
        for (var i = 1; i < powers.Length; i++)
        {
            powers[i] = powers[i - 1] * 10;
        }

        return powers;
    }

    /// <summary>10^k for k = -348, -340, …, 340 as fmt's table holds them: the 64-bit significand of 10^k · 2^-e
    /// rounded half up, e chosen so its top bit is set.</summary>
    private static (ulong F, int E)[] Cached()
    {
        var powers = new (ulong F, int E)[87];
        for (var i = 0; i < powers.Length; i++)
        {
            var k = -348 + (8 * i);
            BigInteger numerator = k >= 0 ? BigInteger.Pow(10, k) : BigInteger.One;
            BigInteger denominator = k >= 0 ? BigInteger.One : BigInteger.Pow(10, -k);

            // The binary exponent e with 2^63 <= 10^k / 2^e < 2^64.
            var e = (int)(numerator.GetBitLength() - denominator.GetBitLength()) - 64;
            while (true)
            {
                var (n, d) = e >= 0 ? (numerator, denominator << e) : (numerator << -e, denominator);
                var q = BigInteger.DivRem(n, d, out var r);
                if (q >= BigInteger.One << 64)
                {
                    e++;
                    continue;
                }

                if (q < BigInteger.One << 63)
                {
                    e--;
                    continue;
                }

                // Rounded half up (a carry to 2^64 does not happen for these powers).
                if (r * 2 >= d)
                {
                    q += 1;
                }

                powers[i] = ((ulong)q, e);
                break;
            }
        }

        return powers;
    }
}
