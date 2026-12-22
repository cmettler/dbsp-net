// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using DbspNet.Core.Collections;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using LiteralKind = DbspNet.Sql.Parser.Ast.LiteralKind;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// DuckDB 2.0.1's list functions that take lists apart and put them together (docs/design-list-functions.md):
/// <c>list_zip</c>, <c>list_select</c>, <c>list_where</c>, <c>list_grade_up</c>, <c>list_resize</c>,
/// <c>list_intersect</c>, <c>list_unique</c>, <c>list_has_all</c>, <c>array_pop_back</c>, <c>array_pop_front</c>,
/// <c>array_value</c>, <c>repeat</c>, and <c>generate_series</c> and <c>range</c> as lists, each with DuckDB's other
/// names, NULL rules and errors.
/// </summary>
internal static partial class ListValues
{
    /// <summary>list_zip: the i-th elements of every list as the i-th TUPLE, to the longest list (a NULL list is
    /// empty), or to the shortest where the last argument, the truncate flag, is true.</summary>
    public static object Zip(object?[] args)
    {
        var lists = args.AsSpan(0, args.Length - 1);
        var truncate = args[^1] is true;
        var length = truncate ? int.MaxValue : 0;
        foreach (var l in lists)
        {
            var count = l is StructuralRow r ? r.Count : 0;
            length = truncate ? Math.Min(length, count) : Math.Max(length, count);
        }

        var items = new object?[length];
        for (var k = 0; k < length; k++)
        {
            var fields = new object?[lists.Length];
            for (var i = 0; i < fields.Length; i++)
            {
                fields[i] = lists[i] is StructuralRow r && k < r.Count ? r[k] : null;
            }

            items[k] = new StructuralRow(fields);
        }

        return new StructuralRow(items);
    }

    /// <summary>DuckDB's refusal of a NULL among list_select's indexes or list_where's mask.</summary>
    private static ArgumentException NullSelector() =>
        new("NULLs are not allowed as list elements in the second input parameter.");

    /// <summary>list_select: the element at each 1-based index, NULL for one outside the list (a negative one too).</summary>
    public static object? Select(object? values, object? indexes)
    {
        if (values is not StructuralRow v || indexes is not StructuralRow ix)
        {
            return null;
        }

        var items = new object?[ix.Count];
        for (var k = 0; k < items.Length; k++)
        {
            var i = ix[k] is { } index ? Convert.ToInt64(index, System.Globalization.CultureInfo.InvariantCulture) : throw NullSelector();
            items[k] = i >= 1 && i <= v.Count ? v[(int)(i - 1)] : null;
        }

        return new StructuralRow(items);
    }

    /// <summary>list_where: the elements whose mask is true; a true past the list's end gives a NULL.</summary>
    public static object? Where(object? values, object? mask)
    {
        if (values is not StructuralRow v || mask is not StructuralRow m)
        {
            return null;
        }

        var items = new List<object?>(m.Count);
        for (var k = 0; k < m.Count; k++)
        {
            if (m[k] is not bool keep)
            {
                throw NullSelector();
            }

            if (keep)
            {
                items.Add(k < v.Count ? v[k] : null);
            }
        }

        return new StructuralRow([.. items]);
    }

    /// <summary>list_grade_up: the 1-based positions of the elements in the order a sort puts them, equal elements in
    /// their list's order; NULL elements first or last.</summary>
    public static object? GradeUp(object? list, bool descending, bool nullsFirst)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var order = Enumerable.Range(0, l.Count).ToArray();
        Array.Sort(order, (a, b) =>
        {
            var x = l[a];
            var y = l[b];
            var c = x is null || y is null
                ? x is null && y is null ? 0 : (x is null ? 1 : -1) * (nullsFirst ? -1 : 1)
                : descending ? SqlValueOrder.Compare(y, x) : SqlValueOrder.Compare(x, y);
            return c != 0 ? c : a.CompareTo(b);
        });
        return new StructuralRow([.. order.Select(i => (object?)((long)i + 1))]);
    }

    /// <summary>list_resize: the list cut or padded to <paramref name="size"/> elements, padding with
    /// <paramref name="value"/>; a NULL size makes it empty. The size is read as DuckDB casts it to UBIGINT: a BOOLEAN
    /// as 1 or 0, a DOUBLE or REAL rounded half to even, a DECIMAL (cast to BIGINT here, <paramref name="sourceType"/>
    /// <c>DECIMAL</c>) half away from zero; a negative one is out of range, with DuckDB's message for
    /// <paramref name="sourceType"/>.</summary>
    public static object? Resize(object? list, object? size, object? value, object? sourceType)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var source = sourceType?.ToString();

        if (size is null)
        {
            return new StructuralRow([]);
        }

        Int128 n;
        switch (size)
        {
            case bool b:
                n = b ? 1 : 0;
                break;
            case double or float:
                {
                    var x = size is float f ? f : (double)size;
                    var rounded = Math.Round(x, MidpointRounding.ToEven);
                    if (!(rounded >= 0 && rounded < 18446744073709551616.0))
                    {
                        Span<byte> text = stackalloc byte[FloatText.MaxLength];
                        var written = size is float g ? FloatText.FormatDuckDb(g, text) : FloatText.FormatDuckDb(x, text);
                        throw new OverflowException(
                            $"Type {source} with value {System.Text.Encoding.ASCII.GetString(text[..written])} can't be cast because the value is out of range for the destination type UINT64");
                    }

                    n = (Int128)rounded;
                    break;
                }

            default:
                n = HugeintRuntime.IntegerToInt128(size);
                if (n < 0)
                {
                    throw new OverflowException(source == "DECIMAL"
                        ? $"Failed to cast decimal value {n} to type UINT64"
                        : $"Type {source} with value {n} can't be cast because the value is out of range for the destination type UINT64");
                }

                break;
        }

        if (n > Array.MaxLength)
        {
            throw new OverflowException($"Cannot resize a list to {n} elements: a list holds at most {Array.MaxLength}");
        }

        var items = new object?[(int)n];
        for (var k = 0; k < items.Length; k++)
        {
            items[k] = k < l.Count ? l[k] : value;
        }

        return new StructuralRow(items);
    }

    /// <summary>list_intersect, as DuckDB's: the shorter list (the first of two as long) is the set, the other is walked
    /// in its order, and each non-NULL element in both is given once, in the walked list's order. NULL for a NULL first
    /// list; empty for a NULL second one.</summary>
    public static object? Intersect(object? left, object? right)
    {
        if (left is not StructuralRow l)
        {
            return null;
        }

        if (right is not StructuralRow r || l.Count == 0 || r.Count == 0)
        {
            return new StructuralRow([]);
        }

        var (hashed, walked) = l.Count <= r.Count ? (l, r) : (r, l);
        var set = new Dictionary<StructuralRow, object>();
        for (var i = 0; i < hashed.Count; i++)
        {
            if (hashed[i] is { } x)
            {
                set[new StructuralRow([x])] = x;
            }
        }

        var given = new HashSet<StructuralRow>();
        var items = new List<object?>();
        for (var i = 0; i < walked.Count; i++)
        {
            if (walked[i] is { } x && set.TryGetValue(new StructuralRow([x]), out var fromHashed) && given.Add(new StructuralRow([x])))
            {
                // The left list's element, as DuckDB gives it.
                items.Add(ReferenceEquals(hashed, l) ? fromHashed : x);
            }
        }

        return new StructuralRow([.. items]);
    }

    /// <summary>list_unique: how many distinct non-NULL elements the list has.</summary>
    public static object? Unique(object? list)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var seen = new HashSet<StructuralRow>();
        for (var i = 0; i < l.Count; i++)
        {
            if (l[i] is { } x)
            {
                seen.Add(new StructuralRow([x]));
            }
        }

        return (long)seen.Count;
    }

    /// <summary>list_has_all: whether every non-NULL element of the second list is in the first.</summary>
    public static object? HasAll(object? list, object? sub)
    {
        if (list is not StructuralRow l || sub is not StructuralRow s)
        {
            return null;
        }

        var set = new HashSet<StructuralRow>();
        for (var i = 0; i < l.Count; i++)
        {
            if (l[i] is { } x)
            {
                set.Add(new StructuralRow([x]));
            }
        }

        for (var i = 0; i < s.Count; i++)
        {
            if (s[i] is { } x && !set.Contains(new StructuralRow([x])))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>array_pop_back: the list without its last element (an empty list stays empty).</summary>
    public static object? PopBack(object? list) => list is StructuralRow l ? Of(Items(l).Take(Math.Max(0, l.Count - 1))) : null;

    /// <summary>array_pop_front: the list without its first element (an empty list stays empty).</summary>
    public static object? PopFront(object? list) => list is StructuralRow l ? Of(Items(l).Skip(1)) : null;

    /// <summary>repeat of a list: its elements <paramref name="count"/> times over; none for a count below 1 or an
    /// empty list, whatever the count. A list past the largest one DbspNet holds is DuckDB's error for a result too
    /// large.</summary>
    public static object? RepeatList(object? list, object? count)
    {
        if (list is not StructuralRow l || count is null)
        {
            return null;
        }

        var c = Convert.ToInt64(count, System.Globalization.CultureInfo.InvariantCulture);
        var n = c <= 0 || l.Count == 0 ? 0 : c;
        var total = (Int128)n * l.Count;
        if (total > Array.MaxLength)
        {
            throw new OverflowException($"Cannot create a list of size: '{l.Count}' * '{n}', the result is too large");
        }

        var items = new object?[(int)total];
        for (var k = 0; k < items.Length; k++)
        {
            items[k] = l[k % l.Count];
        }

        return new StructuralRow(items);
    }

    /// <summary>repeat of a string: its UTF-8 bytes <paramref name="count"/> times over; empty for a count below 1 or
    /// an empty string, whatever the count. A string past the largest one DbspNet holds is DuckDB's error for a string
    /// too large.</summary>
    public static object? RepeatText(object? text, object? count)
    {
        if (text is not Utf8String s || count is null)
        {
            return null;
        }

        var c = Convert.ToInt64(count, System.Globalization.CultureInfo.InvariantCulture);
        var bytes = s.Span;
        var n = c <= 0 || bytes.Length == 0 ? 0 : c;
        var total = (Int128)n * bytes.Length;
        if (total > Array.MaxLength)
        {
            throw new OverflowException(
                $"Cannot create a string of size: '{bytes.Length}' * '{n}', the maximum supported string size is: '{Array.MaxLength}'");
        }

        if (total == 0)
        {
            return Utf8String.Empty;
        }

        var result = new byte[(int)total];
        for (var k = 0; k < n; k++)
        {
            bytes.CopyTo(result.AsSpan(k * bytes.Length));
        }

        return Utf8String.FromBytes(result);
    }

    /// <summary>DuckDB's refusal of a list past 2^32 elements.</summary>
    private static ArgumentException TooLarge() => new("Lists larger than 2^32 elements are not supported");

    /// <summary>range and generate_series over BIGINTs: from <paramref name="start"/> by <paramref name="step"/>
    /// toward <paramref name="stop"/>, which generate_series (<paramref name="inclusive"/>) reaches and range does not;
    /// empty for a step of 0 or one that points away. NULL for a NULL argument.</summary>
    public static object? Series(object? start, object? stop, object? step, bool inclusive)
    {
        if (start is null || stop is null || step is null)
        {
            return null;
        }

        var a = Convert.ToInt64(start, System.Globalization.CultureInfo.InvariantCulture);
        var b = Convert.ToInt64(stop, System.Globalization.CultureInfo.InvariantCulture);
        var s = Convert.ToInt64(step, System.Globalization.CultureInfo.InvariantCulture);
        var items = new object?[SeriesLength(a, b, s, inclusive)];
        for (var k = 0; k < items.Length; k++)
        {
            items[k] = (long)(a + ((Int128)k * s));
        }

        return new StructuralRow(items);
    }

    /// <summary>
    /// How many values a series from <paramref name="a"/> by <paramref name="s"/> has, as DuckDB counts them before it
    /// makes one (<c>ListLength</c>): none for a step of 0 or one that points away; else in 128 bits, so no step past
    /// the end is taken and nothing overflows. More than 2^32 is DuckDB's error; more than DbspNet holds in one list an
    /// <see cref="OverflowException"/>.
    /// </summary>
    private static int SeriesLength(long a, long b, long s, bool inclusive)
    {
        if (s == 0 || (a > b && s > 0) || (a < b && s < 0))
        {
            return 0;
        }

        var distance = Int128.Abs((Int128)b - a);
        var increment = Int128.Abs((Int128)s);
        var total = (distance / increment) + (distance % increment == 0 ? (inclusive ? 1 : 0) : 1);
        if (total > uint.MaxValue)
        {
            throw TooLarge();
        }

        return total > Array.MaxLength
            ? throw new OverflowException($"a list of {total} elements is past the largest a list holds ({Array.MaxLength})")
            : (int)total;
    }

    /// <summary>range and generate_series over TIMESTAMPs: from <paramref name="start"/>, each next one the one
    /// before plus <paramref name="step"/> (months first, then microseconds), while before <paramref name="stop"/>
    /// or, for generate_series, at it; empty for a zero step or one that points away, an error for a step with parts
    /// of both signs.</summary>
    public static object? TimestampSeries(object? start, object? stop, object? step, bool inclusive)
    {
        if (start is not Timestamp a || stop is not Timestamp b || step is not Interval s)
        {
            return null;
        }

        var positive = s.Months > 0 || s.Micros > 0;
        var negative = s.Months < 0 || s.Micros < 0;
        if (!positive && !negative)
        {
            return new StructuralRow([]);
        }

        if (positive && negative)
        {
            throw new ArgumentException("Interval with mix of negative/positive entries not supported");
        }

        // A step of microseconds only adds the same amount each time: the length is counted from the bounds, as the
        // BIGINT series counts it, before any value is made.
        if (s.Months == 0)
        {
            var times = new object?[SeriesLength(a.Microseconds, b.Microseconds, s.Micros, inclusive)];
            for (var k = 0; k < times.Length; k++)
            {
                times[k] = new Timestamp(a.Microseconds + (k * s.Micros));
            }

            return new StructuralRow(times);
        }

        // A step of months (at most 120,000 of them fit from 0001 to 9999): each value the one before plus the step,
        // until one passes the stop, or would leave the TIMESTAMP range, which lies past any stop.
        var items = new List<object?>();
        var t = a;
        while (positive
            ? inclusive ? t.Microseconds <= b.Microseconds : t.Microseconds < b.Microseconds
            : inclusive ? t.Microseconds >= b.Microseconds : t.Microseconds > b.Microseconds)
        {
            items.Add(t);
            if (!TemporalArithmetic.TryAddToTimestamp(t, s, out t))
            {
                break;
            }
        }

        return new StructuralRow([.. items]);
    }
}

/// <summary>generate_series and range as list functions: BIGINTs, or TIMESTAMPs by an INTERVAL (a DATE read as a
/// TIMESTAMP). Their table forms in FROM are not built: the parser refuses a function there.</summary>
internal sealed class SeriesFunction(string name, bool inclusive) : IScalarFunction
{
    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        var bigint = new SqlBigintType(true);
        var timestamp = new SqlTimestampType(true);
        var nullable = ListValues.AnyNullable(args);
        if (args.Count == 3 && args.Any(a => a.Type is SqlTimestampType or SqlDateType or SqlIntervalType))
        {
            if (args[0].Type is not (SqlTimestampType or SqlDateType or SqlNullType)
                || args[1].Type is not (SqlTimestampType or SqlDateType or SqlNullType)
                || args[2].Type is not (SqlIntervalType or SqlNullType))
            {
                throw NoMatch(args);
            }

            ResolvedExpression[] times = [ListValues.Coerce(args[0], timestamp), ListValues.Coerce(args[1], timestamp), args[2]];
            return new ResolvedFunctionCall(name, times, new SqlListType(timestamp, nullable));
        }

        if (args.Count is < 1 or > 3 || args.Any(a => a.Type is not (SqlIntegerType or SqlBigintType or SqlNullType)))
        {
            throw NoMatch(args);
        }

        ResolvedExpression Literal(long v) => new ResolvedLiteral(LiteralKind.Integer, v, new SqlBigintType(false));
        ResolvedExpression[] full = args.Count switch
        {
            1 => [Literal(0), args[0], Literal(1)],
            2 => [args[0], args[1], Literal(1)],
            _ => [.. args],
        };
        return new ResolvedFunctionCall(name, [.. full.Select(a => ListValues.Coerce(a, bigint))], new SqlListType(bigint, nullable));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(ListValues).GetMethod(((SqlListType)fn.Type).Element is SqlTimestampType ? nameof(ListValues.TimestampSeries) : nameof(ListValues.Series))!,
            buildArg(fn.Arguments[0]),
            buildArg(fn.Arguments[1]),
            buildArg(fn.Arguments[2]),
            Expression.Constant(inclusive));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;

    private ResolveException NoMatch(IReadOnlyList<ResolvedExpression> args) =>
        new($"No function matches the given name and argument types '{name}({string.Join(", ", args.Select(a => a.Type.Name))})'. " +
            "You might need to add explicit type casts.");
}

/// <summary>list_grade_up (also array_grade_up): the positions that sort the list, a constant sort order
/// (<c>ASC</c>, <c>DESC</c>) and NULL order (<c>NULLS FIRST</c>, <c>NULLS LAST</c>) in DuckDB's spellings, ASC and
/// NULLS LAST by default; a NULL option makes the result NULL.</summary>
internal sealed class GradeUpFunction(string name) : IScalarFunction
{
    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count is < 1 or > 3)
        {
            throw new ResolveException(
                $"No function matches the given name and argument types '{name}({string.Join(", ", args.Select(a => a.Type.Name))})'. " +
                "You might need to add explicit type casts.");
        }

        var list = args[0];
        if (list.Type is not (SqlListType or SqlNullType))
        {
            throw new ResolveException("list_grade_up can only operate on LISTs");
        }

        var descending = false;
        var nullsFirst = false;
        var anyNull = false;
        for (var i = 1; i < args.Count; i++)
        {
            var what = i == 1 ? "sort_order" : "null_order";
            if (args[i] is ResolvedLiteral { Kind: LiteralKind.Null })
            {
                anyNull = true;
                continue;
            }

            var option = StructValues.Text(args[i])?.ToUpperInvariant()
                ?? throw new ResolveException($"The \"{what}\" argument in function \"{name}\" must be a constant expression");
            switch (i, option)
            {
                case (1, "ASC" or "ASCENDING" or "DEFAULT" or "ORDER_DEFAULT"):
                    break;
                case (1, "DESC" or "DESCENDING"):
                    descending = true;
                    break;
                case (2, "NULLS FIRST" or "NULLS_FIRST"):
                    nullsFirst = true;
                    break;
                case (2, "NULLS LAST" or "NULLS_LAST" or "DEFAULT" or "ORDER_DEFAULT"):
                    break;
                default:
                    throw new ResolveException(
                        $"Enum value: unrecognized value \"{option}\" for enum \"{(i == 1 ? "OrderType" : "OrderByNullType")}\"");
            }
        }

        var type = new SqlListType(new SqlBigintType(true), list.Type.Nullable || anyNull);

        // A NULL option makes the result NULL, as DuckDB folds the call with a NULL constant.
        var value = anyNull || list.Type is SqlNullType ? new ResolvedLiteral(LiteralKind.Null, null, new SqlListType(SqlNullType.Instance, true)) : list;
        return new ResolvedFunctionCall(
            name,
            [
                value,
                new ResolvedLiteral(LiteralKind.Boolean, descending, new SqlBooleanType(false)),
                new ResolvedLiteral(LiteralKind.Boolean, nullsFirst, new SqlBooleanType(false)),
            ],
            type);
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(ListValues).GetMethod(nameof(ListValues.GradeUp))!,
            buildArg(fn.Arguments[0]),
            Expression.Constant((bool)((ResolvedLiteral)fn.Arguments[1]).Value!),
            Expression.Constant((bool)((ResolvedLiteral)fn.Arguments[2]).Value!));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>repeat(list, count) and repeat(string, count): a count of INTEGER or BIGINT.</summary>
internal sealed class RepeatFunction : IScalarFunction
{
    public string Name => "repeat";

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count != 2
            || args[0].Type is not (SqlListType or SqlVarcharType or SqlNullType)
            || args[1].Type is not (SqlIntegerType or SqlBigintType or SqlNullType))
        {
            throw new ResolveException(
                $"No function matches the given name and argument types 'repeat({string.Join(", ", args.Select(a => a.Type.Name))})'. " +
                "You might need to add explicit type casts.");
        }

        var count = ListValues.Coerce(args[1], new SqlBigintType(true));
        var nullable = ListValues.AnyNullable(args);
        if (args[1].Type is SqlNullType && args[0].Type is SqlListType)
        {
            // A list with an untyped NULL count: an untyped NULL, as DuckDB binds it (a string's stays a VARCHAR).
            return new ResolvedFunctionCall(Name, [args[0], count], SqlNullType.Instance);
        }

        return args[0].Type switch
        {
            SqlListType list => new ResolvedFunctionCall(Name, [args[0], count], list.WithNullable(nullable)),
            SqlVarcharType => new ResolvedFunctionCall(Name, [args[0], count], new SqlVarcharType(null, nullable)),
            _ => new ResolvedFunctionCall(Name, [args[0], count], SqlNullType.Instance),
        };
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        fn.Type is SqlNullType
            ? Expression.Constant(null, typeof(object))
            : Expression.Call(
                typeof(ListValues).GetMethod(fn.Type is SqlListType ? nameof(ListValues.RepeatList) : nameof(ListValues.RepeatText))!,
                buildArg(fn.Arguments[0]),
                buildArg(fn.Arguments[1]));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>The registry entries and resolution of the functions above.</summary>
internal static partial class ListFunctions
{
    private static IEnumerable<IScalarFunction> Structural()
    {
        foreach (var n in new[] { "list_zip", "array_zip" })
        {
            yield return new ListFunction(n, Zip, nameof(ListValues.Zip), variadic: true);
        }

        foreach (var n in new[] { "list_select", "array_select" })
        {
            yield return new ListFunction(n, (f, a) => Selection(f, a, "BIGINT"), nameof(ListValues.Select));
        }

        foreach (var n in new[] { "list_where", "array_where" })
        {
            yield return new ListFunction(n, (f, a) => Selection(f, a, "BOOLEAN"), nameof(ListValues.Where));
        }

        yield return new GradeUpFunction("list_grade_up");
        yield return new GradeUpFunction("array_grade_up");
        foreach (var n in new[] { "list_resize", "array_resize" })
        {
            yield return new ListFunction(n, Resize, nameof(ListValues.Resize));
        }

        foreach (var n in new[] { "list_intersect", "array_intersect" })
        {
            yield return new ListFunction(n, Intersect, nameof(ListValues.Intersect));
        }

        foreach (var n in new[] { "list_unique", "array_unique" })
        {
            yield return new ListFunction(n, Unique, nameof(ListValues.Unique));
        }

        foreach (var n in new[] { "list_has_all", "array_has_all" })
        {
            yield return new ListFunction(n, HasAll, nameof(ListValues.HasAll));
        }

        yield return new ListFunction("array_pop_back", Pop, nameof(ListValues.PopBack));
        yield return new ListFunction("array_pop_front", Pop, nameof(ListValues.PopFront));
        yield return new ListFunction("array_value", ArrayValue, nameof(ListValues.Pack), variadic: true);
        yield return new RepeatFunction();
        yield return new SeriesFunction("range", inclusive: false);
        yield return new SeriesFunction("generate_series", inclusive: true);
    }

    private static ResolveException NoMatch(string name, IReadOnlyList<ResolvedExpression> args) =>
        new($"No function matches the given name and argument types '{name}({string.Join(", ", args.Select(a => a.Type.Name))})'. " +
            "You might need to add explicit type casts.");

    /// <summary>list_zip: lists, or untyped NULLs, and an optional BOOLEAN last; a TUPLE of their elements' types. The
    /// call's last argument is always the truncate flag (false where none is given).</summary>
    private static ResolvedFunctionCall Zip(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count == 0)
        {
            throw new ResolveException($"Provide at least one argument to {name}");
        }

        var lists = args.Count;
        ResolvedExpression truncate = new ResolvedLiteral(LiteralKind.Boolean, false, new SqlBooleanType(false));
        if (args[^1].Type is SqlBooleanType)
        {
            truncate = args[^1];
            if (--lists == 0)
            {
                throw new ResolveException($"Provide at least one list argument to {name}");
            }
        }

        var fields = new List<SqlStructField>(lists);
        for (var i = 0; i < lists; i++)
        {
            fields.Add(args[i].Type switch
            {
                SqlListType l => new SqlStructField("", l.Element.WithNullable(true)),
                SqlNullType => new SqlStructField("", SqlNullType.Instance),
                _ => throw new ResolveException("Parameter type needs to be List"),
            });
        }

        return new ResolvedFunctionCall(name, [.. args.Take(lists), truncate], new SqlListType(new SqlStructType(fields, false), false));
    }

    /// <summary>list_select and list_where: a list, and a list of <paramref name="selector"/>s (INTEGERs widen to
    /// BIGINT); the first list's type. An untyped NULL for either gives an untyped NULL.</summary>
    private static ResolvedFunctionCall Selection(string name, IReadOnlyList<ResolvedExpression> args, string selector)
    {
        if (args.Count != 2 || args[0].Type is not (SqlListType or SqlNullType) || args[1].Type is not (SqlListType or SqlNullType))
        {
            throw NoMatch(name, args);
        }

        if (args[1].Type is SqlListType { Element: var e }
            && !(selector == "BIGINT" ? e is SqlIntegerType or SqlBigintType or SqlNullType : e is SqlBooleanType or SqlNullType))
        {
            throw NoMatch(name, args);
        }

        return args[0].Type is SqlListType list && args[1].Type is SqlListType
            ? new ResolvedFunctionCall(name, args, list.WithNullable(ListValues.AnyNullable(args)))
            : new ResolvedFunctionCall(name, args, SqlNullType.Instance);
    }

    /// <summary>list_resize(list, size[, value]): the size an INTEGER, BIGINT, HUGEINT, DOUBLE, REAL or BOOLEAN, or a
    /// DECIMAL cast to BIGINT (rounded as DuckDB casts it to UBIGINT), with the name of its type for DuckDB's messages;
    /// the value cast to the element type.</summary>
    private static ResolvedFunctionCall Resize(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count is not (2 or 3) || args[0].Type is not (SqlListType or SqlNullType))
        {
            throw NoMatch(name, args);
        }

        var (size, source) = args[1].Type switch
        {
            SqlIntegerType or SqlNullType => (args[1], "INT32"),
            SqlBigintType => (args[1], "INT64"),
            SqlHugeintType => (args[1], "INT128"),
            SqlDoubleType => (args[1], "DOUBLE"),
            SqlRealType => (args[1], "FLOAT"),
            SqlBooleanType => (args[1], "BOOLEAN"),
            SqlDecimalType => ((ResolvedExpression)new ResolvedCast(args[1], new SqlBigintType(args[1].Type.Nullable)), "DECIMAL"),
            _ => throw NoMatch(name, args),
        };
        var sourceName = new ResolvedLiteral(LiteralKind.String, Utf8String.Of(source), new SqlVarcharType(null, false));
        if (args[0].Type is not SqlListType list)
        {
            return new ResolvedFunctionCall(
                name, [args[0], size, new ResolvedLiteral(LiteralKind.Null, null, SqlNullType.Instance), sourceName], SqlNullType.Instance);
        }

        ResolvedExpression value = new ResolvedLiteral(LiteralKind.Null, null, list.Element.WithNullable(true));
        if (args.Count == 3)
        {
            if (list.Element is SqlNullType && args[2].Type is not SqlNullType)
            {
                throw new ResolveException($"Unimplemented type for cast ({args[2].Type.Name} -> \"NULL\")");
            }

            value = ListValues.Coerce(args[2], list.Element);
        }

        return new ResolvedFunctionCall(name, [args[0], size, value, sourceName], list.WithNullable(args[0].Type.Nullable));
    }

    /// <summary>Two lists of a type they share: list_intersect's result is a list of it, NULL only with the first.</summary>
    private static ResolvedFunctionCall Intersect(string name, IReadOnlyList<ResolvedExpression> args)
    {
        var (left, right, element) = TwoLists(name, args);
        return new ResolvedFunctionCall(name, [left, right], new SqlListType(element, args[0].Type.Nullable));
    }

    private static ResolvedFunctionCall HasAll(string name, IReadOnlyList<ResolvedExpression> args)
    {
        var (left, right, _) = TwoLists(name, args);
        return new ResolvedFunctionCall(name, [left, right], new SqlBooleanType(true));
    }

    private static (ResolvedExpression Left, ResolvedExpression Right, SqlType Element) TwoLists(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 2);
        var element = ListValues.CommonElement(args.Select(a => ListValues.RequireList(name, a).Element));
        return (ListValues.Coerce(args[0], new SqlListType(element, args[0].Type.Nullable)),
            ListValues.Coerce(args[1], new SqlListType(element, args[1].Type.Nullable)),
            element);
    }

    /// <summary>list_unique: a BIGINT (DuckDB's is a UBIGINT, which DbspNet does not have).</summary>
    private static ResolvedFunctionCall Unique(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 1);
        ListValues.RequireList(name, args[0]);
        return new ResolvedFunctionCall(name, args, new SqlBigintType(args[0].Type.Nullable));
    }

    /// <summary>array_pop_back and array_pop_front of a list; an untyped NULL gives one.</summary>
    private static ResolvedFunctionCall Pop(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 1);
        return args[0].Type is SqlNullType
            ? new ResolvedFunctionCall(name, args, SqlNullType.Instance)
            : new ResolvedFunctionCall(name, args, ListValues.RequireList(name, args[0]).WithNullable(args[0].Type.Nullable));
    }

    /// <summary>array_value: a LIST of its arguments, as list_value (DbspNet has no fixed-size ARRAY).</summary>
    private static ResolvedFunctionCall ArrayValue(string name, IReadOnlyList<ResolvedExpression> args) =>
        args.Count == 0 ? throw new ResolveException("array_value requires at least one argument") : Pack(name, args);
}
