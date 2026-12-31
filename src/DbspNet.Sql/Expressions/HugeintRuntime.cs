// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Numerics;
using Clast.DatabaseDecimal.Values;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// HUGEINT (<see cref="SqlHugeintType"/>, an <see cref="Int128"/>) arithmetic, casts and text, with DuckDB
/// 2.0.1's results: arithmetic raises on overflow, a cast range-checks, a DOUBLE rounds half to even, a text
/// is read as BIGINT's is in the dialect. Called from the structural expression compiler, the aggregates and
/// the boundaries; the typed compiler leaves every HUGEINT expression to the structural path
/// (docs/design-hugeint.md). The errors are <see cref="OverflowException"/>, <see cref="DivideByZeroException"/>
/// and <see cref="FormatException"/>, the data errors of docs/design-data-errors.md.
/// </summary>
internal static class HugeintRuntime
{
    /// <summary>2^127 as a double: the first value past the HUGEINT range (the last below it is exact).</summary>
    private const double Limit = 170141183460469231731687303715884105728.0;

    public static Int128 Add(Int128 a, Int128 b)
    {
        var r = a + b;
        return ((a ^ r) & (b ^ r)) < 0 ? throw Overflow("addition", a, "+", b) : r;
    }

    public static Int128 Subtract(Int128 a, Int128 b)
    {
        var r = a - b;
        return ((a ^ b) & (a ^ r)) < 0 ? throw Overflow("subtraction", a, "-", b) : r;
    }

    public static Int128 Multiply(Int128 a, Int128 b)
    {
        try
        {
            return checked(a * b);
        }
        catch (OverflowException)
        {
            throw Overflow("multiplication", a, "*", b);
        }
    }

    /// <summary>The quotient truncated toward zero, as BIGINT's: a zero divisor is a
    /// <see cref="DivideByZeroException"/>, the one quotient past the range an <see cref="OverflowException"/>.</summary>
    public static Int128 Divide(Int128 a, Int128 b)
    {
        if (b == 0)
        {
            throw new DivideByZeroException();
        }

        return b == -1 && a == Int128.MinValue
            ? throw new OverflowException($"Overflow in division of {a} / {b}")
            : a / b;
    }

    /// <summary>The remainder, of the dividend's sign, as BIGINT's: a zero divisor is a
    /// <see cref="DivideByZeroException"/>, and MIN % -1 an <see cref="OverflowException"/>, as a BIGINT's
    /// is in .NET (DuckDB gives 0).</summary>
    public static Int128 Modulo(Int128 a, Int128 b)
    {
        if (b == 0)
        {
            throw new DivideByZeroException();
        }

        return b == -1 && a == Int128.MinValue
            ? throw new OverflowException($"Overflow in modulo of {a} % {b}")
            : a % b;
    }

    /// <summary>The remainder of a HUGEINT and a DECIMAL of scale 0 (either way round), a DECIMAL(38, 0), exact in
    /// every HUGEINT, 39 digits included, as DuckDB's: its magnitude is below the decimal's. A zero divisor is a
    /// <see cref="DivideByZeroException"/>; MIN % -1 is 0, as in DuckDB.</summary>
    public static Decimal128 RemainderAsDecimal(Int128 a, Int128 b) =>
        b == 0 ? throw new DivideByZeroException() : new(b == -1 ? 0 : a % b);

    public static Int128 Negate(Int128 v) =>
        v == Int128.MinValue ? throw new OverflowException("Overflow in negation of numeric value!") : -v;

    public static Int128 Abs(Int128 v) =>
        v == Int128.MinValue ? throw new OverflowException($"Overflow on abs({v})") : Int128.Abs(v);

    public static Int128 Sign(Int128 v) => Int128.Sign(v);

    // ---- casts ----

    public static Int128 FromInt32(int v) => v;

    public static Int128 FromInt64(long v) => v;

    /// <summary>A DOUBLE rounded half to even (DuckDB: 2.5 is 2, 3.5 is 4), range-checked; NaN and the
    /// infinities are out of range. The value is the double's own: 1e30 is 1000000000000000019884624838656.</summary>
    public static Int128 FromDouble(double v)
    {
        var r = Math.Round(v, MidpointRounding.ToEven);
        return r >= -Limit && r < Limit
            ? (Int128)r
            : throw new OverflowException(
                $"Type DOUBLE with value {v.ToString("R", CultureInfo.InvariantCulture)} can't be cast because the value is out of range for the destination type INT128");
    }

    public static Int128 FromSingle(float v) => FromDouble(v);

    public static int ToInt32(Int128 v) =>
        v >= int.MinValue && v <= int.MaxValue ? (int)v : throw OutOfRange(v, "INT32");

    public static long ToInt64(Int128 v) =>
        v >= long.MinValue && v <= long.MaxValue ? (long)v : throw OutOfRange(v, "INT64");

    /// <summary>The nearest DOUBLE, ties to even, as DuckDB's.</summary>
    public static double ToDouble(Int128 v) => Nearest(v, 53);

    /// <summary>The nearest REAL, rounded once (not through a DOUBLE, which would round twice), as DuckDB's.</summary>
    public static float ToSingle(Int128 v) => (float)Nearest(v, 24);

    /// <summary>The value of <paramref name="v"/> rounded to <paramref name="bits"/> significant bits, ties to even,
    /// as a double (exact: at most 53 bits, an exponent below 128).</summary>
    private static double Nearest(Int128 v, int bits)
    {
        var negative = v < 0;
        var magnitude = negative ? (UInt128)(-(v + 1)) + 1 : (UInt128)v;
        var drop = 128 - (int)UInt128.LeadingZeroCount(magnitude) - bits;
        double result;
        if (drop <= 0)
        {
            result = (ulong)magnitude;
        }
        else
        {
            var kept = magnitude >> drop;
            var rest = magnitude - (kept << drop);
            var half = (UInt128)1 << (drop - 1);
            if (rest > half || (rest == half && (kept & 1) == 1))
            {
                kept++;
            }

            result = Math.ScaleB((ulong)kept, drop);
        }

        return negative ? -result : result;
    }

    public static bool ToBoolean(Int128 v) => v != 0;

    public static Int128 FromBoolean(bool v) => v ? 1 : 0;

    /// <summary>A DECIMAL rounded half away from zero (DuckDB: 2.5 is 3, -2.5 is -3). Every DECIMAL(38, s)
    /// fits.</summary>
    public static Int128 FromDecimal(Decimal128 value, int scale) =>
        Clast.DatabaseDecimal.Arithmetic.ScaleHelper.Rescale128(value.Mantissa, scale, 0, Clast.DatabaseDecimal.DecimalRounding.HalfUp);

    /// <summary>A HUGEINT as a DECIMAL of scale 0 (its mantissa), for decimal arithmetic and casts, which check
    /// the precision.</summary>
    public static Decimal128 ToDecimal(Int128 v) => new(v);

    /// <summary>The decimal digits, a minus sign before a negative value: DuckDB's text, in every dialect.</summary>
    public static Utf8String ToUtf8(Int128 v)
    {
        Span<byte> bytes = stackalloc byte[48];
        if (!v.TryFormat(bytes, out var written, default, CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException("an Int128 is at most 40 bytes of text");
        }

        return Utf8String.FromBytes(bytes[..written].ToArray());
    }

    public static string ToText(Int128 v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// <c>CAST(VARCHAR AS HUGEINT)</c> as the DuckDB and default dialects read an integer's text (BIGINT's rule,
    /// <c>SqlCasts.ParseInt64</c>): whitespace around a sign, digits, a fraction and an exponent, rounded half away
    /// from zero (<c>'12.5'</c> is 13, <c>'1e3'</c> 1000, <c>'-2.5'</c> -3). A value past the range is an
    /// <see cref="OverflowException"/>, anything else a <see cref="FormatException"/>.
    /// </summary>
    public static Int128 ParseUtf8(Utf8String s) =>
        Int128.TryParse(s.Span, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : ParseRounded(s.ToStringDecoded());

    /// <summary><c>CAST(VARCHAR AS HUGEINT)</c> under <see cref="SqlDialect.Feldera"/>: as its BIGINT, an optionally
    /// signed run of digits with ASCII whitespace and control characters around it.</summary>
    public static Int128 ParseUtf8Strict(Utf8String s)
    {
        var b = s.Span;
        var start = 0;
        var end = b.Length;
        while (start < end && b[start] <= 0x20) start++;
        while (end > start && b[end - 1] <= 0x20) end--;
        var text = b[start..end];
        var negative = false;
        if (text.Length > 0 && text[0] is (byte)'+' or (byte)'-')
        {
            negative = text[0] == (byte)'-';
            text = text[1..];
        }

        if (text.Length == 0)
        {
            throw new FormatException("invalid integer input");
        }

        BigInteger value = 0;
        foreach (var d in text)
        {
            if (d is < (byte)'0' or > (byte)'9')
            {
                throw new FormatException("invalid integer input");
            }

            value = (value * 10) + (d - '0');
        }

        return Narrow(negative ? -value : value, s);
    }

    private static Int128 ParseRounded(string source)
    {
        var text = source.Trim();
        if (text.Length == 0) throw new FormatException("empty integer input");
        var negative = text[0] == '-';
        if (text[0] is '-' or '+') text = text[1..];
        var exponent = 0;
        var e = text.IndexOfAny(['e', 'E']);
        if (e >= 0)
        {
            // As the BIGINT reader: a signed 16-bit exponent.
            if (!short.TryParse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedExponent))
                throw new FormatException("invalid or excessive integer exponent");
            exponent = parsedExponent;
            text = text[..e];
        }

        var dot = text.IndexOf('.');
        if (dot != text.LastIndexOf('.')) throw new FormatException("invalid integer input");
        var digits = text.Replace(".", "");
        if (digits.Length == 0 || digits.Any(c => c is < '0' or > '9'))
            throw new FormatException("invalid integer input");
        var significant = digits.TrimStart('0');
        var point = (long)(dot < 0 ? text.Length : dot) + exponent - (digits.Length - significant.Length);
        if (significant.Length == 0 || point < 0) return 0;
        if (point > 39) throw new OverflowException($"'{source}' is out of range for HUGEINT");

        // The exact decimal digits, rounded half away from zero: no DOUBLE or DECIMAL in between.
        var whole = point == 0 ? "0" : point >= significant.Length
            ? significant + new string('0', (int)point - significant.Length)
            : significant[..(int)point];
        var value = BigInteger.Parse(whole, CultureInfo.InvariantCulture);
        if (point < significant.Length && significant[(int)point] >= '5') value++;
        return Narrow(negative ? -value : value, source);
    }

    private static Int128 Narrow(BigInteger value, object text) =>
        value >= (BigInteger)Int128.MinValue && value <= (BigInteger)Int128.MaxValue
            ? (Int128)value
            : throw new OverflowException($"'{text}' is out of range for HUGEINT");

    /// <summary>A numeric value of any SQL numeric CLR type but DECIMAL as a DOUBLE: <see cref="Convert"/>'s, which
    /// <see cref="Int128"/> (not <see cref="IConvertible"/>) does not take.</summary>
    public static double NumericToDouble(object v) =>
        v is Int128 h ? ToDouble(h) : Convert.ToDouble(v, CultureInfo.InvariantCulture);

    /// <summary>An INTEGER, BIGINT or HUGEINT value as an <see cref="Int128"/>.</summary>
    public static Int128 IntegerToInt128(object v) => v switch
    {
        Int128 h => h,
        long l => l,
        int i => i,
        _ => throw new InvalidCastException($"{v.GetType().Name} is not an integer value"),
    };

    private static OverflowException Overflow(string what, Int128 a, string op, Int128 b) =>
        new($"Overflow in {what} of INT128 ({a} {op} {b})!");

    private static OverflowException OutOfRange(Int128 v, string target) =>
        new($"Type INT128 with value {v} can't be cast because the value is out of range for the destination type {target}");
}

/// <summary>
/// The exact accumulator of a HUGEINT <c>SUM</c> and <c>AVG</c>: values times their weights added in
/// <see cref="Int256"/>, so the result depends only on the rows (a value near 2^127 times a weight near 2^63 is
/// near 2^190), and checked once, at the result: past the HUGEINT range it is DuckDB's
/// "Overflow in HUGEINT addition", whatever order the rows came in (where DuckDB's own running sum raises when a
/// partial sum leaves the range).
/// </summary>
internal static class HugeintSum
{
    /// <summary><paramref name="acc"/> + <paramref name="v"/> × <paramref name="w"/>, exact.</summary>
    public static Int256 Add(Int256 acc, Int128 v, long w) => acc + ((Int256)v * w);

    /// <summary>The SUM's HUGEINT value; an <see cref="OverflowException"/> if it doesn't fit.</summary>
    public static Int128 Result(Int256 acc)
    {
        var narrowed = (Int128)acc;
        return (Int256)narrowed == acc
            ? narrowed
            : throw new OverflowException($"Overflow in HUGEINT addition: the sum is past the HUGEINT range");
    }
}
