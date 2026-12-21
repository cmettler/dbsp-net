// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// Thin, deterministic helpers invoked from the compiled Expression trees of
/// both the structural <see cref="ExpressionCompiler"/> and the typed
/// <see cref="TypedExpressionCompiler"/> for date/time/interval arithmetic.
/// Every method is a pure function of its operands — required for incremental
/// correctness (a relational map/filter is linear in the Z-set for any pure
/// scalar function).
/// </summary>
/// <remarks>
/// Month addition is calendar-aware (via <see cref="DateOnly.AddMonths"/> /
/// <see cref="DateTime.AddMonths"/>) so e.g. <c>Jan-31 + 1 month = Feb-28</c>.
/// DATE arithmetic is day-granular: a day-time interval shifts a DATE by whole
/// days (sub-day microseconds are truncated toward zero), keeping DATE closed
/// under <c>± interval</c> rather than promoting to TIMESTAMP.
/// </remarks>
internal static class TemporalArithmetic
{
    public static Date32 AddToDate(Date32 d, Interval iv)
    {
        var date = d.ToDateOnly();
        try
        {
            if (iv.Months != 0)
            {
                date = date.AddMonths(iv.Months);
            }

            if (iv.Micros != 0)
            {
                date = date.AddDays((int)(iv.Micros / Interval.MicrosPerDay));
            }
        }
        catch (ArgumentOutOfRangeException e)
        {
            // DateOnly's range is SQL's (0001-01-01 to 9999-12-31): leaving it is a data error.
            throw TemporalRange.ResultOutOfRange("DATE", e);
        }

        return Date32.FromDateOnly(date);
    }

    public static Date32 SubFromDate(Date32 d, Interval iv) => AddToDate(d, Negate(iv));

    /// <summary>DuckDB's <c>DATE + INTERVAL</c> (<see cref="SqlDialect.DuckDb"/>): a TIMESTAMP, the date at midnight
    /// shifted by the whole interval, its hours too.</summary>
    public static Timestamp AddToDateAsTimestamp(Date32 d, Interval iv) => AddToTimestamp(Timestamp.FromDate(d), iv);

    /// <summary>DuckDB's <c>DATE - INTERVAL</c>, a TIMESTAMP.</summary>
    public static Timestamp SubFromDateAsTimestamp(Date32 d, Interval iv) => AddToTimestamp(Timestamp.FromDate(d), Negate(iv));

    /// <summary>DuckDB's <c>DATE + INTEGER</c> and <c>DATE - INTEGER</c> (<see cref="SqlDialect.DuckDb"/>): the date
    /// <paramref name="days"/> days on; leaving the DATE range raises, as <see cref="AddToDate"/> does.</summary>
    public static Date32 AddDays(Date32 d, int days)
    {
        try
        {
            return Date32.FromDateOnly(d.ToDateOnly().AddDays(days));
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw TemporalRange.ResultOutOfRange("DATE", e);
        }
    }

    /// <summary><see cref="AddDays"/> back: <c>DATE - INTEGER</c>.</summary>
    public static Date32 SubDays(Date32 d, int days) => AddDays(d, checked(-days));

    /// <summary>DuckDB's <c>DATE - DATE</c> (<see cref="SqlDialect.DuckDb"/>): the BIGINT number of days.</summary>
    public static long DaysBetween(Date32 a, Date32 b) => (long)a.Days - b.Days;

    /// <summary>
    /// The helper for DuckDB's DATE arithmetic, which the resolver gives a type of its own under
    /// <see cref="SqlDialect.DuckDb"/>: <c>DATE ± INTERVAL</c> a TIMESTAMP, <c>DATE ± INTEGER</c> a DATE, <c>DATE - DATE</c>
    /// a BIGINT; null for every other operation. Each helper takes the DATE first, whichever side it was written on.
    /// </summary>
    public static string? DuckDbDateMethod(BinaryOperator op, SqlType left, SqlType right, SqlType result)
    {
        var add = op == BinaryOperator.Add;
        if (!add && op != BinaryOperator.Subtract)
        {
            return null;
        }

        return (left, right, result) switch
        {
            (SqlDateType, SqlIntervalType, SqlTimestampType) or (SqlIntervalType, SqlDateType, SqlTimestampType) =>
                add ? nameof(AddToDateAsTimestamp) : nameof(SubFromDateAsTimestamp),
            (SqlDateType, SqlIntegerType, SqlDateType) or (SqlIntegerType, SqlDateType, SqlDateType) =>
                add ? nameof(AddDays) : nameof(SubDays),
            (SqlDateType, SqlDateType, SqlBigintType) when !add => nameof(DaysBetween),
            _ => null,
        };
    }

    public static Timestamp AddToTimestamp(Timestamp t, Interval iv)
    {
        var dt = t.ToDateTime();
        try
        {
            if (iv.Months != 0)
            {
                dt = dt.AddMonths(iv.Months);
            }

            if (iv.Micros != 0)
            {
                dt = dt.AddTicks(checked(iv.Micros * 10));
            }
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or OverflowException)
        {
            // DateTime's range is SQL's (0001-01-01 to 9999-12-31): leaving it is a data error.
            throw TemporalRange.ResultOutOfRange("TIMESTAMP", e);
        }

        return Timestamp.FromDateTime(dt);
    }

    public static Timestamp SubFromTimestamp(Timestamp t, Interval iv) => AddToTimestamp(t, Negate(iv));

    /// <summary><paramref name="t"/> plus <paramref name="iv"/> (months first, then microseconds), or false where it
    /// would leave the TIMESTAMP range (0001-01-01 to 9999-12-31).</summary>
    public static bool TryAddToTimestamp(Timestamp t, Interval iv, out Timestamp result)
    {
        var dt = t.ToDateTime();
        if (iv.Months != 0)
        {
            var month = ((long)dt.Year * 12) + dt.Month - 1 + iv.Months;
            if (month < 12 || month > (9999 * 12) + 11)
            {
                result = t;
                return false;
            }

            dt = dt.AddMonths(iv.Months);
        }

        var ticks = (Int128)dt.Ticks + ((Int128)iv.Micros * 10);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
        {
            result = t;
            return false;
        }

        result = Timestamp.FromDateTime(new DateTime((long)ticks));
        return true;
    }

    public static Time64 AddToTime(Time64 t, Interval iv)
    {
        // Year-month intervals on TIME are rejected at resolve time; only the
        // microsecond component applies, wrapped into [0, 24h).
        var day = Time64.MicrosecondsPerDay;
        // Reduce the interval first: a huge one would overflow the sum.
        var micros = (t.Microseconds + (iv.Micros % day)) % day;
        if (micros < 0)
        {
            micros += day;
        }

        return new Time64(micros);
    }

    public static Time64 SubFromTime(Time64 t, Interval iv) => AddToTime(t, Negate(iv));

    public static Interval AddIntervals(Interval a, Interval b) =>
        new(checked(a.Months + b.Months), checked(a.Micros + b.Micros));

    public static Interval SubIntervals(Interval a, Interval b) =>
        new(checked(a.Months - b.Months), checked(a.Micros - b.Micros));

    public static Interval Negate(Interval a) => new(checked(-a.Months), checked(-a.Micros));

    // checked: a product or quotient past the interval's range (or NaN) is an overflow, not a
    // wrapped value.
    public static Interval MulInterval(Interval a, double k) =>
        new(checked((int)Math.Round(a.Months * k)), checked((long)Math.Round(a.Micros * k)));

    public static Interval DivInterval(Interval a, double k) =>
        k == 0
            ? throw new DivideByZeroException()
            : new(checked((int)Math.Round(a.Months / k)), checked((long)Math.Round(a.Micros / k)));

    public static Interval DiffDates(Date32 a, Date32 b) =>
        new(0, (long)(a.Days - b.Days) * Interval.MicrosPerDay);

    public static Interval DiffTimestamps(Timestamp a, Timestamp b) =>
        new(0, checked(a.Microseconds - b.Microseconds));

    public static Interval DiffTimes(Time64 a, Time64 b) =>
        new(0, a.Microseconds - b.Microseconds);
}
