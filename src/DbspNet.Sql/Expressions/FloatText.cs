// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// DOUBLE and REAL as text, the way Feldera writes them (<c>cast_to_s_fp</c>, the ryu crate's
/// <c>Buffer::format</c>): the shortest digits that read back as the same value, laid out as
/// <c>3.0</c>, <c>0.5</c>, <c>0.0001</c>, <c>12340000000.0</c>, <c>1e300</c>, <c>1.5e-7</c>; and
/// <c>NaN</c>, <c>inf</c>, <c>-inf</c>. Plain notation runs to 16 integer digits for a DOUBLE and 13
/// for a REAL, and down to 0.00001 for a DOUBLE and 0.000001 for a REAL (ryu's <c>format64</c> and
/// <c>format32</c>); past that it switches to an exponent, which has no <c>+</c> sign.
/// -0.0 is written as 0.0 (<see cref="SqlCasts.CanonicalZero(double)"/>): row equality makes them one value.
/// Under <see cref="DbspNet.Sql.TypeSystem.SqlDialect.DuckDb"/> the layout is DuckDB's instead (<see cref="FormatDuckDb(double, Span{byte})"/>).
/// </summary>
internal static class FloatText
{
    /// <summary>Enough for any DOUBLE: sign, 17 digits, point, padding zeros to 16 integer digits, "e-324".</summary>
    public const int MaxLength = 32;

    public static int Format(double v, Span<byte> dest) => Format(SqlCasts.CanonicalZero(v), double.IsNaN(v), double.IsInfinity(v), dest, 16, -5, duckDb: false);

    public static int Format(float v, Span<byte> dest) => Format(SqlCasts.CanonicalZero(v), float.IsNaN(v), float.IsInfinity(v), dest, 13, -6, duckDb: false);

    /// <summary>
    /// A DOUBLE as DuckDB 2.0.1 writes it (<c>duckdb_fmt::format("{}", v)</c>): the same shortest digits, plain
    /// from 0.0001 to below 10^16 (<c>3.0</c>, <c>0.0001</c>, <c>1000000000000000.0</c>), else with an exponent
    /// that has a sign and at least two digits (<c>1e-05</c>, <c>1e+16</c>, <c>1.5e-07</c>); <c>nan</c>,
    /// <c>inf</c>, <c>-inf</c>. Unlike DuckDB, -0.0 is written as 0.0 and a NaN never as -nan: row equality
    /// makes each one value.
    /// </summary>
    public static int FormatDuckDb(double v, Span<byte> dest) => Format(SqlCasts.CanonicalZero(v), double.IsNaN(v), double.IsInfinity(v), dest, 16, -4, duckDb: true);

    /// <summary>A REAL as DuckDB writes it: fmt 6.1.2's digits for it (<see cref="RealDigits"/>: the shortest, but
    /// the DOUBLE's where fmt's Grisu cannot decide, <c>395609.125</c>), laid out as a DOUBLE's.</summary>
    public static int FormatDuckDb(float v, Span<byte> dest)
    {
        var canonical = SqlCasts.CanonicalZero(v);
        var finite = float.IsFinite(v) && canonical != 0;
        return Format(canonical, float.IsNaN(v), float.IsInfinity(v), dest, 16, -4, duckDb: true, finite ? RealDigits.Text(canonical) : null);
    }

    public static string ToText(double v)
    {
        Span<byte> buf = stackalloc byte[MaxLength];
        return System.Text.Encoding.ASCII.GetString(buf[..Format(v, buf)]);
    }

    public static string ToText(float v)
    {
        Span<byte> buf = stackalloc byte[MaxLength];
        return System.Text.Encoding.ASCII.GetString(buf[..Format(v, buf)]);
    }

    private static int Format<T>(T canonical, bool nan, bool infinite, Span<byte> dest, int plainDigits, int smallExclusive, bool duckDb, string? digitsText = null)
        where T : ISpanFormattable, IComparable<T>
    {
        if (nan)
        {
            return Copy(duckDb ? "nan"u8 : "NaN"u8, dest);
        }

        var negative = canonical.CompareTo(default!) < 0;
        if (infinite)
        {
            return Copy(negative ? "-inf"u8 : "inf"u8, dest);
        }

        // .NET's default (round-trip) format already gives the shortest digits that read back as the
        // same value, as ryu does; only the layout differs (1E+300, 1E-07, 123456789).
        Span<char> text = stackalloc char[40];
        int n;
        if (digitsText is not null)
        {
            digitsText.AsSpan().CopyTo(text);
            n = digitsText.Length;
        }
        else if (!canonical.TryFormat(text, out n, "R", CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException("float text overflowed its buffer");
        }

        text = text[..n];
        if (negative)
        {
            text = text[1..];
        }

        var e = text.IndexOf('E');
        var exponent = e < 0 ? 0 : int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? text : text[..e];

        // digits × 10^k, with the digits' leading and trailing zeros removed.
        Span<char> digits = stackalloc char[mantissa.Length];
        var length = 0;
        var point = -1;
        foreach (var ch in mantissa)
        {
            if (ch == '.')
            {
                point = length;
            }
            else
            {
                digits[length++] = ch;
            }
        }

        var k = (point < 0 ? 0 : point - length) + exponent;
        var start = 0;
        while (start < length - 1 && digits[start] == '0')
        {
            start++;
        }

        while (length - 1 > start && digits[length - 1] == '0')
        {
            length--;
            k++;
        }

        digits = digits[start..length];
        var pos = 0;
        if (negative)
        {
            dest[pos++] = (byte)'-';
        }

        if (digits is ['0'])
        {
            return pos + Copy("0.0"u8, dest[pos..]);
        }

        var len = digits.Length;
        var kk = len + k; // 10^(kk-1) <= |v| < 10^kk
        if (k >= 0 && kk <= plainDigits)
        {
            // 1234e7 -> 12340000000.0
            pos += Ascii(digits, dest[pos..]);
            for (var i = 0; i < k; i++)
            {
                dest[pos++] = (byte)'0';
            }

            return pos + Copy(".0"u8, dest[pos..]);
        }

        if (kk > 0 && kk <= plainDigits)
        {
            // 1234e-2 -> 12.34
            pos += Ascii(digits[..kk], dest[pos..]);
            dest[pos++] = (byte)'.';
            return pos + Ascii(digits[kk..], dest[pos..]);
        }

        if (kk > smallExclusive && kk <= 0)
        {
            // 1234e-6 -> 0.001234
            pos += Copy("0."u8, dest[pos..]);
            for (var i = 0; i < -kk; i++)
            {
                dest[pos++] = (byte)'0';
            }

            return pos + Ascii(digits, dest[pos..]);
        }

        // 1e30, 1234e30 -> 1.234e33
        dest[pos++] = (byte)digits[0];
        if (len > 1)
        {
            dest[pos++] = (byte)'.';
            pos += Ascii(digits[1..], dest[pos..]);
        }

        dest[pos++] = (byte)'e';
        if (duckDb)
        {
            // fmt's exponent: a sign, then at least two digits.
            dest[pos++] = (byte)(kk - 1 < 0 ? '-' : '+');
            return pos + Ascii(Math.Abs(kk - 1).ToString("00", CultureInfo.InvariantCulture), dest[pos..]);
        }

        return pos + Ascii((kk - 1).ToString(CultureInfo.InvariantCulture), dest[pos..]);
    }

    private static int Copy(ReadOnlySpan<byte> s, Span<byte> dest)
    {
        s.CopyTo(dest);
        return s.Length;
    }

    private static int Ascii(ReadOnlySpan<char> s, Span<byte> dest)
    {
        for (var i = 0; i < s.Length; i++)
        {
            dest[i] = (byte)s[i];
        }

        return s.Length;
    }
}
