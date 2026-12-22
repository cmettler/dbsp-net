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

namespace DbspNet.Sql.Expressions;

/// <summary>
/// The arguments of a call of a lambda function as the resolver hands them over (docs/design-lambdas.md): every
/// argument resolved except the lambdas, which the function binds itself with the parameter types it chooses
/// (<see cref="Bind"/> resolves the body with the parameters in scope, and may be called again with other types).
/// </summary>
internal sealed class LambdaArguments(
    string name,
    IReadOnlyList<ResolvedExpression?> values,
    IReadOnlyList<int> parameterCounts,
    Func<int, IReadOnlyList<SqlType>, ResolvedLambda> bind)
{
    public int Count => values.Count;

    public bool IsLambda(int i) => parameterCounts[i] >= 0;

    /// <summary>How many parameters the lambda at <paramref name="i"/> names.</summary>
    public int ParameterCount(int i) => parameterCounts[i];

    /// <summary>The value at <paramref name="i"/>: a lambda there is refused.</summary>
    public ResolvedExpression Value(int i) => values[i] ?? throw NoMatch();

    /// <summary>
    /// The list at <paramref name="i"/>, and its type: a LIST, or a list of untyped NULLs for an untyped NULL. Anything
    /// else is DuckDB's error.
    /// </summary>
    public (ResolvedExpression List, SqlListType Type) List(int i)
    {
        var list = Value(i);
        return list.Type switch
        {
            SqlListType type => (list, type),
            SqlNullType => (list, new SqlListType(SqlNullType.Instance, true)),
            _ => throw new ResolveException("Invalid LIST argument during lambda function binding!"),
        };
    }

    /// <summary>DuckDB's error for a call whose arguments the function does not take (a lambda missing or misplaced,
    /// too many or too few arguments), the arguments' types as DbspNet types them.</summary>
    public ResolveException NoMatch() => new(
        $"No function matches the given name and argument types '{name}(" +
        string.Join(", ", Enumerable.Range(0, Count).Select(i => IsLambda(i) ? "LAMBDA" : values[i]!.Type.Name)) +
        ")'. You might need to add explicit type casts.");

    /// <summary>The lambda at <paramref name="i"/>, its parameters typed <paramref name="types"/>.</summary>
    public ResolvedLambda Bind(int i, IReadOnlyList<SqlType> types) => bind(i, types);
}

/// <summary>A function that takes a lambda: the resolver resolves its calls through <see cref="Resolve"/>, never
/// through <see cref="IScalarFunction.Resolve"/>.</summary>
internal interface ILambdaFunction : IScalarFunction
{
    ResolvedFunctionCall Resolve(LambdaArguments args);
}

/// <summary>
/// DuckDB 2.0.1's lambda functions, with its names, its types and its NULL rules (docs/design-lambdas.md):
/// <c>list_transform</c>, <c>list_filter</c>, <c>list_reduce</c> (each with DuckDB's other names), <c>invoke</c>,
/// and the list comprehension the parser makes a call of <see cref="ComprehensionName"/>. A lambda compiles to a
/// delegate whose body reads the row and the parameters of the lambdas around it (<see cref="ExpressionCompiler"/>);
/// <see cref="LambdaValues"/> runs it over a list's elements. The typed path has none of them, so a query with one
/// compiles structurally.
/// </summary>
internal static class LambdaFunctions
{
    /// <summary>The call a list comprehension is: <c>(list, lambda x[, i]: element[, lambda x[, i]: condition])</c>.</summary>
    public const string ComprehensionName = "$list_comprehension";

    public static IEnumerable<IScalarFunction> All()
    {
        foreach (var n in new[] { "list_transform", "list_apply", "array_transform", "array_apply", "apply" })
        {
            yield return new ListTransformFunction(n);
        }

        foreach (var n in new[] { "list_filter", "array_filter", "filter" })
        {
            yield return new ListFilterFunction(n);
        }

        foreach (var n in new[] { "list_reduce", "array_reduce", "reduce" })
        {
            yield return new ListReduceFunction(n);
        }

        yield return new InvokeFunction();
        yield return new ListComprehensionFunction();
    }

    /// <summary>The types of a lambda over a list's elements: the element, and its 1-based index (a BIGINT).</summary>
    public static IReadOnlyList<SqlType> ElementParameters(int count, SqlListType list) => count switch
    {
        1 => [list.Element],
        2 => [list.Element, new SqlBigintType(false)],
        _ => throw new ResolveException("This lambda function only supports up to two lambda parameters!"),
    };

    /// <summary>A lambda that is a condition: its body as a BOOLEAN (DuckDB casts it; a NULL keeps nothing). A body of a
    /// type that does not cast to BOOLEAN is DuckDB's error.</summary>
    public static ResolvedLambda AsCondition(ResolvedLambda lambda) =>
        lambda.Body.Type is SqlBooleanType or SqlNullType
            ? lambda
            : TypeInference.CastsToBoolean(lambda.Body.Type)
                ? lambda with { Body = new ResolvedCast(lambda.Body, new SqlBooleanType(lambda.Body.Type.Nullable)), Type = new SqlBooleanType(lambda.Body.Type.Nullable) }
                : throw new ResolveException(TypeInference.NoCastToBoolean(lambda.Body.Type));

    /// <summary><paramref name="lambda"/>'s delegate (built by <see cref="ExpressionCompiler"/>) with unused
    /// parameters after its own, up to <paramref name="arity"/>, so one runtime method takes every lambda of a
    /// function.</summary>
    public static Expression Padded(Expression lambda, int arity)
    {
        var built = (LambdaExpression)lambda;
        if (built.Parameters.Count == arity)
        {
            return built;
        }

        var parameters = built.Parameters.ToList();
        while (parameters.Count < arity)
        {
            parameters.Add(Expression.Parameter(typeof(object), "unused" + parameters.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        return Expression.Lambda(Expression.GetFuncType([.. parameters.Select(_ => typeof(object)), typeof(object)]), built.Body, parameters);
    }

    public static MethodInfo Method(string name) => typeof(LambdaValues).GetMethod(name)!;
}

/// <summary>A lambda function's resolution; no other path resolves one.</summary>
internal abstract class LambdaFunction(string name) : ILambdaFunction
{
    public string Name => name;

    public abstract ResolvedFunctionCall Resolve(LambdaArguments args);

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args) =>
        throw new ResolveException($"{name.ToUpperInvariant()} takes a lambda");

    public abstract Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg);

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;

    /// <summary>The call's list (its first argument) and lambda (its second), as list_transform and list_filter
    /// take them.</summary>
    protected static (ResolvedExpression List, SqlListType Type) ListAndLambda(LambdaArguments args)
    {
        if (args.Count != 2 || !args.IsLambda(1))
        {
            throw args.NoMatch();
        }

        return args.List(0);
    }

    /// <summary>A call's type over its <paramref name="list"/>: an untyped NULL list makes it an untyped NULL, as in
    /// DuckDB.</summary>
    protected static SqlType Over(ResolvedExpression list, SqlType type) => list.Type is SqlNullType ? SqlNullType.Instance : type;
}

/// <summary><c>list_transform(list, lambda x[, i]: e)</c> (also <c>list_apply</c>, <c>array_transform</c>,
/// <c>array_apply</c>, <c>apply</c>): the list of <c>e</c> for each element; NULL for a NULL list.</summary>
internal sealed class ListTransformFunction(string name) : LambdaFunction(name)
{
    public override ResolvedFunctionCall Resolve(LambdaArguments args)
    {
        var (list, type) = ListAndLambda(args);
        var lambda = args.Bind(1, LambdaFunctions.ElementParameters(args.ParameterCount(1), type));
        return new ResolvedFunctionCall("list_transform", [list, lambda], Over(list, new SqlListType(lambda.Type.WithNullable(true), list.Type.Nullable)));
    }

    public override Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            LambdaFunctions.Method(nameof(LambdaValues.Transform)),
            buildArg(fn.Arguments[0]),
            LambdaFunctions.Padded(buildArg(fn.Arguments[1]), 2),
            Expression.Constant(((ResolvedLambda)fn.Arguments[1]).Parameters.Count == 2));
}

/// <summary><c>list_filter(list, lambda x[, i]: condition)</c> (also <c>array_filter</c>, <c>filter</c>): the
/// elements whose condition is true, the condition cast to BOOLEAN; NULL for a NULL list.</summary>
internal sealed class ListFilterFunction(string name) : LambdaFunction(name)
{
    public override ResolvedFunctionCall Resolve(LambdaArguments args)
    {
        var (list, type) = ListAndLambda(args);
        var lambda = LambdaFunctions.AsCondition(args.Bind(1, LambdaFunctions.ElementParameters(args.ParameterCount(1), type)));
        return new ResolvedFunctionCall("list_filter", [list, lambda], Over(list, type.WithNullable(list.Type.Nullable)));
    }

    public override Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            LambdaFunctions.Method(nameof(LambdaValues.Filter)),
            buildArg(fn.Arguments[0]),
            LambdaFunctions.Padded(buildArg(fn.Arguments[1]), 2),
            Expression.Constant(((ResolvedLambda)fn.Arguments[1]).Parameters.Count == 2));
}

/// <summary>
/// The list comprehension <c>[e FOR x[, i] IN list [IF condition]]</c>, the call
/// <c>$list_comprehension(list, lambda x[, i]: e[, lambda x[, i]: condition])</c>: <c>e</c> for each element whose
/// condition is true, computed only there, <c>i</c> the element's index in <c>list</c> (as DuckDB gives it).
/// </summary>
internal sealed class ListComprehensionFunction() : LambdaFunction(LambdaFunctions.ComprehensionName)
{
    public override ResolvedFunctionCall Resolve(LambdaArguments args)
    {
        var (list, type) = args.List(0);
        var parameters = LambdaFunctions.ElementParameters(args.ParameterCount(1), type);
        var element = args.Bind(1, parameters);
        ResolvedExpression[] resolved = args.Count == 2
            ? [list, element]
            : [list, element, LambdaFunctions.AsCondition(args.Bind(2, parameters))];
        return new ResolvedFunctionCall(Name, resolved, Over(list, new SqlListType(element.Type.WithNullable(true), list.Type.Nullable)));
    }

    public override Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Call(
            LambdaFunctions.Method(nameof(LambdaValues.Comprehension)),
            buildArg(fn.Arguments[0]),
            LambdaFunctions.Padded(buildArg(fn.Arguments[1]), 2),
            fn.Arguments.Count == 3
                ? LambdaFunctions.Padded(buildArg(fn.Arguments[2]), 2)
                : Expression.Constant(null, typeof(Func<object?, object?, object?>)),
            Expression.Constant(((ResolvedLambda)fn.Arguments[1]).Parameters.Count == 2));
}

/// <summary>
/// <c>list_reduce(list, lambda a, b[, i]: e[, initial])</c> (also <c>array_reduce</c>, <c>reduce</c>): the list
/// folded from the left, <c>a</c> the accumulator, <c>b</c> the next element, <c>i</c> its 1-based index; without an
/// initial value the first element starts it (an empty list is an error), with one an empty list gives it. NULL for a
/// NULL list; NULL elements are passed to the lambda. The accumulator's type is DuckDB 2.0.1's (see
/// <see cref="Resolve"/>).
/// </summary>
internal sealed class ListReduceFunction(string name) : LambdaFunction(name)
{
    /// <summary>
    /// DuckDB's rule (its <c>MaybeRebindListReduceLambda</c> and <c>ListReduceBind</c>): the lambda is bound with
    /// <c>a</c> the initial value's type, or without one the element's, giving <c>R</c>; the accumulator is the
    /// larger of that type and <c>R</c> (<see cref="MaxType"/>, an error where there is none). With an initial value,
    /// or where the accumulator is not the element's type, the lambda is bound again with <c>a</c> the accumulator's
    /// type, and its body cast to it where a DECIMAL is involved. The result's type is the larger of the starting type
    /// and the body's, the body and the initial value cast to it. Where that is wider than the type <c>a</c> was bound
    /// with (a body that widens its accumulator, which DuckDB reads with the type it bound), the lambda is bound again,
    /// until the types settle.
    /// </summary>
    public override ResolvedFunctionCall Resolve(LambdaArguments args)
    {
        if (args.Count is not (2 or 3) || !args.IsLambda(1))
        {
            throw args.NoMatch();
        }

        var (list, type) = args.List(0);
        var count = args.ParameterCount(1);
        if (count is not (2 or 3))
        {
            throw new ResolveException("list_reduce expects a function with 2 or 3 arguments");
        }

        var initial = args.Count == 3 ? args.Value(2) : null;
        var start = initial?.Type ?? type.Element;
        var lambda = Bind(start);
        var accumulator = Max(start, lambda.Type);
        if (initial is not null || !Same(accumulator, type.Element))
        {
            for (var round = 0; ; round++)
            {
                lambda = Bind(accumulator);
                if (!Same(lambda.Type, accumulator) && (ContainsDecimal(lambda.Type) || ContainsDecimal(accumulator)))
                {
                    lambda = Cast(lambda, accumulator);
                }

                var settled = Max(start, lambda.Type);
                if (Same(settled, accumulator))
                {
                    break;
                }

                if (round == 3)
                {
                    throw new ResolveException(
                        $"LIST_REDUCE's lambda gives {lambda.Type.Name} for an accumulator of {accumulator.Name}: its type does not settle");
                }

                accumulator = settled;
            }
        }

        accumulator = accumulator.WithNullable(true);
        lambda = Cast(lambda, accumulator);
        ResolvedExpression[] resolved = initial is not null
            ? [list, lambda, ListValues.Coerce(initial, accumulator)]
            : Same(type.Element, accumulator)
                ? [list, lambda]
                : [list, lambda, new ResolvedLambda([type.Element], new ResolvedCast(new ResolvedLambdaParameter(0, 0, type.Element), accumulator), accumulator)];
        return new ResolvedFunctionCall("list_reduce", resolved, Over(list, accumulator));

        ResolvedLambda Bind(SqlType a) =>
            args.Bind(1, count == 2 ? [a.WithNullable(true), type.Element] : [a.WithNullable(true), type.Element, new SqlBigintType(false)]);

        SqlType Max(SqlType a, SqlType r) =>
            MaxType(a, r) ?? throw new ResolveException(initial is null
                ? $"No common super type between list element type {type.Element.Name} and lambda return type {r.Name}"
                : $"No common super type between initial value type {initial.Type.Name} and lambda return type {r.Name}");
    }

    public override Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg)
    {
        var list = buildArg(fn.Arguments[0]);
        var reducer = LambdaFunctions.Padded(buildArg(fn.Arguments[1]), 3);
        var withIndex = Expression.Constant(((ResolvedLambda)fn.Arguments[1]).Parameters.Count == 3);
        return fn.Arguments.Count switch
        {
            2 => Expression.Call(LambdaFunctions.Method(nameof(LambdaValues.Reduce)), list, reducer, Expression.Constant(null, typeof(Func<object?, object?>)), withIndex),
            _ when fn.Arguments[2] is ResolvedLambda => Expression.Call(LambdaFunctions.Method(nameof(LambdaValues.Reduce)), list, reducer, buildArg(fn.Arguments[2]), withIndex),
            _ => Expression.Call(LambdaFunctions.Method(nameof(LambdaValues.ReduceFrom)), list, reducer, buildArg(fn.Arguments[2]), withIndex),
        };
    }

    private static bool Same(SqlType a, SqlType b) => a.WithNullable(true).Equals(b.WithNullable(true));

    private static ResolvedLambda Cast(ResolvedLambda lambda, SqlType type) =>
        Same(lambda.Type, type) ? lambda : lambda with { Body = ListValues.Coerce(lambda.Body, type.WithNullable(true)), Type = type.WithNullable(true) };

    private static bool ContainsDecimal(SqlType t) => t switch
    {
        SqlDecimalType => true,
        SqlListType l => ContainsDecimal(l.Element),
        SqlStructType s => s.Fields.Any(f => ContainsDecimal(f.Type)),
        _ => false,
    };

    /// <summary>
    /// DuckDB's larger of two types (its <c>TryGetMaxLogicalType</c>), or null where neither casts to the other
    /// implicitly: an integer with a DECIMAL is a DECIMAL wide enough for both (an INTEGER as 10 digits, a BIGINT as
    /// 19, a HUGEINT as 38), two DECIMALs keep the larger integral part and the larger scale (at most 38 digits), a
    /// REAL or DOUBLE takes any number, a BOOLEAN widens to an integer type; lists element by element; any other pair
    /// as a comparison unifies them.
    /// </summary>
    internal static SqlType? MaxType(SqlType a, SqlType b)
    {
        var nullable = a.Nullable || b.Nullable;
        if (a is SqlNullType)
        {
            return b.WithNullable(true);
        }

        if (b is SqlNullType || Same(a, b))
        {
            return a.WithNullable(nullable);
        }

        // A BOOLEAN widens to an integer type, as DuckDB's implicit cast does (to no DECIMAL, REAL or DOUBLE).
        if (a is SqlBooleanType && b is SqlIntegerType or SqlBigintType or SqlHugeintType)
        {
            return b.WithNullable(nullable);
        }

        if (b is SqlBooleanType && a is SqlIntegerType or SqlBigintType or SqlHugeintType)
        {
            return a.WithNullable(nullable);
        }

        if (TypeInference.IsNumeric(a) && TypeInference.IsNumeric(b)
            && a is not (SqlRealType or SqlDoubleType) && b is not (SqlRealType or SqlDoubleType)
            && (a is SqlDecimalType || b is SqlDecimalType))
        {
            var (ai, @as) = Digits(a);
            var (bi, bs) = Digits(b);
            var scale = Math.Max(@as, bs);
            return new SqlDecimalType(Math.Min(38, scale + Math.Max(ai, bi)), scale, nullable);
        }

        if (a is SqlListType la && b is SqlListType lb)
        {
            return MaxType(la.Element, lb.Element) is { } element ? new SqlListType(element.WithNullable(true), nullable) : null;
        }

        try
        {
            return TypeInference.CommonComparableType(a, b).WithNullable(nullable);
        }
        catch (ResolveException)
        {
            return null;
        }

        // The integral digits and the scale of a DECIMAL, or of an integer read as one.
        static (int Integral, int Scale) Digits(SqlType t) => t switch
        {
            SqlDecimalType d => (d.Precision - d.Scale, d.Scale),
            SqlIntegerType => (10, 0),
            SqlBigintType => (19, 0),
            _ => (38, 0),
        };
    }
}

/// <summary><c>invoke(lambda x, y: e, a, b)</c>: the lambda applied to the values, each parameter of its value's
/// type.</summary>
internal sealed class InvokeFunction() : LambdaFunction("invoke")
{
    public override ResolvedFunctionCall Resolve(LambdaArguments args)
    {
        if (args.Count == 0 || !args.IsLambda(0))
        {
            throw args.NoMatch();
        }

        var count = args.ParameterCount(0);
        var values = Enumerable.Range(1, args.Count - 1).Select(args.Value).ToList();
        if (count != values.Count)
        {
            throw new ResolveException(
                "The number of lambda parameters does not match the number of arguments passed to the 'invoke' function, " +
                $"expected {(count > values.Count ? "at least " : "")}{count}, got {values.Count}.");
        }

        var lambda = args.Bind(0, [.. values.Select(v => v.Type)]);
        return new ResolvedFunctionCall(Name, [lambda, .. values], lambda.Type);
    }

    public override Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Invoke(buildArg(fn.Arguments[0]), fn.Arguments.Skip(1).Select(buildArg));
}

/// <summary>The runtime of the lambda functions over boxed values: a list is a <see cref="StructuralRow"/> of its
/// elements, a lambda a delegate over its boxed parameters, an index a boxed BIGINT (null where the lambda takes
/// none).</summary>
internal static class LambdaValues
{
    public static object? Transform(object? list, Func<object?, object?, object?> f, bool withIndex)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var items = new object?[l.Count];
        for (var k = 0; k < items.Length; k++)
        {
            items[k] = f(l[k], withIndex ? (long)k + 1 : null);
        }

        return new StructuralRow(items);
    }

    public static object? Filter(object? list, Func<object?, object?, object?> keep, bool withIndex) =>
        Comprehension(list, null, keep, withIndex);

    /// <summary>The <paramref name="element"/> (or the element itself, for none) of each element whose
    /// <paramref name="keep"/> is true (every element, for none).</summary>
    public static object? Comprehension(
        object? list, Func<object?, object?, object?>? element, Func<object?, object?, object?>? keep, bool withIndex)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var items = new List<object?>(l.Count);
        for (var k = 0; k < l.Count; k++)
        {
            var index = withIndex ? (object)((long)k + 1) : null;
            if (keep is null || keep(l[k], index) is true)
            {
                items.Add(element is null ? l[k] : element(l[k], index));
            }
        }

        return new StructuralRow([.. items]);
    }

    /// <summary>list_reduce without an initial value: the first element (through <paramref name="first"/>, its cast
    /// to the accumulator's type, where there is one) starts it.</summary>
    public static object? Reduce(
        object? list, Func<object?, object?, object?, object?> f, Func<object?, object?>? first, bool withIndex)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        if (l.Count == 0)
        {
            throw new ArgumentException("Cannot perform list_reduce on an empty input list");
        }

        var accumulator = first is null ? l[0] : first(l[0]);
        for (var k = 1; k < l.Count; k++)
        {
            accumulator = f(accumulator, l[k], withIndex ? (long)k + 1 : null);
        }

        return accumulator;
    }

    /// <summary>list_reduce from an initial value.</summary>
    public static object? ReduceFrom(object? list, Func<object?, object?, object?, object?> f, object? initial, bool withIndex)
    {
        if (list is not StructuralRow l)
        {
            return null;
        }

        var accumulator = initial;
        for (var k = 0; k < l.Count; k++)
        {
            accumulator = f(accumulator, l[k], withIndex ? (long)k + 1 : null);
        }

        return accumulator;
    }
}
