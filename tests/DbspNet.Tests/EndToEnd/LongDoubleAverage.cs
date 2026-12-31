// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Numerics;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// DuckDB 2.0.1's AVG over a 128-bit state, computed exactly for a C++ <c>long double</c> of p bits
/// (docs/design-hugeint.md). DuckDB keeps the AVG of an INTEGER, a BIGINT, a HUGEINT and a DECIMAL of 5 to 38 digits
/// as a HUGEINT sum and a count (<c>IntegerAverageOperationHugeint</c>, <c>HugeintAverageOperation</c>,
/// extension/core_functions/aggregate/algebraic/avg.cpp) and finalizes it as
/// <c>Hugeint::Cast&lt;long double&gt;(sum) / GetAverageDivident&lt;long double&gt;(count, bind_data)</c>, stored into a
/// DOUBLE. Each step is one IEEE rounding, half to even:
/// <list type="number">
/// <item><description>The sum to p bits: <c>CastBigintToFloating</c> casts the magnitude (<c>CastUhugeintToFloating</c>,
/// src/common/types/uhugeint.cpp) and puts the sign back. Where p &gt;= 64 the two 64-bit halves convert exactly and
/// their sum rounds once; where p = 53 the top 64 bits, every lower bit folded into the last, round as the whole value
/// does. Either way the exact sum rounded once.</description></item>
/// <item><description>The divisor: the count as a <c>long double</c> (p bits), times the bind data's scale, which is a
/// DOUBLE (<c>Hugeint::Cast&lt;double&gt;(10^s)</c>: 10^s rounded to 53 bits, exact up to 10^22), the product rounded to
/// p bits. An integer argument has no bind data; a DECIMAL's scale 0 multiplies by 1, which is the same.</description></item>
/// <item><description>The quotient, rounded to p bits.</description></item>
/// <item><description>The store into the DOUBLE: rounded to 53 bits, a second rounding where p &gt; 53.</description></item>
/// </list>
/// p is 53 where <c>long double</c> is a double (MSVC, so DuckDB on Windows; Apple's arm64), 64 for x87's extended
/// precision (GCC on x86-64 Linux), 113 for IEEE quad (GCC on AArch64 Linux). DbspNet computes every platform's AVG as
/// p = 53 (<see cref="DbspNet.Sql.TypeSystem.SqlDialect"/>), so the tests know DuckDB's value on another platform only
/// through this emulation; <see cref="PlatformPrecision"/> finds the p of the DuckDB the tests run against.
/// </summary>
internal static class LongDoubleAverage
{
    /// <summary>The widths of a <c>long double</c> DuckDB is built with: a double, x87's extended, IEEE quad.</summary>
    public static readonly int[] Precisions = [53, 64, 113];

    /// <summary>The value DuckDB's AVG gives for an exact <paramref name="sum"/> of mantissas, a
    /// <paramref name="count"/> (not 0) and a DECIMAL's <paramref name="scale"/> (0 for an integer), where its
    /// <c>long double</c> has <paramref name="precision"/> bits.</summary>
    public static double Mean(BigInteger sum, BigInteger count, int scale, int precision)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(precision);
        ArgumentOutOfRangeException.ThrowIfNegative(scale);
        if (count.Sign <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "an AVG over no rows is NULL");
        }

        var s = Round(sum, BigInteger.One, 0, precision);
        var n = Round(count, BigInteger.One, 0, precision);
        var tenToTheScale = Round(BigInteger.Pow(10, scale), BigInteger.One, 0, 53);
        var d = Round(n.Mantissa * tenToTheScale.Mantissa, BigInteger.One, n.Exponent + tenToTheScale.Exponent, precision);
        var q = Round(s.Mantissa, d.Mantissa, s.Exponent - d.Exponent, precision);
        return Round(q.Mantissa, BigInteger.One, q.Exponent, 53).ToDouble();
    }

    /// <summary>The p of the DuckDB the tests run against (DuckDB.NET's native library), found once by
    /// <see cref="Calibrate"/>.</summary>
    public static int PlatformPrecision => Calibrated.Value;

    private static readonly Lazy<int> Calibrated = new(() => Calibrate(sql =>
    {
        using var duck = new DuckDBConnection("Data Source=:memory:");
        duck.Open();
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToDouble(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }));

    /// <summary>The means the calibration asks DuckDB for: a DuckDB type and the values of one group. The two of
    /// DECIMAL(38,30) give three different DOUBLEs at p = 53, 64 and 113 (10^30 is no double, so the divisor rounds
    /// at 53 bits; where it does not, a sum rounded at 53 bits lies within an ulp of the midpoint the wider ones
    /// round from, and one of them agrees with it); the HUGEINT one separates 64 from 53 and 113, the DECIMAL(27,5)
    /// one 53 from 64 and 113 (both from upstream's Linux CI), the BIGINT one 53 from 64 and 113 through DuckDB's INT64
    /// state. The DECIMAL(9,3) one, the same at every p, checks the INT32 state.</summary>
    internal static readonly (string Type, int Scale, string[] Values)[] CalibrationCases =
    [
        ("DECIMAL(38,30)", 30, ["9026939.138239408152649526962580530869", "8409517.007094973490147286677901748062", "2536067.105837602998406616274930181110"]),
        ("DECIMAL(38,30)", 30, ["6565450.403128093228078372723125871380", "1998116.461907344037542478832460828435", "3751268.164165295454413930434052192262"]),
        ("HUGEINT", 0, ["18446744073709553664", "1152921573326323713"]),
        ("DECIMAL(27,5)", 5, ["964851007360079.90968", "964851007360079.90968"]),
        ("BIGINT", 0, ["6591927241283161845", "5404409356476829912", "8468643398868494170"]),
        ("DECIMAL(9,3)", 3, ["999999.999", "-0.001", "123456.789", "7.000"]),
    ];

    /// <summary>
    /// The p whose <see cref="Mean"/> reproduces every one of <see cref="CalibrationCases"/> as
    /// <paramref name="duckDbMean"/> computes it (a query giving one DOUBLE); an
    /// <see cref="InvalidOperationException"/> naming each value if no p does, or more than one.
    /// </summary>
    internal static int Calibrate(Func<string, double> duckDbMean)
    {
        var matching = new HashSet<int>(Precisions);
        var report = new List<string>();
        foreach (var (type, scale, values) in CalibrationCases)
        {
            // GROUP BY and nothing beside the AVG: DuckDB's avg function (its optimizer would rewrite a mean without
            // GROUP BY to SUM / COUNT).
            var rows = string.Join(", ", values.Select(v => $"(0, CAST('{v}' AS {type}))"));
            var duck = duckDbMean($"SELECT m FROM (SELECT g, AVG(x) AS m FROM (VALUES {rows}) AS c(g, x) GROUP BY g)");
            var sum = values.Aggregate(BigInteger.Zero, (acc, v) => acc + Mantissa(v, scale));
            var line = $"AVG of {values.Length} {type}: DuckDB {Show(duck)}";
            foreach (var p in Precisions)
            {
                var mean = Mean(sum, values.Length, scale, p);
                line += $", p{p} {Show(mean)}";
                if (BitConverter.DoubleToInt64Bits(mean) != BitConverter.DoubleToInt64Bits(duck))
                {
                    matching.Remove(p);
                }
            }

            report.Add(line);
        }

        return matching.Count == 1
            ? matching.Single()
            : throw new InvalidOperationException(
                $"DuckDB's AVG matches {(matching.Count == 0 ? "no" : "more than one")} long double width of {string.Join(", ", Precisions)} bits:\n  " +
                string.Join("\n  ", report));
    }

    /// <summary>The mantissa of a DECIMAL's text at <paramref name="scale"/> (an integer's for scale 0).</summary>
    internal static BigInteger Mantissa(string text, int scale)
    {
        var negative = text.StartsWith('-');
        var digits = negative ? text[1..] : text;
        var point = digits.IndexOf('.', StringComparison.Ordinal);
        var whole = point < 0 ? digits : digits[..point];
        var fraction = point < 0 ? string.Empty : digits[(point + 1)..];
        if (fraction.Length > scale)
        {
            throw new FormatException($"{text} has more than {scale} digits after the point");
        }

        var value = BigInteger.Parse(whole + fraction.PadRight(scale, '0'), NumberStyles.None, CultureInfo.InvariantCulture);
        return negative ? -value : value;
    }

    private static string Show(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// <paramref name="numerator"/> / <paramref name="denominator"/> × 2^<paramref name="exponent"/> (the denominator
    /// positive) rounded to <paramref name="precision"/> significant bits, half to even, with an unbounded exponent:
    /// DuckDB's sums, counts and means are far from the ends of every format's range.
    /// </summary>
    private static Binary Round(BigInteger numerator, BigInteger denominator, int exponent, int precision)
    {
        if (numerator.IsZero)
        {
            return new Binary(BigInteger.Zero, 0);
        }

        var negative = numerator.Sign < 0;
        var magnitude = BigInteger.Abs(numerator);
        var low = BigInteger.One << (precision - 1);
        var high = BigInteger.One << precision;

        // k such that low <= magnitude / denominator * 2^k < high.
        var k = precision - (int)(magnitude.GetBitLength() - denominator.GetBitLength());
        BigInteger scaledNumerator, scaledDenominator, quotient;
        while (true)
        {
            scaledNumerator = k >= 0 ? magnitude << k : magnitude;
            scaledDenominator = k >= 0 ? denominator : denominator << -k;
            quotient = BigInteger.DivRem(scaledNumerator, scaledDenominator, out _);
            if (quotient < low)
            {
                k++;
            }
            else if (quotient >= high)
            {
                k--;
            }
            else
            {
                break;
            }
        }

        var twiceRemainder = (scaledNumerator - (quotient * scaledDenominator)) << 1;
        if (twiceRemainder > scaledDenominator || (twiceRemainder == scaledDenominator && !quotient.IsEven))
        {
            quotient++;
        }

        if (quotient == high)
        {
            quotient >>= 1;
            k--;
        }

        return new Binary(negative ? -quotient : quotient, exponent - k);
    }

    /// <summary>Mantissa × 2^Exponent, exactly.</summary>
    private readonly record struct Binary(BigInteger Mantissa, int Exponent)
    {
        /// <summary>The value as a double: exact for a mantissa of at most 53 bits and a normal exponent.</summary>
        public double ToDouble()
        {
            if (BigInteger.Abs(Mantissa) >= BigInteger.One << 53)
            {
                throw new InvalidOperationException("not a 53-bit mantissa");
            }

            var value = Math.ScaleB((double)Mantissa, Exponent);
            return Mantissa.IsZero || (double.IsNormal(value) && Math.ScaleB(value, -Exponent) == (double)Mantissa)
                ? value
                : throw new InvalidOperationException($"{Mantissa} x 2^{Exponent} is not a normal double");
        }
    }
}
