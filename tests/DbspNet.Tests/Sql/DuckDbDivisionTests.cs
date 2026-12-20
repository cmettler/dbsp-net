// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using Clast.DatabaseDecimal.Values;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// DuckDB 2.0.1's division under <see cref="SqlDialect.DuckDb"/> (decided with the user on 2026-12-20; see
/// <see cref="SqlDialect"/>'s remarks), each type, value and error as DuckDB gives it: <c>/</c> a DOUBLE (a REAL where a
/// REAL meets no DOUBLE), <c>//</c> the integer quotient, <c>%</c> with DuckDB's DECIMAL widths, a DECIMAL's <c>+</c>,
/// <c>-</c> and <c>*</c> with DuckDB's scale, a DECIMAL operator with an untyped NULL a NULL, a zero divisor of
/// <c>//</c> and <c>%</c> raising DuckDB's error with its text of the expression, <c>MIN // -1</c> raising and
/// <c>MIN % -1</c> 0; the other dialects as before; and the division where expressions are moved, renumbered and
/// compared (WHERE, aggregates, GROUP BY keys, windows, join conditions, lambdas, list functions, a recursive loop).
/// Every result is computed on six engines (the typed-first query, which falls back, the structural, spine and
/// optimized ones, the batch oracle, and a program), which must agree. Random histories against DuckDB are in
/// <c>EndToEnd/DivisionDuckDbTests</c>.
/// </summary>
public class DuckDbDivisionTests
{
    private const string Ddl =
        "CREATE TABLE t (k INT NOT NULL, i INT, z INT, b BIGINT, h HUGEINT, d DECIMAL(18,3), e DECIMAL(4,2), ez DECIMAL(4,2), r REAL, f DOUBLE, l INT[])";

    private enum Engine
    {
        Typed,
        Structural,
        Spine,
        Optimized,
        Batch,
        Program,
    }

    private static StructuralRow L(params object?[] items) => new(items);

    /// <summary>The row the expressions read: <c>(1, 7, 0, -7, 7, 7.500, 2.00, 0.00, 7.5, 7.5, [1, 2, 3])</c>.</summary>
    private static readonly object?[] OneRow = [1, 7, 0, -7L, (Int128)7, new Decimal128(7500), new Decimal128(200), new Decimal128(0), 7.5f, 7.5, L(1, 2, 3)];

    /// <summary>Rows for the queries over groups, windows, joins and loops.</summary>
    private static readonly object?[][] SomeRows =
    [
        OneRow,
        [2, 8, 0, 9L, (Int128)(-9), new Decimal128(-1250), new Decimal128(-75), new Decimal128(0), -2.5f, 0.1, L(4, null)],
        [3, null, null, null, null, null, null, null, null, null, null],
        [4, -9, 0, 5L, (Int128)5, new Decimal128(2), new Decimal128(1), new Decimal128(0), 3f, 3.0, L()],
    ];

    private static LogicalPlan Plan(string sql, SqlDialect dialect = SqlDialect.DuckDb) =>
        SqlProgram.Resolve([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect)
            .Views.Single(v => v.ViewName == "v").Query;

    /// <summary>The rows of <paramref name="sql"/> over <paramref name="rows"/>, each as its cells joined by <c>|</c>,
    /// after every engine gave the same; or the one exception every engine raised.</summary>
    private static string[] Rows(string sql, SqlDialect dialect = SqlDialect.DuckDb, object?[][]? rows = null)
    {
        rows ??= [OneRow];
        var plan = Plan(sql, dialect);
        var results = new Dictionary<Engine, (string[]? Rows, Exception? Error)>();
        foreach (var engine in Enum.GetValues<Engine>())
        {
            try
            {
                results[engine] = (Text(Run(sql, dialect, plan, engine, rows), plan.Schema), null);
            }
            catch (Exception e) when (Unwrap(e) is ArithmeticException or FormatException)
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

    private static string Show(string[]? rows) => rows is null ? "an error" : "[" + string.Join(", ", rows) + "]";

    private static ZSet<StructuralRow, Z64> Run(string sql, SqlDialect dialect, LogicalPlan plan, Engine engine, object?[][] rows)
    {
        var deltas = rows.Select(r => (r, 1L)).ToList();
        switch (engine)
        {
            case Engine.Batch:
                {
                    var input = new ZSetBuilder<StructuralRow, Z64>();
                    foreach (var (row, w) in deltas)
                    {
                        input.Add(new StructuralRow(row), new Z64(w));
                    }

                    return BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
                        new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal) { ["t"] = input.Build() },
                        new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
                }

            case Engine.Program:
                {
                    var program = SqlProgram.Compile([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect);
                    program.Table("t").Push(deltas);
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

    private static string Cell(object? v, SqlType? type) => v switch
    {
        null => "NULL",
        Decimal128 m when type is SqlDecimalType dt => DecimalText(m.Mantissa, dt.Scale),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i], (type as SqlListType)?.Element))) + "]",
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

    private static Exception Fails(string sql, SqlDialect dialect = SqlDialect.DuckDb) =>
        Record.Exception(() => Rows(sql, dialect)) ?? throw new Xunit.Sdk.XunitException($"no error for {sql}");

    // ---- types ----

    /// <summary>Each as DuckDB 2.0.1's <c>typeof</c> gives it (its REAL is FLOAT).</summary>
    [Theory]
    [InlineData("i / z", "DOUBLE PRECISION")]
    [InlineData("i / b", "DOUBLE PRECISION")]
    [InlineData("h / i", "DOUBLE PRECISION")]
    [InlineData("d / e", "DOUBLE PRECISION")]
    [InlineData("i / d", "DOUBLE PRECISION")]
    [InlineData("i / r", "REAL")]
    [InlineData("d / r", "REAL")]
    [InlineData("h / r", "REAL")]
    [InlineData("r / f", "DOUBLE PRECISION")]
    [InlineData("r / r", "REAL")]
    [InlineData("i // z", "INTEGER")]
    [InlineData("i // b", "BIGINT")]
    [InlineData("b // h", "HUGEINT")]
    [InlineData("d // e", "DOUBLE PRECISION")]
    [InlineData("i // d", "DOUBLE PRECISION")]
    [InlineData("e // r", "REAL")]
    [InlineData("f // i", "DOUBLE PRECISION")]
    [InlineData("i % z", "INTEGER")]
    [InlineData("b % i", "BIGINT")]
    [InlineData("h % b", "HUGEINT")]
    [InlineData("e % e", "DECIMAL(4,2)")]
    [InlineData("e % d", "DECIMAL(18,3)")]
    [InlineData("i % e", "DECIMAL(12,2)")]
    [InlineData("b % e", "DECIMAL(21,2)")]
    [InlineData("d % CAST(k AS DECIMAL(38,0))", "DOUBLE PRECISION")]
    [InlineData("d % CAST(k AS DECIMAL(38,10))", "DECIMAL(38,10)")]
    [InlineData("e % CAST(k AS DECIMAL(37,1))", "DECIMAL(38,2)")]
    [InlineData("e % CAST(k AS DECIMAL(38,1))", "DOUBLE PRECISION")]
    [InlineData("d % 2.5", "DECIMAL(18,3)")]
    [InlineData("i % 0.5", "DECIMAL(11,1)")]
    [InlineData("i % 00.50", "DECIMAL(12,2)")]
    [InlineData("-7.5 % 2", "DECIMAL(11,1)")]
    [InlineData("3000000000 % 1.5", "DECIMAL(20,1)")]
    [InlineData("1.5 % 0.25", "DECIMAL(3,2)")]
    [InlineData("h % e", "DOUBLE PRECISION")]
    [InlineData("h % CAST(k AS DECIMAL(10,0))", "DECIMAL(38,0)")]
    [InlineData("r % e", "REAL")]
    [InlineData("f % e", "DOUBLE PRECISION")]
    [InlineData("NULL / 2", "DOUBLE PRECISION")]
    [InlineData("NULL / NULL", "DOUBLE PRECISION")]
    [InlineData("NULL // 2", "INTEGER")]
    [InlineData("2 // NULL", "INTEGER")]
    [InlineData("NULL // NULL", "BIGINT")]
    [InlineData("NULL % e", "NULL")]

    // A remainder's width from its operands as DuckDB types them, a decimal literal by its digits also inside an
    // expression (DbspNet's own type of one is a DECIMAL(38, s)); past 38 digits a DOUBLE only where DuckDB's is.
    [InlineData("(d + 0.5) % 0.0001", "DECIMAL(20,4)")]
    [InlineData("(0.5 - e) % 0.0001", "DECIMAL(7,4)")]
    [InlineData("COALESCE(e, 0.5) % 0.0001", "DECIMAL(6,4)")]
    [InlineData("CASE WHEN k > 5 THEN e ELSE 0.5 END % 0.0001", "DECIMAL(6,4)")]
    [InlineData("(e * 2.5) % 0.0001", "DECIMAL(7,4)")]
    [InlineData("(e + 0.5) % 0.000000000000000000000000000000001", "DECIMAL(36,33)")]
    [InlineData("CAST(i AS SMALLINT) % 0.000000000000000000000000000003", "DECIMAL(35,30)")]
    [InlineData("(CAST(d AS DECIMAL(38,2)) + 0.5) % 0.001", "DOUBLE PRECISION")]
    [InlineData("i % 0.000000000000000000000000000003", "DOUBLE PRECISION")]

    // With an untyped NULL, DuckDB's DECIMAL operators fold to a NULL of no type.
    [InlineData("d % NULL", "NULL")]
    [InlineData("2.5 % NULL", "NULL")]
    [InlineData("e + NULL", "NULL")]
    [InlineData("NULL * d", "NULL")]
    [InlineData("NULL - 2.5", "NULL")]
    public void Types_AreDuckDbs(string expression, string type) => Assert.Equal(type, TypeOf(expression));

    // ---- values ----

    [Theory]
    [InlineData("i / 2", "3.5")]
    [InlineData("-7 // 2", "-3")]
    [InlineData("-7 % 2", "-1")]
    [InlineData("7 % -2", "1")]
    [InlineData("b // 2", "-3")]
    [InlineData("h // -2", "-3")]
    [InlineData("7.5 // 2", "3.75")]
    [InlineData("-7.5 // 2", "-3.75")]
    [InlineData("-7.5 % 2", "-1.5")]
    [InlineData("i / z", "Infinity")]
    [InlineData("-i / z", "-Infinity")]
    [InlineData("z / z", "NaN")]
    [InlineData("e / ez", "Infinity")]
    [InlineData("1 / 3", "0.3333333333333333")]
    [InlineData("b / 3", "-2.3333333333333335")]
    [InlineData("h / 3", "2.3333333333333335")]
    [InlineData("9007199254740993 / 1", "9007199254740992")]
    [InlineData("d / e", "3.75")]
    [InlineData("CAST(0.1 AS DECIMAL(4,2)) / 3", "0.03333333333333333")]
    [InlineData("r / 3", "2.5")]
    [InlineData("i / CAST(3 AS REAL)", "2.3333333")]
    [InlineData("f // 2", "3.75")]
    [InlineData("f % z", "NaN")]
    [InlineData("r % z", "NaN")]
    [InlineData("f % e", "1.5")]
    [InlineData("d % e", "1.500")]
    [InlineData("d % 2.5", "0.000")]
    [InlineData("i % 2.5", "2.0")]
    [InlineData("-i % e", "-1.00")]
    [InlineData("d % CAST(4 AS DECIMAL(38,0))", "3.5")]
    [InlineData("h % CAST(4 AS DECIMAL(10,0))", "3")]
    [InlineData("CAST(-2147483648 AS INT) % CAST(-1 AS INT)", "0")]
    [InlineData("CAST(-9223372036854775808 AS BIGINT) % -1", "0")]
    [InlineData("(d + 0.5) % 0.0001", "0.0000")]
    [InlineData("COALESCE(e, 0.5) % 0.0001", "0.0000")]
    [InlineData("CASE WHEN k > 5 THEN e ELSE 0.5 END % 0.0001", "0.0000")]
    [InlineData("(e + 0.5) % 0.000000000000000000000000000000001", "0.000000000000000000000000000000000")]
    [InlineData("CAST(i AS SMALLINT) % 0.000000000000000000000000000003", "0.000000000000000000000000000001")]
    [InlineData("(CAST(d AS DECIMAL(38,2)) + 0.5) % 0.001", "0.0009999999999998335")]
    [InlineData("i % 0.000000000000000000000000000003", "7.350758998047291E-31")]
    [InlineData("d % NULL", "NULL")]
    [InlineData("NULL % e", "NULL")]
    [InlineData("e * NULL", "NULL")]
    public void Values_AreDuckDbs(string expression, string value) => Assert.Equal(value, One(expression));

    /// <summary>A remainder past 38 digits only by DbspNet's wider types (a literal in a function, which DbspNet does not
    /// type as DuckDB does) stays exact, in 38 digits, where DuckDB's narrower type holds it exactly too (DuckDB:
    /// DECIMAL(35,33)).</summary>
    [Fact]
    public void ARemainderWideOnlyByDbspNetsTypes_StaysExact()
    {
        Assert.Equal("DECIMAL(38,33)", TypeOf("GREATEST(e, 0.5) % 0.000000000000000000000000000000001"));
        Assert.Equal("0.000000000000000000000000000000000", One("GREATEST(e, 0.5) % 0.000000000000000000000000000000001"));
    }

    /// <summary>A DECIMAL's <c>+</c>, <c>-</c> and <c>*</c> keep DuckDB's scale (the sum of the scales for a product, the
    /// larger for a sum) and cut only the width (a product of two DECIMALs of at most 18 digits to 18), each operand
    /// read as DuckDB types it, a decimal literal by its digits.</summary>
    [Theory]
    [InlineData("2.0 * 3.141592653589793", "6.2831853071795860", "DECIMAL(18,16)")]
    [InlineData("d * 3.141592653589793", "23.561944901923447500", "DECIMAL(34,18)")]
    [InlineData("h * 0.1234567", "0.8641969", "DECIMAL(38,7)")]
    [InlineData("b * 0.1234567", "-0.8641969", "DECIMAL(27,7)")]
    [InlineData("i * 0.1234567", "0.8641969", "DECIMAL(18,7)")]
    [InlineData("d + 0.0000001", "7.5000001", "DECIMAL(23,7)")]
    [InlineData("e - 0.12345678901", "1.87654321099", "DECIMAL(14,11)")]
    [InlineData("i + 0.0000001", "7.0000001", "DECIMAL(18,7)")]
    [InlineData("h + 0.5", "7.5", "DECIMAL(38,1)")]
    [InlineData("(e * 2.5 + 0.001) * 0.5", "2.5005", "DECIMAL(9,4)")]
    [InlineData("GREATEST(e, 0.5) * 3.141592653589793", "6.28318530717958600", "DECIMAL(38,17)")] // DuckDB: DECIMAL(18,17)
    [InlineData("d * e", "15.00000", "DECIMAL(18,5)")]
    [InlineData("e * e", "4.0000", "DECIMAL(8,4)")]
    [InlineData("d * d", "56.250000", "DECIMAL(18,6)")]
    [InlineData("i * e", "14.00", "DECIMAL(14,2)")]
    [InlineData("b * d", "-52.500", "DECIMAL(37,3)")]
    [InlineData("d + e", "9.500", "DECIMAL(19,3)")]
    public void DecimalArithmetic_KeepsDuckDbsScale(string expression, string value, string type)
    {
        Assert.Equal(type, TypeOf(expression));
        Assert.Equal(value, One(expression));
    }

    /// <summary>A product's scale past 38 is DuckDB's error; a value past the cut width raises, also one past the
    /// 18 digits of a product of a column and a literal.</summary>
    [Fact]
    public void DecimalProducts_RaiseWhereDuckDbDoes()
    {
        var scale = Assert.Throws<ResolveException>(() => Plan("SELECT 0.1234567890123456789 * 0.1234567890123456789 * 0.12345 AS x FROM t"));
        Assert.StartsWith("Needed scale 43 to accurately represent the multiplication result", scale.Message, StringComparison.Ordinal);
        Assert.IsType<OverflowException>(Fails("SELECT CAST(e AS DECIMAL(18,0)) * CAST(9999999999999999 AS DECIMAL(18,0)) * 1000 FROM t"));
        Assert.Equal("DECIMAL(18,17)", TypeOf("CAST(i * 10000000 AS DECIMAL(10,2)) * 3.141592653589793"));
        Assert.IsType<OverflowException>(Fails("SELECT CAST(i * 10000000 AS DECIMAL(10,2)) * 3.141592653589793 FROM t"));
    }

    /// <summary>The other dialects keep SQL Server's rule, which keeps 6 digits of scale past 38 digits.</summary>
    [Theory]
    [InlineData(SqlDialect.Default)]
    [InlineData(SqlDialect.Feldera)]
    public void OtherDialects_CutAProductsScale(SqlDialect dialect)
    {
        Assert.Equal("DECIMAL(38,6)", TypeOf("2.0 * 3.141592653589793", dialect));
        Assert.Equal("6.283185", One("2.0 * 3.141592653589793", dialect));
    }

    // ---- errors ----

    /// <summary>A zero divisor of <c>//</c> and <c>%</c> raises DuckDB's error, which prints the expression as DuckDB
    /// binds it: implicit casts shown, constants folded, a column by its name; also for DOUBLEs and REALs (whose
    /// <c>/</c> and <c>%</c> give ±Infinity and NaN), for DECIMALs and for a remainder DuckDB computes in DOUBLEs.
    /// Each text is DuckDB 2.0.1's.</summary>
    [Theory]
    [InlineData("i // z", "(i // z)")]
    [InlineData("(i + 1) // (z * 2)", "((i + 1) // (z * 2))")]
    [InlineData("abs(i) % (z - z)", "(abs(i) % (z - z))")]
    [InlineData("-i % z", "(-(i) % z)")]
    [InlineData("CAST(i AS BIGINT) // z", "(CAST(i AS BIGINT) // CAST(z AS BIGINT))")]
    [InlineData("b // z", "(b // CAST(z AS BIGINT))")]
    [InlineData("t.b // t.z", "(b // CAST(z AS BIGINT))")]
    [InlineData("i // 0", "(i // 0)")]
    [InlineData("i // -0", "(i // 0)")]
    [InlineData("h // z", "(h // CAST(z AS HUGEINT))")]
    [InlineData("b % 0", "(b % 0)")]
    [InlineData("e // ez", "(CAST(e AS DOUBLE) // CAST(ez AS DOUBLE))")]
    [InlineData("e // CAST(z AS DECIMAL(4,2))", "(CAST(e AS DOUBLE) // CAST(CAST(z AS DECIMAL(4,2)) AS DOUBLE))")]
    [InlineData("7.5 // 0", "(7.5 // 0.0)")]
    [InlineData("CAST(7 AS INTEGER) // 0", "(7 // 0)")]
    [InlineData("f // z", "(f // CAST(z AS DOUBLE))")]
    [InlineData("r // z", "(r // CAST(z AS FLOAT))")]
    [InlineData("i // CAST(z AS DOUBLE)", "(CAST(i AS DOUBLE) // CAST(z AS DOUBLE))")]
    [InlineData("i // CAST(0 AS DOUBLE)", "(CAST(i AS DOUBLE) // 0.0)")]
    [InlineData("1e3 // z", "(1000.0 // CAST(z AS DOUBLE))")]
    [InlineData("e % ez", "(e % ez)")]
    [InlineData("d % ez", "(d % CAST(ez AS DECIMAL(18,3)))")]
    [InlineData("i % ez", "(CAST(i AS DECIMAL(12,2)) % CAST(ez AS DECIMAL(12,2)))")]
    [InlineData("d % -0.0", "(d % 0.000)")]
    [InlineData("i % 0.00", "(CAST(i AS DECIMAL(12,2)) % 0.00)")]
    [InlineData("2.5 % ez", "(2.50 % ez)")]
    [InlineData("d % CAST(z AS DECIMAL(38,0))", "(CAST(d AS DOUBLE) % CAST(CAST(z AS DECIMAL(38,0)) AS DOUBLE))")]
    [InlineData("h % ez", "(CAST(h AS DOUBLE) % CAST(ez AS DOUBLE))")]
    [InlineData("h % CAST(z AS DECIMAL(10,0))", "(h % CAST(CAST(z AS DECIMAL(10,0)) AS DECIMAL(38,0)))")]
    [InlineData("list_transform(l, lambda x: x // z)", "(x // z)")]
    [InlineData("MOD(i, z)", "mod(i, z)")]
    [InlineData("mod(b, z)", "mod(b, CAST(z AS BIGINT))")]
    [InlineData("MOD(MOD(i, 3), z)", "mod(mod(i, 3), z)")]
    [InlineData("MOD(d, ez)", "mod(d, CAST(ez AS DECIMAL(18,3)))")]
    [InlineData("MOD(e, 0.0)", "mod(e, 0.00)")]
    [InlineData("abs(MOD(i, z))", "mod(i, z)")]
    public void ZeroDivisors_RaiseDuckDbsError(string expression, string text)
    {
        var e = Fails($"SELECT {expression} FROM t");
        Assert.IsType<DivideByZeroException>(e);
        Assert.Equal($"Division by zero in expression {text}.", e.Message);
    }

    [Fact]
    public void ZeroDivisors_OverGroups_RaiseDuckDbsError() =>
        Assert.Equal("Division by zero in expression (sum(i) // sum(z)).", Fails("SELECT k, sum(i) // sum(z) FROM t GROUP BY k").Message);

    /// <summary>An INTERVAL's <c>/</c> by zero raises DuckDB's error (whose text DuckDB writes <c>'5 days'::INTERVAL</c>).</summary>
    [Fact]
    public void AnIntervalByZero_RaisesDuckDbsError()
    {
        var e = Fails("SELECT INTERVAL '5' DAY / z FROM t");
        Assert.IsType<DivideByZeroException>(e);
        Assert.Equal("Division by zero in expression (CAST('5' AS INTERVAL DAY) / CAST(z AS DOUBLE)).", e.Message);
        Assert.Equal("Division by zero in expression (CAST('5' AS INTERVAL DAY) / 0.0).", Fails("SELECT INTERVAL '5' DAY / 0 FROM t").Message);
        Assert.IsType<DivideByZeroException>(Fails("SELECT INTERVAL '5' DAY / z FROM t", SqlDialect.Default));
    }

    [Theory]
    [InlineData("CAST(-2147483648 AS INT) // CAST(-1 AS INT)", "Overflow in division of -2147483648 / -1")]
    [InlineData("CAST(-9223372036854775808 AS BIGINT) // -1", "Overflow in division of -9223372036854775808 / -1")]
    [InlineData("(-CAST('170141183460469231731687303715884105727' AS HUGEINT) - 1) // -1", "Overflow in division of -170141183460469231731687303715884105728 / -1")]
    public void MinByMinusOne_RaisesDuckDbsOverflow(string expression, string message)
    {
        var e = Fails($"SELECT {expression} FROM t");
        Assert.IsType<OverflowException>(e);
        Assert.Equal(message, e.Message);
    }

    // ---- the other dialects ----

    [Theory]
    [InlineData(SqlDialect.Default)]
    [InlineData(SqlDialect.Feldera)]
    public void OtherDialects_KeepTheirDivision(SqlDialect dialect)
    {
        Assert.Equal("INTEGER", TypeOf("i / 2", dialect));
        Assert.Equal("3", One("i / 2", dialect));
        Assert.Equal("DECIMAL(5,3)", TypeOf("e % d", dialect));
        Assert.IsType<DivideByZeroException>(Fails("SELECT i % z FROM t", dialect));
        Assert.IsType<OverflowException>(Fails("SELECT CAST(-2147483648 AS INT) % CAST(-1 AS INT) FROM t", dialect));
        Assert.Contains("//", Assert.IsType<ResolveException>(Record.Exception(() => Plan("SELECT i // 2 FROM t", dialect))).Message);
    }

    /// <summary><c>DIV_NULL</c>, Feldera's function, keeps Feldera's division in every dialect: the integer quotient, NULL
    /// where it would raise.</summary>
    [Fact]
    public void DivNull_KeepsFelderasDivision()
    {
        Assert.Equal("INTEGER", TypeOf("DIV_NULL(i, 2)"));
        Assert.Equal(["3|NULL"], Rows("SELECT DIV_NULL(i, 2), DIV_NULL(i, z) FROM t"));
    }

    // ---- where expressions move ----

    [Fact]
    public void AFilter_ComparesTheDouble() =>
        Assert.Equal(["1", "2"], Rows("SELECT k FROM t WHERE i / 2 > 3", rows: SomeRows));

    [Fact]
    public void Aggregates_SumAndAverageTheQuotients()
    {
        var plan = Plan("SELECT SUM(i / 2) AS a, AVG(i // 2) AS b, SUM(d % 2) AS c, MAX(e / 3) AS m FROM t");
        Assert.Equal(["DOUBLE PRECISION", "DOUBLE PRECISION", "DECIMAL(38,3)", "DOUBLE PRECISION"], plan.Schema.Columns.Select(c => c.Type.Name));
        Assert.Equal(["3|1|0.252|0.6666666666666666"], Rows("SELECT SUM(i / 2), AVG(i // 2), SUM(d % 2), MAX(e / 3) FROM t", rows: SomeRows));
    }

    [Fact]
    public void AGroupByKey_IsTheQuotient()
    {
        Assert.Equal(["-4.5|1", "3.5|1", "4|1", "NULL|1"], Rows("SELECT i / 2 AS g, COUNT(*) FROM t GROUP BY i / 2", rows: SomeRows));
        Assert.Equal(["-4|1", "3|1", "4|1", "NULL|1"], Rows("SELECT i // 2, COUNT(*) FROM t GROUP BY 1", rows: SomeRows));
    }

    [Fact]
    public void AWindowArgument_IsTheQuotient() =>
        Assert.Equal(["1|3.5", "2|7.5", "3|7.5", "4|3"], Rows("SELECT k, SUM(i / 2) OVER (ORDER BY k) FROM t", rows: SomeRows));

    [Fact]
    public void AJoinCondition_ComparesTheQuotients() =>
        Assert.Equal(["1|1", "2|2", "4|4"], Rows("SELECT a.k, b.k FROM t a JOIN t b ON a.i / 2 = b.i / 2 AND a.i // 1 = b.i % 100", rows: SomeRows));

    [Fact]
    public void Lambdas_AndListFunctions_DivideAsDuckDb()
    {
        Assert.Equal(["[0.5, 1, 1.5]|[0, 1, 1]|[1, 0, 1]|0|3"],
            Rows("SELECT list_transform(l, lambda x: x / 2), list_transform(l, lambda x: x // 2), [x % 2 FOR x IN l], " +
                 "list_reduce(l, lambda a, x: a // x), list_sum(list_transform(l, lambda x: x / 2)) FROM t"));
        Assert.Equal("DOUBLE PRECISION[]", TypeOf("list_transform(l, lambda x: x / 2)"));
        Assert.Equal("INTEGER[]", TypeOf("list_transform(l, lambda x: x // 2)"));
    }

    [Fact]
    public void ARecursiveLoop_Divides()
    {
        var x = 100.0;
        var expected = new List<string>();
        for (long n = 100; ; n /= 3)
        {
            expected.Add($"{n}|{x.ToString("R", CultureInfo.InvariantCulture)}");
            if (n <= 1)
            {
                break;
            }

            x /= 3;
        }

        Assert.Equal(
            expected.Order(StringComparer.Ordinal),
            Rows("WITH MUTUALLY RECURSIVE r (n BIGINT, x DOUBLE) AS (SELECT CAST(100 AS BIGINT), CAST(100 AS DOUBLE) UNION SELECT n // 3, x / 3 FROM r WHERE n > 1) SELECT n, x FROM r"));
    }

    // ---- the typed compiler ----

    /// <summary>A table of the types the typed compiler's rows hold (no HUGEINT, REAL or list), and its row
    /// <c>(1, 7, 0, -7, 7.500, 2.00, 0.00, 7.5)</c>.</summary>
    private const string TypedDdl = "CREATE TABLE t (k INT NOT NULL, i INT, z INT, b BIGINT, d DECIMAL(18,3), e DECIMAL(4,2), ez DECIMAL(4,2), f DOUBLE)";

    private static readonly object?[] TypedRow = [1, 7, 0, -7L, new Decimal128(7500), new Decimal128(200), new Decimal128(0), 7.5];

    /// <summary><paramref name="expression"/> over <see cref="TypedRow"/>, compiled by the typed compiler (which must
    /// take it) and by the structural one, which must agree: the value as text, or the exception both raised.</summary>
    private static string Typed(string expression)
    {
        var plan = (ProjectPlan)SqlProgram.Resolve([TypedDdl, $"CREATE VIEW v AS SELECT {expression} FROM t"], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single().Query;
        var schema = plan.Input.Schema;
        var resolved = plan.Projections[0].Expression;
        var typed = TypedExpressionCompiler.TryCompile(resolved, TypedRowEmitter.EmitRowType(schema)!);
        Assert.NotNull(typed);
        string Evaluate(Func<object?> run)
        {
            try
            {
                return Cell(run(), resolved.Type);
            }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is ArithmeticException inner)
            {
                throw inner;
            }
        }

        var row = TypedRowEmitter.BuildBoxedFactory(schema)!(TypedRow);
        var structural = ExpressionCompiler.CompileScalar(resolved);
        Exception? typedError = null, structuralError = null;
        string? typedValue = null, structuralValue = null;
        try
        {
            typedValue = Evaluate(() => typed!.DynamicInvoke(row));
        }
        catch (ArithmeticException e)
        {
            typedError = e;
        }

        try
        {
            structuralValue = Evaluate(() => structural(TypedRow));
        }
        catch (ArithmeticException e)
        {
            structuralError = e;
        }

        Assert.Equal(structuralValue, typedValue);
        Assert.Equal(structuralError?.GetType(), typedError?.GetType());
        Assert.Equal(structuralError?.Message, typedError?.Message);
        return typedError is null ? typedValue! : throw typedError;
    }

    [Theory]
    [InlineData("i // 2", "3")]
    [InlineData("b // 2", "-3")]
    [InlineData("b % 2", "-1")]
    [InlineData("i / z", "Infinity")]
    [InlineData("f // 2", "3.75")]
    [InlineData("f % z", "NaN")]
    [InlineData("d % e", "1.500")]
    [InlineData("d % 2.5", "0.000")]
    [InlineData("-i % e", "-1.00")]
    [InlineData("d % CAST(4 AS DECIMAL(38,0))", "3.5")]
    [InlineData("CAST(-2147483648 AS INT) % CAST(-1 AS INT)", "0")]
    [InlineData("CAST(-9223372036854775808 AS BIGINT) % -1", "0")]
    public void TheTypedCompiler_DividesAsDuckDb(string expression, string value) => Assert.Equal(value, Typed(expression));

    [Theory]
    [InlineData("i // z", "(i // z)")]
    [InlineData("b % z", "(b % CAST(z AS BIGINT))")]
    [InlineData("f // z", "(f // CAST(z AS DOUBLE))")]
    [InlineData("e % ez", "(e % ez)")]
    [InlineData("d // ez", "(CAST(d AS DOUBLE) // CAST(ez AS DOUBLE))")]
    [InlineData("d % CAST(z AS DECIMAL(38,0))", "(CAST(d AS DOUBLE) % CAST(CAST(z AS DECIMAL(38,0)) AS DOUBLE))")]
    [InlineData("INTERVAL '5' DAY / z", "(CAST('5' AS INTERVAL DAY) / CAST(z AS DOUBLE))")]
    public void TheTypedCompiler_RaisesDuckDbsError(string expression, string text)
    {
        var e = Assert.IsType<DivideByZeroException>(Record.Exception(() => Typed(expression)));
        Assert.Equal($"Division by zero in expression {text}.", e.Message);
    }

    [Fact]
    public void TheTypedCompiler_RaisesDuckDbsOverflow() =>
        Assert.Equal("Overflow in division of -9223372036854775808 / -1",
            Assert.IsType<OverflowException>(Record.Exception(() => Typed("CAST(-9223372036854775808 AS BIGINT) // -1"))).Message);

    /// <summary>The typed compiler builds DuckDB's division itself rather than falling back.</summary>
    [Theory]
    [InlineData("i // z")]
    [InlineData("b % i")]
    [InlineData("f // z")]
    [InlineData("CAST(f AS REAL) // i")]
    [InlineData("e % ez")]
    [InlineData("d % CAST(k AS DECIMAL(38,0))")]
    [InlineData("i / z")]
    [InlineData("INTERVAL '5' DAY / i")]
    public void TheTypedCompiler_BuildsIt(string expression)
    {
        // A table of the types the typed rows hold (no HUGEINT, REAL or list).
        var plan = (ProjectPlan)SqlProgram.Resolve(
                [
                    "CREATE TABLE t (k INT NOT NULL, i INT, z INT, b BIGINT, d DECIMAL(18,3), e DECIMAL(4,2), ez DECIMAL(4,2), f DOUBLE)",
                    $"CREATE VIEW v AS SELECT {expression} FROM t",
                ],
                new HashSet<string>(["v"]),
                dialect: SqlDialect.DuckDb)
            .Views.Single().Query;
        var rowType = TypedRowEmitter.EmitRowType(plan.Input.Schema)!;
        Assert.True(TypedExpressionCompiler.IsCompilable(plan.Projections[0].Expression, rowType));
    }
}
