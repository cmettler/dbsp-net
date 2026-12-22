// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Numerics;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// The exact sum of doubles, each times an integer weight, rounded once to the nearest double (ties
/// to even) when it is read. Addition in it is exact, so it is associative and commutative and a
/// retraction cancels exactly: the result depends only on the multiset added, not on the order or the
/// grouping of the additions, nor on what was added and taken out again. A running double sum depends
/// on all three, in the last bits or entirely (<c>1e20 + 1 − 1e20</c> is 0).
/// </summary>
/// <remarks>
/// <para>A finite double is <c>m · 2^(s − 1074)</c> with an integer <c>m &lt; 2^53</c> and
/// <c>0 ≤ s ≤ 2045</c>; times a weight <c>|w| ≤ 2^63</c> it is an integer of at most 2161 bits in units
/// of <c>2^−1074</c>, the smallest subnormal. Positive and negative terms are summed apart in two
/// fixed-point accumulators of 36 limbs (2304 bits), so an addition only carries and touches three
/// limbs or a few more; they would overflow only after about 2^140 additions of the largest term.
/// Their difference is rounded when the sum is read.</para>
/// <para>Infinities and NaN are counted by weight beside it: a NaN, or both infinities, make the sum
/// NaN; one infinity makes it that infinity; counts that cancel make it finite again. The exact sum
/// of finite values can still exceed the double range, and then it rounds to an infinity. A zero sum
/// is +0.</para>
/// </remarks>
internal sealed class ExactDoubleSum
{
    private const int Limbs = 36;

    private readonly ulong[] _positive = new ulong[Limbs];
    private readonly ulong[] _negative = new ulong[Limbs];
    private long _positiveInfinity;
    private long _negativeInfinity;
    private long _nan;

    /// <summary>Adds <paramref name="x"/> times <paramref name="weight"/>, exactly.</summary>
    public void Add(double x, long weight)
    {
        if (weight == 0 || x == 0)
        {
            return;
        }

        if (!double.IsFinite(x))
        {
            if (double.IsNaN(x))
            {
                _nan += weight;
            }
            else if (x > 0)
            {
                _positiveInfinity += weight;
            }
            else
            {
                _negativeInfinity += weight;
            }

            return;
        }

        var bits = BitConverter.DoubleToInt64Bits(x);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var mantissa = (ulong)bits & 0xF_FFFF_FFFF_FFFFUL;
        var shift = 0;
        if (exponent != 0)
        {
            mantissa |= 1UL << 52;
            shift = exponent - 1;
        }

        var magnitude = weight < 0 ? (ulong)(-(weight + 1)) + 1 : (ulong)weight;
        var term = (UInt128)mantissa * magnitude;
        AddShifted((bits < 0) != (weight < 0) ? _negative : _positive, term, shift);
    }

    /// <summary>
    /// Adds <paramref name="x"/> · <paramref name="y"/> times <paramref name="weight"/>: the product as
    /// its rounded value and its rounding error (a fused multiply-add gives the error exactly unless
    /// the product underflows), so a sum of squares is a function of the values alone.
    /// </summary>
    public void AddProduct(double x, double y, long weight)
    {
        var product = x * y;
        Add(product, weight);
        if (double.IsFinite(product))
        {
            Add(Math.FusedMultiplyAdd(x, y, -product), weight);
        }
    }

    /// <summary>The exact sum in units of 2^−1074, or null when an infinity or a NaN is counted.</summary>
    public BigInteger? Exact() =>
        _nan != 0 || _positiveInfinity != 0 || _negativeInfinity != 0 ? null : Big(_positive) - Big(_negative);

    private static BigInteger Big(ulong[] limbs)
    {
        var bytes = new byte[(Limbs * 8) + 1]; // a zero top byte: non-negative
        for (var i = 0; i < Limbs; i++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 8, 8), limbs[i]);
        }

        return new BigInteger(bytes);
    }

    /// <summary>
    /// <paramref name="numerator"/> / <paramref name="denominator"/> · 2^<paramref name="exponent"/>, for a numerator
    /// of at least 0 and a positive denominator, rounded once to the nearest double, ties to even (a subnormal at
    /// its own unit; past the largest double, infinity).
    /// </summary>
    public static double RatioToDouble(BigInteger numerator, BigInteger denominator, int exponent)
    {
        if (numerator.IsZero)
        {
            return 0.0;
        }

        // A quotient of at least 55 bits, its remainder kept as a sticky bit.
        var shift = (int)(55 - (numerator.GetBitLength() - denominator.GetBitLength()));
        var quotient = shift >= 0
            ? BigInteger.DivRem(numerator << shift, denominator, out var remainder)
            : BigInteger.DivRem(numerator, denominator << -shift, out remainder);
        var unitOfQuotient = exponent - shift;
        var leading = (int)quotient.GetBitLength() - 1 + unitOfQuotient;
        if (leading > 1023)
        {
            return double.PositiveInfinity;
        }

        // The double's unit for this value: 52 bits below the leading one, but not below the smallest subnormal.
        var unit = Math.Max(leading - 52, -1074);
        var drop = unit - unitOfQuotient;
        var significand = quotient >> drop;
        var rest = quotient - (significand << drop);
        var half = BigInteger.One << (drop - 1);
        if (rest > half || (rest == half && (!remainder.IsZero || !significand.IsEven)))
        {
            significand += 1;
        }

        return Math.ScaleB((double)significand, unit);
    }

    /// <summary>The sum, rounded to the nearest double, ties to even.</summary>
    public double Result()
    {
        if (_nan != 0 || (_positiveInfinity != 0 && _negativeInfinity != 0))
        {
            return double.NaN;
        }

        if (_positiveInfinity != 0)
        {
            return _positiveInfinity > 0 ? double.PositiveInfinity : double.NegativeInfinity;
        }

        if (_negativeInfinity != 0)
        {
            return _negativeInfinity > 0 ? double.NegativeInfinity : double.PositiveInfinity;
        }

        // The difference, and its sign: subtract the smaller magnitude from the larger.
        var compare = CompareMagnitude(_positive, _negative);
        if (compare == 0)
        {
            return 0.0;
        }

        var difference = new ulong[Limbs];
        var (larger, smaller) = compare > 0 ? (_positive, _negative) : (_negative, _positive);
        ulong borrow = 0;
        for (var i = 0; i < Limbs; i++)
        {
            var a = larger[i];
            var b = smaller[i];
            var d = a - b - borrow;
            borrow = (a < b || (a == b && borrow != 0)) ? 1UL : 0UL;
            difference[i] = d;
        }

        var value = Round(difference);
        return compare > 0 ? value : -value;
    }

    private static void AddShifted(ulong[] accumulator, UInt128 term, int shift)
    {
        var limb = shift >> 6;
        var offset = shift & 63;
        var low = (ulong)term;
        var high = (ulong)(term >> 64);
        ulong w0, w1, w2;
        if (offset == 0)
        {
            (w0, w1, w2) = (low, high, 0UL);
        }
        else
        {
            w0 = low << offset;
            w1 = (low >> (64 - offset)) | (high << offset);
            w2 = high >> (64 - offset);
        }

        var carry = AddLimb(accumulator, limb, w0, 0);
        carry = AddLimb(accumulator, limb + 1, w1, carry);
        carry = AddLimb(accumulator, limb + 2, w2, carry);
        for (var i = limb + 3; carry != 0; i++)
        {
            if (i == Limbs)
            {
                throw new OverflowException("an exact double sum exceeded its accumulator");
            }

            carry = AddLimb(accumulator, i, 0, carry);
        }
    }

    private static ulong AddLimb(ulong[] accumulator, int i, ulong value, ulong carry)
    {
        var sum = accumulator[i] + value;
        var carryOut = sum < value ? 1UL : 0UL;
        var withCarry = sum + carry;
        if (withCarry < carry)
        {
            carryOut = 1;
        }

        accumulator[i] = withCarry;
        return carryOut;
    }

    private static int CompareMagnitude(ulong[] a, ulong[] b)
    {
        for (var i = Limbs - 1; i >= 0; i--)
        {
            if (a[i] != b[i])
            {
                return a[i] > b[i] ? 1 : -1;
            }
        }

        return 0;
    }

    /// <summary>A positive fixed-point magnitude in units of 2^−1074, rounded to a double.</summary>
    private static double Round(ulong[] magnitude)
    {
        var top = Limbs - 1;
        while (magnitude[top] == 0)
        {
            top--;
        }

        var highestBit = (top * 64) + 63 - BitOperations.LeadingZeroCount(magnitude[top]);
        if (highestBit < 53)
        {
            // Fewer than 54 bits: exact, a subnormal or the smallest normal binade.
            return Math.ScaleB(magnitude[0], -1074);
        }

        // The 53 bits from the highest down, the next bit (half) and whether any below it is set.
        var shift = highestBit - 52;
        var significand = Bits(magnitude, shift) & ((1UL << 53) - 1);
        var half = Bit(magnitude, shift - 1);
        var sticky = AnyBelow(magnitude, shift - 1);
        if (half && (sticky || (significand & 1) == 1))
        {
            significand++;
            if (significand == 1UL << 53)
            {
                significand >>= 1;
                shift++;
            }
        }

        return Math.ScaleB(significand, shift - 1074);
    }

    // The 64 bits starting at bit `start`.
    private static ulong Bits(ulong[] magnitude, int start)
    {
        var limb = start >> 6;
        var offset = start & 63;
        var value = magnitude[limb] >> offset;
        if (offset != 0 && limb + 1 < Limbs)
        {
            value |= magnitude[limb + 1] << (64 - offset);
        }

        return value;
    }

    private static bool Bit(ulong[] magnitude, int index) => ((magnitude[index >> 6] >> (index & 63)) & 1) != 0;

    private static bool AnyBelow(ulong[] magnitude, int index)
    {
        var limb = index >> 6;
        if ((magnitude[limb] & ((1UL << (index & 63)) - 1)) != 0)
        {
            return true;
        }

        for (var i = limb - 1; i >= 0; i--)
        {
            if (magnitude[i] != 0)
            {
                return true;
            }
        }

        return false;
    }
}
