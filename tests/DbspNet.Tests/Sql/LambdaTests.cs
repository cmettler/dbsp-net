// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// DuckDB's lambdas (decided with the user on 2026-12-19; docs/design-lambdas.md), each value, type and error as
/// DuckDB 2.0.1 gives it: <c>list_transform</c>, <c>list_filter</c>, <c>list_reduce</c> and <c>invoke</c> under all
/// their names, the list comprehension, closures over the row's columns and over the parameters of the lambdas around,
/// the scopes (a parameter hides a column, an inner parameter an outer one), the typing of <c>list_reduce</c>'s
/// accumulator, aggregates and window functions in a lambda's body, the refusals, and lambdas in every place where an
/// expression is moved, renumbered or compared (filters pushed down, projections pruned and composed, GROUP BY keys,
/// join conditions, aggregate and window arguments, correlated subqueries, recursion). Every result is computed on
/// six engines (the typed-first query, which falls back, the structural, spine and optimized ones, the batch oracle,
/// and a program), which must agree; loops also over steps of inserts and deletes, against the oracle; and a program
/// on two workers reads lambdas over scalar columns (it shards no list). Random histories against DuckDB are in
/// <c>EndToEnd/LambdasDuckDbTests</c>.
/// </summary>
public class LambdaTests
{
    private const string TableT = "CREATE TABLE t (k INT NOT NULL, l INT[], s VARCHAR[], n INT[][], x INT, st STRUCT(a INT, b VARCHAR)[])";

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

    /// <summary>The row of <see cref="TableT"/> that every expression below reads: <c>(1, [1, 2, 3], ['a', NULL,
    /// 'c'], [[1, 2], [3], NULL], 10, [{a: 1, b: 'x'}, {a: NULL, b: 'y'}])</c>.</summary>
    private static readonly object?[] OneRow = [1, L(1, 2, 3), L("a", null, "c"), L(L(1, 2), L(3), null), 10, L(L(1, "x"), L(null, "y"))];

    /// <summary>The rows of <see cref="TableT"/> the queries read.</summary>
    private static readonly object?[][] RowsT =
    [
        OneRow,
        [2, L(4, 5), L("b"), L(L(4), L()), 3, L(L(2, "z"))],
        [3, null, L(), null, null, null],
        [4, L(), L(null, "d"), L(), 5, L()],
        [5, L(1, 2, 3), L("a"), L(L(1, 2)), 10, null],
    ];

    /// <summary>The rows of <see cref="TableU"/> the queries read.</summary>
    private static readonly object?[][] RowsU =
    [
        [1, L(2, 3), 1],
        [2, L(5, 6), 4],
        [3, null, 2],
        [5, L(11, 12), 13],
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
        SqlStructType s => "STRUCT(" + string.Join(", ", s.Fields.Select(f => $"{f.Name} {Name(f.Type)}")) + ")",
        _ => type.Name,
    };

    private static Exception Refused(string sql) =>
        Record.Exception(() => Plan(sql)) ?? throw new Xunit.Sdk.XunitException($"no error for {sql}");

    // ---- values: each expected value is DuckDB 2.0.1's over OneRow ----

    public static TheoryData<string, string> Values => new()
    {
        // list_transform and its other names.
        { "list_transform(l, lambda x: x * 10)", "[10, 20, 30]" },
        { "list_transform(l, lambda x, i: x * i)", "[1, 4, 9]" },
        { "list_apply(l, lambda x: x + x)", "[2, 4, 6]" },
        { "array_transform(l, lambda x: x - 1)", "[0, 1, 2]" },
        { "array_apply(l, lambda x: -x)", "[-1, -2, -3]" },
        { "apply(l, lambda x: x)", "[1, 2, 3]" },
        { "list_transform(CAST([] AS INT[]), lambda x: x + 1)", "[]" },
        { "list_transform(CAST(NULL AS INT[]), lambda x: x + 1)", "NULL" },
        { "list_transform([1, NULL], lambda x: x + 1)", "[2, NULL]" },
        { "list_transform(l, lambda x: CASE WHEN x > 1 THEN 'big' ELSE 'small' END)", "[small, big, big]" },
        { "list_transform(l, lambda x: x IN (1, 3))", "[true, false, true]" },
        { "list_transform(s, lambda e: upper(e))", "[A, NULL, C]" },
        { "list_transform(s, lambda e, i: e || CAST(i AS VARCHAR))", "[a1, NULL, c3]" },
        { "list_transform(l, lambda x: [x, x])", "[[1, 1], [2, 2], [3, 3]]" },
        { "list_transform(l, lambda x: CAST(x AS VARCHAR))", "[1, 2, 3]" },
        { "list_transform(l, lambda x: coalesce(x, 0) + len([x]))", "[2, 3, 4]" },

        // Closures: the row's columns, the parameters around, the names that hide.
        { "list_transform(l, lambda x: x + k)", "[2, 3, 4]" },
        { "list_transform(l, lambda k: k + 1)", "[2, 3, 4]" },
        { "list_transform(l, lambda x: list_transform(l, lambda y: x * 10 + y))", "[[11, 12, 13], [21, 22, 23], [31, 32, 33]]" },
        { "list_transform(l, lambda x: list_transform([10, 20], lambda y: x + y + x))", "[[12, 22], [14, 24], [16, 26]]" },
        { "list_transform(n, lambda x: list_transform(x, lambda x: x * 2))", "[[2, 4], [6], NULL]" },
        { "list_transform(n, lambda e: list_reduce(e, lambda a, b: a + b))", "[3, 3, NULL]" },
        { "list_transform(n, lambda e: list_filter(e, lambda f: f > k))", "[[2], [3], NULL]" },
        { "list_transform(st, lambda r: r.a)", "[1, NULL]" },
        { "list_transform(st, lambda r: r['b'])", "[x, y]" },
        { "list_transform(st, lambda r: {'v': r.a, 'w': k})", "[[1, 1], [NULL, 1]]" },
        { "list_transform(l, lambda X: x + 1)", "[2, 3, 4]" },

        // list_filter and its other names: the condition cast to BOOLEAN, a NULL keeps nothing.
        { "list_filter(l, lambda x: x % 2 = 1)", "[1, 3]" },
        { "list_filter(l, lambda x, i: i > 1)", "[2, 3]" },
        { "list_filter([1, NULL, 3], lambda x: x > 1)", "[3]" },
        { "list_filter([1, 0, 2], lambda x: x)", "[1, 2]" },
        { "list_filter(l, lambda x: NULL)", "[]" },
        { "list_filter(s, lambda e: e IS NOT NULL)", "[a, c]" },
        { "filter(l, lambda x: x > k)", "[2, 3]" },
        { "array_filter(l, lambda x: x < 3)", "[1, 2]" },
        { "list_filter(CAST(NULL AS INT[]), lambda x: true)", "NULL" },
        { "list_filter(['true', 'false', NULL], lambda x: x)", "[true]" },
        { "list_filter(l, lambda x: 'true')", "[1, 2, 3]" },
        { "list_filter([1.5, 0.0, 2.25], lambda x: x)", "[1.50, 2.25]" },
        { "[x FOR x IN [1, 2] IF 1.5]", "[1, 2]" },
        { "CAST(1.5 AS BOOLEAN)", "true" },
        { "CAST(0.0 AS BOOLEAN)", "false" },
        { "TRY_CAST(DATE '2020-01-01' AS BOOLEAN)", "NULL" },

        // list_reduce and its other names.
        { "list_reduce(l, lambda a, b: a + b)", "6" },
        { "list_reduce(l, lambda a, b: a + b, 100)", "106" },
        { "list_reduce(l, lambda a, b, i: a + b * i)", "14" },
        { "list_reduce(l, lambda a, b, i: a + b * i, 10)", "24" },
        { "list_reduce(l, lambda a, b, i: i)", "3" },
        { "list_reduce(l, lambda a, b, i: i, 0)", "3" },
        { "reduce(l, lambda a, b: a * b)", "6" },
        { "array_reduce(l, lambda a, b: greatest(a, b))", "3" },
        { "list_reduce([5], lambda a, b: a + b)", "5" },
        { "list_reduce(CAST([] AS INT[]), lambda a, b: a + b, 5)", "5" },
        { "list_reduce(CAST(NULL AS INT[]), lambda a, b: a + b, 5)", "NULL" },
        { "list_reduce(CAST(NULL AS INT[]), lambda a, b: a + b)", "NULL" },
        { "list_reduce(s, lambda a, b: a || b)", "NULL" },
        { "list_reduce(['a', 'b'], lambda a, b: a || b)", "ab" },
        { "list_reduce([[1], [2, 3]], lambda a, b: a || b)", "[1, 2, 3]" },
        { "list_reduce([[1], NULL, [2]], lambda a, b: a || b)", "NULL" },
        { "list_reduce(l, lambda a, b: a || CAST(b AS VARCHAR), '>')", ">123" },
        { "list_reduce(l, lambda a, b: CAST(a + b AS DOUBLE) / 2)", "2.25" },
        { "list_reduce(l, lambda a, b: a + 10000000000)", "20000000001" },
        { "list_reduce(l, lambda a, b: a + b, 0.5)", "6.5" },
        { "list_reduce(l, lambda a, b: a + b * 1.5)", "8.5" },
        { "list_reduce(l, lambda a, b: (a + b) * 0.5)", "2.3" },
        { "list_reduce(l, lambda a, b: a + b, CAST(100 AS BIGINT))", "106" },
        { "list_reduce(st, lambda a, b: {'a': a.a + b.a, 'b': a.b || b.b})", "[NULL, xy]" },
        { "list_reduce(list_transform(l, lambda x: [x]), lambda a, b: list_concat(b, a))", "[3, 2, 1]" },

        // A BOOLEAN widens to an integer accumulator, as DuckDB's implicit cast does.
        { "list_reduce([1, 2, 3], lambda a, b: a > b)", "0" },
        { "list_reduce([1, 2, 3], lambda a, b: a > b, 0)", "0" },
        { "list_reduce(CAST([1, 2] AS BIGINT[]), lambda a, b: a < b)", "1" },
        { "list_reduce(CAST([1, 2] AS HUGEINT[]), lambda a, b: a < b)", "1" },
        { "list_reduce([true, false], lambda a, b: CAST(a AS INT) + CAST(b AS INT))", "1" },

        // invoke.
        { "invoke(lambda x: x + 1, k)", "2" },
        { "invoke(lambda x, y: x || y, 'a', 'b')", "ab" },
        { "invoke(lambda x: x + 1, NULL)", "NULL" },
        { "invoke(lambda x: list_transform(l, lambda y: x * y), 2)", "[2, 4, 6]" },

        // The list comprehension: an element computed only where its condition holds, its index in the list.
        { "[x * 2 FOR x IN l IF x > 1]", "[4, 6]" },
        { "[x FOR x IN l]", "[1, 2, 3]" },
        { "[x * i FOR x, i IN l]", "[1, 4, 9]" },
        { "[x * i FOR x, i IN [5, 6, 7] IF i > 1]", "[12, 21]" },
        { "[CAST(e AS INT) FOR e IN ['a', '1'] IF e <> 'a']", "[1]" },
        { "[x + k FOR x IN l IF x > k]", "[3, 4]" },
        { "[[y + x FOR y IN l] FOR x IN l IF x < 3]", "[[2, 3, 4], [3, 4, 5]]" },
        { "[x FOR x IN CAST(NULL AS INT[])]", "NULL" },
        { "[i FOR x, i IN s]", "[1, 2, 3]" },
        { "[x FOR x IN [1, NULL] IF x > 0]", "[1]" },
        { "list_transform(l, lambda \"key\": \"key\" + 1)", "[2, 3, 4]" },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void AsDuckDbGivesIt(string expression, string expected) => Assert.Equal(expected, One(expression));

    // ---- types: each as DuckDB's DESCRIBE gives it ----

    [Theory]
    [InlineData("list_transform(l, lambda x: CAST(x AS VARCHAR))", "VARCHAR[]")]
    [InlineData("list_transform(l, lambda x, i: i)", "BIGINT[]")]
    [InlineData("list_transform(st, lambda r: r.a)", "INTEGER[]")]
    [InlineData("list_filter(s, lambda e: true)", "VARCHAR[]")]
    [InlineData("list_filter(n, lambda e: true)", "INTEGER[][]")]
    [InlineData("list_reduce(l, lambda a, b: a + b)", "INTEGER")]
    [InlineData("list_reduce(l, lambda a, b: a + b, CAST(100 AS BIGINT))", "BIGINT")]
    [InlineData("list_reduce(l, lambda a, b: CAST(a + b AS DOUBLE))", "DOUBLE")]
    [InlineData("list_reduce(l, lambda a, b: a + 10000000000)", "BIGINT")]
    [InlineData("list_reduce(l, lambda a, b: a || CAST(b AS VARCHAR), '>')", "VARCHAR")]
    [InlineData("list_reduce(n, lambda a, b: a || b)", "INTEGER[]")]
    [InlineData("invoke(lambda x, y: x || y, 'a', 'b')", "VARCHAR")]
    [InlineData("[CAST(x AS VARCHAR) FOR x IN l]", "VARCHAR[]")]
    [InlineData("list_reduce([1, 2, 3], lambda a, b: a > b)", "INTEGER")]
    [InlineData("list_reduce(CAST([1, 2] AS BIGINT[]), lambda a, b: a < b)", "BIGINT")]
    [InlineData("list_reduce(CAST([1, 2] AS HUGEINT[]), lambda a, b: a < b)", "HUGEINT")]
    [InlineData("list_reduce([true, false], lambda a, b: CAST(a AS INT) + CAST(b AS INT))", "INTEGER")]
    [InlineData("list_transform(NULL, lambda x: x + 1)", "NULL")]
    [InlineData("list_filter(NULL, lambda x: true)", "NULL")]
    [InlineData("[x FOR x IN NULL]", "NULL")]
    [InlineData("[x FOR x IN NULL IF x > 1]", "NULL")]
    [InlineData("list_reduce(NULL, lambda a, b: a + b)", "NULL")]
    [InlineData("list_reduce(NULL, lambda a, b: a + b, 1)", "NULL")]
    public void TheType_IsDuckDbs(string expression, string type) => Assert.Equal(type, TypeOf(expression));

    /// <summary>
    /// list_reduce's accumulator is DuckDB's larger of the starting type (the initial value's, else the element's) and
    /// the lambda's: an integer with a DECIMAL a DECIMAL wide enough for both, two DECIMALs their larger integral part
    /// and scale, a REAL or a DOUBLE over any number; no larger type is an error.
    /// </summary>
    [Theory]
    [InlineData("INTEGER", "DECIMAL(13,1)", "DECIMAL(13,1)")]
    [InlineData("INTEGER", "DECIMAL(4,2)", "DECIMAL(12,2)")]
    [InlineData("BIGINT", "DECIMAL(4,2)", "DECIMAL(21,2)")]
    [InlineData("BIGINT", "DECIMAL(30,2)", "DECIMAL(30,2)")]
    [InlineData("HUGEINT", "DECIMAL(4,2)", "DECIMAL(38,2)")]
    [InlineData("DECIMAL(5,1)", "DECIMAL(6,3)", "DECIMAL(7,3)")]
    [InlineData("DECIMAL(30,1)", "DECIMAL(10,9)", "DECIMAL(38,9)")]
    [InlineData("INTEGER", "DOUBLE", "DOUBLE")]
    [InlineData("BIGINT", "REAL", "FLOAT")]
    [InlineData("DECIMAL(5,2)", "DOUBLE", "DOUBLE")]
    [InlineData("INTEGER", "BIGINT", "BIGINT")]
    [InlineData("BIGINT", "HUGEINT", "HUGEINT")]
    [InlineData("INTEGER", "BOOLEAN", "INTEGER")]
    [InlineData("BOOLEAN", "BIGINT", "BIGINT")]
    [InlineData("BOOLEAN", "HUGEINT", "HUGEINT")]
    [InlineData("DATE", "TIMESTAMP", "TIMESTAMP")]
    [InlineData("INTEGER[]", "BIGINT[]", "BIGINT[]")]
    public void TheAccumulator_IsDuckDbsLargerType(string element, string lambda, string accumulator) =>
        Assert.Equal(accumulator, TypeOf($"list_reduce([CAST(NULL AS {element})], lambda a, b: CAST(NULL AS {lambda}))"));

    // ---- errors ----

    [Theory]
    [InlineData("SELECT list_transform(l, x -> x + 1) FROM t", Parser.DeprecatedArrow)]
    [InlineData("SELECT list_reduce(l, (a, b) -> a + b) FROM t", Parser.DeprecatedArrow)]
    [InlineData("SELECT list_transform(l, lambda x: (SELECT 1)) FROM t", "subqueries in lambda expressions are not supported")]
    [InlineData("SELECT list_transform(l, lambda x: x IN (SELECT 1)) FROM t", "subqueries in lambda expressions are not supported")]
    [InlineData("SELECT list_transform(l, lambda x: EXISTS (SELECT 1)) FROM t", "subqueries in lambda expressions are not supported")]
    [InlineData("SELECT [(SELECT 1) FOR x IN l] FROM t", "subqueries in lambda expressions are not supported")]
    [InlineData("SELECT list_transform(n, lambda x: unnest(x)) FROM t", "UNNEST in lambda expressions is not supported")]
    [InlineData("SELECT lambda x: x + 1 FROM t", "invalid lambda expression")]
    [InlineData("SELECT abs(lambda x: x) FROM t", "invalid lambda expression")]
    [InlineData("SELECT list_transform(lambda x: x, l) FROM t", "No function matches the given name and argument types 'list_transform(LAMBDA, INTEGER[])'")]
    [InlineData("SELECT list_transform(l, lambda x, y, z: x) FROM t", "This lambda function only supports up to two lambda parameters!")]
    [InlineData("SELECT list_filter(l, lambda x, y, z: x) FROM t", "This lambda function only supports up to two lambda parameters!")]
    [InlineData("SELECT [x FOR x, i, j IN l] FROM t", "This lambda function only supports up to two lambda parameters!")]
    [InlineData("SELECT list_reduce(l, lambda x: x) FROM t", "list_reduce expects a function with 2 or 3 arguments")]
    [InlineData("SELECT list_reduce(l, lambda a, b: 'x') FROM t", "No common super type between list element type INTEGER and lambda return type VARCHAR")]
    [InlineData("SELECT list_reduce(l, lambda a, b: 'x', 1) FROM t", "No common super type between initial value type INTEGER and lambda return type VARCHAR")]
    [InlineData("SELECT invoke(lambda x: x + 1, 1, 2) FROM t", "expected 1, got 2.")]
    [InlineData("SELECT invoke(lambda x, y: x + y, 1) FROM t", "expected at least 2, got 1.")]
    [InlineData("SELECT list_transform(l, 5) FROM t", "No function matches the given name and argument types 'list_transform(INTEGER[], INTEGER)'")]
    [InlineData("SELECT list_reduce(l) FROM t", "No function matches the given name and argument types 'list_reduce(INTEGER[])'")]
    [InlineData("SELECT invoke(5) FROM t", "No function matches the given name and argument types 'invoke(INTEGER)'")]
    [InlineData("SELECT list_transform(5, lambda x: x) FROM t", "Invalid LIST argument during lambda function binding!")]
    [InlineData("SELECT list_reduce('a', lambda a, b: a) FROM t", "Invalid LIST argument during lambda function binding!")]
    [InlineData("SELECT [x FOR x IN k] FROM t", "Invalid LIST argument during lambda function binding!")]
    [InlineData("SELECT list_filter(n, lambda e: e) FROM t", "Unimplemented type for cast (INTEGER[] -> BOOLEAN)")]
    [InlineData("SELECT list_filter(st, lambda r: r) FROM t", "Unimplemented type for cast (STRUCT(a INTEGER, b VARCHAR) -> BOOLEAN)")]
    [InlineData("SELECT [x FOR x IN l IF DATE '2020-01-01'] FROM t", "Unimplemented type for cast (DATE -> BOOLEAN)")]
    [InlineData("SELECT CAST(DATE '2020-01-01' AS BOOLEAN) FROM t", "Unimplemented type for cast (DATE -> BOOLEAN)")]
    [InlineData("SELECT list_transform([1], lambda e: e.a) FROM t", "not a STRUCT")]
    [InlineData("SELECT e.k, (SELECT list_transform([{'b': 1}], lambda e: e.x) FROM u WHERE u.k = e.k) FROM t e", "has no field 'x'")]
    [InlineData("SELECT list_transform(l, lambda x, X: x) FROM t", "named twice")]
    [InlineData("SELECT list_transform(l, lambda x: sum(x)) FROM t", "aggregate functions cannot reference lambda parameters")]
    [InlineData("SELECT list_transform(l, lambda x: sum(list_reduce([x], lambda a, b: a + b))) FROM t", "aggregate functions cannot reference lambda parameters")]
    [InlineData("SELECT k, list_transform(l, lambda x: list(x)) FROM t GROUP BY k, l", "aggregate functions cannot reference lambda parameters")]
    [InlineData("SELECT list_transform(l, lambda x: sum(x) OVER (PARTITION BY k)) FROM t", "window functions cannot reference lambda parameters")]
    [InlineData("SELECT list_transform(l, lambda e: e + x) FROM t GROUP BY l", "must appear in GROUP BY")]
    [InlineData("SELECT list_transform(l, lambda y: y + 1), count(*) FROM t GROUP BY list_transform(l, lambda x: x + 1)", "must appear in GROUP BY")]
    [InlineData("SELECT list_transform(st, lambda k: k.a) FROM t", "unknown column 'k.a'")]
    [InlineData("SELECT list_transform(st, lambda r: r.c) FROM t", "has no field 'c'")]
    public void IsRefused_AsDuckDbRefusesIt(string sql, string message) =>
        Assert.Contains(message, Refused(sql).Message, StringComparison.Ordinal);

    [Fact]
    public void AnEmptyListReducedWithoutAnInitialValue_FailsTheStep_OnEveryEngine()
    {
        var e = Assert.Throws<ArgumentException>(() => Rows("SELECT list_reduce(l, lambda a, b: a + b) FROM t"));
        Assert.Equal("Cannot perform list_reduce on an empty input list", e.Message);
    }

    // ---- lambdas where expressions are moved, renumbered and compared; each expected result is DuckDB's ----

    public static TheoryData<string, string[]> Queries => new()
    {
        // A filter pushed below a projection (substituted) and into a join's side (shifted), the lambda reading
        // a computed column and the columns of both sides.
        {
            "SELECT k, x1 FROM (SELECT k, l, x + 1 AS x1 FROM t) q WHERE list_contains(list_transform(l, lambda e: e + x1), 13)",
            ["1|11", "5|11"]
        },
        {
            "SELECT t.k AS tk, u.k AS uk FROM t JOIN u ON t.k = u.k WHERE len(list_filter(u.m, lambda e: e > u.y + t.k)) > 0 AND list_contains(list_transform(t.l, lambda e: e * 2), 2)",
            ["1|1"]
        },
        {
            "SELECT t.k AS tk, u.k AS uk FROM t, u WHERE t.k = u.k AND len(list_filter(u.m, lambda e: e > u.y)) = 2",
            ["1|1", "2|2"]
        },

        // A projection pruned and composed: the lambda's column must survive the pruning.
        {
            "SELECT k, r FROM (SELECT k, s, list_transform(l, lambda e: e + x) AS r, n FROM (SELECT k, s, l, x, n, st FROM t) a) b WHERE k < 3",
            ["1|[11, 12, 13]", "2|[7, 8]"]
        },
        {
            "SELECT k, list_transform(r, lambda e: e * w) FROM (SELECT k, l AS r, x + 1 AS w FROM t) q",
            ["1|[11, 22, 33]", "2|[16, 20]", "3|NULL", "4|[]", "5|[11, 22, 33]"]
        },

        // GROUP BY a lambda, and a lambda over the keys.
        {
            "SELECT list_transform(l, lambda e: e + x), count(*) FROM t GROUP BY list_transform(l, lambda e: e + x)",
            ["NULL|1", "[11, 12, 13]|2", "[7, 8]|1", "[]|1"]
        },
        {
            "SELECT list_transform(l, lambda e: e + x) AS r, count(*) FROM t GROUP BY l, x",
            ["NULL|1", "[11, 12, 13]|2", "[7, 8]|1", "[]|1"]
        },
        {
            "SELECT x, list_transform(list(k ORDER BY k), lambda e: e + x) FROM t GROUP BY x",
            ["10|[11, 15]", "3|[5]", "5|[9]", "NULL|[NULL]"]
        },

        // A join on a lambda: an equi-join key and a condition beyond the keys.
        {
            "SELECT t.k AS tk, u.k AS uk FROM t JOIN u ON list_transform(t.l, lambda e: e + 1) = u.m",
            ["2|2"]
        },
        {
            "SELECT t.k AS tk, u.k AS uk FROM t JOIN u ON list_transform(t.l, lambda e: e + 1)[1:1] = [u.k + 1]",
            ["1|1", "5|1"]
        },
        {
            "SELECT t.k AS tk, u.k AS uk FROM t JOIN u ON t.k <= u.k AND list_contains(list_transform(u.m, lambda e: e - u.k), t.x)",
            ["2|2"]
        },

        // Aggregates over lambdas, and lambdas over aggregates: Logicanet's ++= as it prints it, over text and lists,
        // a NULL in a group making the fold NULL (the groups' values are equal or alone, so the order does not matter).
        {
            "SELECT x, sum(list_reduce(l, lambda a, b: a + b + x, 0)) FROM t GROUP BY x",
            ["10|72", "3|15", "5|0", "NULL|NULL"]
        },
        {
            "SELECT x, list_reduce(list(s[1]), lambda a, b: a || b) FROM t GROUP BY x",
            ["10|aa", "3|b", "5|NULL", "NULL|NULL"]
        },
        {
            "SELECT x, list_reduce(list(l), lambda a, b: a || b) FROM t GROUP BY x",
            ["10|[1, 2, 3, 1, 2, 3]", "3|[4, 5]", "5|[]", "NULL|NULL"]
        },
        {
            "SELECT list_transform([1, 2], lambda e: e + count(*)) FROM t",
            ["[6, 7]"]
        },
        {
            "SELECT k, list_transform(st, lambda r: r.a + k) FROM t GROUP BY k, st",
            ["1|[2, NULL]", "2|[4]", "3|NULL", "4|[]", "5|NULL"]
        },

        // An aggregate in a lambda's body whose argument has a lambda of its own (DuckDB 2.0.1 fails here with an
        // internal error; the value is the sum's, as for any aggregate in a lambda's body).
        {
            "SELECT list_transform([1], lambda e: e + sum(list_reduce(l, lambda a, b: a + b, 0))) FROM t",
            ["[22]"]
        },
        {
            "SELECT list_transform(l, lambda k: list_transform(l, lambda e: e + k)) FROM t WHERE k = 2",
            ["[[8, 9], [9, 10]]"]
        },
        {
            "SELECT x, list_transform(list(k ORDER BY k), lambda e: e - min(k)) FROM t GROUP BY x HAVING len(list_filter(list(k), lambda e: e > x)) = 0",
            ["10|[0, 4]", "3|[0]", "5|[0]", "NULL|[0]"]
        },

        // UNNEST of a lambda's list, in a select list and in FROM (both spellings).
        {
            "SELECT k, unnest(list_transform(l, lambda e: e + x)) FROM t",
            ["1|11", "1|12", "1|13", "2|7", "2|8", "5|11", "5|12", "5|13"]
        },
        {
            "SELECT t.k, q.v FROM t, UNNEST(list_filter(t.l, lambda e: e > 1)) AS q(v)",
            ["1|2", "1|3", "2|4", "2|5", "5|2", "5|3"]
        },
        {
            "SELECT t.k, q.v FROM t, (SELECT unnest(list_transform(t.s, lambda e: upper(e))) AS v) AS q",
            ["1|A", "1|C", "1|NULL", "2|B", "4|D", "4|NULL", "5|A"]
        },

        // A lambda in an aggregate's FILTER and in VALUES.
        {
            "SELECT count(*) FILTER (WHERE list_contains(list_transform(l, lambda e: e + 1), 2)) FROM t",
            ["2"]
        },
        {
            "SELECT * FROM (VALUES (list_transform([1, 2], lambda e: e * 3))) AS q(v)",
            ["[3, 6]"]
        },

        // A window function over a lambda, partitioned by one, and one in a lambda's body (a named window too).
        {
            "SELECT k, sum(x) OVER (PARTITION BY list_transform(l, lambda e: e % 2)) FROM t",
            ["1|20", "2|3", "3|NULL", "4|5", "5|20"]
        },
        {
            "SELECT k, list_transform(l, lambda e: e + sum(x) OVER w) FROM t WINDOW w AS (PARTITION BY x)",
            ["1|[21, 22, 23]", "2|[7, 8]", "3|NULL", "4|[]", "5|[21, 22, 23]"]
        },
        {
            "SELECT k, sum(list_reduce(l, lambda a, b: a + b, 0)) OVER (PARTITION BY x) FROM t",
            ["1|12", "2|9", "3|NULL", "4|0", "5|12"]
        },
        {
            "SELECT k, list_transform(l, lambda e: e + sum(k) OVER (PARTITION BY x)) FROM t",
            ["1|[7, 8, 9]", "2|[6, 7]", "3|NULL", "4|[]", "5|[7, 8, 9]"]
        },

        // A dotted name in a correlated subquery's lambda: the subquery's own columns first, then the field of a STRUCT
        // parameter, then the enclosing query's columns (a parameter that is no STRUCT passes it to them).
        {
            "SELECT e.k, (SELECT list_transform([{'x': u.y}], lambda e: e.x) FROM u WHERE u.k = e.k) FROM t e",
            ["1|[1]", "2|[4]", "3|[2]", "4|NULL", "5|[13]"]
        },
        {
            "SELECT o.k, (SELECT list_transform([{'a': u.y}], lambda s: s.a) FROM u WHERE u.k = o.k) FROM (SELECT k, {'a': x} AS s FROM t) o",
            ["1|[1]", "2|[4]", "3|[2]", "4|NULL", "5|[13]"]
        },
        {
            "SELECT e.k FROM t e WHERE EXISTS (SELECT 1 FROM u WHERE u.k = e.k AND len(list_filter([{'x': u.y}], lambda e: e.x > 1)) > 0)",
            ["2", "3", "5"]
        },
        {
            "SELECT e.k, (SELECT [e.x FOR e IN [{'x': u.y}]] FROM u WHERE u.k = e.k) FROM t e",
            ["1|[1]", "2|[4]", "3|[2]", "4|NULL", "5|[13]"]
        },
        {
            "SELECT e.k, (SELECT list_transform(list({'x': u.y}), lambda e: e.x) FROM u WHERE u.k = e.k) FROM t e",
            ["1|[1]", "2|[4]", "3|[2]", "4|NULL", "5|[13]"]
        },
        {
            "SELECT e.k, (SELECT list_transform(u.m, lambda e: e.x) FROM u WHERE u.k = e.k) FROM t e",
            ["1|[10, 10]", "2|[3, 3]", "3|NULL", "4|NULL", "5|[10, 10]"]
        },
        {
            "SELECT t.k, (SELECT list_transform([{'k': 100}], lambda u: u.y) FROM u WHERE u.k = t.k) FROM t",
            ["1|[1]", "2|[4]", "3|[2]", "4|NULL", "5|[13]"]
        },

        // A guard before an expression that would raise: AND and OR read their right operand only where the left does
        // not decide, and filters merged by the optimizer keep the inner (earlier) one first.
        {
            "SELECT k FROM t WHERE len(l) > 0 AND list_reduce(l, lambda a, b: a + b) > 0",
            ["1", "2", "5"]
        },
        {
            "SELECT k, r FROM (SELECT k, list_reduce(l, lambda a, b: a + b) AS r FROM t WHERE len(l) > 0) q WHERE r > 6",
            ["2|9"]
        },
        {
            "SELECT k FROM t WHERE len(l) = 0 OR list_reduce(l, lambda a, b: a + b) > 7",
            ["2", "4"]
        },
        {
            "SELECT k, r FROM (SELECT k, 10 % (k - 2) AS r FROM t WHERE k <> 2) q WHERE r >= 0",
            ["1|0", "3|0", "4|0", "5|1"]
        },
        {
            "SELECT k FROM t WHERE k <> 2 AND 10 % (k - 2) = 0",
            ["1", "3", "4"]
        },

        // Correlated subqueries around a lambda that reads the outer row.
        {
            "SELECT k, (SELECT count(*) FROM u WHERE list_contains(list_transform(u.m, lambda e: e + t.x), 13)) FROM t",
            ["1|1", "2|0", "3|0", "4|0", "5|1"]
        },
        {
            "SELECT k FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.k = t.k AND len(list_filter(u.m, lambda e: e > t.x)) > 0)",
            ["2", "5"]
        },
        {
            "SELECT k FROM t WHERE k IN (SELECT u.k FROM u WHERE list_reduce(u.m, lambda a, b: a + b, 0) > t.x)",
            ["2", "5"]
        },

        // ORDER BY a lambda with a LIMIT, DISTINCT, and a UNION.
        {
            "SELECT k FROM t ORDER BY list_reduce(l, lambda a, b: a + b, 0) DESC NULLS LAST, k LIMIT 2",
            ["2", "1"]
        },
        {
            "SELECT DISTINCT list_filter(l, lambda e: e > 1) FROM t",
            ["NULL", "[2, 3]", "[4, 5]", "[]"]
        },
        {
            "SELECT [e * 2 FOR e IN l] FROM t WHERE k = 1 UNION ALL SELECT list_transform(m, lambda e: e) FROM u WHERE k = 1",
            ["[2, 3]", "[2, 4, 6]"]
        },

        // One view's lambda read twice (shared), and the same lambda in two items.
        {
            "WITH w AS (SELECT k, list_transform(l, lambda e: e * x) AS r FROM t) SELECT a.k AS ak, b.k AS bk FROM w a JOIN w b ON a.r = b.r AND a.k < b.k",
            ["1|5"]
        },
        {
            "SELECT k, list_transform(l, lambda e: e + 1), list_transform(l, lambda e: e + 1)[1] FROM t WHERE k = 2",
            ["2|[5, 6]|5"]
        },

        // Recursion: a loop's lambda over the loop's own rows.
        {
            "WITH RECURSIVE r AS (SELECT 1 AS i, [1] AS v UNION ALL SELECT i + 1, list_transform(v, lambda e: e + i) || [i + 1] FROM r WHERE i < 4) SELECT i, v FROM r",
            ["1|[1]", "2|[2, 2]", "3|[4, 4, 3]", "4|[7, 7, 6, 4]"]
        },
        {
            "WITH MUTUALLY RECURSIVE r (i INT, v INT[]) AS (SELECT 1, [1] UNION SELECT i + 1, [e * 2 FOR e IN v IF e < 4] || [i] FROM r WHERE i < 4) SELECT i, v FROM r",
            ["1|[1]", "2|[2, 1]", "3|[4, 2, 2]", "4|[4, 4, 3]"]
        },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void AQueryWithLambdas_GivesDuckDbsRows(string sql, string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), Rows(sql));

    /// <summary>
    /// A guard keeps an error away on every path, the typed one included (a table of scalars, which it compiles):
    /// AND and OR read their right operand only where the left does not decide, and a filter merged below another
    /// keeps the inner one first. Without them 10 // y raises for y = 0; DuckDB's 10 / y is a DOUBLE division, Infinity
    /// there, so the cases with / check the rows only.
    /// </summary>
    [Theory]
    [InlineData("SELECT k FROM w WHERE y <> 0 AND 10 / y > 1", new[] { "1", "3" })]
    [InlineData("SELECT k FROM w WHERE y = 0 OR 10 / y > 1", new[] { "1", "2", "3" })]
    [InlineData("SELECT k FROM w WHERE y <> 0 AND 10 // y > 1", new[] { "1", "3" })]
    [InlineData("SELECT k FROM w WHERE y = 0 OR 10 // y > 1", new[] { "1", "2", "3" })]
    [InlineData("SELECT k, q FROM (SELECT k, 10 / y AS q FROM w WHERE y <> 0) s WHERE q > 1", new[] { "1|10", "3|5" })]
    public void AGuard_KeepsAnErrorAway_OnEveryPath(string sql, string[] expected)
    {
        string[] program = ["CREATE TABLE w (k INT NOT NULL, y INT)", "CREATE VIEW v AS " + sql];
        object?[][] rows = [[1, 1], [2, 0], [3, 2], [4, 20], [5, null]];
        var plan = SqlProgram.Resolve(program, new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb).Views.Single(v => v.ViewName == "v").Query;
        var input = new ZSetBuilder<StructuralRow, Z64>();
        foreach (var row in rows)
        {
            input.Add(new StructuralRow(row), new Z64(1));
        }

        var results = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["batch"] = Text(BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
                new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal) { ["w"] = input.Build() },
                new Dictionary<CteRef, ZSet<StructuralRow, Z64>>())), plan.Schema),
        };
        Assert.True(TypedPlanCompiler.TryCompile(plan, out var typed), "the typed path compiles a query over scalars");
        typed!.Table("w").Push(rows.Select(r => (r, 1L)));
        typed.Step();
        var typedRows = new ZSetBuilder<StructuralRow, Z64>();
        foreach (var (values, weight) in typed.Current)
        {
            typedRows.Add(new StructuralRow(values), new Z64(weight));
        }

        results["typed"] = Text(typedRows.Build(), plan.Schema);
        var queries = new Dictionary<string, CompiledQuery>(StringComparer.Ordinal)
        {
            ["structural"] = PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
            ["optimized"] = PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
        };
        foreach (var (name, q) in queries)
        {
            q.Table("w").Push(rows.Select(r => (r, 1L)));
            q.Step();
            results[name] = Text(q.Current, plan.Schema);
        }

        var compiled = SqlProgram.Compile(program, new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
        compiled.Table("w").Push(rows.Select(r => (r, 1L)));
        compiled.Step();
        results["program"] = Text(compiled.Outputs["v"].CurrentView, plan.Schema);
        foreach (var (name, actual) in results)
        {
            Assert.True(expected.SequenceEqual(actual), $"{name}: expected {Show(expected)}, got {Show(actual)}");
        }
    }

    // ---- loops over incremental steps: each engine's accumulated rows are the oracle's over the tables as they stand ----

    public static TheoryData<string> Loops => new()
    {
        "WITH MUTUALLY RECURSIVE r (k INT, v INT[]) AS (SELECT k, l FROM t WHERE l IS NOT NULL UNION " +
            "SELECT k, [e + k FOR e IN v IF e < 12] FROM r WHERE len(v) > 0) SELECT k, v FROM r",
        "WITH MUTUALLY RECURSIVE a (k INT, v INT[]) AS (SELECT k, l FROM t UNION SELECT k, list_transform(v, lambda e: e * 2) FROM b WHERE list_max(v) < 20), " +
            "b (k INT, v INT[]) AS (SELECT k, list_filter(v, lambda e, i: i > 1 OR e > x) FROM a JOIN (SELECT k AS j, x FROM t) q ON a.k = q.j) SELECT k, v FROM a",
        "WITH RECURSIVE r AS (SELECT k, l AS v, 0 AS d FROM t UNION SELECT r.k, list_transform(v, lambda e: e + d + u.y), d + 1 FROM r JOIN u ON r.k = u.k WHERE d < 3) SELECT k, v, d FROM r",
    };

    [Theory]
    [MemberData(nameof(Loops))]
    public void ALoopWithLambdas_OverInsertsAndDeletes_GivesTheOraclesRows(string sql)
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
            accumulated[Engine.Program] = program.Outputs["v"].CurrentView; // the view as it stands, not a change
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

    // ---- the walkers, one at a time: a lambda's columns are renumbered with the row's, its parameters never ----

    /// <summary><c>list_transform(l, lambda e: list_reduce(l, lambda a, b: a + b + e + x, k))</c>: the columns k (0),
    /// l (1) and x (4), l outside the lambdas and in one, k in one, x in two; and parameters at both depths.</summary>
    private static ResolvedExpression Nested() =>
        ((ProjectPlan)Plan("SELECT list_transform(l, lambda e: list_reduce(l, lambda a, b: a + b + e + x, k)) FROM t")).Projections[0].Expression;

    /// <summary><paramref name="expression"/> over a row of k = 1, l = [1, 2, 3], x = 10, its columns where
    /// <paramref name="at"/> puts them in a row of <paramref name="width"/>.</summary>
    private static string Evaluate(ResolvedExpression expression, int width, (int K, int L, int X) at)
    {
        var row = new object?[width];
        row[at.K] = 1;
        row[at.L] = L(1, 2, 3);
        row[at.X] = 10;
        return Cell(DbspNet.Sql.Expressions.ExpressionCompiler.CompileScalar(expression)(row));
    }

    [Fact]
    public void TheRewriter_ReadsTheColumnsOfALambdasBody()
    {
        var e = Nested();
        Assert.Equal("[40, 43, 46]", Evaluate(e, 6, (0, 1, 4)));
        Assert.Equal([0, 1, 4], ExpressionRewriter.CollectColumnIndices(e).Order());

        // A column read in a lambda's body is read for each element: counted as read twice.
        var counts = new Dictionary<int, int>();
        ExpressionRewriter.CountColumnReferences(e, counts);
        Assert.Equal(new Dictionary<int, int> { [0] = 2, [1] = 3, [4] = 2 }, counts);
    }

    [Fact]
    public void TheRewriter_RenumbersTheColumnsOfALambdasBody_NeverItsParameters()
    {
        var e = Nested();
        Assert.Equal("[40, 43, 46]", Evaluate(ExpressionRewriter.ShiftColumnIndices(e, 2), 8, (2, 3, 6)));
        Assert.Equal("[40, 43, 46]", Evaluate(ExpressionRewriter.RemapColumnIndices(e, [2, 0, -1, -1, 1, -1]), 3, (2, 0, 1)));

        // x replaced by 100 (each other column by itself), in both lambdas' bodies.
        var projection = Enumerable.Range(0, 6)
            .Select(i => new ProjectionItem(i == 4 ? new ResolvedLiteral(DbspNet.Sql.Parser.Ast.LiteralKind.Integer, 100, new SqlIntegerType(false)) : new ResolvedColumn(i, Plan("SELECT * FROM t").Schema[i].Type), "c"))
            .ToList();
        Assert.Equal("[310, 313, 316]", Evaluate(ExpressionRewriter.SubstituteViaProjection(e, projection), 6, (0, 1, 4)));
    }

    [Fact]
    public void TheDecorrelatorsWalkers_ReadTheOuterColumnsOfALambdasBody()
    {
        // x read from an enclosing query, then read back from the row as the decorrelator reads it.
        var correlated = ExpressionRewriter.Rewrite(Nested(), column: c => c.Index == 4 ? new ResolvedCorrelationRef(7, c.Type) : c, correlation: r => r);
        Assert.Equal([7], ExpressionRewriter.CollectCorrelationIndices(correlated));
        Assert.Equal([0, 1], ExpressionRewriter.CollectColumnIndices(correlated).Order());
        var back = ExpressionRewriter.Rewrite(correlated, column: c => c, correlation: r => new ResolvedColumn(4, r.Type));
        Assert.Equal("[40, 43, 46]", Evaluate(back, 6, (0, 1, 4)));
    }

    [Fact]
    public void TwoSpellingsOfOneAggregateOverALambda_AreOneAggregate()
    {
        var plan = Plan("SELECT sum(list_reduce(l, lambda a, b: a + b, 0)), sum(list_reduce(l, lambda a, b: a + b, 0)) + 1 FROM t");
        Assert.Single(Nodes<AggregatePlan>(plan).Single().Aggregates);
        Assert.Equal(2, Nodes<AggregatePlan>(Plan("SELECT sum(list_reduce(l, lambda a, b: a + b, 0)), sum(list_reduce(l, lambda a, b: a * b, 0)) FROM t")).Single().Aggregates.Count);
    }

    [Fact]
    public void ASubquerySpelledTwiceWithALambda_IsShared_UnlessItsLambdasDiffer()
    {
        const string side = "(SELECT k, list_transform(l, lambda e: e + x) AS r FROM t)";
        var shared = PlanOptimizer.Optimize(Plan($"SELECT a.k AS ak, b.k AS bk FROM {side} a JOIN {side} b ON a.r = b.r"));
        var apart = PlanOptimizer.Optimize(Plan($"SELECT a.k AS ak, b.k AS bk FROM {side} a JOIN {side.Replace("e + x", "e + k", StringComparison.Ordinal)} b ON a.r = b.r"));
        Assert.True(Nodes<LogicalPlan>(shared).Count < Nodes<LogicalPlan>(apart).Count);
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

    /// <summary>A program on two workers shards by keys a lambda computes, and gives the serial program's rows (its
    /// tables hold no list: a list is no partition key yet).</summary>
    [Fact]
    public void AProgramOnTwoWorkers_ShardsByLambdas_AsTheSerialOneComputesThem()
    {
        string[] program =
        [
            "CREATE TABLE w (k INT NOT NULL, y INT)",
            "CREATE VIEW g AS SELECT list_reduce(list_transform([1, 2, 3], lambda e: e * y), lambda a, b: a + b) AS r, COUNT(*) AS c " +
                "FROM w GROUP BY list_reduce(list_transform([1, 2, 3], lambda e: e * y), lambda a, b: a + b)",
            "CREATE VIEW j AS SELECT a.k AS ak, b.k AS bk FROM w a JOIN w b ON invoke(lambda p: p % 3, a.y) = b.k % 3 AND len([e FOR e IN [a.k, b.k] IF e > 4]) = 1",
            "CREATE VIEW d AS SELECT DISTINCT list_reduce([y, k], lambda a, b: a * 10 + b) AS v FROM w",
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
