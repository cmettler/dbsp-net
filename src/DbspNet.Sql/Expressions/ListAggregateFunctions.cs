// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Clast.DatabaseDecimal.Values;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using LiteralKind = DbspNet.Sql.Parser.Ast.LiteralKind;

namespace DbspNet.Sql.Expressions;

/// <summary>
/// DuckDB 2.0.1's <c>list_aggregate(list, name, extra…)</c> (also <c>list_aggr</c>, <c>array_aggregate</c>,
/// <c>array_aggr</c>) and its macros <c>list_sum</c>, <c>list_avg</c>, … (each <c>list_aggregate(l, 'name')</c>):
/// the aggregate the constant <c>name</c> names, over one row's list (docs/design-list-functions.md). Every spelling
/// resolves to one call of <see cref="CallName"/> whose arguments are the list, the aggregate's name as a literal and its
/// constant extra arguments, so two spellings of one aggregate are one expression. A NULL list gives NULL; an untyped
/// NULL list an untyped NULL whatever the name, as in DuckDB. The typed path has none, so a query with one compiles
/// structurally.
/// </summary>
internal sealed class ListAggregateFunction(string name, string? aggregate) : IScalarFunction
{
    /// <summary>The name every spelling resolves to.</summary>
    public const string CallName = "list_aggregate";

    public string Name => name;

    public ResolvedFunctionCall Resolve(IReadOnlyList<ResolvedExpression> args)
    {
        var fixedName = aggregate is not null;
        if (args.Count < (fixedName ? 1 : 2) || (fixedName && args.Count != 1))
        {
            throw new ResolveException(
                $"No function matches the given name and argument types '{name}({string.Join(", ", args.Select(a => a.Type.Name))})'. " +
                "You might need to add explicit type casts.");
        }

        var list = args[0];
        string spelled;
        if (fixedName)
        {
            spelled = aggregate!;
        }
        else
        {
            spelled = args[1] switch
            {
                ResolvedLiteral { Kind: LiteralKind.Null } => "NULL",
                var n => StructValues.Text(n) ?? throw new ResolveException(
                    $"The \"function_name\" argument in function \"{name}\" must be a constant expression"),
            };
        }

        var extras = fixedName ? [] : args.Skip(2).ToList();

        // An untyped NULL list: an untyped NULL, whatever the aggregate (DuckDB binds none).
        if (list.Type is SqlNullType)
        {
            return new ResolvedFunctionCall(CallName, [list, NameLiteral(spelled.ToLowerInvariant()), .. extras], SqlNullType.Instance);
        }

        if (list.Type is not SqlListType listType)
        {
            throw new ResolveException(
                $"No function matches the given name and argument types '{name}({string.Join(", ", args.Select(a => a.Type.Name))})'. " +
                "You might need to add explicit type casts.");
        }

        var found = ListAggregates.Find(spelled);
        var element = found.Element(listType.Element);
        var resolvedExtras = found.ResolveExtras(element, extras);
        var type = found.Type(element, listType.Nullable);
        return new ResolvedFunctionCall(CallName, [list, NameLiteral(found.Name), .. resolvedExtras], type)
        {
            Dialect = SqlDialectMode.IsDuckDb ? SqlDialect.DuckDb : SqlDialect.Default,
        };
    }

    public Expression BuildStructural(ResolvedFunctionCall fn, Func<ResolvedExpression, Expression> buildArg)
    {
        if (fn.Type is SqlNullType)
        {
            return Expression.Constant(null, typeof(object));
        }

        var found = ListAggregates.Find(StructValues.Text(fn.Arguments[1])!);
        var element = found.Element(((SqlListType)fn.Arguments[0].Type).Element);
        var fold = found.Build(element, fn.Type, fn.Arguments.Skip(2).ToList(), fn.Dialect);
        return Expression.Call(
            typeof(ListAggregates).GetMethod(nameof(ListAggregates.Apply))!,
            buildArg(fn.Arguments[0]),
            Expression.Constant(fold));
    }

    public Expression? BuildTyped(ResolvedFunctionCall fn, IReadOnlyList<ResolvedExpression> a, Expression[] t) => null;

    private static ResolvedLiteral NameLiteral(string text) =>
        new(LiteralKind.String, Utf8String.Of(text), new SqlVarcharType(null, false));
}

/// <summary>One aggregate a list can be folded with: its type over the list's element type, and the fold.</summary>
internal abstract class ListAggregate(string name)
{
    /// <summary>DuckDB's name of the aggregate, lower case.</summary>
    public string Name => name;

    /// <summary>The element type an untyped NULL element is read as (DuckDB binds the aggregate's first overload
    /// that takes one).</summary>
    protected virtual SqlType NullElement => SqlNullType.Instance;

    /// <summary>The element type the aggregate reads: <paramref name="element"/>, an untyped NULL as
    /// <see cref="NullElement"/>.</summary>
    public SqlType Element(SqlType element) => element is SqlNullType ? NullElement : element;

    /// <summary>The aggregate's constant arguments after the list's elements; it takes none unless it says so.</summary>
    public virtual IReadOnlyList<ResolvedExpression> ResolveExtras(SqlType element, IReadOnlyList<ResolvedExpression> extras) =>
        extras.Count == 0
            ? extras
            : throw ListAggregates.NoMatch(name, [element, .. extras.Select(e => e.Type)]);

    /// <summary>The result's type over a list of <paramref name="element"/>; a refusal where the aggregate takes no
    /// such value.</summary>
    public abstract SqlType Type(SqlType element, bool listNullable);

    /// <summary>The fold over a non-NULL list's elements.</summary>
    public abstract Func<StructuralRow, object?> Build(SqlType element, SqlType result, IReadOnlyList<ResolvedExpression> extras, SqlDialect dialect);

    /// <summary>DuckDB's refusal of a value the aggregate takes no overload for.</summary>
    protected ResolveException NoMatch(SqlType element) => ListAggregates.NoMatch(name, [element]);
}

/// <summary>An aggregate DbspNet has as a regular aggregate: typed and computed by that aggregate
/// (<see cref="Resolver.ComputeAggregateResultType"/>, <see cref="SqlAggregator.Compute"/>) over the elements as rows,
/// DOUBLE sums exact, so a list gives what the aggregate gives over the same values. The aggregator is built for the
/// element's type, the result's and the dialect (a DECIMAL sum's errors are DuckDB's under
/// <see cref="SqlDialect.DuckDb"/>).</summary>
internal sealed class RegularListAggregate(
    string name, AggregateKind kind, Func<SqlType, bool> takes, SqlType nullElement, Func<SqlType, SqlType, SqlDialect, SqlAggregator> aggregator)
    : ListAggregate(name)
{
    protected override SqlType NullElement => nullElement;

    public override SqlType Type(SqlType element, bool listNullable)
    {
        if (!takes(element))
        {
            throw NoMatch(element);
        }

        // A BOOLEAN sums as an INTEGER, as DuckDB's sum(BOOLEAN) counts the true ones.
        var result = Resolver.ComputeAggregateResultType(kind, element is SqlBooleanType ? new SqlIntegerType(true) : element);
        return kind is AggregateKind.ApproxCountDistinct ? result.WithNullable(listNullable) : result.WithNullable(true);
    }

    public override Func<StructuralRow, object?> Build(SqlType element, SqlType result, IReadOnlyList<ResolvedExpression> extras, SqlDialect dialect)
    {
        var fold = aggregator(element, result, dialect);

        // A list's order is part of its value, so its sum is DuckDB's running one: a HUGEINT or DECIMAL partial sum past
        // the 128-bit range is DuckDB's overflow, even where the total fits (DbspNet's SUM checks only the total, which
        // an incremental sum needs). An INTEGER or BIGINT list's partial sums cannot leave the range.
        if (kind is AggregateKind.Sum or AggregateKind.Avg && element is SqlHugeintType or SqlDecimalType)
        {
            return list =>
            {
                RunningSum(list);
                return fold.Compute(new ListElementRows(list));
            };
        }

        return list => fold.Compute(new ListElementRows(list));
    }

    /// <summary>The elements (HUGEINTs or DECIMAL mantissas) added from the left, as DuckDB's sum adds them: an
    /// <see cref="OverflowException"/> with DuckDB's message where a partial sum leaves the 128-bit range.</summary>
    private static void RunningSum(StructuralRow list)
    {
        Int128 sum = 0;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not { } x)
            {
                continue;
            }

            var v = x is Decimal128 d ? d.Mantissa : (Int128)x;
            var next = sum + v;
            if ((v > 0 && next < sum) || (v < 0 && next > sum))
            {
                throw new OverflowException($"Overflow in HUGEINT addition: {sum} + {v}");
            }

            sum = next;
        }
    }
}

/// <summary>An aggregate over the non-NULL elements in the list's order, written out here.</summary>
internal sealed class FoldListAggregate(
    string name,
    Func<SqlType, bool> takes,
    Func<SqlType, SqlType> type,
    Func<SqlType, Func<StructuralRow, object?>> fold,
    SqlType? nullElement = null,
    bool nullableOnlyWithTheList = false)
    : ListAggregate(name)
{
    protected override SqlType NullElement => nullElement ?? SqlNullType.Instance;

    public override SqlType Type(SqlType element, bool listNullable) =>
        takes(element)
            ? type(element).WithNullable(nullableOnlyWithTheList ? listNullable : true)
            : throw NoMatch(element);

    public override Func<StructuralRow, object?> Build(SqlType element, SqlType result, IReadOnlyList<ResolvedExpression> extras, SqlDialect dialect) =>
        fold(element);
}

/// <summary><c>string_agg</c> (also <c>group_concat</c>, <c>listagg</c>): the non-NULL elements as text, as
/// <c>CAST(x AS VARCHAR)</c> writes it in the dialect, joined by a constant separator (<c>,</c> when there is
/// none or it is NULL); NULL where there is no non-NULL element.</summary>
internal sealed class StringAggListAggregate(string name) : ListAggregate(name)
{
    protected override SqlType NullElement => new SqlVarcharType(null, true);

    public override IReadOnlyList<ResolvedExpression> ResolveExtras(SqlType element, IReadOnlyList<ResolvedExpression> extras)
    {
        if (extras.Count == 0)
        {
            return extras;
        }

        if (extras.Count > 1)
        {
            throw ListAggregates.NoMatch(Name, [element, .. extras.Select(e => e.Type)]);
        }

        return extras[0] switch
        {
            ResolvedLiteral { Kind: LiteralKind.Null } or ResolvedLiteral { Kind: LiteralKind.String } => extras,
            ResolvedLiteral other => throw ListAggregates.NoMatch(Name, [element, other.Type]),
            _ => throw new ResolveException($"The \"arg\" argument in function \"{Name}\" must be a constant expression"),
        };
    }

    public override SqlType Type(SqlType element, bool listNullable) =>
        element is SqlListType or SqlStructType
            ? throw new ResolveException($"list_aggregate's '{Name}' of {element.Name} elements: DbspNet casts no LIST or STRUCT to VARCHAR")
            : new SqlVarcharType(null, true);

    public override Func<StructuralRow, object?> Build(SqlType element, SqlType result, IReadOnlyList<ResolvedExpression> extras, SqlDialect dialect)
    {
        var separator = extras.Count == 1 ? StructValues.Text(extras[0]) ?? "," : ",";
        var asText = ListAggregates.Text(element, dialect);
        return list =>
        {
            System.Text.StringBuilder? text = null;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is { } x)
                {
                    (text is null ? text = new System.Text.StringBuilder() : text.Append(separator)).Append(asText(x));
                }
            }

            return text is null ? null : Utf8String.Of(text.ToString());
        };
    }
}

/// <summary><c>histogram</c>: DuckDB's is a MAP, which DbspNet does not have.</summary>
internal sealed class RefusedListAggregate(string name, string why) : ListAggregate(name)
{
    public override SqlType Type(SqlType element, bool listNullable) => throw new ResolveException(why);

    public override Func<StructuralRow, object?> Build(SqlType element, SqlType result, IReadOnlyList<ResolvedExpression> extras, SqlDialect dialect) =>
        throw new InvalidOperationException(why);
}

/// <summary>A list's elements as the rows an aggregator reads: each a one-column row of weight 1, in the list's
/// order.</summary>
internal sealed class ListElementRows(StructuralRow list) : IMultiset<StructuralRow, Z64>
{
    public bool IsEmpty => list.Count == 0;

    public Z64 WeightOf(StructuralRow key)
    {
        long n = 0;
        for (var i = 0; i < list.Count; i++)
        {
            n += key.Equals(new StructuralRow([list[i]])) ? 1 : 0;
        }

        return new Z64(n);
    }

    public Z64 SumWeights() => new(list.Count);

    public IEnumerator<KeyValuePair<StructuralRow, Z64>> GetEnumerator()
    {
        for (var i = 0; i < list.Count; i++)
        {
            yield return new KeyValuePair<StructuralRow, Z64>(new StructuralRow([list[i]]), new Z64(1));
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>The aggregates <c>list_aggregate</c> takes, by DuckDB's names, and the registry entries of its
/// spellings.</summary>
internal static class ListAggregates
{
    /// <summary>The spellings of <c>list_aggregate</c> and its macros (DuckDB's <c>list_x(l)</c> is
    /// <c>list_aggr(l, 'x')</c>), and DbspNet's <c>array_min</c> / <c>array_max</c>.</summary>
    public static IEnumerable<IScalarFunction> All()
    {
        foreach (var n in new[] { "list_aggregate", "list_aggr", "array_aggregate", "array_aggr" })
        {
            yield return new ListAggregateFunction(n, null);
        }

        foreach (var a in new[]
        {
            "sum", "avg", "count", "first", "last", "any_value", "min", "max", "bool_and", "bool_or", "bit_and", "bit_or",
            "bit_xor", "product", "string_agg", "median", "mode", "histogram", "entropy", "kurtosis", "kurtosis_pop",
            "skewness", "sem", "mad", "stddev_pop", "stddev_samp", "var_pop", "var_samp", "approx_count_distinct",
        })
        {
            yield return new ListAggregateFunction("list_" + a, a);
        }

        yield return new ListAggregateFunction("array_min", "min");
        yield return new ListAggregateFunction("array_max", "max");
    }

    /// <summary>A list aggregate's value: NULL for a NULL list, else <paramref name="fold"/> over its elements.</summary>
    public static object? Apply(object? list, Func<StructuralRow, object?> fold) => list is StructuralRow l ? fold(l) : null;

    /// <summary>The aggregate <paramref name="name"/> names (any case): DuckDB's error for a name it does not know, and
    /// DbspNet's for one of DuckDB's aggregates it does not build.</summary>
    public static ListAggregate Find(string name)
    {
        var key = name.ToLowerInvariant();
        return ByName.TryGetValue(key, out var found)
            ? found
            : DuckDbAggregates.Contains(key)
                ? throw new ResolveException(
                    $"list_aggregate does not support the aggregate '{key}': DbspNet folds a list with " +
                    string.Join(", ", ByName.Keys.Where(k => ByName[k] is not RefusedListAggregate).Order(StringComparer.Ordinal)))
                : throw new ResolveException($"Aggregate Function with name {name} does not exist!");
    }

    /// <summary>DuckDB's refusal of argument types an aggregate has no overload for.</summary>
    public static ResolveException NoMatch(string aggregate, IEnumerable<SqlType> types) => new(
        "No matching aggregate function: no function matches the given name and argument types " +
        $"'{aggregate}({string.Join(", ", types.Select(t => t.Name))})'. You might need to add explicit type casts.");

    /// <summary>A value of <paramref name="element"/> as text, as <c>CAST(x AS VARCHAR)</c> writes it in
    /// <paramref name="dialect"/>.</summary>
    public static Func<object, string> Text(SqlType element, SqlDialect dialect)
    {
        if (element is SqlVarcharType or SqlNullType)
        {
            return x => x.ToString()!;
        }

        var cast = ExpressionCompiler.CompileScalar(new ResolvedCast(new ResolvedColumn(0, element), new SqlVarcharType(null, true))
        {
            DuckDbText = dialect == SqlDialect.DuckDb,
        });
        return x => cast([x])!.ToString()!;
    }

    /// <summary>A value of the numeric <paramref name="element"/> as a DOUBLE, as <c>CAST(x AS DOUBLE)</c> gives it.</summary>
    public static Func<object, double> Double(SqlType element)
    {
        if (element is SqlDoubleType)
        {
            return x => (double)x;
        }

        var cast = ExpressionCompiler.CompileScalar(new ResolvedCast(new ResolvedColumn(0, element), new SqlDoubleType(true)));
        return x => (double)cast([x])!;
    }

    private static bool IsInteger(SqlType t) => t is SqlIntegerType or SqlBigintType or SqlHugeintType;

    private static bool IsNumber(SqlType t) => IsInteger(t) || t is SqlDecimalType or SqlRealType or SqlDoubleType;

    private static readonly SqlType IntegerType = new SqlIntegerType(true);

    private static readonly SqlType BigintType = new SqlBigintType(true);

    private static readonly SqlType DoubleType = new SqlDoubleType(true);

    private static readonly SqlType BooleanType = new SqlBooleanType(true);

    /// <summary>A function of each non-NULL element, as a DOUBLE.</summary>
    private static Func<SqlType, Func<StructuralRow, object?>> OverDoubles(Func<IEnumerable<double>, object?> fold) =>
        element =>
        {
            var toDouble = Double(element);
            return list => fold(NonNull(list).Select(toDouble));
        };

    private static IEnumerable<object> NonNull(StructuralRow list)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is { } x)
            {
                yield return x;
            }
        }
    }

    private static readonly Dictionary<string, ListAggregate> ByName = Build();

    private static Dictionary<string, ListAggregate> Build()
    {
        var all = new List<(string[] Names, Func<string, ListAggregate> Make)>
        {
            // The aggregates DbspNet has: their types, and their values over the elements, DOUBLE sums exact.
            ([ "sum" ], n => new RegularListAggregate(
                n, AggregateKind.Sum, t => IsNumber(t) || t is SqlBooleanType, IntegerType,
                (e, r, dialect) => new SqlSumAggregator(
                    e is SqlBooleanType ? row => row[0] is bool b ? (b ? 1 : 0) : null : row => row[0], r, exactDouble: true,
                    duckDbDecimal: dialect == SqlDialect.DuckDb))),

            // A DECIMAL list's mean under SqlDialect.DuckDb is DuckDB's avg function's DOUBLE: list_avg calls the
            // function, which no optimizer rewrites to SUM / COUNT.
            ([ "avg", "mean" ], n => new RegularListAggregate(
                n, AggregateKind.Avg, IsNumber, IntegerType, (e, r, _) => new SqlAvgAggregator(row => row[0], r, e, exactDouble: true))),
            ([ "var_samp", "variance" ], n => Moments(n, AggregateKind.VarSamp, sample: true, sqrt: false)),
            ([ "var_pop" ], n => Moments(n, AggregateKind.VarPop, sample: false, sqrt: false)),
            ([ "stddev_samp", "stddev" ], n => Moments(n, AggregateKind.StddevSamp, sample: true, sqrt: true)),
            ([ "stddev_pop" ], n => Moments(n, AggregateKind.StddevPop, sample: false, sqrt: true)),
            // (DbspNet's HyperLogLog hashes no LIST or STRUCT value.)
            ([ "approx_count_distinct" ], n => new RegularListAggregate(
                n, AggregateKind.ApproxCountDistinct, t => t is not (SqlListType or SqlStructType), IntegerType,
                (_, _, _) => new SqlApproxCountDistinctAggregator(row => row[0]))),

            // min and max in SQL's order (DbspNet's MIN and MAX); count of the non-NULL elements.
            ([ "min" ], n => new FoldListAggregate(n, _ => true, t => t, _ => list => ListValues.Min(list))),
            ([ "max" ], n => new FoldListAggregate(n, _ => true, t => t, _ => list => ListValues.Max(list))),
            ([ "count" ], n => new FoldListAggregate(n, _ => true, _ => BigintType, _ => list => (long)NonNull(list).Count(), nullableOnlyWithTheList: true)),

            // The ones the list's order decides: the first and last element (NULL or not), the first non-NULL one.
            ([ "first", "arbitrary" ], n => new FoldListAggregate(n, _ => true, t => t, _ => list => list.Count == 0 ? null : list[0])),
            ([ "last" ], n => new FoldListAggregate(n, _ => true, t => t, _ => list => list.Count == 0 ? null : list[list.Count - 1])),
            ([ "any_value" ], n => new FoldListAggregate(n, _ => true, t => t, _ => list => NonNull(list).FirstOrDefault())),

            ([ "bool_and" ], n => new FoldListAggregate(
                n, t => t is SqlBooleanType, _ => BooleanType, _ => list => NonNull(list).Aggregate((bool?)null, (a, x) => (a ?? true) && (bool)x), BooleanType)),
            ([ "bool_or" ], n => new FoldListAggregate(
                n, t => t is SqlBooleanType, _ => BooleanType, _ => list => NonNull(list).Aggregate((bool?)null, (a, x) => (a ?? false) || (bool)x), BooleanType)),
            ([ "bit_and" ], n => Bits(n, (a, b) => a & b)),
            ([ "bit_or" ], n => Bits(n, (a, b) => a | b)),
            ([ "bit_xor" ], n => Bits(n, (a, b) => a ^ b)),

            // product: the elements as DOUBLEs, multiplied in the list's order.
            ([ "product" ], n => new FoldListAggregate(
                n, IsNumber, _ => DoubleType, OverDoubles(xs => xs.Aggregate((double?)null, (a, x) => (a ?? 1.0) * x)), DoubleType)),

            ([ "string_agg", "group_concat", "listagg" ], n => new StringAggListAggregate(n)),

            // DuckDB's exact median and median absolute deviation, its mode and entropy (DbspNet's MEDIAN aggregate is a
            // sketch; the others it does not have).
            ([ "median" ], n => new FoldListAggregate(n, ListMedian.Takes, ListMedian.Type, ListMedian.Build, IntegerType)),
            ([ "mad" ], n => new FoldListAggregate(n, ListMedian.TakesMad, ListMedian.MadType, ListMedian.BuildMad, IntegerType)),
            ([ "mode" ], n => new FoldListAggregate(n, _ => true, t => t, _ => list => ListMoments.Mode(list))),
            ([ "entropy" ], n => new FoldListAggregate(n, _ => true, _ => DoubleType, _ => list => ListMoments.Entropy(list), IntegerType, nullableOnlyWithTheList: true)),

            // DuckDB's online moments, digit for digit.
            ([ "kurtosis" ], n => new FoldListAggregate(n, IsNumber, _ => DoubleType, OverDoubles(xs => ListMoments.Kurtosis(xs, biasCorrected: true)), DoubleType)),
            ([ "kurtosis_pop" ], n => new FoldListAggregate(n, IsNumber, _ => DoubleType, OverDoubles(xs => ListMoments.Kurtosis(xs, biasCorrected: false)), DoubleType)),
            ([ "skewness" ], n => new FoldListAggregate(n, IsNumber, _ => DoubleType, OverDoubles(ListMoments.Skewness), DoubleType)),
            ([ "sem" ], n => new FoldListAggregate(n, IsNumber, _ => DoubleType, OverDoubles(ListMoments.StandardErrorOfTheMean), DoubleType)),

            ([ "histogram" ], n => new RefusedListAggregate(n, $"list_aggregate's '{n}' returns DuckDB's MAP, which DbspNet does not have")),
        };

        // One aggregate under each of its names, called by the first: two spellings of it are one expression.
        var map = new Dictionary<string, ListAggregate>(StringComparer.Ordinal);
        foreach (var (names, make) in all)
        {
            var made = make(names[0]);
            foreach (var n in names)
            {
                map[n] = made;
            }
        }

        return map;
    }

    /// <summary>VAR_SAMP, VAR_POP, STDDEV_SAMP, STDDEV_POP: DbspNet's, of the elements as DOUBLEs, the moments exact.</summary>
    private static RegularListAggregate Moments(string name, AggregateKind kind, bool sample, bool sqrt) => new(
        name, kind, IsNumber, DoubleType, (e, _, _) =>
        {
            var toDouble = Double(e);
            return new SqlStddevAggregator(row => row[0] is { } x ? toDouble(x) : null, sample, sqrt, exactDouble: true);
        });

    /// <summary>bit_and, bit_or, bit_xor of an INTEGER, BIGINT or HUGEINT list, in its type; NULL where no element is
    /// non-NULL.</summary>
    private static FoldListAggregate Bits(string name, Func<Int128, Int128, Int128> op) => new(
        name, IsInteger, t => t, e => list =>
        {
            Int128? acc = null;
            foreach (var x in NonNull(list))
            {
                var v = HugeintRuntime.IntegerToInt128(x);
                acc = acc is { } a ? op(a, v) : v;
            }

            return acc is not { } r ? null : e switch
            {
                SqlIntegerType => (object)(int)r,
                SqlBigintType => (long)r,
                _ => r,
            };
        },
        BigintType);

    /// <summary>The names of DuckDB 2.0.1's aggregates (<c>duckdb_functions()</c>), so that a name DbspNet does not
    /// fold a list with is told from one DuckDB does not know.</summary>
    private static readonly HashSet<string> DuckDbAggregates = new(StringComparer.Ordinal)
    {
        "any_value", "approx_count_distinct", "approx_quantile", "approx_top_k", "arbitrary", "arg_max", "arg_max_null",
        "arg_max_nulls_last", "arg_min", "arg_min_null", "arg_min_nulls_last", "argmax", "argmin", "array_agg", "avg",
        "bit_and", "bit_or", "bit_xor", "bitstring_agg", "bool_and", "bool_or", "combine_aggr", "corr", "count", "count_if",
        "count_star", "countif", "covar_pop", "covar_samp", "decimal_average", "entropy", "favg", "first", "fsum",
        "group_concat", "histogram", "histogram_exact", "kahan_sum", "kurtosis", "kurtosis_pop", "last", "list", "listagg",
        "lttb", "mad", "max", "max_by", "mean", "median", "min", "min_by", "mode", "product", "quantile", "quantile_cont",
        "quantile_disc", "regr_avgx", "regr_avgy", "regr_count", "regr_intercept", "regr_r2", "regr_slope", "regr_sxx",
        "regr_sxy", "regr_syy", "reservoir_quantile", "sem", "skewness", "stddev", "stddev_pop", "stddev_samp", "string_agg",
        "sum", "sum_no_overflow", "sumkahan", "var_pop", "var_samp", "variance", "variant_group_object",
    };
}

/// <summary>DuckDB 2.0.1's mode, entropy and online moments over a list's elements, with its arithmetic in its
/// order, so the digits are its own.</summary>
internal static class ListMoments
{
    /// <summary>The non-NULL elements, each distinct one once in the order it first occurs, with how often it occurs
    /// (SQL equality: NaN equals NaN, -0.0 equals 0.0).</summary>
    private static List<(object Value, long Count)> Counts(StructuralRow list)
    {
        var index = new Dictionary<StructuralRow, int>();
        var counts = new List<(object Value, long Count)>();
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not { } x)
            {
                continue;
            }

            var key = new StructuralRow([x]);
            if (index.TryGetValue(key, out var at))
            {
                counts[at] = (counts[at].Value, counts[at].Count + 1);
            }
            else
            {
                index[key] = counts.Count;
                counts.Add((x, 1));
            }
        }

        return counts;
    }

    /// <summary>The most frequent non-NULL element; of several, the one that occurs first. NULL where there is none.</summary>
    public static object? Mode(StructuralRow list)
    {
        (object Value, long Count)? best = null;
        foreach (var c in Counts(list))
        {
            if (best is null || c.Count > best.Value.Count)
            {
                best = c;
            }
        }

        return best?.Value;
    }

    /// <summary>Σ (c/n)·log2(n/c) over the distinct non-NULL elements, added in the order they first occur (DuckDB adds
    /// in its hash table's order); 0 where there is none.</summary>
    public static object? Entropy(StructuralRow list)
    {
        var counts = Counts(list);
        double n = counts.Sum(c => c.Count);
        var entropy = 0.0;
        foreach (var (_, c) in counts)
        {
            double count = c;
            entropy += count / n * Math.Log2(n / count);
        }

        return entropy;
    }

    /// <summary>The excess kurtosis by DuckDB's online central moments (Terriberry, Pébay), bias-corrected or of the
    /// population: NULL for too few values or no variance; out of range where it is not finite.</summary>
    public static object? Kurtosis(IEnumerable<double> values, bool biasCorrected)
    {
        long count = 0;
        double mean = 0, m2 = 0, m3 = 0, m4 = 0;
        foreach (var input in values)
        {
            var n1 = (double)count;
            count++;
            var n = (double)count;
            var delta = input - mean;
            var deltaN = delta / n;
            var deltaN2 = deltaN * deltaN;
            var term1 = delta * deltaN * n1;
            mean += deltaN;
            m4 += term1 * deltaN2 * (n * n - 3 * n + 3) + 6 * deltaN2 * m2 - 4 * deltaN * m3;
            m3 += term1 * deltaN * (n - 2) - 3 * deltaN * m2;
            m2 += term1;
        }

        if (count <= 1 || (biasCorrected && count <= 3) || m2 <= 0)
        {
            return null;
        }

        var nd = (double)count;
        var m4OverM2Sqr = nd * (m4 / m2) / m2;
        var target = biasCorrected
            ? (nd - 1) * ((nd + 1) * m4OverM2Sqr - 3 * (nd - 1)) / ((nd - 2) * (nd - 3))
            : m4OverM2Sqr - 3;
        return double.IsFinite(target) ? target : throw new OverflowException("Kurtosis is out of range!");
    }

    /// <summary>The bias-corrected skewness by DuckDB's online central moments: NULL for fewer than three values or no
    /// variance; out of range where it is not finite.</summary>
    public static object? Skewness(IEnumerable<double> values)
    {
        long count = 0;
        double mean = 0, m2 = 0, m3 = 0;
        foreach (var input in values)
        {
            var n1 = (double)count;
            count++;
            var n = (double)count;
            var delta = input - mean;
            var deltaN = delta / n;
            var term1 = delta * deltaN * n1;
            mean += deltaN;
            m3 += term1 * deltaN * (n - 2) - 3 * deltaN * m2;
            m2 += term1;
        }

        if (count <= 2 || m2 <= 0)
        {
            return null;
        }

        var nd = (double)count;
        var g1 = Math.Sqrt(nd) * (m3 / m2) / Math.Sqrt(m2);
        var target = Math.Sqrt(nd * (nd - 1)) / (nd - 2) * g1;
        return double.IsFinite(target) ? target : throw new OverflowException("SKEW is out of range!");
    }

    /// <summary>The standard error of the mean, √(M2/n)/√n, M2 by DuckDB's Welford update; NULL for no value.</summary>
    public static object? StandardErrorOfTheMean(IEnumerable<double> values)
    {
        ulong count = 0;
        double mean = 0, dsquared = 0;
        foreach (var input in values)
        {
            count++;
            var meanDifferential = (input - mean) / count;
            var newMean = mean + meanDifferential;
            var dsquaredIncrement = (input - newMean) * (input - mean);
            dsquared += dsquaredIncrement;
            mean = newMean;
        }

        return count == 0 ? null : Math.Sqrt(dsquared / count) / Math.Sqrt(count);
    }
}

/// <summary>
/// DuckDB 2.0.1's exact median and median absolute deviation over a list's elements. A type that interpolates
/// (numbers, DATE, TIME, TIMESTAMP) takes the two middle values' interpolation in DuckDB's arithmetic: a DOUBLE as
/// <c>lo·(1−d) + hi·d</c>, a DECIMAL in its storage width (to 18 digits through a DOUBLE, truncated; past them
/// <c>lo + trunc((hi−lo)·d)</c>), a time as <c>lo + round((hi−lo)·d)</c> in microseconds. Any other type takes the
/// lower middle value.
/// </summary>
internal static class ListMedian
{
    public static bool Takes(SqlType element) => element is not SqlIntervalType;

    public static SqlType Type(SqlType element) => element switch
    {
        SqlIntegerType or SqlBigintType or SqlHugeintType => new SqlDoubleType(true),
        SqlDateType => new SqlTimestampType(true),
        _ => element,
    };

    public static bool TakesMad(SqlType element) =>
        element is SqlIntegerType or SqlBigintType or SqlHugeintType or SqlRealType or SqlDoubleType or SqlDecimalType
            or SqlDateType or SqlTimestampType or SqlTimeType;

    public static SqlType MadType(SqlType element) => element switch
    {
        SqlIntegerType or SqlBigintType or SqlHugeintType => new SqlDoubleType(true),
        SqlDateType or SqlTimestampType or SqlTimeType => new SqlIntervalType(IntervalQualifier.DayToSecond, true),
        _ => element,
    };

    /// <summary>The non-NULL elements in SQL's order.</summary>
    private static List<object> Sorted(StructuralRow list)
    {
        var values = new List<object>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is { } x)
            {
                values.Add(x);
            }
        }

        values.Sort(SqlValueOrder.Compare);
        return values;
    }

    /// <summary>The two middle positions of <paramref name="n"/> values and the weight of the upper one (DuckDB's
    /// <c>QuantileInterpolator</c> at 0.5).</summary>
    private static (int Low, int High, double D) Middle(int n)
    {
        var rn = (n - 1) * 0.5;
        var low = (int)Math.Floor(rn);
        return (low, (int)Math.Ceiling(rn), rn - low);
    }

    public static Func<StructuralRow, object?> Build(SqlType element) => element switch
    {
        SqlIntegerType or SqlBigintType or SqlHugeintType =>
            Interpolated(x => HugeintRuntime.NumericToDouble(x), (lo, d, hi) => Doubles(lo, d, hi)),
        SqlDoubleType => Interpolated(x => (double)x, (lo, d, hi) => Doubles(lo, d, hi)),
        SqlRealType => Interpolated(x => (float)x, (lo, d, hi) => Floats(lo, d, hi)),
        SqlDecimalType t => Interpolated(x => ((Decimal128)x).Mantissa, (lo, d, hi) => Decimals(t.Precision, lo, d, hi)),
        SqlDateType => Interpolated(x => ((Date32)x).Days * Interval.MicrosPerDay, (lo, d, hi) => new Timestamp(Int64s(lo, d, hi))),
        SqlTimestampType => Interpolated(x => ((Timestamp)x).Microseconds, (lo, d, hi) => new Timestamp(Int64s(lo, d, hi))),
        SqlTimeType => Interpolated(x => ((Time64)x).Microseconds, (lo, d, hi) => new Time64(Int64s(lo, d, hi))),
        _ => list => Sorted(list) is { Count: > 0 } values ? values[((values.Count + 1) / 2) - 1] : null,
    };

    public static Func<StructuralRow, object?> BuildMad(SqlType element)
    {
        switch (element)
        {
            case SqlIntegerType or SqlBigintType or SqlHugeintType or SqlDoubleType:
                {
                    var toDouble = ListAggregates.Double(element);
                    return Mad(toDouble, Doubles, (x, med) => Math.Abs(x - med), SqlValueOrder.Compare, (lo, d, hi) => Doubles(lo, d, hi));
                }

            case SqlRealType:
                return Mad(x => (float)x, Floats, (x, med) => Math.Abs(x - med), SqlValueOrder.Compare, (lo, d, hi) => Floats(lo, d, hi));
            case SqlDecimalType t:
                return Mad(
                    x => ((Decimal128)x).Mantissa,
                    (lo, d, hi) => Decimals(t.Precision, lo, d, hi).Mantissa,
                    (x, med) => Deviation(t.Precision, x, med),
                    (a, b) => a.CompareTo(b),
                    (lo, d, hi) => Decimals(t.Precision, lo, d, hi));
            case SqlDateType:
                return Mad(x => ((Date32)x).Days * Interval.MicrosPerDay, Int64s, (x, med) => Math.Abs(x - med), (a, b) => a.CompareTo(b), (lo, d, hi) => Intervals(lo, d, hi));
            case SqlTimestampType:
                return Mad(x => ((Timestamp)x).Microseconds, Int64s, (x, med) => Math.Abs(x - med), (a, b) => a.CompareTo(b), (lo, d, hi) => Intervals(lo, d, hi));
            default:
                return Mad(x => ((Time64)x).Microseconds, Int64s, (x, med) => Math.Abs(x - med), (a, b) => a.CompareTo(b), (lo, d, hi) => Intervals(lo, d, hi));
        }
    }

    private static Func<StructuralRow, object?> Interpolated<T>(Func<object, T> read, Func<T, double, T, object> interpolate) => list =>
    {
        var values = Sorted(list);
        if (values.Count == 0)
        {
            return null;
        }

        var (low, high, d) = Middle(values.Count);
        var lo = read(values[low]);
        return low == high ? interpolate(lo, 0, lo) : interpolate(lo, d, read(values[high]));
    };

    /// <summary>The median of the elements, then the median of each one's distance from it.</summary>
    private static Func<StructuralRow, object?> Mad<T, TMedian, TDeviation>(
        Func<object, T> read,
        Func<T, double, T, TMedian> median,
        Func<T, TMedian, TDeviation> deviation,
        Comparison<TDeviation> order,
        Func<TDeviation, double, TDeviation, object> interpolate) => list =>
    {
        var values = Sorted(list);
        if (values.Count == 0)
        {
            return null;
        }

        var (low, high, d) = Middle(values.Count);
        var lo = read(values[low]);
        var med = low == high ? median(lo, 0, lo) : median(lo, d, read(values[high]));
        var deviations = values.Select(v => deviation(read(v), med)).ToList();
        deviations.Sort(order);
        return low == high
            ? interpolate(deviations[low], 0, deviations[low])
            : interpolate(deviations[low], d, deviations[high]);
    };

    // DuckDB's InterpolateOperator, per representation.
    private static double Doubles(double lo, double d, double hi) => d == 0 ? lo : lo * (1.0 - d) + hi * d;

    private static float Floats(float lo, double d, float hi) => d == 0 ? lo : (float)(lo + ((double)hi - lo) * d);

    private static long Int64s(long lo, double d, long hi)
    {
        if (d == 0)
        {
            return lo;
        }

        long delta;
        try
        {
            delta = checked(hi - lo);
        }
        catch (OverflowException)
        {
            return RoundHalfAway((lo * (1.0 - d)) + (hi * d));
        }

        return lo + RoundHalfAway(delta * d);
    }

    private static Interval Intervals(long lo, double d, long hi) => new(0, d == 0 ? lo : lo + RoundHalfAway((hi - lo) * d));

    private static long RoundHalfAway(double x) => (long)Math.Round(x, MidpointRounding.AwayFromZero);

    /// <summary>A DECIMAL's interpolation in DuckDB's storage width for its precision: to 18 digits through a DOUBLE,
    /// truncated toward zero; past them in 128 bits, <c>lo + trunc((hi − lo)·d)</c>.</summary>
    private static Decimal128 Decimals(int precision, Int128 lo, double d, Int128 hi)
    {
        if (d == 0)
        {
            return new Decimal128(lo);
        }

        if (precision <= 18)
        {
            var low = (double)(long)lo;
            return new Decimal128((long)(low + ((double)(long)hi - low) * d));
        }

        // Two values further apart than the 128-bit range interpolate as DOUBLEs, as DuckDB's does where the subtraction
        // overflows.
        var difference = (Int256)hi - (Int256)lo;
        if (difference > (Int256)Int128.MaxValue)
        {
            var between = (HugeintRuntime.ToDouble(lo) * (1.0 - d)) + (HugeintRuntime.ToDouble(hi) * d);
            return new Decimal128((Int128)Math.Truncate(between));
        }

        var delta = HugeintRuntime.ToDouble((Int128)difference);
        return new Decimal128(checked(lo + (Int128)Math.Truncate(delta * d)));
    }

    // A DECIMAL's distance from its median, in its storage width: past 18 digits a distance past the 128-bit range is
    // the largest value, as DuckDB saturates it.
    private static Int128 Deviation(int precision, Int128 x, Int128 med)
    {
        if (precision <= 18)
        {
            return Int128.Abs(x - med);
        }

        var difference = (Int256)x - (Int256)med;
        return difference >= (Int256)Int128.MaxValue || difference <= (Int256)Int128.MinValue
            ? Int128.MaxValue
            : Int128.Abs((Int128)difference);
    }
}
