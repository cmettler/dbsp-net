// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Numerics;
using CsCheck;
using DbspNet.Sql.Compiler;

namespace DbspNet.Tests.Sql;

/// <summary>
/// <see cref="ExactDoubleSum"/> against an independent reference: the exact sum as a
/// <see cref="BigInteger"/> in units of 2^−1074, written out as a decimal and rounded by
/// <see cref="double.Parse(string, IFormatProvider)"/> (correctly rounded, ties to even). And its point:
/// the bits do not depend on the order, the grouping, or what was added and retracted again.
/// </summary>
public class ExactDoubleSumTests
{
    private static readonly BigInteger Unit = BigInteger.Pow(5, 1074);

    /// <summary>A finite double in units of 2^−1074.</summary>
    private static BigInteger Scaled(double x)
    {
        var bits = BitConverter.DoubleToInt64Bits(x);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var mantissa = (long)((ulong)bits & 0xF_FFFF_FFFF_FFFFUL);
        BigInteger value = exponent == 0 ? mantissa : (mantissa | (1L << 52)) * BigInteger.Pow(2, exponent - 1);
        return bits < 0 ? -value : value;
    }

    /// <summary>The nearest double to <paramref name="units"/> · 2^−1074.</summary>
    private static double Reference(BigInteger units)
    {
        if (units.IsZero)
        {
            return 0.0;
        }

        // units · 2^−1074 = units · 5^1074 · 10^−1074.
        var digits = BigInteger.Abs(units * Unit).ToString(CultureInfo.InvariantCulture);
        var text = (units.Sign < 0 ? "-" : string.Empty) + digits + "e-1074";
        return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static double Sum(IEnumerable<(double X, long W)> terms)
    {
        var sum = new ExactDoubleSum();
        foreach (var (x, w) in terms)
        {
            sum.Add(x, w);
        }

        return sum.Result();
    }

    private static readonly Gen<double> GenFinite = Gen.Select(Gen.Long, Gen.Int[0, 9]).Select((bits, kind) =>
    {
        var d = BitConverter.Int64BitsToDouble(bits);
        return kind switch
        {
            // Mostly values near each other, where cancellation and rounding happen.
            < 5 => (bits % 2000) / 7.0,
            < 7 => (bits % 1_000_000_007) * 1e-300,
            _ => double.IsFinite(d) ? d : 1.0,
        };
    });

    [Fact]
    public void RandomTerms_EqualTheCorrectlyRoundedExactSum()
    {
        Gen.Select(GenFinite, Gen.Long[-5, 5]).Array[1, 30].Sample(terms =>
        {
            var exact = terms.Aggregate(BigInteger.Zero, (acc, t) => acc + (Scaled(t.Item1) * t.Item2));
            var expected = Reference(exact);
            var actual = Sum(terms);
            Assert.True(
                BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual) || (expected == 0 && actual == 0),
                $"expected {expected:R}, got {actual:R}");
        }, iter: 2000);
    }

    [Fact]
    public void TheResult_DoesNotDependOnOrderGroupingOrRetractions()
    {
        Gen.Select(GenFinite.Array[1, 20], Gen.Int.Array[20], GenFinite.Array[0, 10]).Sample((values, order, transient) =>
        {
            var once = Sum(values.Select(x => (x, 1L)));

            // Another order, with other values added and taken out again in between.
            var sum = new ExactDoubleSum();
            var permuted = values.Select((x, i) => (x, Key: order[i % order.Length])).OrderBy(e => e.Key).Select(e => e.x).ToArray();
            for (var i = 0; i < Math.Max(permuted.Length, transient.Length); i++)
            {
                if (i < transient.Length)
                {
                    sum.Add(transient[i], 3);
                }

                if (i < permuted.Length)
                {
                    sum.Add(permuted[i], 1);
                }
            }

            foreach (var t in transient)
            {
                sum.Add(t, -3);
            }

            Assert.Equal(BitConverter.DoubleToInt64Bits(once), BitConverter.DoubleToInt64Bits(sum.Result()));
        }, iter: 2000);
    }

    [Theory]
    [InlineData(1e20, 1.0, 1.0)]               // a running sum gives 0
    [InlineData(9007199254740992.0, 1.0, 9007199254740992.0)] // 2^53 + 1: a tie, to the even neighbour
    [InlineData(9007199254740992.0, 3.0, 9007199254740996.0)] // 2^53 + 3: a tie, to the even one above
    public void LargeAndSmall(double large, double small, double expected)
    {
        var sum = new ExactDoubleSum();
        sum.Add(large, 1);
        sum.Add(small, 1);
        if (large == 1e20)
        {
            sum.Add(large, -1);
        }

        Assert.Equal(expected, sum.Result());
    }

    [Fact]
    public void ManyTiny_AddUpExactly()
    {
        // 0.1 a million times, as a running sum drifts.
        var sum = new ExactDoubleSum();
        sum.Add(0.1, 1_000_000);
        Assert.Equal(Reference(Scaled(0.1) * 1_000_000), sum.Result());
        Assert.Equal(100000.0, sum.Result());
    }

    [Fact]
    public void Subnormals_AndTheLargestDouble()
    {
        Assert.Equal(double.Epsilon * 3, Sum([(double.Epsilon, 1), (double.Epsilon, 2)]));
        Assert.Equal(double.MaxValue, Sum([(double.MaxValue, 1)]));
        Assert.Equal(double.PositiveInfinity, Sum([(double.MaxValue, 2)]));
        Assert.Equal(double.MaxValue, Sum([(double.MaxValue, 2), (double.MaxValue, -1)]));
        Assert.Equal(-double.MaxValue, Sum([(double.MaxValue, long.MinValue), (double.MaxValue, long.MaxValue)]));
    }

    [Fact]
    public void Infinities_AndNaN_AreCountedAndCancel()
    {
        Assert.Equal(double.PositiveInfinity, Sum([(double.PositiveInfinity, 1), (5.0, 1)]));
        Assert.Equal(double.NegativeInfinity, Sum([(double.NegativeInfinity, 2)]));
        Assert.True(double.IsNaN(Sum([(double.PositiveInfinity, 1), (double.NegativeInfinity, 1)])));
        Assert.True(double.IsNaN(Sum([(double.NaN, 1), (5.0, 1)])));
        Assert.Equal(5.0, Sum([(double.PositiveInfinity, 1), (5.0, 1), (double.PositiveInfinity, -1)]));
        Assert.Equal(5.0, Sum([(double.NaN, 2), (5.0, 1), (double.NaN, -2)]));
        Assert.Equal(0.0, Sum([(0.0, 1), (-0.0, 1)]));
    }

    [Fact]
    public void AProduct_IsAddedExactly()
    {
        var unit = BigInteger.Pow(2, 1074);
        Gen.Select(GenFinite, Gen.Long[-3, 3]).Array[1, 10].Sample(terms =>
        {
            var sum = new ExactDoubleSum();
            var exact = BigInteger.Zero;
            foreach (var (x, w) in terms)
            {
                var y = x / 3;
                var product = x * y;
                if (!double.IsFinite(product) || (x != 0 && Math.Abs(product) < 1e-290))
                {
                    continue; // an overflowing or underflowing product is not split exactly
                }

                sum.AddProduct(x, y, w);
                var units = BigInteger.DivRem(Scaled(x) * Scaled(y), unit, out var remainder);
                Assert.True(remainder.IsZero);
                exact += units * w;
            }

            Assert.Equal(Reference(exact), sum.Result());
        }, iter: 1000);
    }
}
