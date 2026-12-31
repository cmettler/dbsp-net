// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using Clast.DatabaseDecimal;
using Clast.DatabaseDecimal.Values;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// DuckDB 2.0.1's <c>//</c> and <c>%</c>, and its <c>/</c> of an INTERVAL, under <see cref="SqlDialect.DuckDb"/>
/// (decided with the user on 2026-12-20; <c>ResolvedBinary.DuckDbDivision</c>): a zero divisor raises
/// <see cref="DivideByZeroException"/> with DuckDB's message, which names the expression, also where the operands are
/// DOUBLEs or REALs; an integer's <c>MIN // -1</c> raises <see cref="OverflowException"/> with DuckDB's message and its
/// <c>MIN % -1</c> is 0. Both expression compilers call these.
/// </summary>
internal static class DuckDbDivision
{
    /// <summary>DuckDB's error for a zero divisor, without its advice (DbspNet has neither <c>TRY</c> nor the
    /// <c>error_on_division_by_zero</c> setting).</summary>
    public static DivideByZeroException ZeroDivisor(string expression) => new($"Division by zero in expression {expression}.");

    private static OverflowException Overflow<T>(T a, T b) => new($"Overflow in division of {a} / {b}");

    public static int Divide(int a, int b, string expression) =>
        b == 0 ? throw ZeroDivisor(expression) : b == -1 && a == int.MinValue ? throw Overflow(a, b) : a / b;

    public static long Divide(long a, long b, string expression) =>
        b == 0 ? throw ZeroDivisor(expression) : b == -1 && a == long.MinValue ? throw Overflow(a, b) : a / b;

    public static Int128 Divide(Int128 a, Int128 b, string expression) =>
        b == 0 ? throw ZeroDivisor(expression) : b == -1 && a == Int128.MinValue ? throw Overflow(a, b) : a / b;

    /// <summary>DuckDB's <c>//</c> of DOUBLEs (of DECIMALs, read as DOUBLEs): the quotient, not its floor, but a zero
    /// divisor, of either sign, raises.</summary>
    public static double Divide(double a, double b, string expression) => b == 0 ? throw ZeroDivisor(expression) : a / b;

    public static float Divide(float a, float b, string expression) => b == 0 ? throw ZeroDivisor(expression) : a / b;

    public static int Remainder(int a, int b, string expression) =>
        b == 0 ? throw ZeroDivisor(expression) : b == -1 ? 0 : a % b;

    public static long Remainder(long a, long b, string expression) =>
        b == 0 ? throw ZeroDivisor(expression) : b == -1 ? 0 : a % b;

    public static Int128 Remainder(Int128 a, Int128 b, string expression) =>
        b == 0 ? throw ZeroDivisor(expression) : b == -1 ? 0 : a % b;

    /// <summary>The remainder of DECIMALs whose type would pass 38 digits, which DuckDB computes in DOUBLEs: IEEE's
    /// remainder (C's <c>fmod</c>), but a zero divisor raises, as DuckDB's DECIMAL remainder does.</summary>
    public static double Remainder(double a, double b, string expression) => b == 0 ? throw ZeroDivisor(expression) : a % b;

    public static Decimal128 Remainder(Decimal128 left, DecimalType lt, Decimal128 right, DecimalType rt, DecimalType result, string expression) =>
        right.Mantissa == 0 ? throw ZeroDivisor(expression) : DecimalRuntime.Modulus(left, lt, right, rt, result);

    /// <summary>The remainder of a HUGEINT and a DECIMAL of scale 0 (<see cref="HugeintRuntime.RemainderAsDecimal"/>).</summary>
    public static Decimal128 RemainderAsDecimal(Int128 a, Int128 b, string expression) =>
        b == 0 ? throw ZeroDivisor(expression) : HugeintRuntime.RemainderAsDecimal(a, b);

    public static Interval DivideInterval(Interval a, double k, string expression) =>
        k == 0 ? throw ZeroDivisor(expression) : TemporalArithmetic.DivInterval(a, k);
}
