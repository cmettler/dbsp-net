// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// <c>$branch(b, 1, …, n)</c>: <c>b</c>, the branch a row of a trampoline names, if there is such a branch or it is
/// 0; else the step fails, as in DuckDB. Added by the resolver where it cannot see that every name is one.
/// </summary>
internal sealed class TrampolineBranchFunction : IScalarFunction
{
    public const string FunctionName = "$branch";

    public string Name => FunctionName;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args) => new(Name, args, args[0].Type.WithNullable(false));

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) => Expression.Call(
        Method(nameof(Boxed)), Expression.Convert(buildArg(fn.Arguments[0]), typeof(object)), Expression.Constant(Labels(fn)));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => Expression.Convert(
        Expression.Call(Method(nameof(Check)), Expression.Convert(t[0], typeof(long?)), Expression.Constant(Labels(fn))),
        fn.Type is SqlIntegerType ? typeof(int) : typeof(long));

    private static MethodInfo Method(string name) =>
        typeof(TrampolineBranchFunction).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

    private static HashSet<long> Labels(ResolvedFunctionCall fn) => [.. fn.Arguments.Skip(1)
        .Select(l => Convert.ToInt64(((ResolvedLiteral)l).Value, CultureInfo.InvariantCulture))];

    private static object? Boxed(object? label, HashSet<long> labels)
    {
        Check(label is null ? null : Convert.ToInt64(label, CultureInfo.InvariantCulture), labels);
        return label;
    }

    private static long Check(long? label, HashSet<long> labels)
    {
        if (label is { } l && (l == 0 || labels.Contains(l)))
        {
            return l;
        }

        var max = labels.Max();
        var expected = max == labels.Count && labels.Min() == 1
            ? $"0 to {max}"
            : $"0 or one of {string.Join(", ", labels.Order())}";
        throw new InputContractException(label is null
            ? $"TRAMPOLINE branch selector value may not be NULL (expected {expected})"
            : $"Invalid TRAMPOLINE branch selector value {label} (expected {expected})");
    }
}

/// <summary>
/// <c>$wave(w, b)</c>: the wave that branch <c>b</c>'s run over the wave <c>w</c> sends out. A wave is named by the way
/// that led to it, the branches from the start or the last merge on, as a hash of 128 bits: two ways of the same
/// length meet at the same value with a probability of about 2^-128, and the name needs no state, is the same on
/// every worker and after a restore. The columns that hold it are only there where two waves can meet
/// (<see cref="TrampolineRoutes"/>).
/// </summary>
internal sealed class TrampolineWaveFunction : IScalarFunction
{
    public const string FunctionName = "$wave";

    public string Name => FunctionName;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args) => new(Name, args, PerRound.WaveType);

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg) => Expression.Convert(
        Expression.Call(
            Method,
            Expression.Convert(Expression.Convert(buildArg(fn.Arguments[0]), typeof(object)), typeof(Int128)),
            Expression.Constant(Label(fn))),
        typeof(object));

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) =>
        t[0].Type == typeof(Int128) ? Expression.Call(Method, t[0], Expression.Constant(Label(fn))) : null;

    private static readonly MethodInfo Method =
        typeof(TrampolineWaveFunction).GetMethod(nameof(Next), BindingFlags.Static | BindingFlags.NonPublic)!;

    private static long Label(ResolvedFunctionCall fn) =>
        Convert.ToInt64(((ResolvedLiteral)fn.Arguments[1]).Value, CultureInfo.InvariantCulture);

    // Two rounds of a Feistel network over the halves, keyed by the label: for one label a permutation of the waves,
    // so waves that differ still differ after the same branch.
    private static Int128 Next(Int128 wave, long label)
    {
        var bits = (UInt128)wave;
        var low = (ulong)bits;
        var high = (ulong)(bits >> 64);
        var key = Mix((ulong)label + 0x9e3779b97f4a7c15UL);
        low ^= Mix(high + key);
        high ^= Mix(low + (key * 3));
        low ^= Mix(high ^ key);
        return (Int128)(((UInt128)high << 64) | low);
    }

    // The finalizer of SplitMix64 (Steele, Lea, Flood 2014).
    private static ulong Mix(ulong x)
    {
        x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9UL;
        x = (x ^ (x >> 27)) * 0x94d049bb133111ebUL;
        return x ^ (x >> 31);
    }
}
