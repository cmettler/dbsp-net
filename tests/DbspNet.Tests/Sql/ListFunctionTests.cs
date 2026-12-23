// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// DuckDB 2.0.1's list aggregates and the list functions that take lists apart and put them together (decided with the
/// user on 2026-12-19; docs/design-list-functions.md), each value, type and error as DuckDB gives it, or as the
/// document says DbspNet gives it instead: <c>list_aggregate</c> under every name and every aggregate it takes, its
/// macros (<c>list_sum</c>, <c>list_median</c>, …), <c>list_zip</c>, <c>list_select</c>, <c>list_where</c>,
/// <c>list_grade_up</c>, <c>list_resize</c>, <c>list_intersect</c>, <c>list_unique</c>, <c>list_has_all</c>,
/// <c>array_has</c>, <c>array_pop_back</c>, <c>array_pop_front</c>, <c>array_value</c>, <c>repeat</c>,
/// <c>generate_series</c> and <c>range</c>; and the functions where expressions are moved, renumbered and compared
/// (filters pushed down, projections pruned, GROUP BY keys, join keys and conditions, aggregates, windows, lambdas,
/// UNNEST, correlated subqueries, recursion). Every result is computed on six engines (the typed-first query, which falls
/// back, the structural, spine and optimized ones, the batch oracle, and a program), which must agree; loops also over
/// steps of inserts and deletes, against the oracle. Random histories against DuckDB are in
/// <c>EndToEnd/ListFunctionsDuckDbTests</c>.
/// </summary>
public class ListFunctionTests
{
    private const string TableT =
        "CREATE TABLE t (k INT NOT NULL, l INT[], s VARCHAR[], d DOUBLE[], n INT[][], b BOOLEAN[], x INT, st STRUCT(a INT, b VARCHAR)[])";

    private const string TableU = "CREATE TABLE u (k INT NOT NULL, m INT[], y INT)";

    private enum Engine
    {
        Typed,
        Structural,
        Spine,
        Optimized,
        Batch,
        Program,
    }

    private static StructuralRow L(params object?[] items) => new(SqlTestHelpers.EncodeStrings(items));

    /// <summary>The row every expression below reads: <c>(1, [3, 1, NULL, 2, 1], ['b', NULL, 'a', 'b'], [1.5, 2.5, NULL,
    /// 4.0], [[1, 2], [3], NULL, [1, 2]], [true, NULL, false], 2, [{a: 1, b: 'x'}, {a: NULL, b: 'y'}])</c>.</summary>
    private static readonly object?[] OneRow =
    [
        1, L(3, 1, null, 2, 1), L("b", null, "a", "b"), L(1.5, 2.5, null, 4.0), L(L(1, 2), L(3), null, L(1, 2)), L(true, null, false), 2,
        L(L(1, "x"), L(null, "y")),
    ];

    /// <summary>The rows of <see cref="TableT"/> the queries read.</summary>
    private static readonly object?[][] RowsT =
    [
        OneRow,
        [2, L(4, 5), L("c"), L(0.5), L(L(4), L()), L(true), 3, L(L(2, "z"))],
        [3, null, L(), null, null, null, null, null],
        [4, L(), L(null, "d"), L(), L(), L(), 5, L()],
        [5, L(1, 2, 3), L("a"), L(2.0, 2.0), L(L(1, 2)), L(false, false), 2, null],
    ];

    /// <summary>The rows of <see cref="TableU"/> the queries read.</summary>
    private static readonly object?[][] RowsU =
    [
        [1, L(2, 3), 1],
        [2, L(5, 6), 4],
        [3, null, 2],
        [5, L(1, 2, 3), 3],
        [6, L(2, 4), null],
    ];

    private static ResolvedProgram Resolve(string sql) =>
        SqlProgram.Resolve([TableT, TableU, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);

    private static LogicalPlan Plan(string sql) => Resolve(sql).Views.Single(v => v.ViewName == "v").Query;

    /// <summary>The rows of <paramref name="sql"/> over <paramref name="t"/> and <paramref name="u"/>, each as its cells
    /// joined by <c>|</c>, after every engine gave the same; or the one exception every engine raised.</summary>
    private static string[] Rows(string sql, object?[][] t, object?[][] u)
    {
        var plan = Plan(sql);
        var results = new Dictionary<Engine, (string[]? Rows, Exception? Error)>();
        foreach (var engine in Enum.GetValues<Engine>())
        {
            try
            {
                results[engine] = (Text(Run(sql, plan, engine, t, u), plan.Schema), null);
            }
            catch (Exception e) when (Unwrap(e) is ArithmeticException or FormatException or ArgumentException)
            {
                results[engine] = (null, Unwrap(e));
            }
        }

        var first = results[Engine.Typed];
        foreach (var (engine, result) in results)
        {
            if (first.Error is { } error)
            {
                Assert.True(result.Error is not null, $"{engine} gave {Show(result.Rows)} where {Engine.Typed} raised {error.Message}");
                Assert.Equal(error.GetType(), result.Error!.GetType());
                Assert.Equal(error.Message, result.Error.Message);
            }
            else
            {
                Assert.True(result.Error is null, $"{engine} raised {result.Error?.Message} where {Engine.Typed} gave {Show(first.Rows)}");
                Assert.Equal(first.Rows, result.Rows);
            }
        }

        return first.Error is { } e2 ? throw e2 : first.Rows!;
    }

    private static Exception Unwrap(Exception e) => e is AggregateException { InnerExceptions: [var inner] } ? Unwrap(inner) : e;

    private static string[] Rows(string sql) => Rows(sql, RowsT, RowsU);

    private static string Show(string[]? rows) => rows is null ? "an error" : "[" + string.Join(", ", rows) + "]";

    private static ZSet<StructuralRow, Z64> Run(string sql, LogicalPlan plan, Engine engine, object?[][] t, object?[][] u)
    {
        var tables = new Dictionary<string, List<(object?[], long)>>(StringComparer.Ordinal)
        {
            ["t"] = [.. t.Select(r => (r, 1L))],
            ["u"] = [.. u.Select(r => (r, 1L))],
        };
        switch (engine)
        {
            case Engine.Batch:
                {
                    var inputs = new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal);
                    foreach (var (name, rows) in tables)
                    {
                        var input = new ZSetBuilder<StructuralRow, Z64>();
                        foreach (var (row, w) in rows)
                        {
                            input.Add(new StructuralRow(row), new Z64(w));
                        }

                        inputs[name] = input.Build();
                    }

                    return BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(inputs, new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
                }

            case Engine.Program:
                {
                    var program = SqlProgram.Compile([TableT, TableU, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
                    foreach (var (name, rows) in tables)
                    {
                        program.Table(name).Push(rows);
                    }

                    program.Step();
                    return program.Outputs["v"].CurrentView;
                }
        }

        var q = engine switch
        {
            Engine.Typed => PlanToCircuit.Compile(plan),
            Engine.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
            Engine.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
            _ => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
        };
        foreach (var (name, rows) in tables)
        {
            if (q.Inputs.ContainsKey(name))
            {
                q.Table(name).Push(rows);
            }
        }

        q.Step();
        return q.Current;
    }

    private static string[] Text(ZSet<StructuralRow, Z64> rows, Schema schema) =>
    [
        .. rows.SelectMany(kv => Enumerable.Repeat(
                string.Join("|", Enumerable.Range(0, kv.Key.Count).Select(i => Cell(kv.Key[i], schema[i].Type))), (int)kv.Value.Value))
            .Order(StringComparer.Ordinal),
    ];

    private static string Cell(object? v, SqlType? type = null) => v switch
    {
        null => "NULL",
        Clast.DatabaseDecimal.Values.Decimal128 m when type is SqlDecimalType dt => DecimalText(m.Mantissa, dt.Scale),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i], Part(type, i)))) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static SqlType? Part(SqlType? type, int i) => type switch
    {
        SqlListType l => l.Element,
        SqlStructType s => s.Fields[i].Type,
        _ => null,
    };

    private static string DecimalText(Int128 mantissa, int scale)
    {
        var digits = Int128.Abs(mantissa).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        return (mantissa < 0 ? "-" : "") + (scale == 0 ? digits : digits[..^scale] + "." + digits[^scale..]);
    }

    /// <summary>The value of <paramref name="expression"/> over <see cref="OneRow"/>.</summary>
    private static string One(string expression) => Assert.Single(Rows($"SELECT {expression} FROM t", [OneRow], []));

    private static string TypeOf(string expression) => Name(Plan($"SELECT {expression} AS x FROM t").Schema[0].Type);

    /// <summary>A type as DuckDB's DESCRIBE names it.</summary>
    private static string Name(SqlType type) => type switch
    {
        SqlDoubleType => "DOUBLE",
        SqlRealType => "FLOAT",
        SqlListType l => Name(l.Element) + "[]",
        SqlStructType { IsTuple: true } s => "TUPLE(" + string.Join(", ", s.Fields.Select(f => Name(f.Type))) + ")",
        SqlStructType s => "STRUCT(" + string.Join(", ", s.Fields.Select(f => $"{f.Name} {Name(f.Type)}")) + ")",
        _ => type.Name,
    };

    private static Exception Refused(string sql) =>
        Record.Exception(() => Plan(sql)) ?? throw new Xunit.Sdk.XunitException($"no error for {sql}");

    // ---- list aggregates: each expected value is DuckDB 2.0.1's over OneRow ----

    public static TheoryData<string, string> Aggregates => new()
    {
        // list_aggregate under each of its names, the name in any case.
        { "list_aggregate(l, 'sum')", "7" },
        { "list_aggr(l, 'SUM')", "7" },
        { "array_aggregate(l, 'sum')", "7" },
        { "array_aggr(l, 'Sum')", "7" },

        // sum: of integers a HUGEINT (DuckDB's dialect), of DOUBLEs a DOUBLE, of BOOLEANs the true ones.
        { "list_sum(l)", "7" },
        { "list_sum(d)", "8" },
        { "list_sum(b)", "1" },
        { "list_sum([0.5, 0.25])", "0.75" },
        { "list_sum(CAST([] AS INT[]))", "NULL" },
        { "list_sum(CAST(NULL AS INT[]))", "NULL" },
        { "list_sum([NULL::INT])", "NULL" },
        { "list_sum([])", "NULL" },
        { "list_sum([9223372036854775807, 9223372036854775807])", "18446744073709551614" },

        // Of a DECIMAL(p, s) a DECIMAL(38, s), past p digits (DuckDB's dialect).
        { "list_sum([9.9::DECIMAL(2,1), 9.9::DECIMAL(2,1)])", "19.8" },

        // avg (and its other name, mean), count.
        { "list_avg(l)", "1.75" },
        { "list_avg(d)", "2.6666666666666665" },
        { "list_aggregate(l, 'mean')", "1.75" },
        { "list_avg([9223372036854775807, 9223372036854775807, 1])", "6.148914691236517E+18" },

        // Of a DECIMAL a DOUBLE (DuckDB's dialect), DuckDB's avg function's: the sum over the count times 10^s.
        { "list_avg([1.5, 2.5])", "2" },
        { "list_avg([1.5, 2.0])", "1.75" },
        { "list_avg([1, 2]::DECIMAL(10,0)[])", "1.5" },
        { "list_avg([817.74, 20.66, 693.55])", "510.65" },
        { "list_avg([60000000000000000000000000000000000000::DECIMAL(38,0), 60000000000000000000000000000000000000::DECIMAL(38,0)])", "6E+37" },
        { "list_count(l)", "4" },
        { "list_count(s)", "3" },
        { "list_count(CAST([] AS INT[]))", "0" },
        { "list_count([NULL])", "0" },

        // min and max in SQL's order; the first and last element, NULL or not; the first non-NULL one.
        { "list_min(s)", "a" },
        { "list_max(n)", "[3]" },
        { "list_aggregate(l, 'min')", "1" },
        { "array_min(l)", "1" },
        { "list_first(l)", "3" },
        { "list_first(s)", "b" },
        { "list_first([NULL, 1])", "NULL" },
        { "list_aggregate(l, 'arbitrary')", "3" },
        { "list_last(l)", "1" },
        { "list_last(n)", "[1, 2]" },
        { "list_last([1, NULL])", "NULL" },
        { "list_any_value(s)", "b" },
        { "list_any_value([NULL, 2, 1])", "2" },
        { "list_first(CAST([] AS INT[]))", "NULL" },

        // BOOLEANs and bits, NULLs skipped.
        { "list_bool_and(b)", "false" },
        { "list_bool_or(b)", "true" },
        { "list_bool_and([true, true])", "true" },
        { "list_bool_or([NULL::BOOLEAN])", "NULL" },
        { "list_bit_and(l)", "0" },
        { "list_bit_or(l)", "3" },
        { "list_bit_xor(l)", "1" },
        { "list_bit_xor([1::BIGINT, 7])", "6" },
        { "list_bit_or([1::HUGEINT, 2])", "3" },
        { "list_bit_and(CAST([] AS INT[]))", "NULL" },

        // product: as DOUBLEs, in the list's order.
        { "list_product(l)", "6" },
        { "list_product(d)", "15" },
        { "list_product([NULL::INT])", "NULL" },
        { "list_product([1e300, 1e300])", "Infinity" },

        // string_agg and its other names: the text of each non-NULL element, a constant separator, ',' for none or NULL.
        { "list_string_agg(s)", "b,a,b" },
        { "list_string_agg(l)", "3,1,2,1" },
        { "list_string_agg(d)", "1.5,2.5,4.0" },
        { "list_string_agg(b)", "true,false" },
        { "list_aggregate(s, 'string_agg', ' | ')", "b | a | b" },
        { "list_aggregate(s, 'group_concat', NULL)", "b,a,b" },
        { "list_aggregate(l, 'listagg', '')", "3121" },
        { "list_string_agg(CAST([] AS VARCHAR[]))", "NULL" },
        { "list_string_agg([NULL::VARCHAR])", "NULL" },
        { "array_to_string(s, NULL)", "b,a,b" },

        // median: exact, interpolated where the type interpolates, else the lower middle value.
        { "list_median(l)", "1.5" },
        { "list_median(d)", "2.5" },
        { "list_median(s)", "b" },
        { "list_median([1, 2])", "1.5" },
        { "list_median([-1, -2])", "-1.5" },

        // A list literal's elements are DuckDB's DECIMAL(2,1) (2026-12-21), so the median interpolates in it.
        { "list_median([-1.1, -1.2])", "-1.1" },
        { "list_median([1, 2, 3])", "2" },
        { "list_median(n)", "[1, 2]" },
        { "list_median([true, false, true])", "true" },
        { "list_median(['a', 'b', 'c', 'd'])", "b" },
        { "list_median([1::REAL, 2])", "1.5" },
        { "list_median([1.1::DECIMAL(10,1), 1.2])", "1.1" },
        { "list_median([-1.1::DECIMAL(10,1), -1.2::DECIMAL(10,1)])", "-1.1" },
        { "list_median([-1.1::DECIMAL(20,1), -1.2::DECIMAL(20,1)])", "-1.2" },
        { "list_median([9007199254740993, 9007199254740995])", "9007199254740994" },
        { "list_median([9223372036854775807, 9223372036854775806])", "9.223372036854776E+18" },
        { "list_median([18446744073709551617::HUGEINT, 18446744073709551619::HUGEINT])", "1.8446744073709552E+19" },
        { "list_median([170141183460469231731687303715884105727::HUGEINT, 170141183460469231731687303715884105725::HUGEINT])", "1.7014118346046923E+38" },
        { "list_median([DATE '2020-01-01', DATE '2020-01-04'])", "2020-01-02 12:00:00" },
        { "list_median([TIMESTAMP '2020-01-01 00:00:00', TIMESTAMP '2020-01-01 00:00:01'])", "2020-01-01 00:00:00.5" },
        { "list_median([TIME '01:00:00', TIME '02:00:01'])", "01:30:00.500000" },
        { "list_median([TIMESTAMP '2020-01-01 00:00:00', TIMESTAMP '2020-01-01 00:00:00.000001'])", "2020-01-01 00:00:00.000001" },
        { "list_median([TIMESTAMP '2020-01-01 00:00:00.000001', TIMESTAMP '2020-01-01 00:00:00.000004'])", "2020-01-01 00:00:00.000003" },
        { "list_median([-3, -4])", "-3.5" },
        { "list_median([1::REAL, 2::REAL, 4::REAL, 8::REAL])", "3" },
        { "list_median(CAST([] AS INT[]))", "NULL" },

        // Two DECIMAL(38) middle values further apart than the 128-bit range interpolate as DOUBLEs, as DuckDB's do.
        { "list_median([-9e37::DECIMAL(38,0), 9e37::DECIMAL(38,0)])", "0" },
        { "list_median([-99999999999999999999999999999999999999::DECIMAL(38,0), 99999999999999999999999999999999999999::DECIMAL(38,0)])", "0" },
        { "list_mad([-9e37, -9e37, 9e37, 9e37]::DECIMAL(38,0)[])", "89999999999999992307089061666856370176" },

        // A DECIMAL read as a DOUBLE is rounded once.
        { "list_product([53916259696419.7995::DECIMAL(18,4)])", "53916259696419.8" },
        { "list_sem([53916259696419.7995::DECIMAL(18,4), 1.5::DECIMAL(18,4), 2.25::DECIMAL(18,4)])", "14674147232845.531" },
        { "list_skewness([53916259696419.7995::DECIMAL(18,4), 1.5::DECIMAL(18,4), 2.25::DECIMAL(18,4)])", "1.7320508075688772" },

        // A running sum that comes back into the range.
        { "list_sum([170141183460469231731687303715884105727::HUGEINT, -1, 1])", "170141183460469231731687303715884105727" },

        // DuckDB's text for a TIME, an INTERVAL and a REAL.
        { "list_string_agg([TIME '10:00:00', TIME '10:00:00.5'])", "10:00:00,10:00:00.5" },
        { "list_string_agg([INTERVAL '1' DAY, INTERVAL '90' SECOND, INTERVAL '-2' DAY])", "1 day,00:01:30,-2 days" },
        { "list_string_agg([INTERVAL '14' MONTH, INTERVAL '1' YEAR])", "1 year 2 months,1 year" },
        { "list_string_agg([395609.125::REAL, 0.1::REAL])", "395609.125,0.1" },
        { "array_to_string([TIME '01:02:03', NULL], '|')", "01:02:03" },
        { "md5(CAST(TIME '10:00:00' AS VARCHAR) || '|' || CAST(TIME '01:02:03.5' AS VARCHAR))", "88ef4c0d6fb6fb451e3a00d4f1d7e61e" },

        // mode: the most frequent, of several the first; entropy in bits, 0 for no value.
        { "list_mode(l)", "1" },
        { "list_mode(s)", "b" },
        { "list_mode(n)", "[1, 2]" },
        { "list_mode([3, 1, 1, 3])", "3" },
        { "list_mode(['b', 'a', 'a', 'b'])", "b" },
        { "list_mode(CAST([] AS INT[]))", "NULL" },
        { "list_entropy(l)", "1.5" },
        { "list_entropy(s)", "0.9182958340544893" },
        { "list_entropy([[1], [1], [2]])", "0.9182958340544893" },
        { "list_entropy(CAST([] AS INT[]))", "0" },
        { "list_entropy([NULL::INT])", "0" },

        // DuckDB's online moments, digit for digit.
        { "list_kurtosis(l)", "-1.2892561983471058" },
        { "list_kurtosis([1, 2, 3, 10])", "3.227999999999999" },
        { "list_kurtosis([1, 2, 3, 4])", "-1.200000000000001" },
        { "list_kurtosis([1, 2, 3])", "NULL" },
        { "list_kurtosis([1, 1, 1, 1])", "NULL" },
        { "list_kurtosis_pop(l)", "-1.3719008264462809" },
        { "list_kurtosis_pop([1, 2])", "-2" },
        { "list_kurtosis_pop([5])", "NULL" },
        { "list_skewness(l)", "0.8545630383279712" },
        { "list_skewness(d)", "0.5855827262813877" },
        { "list_skewness([1.5, 2.5, 10])", "1.6422070686351316" },
        { "list_skewness([2, 2, 2])", "NULL" },
        { "list_sem(l)", "0.414578098794425" },
        { "list_sem(d)", "0.5931710140017395" },
        { "list_sem([5])", "0" },
        { "list_sem(CAST([] AS INT[]))", "NULL" },

        // median absolute deviation (an INTERVAL of a time, written here as ISO 8601: DuckDB's 3 days, 1 day 12:00:00,
        // 00:00:01).
        { "list_mad(l)", "0.5" },
        { "list_mad(d)", "1" },
        { "list_mad([1.5, 2.5, 10.25])", "1.00" },
        { "list_mad([1.1, 1.2])", "0.0" },
        { "list_mad([1::BIGINT, 5, 9])", "4" },
        { "list_mad([1::HUGEINT, 18446744073709551619::HUGEINT, 5])", "4" },
        { "list_mad([DATE '2020-01-01', DATE '2020-01-04', DATE '2020-01-10'])", "P3D" },
        { "list_mad([TIMESTAMP '2020-01-01 00:00:00', TIMESTAMP '2020-01-04 00:00:00'])", "P1DT12H" },
        { "list_mad([TIME '01:00:00', TIME '01:00:03', TIME '01:00:04'])", "PT1S" },
        { "list_mad(CAST([] AS INT[]))", "NULL" },

        // DbspNet's moments: exact, rounded once (where DuckDB's Welford update gives these digits, they agree).
        { "list_stddev_pop(l)", "0.82915619758885" },
        { "list_stddev_samp(l)", "0.9574271077563381" },
        { "list_var_pop(l)", "0.6875" },
        { "list_var_samp(l)", "0.9166666666666666" },
        { "list_aggregate(l, 'stddev')", "0.9574271077563381" },
        { "list_aggregate(l, 'variance')", "0.9166666666666666" },
        { "list_var_samp([5])", "NULL" },
        { "list_var_pop([5])", "0" },

        // approx_count_distinct: DbspNet's HyperLogLog, exact for a few values.
        { "list_approx_count_distinct(l)", "3" },
        { "list_approx_count_distinct(s)", "2" },
        { "list_approx_count_distinct(CAST([] AS INT[]))", "0" },
    };

    [Theory]
    [MemberData(nameof(Aggregates))]
    public void AListAggregate_AsDuckDbGivesIt(string expression, string expected) => Assert.Equal(expected, One(expression));

    /// <summary>Where DbspNet gives another answer than DuckDB, on purpose (docs/design-list-functions.md).</summary>
    [Theory]
    // DOUBLE sums are exact, rounded once, as DbspNet's SUM's (DuckDB adds from the left: 0 and 0.6000000000000001).
    [InlineData("list_sum([1e20, 1, -1e20])", "1")]
    [InlineData("list_sum([0.1::DOUBLE, 0.2, 0.3])", "0.6")]
    [InlineData("list_avg([0.1::DOUBLE, 0.2, 0.3])", "0.19999999999999998")]
    // The variance from exact moments, rounded once (DuckDB's Welford update: 2.333333333333333).
    [InlineData("list_var_samp([1, 2, 4])", "2.3333333333333335")]
    // MIN and MAX of 0.0 and -0.0 keep the first (DuckDB the last: -0.0), as DbspNet's MIN and MAX.
    [InlineData("list_min([0.0::DOUBLE, -0.0::DOUBLE])", "0")]
    // An INTERVAL's whole days are written as days (DuckDB keeps an hour literal's hours: 25:00:00).
    [InlineData("list_string_agg([INTERVAL '25' HOUR])", "1 day 01:00:00")]
    [InlineData("list_string_agg([INTERVAL '-25' HOUR])", "-1 day -01:00:00")]
    public void AListAggregate_AsDbspNetGivesIt(string expression, string expected) => Assert.Equal(expected, One(expression));

    // ---- the structural functions: each expected value is DuckDB 2.0.1's over OneRow ----

    public static TheoryData<string, string> Structure => new()
    {
        // list_zip: TUPLEs to the longest list, or the shortest under a true flag (a column too; NULL is false).
        { "list_zip(l, s)", "[[3, b], [1, NULL], [NULL, a], [2, b], [1, NULL]]" },
        { "list_zip(l, s, true)", "[[3, b], [1, NULL], [NULL, a], [2, b]]" },
        { "array_zip(l, s, b)", "[[3, b, true], [1, NULL, NULL], [NULL, a, false], [2, b, NULL], [1, NULL, NULL]]" },
        { "list_zip(l, CAST(NULL AS INT[]))", "[[3, NULL], [1, NULL], [NULL, NULL], [2, NULL], [1, NULL]]" },
        { "list_zip(l, CAST(NULL AS INT[]), true)", "[]" },
        { "list_zip(s)", "[[b], [NULL], [a], [b]]" },
        { "list_zip(n, l, true)", "[[[1, 2], 3], [[3], 1], [NULL, NULL], [[1, 2], 2]]" },
        { "list_zip(l, s)[2]", "[1, NULL]" },
        { "list_zip(l, s)[2][2]", "NULL" },
        { "list_zip(l, s)[1][1]", "3" },
        { "struct_extract(list_zip(l, s)[1], 1)", "3" },
        { "list_zip(l, s, k > 1)", "[[3, b], [1, NULL], [NULL, a], [2, b], [1, NULL]]" },
        { "list_zip(l, s, NULL::BOOLEAN)", "[[3, b], [1, NULL], [NULL, a], [2, b], [1, NULL]]" },
        { "list_zip([1, 2], NULL)", "[[1, NULL], [2, NULL]]" },
        { "row(1, 'a')[2]", "a" },

        // list_select and list_where.
        { "list_select(l, [1, 3, 5, 6, 0, -1])", "[3, NULL, 1, NULL, NULL, NULL]" },
        { "list_select(s, [2, 2])", "[NULL, NULL]" },
        { "array_select(n, [4, 1])", "[[1, 2], [1, 2]]" },
        { "list_select(l, CAST([] AS BIGINT[]))", "[]" },
        { "list_select(l, [x])", "[1]" },
        { "list_select(l, CAST(NULL AS BIGINT[]))", "NULL" },
        { "list_select(NULL, [1])", "NULL" },
        { "list_where(l, [true, false, true])", "[3, NULL]" },
        { "list_where(s, [false, true, true, true, true])", "[NULL, a, b, NULL]" },
        { "array_where(l, [false, false])", "[]" },
        { "list_where(CAST(NULL AS INT[]), [true])", "NULL" },

        // list_grade_up: stable, NULLS LAST unless asked; a NULL option makes it NULL.
        { "list_grade_up(l)", "[2, 5, 4, 1, 3]" },
        { "list_grade_up(l, 'DESC')", "[1, 4, 2, 5, 3]" },
        { "list_grade_up(l, 'ASC', 'NULLS FIRST')", "[3, 2, 5, 4, 1]" },
        { "list_grade_up(l, 'desc', 'nulls first')", "[3, 1, 4, 2, 5]" },
        { "list_grade_up(l, 'DESCENDING', 'NULLS_LAST')", "[1, 4, 2, 5, 3]" },
        { "array_grade_up(s)", "[3, 1, 4, 2]" },
        { "list_grade_up(n)", "[1, 4, 2, 3]" },
        { "list_grade_up(l, NULL)", "NULL" },
        { "list_grade_up(CAST([] AS INT[]))", "[]" },

        // list_resize: cut, or padded with NULL or the value cast to the element type; a NULL size is empty.
        { "list_resize(l, 2)", "[3, 1]" },
        { "list_resize(l, 7)", "[3, 1, NULL, 2, 1, NULL, NULL]" },
        { "list_resize(l, 7, 0)", "[3, 1, NULL, 2, 1, 0, 0]" },
        { "array_resize(s, 1)", "[b]" },
        { "list_resize(l, x)", "[3, 1]" },
        { "list_resize(l, x, k)", "[3, 1]" },
        { "list_resize(l, 0)", "[]" },
        { "list_resize(l, CAST(NULL AS INT))", "[]" },
        { "list_resize(l, 3, 2.5)", "[3, 1, NULL]" },
        { "list_resize(l, 2.6)", "[3, 1, NULL]" },
        { "list_resize([1, 2], 4::HUGEINT)", "[1, 2, NULL, NULL]" },
        { "list_resize(CAST([] AS INT[]), 2, 7)", "[7, 7]" },
        { "list_resize(CAST(NULL AS INT[]), 2)", "NULL" },

        // The size as DuckDB casts it to UBIGINT: a BOOLEAN as 1 or 0, a DECIMAL half away from zero, a DOUBLE or REAL
        // half to even.
        { "list_resize([1], true)", "[1]" },
        { "list_resize([1], false)", "[]" },
        { "list_resize([1], -0.4)", "[]" },
        { "list_resize([1], 2.5)", "[1, NULL, NULL]" },
        { "list_resize([1], 2.5::DOUBLE)", "[1, NULL]" },
        { "list_resize([1], -0.5::DOUBLE)", "[]" },
        { "list_resize([1], -0.4::REAL)", "[]" },

        // list_intersect: the longer list walked in its order, each element once; list_unique, list_has_all.
        { "list_intersect(l, [2, 3, 4, 2])", "[3, 2]" },
        { "list_intersect([2, 3, 4, 2, 7, 8], l)", "[2, 3]" },
        { "list_intersect([1, 2, 3, 2], [2, 3, 4, 2])", "[2, 3]" },
        { "list_intersect([3, 2, 1], [1, 2, 3])", "[1, 2, 3]" },
        { "list_intersect(s, ['a', NULL, 'b'])", "[b, a]" },
        { "array_intersect(n, [[1, 2]])", "[[1, 2]]" },
        { "list_intersect(l, CAST(NULL AS INT[]))", "[]" },
        { "list_intersect(CAST(NULL AS INT[]), l)", "NULL" },
        { "list_intersect(l, [2::BIGINT])", "[2]" },
        { "list_unique(l)", "3" },
        { "list_unique(s)", "2" },
        { "array_unique(n)", "2" },
        { "list_unique(CAST([] AS INT[]))", "0" },
        { "list_unique([NULL::INT])", "0" },
        { "list_unique(CAST(NULL AS INT[]))", "NULL" },
        { "list_has_all(l, [1, 3])", "true" },
        { "list_has_all(l, [1, 4])", "false" },
        { "list_has_all(l, [NULL])", "true" },
        { "array_has_all(s, ['a', 'b'])", "true" },
        { "list_has_all(l, CAST(NULL AS INT[]))", "NULL" },
        { "list_has_all(CAST([] AS INT[]), [1])", "false" },
        { "array_has(l, 2)", "true" },
        { "array_has(l, 7)", "false" },
        { "array_has(CAST([] AS INT[]), NULL)", "false" },
        { "list_contains([1], NULL)", "NULL" },

        // array_pop_back and array_pop_front; array_value (a LIST here); repeat of a list and of a string.
        { "array_pop_back(l)", "[3, 1, NULL, 2]" },
        { "array_pop_front(l)", "[1, NULL, 2, 1]" },
        { "array_pop_back(CAST([] AS INT[]))", "[]" },
        { "array_pop_front(CAST(NULL AS INT[]))", "NULL" },
        { "array_value(1, 2, 3)", "[1, 2, 3]" },
        { "array_value(k, x)", "[1, 2]" },
        { "array_value('a', NULL)", "[a, NULL]" },
        { "array_value(l, [9])", "[[3, 1, NULL, 2, 1], [9]]" },
        { "repeat(l, 2)", "[3, 1, NULL, 2, 1, 3, 1, NULL, 2, 1]" },
        { "repeat(s, 0)", "[]" },
        { "repeat(l, -1)", "[]" },
        { "repeat(l, CAST(NULL AS INT))", "NULL" },
        { "repeat('ab', 3)", "ababab" },
        { "repeat('ab', 0)", "" },
        { "repeat('ab', x)", "abab" },
        { "repeat('', 3000000000)", "" },
        { "repeat('é', 2)", "éé" },
        { "repeat(CAST([] AS INT[]), 3000000000)", "[]" },
        { "repeat([1], NULL)", "NULL" },

        // generate_series reaches its stop, range does not; a zero step is empty; no overflow at BIGINT's ends.
        { "generate_series(3)", "[0, 1, 2, 3]" },
        { "generate_series(1, 4)", "[1, 2, 3, 4]" },
        { "generate_series(4, 1, -1)", "[4, 3, 2, 1]" },
        { "generate_series(0, 10, 3)", "[0, 3, 6, 9]" },
        { "generate_series(1, 4, 0)", "[]" },
        { "generate_series(x, 5)", "[2, 3, 4, 5]" },
        { "generate_series(-2)", "[]" },
        { "generate_series(1, 1, -1)", "[1]" },
        { "generate_series(1, NULL)", "NULL" },
        { "range(1, 4, 0)", "[]" },
        { "range(4, 1, -1)", "[4, 3, 2]" },
        { "range(3)", "[0, 1, 2]" },
        { "range(9223372036854775806, 9223372036854775807, 2)", "[9223372036854775806]" },
        { "generate_series(9223372036854775806, 9223372036854775807)", "[9223372036854775806, 9223372036854775807]" },
        { "generate_series(-9223372036854775808, -9223372036854775807)", "[-9223372036854775808, -9223372036854775807]" },
        { "generate_series(0, 9223372036854775807, 4611686018427387904)", "[0, 4611686018427387904]" },

        // Over TIMESTAMPs by an INTERVAL, each next one the one before plus the step; a DATE read as a TIMESTAMP.
        {
            "generate_series(TIMESTAMP '2020-01-31 00:00:00', TIMESTAMP '2020-04-30 00:00:00', INTERVAL '1' MONTH)",
            "[2020-01-31 00:00:00, 2020-02-29 00:00:00, 2020-03-29 00:00:00, 2020-04-29 00:00:00]"
        },
        { "range(TIMESTAMP '2020-01-01 00:00:00', TIMESTAMP '2020-01-03 00:00:00', INTERVAL '1' DAY)", "[2020-01-01 00:00:00, 2020-01-02 00:00:00]" },
        {
            "generate_series(DATE '2020-01-01', DATE '2020-01-02', INTERVAL '12' HOUR)",
            "[2020-01-01 00:00:00, 2020-01-01 12:00:00, 2020-01-02 00:00:00]"
        },
        {
            "generate_series(TIMESTAMP '2020-01-03 00:00:00', TIMESTAMP '2020-01-01 00:00:00', INTERVAL '-1' DAY)",
            "[2020-01-03 00:00:00, 2020-01-02 00:00:00, 2020-01-01 00:00:00]"
        },
        { "generate_series(TIMESTAMP '2020-01-01 00:00:00', TIMESTAMP '2020-01-03 00:00:00', INTERVAL '0' DAY)", "[]" },
        { "generate_series(TIMESTAMP '2020-01-01 00:00:00', NULL, NULL)", "NULL" },

        // At the TIMESTAMP range's ends: the value after the last is never made.
        { "generate_series(DATE '9999-12-31', DATE '9999-12-31', INTERVAL '1' DAY)", "[9999-12-31 00:00:00]" },
        { "range(TIMESTAMP '9999-12-31 23:00:00', TIMESTAMP '9999-12-31 23:30:00', INTERVAL '1' HOUR)", "[9999-12-31 23:00:00]" },
        { "generate_series(TIMESTAMP '0001-01-01 12:00:00', TIMESTAMP '0001-01-01 06:00:00', INTERVAL '-1' DAY)", "[0001-01-01 12:00:00]" },
        {
            "generate_series(TIMESTAMP '9999-10-31 00:00:00', TIMESTAMP '9999-12-31 00:00:00', INTERVAL '1' MONTH)",
            "[9999-10-31 00:00:00, 9999-11-30 00:00:00, 9999-12-30 00:00:00]"
        },
        { "range(TIMESTAMP '0001-03-31 00:00:00', TIMESTAMP '0001-01-01 00:00:00', INTERVAL '-1' MONTH)", "[0001-03-31 00:00:00, 0001-02-28 00:00:00, 0001-01-28 00:00:00]" },
        { "len(generate_series(TIMESTAMP '2000-01-01 00:00:00', TIMESTAMP '2000-01-01 00:00:01', INTERVAL '0.000001' SECOND))", "1000001" },

        // By months, reaching the stop or not, either way.
        { "generate_series(TIMESTAMP '2020-01-01 00:00:00', TIMESTAMP '2020-03-01 00:00:00', INTERVAL '1' MONTH)", "[2020-01-01 00:00:00, 2020-02-01 00:00:00, 2020-03-01 00:00:00]" },
        { "range(TIMESTAMP '2020-01-01 00:00:00', TIMESTAMP '2020-03-01 00:00:00', INTERVAL '1' MONTH)", "[2020-01-01 00:00:00, 2020-02-01 00:00:00]" },
        { "generate_series(TIMESTAMP '2020-03-01 00:00:00', TIMESTAMP '2020-01-01 00:00:00', INTERVAL '-1' MONTH)", "[2020-03-01 00:00:00, 2020-02-01 00:00:00, 2020-01-01 00:00:00]" },
        { "range(TIMESTAMP '2020-03-01 00:00:00', TIMESTAMP '2020-01-01 00:00:00', INTERVAL '-1' MONTH)", "[2020-03-01 00:00:00, 2020-02-01 00:00:00]" },
    };

    [Theory]
    [MemberData(nameof(Structure))]
    public void AStructuralFunction_AsDuckDbGivesIt(string expression, string expected) => Assert.Equal(expected, One(expression));

    // ---- types: each as DuckDB's DESCRIBE gives it, or as the document says DbspNet types it ----

    [Theory]
    [InlineData("list_sum(l)", "HUGEINT")]
    [InlineData("list_sum(d)", "DOUBLE")]
    [InlineData("list_sum(b)", "HUGEINT")]
    [InlineData("list_sum([])", "HUGEINT")]
    [InlineData("list_sum([0.5, 0.25])", "DECIMAL(38,2)")]
    [InlineData("list_sum([9.9::DECIMAL(2,1)])", "DECIMAL(38,1)")]
    [InlineData("list_avg(l)", "DOUBLE")]
    [InlineData("list_avg([1.5::DECIMAL(2,1)])", "DOUBLE")]
    [InlineData("list_avg([NULL])", "DOUBLE")]
    [InlineData("list_count(l)", "BIGINT")]
    [InlineData("list_min(s)", "VARCHAR")]
    [InlineData("list_min([NULL])", "NULL")]
    [InlineData("list_first(n)", "INTEGER[]")]
    [InlineData("list_mode([NULL])", "NULL")]
    [InlineData("list_bit_and(l)", "INTEGER")]
    [InlineData("list_bit_and([NULL])", "BIGINT")]
    [InlineData("list_bool_and([NULL])", "BOOLEAN")]
    [InlineData("list_product(l)", "DOUBLE")]
    [InlineData("list_string_agg(l)", "VARCHAR")]
    [InlineData("list_median(l)", "DOUBLE")]
    [InlineData("list_median([NULL])", "DOUBLE")]
    [InlineData("list_median(s)", "VARCHAR")]
    [InlineData("list_median([1::REAL])", "FLOAT")]
    [InlineData("list_median([1.5::DECIMAL(5,2)])", "DECIMAL(5,2)")]
    [InlineData("list_median([DATE '2020-01-01'])", "TIMESTAMP")]
    [InlineData("list_mad(l)", "DOUBLE")]
    [InlineData("list_mad([1.5::DECIMAL(5,2)])", "DECIMAL(5,2)")]
    [InlineData("list_mad([DATE '2020-01-01'])", "INTERVAL DAY TO SECOND")]
    [InlineData("list_entropy(s)", "DOUBLE")]
    [InlineData("list_kurtosis(l)", "DOUBLE")]
    [InlineData("list_var_samp(l)", "DOUBLE")]
    [InlineData("list_approx_count_distinct(l)", "BIGINT")]
    [InlineData("list_sum(NULL)", "NULL")]
    [InlineData("list_aggregate(NULL, 'no_such_aggregate')", "NULL")]
    [InlineData("list_zip(l, s)", "TUPLE(INTEGER, VARCHAR)[]")]
    [InlineData("list_zip(l, NULL)", "TUPLE(INTEGER, NULL)[]")]
    [InlineData("list_zip(l, s)[1][2]", "VARCHAR")]
    [InlineData("list_select(l, [1])", "INTEGER[]")]
    [InlineData("list_select(l, NULL)", "NULL")]
    [InlineData("list_where(s, [true])", "VARCHAR[]")]
    [InlineData("list_grade_up(s)", "BIGINT[]")]
    [InlineData("list_resize(l, 2, 2.5)", "INTEGER[]")]
    [InlineData("list_resize(NULL, 2)", "NULL")]
    [InlineData("list_intersect(l, [2::BIGINT])", "BIGINT[]")]
    [InlineData("list_unique(l)", "BIGINT")]
    [InlineData("list_has_all(l, [1])", "BOOLEAN")]
    [InlineData("array_pop_back(n)", "INTEGER[][]")]
    [InlineData("array_pop_back(NULL)", "NULL")]
    [InlineData("array_value(1, 2::BIGINT)", "BIGINT[]")]
    [InlineData("repeat(s, 2)", "VARCHAR[]")]
    [InlineData("repeat('a', 2)", "VARCHAR")]
    [InlineData("repeat([1], NULL)", "NULL")]
    [InlineData("repeat('a', NULL)", "VARCHAR")]
    [InlineData("generate_series(3)", "BIGINT[]")]
    [InlineData("generate_series(DATE '2020-01-01', DATE '2020-01-02', INTERVAL '1' DAY)", "TIMESTAMP[]")]
    [InlineData("range(NULL, NULL, NULL)", "BIGINT[]")]
    public void TheType_IsDuckDbsOrTheDocumentsOne(string expression, string type) => Assert.Equal(type, TypeOf(expression));

    // ---- errors ----

    [Theory]
    [InlineData("SELECT list_aggregate(l, 'nosuch') FROM t", "Aggregate Function with name nosuch does not exist!")]
    [InlineData("SELECT list_aggregate(l, NULL) FROM t", "Aggregate Function with name NULL does not exist!")]
    [InlineData("SELECT list_aggregate(l, '') FROM t", "Aggregate Function with name  does not exist!")]
    [InlineData("SELECT list_aggregate(l, 'quantile_cont', 0.5) FROM t", "list_aggregate does not support the aggregate 'quantile_cont'")]
    [InlineData("SELECT list_aggregate(l, 'histogram') FROM t", "returns DuckDB's MAP, which DbspNet does not have")]
    [InlineData("SELECT list_histogram(l) FROM t", "returns DuckDB's MAP, which DbspNet does not have")]
    [InlineData("SELECT list_aggregate(l, s[1]) FROM t", "The \"function_name\" argument in function \"list_aggregate\" must be a constant expression")]
    [InlineData("SELECT list_aggregate(s, 'string_agg', s[1]) FROM t", "The \"arg\" argument in function \"string_agg\" must be a constant expression")]
    [InlineData("SELECT list_aggregate(s, 'string_agg', 1) FROM t", "'string_agg(VARCHAR, INTEGER)'")]
    [InlineData("SELECT list_aggregate(l, 'sum', 3) FROM t", "'sum(INTEGER, INTEGER)'")]
    [InlineData("SELECT list_aggregate(l) FROM t", "No function matches the given name and argument types 'list_aggregate(INTEGER[])'")]
    [InlineData("SELECT list_aggregate(5, 'sum') FROM t", "No function matches the given name and argument types 'list_aggregate(INTEGER, VARCHAR)'")]
    [InlineData("SELECT list_sum(l, 2) FROM t", "No function matches the given name and argument types 'list_sum(INTEGER[], INTEGER)'")]
    [InlineData("SELECT list_bool_and(l) FROM t", "'bool_and(INTEGER)'")]
    [InlineData("SELECT list_bit_and(d) FROM t", "'bit_and(DOUBLE PRECISION)'")]
    [InlineData("SELECT list_bit_and([1.5]) FROM t", "'bit_and(DECIMAL(2,1))'")]
    [InlineData("SELECT list_sum(s) FROM t", "'sum(VARCHAR)'")]
    [InlineData("SELECT list_avg(b) FROM t", "'avg(BOOLEAN)'")]
    [InlineData("SELECT list_product(b) FROM t", "'product(BOOLEAN)'")]
    [InlineData("SELECT list_kurtosis(s) FROM t", "'kurtosis(VARCHAR)'")]
    [InlineData("SELECT list_var_samp(b) FROM t", "'var_samp(BOOLEAN)'")]
    [InlineData("SELECT list_mad(s) FROM t", "'mad(VARCHAR)'")]
    [InlineData("SELECT list_median([INTERVAL '1' DAY]) FROM t", "'median(INTERVAL DAY)'")]
    [InlineData("SELECT list_string_agg(n) FROM t", "'string_agg' of INTEGER[] elements: DbspNet casts no LIST or STRUCT to VARCHAR")]
    [InlineData("SELECT array_to_string(n, ',') FROM t", "ARRAY_TO_STRING of INTEGER[][]: DbspNet casts no LIST or STRUCT to VARCHAR")]
    [InlineData("SELECT list_approx_count_distinct(n) FROM t", "'approx_count_distinct(INTEGER[])'")]
    [InlineData("SELECT list_zip() FROM t", "Provide at least one argument to list_zip")]
    [InlineData("SELECT list_zip(true) FROM t", "Provide at least one list argument to list_zip")]
    [InlineData("SELECT list_zip(l, 5) FROM t", "Parameter type needs to be List")]
    [InlineData("SELECT list_zip(l, s, true, false) FROM t", "Parameter type needs to be List")]
    [InlineData("SELECT {'a': 1, 'b': 2}[2] FROM t", "struct_extract with an integer key can only be used on unnamed structs, use a string key instead")]
    [InlineData("SELECT row(1, 'x')[3] FROM t", "Key index 3 for struct_extract out of range - expected an index between 1 and 2")]
    [InlineData("SELECT list_zip(l)[1][0] FROM t", "Key index 0 for struct_extract out of range - expected an index between 1 and 1")]
    [InlineData("SELECT list_select(l, [1.5]) FROM t", "'list_select(INTEGER[], DECIMAL(2,1)[])'")]
    [InlineData("SELECT list_select(l, [1::HUGEINT]) FROM t", "'list_select(INTEGER[], HUGEINT[])'")]
    [InlineData("SELECT list_where(l, [1, 0]) FROM t", "'list_where(INTEGER[], INTEGER[])'")]
    [InlineData("SELECT list_grade_up(l, 'UP') FROM t", "Enum value: unrecognized value \"UP\" for enum \"OrderType\"")]
    [InlineData("SELECT list_grade_up(l, 'ASC', 'NULLS MIDDLE') FROM t", "Enum value: unrecognized value \"NULLS MIDDLE\" for enum \"OrderByNullType\"")]
    [InlineData("SELECT list_grade_up(l, s[1]) FROM t", "The \"sort_order\" argument in function \"list_grade_up\" must be a constant expression")]
    [InlineData("SELECT list_grade_up(l, 'ASC', s[1]) FROM t", "The \"null_order\" argument in function \"list_grade_up\" must be a constant expression")]
    [InlineData("SELECT list_grade_up(k) FROM t", "list_grade_up can only operate on LISTs")]
    [InlineData("SELECT list_resize([], 2, 7) FROM t", "Unimplemented type for cast (INTEGER -> \"NULL\")")]
    [InlineData("SELECT list_resize(l, 'x') FROM t", "'list_resize(INTEGER[], VARCHAR)'")]
    [InlineData("SELECT list_intersect(l, ['2']) FROM t", "not comparable")]
    [InlineData("SELECT array_pop_back('abc') FROM t", "takes a list")]
    [InlineData("SELECT array_value() FROM t", "array_value requires at least one argument")]
    [InlineData("SELECT repeat(5, 2) FROM t", "'repeat(INTEGER, INTEGER)'")]
    [InlineData("SELECT repeat(l, 2::HUGEINT) FROM t", "'repeat(INTEGER[], HUGEINT)'")]
    [InlineData("SELECT generate_series() FROM t", "'generate_series()'")]
    [InlineData("SELECT generate_series(1, 2, 3, 4) FROM t", "'generate_series(INTEGER, INTEGER, INTEGER, INTEGER)'")]
    [InlineData("SELECT generate_series(3::HUGEINT) FROM t", "'generate_series(HUGEINT)'")]
    [InlineData("SELECT range(1.5) FROM t", "'range(DECIMAL(38,1))'")]
    [InlineData("SELECT generate_series(TIMESTAMP '2020-01-01 00:00:00', TIMESTAMP '2020-01-03 00:00:00', 1) FROM t", "'generate_series(TIMESTAMP, TIMESTAMP, INTEGER)'")]
    [InlineData("SELECT generate_series(1, TIMESTAMP '2020-01-03 00:00:00', INTERVAL '1' DAY) FROM t", "'generate_series(INTEGER, TIMESTAMP, INTERVAL DAY)'")]
    [InlineData("SELECT * FROM generate_series(1, 3)", "the table function 'generate_series' is not supported in FROM")]
    [InlineData("SELECT * FROM range(3) AS r", "the table function 'range' is not supported in FROM")]
    [InlineData("SELECT struct_extract(list_zip([1], [2])[1], '') FROM t", "struct_extract with a string key cannot be used on an unnamed struct, use a numeric index instead")]
    [InlineData("SELECT list_zip([5], [6])[1][''] FROM t", "struct_extract with a string key cannot be used on an unnamed struct, use a numeric index instead")]
    public void IsRefused_AsDuckDbRefusesIt(string sql, string message) =>
        Assert.Contains(message, Refused(sql).Message, StringComparison.Ordinal);

    /// <summary>A NULL among the selector's elements, a negative size, a step of mixed signs, a sum past HUGEINT and a
    /// kurtosis past DOUBLE fail the step, on every engine, with DuckDB's message.</summary>
    [Theory]
    [InlineData("list_where(l, b)", typeof(ArgumentException), "NULLs are not allowed as list elements in the second input parameter.")]
    [InlineData("list_select(l, [1, NULL])", typeof(ArgumentException), "NULLs are not allowed as list elements in the second input parameter.")]
    [InlineData("list_resize(l, x - 3)", typeof(OverflowException), "Type INT32 with value -1 can't be cast because the value is out of range for the destination type UINT64")]
    [InlineData("list_resize(l, -1::BIGINT)", typeof(OverflowException), "Type INT64 with value -1 can't be cast because the value is out of range for the destination type UINT64")]
    [InlineData("list_sum([170141183460469231731687303715884105727, 1])", typeof(OverflowException), "Overflow in HUGEINT addition: 170141183460469231731687303715884105727 + 1")]
    [InlineData("list_avg([170141183460469231731687303715884105727::HUGEINT, 3])", typeof(OverflowException), "Overflow in HUGEINT addition: 170141183460469231731687303715884105727 + 3")]
    [InlineData("list_kurtosis([1e300, -1e300, 1e300, -1e300, 1])", typeof(OverflowException), "Kurtosis is out of range!")]
    [InlineData("generate_series(0, 9223372036854775807, 1)", typeof(ArgumentException), "Lists larger than 2^32 elements are not supported")]
    [InlineData("generate_series(TIMESTAMP '2000-01-01 00:00:00', TIMESTAMP '2000-01-02 00:00:00', INTERVAL '0.000001' SECOND)", typeof(ArgumentException), "Lists larger than 2^32 elements are not supported")]
    [InlineData("list_sum([170141183460469231731687303715884105727::HUGEINT, 1, -1])", typeof(OverflowException), "Overflow in HUGEINT addition: 170141183460469231731687303715884105727 + 1")]
    [InlineData("list_avg([170141183460469231731687303715884105727::HUGEINT, 1, -1])", typeof(OverflowException), "Overflow in HUGEINT addition: 170141183460469231731687303715884105727 + 1")]
    [InlineData("list_sum([-170141183460469231731687303715884105727::HUGEINT, -1, -1])", typeof(OverflowException), "Overflow in HUGEINT addition: -170141183460469231731687303715884105728 + -1")]
    [InlineData("list_sum([90000000000000000000000000000000000000::DECIMAL(38,0), 90000000000000000000000000000000000000::DECIMAL(38,0), -90000000000000000000000000000000000000::DECIMAL(38,0)])", typeof(OverflowException), "Overflow in HUGEINT addition: 90000000000000000000000000000000000000 + 90000000000000000000000000000000000000")]
    [InlineData("list_resize([1], -0.6::DOUBLE)", typeof(OverflowException), "Type DOUBLE with value -0.6 can't be cast because the value is out of range for the destination type UINT64")]
    [InlineData("list_resize([1], -0.6::REAL)", typeof(OverflowException), "Type FLOAT with value -0.6 can't be cast because the value is out of range for the destination type UINT64")]
    [InlineData("list_resize([1], -0.6)", typeof(OverflowException), "Failed to cast decimal value -1 to type UINT64")]
    [InlineData("repeat('ab', 3000000000)", typeof(OverflowException), "Cannot create a string of size: '2' * '3000000000', the maximum supported string size is: '2147483591'")]
    [InlineData("repeat([1, 2], 2000000000)", typeof(OverflowException), "Cannot create a list of size: '2' * '2000000000', the result is too large")]
    // A DECIMAL sum of 39 digits, DuckDB's message.
    [InlineData("list_sum([60000000000000000000000000000000000000::DECIMAL(38,0), 60000000000000000000000000000000000000::DECIMAL(38,0)])", typeof(OverflowException), "Overflow in SUM of DECIMAL: the result does not fit in DECIMAL(38)")]
    public void FailsTheStep_OnEveryEngine(string expression, Type type, string message)
    {
        var e = Assert.ThrowsAny<Exception>(() => One(expression));
        Assert.IsType(type, e);
        Assert.Equal(message, e.Message);
    }

    // ---- the functions where expressions are moved, renumbered and compared; each expected result is DuckDB's ----

    public static TheoryData<string, string[]> Queries => new()
    {
        // In WHERE, and a filter pushed below a projection that computes its column.
        { "SELECT k FROM t WHERE list_sum(l) > 3", ["1", "2", "5"] },
        { "SELECT k, list_sum(l) AS s FROM t WHERE list_count(s) >= 1", ["1|7", "2|9", "4|NULL", "5|6"] },
        { "SELECT k, r FROM (SELECT k, list_select(l, [1, 2]) AS r, x + 1 AS w FROM t) q WHERE list_sum(r) > w", ["1|[3, 1]", "2|[4, 5]"] },
        { "SELECT k FROM t WHERE list_has_all(generate_series(0, 5), l) AND array_has(l, 2)", ["1", "5"] },

        // As GROUP BY keys, and over a group's list.
        { "SELECT list_count(l), count(*) FROM t GROUP BY list_count(l)", ["0|1", "2|1", "3|1", "4|1", "NULL|1"] },
        {
            "SELECT x, list_sum(list(k)), list_string_agg(list(k ORDER BY k)), list_median(list(k)), list_grade_up(list(k ORDER BY k DESC)) FROM t GROUP BY x",
            ["2|6|1,5|3|[2, 1]", "3|2|2|2|[1]", "5|4|4|4|[1]", "NULL|3|3|3|[1]"]
        },
        { "SELECT x, sum(list_count(l)) FROM t GROUP BY x HAVING list_mode(list(k ORDER BY k)) > 1", ["3|2", "5|0", "NULL|NULL"] },
        { "SELECT list_zip(l, [x])[1][1] AS a, count(*) FROM t GROUP BY list_zip(l, [x])[1][1]", ["1|1", "3|1", "4|1", "NULL|2"] },

        // As a join's condition, and as a join key.
        { "SELECT t.k AS tk, u.k AS uk FROM t JOIN u ON list_has_all(t.l, u.m)", ["1|1", "1|5", "5|1", "5|5"] },
        { "SELECT t.k AS tk, u.k AS uk FROM t JOIN u ON generate_series(1, list_count(t.l)) = u.m", ["5|5"] },
        { "SELECT t.k AS tk, u.k AS uk FROM t JOIN u ON t.k = u.k AND list_unique(list_intersect(t.l, u.m)) > 1", ["1|1", "5|5"] },

        // Inside lambdas, and lambdas inside them.
        {
            "SELECT k, list_transform(n, lambda e: list_sum(e)), list_filter(list_zip(l, s), lambda p: p[1] > 1) FROM t",
            ["1|[3, 3, NULL, 3]|[[3, b], [2, b]]", "2|[4, NULL]|[[4, c], [5, NULL]]", "3|NULL|[]", "4|[]|[]", "5|[3]|[[2, NULL], [3, NULL]]"]
        },
        {
            "SELECT k, list_transform(l, lambda e: generate_series(1, e)), [list_aggregate([e, x], 'max') FOR e IN l] FROM t",
            ["1|[[1, 2, 3], [1], NULL, [1, 2], [1]]|[3, 2, 2, 2, 2]", "2|[[1, 2, 3, 4], [1, 2, 3, 4, 5]]|[4, 5]", "3|NULL|NULL", "4|[]|[]", "5|[[1], [1, 2], [1, 2, 3]]|[2, 2, 3]"]
        },
        { "SELECT k, list_reduce(list_where(l, [true, true, false]), lambda a, b: a + b, 0) FROM t", ["1|4", "2|9", "3|NULL", "4|NULL", "5|3"] },
        {
            "SELECT k, list_where(s, list_transform(s, lambda e: e IS NOT NULL)), list_select(st, list_grade_up(st, 'DESC')) FROM t",
            ["1|[b, a, b]|[[NULL, y], [1, x]]", "2|[c]|[[2, z]]", "3|[]|NULL", "4|[d]|[]", "5|[a]|NULL"]
        },

        // UNNEST of a list function's list, in a select list and in FROM.
        { "SELECT k, unnest(generate_series(1, x)) FROM t", ["1|1", "1|2", "2|1", "2|2", "2|3", "4|1", "4|2", "4|3", "4|4", "4|5", "5|1", "5|2"] },
        { "SELECT t.k, g.v FROM t, LATERAL UNNEST(list_grade_up(t.l)) AS g(v)", ["1|1", "1|2", "1|3", "1|4", "1|5", "2|1", "2|2", "5|1", "5|2", "5|3"] },
        { "SELECT t.k, g.v FROM t, UNNEST(list_grade_up(t.l)) AS g(v)", ["1|1", "1|2", "1|3", "1|4", "1|5", "2|1", "2|2", "5|1", "5|2", "5|3"] },

        // ORDER BY with a LIMIT, DISTINCT, a correlated subquery, a window.
        { "SELECT k FROM t ORDER BY list_avg(l) DESC NULLS LAST, k LIMIT 2", ["2", "5"] },
        { "SELECT DISTINCT list_unique(l) FROM t", ["0", "2", "3", "NULL"] },
        { "SELECT k, (SELECT list_sum(list(u.y)) FROM u WHERE list_has_all(u.m, t.l)) FROM t", ["1|3", "2|NULL", "3|NULL", "4|8", "5|3"] },
        { "SELECT k, x FROM t WHERE x IN (SELECT list_max(m) - 1 FROM u WHERE list_unique(m) = 2)", ["1|2", "2|3", "4|5", "5|2"] },
        { "SELECT k, sum(list_sum(l)) OVER (PARTITION BY x) FROM t", ["1|13", "2|9", "3|NULL", "4|NULL", "5|13"] },

        // Several in one select list, over every row.
        {
            "SELECT k, list_resize(l, x, k), repeat(s, x), array_pop_back(array_pop_front(l)) FROM t",
            ["1|[3, 1]|[b, NULL, a, b, b, NULL, a, b]|[1, NULL, 2]", "2|[4, 5, 2]|[c, c, c]|[]", "3|NULL|NULL|NULL", "4|[4, 4, 4, 4, 4]|[NULL, d, NULL, d, NULL, d, NULL, d, NULL, d]|[]", "5|[1, 2]|[a, a]|[2]"]
        },
        {
            "SELECT k, list_entropy(l), list_kurtosis_pop(l), list_skewness(d), list_sem(d), list_mad(d) FROM t",
            ["1|1.5|-1.3719008264462809|0.5855827262813877|0.5931710140017395|1", "2|1|-2|NULL|0|0", "3|NULL|NULL|NULL|NULL|NULL", "4|0|NULL|NULL|NULL|NULL", "5|1.5849625007211559|-1.5|NULL|0|0"]
        },
        {
            "SELECT k, list_bit_or(l), list_bool_and(b), list_product(d), list_any_value(s), list_last(s), list_first(n) FROM t",
            ["1|3|false|15|b|b|[1, 2]", "2|5|true|0.5|c|c|[4]", "3|NULL|NULL|NULL|NULL|NULL|NULL", "4|NULL|NULL|NULL|d|d|NULL", "5|3|false|4|a|a|[1, 2]"]
        },

        // The variance from exact moments: 19/12 rounded once (DuckDB's Welford update gives 1.5833333333333335).
        {
            "SELECT k, list_aggregate(l, 'stddev_pop'), list_var_samp(d) FROM t",
            ["1|0.82915619758885|1.5833333333333333", "2|0.5|NULL", "3|NULL|NULL", "4|NULL|NULL", "5|0.816496580927726|0"]
        },

        // The moments of a DECIMAL read it as a DOUBLE, in an aggregate too.
        { "SELECT var_pop(x * 1.5), stddev_samp(x * 0.5), var_samp(x * 0.25) FROM t", ["3.375|0.7071067811865476|0.125"] },

        // Recursion: a loop's list resized each round.
        {
            "WITH RECURSIVE r AS (SELECT 1 AS i, [1] AS v UNION ALL SELECT i + 1, list_resize(v, i + 1, i) FROM r WHERE i < 4) SELECT i, v FROM r",
            ["1|[1]", "2|[1, 1]", "3|[1, 1, 2]", "4|[1, 1, 2, 3]"]
        },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void AQueryWithListFunctions_GivesDuckDbsRows(string sql, string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), Rows(sql));

    /// <summary>Every spelling of one list aggregate resolves to one expression: two aggregates over two spellings are
    /// one aggregate.</summary>
    [Fact]
    public void TwoSpellingsOfOneListAggregate_AreOneExpression()
    {
        var plan = Plan("SELECT sum(list_sum(l)), sum(list_aggregate(l, 'SUM')) + 1, sum(array_aggr(l, 'sum')) FROM t");
        Assert.Single(Nodes<AggregatePlan>(plan).Single().Aggregates);
        Assert.Equal(["22|23|22"], Rows("SELECT sum(list_sum(l)), sum(list_aggregate(l, 'SUM')) + 1, sum(array_aggr(l, 'sum')) FROM t"));
        Assert.Equal(2, Nodes<AggregatePlan>(Plan("SELECT sum(list_sum(l)), sum(list_aggregate(l, 'max')) FROM t")).Single().Aggregates.Count);
        Assert.Single(Nodes<AggregatePlan>(Plan("SELECT max(list_avg(l)), max(list_aggregate(l, 'mean')) FROM t")).Single().Aggregates);
        Assert.Single(Nodes<AggregatePlan>(Plan("SELECT max(list_string_agg(s)), max(list_aggregate(s, 'group_concat')) FROM t")).Single().Aggregates);
    }

    /// <summary>The distinct nodes of <paramref name="root"/> of type <typeparamref name="T"/>.</summary>
    private static List<T> Nodes<T>(LogicalPlan root) where T : LogicalPlan
    {
        var seen = new HashSet<LogicalPlan>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<LogicalPlan>([root]);
        var hits = new List<T>();
        while (stack.TryPop(out var node))
        {
            if (!seen.Add(node))
            {
                continue;
            }

            if (node is T t)
            {
                hits.Add(t);
            }

            foreach (var property in node.GetType().GetProperties())
            {
                switch (property.GetValue(node))
                {
                    case LogicalPlan child:
                        stack.Push(child);
                        break;
                    case IEnumerable<LogicalPlan> children:
                        foreach (var child in children)
                        {
                            stack.Push(child);
                        }

                        break;
                }
            }
        }

        return hits;
    }

    // ---- loops over incremental steps: each engine's accumulated rows are the oracle's over the tables as they stand ----

    public static TheoryData<string> Loops => new()
    {
        "WITH MUTUALLY RECURSIVE r (k INT, v INT[]) AS (SELECT k, l FROM t WHERE l IS NOT NULL UNION " +
            "SELECT k, list_resize(list_where(v, list_transform(v, lambda e: coalesce(e < 9, false))), list_count(v) + 1, k + list_count(v)) FROM r WHERE list_count(v) < 6) " +
            "SELECT k, v FROM r",
        "WITH RECURSIVE r AS (SELECT k, generate_series(1, k) AS v, 0 AS d FROM t UNION " +
            "SELECT r.k, list_intersect(v, generate_series(d, list_sum(u.m)::BIGINT)), d + 1 FROM r JOIN u ON r.k = u.k WHERE d < 3) " +
            "SELECT k, v, d, list_median(v), list_mode(v) FROM r",
    };

    [Theory]
    [MemberData(nameof(Loops))]
    public void ALoopWithListFunctions_OverInsertsAndDeletes_GivesTheOraclesRows(string sql)
    {
        // Three steps on both tables: inserts, then deletes among them.
        (object?[][] T, object?[][] U, long Weight)[] steps =
        [
            ([RowsT[0], RowsT[1], RowsT[2]], [RowsU[0], RowsU[1]], 1),
            ([RowsT[3], RowsT[4]], [RowsU[3]], 1),
            ([RowsT[0], RowsT[3]], [RowsU[1]], -1),
        ];
        var plan = Plan(sql);
        var program = SqlProgram.Compile([TableT, TableU, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
        var queries = new[] { Engine.Typed, Engine.Structural, Engine.Spine, Engine.Optimized }.ToDictionary(
            e => e,
            e => e switch
            {
                Engine.Typed => PlanToCircuit.Compile(plan),
                Engine.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
                Engine.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
                _ => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
            });
        var accumulated = queries.Keys.Append(Engine.Program).ToDictionary(e => e, _ => ZSet<StructuralRow, Z64>.Empty);
        var tables = new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal) { ["t"] = ZSet<StructuralRow, Z64>.Empty, ["u"] = ZSet<StructuralRow, Z64>.Empty };
        for (var s = 0; s < steps.Length; s++)
        {
            var (t, u, weight) = steps[s];
            var changes = new Dictionary<string, List<(object?[], long)>>(StringComparer.Ordinal)
            {
                ["t"] = [.. t.Select(r => (r, weight))],
                ["u"] = [.. u.Select(r => (r, weight))],
            };
            foreach (var (name, rows) in changes)
            {
                var delta = new ZSetBuilder<StructuralRow, Z64>();
                foreach (var (row, w) in rows)
                {
                    delta.Add(new StructuralRow(row), new Z64(w));
                }

                tables[name] += delta.Build();
                program.Table(name).Push(rows);
                foreach (var q in queries.Values.Where(q => q.Inputs.ContainsKey(name)))
                {
                    q.Table(name).Push(rows);
                }
            }

            program.Step();
            accumulated[Engine.Program] = program.Outputs["v"].CurrentView;
            foreach (var (engine, q) in queries)
            {
                q.Step();
                accumulated[engine] += q.Current;
            }

            var expected = Text(BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(tables, new Dictionary<CteRef, ZSet<StructuralRow, Z64>>())), plan.Schema);
            Assert.NotEmpty(expected);
            foreach (var (engine, rows) in accumulated)
            {
                Assert.True(expected.SequenceEqual(Text(rows, plan.Schema)), $"{engine}, step {s}: expected {Show(expected)}, got {Show(Text(rows, plan.Schema))}");
            }
        }
    }

    /// <summary>A program on two workers shards by keys the functions compute over scalar columns, and gives the serial
    /// program's rows.</summary>
    [Fact]
    public void AProgramOnTwoWorkers_ShardsByListFunctions_AsTheSerialOneComputesThem()
    {
        string[] program =
        [
            "CREATE TABLE w (k INT NOT NULL, y INT)",
            "CREATE VIEW g AS SELECT list_sum(generate_series(1, y)) AS r, COUNT(*) AS c FROM w GROUP BY list_sum(generate_series(1, y))",
            "CREATE VIEW j AS SELECT a.k AS ak, b.k AS bk FROM w a JOIN w b ON list_median([a.y, a.y]) = list_median([b.y]) AND list_count([a.k, b.k]) < a.k",
            "CREATE VIEW d AS SELECT DISTINCT list_unique(repeat([y, k % 3], 2)) AS v FROM w",
        ];
        var outputs = new HashSet<string>(["g", "j", "d"], StringComparer.Ordinal);
        var serial = SqlProgram.Compile(program, outputs, dialect: SqlDialect.DuckDb);
        Assert.True(SqlProgram.TryCompileParallel(program, outputs, 2, out var parallel, dialect: SqlDialect.DuckDb));
        using (parallel)
        {
            for (var step = 0; step < 3; step++)
            {
                // Each step inserts nine rows; the last also deletes the even ones of the step before.
                var rows = Enumerable.Range(step * 7, 9).Select(k => (Row(k), 1L))
                    .Concat(step == 2 ? Enumerable.Range(7, 9).Where(k => k % 2 == 0).Select(k => (Row(k), -1L)) : [])
                    .ToList();
                serial.Table("w").Push(rows);
                parallel!.Table("w").Push(rows);
                serial.Step();
                parallel.Step();
                foreach (var view in outputs)
                {
                    var schema = serial.Outputs[view].Schema;
                    Assert.NotEmpty(Text(serial.Outputs[view].CurrentView, schema));
                    Assert.Equal(Text(serial.Outputs[view].CurrentView, schema), Text(parallel.Outputs[view].CurrentView, schema));
                }
            }
        }

        static object?[] Row(int k) => [k, k % 5 == 4 ? null : k % 5];
    }
}
