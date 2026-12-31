// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using System.Text;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// <c>printf(format, args…)</c>, DuckDB 2.0.1's C-style formatting (its fork of fmt's printf,
/// <c>third_party/fmt/include/fmt/printf.h</c>). The arguments pass as DuckDB passes them: an integer as a BIGINT,
/// a DECIMAL or REAL as a DOUBLE, a VARCHAR and a BOOLEAN as they are, a DATE, TIME, TIMESTAMP or INTERVAL as its
/// text; a LIST or a STRUCT is refused (DbspNet has no cast of one to text). The result is NULL when the format or
/// an argument is NULL. The formatting is <see cref="Printf"/>'s.
/// </summary>
internal sealed class PrintfFunction : IScalarFunction
{
    public string Name => "printf";

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count < 1)
        {
            throw new ResolveException("PRINTF takes a format and the values it formats");
        }

        if (args[0].Type is not (SqlVarcharType or SqlNullType))
        {
            throw new ResolveException("PRINTF's format must be a VARCHAR");
        }

        var cast = new List<ResolvedExpression>(args.Count) { BuiltinScalarFunctions.MaybeCast(args[0], new SqlVarcharType(null, args[0].Type.Nullable)) };
        foreach (var a in args.Skip(1))
        {
            cast.Add(a.Type switch
            {
                SqlIntegerType or SqlBigintType => BuiltinScalarFunctions.MaybeCast(a, new SqlBigintType(a.Type.Nullable)),
                // An integer of 128 bits, as fmt formats DuckDB's HUGEINT.
                SqlHugeintType => a,
                SqlDecimalType or SqlRealType or SqlDoubleType => BuiltinScalarFunctions.MaybeCast(a, new SqlDoubleType(a.Type.Nullable)),
                SqlVarcharType or SqlBooleanType => a,
                SqlNullType or SqlDateType or SqlTimeType or SqlTimestampType or SqlIntervalType =>
                    BuiltinScalarFunctions.MaybeCast(a, new SqlVarcharType(null, a.Type.Nullable)),
                _ => throw new ResolveException($"PRINTF does not format a value of type {a.Type.Display}"),
            });
        }

        return new ResolvedFunctionCall(Name, cast, new SqlVarcharType(null, BuiltinScalarFunctions.AnyNullable(args)));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(Printf).GetMethod(nameof(Printf.Apply))!,
            Expression.NewArrayInit(typeof(object), BuiltinScalarFunctions.CompileArgs(fn, buildArg)));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>
/// DuckDB's printf over the values <see cref="PrintfFunction"/> passes (a <see cref="long"/>, an <see cref="Int128"/>
/// (a HUGEINT, an integer of 128 bits), a <see cref="double"/>, a <see cref="Utf8String"/> or a <see cref="bool"/>), its parser ported as it is and its formatting as measured on
/// DuckDB 2.0.1. A specification is <c>%[n$][flags][width][.precision][length]type</c>:
/// <list type="bullet">
/// <item><description>flags <c>-</c> (left), <c>+</c> and space (the sign; the last one counts), <c>#</c>, <c>0</c>
/// (zeros between the sign or prefix and the digits of a number, whatever <c>-</c> says; ignored for text), and
/// <c>,</c> <c>'</c> <c>_</c> (a separator between thousands; an integer is then written in decimal whatever its
/// type). A width that starts with 0 is the 0 flag and the width, and ends the flags. <c>%.d</c> (a point without a
/// precision) separates thousands by points. Width and precision may be <c>*</c> (the next argument; a negative
/// width aligns left, a negative precision is 0). Arguments are taken in order or by <c>n$</c>, not both. A number
/// written in the format (an index, a width, a precision), a width whose magnitude, and a precision whose value,
/// is past the 32-bit <c>int</c> is an error, <c>number is too big</c>, as in fmt (2026-12-20).</description></item>
/// <item><description>length <c>hh</c> and <c>h</c> narrow an integer to 8 and 16 bits (signed for <c>d i</c>,
/// else unsigned); <c>l ll j z t</c> narrow a signed type (<c>d i</c>) to 64 bits and leave an unsigned one the
/// integer's own width, as fmt's <c>long long</c> conversion does in DuckDB (DbspNet reads <c>l</c> as a 64-bit
/// <c>long</c>, as DuckDB on Linux and macOS does; on Windows DuckDB's is 32 bits); <c>L</c> converts nothing, so
/// an unsigned type writes a negative integer with its sign (<c>%Lx</c> of -1 is <c>-1</c>). They change only a
/// HUGEINT, but <c>L</c>, which changes a negative BIGINT too.</description></item>
/// <item><description>an integer (a boolean is 1 or 0 for any type but <c>s</c>): <c>d i n</c> decimal, <c>u</c>
/// and <c>x X o b B</c> of its unsigned value in its width (64 bits for a BIGINT, 128 for a HUGEINT) (<c>#</c> adds <c>0x 0X 0 0b 0B</c>, not to 0), <c>c</c> the
/// character of its low byte (below 128 here; right-aligned, as DuckDB's). A precision is a least number of
/// digits; a sign applies in every radix.</description></item>
/// <item><description>a double: <c>f F e E g G</c> rounded once from its binary value, ties to even (<c>#</c> keeps
/// <c>g</c>'s zeros and <c>f</c>'s point, not <c>e</c>'s); <c>a A</c> in hexadecimal, 13 digits unless a precision
/// says otherwise, a rounding carry left in the leading digit (<c>0x2.0p+0</c>); <c>inf</c> and <c>nan</c> (upper
/// case for upper-case types), padded with the 0 flag's zeros on the right, as DuckDB's are.</description></item>
/// <item><description>a string: <c>s</c>; a precision cuts it, a width pads it, both in code points.</description></item>
/// </list>
/// Another type for the value is an error with DuckDB's message (<c>Invalid type specifier "d" for formatting a
/// value of type float</c>), as are a missing argument and mixed argument indexing. Two departures: a NaN is never
/// written <c>-nan</c> (DuckDB writes the sign of a computed one; DbspNet holds all NaNs as one value), and
/// <c>g</c> with a precision of 0 rounds to one significant digit as C does (DuckDB's fmt gives 2.5 for
/// <c>%.0g</c> of 2.5), laid out as DuckDB lays it (<c>%.0g</c> of 1234.5 is 1000).
/// </summary>
internal static class Printf
{
    /// <summary>The formatted string of <c>(format, args…)</c>; NULL when any of them is NULL.</summary>
    public static object? Apply(object?[] values)
    {
        foreach (var v in values)
        {
            if (v is null)
            {
                return null;
            }
        }

        return Utf8String.Of(Format(((Utf8String)values[0]!).ToStringDecoded(), values.AsSpan(1).ToArray()!));
    }

    private enum Align
    {
        Right,
        Left,
        Numeric,
    }

    private sealed class Spec
    {
        public Align Align = Align.Right;
        public char Fill = ' ';
        public int Width;
        public int Precision = -1;
        public char Sign; // '+', ' ', or '\0' for none
        public bool Alt;
        public char Thousands;
        public char Type;
    }

    /// <summary>The arguments as fmt's context takes them: in order, or by index, never both.</summary>
    private sealed class Arguments(object[] values)
    {
        private int _next;
        private bool? _manual;

        public object Next()
        {
            if (_manual == true)
            {
                throw new FormatException("cannot switch from manual to automatic argument indexing");
            }

            _manual = false;
            return At(_next++);
        }

        public object Numbered(int oneBased)
        {
            if (_manual == false)
            {
                throw new FormatException("cannot switch from automatic to manual argument indexing");
            }

            _manual = true;
            return At(oneBased - 1);
        }

        private object At(int index) => index < values.Length
            ? values[index]
            : throw new FormatException($"Argument index \"{index}\" out of range");
    }

    public static string Format(string format, object[] values)
    {
        var args = new Arguments(values);
        var sb = new StringBuilder(format.Length + 16);
        var i = 0;
        while (i < format.Length)
        {
            var c = format[i++];
            if (c != '%')
            {
                sb.Append(c);
                continue;
            }

            if (i < format.Length && format[i] == '%')
            {
                sb.Append('%');
                i++;
                continue;
            }

            if (i == format.Length)
            {
                throw TypeError('%', args.Next());
            }

            var spec = new Spec();
            var index = ParseHeader(format, ref i, spec, args);
            if (index == 0)
            {
                throw new FormatException("argument index out of range");
            }

            var emptyPrecision = false;
            if (i < format.Length && format[i] == '.')
            {
                i++;
                var p = i < format.Length ? format[i] : '\0';
                if (char.IsAsciiDigit(p))
                {
                    spec.Precision = ReadNumber(format, ref i);
                }
                else if (p == '*')
                {
                    // fmt's printf_precision_handler: an int, a negative one 0.
                    i++;
                    var n = Star(args.Next(), "precision");
                    spec.Precision = n < int.MinValue || n > int.MaxValue ? throw TooBig() : Math.Max((int)n, 0);
                }
                else
                {
                    spec.Precision = 0;
                    emptyPrecision = true;
                }
            }

            var value = index < 0 ? args.Next() : args.Numbered(index);
            if (spec.Alt && value is long or Int128 or bool && Integer(value, 'd') == 0)
            {
                spec.Alt = false;
            }

            if (spec.Fill == '0')
            {
                if (value is long or Int128 or double or bool)
                {
                    spec.Align = Align.Numeric;
                }
                else
                {
                    spec.Fill = ' ';
                }
            }

            // The length: hh and h narrow an integer, l ll j z t make it a long long, L converts nothing.
            var length = IntLength.None;
            if (i < format.Length)
            {
                var next = i + 1 < format.Length ? format[i + 1] : '\0';
                switch (format[i])
                {
                    case 'h' when next == 'h':
                        length = IntLength.Char;
                        i += 2;
                        break;
                    case 'h':
                        length = IntLength.Short;
                        i++;
                        break;
                    case 'l' when next == 'l':
                        length = IntLength.LongLong;
                        i += 2;
                        break;
                    case 'l' or 'j' or 'z' or 't':
                        length = IntLength.LongLong;
                        i++;
                        break;
                    case 'L':
                        length = IntLength.Unconverted;
                        i++;
                        break;
                }
            }

            if (i == format.Length)
            {
                throw new FormatException("invalid format string");
            }

            spec.Type = format[i++];
            if (value is bool b && spec.Type != 's')
            {
                value = b ? 1L : 0L;
            }

            if (spec.Type == 'd' && emptyPrecision)
            {
                spec.Thousands = '.';
            }

            sb.Append(value switch
            {
                long n => FormatInteger(n, length, 64, spec),
                Int128 n => FormatInteger(n, length, 128, spec),
                double d => FormatDouble(d, spec),
                _ => FormatText(value, spec),
            });
        }

        return sb.ToString();
    }

    /// <summary>fmt's <c>parse_header</c>: an argument index (<c>n$</c>), or a width that may start with the 0
    /// flag and then ends the header; else flags and a width (digits or <c>*</c>).</summary>
    private static int ParseHeader(string format, ref int i, Spec spec, Arguments args)
    {
        var index = -1;
        if (i < format.Length && char.IsAsciiDigit(format[i]))
        {
            var first = format[i];
            var value = ReadNumber(format, ref i);
            if (i < format.Length && format[i] == '$')
            {
                i++;
                index = value;
            }
            else
            {
                if (first == '0')
                {
                    spec.Fill = '0';
                }

                if (value != 0)
                {
                    spec.Width = value;
                    return index;
                }
            }
        }

        for (; i < format.Length; i++)
        {
            var flag = format[i];
            if (flag == '-')
            {
                spec.Align = Align.Left;
            }
            else if (flag is '+' or ' ')
            {
                spec.Sign = flag;
            }
            else if (flag == '0')
            {
                spec.Fill = '0';
            }
            else if (flag == '#')
            {
                spec.Alt = true;
            }
            else if (flag is ',' or '\'' or '_')
            {
                spec.Thousands = flag;
            }
            else
            {
                break;
            }
        }

        if (i < format.Length)
        {
            if (char.IsAsciiDigit(format[i]))
            {
                spec.Width = ReadNumber(format, ref i);
            }
            else if (format[i] == '*')
            {
                // fmt's printf_width_handler: a negative width aligns left; its magnitude is an int.
                i++;
                var w = Star(args.Next(), "width");
                if (w < 0)
                {
                    spec.Align = Align.Left;
                }

                spec.Width = w < -int.MaxValue || w > int.MaxValue ? throw TooBig() : (int)Int128.Abs(w);
            }
        }

        return index;
    }

    /// <summary>fmt's <c>parse_nonnegative_int</c>: digits, an int.</summary>
    private static int ReadNumber(string s, ref int i)
    {
        long n = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            n = (n * 10) + (s[i++] - '0');
            if (n > int.MaxValue)
            {
                throw TooBig();
            }
        }

        return (int)n;
    }

    private static FormatException TooBig() => new("number is too big");

    /// <summary>A <c>*</c> width's or precision's argument, exactly.</summary>
    private static Int128 Star(object value, string what) => value switch
    {
        long l => l,
        Int128 h => h,
        bool b => b ? 1 : 0,
        _ => throw new FormatException(what + " is not integer"),
    };

    private static string Kind(object value) => value switch
    {
        long or Int128 => "int",
        double => "float",
        bool => "bool",
        _ => "string",
    };

    private static FormatException TypeError(char type, object value) =>
        new($"Invalid type specifier \"{type}\" for formatting a value of type {Kind(value)}");

    private static long Integer(object value, char type) => value switch
    {
        long l => l,
        Int128 h => (long)Int128.Clamp(h, long.MinValue, long.MaxValue),
        bool b => b ? 1 : 0,
        _ => throw TypeError(type, value),
    };

    // ---- integers ----

    /// <summary>A length modifier's conversion of an integer, as fmt's printf makes it in DuckDB.</summary>
    private enum IntLength
    {
        /// <summary>None: the integer in its own width.</summary>
        None,

        /// <summary><c>hh</c>: 8 bits.</summary>
        Char,

        /// <summary><c>h</c>: 16 bits.</summary>
        Short,

        /// <summary><c>l ll j z t</c>: a signed type 64 bits, an unsigned one the integer's own width.</summary>
        LongLong,

        /// <summary><c>L</c>: no conversion; an unsigned type writes a negative value with its sign.</summary>
        Unconverted,
    }

    /// <param name="length">The length modifier's conversion.</param>
    /// <param name="width">The integer's own width: 64 (a BIGINT) or 128 (a HUGEINT), which fixes its two's
    /// complement for an unsigned type.</param>
    private static string FormatInteger(Int128 value, IntLength length, int width, Spec spec)
    {
        var type = spec.Type;
        var signed = type is 'd' or 'i';
        var bits = length switch
        {
            IntLength.Char => 8,
            IntLength.Short => 16,
            IntLength.LongLong when signed => 64,
            _ => width,
        };
        var (signedValue, unsignedBits) = bits switch
        {
            8 => ((Int128)(sbyte)value, (UInt128)(byte)value),
            16 => ((Int128)(short)value, (UInt128)(ushort)value),
            64 => ((Int128)(long)value, (UInt128)(ulong)(long)value),
            _ => (value, (UInt128)value),
        };
        var withSign = signed || length == IntLength.Unconverted;
        var negative = withSign && signedValue < 0;
        // -MIN wraps to MIN, whose bits are its magnitude, 2^127.
        var magnitude = !withSign ? unsignedBits : negative ? (UInt128)(-signedValue) : (UInt128)signedValue;

        if (type == 'c')
        {
            var code = (byte)unsignedBits;
            if (code >= 128)
            {
                throw new FormatException($"printf's %c writes a character code below 128, not {code}");
            }

            // DuckDB's: right-aligned whatever '-' says, no sign, the 0 flag's zeros kept.
            return Pad(((char)code).ToString(), 1, spec.Width, Align.Right, spec.Align == Align.Numeric ? '0' : ' ');
        }

        var prefix = negative ? "-" : spec.Sign == '\0' ? "" : spec.Sign.ToString();
        string digits;
        if (spec.Thousands != '\0' || type is 'd' or 'i' or 'u' or 'n')
        {
            digits = magnitude.ToString(CultureInfo.InvariantCulture);
            if (spec.Thousands != '\0')
            {
                digits = Grouped(digits, spec.Thousands);
            }
        }
        else
        {
            switch (type)
            {
                case 'x' or 'X':
                    digits = magnitude.ToString(type == 'x' ? "x" : "X", CultureInfo.InvariantCulture);
                    prefix += spec.Alt ? "0" + type : "";
                    break;
                case 'b' or 'B':
                    digits = magnitude.ToString("b", CultureInfo.InvariantCulture);
                    prefix += spec.Alt ? "0" + type : "";
                    break;
                case 'o':
                    digits = Octal(magnitude);
                    if (spec.Alt && spec.Precision <= digits.Length && magnitude != 0)
                    {
                        prefix += "0";
                    }

                    break;
                default:
                    throw TypeError(type, value);
            }
        }

        return Number(prefix, digits, spec);
    }

    private static string Octal(UInt128 value)
    {
        if (value == 0)
        {
            return "0";
        }

        var digits = new StringBuilder(43);
        for (; value != 0; value >>= 3)
        {
            digits.Insert(0, (char)('0' + (int)(value & 7)));
        }

        return digits.ToString();
    }

    /// <summary>fmt's <c>write_int</c>: under the 0 flag zeros between the prefix and the digits up to the width;
    /// else zeros up to the precision; then the width, in spaces.</summary>
    private static string Number(string prefix, string digits, Spec spec)
    {
        if (spec.Align == Align.Numeric)
        {
            var zeros = Math.Max(0, spec.Width - prefix.Length - digits.Length);
            return prefix + new string('0', zeros) + digits;
        }

        if (spec.Precision > digits.Length && spec.Type is not ('f' or 'F' or 'e' or 'E' or 'g' or 'G' or 'a' or 'A'))
        {
            digits = new string('0', spec.Precision - digits.Length) + digits;
        }

        return Pad(prefix + digits, prefix.Length + digits.Length, spec.Width, spec.Align, ' ');
    }

    private static string Pad(string text, int length, int width, Align align, char fill)
    {
        if (length >= width)
        {
            return text;
        }

        var padding = new string(fill, width - length);
        return align == Align.Left ? text + padding : padding + text;
    }

    private static string Grouped(string digits, char separator)
    {
        var sb = new StringBuilder(digits.Length + (digits.Length / 3));
        for (var k = 0; k < digits.Length; k++)
        {
            if (k > 0 && (digits.Length - k) % 3 == 0)
            {
                sb.Append(separator);
            }

            sb.Append(digits[k]);
        }

        return sb.ToString();
    }

    // ---- strings ----

    private static string FormatText(object value, Spec spec)
    {
        if (spec.Type != 's')
        {
            throw TypeError(spec.Type, value);
        }

        var text = value switch
        {
            Utf8String u => u.ToStringDecoded(),
            bool b => b ? "true" : "false",
            _ => throw TypeError(spec.Type, value),
        };

        var points = text.EnumerateRunes().Count();
        if (spec.Precision >= 0 && spec.Precision < points)
        {
            var cut = 0;
            var n = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                if (n++ == spec.Precision)
                {
                    break;
                }

                cut += rune.Utf16SequenceLength;
            }

            text = text[..cut];
            points = spec.Precision;
        }

        return Pad(text, points, spec.Width, spec.Align == Align.Left ? Align.Left : Align.Right, ' ');
    }

    // ---- doubles ----

    private static string FormatDouble(double v, Spec spec)
    {
        var type = spec.Type;
        if (type is not ('f' or 'F' or 'e' or 'E' or 'g' or 'G' or 'a' or 'A'))
        {
            throw TypeError(type, v);
        }

        v = SqlCasts.CanonicalZero(v);
        var upper = char.IsUpper(type);
        var sign = double.IsNegative(v) && !double.IsNaN(v) ? "-" : spec.Sign == '\0' ? "" : spec.Sign.ToString();
        if (!double.IsFinite(v))
        {
            var word = double.IsNaN(v) ? "nan" : "inf";
            word = sign + (upper ? word.ToUpperInvariant() : word);
            return spec.Align == Align.Numeric
                ? word + new string('0', Math.Max(0, spec.Width - word.Length))
                : Pad(word, word.Length, spec.Width, spec.Align, ' ');
        }

        var magnitude = Math.Abs(v);
        var body = char.ToLowerInvariant(type) switch
        {
            'f' => Fixed(magnitude, spec.Precision < 0 ? 6 : spec.Precision, spec.Alt, spec.Thousands),
            'e' => Exponent(magnitude, spec.Precision < 0 ? 6 : spec.Precision, upper),
            'g' => General(magnitude, spec.Precision, spec.Alt, upper, spec.Thousands),
            _ => Hexadecimal(magnitude, spec.Precision, spec.Alt, upper),
        };

        return Number(sign, body, spec);
    }

    /// <summary>The digits of <c>round(x · 10^shift)</c>, rounded from the exact binary value of
    /// <paramref name="x"/>, ties to even.</summary>
    private static BigInteger Scaled(double x, int shift)
    {
        var bits = BitConverter.DoubleToInt64Bits(x);
        var biased = (int)((bits >> 52) & 0x7FF);
        var mantissa = bits & 0xFFFFFFFFFFFFFL;
        if (biased == 0)
        {
            biased = 1;
        }
        else
        {
            mantissa |= 1L << 52;
        }

        // x = mantissa · 2^(biased − 1075)
        var e2 = biased - 1075;
        BigInteger numerator = mantissa;
        var denominator = BigInteger.One;
        if (e2 >= 0)
        {
            numerator <<= e2;
        }
        else
        {
            denominator <<= -e2;
        }

        if (shift >= 0)
        {
            numerator *= BigInteger.Pow(10, shift);
        }
        else
        {
            denominator *= BigInteger.Pow(10, -shift);
        }

        var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
        var twice = remainder * 2;
        if (twice > denominator || (twice == denominator && !quotient.IsEven))
        {
            quotient += 1;
        }

        return quotient;
    }

    private static string Fixed(double x, int precision, bool alt, char thousands)
    {
        var digits = Scaled(x, precision).ToString(CultureInfo.InvariantCulture).PadLeft(precision + 1, '0');
        var whole = digits[..^precision];
        if (thousands != '\0')
        {
            whole = Grouped(whole, thousands);
        }

        return precision == 0 ? whole + (alt ? "." : "") : whole + "." + digits[^precision..];
    }

    /// <summary>The <paramref name="precision"/> + 1 significant digits of <paramref name="x"/> and its decimal
    /// exponent after rounding (9.9996 to three places is 1.000e+01).</summary>
    private static (string Digits, int Exponent) Significant(double x, int precision)
    {
        if (x == 0)
        {
            return (new string('0', precision + 1), 0);
        }

        var exponent = (int)Math.Floor(Math.Log10(x));
        var low = BigInteger.Pow(10, precision);
        var high = low * 10;
        while (true)
        {
            var q = Scaled(x, precision - exponent);
            if (q >= high)
            {
                exponent++;
            }
            else if (q < low)
            {
                exponent--;
            }
            else
            {
                return (q.ToString(CultureInfo.InvariantCulture), exponent);
            }
        }
    }

    // DuckDB writes e's mantissa without a point when it has one digit, '#' or not.
    private static string Exponent(double x, int precision, bool upper)
    {
        var (digits, exponent) = Significant(x, precision);
        var mantissa = precision == 0 ? digits : digits[..1] + "." + digits[1..];
        return mantissa + ExponentText(exponent, upper);
    }

    private static string ExponentText(int exponent, bool upper) =>
        (upper ? "E" : "e") + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture);

    /// <summary>g: P significant digits (6 by default, at least 1); the exponent form when the exponent X after
    /// rounding is below −4 or at least P (16 when the precision is 0, as fmt's layout reads it), else the fixed
    /// form; trailing zeros dropped unless <c>#</c>.</summary>
    private static string General(double x, int precision, bool alt, bool upper, char thousands)
    {
        var significant = precision < 0 ? 6 : Math.Max(precision, 1);
        var threshold = precision == 0 ? 16 : significant;
        var (digits, exponent) = Significant(x, significant - 1);
        if (exponent < -4 || exponent >= threshold)
        {
            var mantissa = digits[..1] + (digits.Length > 1 ? "." + digits[1..] : "");
            return Trim(mantissa, alt) + ExponentText(exponent, upper);
        }

        string whole;
        string fraction;
        if (exponent >= 0)
        {
            whole = exponent + 1 >= digits.Length ? digits + new string('0', exponent + 1 - digits.Length) : digits[..(exponent + 1)];
            fraction = exponent + 1 >= digits.Length ? "" : digits[(exponent + 1)..];
        }
        else
        {
            whole = "0";
            fraction = new string('0', -exponent - 1) + digits;
        }

        if (thousands != '\0')
        {
            whole = Grouped(whole, thousands);
        }

        return Trim(fraction.Length > 0 ? whole + "." + fraction : whole + (alt ? "." : ""), alt);
    }

    private static string Trim(string s, bool alt) =>
        alt || !s.Contains('.') ? s : s.TrimEnd('0').TrimEnd('.');

    /// <summary>a: <c>0x</c>, the leading digit (1, or 0 for zero and a subnormal), 13 hexadecimal digits of the
    /// fraction or as many as the precision says (rounded, ties to even, a carry left in the leading digit), and
    /// the binary exponent.</summary>
    private static string Hexadecimal(double x, int precision, bool alt, bool upper)
    {
        var bits = BitConverter.DoubleToInt64Bits(x);
        var biased = (int)((bits >> 52) & 0x7FF);
        var fraction = (ulong)(bits & 0xFFFFFFFFFFFFFL);
        var leading = biased == 0 ? 0UL : 1UL;
        var exponent = x == 0 ? 0 : biased == 0 ? -1022 : biased - 1023;
        var digits = precision < 0 ? 13 : precision;
        var kept = Math.Min(digits, 13);
        var units = (leading << 52) | fraction;
        if (kept < 13)
        {
            var shift = 4 * (13 - kept);
            var rest = units & ((1UL << shift) - 1);
            var half = 1UL << (shift - 1);
            units >>= shift;
            if (rest > half || (rest == half && (units & 1) == 1))
            {
                units++;
            }
        }

        var lead = units >> (4 * kept);
        var tail = kept == 0 ? "" : (units & ((1UL << (4 * kept)) - 1)).ToString("x", CultureInfo.InvariantCulture).PadLeft(kept, '0');
        tail = tail.PadRight(digits, '0');
        var text = "0x" + lead.ToString("x", CultureInfo.InvariantCulture)
            + (digits > 0 ? "." + tail : alt ? "." : "")
            + "p" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString(CultureInfo.InvariantCulture);
        return upper ? text.ToUpperInvariant() : text;
    }
}
