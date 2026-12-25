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
/// HUGEINT (DuckDB's 128-bit integer, decided with the user on 2026-12-19; docs/design-hugeint.md), each value,
/// type and error as DuckDB 2.0.1 gives it unless DbspNet's rule is named: the type and its spellings, literals past
/// BIGINT under <see cref="SqlDialect.DuckDb"/>, the common types, arithmetic and its overflow, the casts with their
/// rounding and range checks, text, the functions, and SUM, AVG and the other aggregates in each dialect. Every value
/// is computed on five engines (the typed-first query, which falls back, the structural, spine and optimized ones,
/// and the batch oracle), which must agree. The incremental checks against DuckDB are in
/// <c>EndToEnd/HugeintDuckDbTests</c>.
/// </summary>
public class HugeintTests
{
    private const string Max = "170141183460469231731687303715884105727";
    private const string Min = "-170141183460469231731687303715884105728";

    private static readonly Int128 MaxValue = Int128.MaxValue;

    private const string Ddl = "CREATE TABLE t (k INT NOT NULL, i INT, b BIGINT, h HUGEINT, d DOUBLE, s VARCHAR)";

    private enum Engine
    {
        Typed,
        Structural,
        Spine,
        Optimized,
        Batch,
    }

    /// <summary>A row of <see cref="Ddl"/>'s table.</summary>
    private static object?[] Row(int k, int? i = null, long? b = null, Int128? h = null, double? d = null, string? s = null) =>
        [k, i, b, h, d, s];

    private static LogicalPlan Plan(string sql, SqlDialect dialect)
    {
        var resolved = SqlProgram.Resolve([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect);
        return resolved.Views.Single(v => v.ViewName == "v").Query;
    }

    /// <summary>The rows of <paramref name="sql"/> over <paramref name="rows"/> (one row k = 1 by default), each as its
    /// cells joined by <c>|</c>, after every engine gave the same; or the one exception every engine raised.</summary>
    private static string[] Rows(string sql, SqlDialect dialect = SqlDialect.DuckDb, params object?[][] rows)
    {
        var plan = Plan(sql, dialect);
        rows = rows.Length == 0 ? [Row(1)] : rows;
        var results = new Dictionary<Engine, (string[]? Rows, Exception? Error)>();
        foreach (var engine in Enum.GetValues<Engine>())
        {
            try
            {
                results[engine] = (Text(Run(plan, engine, rows), plan.Schema), null);
            }
            catch (Exception e) when (e is ArithmeticException or FormatException)
            {
                results[engine] = (null, e);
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

    private static string Show(string[]? rows) => rows is null ? "an error" : "[" + string.Join(", ", rows) + "]";

    private static ZSet<StructuralRow, Z64> Run(LogicalPlan plan, Engine engine, object?[][] rows)
    {
        var deltas = rows.Select(r => (r, 1L)).ToList();
        if (engine == Engine.Batch)
        {
            var input = new ZSetBuilder<StructuralRow, Z64>();
            foreach (var (row, w) in deltas)
            {
                input.Add(new StructuralRow(row), new Z64(w));
            }

            var ctx = new BatchEvalContext(
                new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal) { ["t"] = input.Build() },
                new Dictionary<CteRef, ZSet<StructuralRow, Z64>>());
            return BatchPlanEvaluator.Evaluate(plan, ctx);
        }

        var q = engine switch
        {
            Engine.Typed => PlanToCircuit.Compile(plan),
            Engine.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
            Engine.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
            _ => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
        };
        if (q.Inputs.ContainsKey("t"))
        {
            q.Table("t").Push(deltas);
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
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i]))) + "]",
        Int128 h => h.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static string DecimalText(Int128 mantissa, int scale)
    {
        var digits = Int128.Abs(mantissa).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        return (mantissa < 0 ? "-" : "") + (scale == 0 ? digits : digits[..^scale] + "." + digits[^scale..]);
    }

    private static string One(string expression, SqlDialect dialect = SqlDialect.DuckDb) =>
        Assert.Single(Rows($"SELECT {expression} FROM t", dialect));

    private static string TypeOf(string expression, SqlDialect dialect = SqlDialect.DuckDb) =>
        Plan($"SELECT {expression} AS x FROM t", dialect).Schema[0].Type.Name;

    private static Exception Fails(string expression, SqlDialect dialect = SqlDialect.DuckDb, params object?[][] rows) =>
        Record.Exception(() => Rows($"SELECT {expression} FROM t", dialect, rows))
        ?? throw new Xunit.Sdk.XunitException($"no error for {expression}");

    // ---- the type ----

    [Theory]
    [InlineData("CAST(k AS HUGEINT)")]
    [InlineData("CAST(k AS INT128)")]
    [InlineData("k::hugeint")]
    [InlineData("h")]
    public void TheType_IsSpelledAsDuckDbSpellsIt(string expression) => Assert.Equal("HUGEINT", TypeOf(expression));

    [Fact]
    public void ABindingHeader_DeclaresAHugeint()
    {
        var plan = Plan(
            "WITH MUTUALLY RECURSIVE r (n HUGEINT) AS (SELECT CAST(1 AS BIGINT) UNION SELECT n + 1 FROM r WHERE n < 3) SELECT n FROM r",
            SqlDialect.Default);
        Assert.Equal("HUGEINT", plan.Schema[0].Type.Name);
    }

    // ---- literals ----

    [Theory]
    [InlineData("9223372036854775807", "BIGINT")]
    [InlineData("9223372036854775808", "HUGEINT")]
    [InlineData(Max, "HUGEINT")]
    [InlineData("-9223372036854775808", "BIGINT")]
    [InlineData("-9223372036854775809", "HUGEINT")]
    [InlineData("-(9223372036854775808)", "BIGINT")]
    [InlineData("0 - 9223372036854775808", "HUGEINT")]
    [InlineData("99999999999999999999999999999999999999", "HUGEINT")]
    [InlineData("-(-9223372036854775808)", "HUGEINT")]
    [InlineData("- - 9223372036854775808", "HUGEINT")]
    [InlineData("-(-(9223372036854775808))", "HUGEINT")]
    [InlineData("-(-(-9223372036854775808))", "BIGINT")]
    [InlineData("-(-9223372036854775809)", "HUGEINT")]
    [InlineData("-(+9223372036854775808)", "HUGEINT")]
    [InlineData("+(-9223372036854775808)", "BIGINT")]
    [InlineData("-(-2147483648)", "BIGINT")]
    [InlineData("-(-5)", "INTEGER")]
    public void DuckDbDialect_TypesALiteralPastBigintAsAHugeint(string literal, string type) =>
        Assert.Equal(type, TypeOf(literal));

    /// <summary>Minus signs before a literal fold into it, as in DuckDB, so a value whose negation leaves BIGINT is
    /// a HUGEINT, not a BIGINT overflow; also where a GROUP BY's keys are read.</summary>
    [Fact]
    public void NegatedLiterals_FoldAsInDuckDb()
    {
        Assert.Equal(["9223372036854775808|9223372036854775809|-9223372036854775808|-9223372036854775808"],
            Rows("SELECT -(-9223372036854775808), - - 9223372036854775809, -(-(-9223372036854775808)), -(+9223372036854775808) FROM t"));
        Assert.Equal(["1|9223372036854775808"], Rows("SELECT k, -(-9223372036854775808) FROM t GROUP BY k"));
        Assert.Equal("HUGEINT", Plan("SELECT k, -(-9223372036854775808) AS x FROM t GROUP BY k", SqlDialect.DuckDb).Schema[1].Type.Name);
        Assert.Equal(["9223372036854775808"], Rows("SELECT -(-9223372036854775808) FROM t", SqlDialect.Default));
        Assert.Equal("DECIMAL(38,0)", TypeOf("-(-9223372036854775808)", SqlDialect.Default));
    }

    [Theory]
    [InlineData("9223372036854775808", "9223372036854775808")]
    [InlineData(Max, Max)]
    [InlineData("-9223372036854775808", "-9223372036854775808")]
    [InlineData("-" + Max, "-" + Max)]
    [InlineData("0 - 9223372036854775808", "-9223372036854775808")]
    public void DuckDbDialect_ReadsALiteralPastBigint(string literal, string value) => Assert.Equal(value, One(literal));

    [Theory]
    [InlineData(SqlDialect.Default)]
    [InlineData(SqlDialect.Feldera)]
    public void OtherDialects_KeepALiteralPastBigintADecimal(SqlDialect dialect)
    {
        Assert.Equal("DECIMAL(38,0)", TypeOf("9223372036854775808", dialect));
        Assert.Equal("DECIMAL(38,0)", TypeOf("-9223372036854775808", dialect));
        Assert.Contains("does not fit DECIMAL(38, 0)", Record.Exception(() => TypeOf(Max, dialect))!.Message);
    }

    [Fact]
    public void ALiteralPastTheHugeintRange_IsAnError() =>
        Assert.Contains("past the HUGEINT range", Record.Exception(() => TypeOf("170141183460469231731687303715884105728"))!.Message);

    // ---- common types ----

    [Theory]
    [InlineData("CAST(1 AS HUGEINT) + 1", "HUGEINT")]
    [InlineData("CAST(1 AS HUGEINT) * CAST(2 AS BIGINT)", "HUGEINT")]
    [InlineData("-CAST(1 AS HUGEINT)", "HUGEINT")]
    [InlineData("CAST(1 AS HUGEINT) % 2", "HUGEINT")]
    [InlineData("CAST(7 AS HUGEINT) // 2", "HUGEINT")]
    [InlineData("CAST(7 AS HUGEINT) // CAST(2 AS BIGINT)", "HUGEINT")]
    [InlineData("CAST(7 AS HUGEINT) / 2", "DOUBLE PRECISION")]
    [InlineData("CAST(7 AS HUGEINT) / CAST(2 AS REAL)", "REAL")]
    [InlineData("CAST(1 AS HUGEINT) + CAST(1 AS DECIMAL(10,2))", "DECIMAL(38,2)")]
    [InlineData("CAST(1 AS HUGEINT) * 2.5", "DECIMAL(38,1)")]
    [InlineData("CAST(1 AS HUGEINT) + CAST(1.5 AS REAL)", "REAL")]
    [InlineData("CAST(1 AS HUGEINT) + CAST(1.5 AS DOUBLE)", "DOUBLE PRECISION")]
    [InlineData("coalesce(CAST(1 AS HUGEINT), 2.5)", "DECIMAL(38,1)")]
    [InlineData("CASE WHEN k = 1 THEN CAST(1 AS HUGEINT) ELSE CAST(2 AS INT) END", "HUGEINT")]
    [InlineData("greatest(CAST(1 AS HUGEINT), CAST(2 AS BIGINT))", "HUGEINT")]
    [InlineData("greatest(CAST(1 AS HUGEINT), CAST(2.5 AS DOUBLE))", "DOUBLE PRECISION")]
    [InlineData("list_value(CAST(1 AS HUGEINT), CAST(2 AS BIGINT))", "HUGEINT[]")]
    [InlineData("abs(h)", "HUGEINT")]
    [InlineData("sign(h)", "INTEGER")]
    [InlineData("h - CAST(1 AS DECIMAL(38,5))", "DECIMAL(38,5)")]
    [InlineData("h * CAST(7 AS DECIMAL(10,0))", "DECIMAL(38,0)")]
    [InlineData("h / 2.5", "DOUBLE PRECISION")]
    [InlineData("CAST(7 AS DECIMAL(10,0)) / h", "DOUBLE PRECISION")]
    [InlineData("h % 2.5", "DOUBLE PRECISION")]
    [InlineData("h % CAST(7 AS DECIMAL(10,2))", "DOUBLE PRECISION")]
    [InlineData("h % CAST(7 AS DECIMAL(38,5))", "DOUBLE PRECISION")]
    [InlineData("h % CAST(7 AS DECIMAL(10,0))", "DECIMAL(38,0)")]
    [InlineData("CAST(7 AS DECIMAL(5,0)) % h", "DECIMAL(38,0)")]
    [InlineData("b % 2.5", "DECIMAL(20,1)")]
    public void CommonTypes_AreDuckDbs(string expression, string type) => Assert.Equal(type, TypeOf(expression));

    /// <summary>A quotient of a HUGEINT and a DECIMAL is a DOUBLE, as is a remainder when the decimal has a fraction
    /// (DuckDB's would need 38 + s digits); with a scale-0 decimal the remainder is exact in every HUGEINT, 39 digits
    /// included, as DuckDB's is.</summary>
    [Theory]
    [InlineData("CAST(7 AS HUGEINT) % 2.5", "2")]
    [InlineData("CAST(7 AS HUGEINT) / 2.5", "2.8")]
    [InlineData("CAST(-99999999999999999999 AS HUGEINT) % 2.5", "-0")]
    [InlineData("CAST(99999999999999999999999999999999999999 AS HUGEINT) % 2.5", "0.5")]
    [InlineData($"(-CAST('{Max}' AS HUGEINT) - 1) % 2.5", "-0.5")]
    [InlineData("CAST(1000000000000000000000000000001 AS HUGEINT) % CAST(7 AS DECIMAL(10,2))", "5")]
    [InlineData($"CAST('{Max}' AS HUGEINT) / CAST(7 AS DECIMAL(10,2))", "2.4305883351495603E+37")]
    [InlineData($"CAST('{Max}' AS HUGEINT) % CAST(7 AS DECIMAL(10,0))", "1")]
    [InlineData($"(-CAST('{Max}' AS HUGEINT) - 1) % CAST(7 AS DECIMAL(10,0))", "-2")]
    [InlineData("CAST(-7 AS HUGEINT) % CAST(2 AS DECIMAL(10,0))", "-1")]
    [InlineData($"(-CAST('{Max}' AS HUGEINT) - 1) % CAST(-1 AS DECIMAL(10,0))", "0")]
    [InlineData("2.5 % CAST(7 AS HUGEINT)", "2.5")]
    [InlineData("CAST(7 AS DECIMAL(5,0)) % CAST(3 AS HUGEINT)", "1")]
    [InlineData($"CAST('{Max}' AS HUGEINT) * CAST(0 AS DECIMAL(10,2))", "0.00")]
    public void AHugeintWithADecimal_DividesAsDuckDb(string expression, string value) => Assert.Equal(value, One(expression));

    /// <summary>In the other dialects too, where <c>/</c> and <c>%</c> are not DuckDB's division (<c>SqlDialect</c>'s
    /// remarks), a HUGEINT with a DECIMAL divides as DuckDB does.</summary>
    [Theory]
    [InlineData(SqlDialect.Default)]
    [InlineData(SqlDialect.Feldera)]
    public void AHugeintWithADecimal_DividesAsDuckDb_InEveryDialect(SqlDialect dialect)
    {
        Assert.Equal("DOUBLE PRECISION", TypeOf("h / 2.5", dialect));
        Assert.Equal("DOUBLE PRECISION", TypeOf("h % 2.5", dialect));
        Assert.Equal("DECIMAL(38,0)", TypeOf("h % CAST(7 AS DECIMAL(10,0))", dialect));
        Assert.Equal("2.8", One("CAST(7 AS HUGEINT) / 2.5", dialect));
        Assert.Equal("2", One("CAST(7 AS HUGEINT) % 2.5", dialect));
    }

    [Fact]
    public void AUnionColumn_UnifiesToAHugeint()
    {
        Assert.Equal("HUGEINT", Plan("SELECT h FROM t UNION ALL SELECT b FROM t", SqlDialect.DuckDb).Schema[0].Type.Name);
        Assert.Equal("DECIMAL(38,1)", Plan("SELECT h FROM t UNION ALL SELECT 2.5 FROM t", SqlDialect.DuckDb).Schema[0].Type.Name);
    }

    [Fact]
    public void Comparisons_AreInTheCommonType() =>
        Assert.Equal(["true|true|false|true|true"],
            Rows($"SELECT CAST(1 AS HUGEINT) IN (1, 2.5), CAST({Max} AS HUGEINT) > 9223372036854775807, " +
                 $"CAST(-1 AS HUGEINT) > CAST(1 AS BIGINT), CAST(3 AS HUGEINT) = 3.0, CAST(2 AS HUGEINT) < CAST(2.5 AS DOUBLE) FROM t"));

    // ---- arithmetic ----

    [Theory]
    [InlineData($"CAST({Max} AS HUGEINT) - 1", "170141183460469231731687303715884105726")]
    [InlineData("CAST(9223372036854775807 AS HUGEINT) * CAST(9223372036854775807 AS HUGEINT)", "85070591730234615847396907784232501249")]
    [InlineData("CAST(9223372036854775807 AS BIGINT) + CAST(1 AS HUGEINT)", "9223372036854775808")]
    [InlineData("CAST(7 AS HUGEINT) // 2", "3")]
    [InlineData("CAST(-7 AS HUGEINT) // 2", "-3")]
    [InlineData("CAST(7 AS HUGEINT) / 2", "3.5")]
    [InlineData($"CAST({Max} AS HUGEINT) / 2", "8.507059173023462E+37")]
    [InlineData("CAST(-7 AS HUGEINT) % 2", "-1")]
    [InlineData("CAST(7 AS HUGEINT) % -2", "1")]
    [InlineData("-CAST(5 AS HUGEINT)", "-5")]
    [InlineData("CAST(1 AS HUGEINT) + CAST(1 AS DECIMAL(10,2))", "2.00")]
    [InlineData("CAST(3 AS HUGEINT) * 2.5", "7.5")]
    [InlineData("CAST(3 AS HUGEINT) + CAST(0.5 AS DOUBLE)", "3.5")]
    public void Arithmetic_IsExact(string expression, string value) => Assert.Equal(value, One(expression));

    [Theory]
    [InlineData($"CAST({Max} AS HUGEINT) + 1", $"Overflow in addition of INT128 ({Max} + 1)!")]
    [InlineData($"(-CAST({Max} AS HUGEINT) - 1) - 1", $"Overflow in subtraction of INT128 ({Min} - 1)!")]
    [InlineData("CAST(9223372036854775807 AS HUGEINT) * CAST(9223372036854775807 AS HUGEINT) * 4",
        "Overflow in multiplication of INT128 (85070591730234615847396907784232501249 * 4)!")]
    [InlineData($"-(-CAST({Max} AS HUGEINT) - 1)", "Overflow in negation of numeric value!")]
    [InlineData($"abs(-CAST({Max} AS HUGEINT) - 1)", $"Overflow on abs({Min})")]
    [InlineData($"(-CAST({Max} AS HUGEINT) - 1) // -1", $"Overflow in division of {Min} / -1")]
    public void Overflow_RaisesDuckDbsError(string expression, string message)
    {
        var e = Fails(expression);
        Assert.IsType<OverflowException>(e);
        Assert.Equal(message, e.Message);
    }

    [Theory]
    [InlineData("CAST(7 AS HUGEINT) // 0", "(7 // 0)")]
    [InlineData("h % 0", "(h % 0)")]
    public void DivisionByZero_RaisesDuckDbsError(string expression, string text)
    {
        var e = Fails(expression, rows: [Row(1, h: 7)]);
        Assert.IsType<DivideByZeroException>(e);
        Assert.Equal($"Division by zero in expression {text}.", e.Message);
    }

    /// <summary>Under the other dialects a zero divisor raises .NET's error and MIN % -1 raises, as BIGINT's do.</summary>
    [Fact]
    public void OtherDialects_DivideAsBigint()
    {
        Assert.Equal("3", One("CAST(7 AS HUGEINT) / 2", SqlDialect.Default));
        Assert.IsType<DivideByZeroException>(Fails("CAST(7 AS HUGEINT) / 0", SqlDialect.Default));
        Assert.IsType<OverflowException>(Fails($"(-CAST('{Max}' AS HUGEINT) - 1) % -1", SqlDialect.Default));
        Assert.Equal($"Overflow in division of {Min} / -1", Fails($"(-CAST('{Max}' AS HUGEINT) - 1) / -1", SqlDialect.Default).Message);
    }

    [Fact]
    public void TheRemainderOfMinByMinusOne_IsZero() =>
        Assert.Equal(["0|0"], Rows($"SELECT (-CAST({Max} AS HUGEINT) - 1) % -1, (-CAST({Max} AS HUGEINT) - 1) % CAST(-1 AS BIGINT) FROM t"));

    [Fact]
    public void DivNull_IsNullOnAZeroDivisorOrAnOverflow() =>
        Assert.Equal(["NULL|NULL|3"], Rows($"SELECT DIV_NULL(CAST(7 AS HUGEINT), 0), DIV_NULL(-CAST({Max} AS HUGEINT) - 1, -1), DIV_NULL(CAST(7 AS HUGEINT), 2) FROM t"));

    [Fact]
    public void ADecimalResult_PastItsPrecision_Raises() =>
        Assert.IsType<OverflowException>(Fails($"CAST({Max} AS HUGEINT) * 2.5"));

    // ---- casts ----

    [Theory]
    [InlineData("CAST(CAST(2.5 AS DOUBLE) AS HUGEINT)", "2")]
    [InlineData("CAST(CAST(3.5 AS DOUBLE) AS HUGEINT)", "4")]
    [InlineData("CAST(CAST(-2.5 AS DOUBLE) AS HUGEINT)", "-2")]
    [InlineData("CAST(CAST(2.5 AS REAL) AS HUGEINT)", "2")]
    [InlineData("CAST(1e30 AS HUGEINT)", "1000000000000000019884624838656")]
    [InlineData("CAST(1.7014118346046921e38 AS HUGEINT)", "170141183460469212842221372237303250944")]
    [InlineData("CAST(-1.7014118346046923e38 AS HUGEINT)", Min)]
    [InlineData("CAST(2.5 AS HUGEINT)", "3")]
    [InlineData("CAST(-2.5 AS HUGEINT)", "-3")]
    [InlineData("CAST(CAST(2.5 AS DECIMAL(10,1)) AS HUGEINT)", "3")]
    [InlineData($"CAST(CAST({Max} AS HUGEINT) AS DOUBLE)", "1.7014118346046923E+38")]
    [InlineData("CAST(CAST(123 AS HUGEINT) AS DECIMAL(5,2))", "123.00")]
    [InlineData($"CAST(CAST({Max} AS HUGEINT) AS VARCHAR)", Max)]
    [InlineData("CAST(CAST(-5 AS HUGEINT) AS VARCHAR)", "-5")]
    [InlineData("CAST(CAST(5 AS HUGEINT) AS REAL)", "5")]
    [InlineData("CAST(CAST('1152921573326323713' AS HUGEINT) AS REAL)", "1.1529216E+18")]
    [InlineData("CAST(CAST('-1152921573326323713' AS HUGEINT) AS REAL)", "-1.1529216E+18")]
    [InlineData("CAST(CAST('18446744073709553665' AS HUGEINT) AS DOUBLE)", "1.8446744073709556E+19")]
    [InlineData("CAST(CAST('18446744073709553664' AS HUGEINT) AS DOUBLE)", "1.8446744073709552E+19")]
    [InlineData("CAST(CAST('18446744073709557760' AS HUGEINT) AS DOUBLE)", "1.844674407370956E+19")]
    [InlineData($"CAST(-CAST('{Max}' AS HUGEINT) - 1 AS REAL)", "-1.7014118E+38")]
    [InlineData("CAST(CAST(9223372036854775807 AS HUGEINT) AS BIGINT)", "9223372036854775807")]
    [InlineData("CAST(CAST(-2147483648 AS HUGEINT) AS INT)", "-2147483648")]
    [InlineData("CAST(true AS HUGEINT)", "1")]
    [InlineData("CAST(CAST(0 AS HUGEINT) AS BOOLEAN)", "false")]
    [InlineData("CAST(CAST(5 AS HUGEINT) AS BOOLEAN)", "true")]
    [InlineData("CAST(CAST(100 AS HUGEINT) AS SMALLINT)", "100")]
    public void Casts_RoundAndConvertAsDuckDb(string expression, string value) => Assert.Equal(value, One(expression));

    [Theory]
    [InlineData("CAST(9223372036854775808 AS BIGINT)", "Type INT128 with value 9223372036854775808 can't be cast because the value is out of range for the destination type INT64")]
    [InlineData("CAST(CAST(2147483648 AS HUGEINT) AS INT)", "Type INT128 with value 2147483648 can't be cast because the value is out of range for the destination type INT32")]
    [InlineData("CAST(1e40 AS HUGEINT)", "Type DOUBLE with value 1E+40 can't be cast because the value is out of range for the destination type INT128")]
    [InlineData("CAST(1.7014118346046923e38 AS HUGEINT)", "Type DOUBLE with value 1.7014118346046923E+38 can't be cast because the value is out of range for the destination type INT128")]
    [InlineData("CAST(CAST(0 AS DOUBLE) / 0 AS HUGEINT)", "Type DOUBLE with value NaN can't be cast because the value is out of range for the destination type INT128")]
    public void Casts_OutOfRange_Raise(string expression, string message)
    {
        var e = Fails(expression);
        Assert.IsType<OverflowException>(e);
        Assert.Equal(message, e.Message);
    }

    /// <summary>In arithmetic with a DECIMAL a HUGEINT has 38 digits, in the dialects that take SQL Server's widths too
    /// (DuckDB's own type is the same <c>DECIMAL(38,2)</c>).</summary>
    [Theory]
    [InlineData(SqlDialect.DuckDb)]
    [InlineData(SqlDialect.Default)]
    public void WithADecimal_ItHas38Digits(SqlDialect dialect) =>
        Assert.Equal("DECIMAL(38,2)", TypeOf("CAST(1 AS HUGEINT) + CAST(1 AS DECIMAL(4,2))", dialect));

    [Theory]
    [InlineData("CAST(CAST(1234 AS HUGEINT) AS DECIMAL(5,2))")]
    [InlineData("CAST(CAST(40000 AS HUGEINT) AS SMALLINT)")]
    public void Casts_PastTheTarget_Raise(string expression) => Assert.IsType<OverflowException>(Fails(expression));

    [Fact]
    public void TryCast_IsNullWhereTheCastRaises() =>
        Assert.Equal(["NULL|NULL|NULL|NULL|5"],
            Rows("SELECT TRY_CAST(9223372036854775808 AS BIGINT), TRY_CAST(1e40 AS HUGEINT), TRY_CAST('x' AS HUGEINT), " +
                 "TRY_CAST('170141183460469231731687303715884105728' AS HUGEINT), TRY_CAST('5' AS HUGEINT) FROM t"));

    // ---- text ----

    [Theory]
    [InlineData("'12.5'", "13")]
    [InlineData("'-2.5'", "-3")]
    [InlineData("'1e3'", "1000")]
    [InlineData("'1.5e1'", "15")]
    [InlineData("'25e-1'", "3")]
    [InlineData("' 42 '", "42")]
    [InlineData("'+5'", "5")]
    [InlineData("'1.'", "1")]
    [InlineData("'.5'", "1")]
    [InlineData("'1.7e38'", "170000000000000000000000000000000000000")]
    [InlineData("'99999999999999999999.5'", "100000000000000000000")]
    [InlineData("'" + Max + ".4'", Max)]
    [InlineData("'" + Min + "'", Min)]
    public void Text_IsReadAsDuckDbReadsAnInteger(string text, string value) =>
        Assert.Equal(value, One($"CAST({text} AS HUGEINT)"));

    [Theory]
    [InlineData("'" + Max + ".5'", typeof(OverflowException))]
    [InlineData("'1.8e38'", typeof(OverflowException))]
    [InlineData("'170141183460469231731687303715884105728'", typeof(OverflowException))]
    [InlineData("'abc'", typeof(FormatException))]
    [InlineData("''", typeof(FormatException))]
    [InlineData("'1e'", typeof(FormatException))]
    public void Text_NotAHugeint_IsAnError(string text, Type error) =>
        Assert.IsType(error, Fails($"CAST({text} AS HUGEINT)"));

    [Fact]
    public void FelderaDialect_ReadsOnlyDigits()
    {
        Assert.Equal(Max, One($"CAST(' {Max} ' AS HUGEINT)", SqlDialect.Feldera));
        Assert.IsType<FormatException>(Fails("CAST('12.5' AS HUGEINT)", SqlDialect.Feldera));
        Assert.IsType<OverflowException>(Fails("CAST('170141183460469231731687303715884105728' AS HUGEINT)", SqlDialect.Feldera));
    }

    [Theory]
    [InlineData(SqlDialect.DuckDb)]
    [InlineData(SqlDialect.Default)]
    [InlineData(SqlDialect.Feldera)]
    public void Text_IsTheDigits_InEveryDialect(SqlDialect dialect) =>
        Assert.Equal([$"{Min}|12a"],
            Rows($"SELECT CAST(-CAST('{Max}' AS HUGEINT) - 1 AS VARCHAR), CAST(CAST(12 AS HUGEINT) AS VARCHAR) || 'a' FROM t", dialect));

    // ---- functions ----

    [Fact]
    public void Functions_TakeAHugeint() =>
        Assert.Equal([$"{Max}|-1|5|5|5|{Max}|3|8|4"],
            Rows($"SELECT abs(-CAST({Max} AS HUGEINT)), sign(CAST(-5 AS HUGEINT)), floor(CAST(5 AS HUGEINT)), ceil(CAST(5 AS HUGEINT)), " +
                 $"round(CAST(5 AS HUGEINT)), greatest(CAST({Max} AS HUGEINT), 1), nullif(CAST(3 AS HUGEINT), 4), " +
                 "power(CAST(2 AS HUGEINT), 3), sqrt(CAST(16 AS HUGEINT)) FROM t"));

    [Fact]
    public void Printf_FormatsAHugeintAsAnInteger() =>
        Assert.Equal([$"{Max}|ff|[    1]|1,234,567|-1|ffffffffffffffffffffffffffffffff"],
            Rows($"SELECT printf('%d', CAST({Max} AS HUGEINT)), printf('%x', CAST(255 AS HUGEINT)), printf('[%5d]', CAST(1 AS HUGEINT)), " +
                 "printf('%,d', CAST(1234567 AS HUGEINT)), printf('%d', CAST(-1 AS HUGEINT)), printf('%x', CAST(-1 AS HUGEINT)) FROM t"));

    /// <summary>An unsigned type writes a negative HUGEINT's 128-bit two's complement, as fmt does in DuckDB; the
    /// lengths narrow it as they narrow a BIGINT.</summary>
    [Theory]
    [InlineData("printf('%o', CAST(-1 AS HUGEINT))", "3777777777777777777777777777777777777777777")]
    [InlineData("printf('%b', CAST(-2 AS HUGEINT))", "11111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111111110")]
    [InlineData("printf('%u', CAST(-1 AS HUGEINT))", "340282366920938463463374607431768211455")]
    [InlineData("printf('%x', CAST(-1 AS BIGINT))", "ffffffffffffffff")]
    [InlineData("printf('%hd|%hhx', CAST(70000 AS HUGEINT), CAST(-1 AS HUGEINT))", "4464|ff")]
    [InlineData("printf('%c|%#x|%+d', CAST(65 AS HUGEINT), CAST(255 AS HUGEINT), CAST(5 AS HUGEINT))", "A|0xff|+5")]
    [InlineData("printf('%*d|', CAST(5 AS HUGEINT), 1)", "    1|")]
    [InlineData("printf('%d', -CAST('" + Max + "' AS HUGEINT) - 1)", Min)]
    public void Printf_FormatsAHugeintAs128Bits(string expression, string text) => Assert.Equal(text, One(expression, SqlDialect.Default));

    /// <summary>Length modifiers as fmt's printf applies them in DuckDB 2.0.1: <c>ll j z t</c> (and <c>l</c>, read as
    /// a 64-bit long, as on Linux) narrow a signed type to 64 bits and leave an unsigned one 128; <c>L</c> converts
    /// nothing, so an unsigned type writes a negative value with its sign, a BIGINT's too.</summary>
    [Theory]
    [InlineData("printf('%lld|%lli|%jd|%zd|%td', CAST('18446744073709551616' AS HUGEINT), CAST('18446744073709551616' AS HUGEINT), CAST('18446744073709551616' AS HUGEINT), CAST('18446744073709551616' AS HUGEINT), CAST('18446744073709551616' AS HUGEINT))", "0|0|0|0|0")]
    [InlineData("printf('%lld|%ld', CAST('" + Max + "' AS HUGEINT), CAST('" + Max + "' AS HUGEINT))", "-1|-1")]
    [InlineData("printf('%llu|%ju', CAST('" + Max + "' AS HUGEINT), CAST(-1 AS HUGEINT))", Max + "|340282366920938463463374607431768211455")]
    [InlineData("printf('%llx|%zx|%tx', CAST(-1 AS HUGEINT), CAST('18446744073709551616' AS HUGEINT), CAST(-1 AS BIGINT))", "ffffffffffffffffffffffffffffffff|10000000000000000|ffffffffffffffff")]
    [InlineData("printf('%llo', CAST('18446744073709551616' AS HUGEINT))", "2000000000000000000000")]
    [InlineData("printf('%lld', CAST(4294967296 AS BIGINT))", "4294967296")]
    [InlineData("printf('%Ld|%Lu|%Lx|%Lo', CAST('18446744073709551616' AS HUGEINT), CAST(-1 AS HUGEINT), CAST(-1 AS HUGEINT), CAST(-1 AS HUGEINT))", "18446744073709551616|-1|-1|-1")]
    [InlineData("printf('%Lb|%LX|%Lc|%#Lx|%+Lu', CAST(-2 AS HUGEINT), CAST(-255 AS HUGEINT), CAST(65 AS HUGEINT), CAST(-255 AS HUGEINT), CAST(5 AS HUGEINT))", "-10|-FF|A|-0xff|+5")]
    [InlineData("printf('%Lx|%Lu|%05Lx', CAST(-1 AS BIGINT), CAST(-1 AS BIGINT), CAST(-15 AS BIGINT))", "-1|-1|-000f")]
    [InlineData("printf('%llc|%llX|%+llu', CAST(65 AS HUGEINT), CAST(-1 AS HUGEINT), CAST(5 AS HUGEINT))", "A|FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF|+5")]
    public void Printf_LengthModifiers_ConvertAsDuckDbs(string expression, string text) => Assert.Equal(text, One(expression, SqlDialect.Default));

    [Fact]
    public void Printf_OfAHugeintAsText_IsDuckDbsError() =>
        Assert.Contains("Invalid type specifier \"s\" for formatting a value of type int", Fails("printf('%s', CAST(12 AS HUGEINT))").Message);

    // ---- aggregates ----

    [Theory]
    [InlineData(SqlDialect.DuckDb, "HUGEINT", "HUGEINT", "HUGEINT")]
    [InlineData(SqlDialect.Default, "BIGINT", "BIGINT", "HUGEINT")]
    [InlineData(SqlDialect.Feldera, "BIGINT", "BIGINT", "HUGEINT")]
    public void Sum_IsAHugeintAsTheDialectSays(SqlDialect dialect, string ofInt, string ofBigint, string ofHugeint)
    {
        var schema = Plan("SELECT SUM(i), SUM(b), SUM(h), AVG(h), MIN(h), MAX(h), STDDEV_POP(h) FROM t GROUP BY k", dialect).Schema;
        Assert.Equal(
            [ofInt, ofBigint, ofHugeint, "DOUBLE PRECISION", "HUGEINT", "HUGEINT", "DOUBLE PRECISION"],
            schema.Columns.Select(c => c.Type.Name));
        Assert.Equal(
            [ofInt, ofBigint, ofHugeint],
            Plan("SELECT SUM(i) OVER (PARTITION BY k), SUM(b) OVER (PARTITION BY k), SUM(h) OVER (PARTITION BY k) FROM t", dialect)
                .Schema.Columns.Select(c => c.Type.Name));
    }

    [Fact]
    public void Sum_OfBigints_PastBigint_IsAHugeint() =>
        Assert.Equal(["18446744073709551614|4294967294|1"],
            Rows("SELECT SUM(b), SUM(i), COUNT(DISTINCT b) FROM t",
                SqlDialect.DuckDb,
                Row(1, i: int.MaxValue, b: long.MaxValue), Row(2, i: int.MaxValue, b: long.MaxValue)));

    [Fact]
    public void Sum_OfBigints_PastBigint_IsAnOverflow_InTheDefaultDialect() =>
        Assert.IsType<OverflowException>(Record.Exception(() =>
            Rows("SELECT SUM(b) FROM t", SqlDialect.Default, Row(1, b: long.MaxValue), Row(2, b: long.MaxValue))));

    [Fact]
    public void Sum_OfHugeints_NearTheRange_DependsOnlyOnTheTotal()
    {
        // MAX, 1 and -5 sum to MAX - 4, whatever the order: DuckDB's running sum raises at MAX + 1.
        Assert.Equal(["170141183460469231731687303715884105723"],
            Rows("SELECT SUM(h) FROM t", SqlDialect.DuckDb, Row(1, h: MaxValue), Row(2, h: 1), Row(3, h: -5)));
        var e = Record.Exception(() => Rows("SELECT SUM(h) FROM t", SqlDialect.DuckDb, Row(1, h: MaxValue), Row(2, h: 1)));
        Assert.IsType<OverflowException>(e);
        Assert.StartsWith("Overflow in HUGEINT addition", e!.Message);
    }

    /// <summary>A row of MAX at weight 3 and one of -MAX at weight 2 sum to MAX: each row's part alone (3·MAX, -2·MAX)
    /// is past the range, in whichever order they are folded, so only an exact accumulator gives it.</summary>
    [Fact]
    public void Sum_OfWeightedRows_IsExact() =>
        Assert.Equal([$"{Max}|{Max}|3.402823669209385E+37"],
            Rows("SELECT SUM(h), SUM(h) FILTER (WHERE k > 0), AVG(h) FROM t", SqlDialect.DuckDb,
                Row(1, h: MaxValue), Row(1, h: MaxValue), Row(1, h: MaxValue), Row(2, h: -MaxValue), Row(2, h: -MaxValue)));

    [Fact]
    public void Avg_OfHugeints_IsADouble_OfTheExactSum()
    {
        Assert.Equal(["2|1|2"], Rows("SELECT AVG(h), STDDEV_POP(h), VAR_SAMP(h) FROM t", SqlDialect.Default, Row(1, h: 1), Row(2, h: 3)));
        Assert.Equal(["1.5"], Rows("SELECT AVG(h) FROM t", SqlDialect.Feldera, Row(1, h: 1), Row(2, h: 2)));
        Assert.Equal(["5.671372782015641E+37"], Rows("SELECT AVG(h) FROM t", SqlDialect.DuckDb, Row(1, h: MaxValue), Row(2, h: 1), Row(3, h: -1)));
        Assert.StartsWith("Overflow in HUGEINT addition",
            Record.Exception(() => Rows("SELECT AVG(h) FROM t", SqlDialect.DuckDb, Row(1, h: MaxValue), Row(2, h: MaxValue)))!.Message);
    }

    [Fact]
    public void OtherAggregates_TakeHugeints() =>
        Assert.Equal($"{Min}|{Max}|3|3|{Min}|{Max}|3|[{Min}, 7, {Max}, NULL]|[{Max}, 7, {Min}, NULL]|{Min}",
            Assert.Single(Rows("SELECT MIN(h), MAX(h), COUNT(DISTINCT h), COUNT(h), ARG_MIN(h, k), ARG_MAX(h, h), APPROX_COUNT_DISTINCT(h), LIST(h ORDER BY h), " +
                "ARRAY_AGG(h ORDER BY h DESC NULLS LAST), ANY_VALUE(h) FROM t",
                SqlDialect.DuckDb, Row(1, h: Int128.MinValue), Row(2, h: MaxValue), Row(3, h: 7), Row(4))));

    [Fact]
    public void AWindowSum_IsAHugeint() =>
        Assert.Equal(["1|9223372036854775807|9223372036854775807", "2|9223372036854775807|18446744073709551614"],
            Rows("SELECT k, b, SUM(b) OVER (ORDER BY k) FROM t", SqlDialect.DuckDb, Row(1, b: long.MaxValue), Row(2, b: long.MaxValue)));

    /// <summary>An ordered window aggregate keyed by a HUGEINT (a SUM of integers under the DuckDB dialect), running and
    /// bounded, as DuckDB gives it; the frame's arithmetic is in BIGINT, so a key past BIGINT is a data error.</summary>
    [Fact]
    public void AWindow_OrderedByAHugeint_IsDuckDbs()
    {
        object?[][] rows = [Row(0, i: 0), Row(1, i: 1), Row(2, i: 2), Row(3, i: 3), Row(3, i: 0)];
        Assert.Equal(["0|0|0|0", "1|1|1|1", "2|2|3|3", "3|3|6|5"],
            Rows("SELECT k, s, SUM(k) OVER (ORDER BY s), SUM(k) OVER (ORDER BY s RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) " +
                 "FROM (SELECT k, SUM(i) AS s FROM t GROUP BY k) AS q", SqlDialect.DuckDb, rows));
        Assert.Equal("HUGEINT", Plan("SELECT k, SUM(i) OVER (ORDER BY CAST(i AS HUGEINT)) AS x FROM t", SqlDialect.DuckDb).Schema[1].Type.Name);
        var e = Fails("SUM(k) OVER (ORDER BY h)", SqlDialect.DuckDb, Row(1, h: MaxValue), Row(2, h: 1));
        Assert.IsType<OverflowException>(e);
        Assert.Contains("is past the BIGINT range the window frame is computed in", e.Message);
        Assert.Contains("within BIGINT", Record.Exception(() => TypeOf("SUM(k) OVER (ORDER BY h RANGE BETWEEN 9223372036854775808 PRECEDING AND CURRENT ROW)"))!.Message);
    }

    /// <summary>A HUGEINT scales an interval, as DuckDB lets one (the interval arithmetic of a BIGINT).</summary>
    [Fact]
    public void AnInterval_IsScaledByAHugeint()
    {
        Assert.Equal(["true|true|true|true"],
            Rows("SELECT INTERVAL '1' DAY * SUM(i) = INTERVAL '2' DAY, CAST(3 AS HUGEINT) * INTERVAL '1' DAY = INTERVAL '3' DAY, " +
                 "INTERVAL '1' HOUR / CAST(7 AS HUGEINT) = INTERVAL '1' HOUR / CAST(7 AS BIGINT), INTERVAL '1' MONTH * CAST(3 AS HUGEINT) = INTERVAL '3' MONTH FROM t",
                SqlDialect.DuckDb, Row(1, i: 1), Row(2, i: 1)));
        Assert.IsType<OverflowException>(Fails("INTERVAL '1' DAY * 9223372036854775808"));
    }

    /// <summary>A HUGEINT bound of a list slice is cast to BIGINT, range-checked, as DuckDB casts it; a list index is
    /// no HUGEINT, as in DuckDB.</summary>
    [Fact]
    public void AListSlice_TakesAHugeintBound()
    {
        Assert.Equal(["[2, 3]|[2, 3]|[1, 2]"],
            Rows("SELECT list_slice([1, 2, 3, 4], CAST(2 AS HUGEINT), CAST(3 AS HUGEINT)), [1, 2, 3, 4][CAST(2 AS HUGEINT):CAST(3 AS HUGEINT)], " +
                 "list_slice([1, 2, 3, 4], 1, SUM(i)) FROM t", SqlDialect.DuckDb, Row(1, i: 1), Row(2, i: 1)));
        var e = Fails("list_slice([1, 2, 3, 4], 1, 9223372036854775808)");
        Assert.Equal("Type INT128 with value 9223372036854775808 can't be cast because the value is out of range for the destination type INT64", e.Message);
        Assert.Contains("takes an integer, not HUGEINT", Record.Exception(() => TypeOf("[1, 2, 3][CAST(2 AS HUGEINT)]"))!.Message);
    }

    [Fact]
    public void AHugeint_GroupsAndJoins() =>
        Assert.Equal([$"{Max}|4|4", "1|1|1"],
            Rows("SELECT a.h, COUNT(*), SUM(a.k) FROM t a JOIN t c ON a.h = c.h AND a.k = c.k GROUP BY a.h",
                SqlDialect.DuckDb, Row(1, h: MaxValue), Row(1, h: MaxValue), Row(1, h: 1)));

    // ---- hashing, order, boundaries ----

    /// <summary>A HUGEINT cell's row-hash seed is its content's, fixed across processes (Int128's own hash is seeded
    /// per process), the same boxed and unboxed, and a value that fits a long seeds as the long does.</summary>
    [Fact]
    public void TheRowHash_IsContentBased()
    {
        var big = ((Int128)0x0123456789ABCDEF << 64) | 0x0FEDCBA987654321;
        Assert.Equal(0x0FEDCBA987654321UL ^ unchecked(0x0123456789ABCDEFUL * 0x9E3779B97F4A7C15UL), StructuralRowHash.Cell(big));
        Assert.Equal(StructuralRowHash.Cell(big), StructuralRowHash.Cell((object)big));
        Assert.Equal(StructuralRowHash.Cell(42L), StructuralRowHash.Cell((object)(Int128)42));
        Assert.Equal(StructuralRowHash.Cell(-5L), StructuralRowHash.Cell((Int128)(-5)));
        Assert.Equal(StructuralRowHash.Cell(long.MinValue), StructuralRowHash.Cell((Int128)long.MinValue));
        Assert.NotEqual(StructuralRowHash.Cell(long.MinValue), StructuralRowHash.Cell((Int128)long.MinValue - 1));
        Assert.NotEqual(StructuralRowHash.Cell(Int128.MaxValue), StructuralRowHash.Cell(Int128.MinValue));
        Assert.NotEqual(StructuralRowHash.Cell((Int128)5), StructuralRowHash.Cell((Int128)(-6)));
        Assert.Equal(new StructuralRow([big, 1]).GetHashCode(), new StructuralRow([((Int128)0x0123456789ABCDEF << 64) | 0x0FEDCBA987654321, 1]).GetHashCode());
    }

    [Fact]
    public void ThePartitionHash_IsStable()
    {
        var hugeint = new SqlHugeintType(true);
        Assert.Equal(StablePartitionHash.Of(42L), StablePartitionHash.OfBoxed((Int128)42, hugeint));
        Assert.Equal(StablePartitionHash.Of(Int128.MaxValue), StablePartitionHash.OfBoxed(Int128.MaxValue, hugeint));
        Assert.NotEqual(StablePartitionHash.Of(Int128.MaxValue), StablePartitionHash.Of(Int128.MaxValue - 1));
        Assert.NotEqual(StablePartitionHash.Of((Int128)1 << 64), StablePartitionHash.Of((Int128)1 << 65));
        Assert.Equal(StablePartitionHash.NullHash, StablePartitionHash.OfBoxed(null, hugeint));
    }

    /// <summary>A program sharded over three workers places a HUGEINT key by its stable hash and gives the serial
    /// program's rows.</summary>
    [Fact]
    public void AParallelProgram_ShardsByAHugeint()
    {
        string[] sql =
        [
            "CREATE TABLE t (k INT NOT NULL, h HUGEINT)",
            "CREATE VIEW g AS SELECT h, COUNT(*) AS c, SUM(k) AS s FROM t GROUP BY h",
            "CREATE VIEW j AS SELECT a.k AS ak, b.k AS bk FROM t a JOIN t b ON a.h = b.h",
        ];
        var outputs = new HashSet<string>(["g", "j"]);
        var serial = SqlProgram.Compile(sql, outputs, dialect: SqlDialect.DuckDb);
        Assert.True(SqlProgram.TryCompileParallel(sql, outputs, 3, out var parallel, dialect: SqlDialect.DuckDb));
        using (parallel)
        {
            var random = new Random(7);
            Int128[] values = [Int128.MaxValue, Int128.MinValue, 0, (Int128)long.MaxValue + 1, -12345];
            for (var tick = 0; tick < 4; tick++)
            {
                var rows = Enumerable.Range(0, 20).Select(_ => (new object?[] { random.Next(5), random.Next(6) is var i && i < 5 ? values[i] : null }, 1L)).ToList();
                serial.Table("t").Push(rows);
                parallel!.Table("t").Push(rows);
                serial.Step();
                parallel.Step();
                foreach (var view in outputs)
                {
                    Assert.Equal(Text(serial.Outputs[view].CurrentView, serial.Outputs[view].Schema), Text(parallel.Outputs[view].CurrentView, serial.Outputs[view].Schema));
                }
            }
        }
    }

    [Fact]
    public void APush_TakesAnInt128_AndRefusesALong()
    {
        var program = SqlProgram.Compile(
            [Ddl, "CREATE VIEW v AS SELECT h FROM t"], new HashSet<string>(["v"]),
            options: new CompileOptions { IngestErrors = IngestErrorPolicy.Reject }, dialect: SqlDialect.DuckDb);
        program.Table("t").Push([(Row(1, h: MaxValue), 1L)]);
        var e = Assert.Throws<InputContractException>(() => program.Table("t").Push([(new object?[] { 1, null, null, 5L, null, null }, 1L)]));
        Assert.Contains("HUGEINT", e.Message);
        program.Step();
        Assert.Equal([Max], Text(program.Outputs["v"].CurrentView, program.Outputs["v"].Schema));
    }

    /// <summary>A quarantined row's metadata writes a HUGEINT as a JSON number of its digits.</summary>
    [Fact]
    public void AnErrorRow_WritesAHugeintAsANumber()
    {
        var program = SqlProgram.Compile(
            ["CREATE TABLE q (k INT NOT NULL, h HUGEINT)", "CREATE VIEW v AS SELECT h FROM q"],
            new HashSet<string>(["v", ErrorView.Name]),
            options: new CompileOptions { IngestErrors = IngestErrorPolicy.Quarantine });
        program.Table("q").Push([(new object?[] { null, Int128.MinValue }, 1L)]);
        program.Step();
        var metadata = (Utf8String)Assert.Single(program.Outputs[ErrorView.Name].CurrentView).Key[2]!;
        Assert.Contains($":{Min}", metadata.ToStringDecoded().Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void ARecursiveSum_PastBigint_IsAHugeint()
    {
        // Paths through 40 layers of two nodes, every node to both of the next: 2^40 paths to each node of the last
        // layer, counted in rounds, and their weighted sum past 2^63.
        var sql = """
            WITH MUTUALLY RECURSIVE
              paths (layer INT, node INT, n HUGEINT) AS (
                SELECT 0, k, CAST(1 AS HUGEINT) FROM t WHERE k < 2
                UNION
                SELECT p.layer + 1, e.node, SUM(p.n) * 4194304
                FROM paths p JOIN (SELECT k AS node FROM t WHERE k < 2) e ON true
                WHERE p.layer < 3
                GROUP BY p.layer + 1, e.node)
            SELECT layer, SUM(n) FROM paths GROUP BY layer
            """;
        Assert.Equal("HUGEINT", Plan(sql, SqlDialect.DuckDb).Schema[1].Type.Name);
        Assert.Equal(["0|2", "1|16777216", "2|140737488355328", "3|1180591620717411303424"],
            Rows(sql, SqlDialect.DuckDb, Row(0), Row(1)));
    }
}
