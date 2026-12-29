// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// The trigonometric functions and their companions, with DuckDB 2.0.1's names and meaning: <c>sin</c>,
/// <c>cos</c>, <c>tan</c>, <c>cot</c>, <c>asin</c>, <c>acos</c>, <c>atan</c>, <c>atan2(y, x)</c>,
/// <c>degrees</c>, <c>radians</c> and <c>pi()</c>. Every argument widens to DOUBLE and the result is a
/// DOUBLE, NULL when an argument is. DuckDB's default is IEEE: <c>asin(2)</c> and <c>sin(inf)</c> are NaN,
/// <c>cot(0)</c> is infinity, never an error.
/// </summary>
internal sealed class DoubleMathFunction(string name, MethodInfo method) : IScalarFunction
{
    public string Name => name;

    /// <summary>The functions of this kind, each over its runtime method.</summary>
    public static IEnumerable<IScalarFunction> All() =>
    [
        new DoubleMathFunction("sin", Of(nameof(Math.Sin))),
        new DoubleMathFunction("cos", Of(nameof(Math.Cos))),
        new DoubleMathFunction("tan", Of(nameof(Math.Tan))),
        new DoubleMathFunction("asin", Of(nameof(Math.Asin))),
        new DoubleMathFunction("acos", Of(nameof(Math.Acos))),
        new DoubleMathFunction("atan", Of(nameof(Math.Atan))),
        new DoubleMathFunction("atan2", typeof(MathRuntime).GetMethod(nameof(MathRuntime.Atan2))!),
        new DoubleMathFunction("cot", typeof(MathRuntime).GetMethod(nameof(MathRuntime.Cot))!),
        new DoubleMathFunction("degrees", typeof(MathRuntime).GetMethod(nameof(MathRuntime.Degrees))!),
        new DoubleMathFunction("radians", typeof(MathRuntime).GetMethod(nameof(MathRuntime.Radians))!),
        new PiFunction(),
    ];

    private static MethodInfo Of(string math) =>
        typeof(Math).GetMethod(math, [typeof(double)])!;

    private int Arity => method.GetParameters().Length;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        BuiltinScalarFunctions.RequireArity(name, args, Arity);
        foreach (var a in args.Where(a => a.Type is not SqlNullType))
        {
            BuiltinScalarFunctions.RequireNumeric(name, a);
        }

        return new ResolvedFunctionCall(
            name,
            [.. args.Select(a => BuiltinScalarFunctions.MaybeCast(a, new SqlDoubleType(a.Type.Nullable)))],
            new SqlDoubleType(BuiltinScalarFunctions.AnyNullable(args)));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        ExpressionCompiler.Once(BuiltinScalarFunctions.CompileArgs(fn, buildArg), o =>
        {
            Expression isNull = Expression.Equal(o[0], BuiltinScalarFunctions.NullObject);
            for (var i = 1; i < o.Length; i++)
            {
                isNull = Expression.OrElse(isNull, Expression.Equal(o[i], BuiltinScalarFunctions.NullObject));
            }

            var call = Expression.Call(method, o.Select(x => Expression.Convert(x, typeof(double))));
            return Expression.Condition(isNull, BuiltinScalarFunctions.NullObject, Expression.Convert(call, typeof(object)));
        });

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) =>
        Arity == 1
            ? TypedExpressionCompiler.PropagateUnary(t[0], v => Expression.Call(method, v))
            : TypedExpressionCompiler.PropagateBinary(t[0], t[1], (y, x) => Expression.Call(method, y, x));
}

/// <summary><c>pi()</c>: π as a DOUBLE.</summary>
internal sealed class PiFunction : IScalarFunction
{
    public string Name => "pi";

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        BuiltinScalarFunctions.RequireArity(Name, args, 0);
        return new ResolvedFunctionCall(Name, args, new SqlDoubleType(false));
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) =>
        Expression.Constant(Math.PI, typeof(object));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) =>
        Expression.Constant(Math.PI);
}

/// <summary>The functions <see cref="Math"/> lacks, computed as DuckDB computes them, and those that would tell -0.0 from 0.0, which
/// are one value (<see cref="SqlCasts.CanonicalZero(double)"/>).</summary>
internal static class MathRuntime
{
    /// <summary>The cotangent, <c>1 / tan(x)</c>.</summary>
    public static double Cot(double x) => 1.0 / Math.Tan(SqlCasts.CanonicalZero(x));

    /// <summary>The angle of the point (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static double Atan2(double y, double x) => Math.Atan2(SqlCasts.CanonicalZero(y), SqlCasts.CanonicalZero(x));

    /// <summary><paramref name="x"/> to the power <paramref name="y"/>. A negative odd one takes the two zeros to the two
    /// infinities.</summary>
    public static double Pow(double x, double y) => Math.Pow(SqlCasts.CanonicalZero(x), y);

    /// <summary>Radians to degrees, <c>x · (180 / π)</c>.</summary>
    public static double Degrees(double x) => x * (180 / Math.PI);

    /// <summary>Degrees to radians, <c>x · (π / 180)</c>.</summary>
    public static double Radians(double x) => x * (Math.PI / 180);
}
