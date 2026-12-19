// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using DbspNet.Core.Collections;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using LiteralKind = DbspNet.Sql.Parser.Ast.LiteralKind;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// The LIST functions, with DuckDB 2.0.1's names and meaning (its NULL rules included: a NULL list gives
/// NULL, except where DuckDB reads it as empty). A list value is a <see cref="StructuralRow"/> of its
/// elements. Indexes are 1-based; a negative one counts from the end. Each function resolves its
/// arguments (an element cast to the list's element type where they differ) and runs on boxed values
/// (<see cref="ListValues"/>); the typed path has none of them, so a query with one compiles structurally.
/// </summary>
internal static class ListValues
{
    public static object Pack(object?[] items) => new StructuralRow(items);

    private static StructuralRow Of(IEnumerable<object?> items) => new([.. items]);

    private static IEnumerable<object?> Items(StructuralRow list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            yield return list[i];
        }
    }

    /// <summary>The 0-based position of a 1-based, possibly negative index, or -1 outside the list.</summary>
    private static int Position(StructuralRow list, long index)
    {
        var p = index > 0 ? index - 1 : index < 0 ? list.Count + index : -1;
        return p >= 0 && p < list.Count ? (int)p : -1;
    }

    public static object? Element(object? list, object? index) =>
        list is StructuralRow l && index is not null && Position(l, Convert.ToInt64(index, System.Globalization.CultureInfo.InvariantCulture)) is var p and >= 0 ? l[p] : null;

    /// <summary>Elements <paramref name="begin"/> to <paramref name="end"/>, both included, clamped to the
    /// list (DuckDB's slice); NULL for a NULL list or bound.</summary>
    public static object? Slice(object? list, object? begin, object? end)
    {
        if (list is not StructuralRow l || begin is null || end is null)
        {
            return null;
        }

        var b = Convert.ToInt64(begin, System.Globalization.CultureInfo.InvariantCulture);
        var e = Convert.ToInt64(end, System.Globalization.CultureInfo.InvariantCulture);
        b = b < 0 ? l.Count + b + 1 : b == 0 ? 1 : b;
        e = e < 0 ? l.Count + e + 1 : e;
        b = Math.Max(b, 1);
        e = Math.Min(e, l.Count);
        return e < b ? Of([]) : Of(Items(l).Skip((int)b - 1).Take((int)(e - b + 1)));
    }

    public static object? Length(object? list) => list is StructuralRow l ? (long)l.Count : null;

    public static object? Contains(object? list, object? value)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        return value is null ? null : Items(l).Any(x => x is not null && SqlValueOrder.Compare(x, value) == 0);
    }

    /// <summary>The first 1-based position of <paramref name="value"/> (a NULL matches a NULL element), or NULL.</summary>
    public static object? IndexOf(object? list, object? value)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        for (var i = 0; i < l.Count; i++)
        {
            if (value is null ? l[i] is null : l[i] is not null && SqlValueOrder.Compare(l[i]!, value) == 0)
            {
                return (long)i + 1;
            }
        }

        return null;
    }

    /// <summary>list_concat: a NULL list reads as empty.</summary>
    public static object Concat(object?[] lists) => Of(lists.OfType<StructuralRow>().SelectMany(Items));

    /// <summary>The <c>||</c> operator on lists: NULL if either is.</summary>
    public static object? ConcatStrict(object?[] lists) => lists.Any(l => l is null) ? null : Concat(lists);

    public static object Append(object? list, object? value) => Of((list is StructuralRow l ? Items(l) : []).Append(value));

    public static object Prepend(object? value, object? list) => Of((list is StructuralRow l ? Items(l) : []).Prepend(value));

    /// <summary>Sorted by SQL order, NULL elements first or last (stable).</summary>
    public static object? Sort(object? list, bool descending, bool nullsFirst)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var values = Items(l).Where(x => x is not null).ToList();
        values.Sort((x, y) => descending ? SqlValueOrder.Compare(y!, x!) : SqlValueOrder.Compare(x!, y!));
        var nulls = Items(l).Where(x => x is null);
        return Of(nullsFirst ? nulls.Concat(values) : values.Concat(nulls));
    }

    /// <summary>The distinct non-NULL elements, in the order they first occur.</summary>
    public static object? Distinct(object? list)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var seen = new List<object>();
        foreach (var x in Items(l))
        {
            if (x is not null && !seen.Any(y => SqlValueOrder.Compare(x, y) == 0))
            {
                seen.Add(x);
            }
        }

        return Of(seen);
    }

    public static object? Reverse(object? list) => list is StructuralRow l ? Of(Items(l).Reverse()) : null;

    /// <summary>A list of lists as one list; NULL inner lists add nothing.</summary>
    public static object? Flatten(object? list) =>
        list is StructuralRow l ? Of(Items(l).OfType<StructuralRow>().SelectMany(Items)) : null;

    /// <summary>The non-NULL elements as text joined by <paramref name="separator"/> (NULL reads as empty).
    /// As DuckDB's (a string_agg of the elements): an empty list gives the empty string, a list of NULLs only
    /// gives NULL.</summary>
    public static object? ToText(object? list, object? separator, Func<IReadOnlyList<object?>, object?> asText)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var parts = Items(l).Where(x => x is not null).Select(x => ((Utf8String)asText([x])!).ToString()).ToList();
        if (parts.Count == 0 && l.Count > 0)
        {
            return null;
        }

        return Utf8String.Of(string.Join((separator as Utf8String?)?.ToString() ?? string.Empty, parts));
    }

    /// <summary>range(start, stop, step): BIGINTs from <paramref name="start"/> toward <paramref name="stop"/>, not
    /// reaching it; empty when the step points away. NULL for a NULL bound.</summary>
    public static object? Range(object? start, object? stop, object? step)
    {
        if (start is null || stop is null || step is null)
        {
            return null;
        }

        var a = Convert.ToInt64(start, System.Globalization.CultureInfo.InvariantCulture);
        var b = Convert.ToInt64(stop, System.Globalization.CultureInfo.InvariantCulture);
        var s = Convert.ToInt64(step, System.Globalization.CultureInfo.InvariantCulture);
        if (s == 0)
        {
            throw new ArgumentException("range's step cannot be 0");
        }

        var items = new List<object?>();
        for (var x = a; s > 0 ? x < b : x > b; x += s)
        {
            items.Add(x);
        }

        return Of(items);
    }

    public static object? HasAny(object? left, object? right)
    {
        if (left is not StructuralRow l || right is not StructuralRow r)
        {
            return null;
        }

        return Items(l).Any(x => x is not null && Items(r).Any(y => y is not null && SqlValueOrder.Compare(x, y) == 0));
    }

    public static object? Min(object? list) => Extreme(list, min: true);

    public static object? Max(object? list) => Extreme(list, min: false);

    private static object? Extreme(object? list, bool min)
    {
        object? best = null;
        if (list is StructuralRow l)
        {
            foreach (var x in Items(l))
            {
                if (x is not null && (best is null || (min ? SqlValueOrder.Compare(x, best) < 0 : SqlValueOrder.Compare(x, best) > 0)))
                {
                    best = x;
                }
            }
        }

        return best;
    }

    /// <summary>A list with each element cast; NULL for NULL.</summary>
    public static object? Cast(object? value, Func<IReadOnlyList<object?>, object?> element) =>
        value is StructuralRow l ? Of(Items(l).Select(x => element([x]))) : null;

    // ---- resolution ----

    public static SqlListType RequireList(string name, ResolvedExpression e) =>
        e.Type as SqlListType
        ?? (e.Type is SqlNullType
            ? new SqlListType(SqlNullType.Instance, true)
            : throw new ResolveException($"{name.ToUpperInvariant()} takes a list, not {e.Type.Display}"));

    public static void RequireInteger(string name, ResolvedExpression e)
    {
        if (e.Type is not (SqlIntegerType or SqlBigintType or SqlNullType))
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes an integer, not {e.Type.Display}");
        }
    }

    /// <summary>
    /// A slice's bound: an integer, or a HUGEINT cast to BIGINT, range-checked, as DuckDB casts one (a HUGEINT is a
    /// SUM of integers under its dialect); DuckDB takes no HUGEINT as a list index.
    /// </summary>
    public static ResolvedExpression SliceBound(string name, ResolvedExpression e)
    {
        if (e.Type is SqlHugeintType)
        {
            return new ResolvedCast(e, new SqlBigintType(e.Type.Nullable));
        }

        RequireInteger(name, e);
        return e;
    }

    /// <summary><paramref name="e"/> as <paramref name="target"/>: itself, a typed NULL, or a cast.</summary>
    public static ResolvedExpression Coerce(ResolvedExpression e, SqlType target)
    {
        if (e is ResolvedLiteral { Kind: LiteralKind.Null } || e.Type is SqlNullType)
        {
            return new ResolvedLiteral(LiteralKind.Null, null, target.WithNullable(true));
        }

        return e.Type.WithNullable(true) == target.WithNullable(true) ? e : new ResolvedCast(e, target.WithNullable(e.Type.Nullable));
    }

    /// <summary>The element type both lists and the values share.</summary>
    public static SqlType CommonElement(IEnumerable<SqlType> types) =>
        types.Aggregate((SqlType)SqlNullType.Instance, TypeInference.CommonComparableType).WithNullable(true);

    public static bool AnyNullable(IEnumerable<ResolvedExpression> args) => args.Any(a => a.Type.Nullable);
}

/// <summary>
/// One LIST function: its resolution, and a call of a <see cref="ListValues"/> method over the boxed
/// arguments (or over an array of them, <paramref name="variadic"/>).
/// </summary>
internal sealed class ListFunction(
    string name,
    Func<string, IReadOnlyList<ResolvedExpression>, ResolvedFunctionCall> resolve,
    string method,
    bool variadic = false) : IScalarFunction
{
    private readonly MethodInfo _method = typeof(ListValues).GetMethod(method)!;

    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args) => resolve(name, args);

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg)
    {
        var args = BuiltinScalarFunctions.CompileArgs(fn, buildArg);
        return variadic
            ? Expression.Call(_method, Expression.NewArrayInit(typeof(object), args))
            : Expression.Call(_method, args);
    }

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>list_sort / array_sort (ASC by default) and list_reverse_sort, with an optional NULL order
/// (NULLS LAST by default, as DuckDB's): the options are constant strings.</summary>
internal sealed class ListSortFunction(string name, bool reverse) : IScalarFunction
{
    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        var list = ListValues.RequireList(name, args.Count > 0 ? args[0] : throw new ResolveException($"{name.ToUpperInvariant()} takes a list"));
        var options = args.Skip(1).Select(a => StructValues.Text(a)?.ToUpperInvariant()
            ?? throw new ResolveException($"{name.ToUpperInvariant()}'s options are constant strings")).ToList();
        var descending = reverse;
        var nullsFirst = false;
        foreach (var o in options)
        {
            switch (o)
            {
                case "ASC" when !reverse:
                    descending = false;
                    break;
                case "DESC" when !reverse:
                    descending = true;
                    break;
                case "NULLS FIRST":
                    nullsFirst = true;
                    break;
                case "NULLS LAST":
                    nullsFirst = false;
                    break;
                default:
                    throw new ResolveException($"{name.ToUpperInvariant()} does not take the option '{o}'");
            }
        }

        return new ResolvedFunctionCall(
            name,
            [
                args[0],
                new ResolvedLiteral(LiteralKind.Boolean, descending, new SqlBooleanType(false)),
                new ResolvedLiteral(LiteralKind.Boolean, nullsFirst, new SqlBooleanType(false)),
            ],
            list.WithNullable(args[0].Type.Nullable));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            typeof(ListValues).GetMethod(nameof(ListValues.Sort))!,
            buildArg(fn.Arguments[0]),
            Expression.Constant((bool)((ResolvedLiteral)fn.Arguments[1]).Value!),
            Expression.Constant((bool)((ResolvedLiteral)fn.Arguments[2]).Value!));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>array_to_string(list, sep) (also array_join): each non-NULL element cast to text, as CAST(x AS
/// VARCHAR) gives it.</summary>
internal sealed class ListToTextFunction(string name) : IScalarFunction
{
    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count != 2)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes a list and a separator");
        }

        ListValues.RequireList(name, args[0]);

        // The elements' text is the dialect's (SqlDialect.DuckDb writes DOUBLE and BOOLEAN as DuckDB does): stamped
        // here, as the element cast is built only when the call is compiled.
        return new ResolvedFunctionCall(name, [args[0], ListValues.Coerce(args[1], new SqlVarcharType(null, true))], new SqlVarcharType(null, args[0].Type.Nullable))
        {
            Dialect = SqlDialectMode.IsDuckDb ? SqlDialect.DuckDb : SqlDialect.Default,
        };
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg)
    {
        var element = ListValues.RequireList(name, fn.Arguments[0]).Element;
        var asText = element is SqlVarcharType or SqlNullType
            ? (Func<IReadOnlyList<object?>, object?>)(row => row[0])
            : ExpressionCompiler.CompileScalar(new ResolvedCast(new ResolvedColumn(0, element), new SqlVarcharType(null, true))
            {
                DuckDbText = fn.Dialect == SqlDialect.DuckDb,
            });
        return Expression.Call(
            typeof(ListValues).GetMethod(nameof(ListValues.ToText))!,
            buildArg(fn.Arguments[0]),
            buildArg(fn.Arguments[1]),
            Expression.Constant(asText));
    }

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>array_extract / list_extract / list_element and <c>x[i]</c>: a list's element, or a struct's
/// field by its name.</summary>
internal sealed class ElementFunction(string name) : IScalarFunction
{
    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count != 2)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes a value and an index");
        }

        if (args[0].Type is SqlStructType)
        {
            return new StructExtractFunction(name).Resolve(args);
        }

        var list = ListValues.RequireList(name, args[0]);
        ListValues.RequireInteger(name, args[1]);
        return new ResolvedFunctionCall(ListFunctions.ElementName, [args[0], args[1]], list.Element.WithNullable(true));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        throw new InvalidOperationException($"{name} resolves to an element or a field");

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;
}

/// <summary>len / length / array_length: a list's length, or a string's (the string function).</summary>
internal sealed class LengthDispatchFunction(string name) : IScalarFunction
{
    private static readonly LengthFunction Text = new();

    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args) =>
        args.Count == 1 && args[0].Type is SqlListType
            ? new ResolvedFunctionCall(ListFunctions.LengthName, args, new SqlBigintType(args[0].Type.Nullable))
            : Text.Resolve(args);

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Text.BuildStructural(fn, buildArg);

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) =>
        Text.BuildTyped(fn, a, t);
}

/// <summary>The LIST functions' registry entries and their resolution.</summary>
internal static class ListFunctions
{
    public const string ElementName = "$list_element";
    public const string LengthName = "$list_length";

    public static IEnumerable<IScalarFunction> All()
    {
        yield return new ListFunction("list_value", Pack, nameof(ListValues.Pack), variadic: true);
        yield return new ListFunction("list_pack", Pack, nameof(ListValues.Pack), variadic: true);
        yield return new ListFunction(ElementName, (n, a) => throw new InvalidOperationException(n), nameof(ListValues.Element));
        yield return new ElementFunction("array_extract");
        yield return new ElementFunction("list_extract");
        yield return new ElementFunction("list_element");
        foreach (var n in new[] { "array_slice", "list_slice" })
        {
            yield return new ListFunction(n, Slice, nameof(ListValues.Slice));
        }

        yield return new ListFunction(LengthName, (n, a) => throw new InvalidOperationException(n), nameof(ListValues.Length));
        yield return new LengthDispatchFunction("len");
        yield return new LengthDispatchFunction("array_length");
        foreach (var n in new[] { "list_contains", "array_contains", "list_has" })
        {
            yield return new ListFunction(n, Contains, nameof(ListValues.Contains));
        }

        foreach (var n in new[] { "list_position", "array_position", "list_indexof", "array_indexof" })
        {
            yield return new ListFunction(n, Position, nameof(ListValues.IndexOf));
        }

        foreach (var n in new[] { "list_concat", "array_concat", "list_cat", "array_cat" })
        {
            yield return new ListFunction(n, Concat, nameof(ListValues.Concat), variadic: true);
        }

        yield return new ListFunction("$list_concat_strict", Concat, nameof(ListValues.ConcatStrict), variadic: true);
        foreach (var n in new[] { "list_append", "array_append", "array_push_back" })
        {
            yield return new ListFunction(n, Append, nameof(ListValues.Append));
        }

        foreach (var n in new[] { "list_prepend", "array_prepend", "array_push_front" })
        {
            yield return new ListFunction(n, Prepend, nameof(ListValues.Prepend));
        }

        yield return new ListSortFunction("list_sort", reverse: false);
        yield return new ListSortFunction("array_sort", reverse: false);
        yield return new ListSortFunction("sort_array", reverse: false);
        yield return new ListSortFunction("list_reverse_sort", reverse: true);
        yield return new ListSortFunction("array_reverse_sort", reverse: true);
        foreach (var n in new[] { "list_distinct", "array_distinct" })
        {
            yield return new ListFunction(n, SameList, nameof(ListValues.Distinct));
        }

        foreach (var n in new[] { "list_reverse", "array_reverse" })
        {
            yield return new ListFunction(n, SameList, nameof(ListValues.Reverse));
        }

        yield return new ListFunction("flatten", Flatten, nameof(ListValues.Flatten));
        yield return new ListToTextFunction("array_to_string");
        yield return new ListToTextFunction("array_join");
        yield return new ListToTextFunction("list_to_string");
        yield return new ListFunction("range", Range, nameof(ListValues.Range));
        foreach (var n in new[] { "list_has_any", "array_has_any", "arrays_overlap" })
        {
            yield return new ListFunction(n, HasAny, nameof(ListValues.HasAny));
        }

        foreach (var n in new[] { "list_min", "array_min" })
        {
            yield return new ListFunction(n, ElementOf, nameof(ListValues.Min));
        }

        foreach (var n in new[] { "list_max", "array_max" })
        {
            yield return new ListFunction(n, ElementOf, nameof(ListValues.Max));
        }
    }

    private static ResolvedFunctionCall Pack(string name, IReadOnlyList<ResolvedExpression> args)
    {
        var element = ListValues.CommonElement(args.Select(a => a.Type));
        return new ResolvedFunctionCall(name, [.. args.Select(a => ListValues.Coerce(a, element))], new SqlListType(element, false));
    }

    private static ResolvedFunctionCall Slice(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count != 3)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes a list, a begin and an end");
        }

        var list = ListValues.RequireList(name, args[0]);
        var begin = ListValues.SliceBound(name, args[1]);
        var end = ListValues.SliceBound(name, args[2]);
        return new ResolvedFunctionCall(name, [args[0], begin, end], list.WithNullable(ListValues.AnyNullable(args)));
    }

    /// <summary>A list and a value of its element type: both cast to the type they share.</summary>
    private static (ResolvedExpression List, ResolvedExpression Value) ListAndValue(string name, ResolvedExpression list, ResolvedExpression value)
    {
        var type = ListValues.RequireList(name, list);
        var element = ListValues.CommonElement([type.Element, value.Type]);
        return (ListValues.Coerce(list, new SqlListType(element, list.Type.Nullable)), ListValues.Coerce(value, element));
    }

    private static ResolvedFunctionCall Contains(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 2);
        var (list, value) = ListAndValue(name, args[0], args[1]);
        return new ResolvedFunctionCall(name, [list, value], new SqlBooleanType(true));
    }

    private static ResolvedFunctionCall Position(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 2);
        var (list, value) = ListAndValue(name, args[0], args[1]);
        return new ResolvedFunctionCall(name, [list, value], new SqlBigintType(true));
    }

    private static ResolvedFunctionCall Append(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 2);
        var (list, value) = ListAndValue(name, args[0], args[1]);
        return new ResolvedFunctionCall(name, [list, value], new SqlListType(((SqlListType)list.Type).Element, false));
    }

    private static ResolvedFunctionCall Prepend(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 2);
        var (list, value) = ListAndValue(name, args[1], args[0]);
        return new ResolvedFunctionCall(name, [value, list], new SqlListType(((SqlListType)list.Type).Element, false));
    }

    /// <summary>list_concat, and <c>||</c> on lists: every list cast to their shared element type.</summary>
    internal static ResolvedFunctionCall Concat(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count < 2)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes two lists or more");
        }

        var element = ListValues.CommonElement(args.Select(a => ListValues.RequireList(name, a).Element));
        var strict = name == "$list_concat_strict";
        return new ResolvedFunctionCall(
            name,
            [.. args.Select(a => ListValues.Coerce(a, new SqlListType(element, a.Type.Nullable)))],
            new SqlListType(element, strict && ListValues.AnyNullable(args)));
    }

    private static ResolvedFunctionCall SameList(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 1);
        return new ResolvedFunctionCall(name, args, ListValues.RequireList(name, args[0]).WithNullable(args[0].Type.Nullable));
    }

    private static ResolvedFunctionCall Flatten(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 1);
        var inner = ListValues.RequireList(name, args[0]).Element switch
        {
            SqlListType list => list,
            SqlNullType => new SqlListType(SqlNullType.Instance, true),
            var other => throw new ResolveException($"FLATTEN takes a list of lists, not of {other.Display}"),
        };
        return new ResolvedFunctionCall(name, args, inner.WithNullable(args[0].Type.Nullable));
    }

    private static ResolvedFunctionCall Range(string name, IReadOnlyList<ResolvedExpression> args)
    {
        if (args.Count is < 1 or > 3)
        {
            throw new ResolveException("RANGE takes a stop, or a start, a stop and an optional step");
        }

        foreach (var a in args)
        {
            ListValues.RequireInteger(name, a);
        }

        var bigint = new SqlBigintType(true);
        ResolvedExpression[] full = args.Count switch
        {
            1 => [new ResolvedLiteral(LiteralKind.Integer, 0L, new SqlBigintType(false)), args[0], new ResolvedLiteral(LiteralKind.Integer, 1L, new SqlBigintType(false))],
            2 => [args[0], args[1], new ResolvedLiteral(LiteralKind.Integer, 1L, new SqlBigintType(false))],
            _ => args.ToArray(),
        };
        return new ResolvedFunctionCall(name, [.. full.Select(a => ListValues.Coerce(a, bigint))], new SqlListType(bigint, ListValues.AnyNullable(args)));
    }

    private static ResolvedFunctionCall HasAny(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 2);
        var element = ListValues.CommonElement(args.Select(a => ListValues.RequireList(name, a).Element));
        return new ResolvedFunctionCall(
            name, [.. args.Select(a => ListValues.Coerce(a, new SqlListType(element, a.Type.Nullable)))], new SqlBooleanType(true));
    }

    private static ResolvedFunctionCall ElementOf(string name, IReadOnlyList<ResolvedExpression> args)
    {
        Arity(name, args, 1);
        return new ResolvedFunctionCall(name, args, ListValues.RequireList(name, args[0]).Element.WithNullable(true));
    }

    private static void Arity(string name, IReadOnlyList<ResolvedExpression> args, int n)
    {
        if (args.Count != n)
        {
            throw new ResolveException($"{name.ToUpperInvariant()} takes {n} argument{(n == 1 ? string.Empty : "s")}");
        }
    }
}
