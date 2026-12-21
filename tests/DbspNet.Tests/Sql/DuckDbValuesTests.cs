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
/// DuckDB 2.0.1's values, types and messages where the review of d16a480 found DbspNet's to differ (2026-12-21), under
/// <see cref="SqlDialect.DuckDb"/>, each as DuckDB 2.0.1 gives it: STRUCT field names as written; ROUND's precision
/// folded or refused as DuckDB's binder does, its rounding of a DOUBLE, a REAL, a SMALLINT and a TINYINT, its DECIMAL(38)
/// overflow; the messages of a cast to an integer; TIMESTAMP - DATE, a DATE beside a TIMESTAMP in <c>date_diff</c>,
/// DuckDB's weeks, a DATE past DuckDB's day count; <c>strlen</c>, <c>char_length</c>, <c>instr</c>, <c>left</c>,
/// <c>right</c> and <c>second</c>; an aggregate's argument computed before its FILTER; and the cast checks of an
/// aggregate query's SELECT list in every dialect. The other dialects keep their behaviour. Every result is computed on
/// six engines (the typed-first query, the structural, spine and optimized ones, the batch oracle, and a program), which
/// must agree. Random histories against DuckDB are in <c>EndToEnd/DuckDbTypesDuckDbTests</c>.
/// </summary>
public class DuckDbValuesTests
{
    private const string Ddl =
        "CREATE TABLE t (k INT NOT NULL, i INT, z INT, b BIGINT, h HUGEINT, e DECIMAL(4,2), m DECIMAL(6,1), f DOUBLE, r REAL, s VARCHAR, d DATE, ts TIMESTAMP)";

    private enum Engine
    {
        Typed,
        Structural,
        Spine,
        Optimized,
        Batch,
        Program,
    }

    /// <summary>The row the expressions read: <c>(1, 7, 0, 5000000000, 70000, 2.50, 1000.5, 2.675, 1.15, 'aü😀b',
    /// DATE '2020-01-31', TIMESTAMP '2020-01-31 10:20:30.75')</c>.</summary>
    private static readonly object?[] OneRow =
    [
        1, 7, 0, 5000000000L, (Int128)70000, new Decimal128(250), new Decimal128(10005), 2.675, 1.15f, Utf8String.Of("aü😀b"),
        Date32.Parse("2020-01-31"), Timestamp.Parse("2020-01-31 10:20:30.75"),
    ];

    private static LogicalPlan Plan(string sql, SqlDialect dialect) =>
        SqlProgram.Resolve([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect)
            .Views.Single(v => v.ViewName == "v").Query;

    /// <summary>The rows of <paramref name="sql"/> over <see cref="OneRow"/>, each as its cells joined by <c>|</c>,
    /// after every engine gave the same; or the one exception every engine raised.</summary>
    private static string[] Rows(string sql, SqlDialect dialect = SqlDialect.DuckDb)
    {
        var plan = Plan(sql, dialect);
        var results = new Dictionary<Engine, (string[]? Rows, Exception? Error)>();
        foreach (var engine in Enum.GetValues<Engine>())
        {
            try
            {
                results[engine] = (Text(Run(sql, dialect, plan, engine), plan.Schema), null);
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

    private static ZSet<StructuralRow, Z64> Run(string sql, SqlDialect dialect, LogicalPlan plan, Engine engine)
    {
        List<(object?[] Row, long Weight)> deltas = [(OneRow, 1)];
        switch (engine)
        {
            case Engine.Batch:
                {
                    var input = new ZSetBuilder<StructuralRow, Z64>();
                    input.Add(new StructuralRow(OneRow), new Z64(1));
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

    private static string Refusal(string sql, SqlDialect dialect = SqlDialect.DuckDb) =>
        Assert.IsType<ResolveException>(Record.Exception(() => Plan(sql, dialect))).Message;

    // ---- STRUCT field names ----

    /// <summary>A field written as an identifier keeps its case, which DuckDB's text shows and so its hash of the text
    /// (<c>{'Abc': 1}</c>, 5277386091669375955); a type's field too; lookup ignores the case.</summary>
    [Theory]
    [InlineData("CAST(struct_pack(Abc := k) AS VARCHAR)", "{'Abc': 1}")]
    [InlineData("hash(CAST(struct_pack(Abc := k) AS VARCHAR))", "5277386091669375955")]
    [InlineData("CAST(CAST(ROW(k) AS STRUCT(Abc INTEGER)) AS VARCHAR)", "{'Abc': 1}")]
    [InlineData("CAST(CAST(ROW(k) AS ROW(Abc INTEGER)) AS VARCHAR)", "{'Abc': 1}")]
    [InlineData("CAST(CAST([ROW(k)] AS STRUCT(Abc INTEGER)[]) AS VARCHAR)", "[{'Abc': 1}]")]
    [InlineData("CAST({Abc: k, 'dEf': s} AS VARCHAR)", "{'Abc': 1, 'dEf': aü😀b}")]
    [InlineData("CAST({'abc': k}::STRUCT(ABC BIGINT) AS VARCHAR)", "{'ABC': 1}")]
    [InlineData("struct_pack(Abc := k).ABC", "1")]
    [InlineData("struct_extract(struct_pack(Abc := k), 'aBC')", "1")]
    [InlineData("CAST([struct_pack(Abc := k), struct_pack(abc := 2)] AS VARCHAR)", "[{'Abc': 1}, {'Abc': 2}]")]
    public void StructFieldNames_KeepTheirCase(string expression, string expected) => Assert.Equal(expected, One(expression));

    /// <summary>A cast to the same STRUCT type but for the case of a name casts nothing in DuckDB (its types are equal), so
    /// the value keeps its names; in a row's expression and over a group's aggregate alike.</summary>
    [Fact]
    public void AStructCastToItsOwnTypeButForCase_KeepsItsNames()
    {
        Assert.Equal("{'abc': 1}", One("CAST({'abc': k}::STRUCT(ABC INTEGER) AS VARCHAR)"));
        Assert.Equal("{'A': 1}", One("CAST({'a': k}::STRUCT(A SMALLINT) AS VARCHAR)"));
        Assert.Equal("[{'A': 1}]", One("CAST([{'a': k}]::STRUCT(A TINYINT)[] AS VARCHAR)"));
        Assert.Equal(["{'abc': 1}"], Rows("SELECT CAST(CAST(max({'abc': k}) AS STRUCT(ABC INTEGER)) AS VARCHAR) FROM t"));
        Assert.Equal("STRUCT(Abc INTEGER)", TypeOf("struct_pack(Abc := k)"));
    }

    /// <summary>The other dialects fold an unquoted name to lower case, as every identifier; a table's ROW column's leaf
    /// columns keep the folded names under DuckDB's dialect too.</summary>
    [Fact]
    public void OtherDialects_AndRowColumns_FoldTheName()
    {
        Assert.Equal("STRUCT(abc INTEGER)", TypeOf("struct_pack(Abc := k)", SqlDialect.Default));
        Assert.Equal("STRUCT(abc INTEGER)", TypeOf("CAST(ROW(k) AS STRUCT(Abc INTEGER))", SqlDialect.Feldera));
        var program = SqlProgram.Compile(
            ["CREATE TABLE r (c ROW(Abc INT))", "CREATE VIEW v AS SELECT r.c.Abc AS x FROM r"], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
        program.Table("r").Push([([5], 1)]);
        program.Step();
        Assert.Equal(5, Assert.Single(program.Outputs["v"].CurrentView).Key[0]);
    }

    // ---- ROUND ----

    /// <summary>DuckDB folds the precision of a DECIMAL's ROUND before it binds the call.</summary>
    [Theory]
    [InlineData("ROUND(e, 1 + 1)", "DECIMAL(4,2)", "2.50")]
    [InlineData("ROUND(e, CAST(1 AS INTEGER))", "DECIMAL(4,1)", "2.5")]
    [InlineData("ROUND(e, -2147483648)", "DECIMAL(4,0)", "0")]
    [InlineData("ROUND(e, -(1))", "DECIMAL(4,0)", "0")]
    [InlineData("ROUND(m, CAST(-1 AS SMALLINT))", "DECIMAL(6,0)", "1000")]
    public void RoundPrecision_IsFolded(string expression, string type, string value)
    {
        Assert.Equal(type, TypeOf(expression));
        Assert.Equal(value, One(expression));
    }

    /// <summary>What DuckDB's binder refuses: a precision of no INTEGER (a BIGINT, a literal past INTEGER) and, for a
    /// DECIMAL, one that is no constant.</summary>
    [Theory]
    [InlineData("ROUND(k, 3000000000)", "No function matches the given name and argument types 'round(INTEGER, INTEGER_LITERAL)'. You might need to add explicit type casts.")]
    [InlineData("ROUND(e, 3000000000)", "No function matches the given name and argument types 'round(DECIMAL(4,2), INTEGER_LITERAL)'. You might need to add explicit type casts.")]
    [InlineData("ROUND(e, -3000000000)", "No function matches the given name and argument types 'round(DECIMAL(4,2), INTEGER_LITERAL)'. You might need to add explicit type casts.")]
    [InlineData("ROUND(k, length(s) - 5)", "No function matches the given name and argument types 'round(INTEGER, BIGINT)'. You might need to add explicit type casts.")]
    [InlineData("ROUND(f, b)", "No function matches the given name and argument types 'round(DOUBLE, BIGINT)'. You might need to add explicit type casts.")]
    [InlineData("ROUND(r, h)", "No function matches the given name and argument types 'round(FLOAT, HUGEINT)'. You might need to add explicit type casts.")]
    [InlineData("ROUND(e, CAST(1 AS BIGINT))", "No function matches the given name and argument types 'round(DECIMAL(4,2), BIGINT)'. You might need to add explicit type casts.")]
    [InlineData("ROUND(e, k)", "The \"precision\" argument in function \"round\" must be a constant expression")]
    [InlineData("ROUND(e, i - i)", "The \"precision\" argument in function \"round\" must be a constant expression")]
    public void RoundPrecision_DuckDbRefuses(string expression, string message) =>
        Assert.Equal(message, Refusal($"SELECT {expression} FROM t"));

    /// <summary>The other dialects keep their rule: a BIGINT precision is read as an INTEGER.</summary>
    [Fact]
    public void RoundPrecision_OtherDialects_TakeABigint()
    {
        Assert.Equal("7", One("ROUND(i, CAST(1 AS BIGINT))", SqlDialect.Default));
        Assert.Equal("2.50", One("ROUND(e, CAST(2 AS BIGINT))", SqlDialect.Feldera));
    }

    /// <summary>DuckDB's ROUND of a DOUBLE and a REAL (<c>RoundOperatorPrecision</c>): a product on a half decided by its
    /// exact value (2.675 is below 2.675), a negative precision and one past 15 digits, which failed the step.</summary>
    [Theory]
    [InlineData("ROUND(f, 2)", "2.67")]
    [InlineData("ROUND(-f, 2)", "-2.67")]
    [InlineData("ROUND(f, -1)", "0")]
    [InlineData("ROUND(f * 100, -1)", "270")]
    [InlineData("ROUND(f, 16)", "2.675")]
    [InlineData("ROUND(f, 400)", "2.675")]
    [InlineData("ROUND(f, -400)", "0")]
    [InlineData("ROUND(f * 1e300, -308)", "0")]
    [InlineData("ROUND(f, 0)", "3")]
    [InlineData("ROUND(f)", "3")]
    [InlineData("ROUND(r, 1)", "1.1")]
    [InlineData("ROUND(r, -1)", "0")]
    [InlineData("ROUND(r * 100, -2)", "100")]
    public void RoundOfADouble_IsDuckDbs(string expression, string expected) => Assert.Equal(expected, One(expression));

    /// <summary>Outside DuckDB's dialect a DOUBLE rounds as .NET's away-from-zero rounding from 0 to 15 digits, as
    /// before; past them as DuckDB's, where it failed the step.</summary>
    [Theory]
    [InlineData("ROUND(f, 2)", "2.68")]
    [InlineData("ROUND(f, -1)", "0")]
    [InlineData("ROUND(f * 100, -1)", "270")]
    [InlineData("ROUND(f, 16)", "2.675")]
    [InlineData("ROUND(r, -1)", "0")]
    public void RoundOfADouble_OtherDialects_DoNotFail(string expression, string expected)
    {
        Assert.Equal(expected, One(expression, SqlDialect.Default));
        Assert.Equal(expected, One(expression, SqlDialect.Feldera));
    }

    /// <summary>A SMALLINT's or TINYINT's ROUND is one in DuckDB, so a result past it raises; DbspNet holds the two as
    /// INTEGERs and checks where the argument is the cast that makes one.</summary>
    [Theory]
    [InlineData("ROUND(CAST(32764 AS SMALLINT), -1)", "32760")]
    [InlineData("ROUND(CAST(-125 AS TINYINT), -2)", "-100")]
    [InlineData("ROUND(CAST(99 AS TINYINT), -1)", "100")]
    [InlineData("ROUND(CAST(k + 32765 AS SMALLINT), -5)", "0")]
    public void RoundOfANarrowInteger_FitsIt(string expression, string expected) => Assert.Equal(expected, One(expression));

    [Theory]
    [InlineData("ROUND(CAST(32767 AS SMALLINT), -1)")]
    [InlineData("ROUND(CAST(k + 32766 AS SMALLINT), -1)")]
    [InlineData("ROUND(CAST(-32768 AS SMALLINT), -1)")]
    [InlineData("ROUND(CAST(k + 126 AS TINYINT), -1)")]
    [InlineData("ROUND(CAST(-125 AS TINYINT), -1)")]
    [InlineData("ROUND(CAST(k + 2147483646 AS INTEGER), -1)")]
    public void RoundOfANarrowInteger_PastIt_Raises(string expression)
    {
        var e = Fails($"SELECT {expression} FROM t");
        Assert.IsType<OverflowException>(e);
        Assert.Equal("Overflow in ROUND of integer", e.Message);
    }

    /// <summary>The other dialects' ROUND of an integer is the integer, as before.</summary>
    [Fact]
    public void RoundOfANarrowInteger_OtherDialects_IsTheInteger() =>
        Assert.Equal("127", One("ROUND(CAST(k + 126 AS TINYINT), -1)", SqlDialect.Default));

    [Fact]
    public void RoundOfADecimal38_PastIt_RaisesDuckDbsMessage()
    {
        var e = Fails("SELECT ROUND(CAST(99999999999999999999999999999999999995 AS DECIMAL(38,0)) + k - k, -1) FROM t");
        Assert.Equal("Overflow in ROUND of DECIMAL(38)", e.Message);
        Assert.Equal("99999999999999999999999999999999999990", One("ROUND(CAST(99999999999999999999999999999999999994 AS DECIMAL(38,0)) + k - k, -1)"));
    }

    // ---- casts to an integer ----

    /// <summary>DuckDB's message for a cast to an integer that fails, naming the value before the cast: an integer's,
    /// a DOUBLE's and a REAL's (by its text), a DECIMAL's (rounded), a VARCHAR's; scalar, in a list and in a struct.
    /// DuckDB adds <c>when casting from source column x</c> where the operand is a column; DbspNet leaves that out.</summary>
    [Theory]
    [InlineData("CAST(b AS SMALLINT)", "Type INT64 with value 5000000000 can't be cast because the value is out of range for the destination type INT16")]
    [InlineData("CAST(b AS INTEGER)", "Type INT64 with value 5000000000 can't be cast because the value is out of range for the destination type INT32")]
    [InlineData("CAST(f * 100 AS TINYINT)", "Type DOUBLE with value 267.5 can't be cast because the value is out of range for the destination type INT8")]
    [InlineData("CAST(r * 1000 AS TINYINT)", "Type FLOAT with value 1150.0 can't be cast because the value is out of range for the destination type INT8")]
    [InlineData("CAST(f * 1e10 AS INTEGER)", "Type DOUBLE with value 26750000000.0 can't be cast because the value is out of range for the destination type INT32")]
    [InlineData("CAST(f * 1e19 AS BIGINT)", "Type DOUBLE with value 2.675e+19 can't be cast because the value is out of range for the destination type INT64")]
    [InlineData("CAST(m AS TINYINT)", "Failed to cast decimal value 1001 to type INT8")]
    [InlineData("CAST(m * 100000000 AS INTEGER)", "Failed to cast decimal value 100050000000 to type INT32")]
    [InlineData("CAST(h AS SMALLINT)", "Type INT128 with value 70000 can't be cast because the value is out of range for the destination type INT16")]
    [InlineData("CAST(h * 1000000000000000 AS BIGINT)", "Type INT128 with value 70000000000000000000 can't be cast because the value is out of range for the destination type INT64")]
    [InlineData("CAST(s AS SMALLINT)", "Could not convert string 'aü😀b' to INT16")]
    [InlineData("CAST('100000' || s AS SMALLINT)", "Could not convert string '100000aü😀b' to INT16")]
    [InlineData("CAST(i * 100000 AS SMALLINT)", "Type INT32 with value 700000 can't be cast because the value is out of range for the destination type INT16")]
    [InlineData("CAST([b] AS SMALLINT[])", "Type INT64 with value 5000000000 can't be cast because the value is out of range for the destination type INT16")]
    [InlineData("CAST({'a': f * 100} AS STRUCT(a TINYINT))", "Type DOUBLE with value 267.5 can't be cast because the value is out of range for the destination type INT8")]
    public void ACastToAnInteger_RaisesDuckDbsMessage(string expression, string message) =>
        Assert.Equal(message, Fails($"SELECT {expression} FROM t").Message);

    /// <summary>The typed path raises the same messages: over a table without a HUGEINT the query compiles typed.</summary>
    [Theory]
    [InlineData("CAST(b AS SMALLINT)", "Type INT64 with value 5000000000 can't be cast because the value is out of range for the destination type INT16")]
    [InlineData("CAST(b AS INTEGER)", "Type INT64 with value 5000000000 can't be cast because the value is out of range for the destination type INT32")]
    [InlineData("CAST(f * 100 AS TINYINT)", "Type DOUBLE with value 267.5 can't be cast because the value is out of range for the destination type INT8")]
    [InlineData("CAST(m AS TINYINT)", "Failed to cast decimal value 1001 to type INT8")]
    [InlineData("CAST(s AS SMALLINT)", "Could not convert string 'aü😀b' to INT16")]
    public void ACastToAnInteger_OnTheTypedPath_RaisesDuckDbsMessage(string expression, string message)
    {
        var plan = SqlProgram.Resolve(
                ["CREATE TABLE u (k INT NOT NULL, b BIGINT, f DOUBLE, m DECIMAL(6,1), s VARCHAR)", $"CREATE VIEW v AS SELECT k, {expression} AS x FROM u"],
                new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        Assert.True(TypedPlanCompiler.TryCompile(plan, out _), $"{expression}: not on the typed path");
        var q = PlanToCircuit.Compile(plan);
        q.Table("u").Push([([1, 5000000000L, 2.675, new Decimal128(10005), Utf8String.Of("aü😀b")], 1)]);
        Assert.Equal(message, Unwrap(Assert.ThrowsAny<Exception>(() => q.Step())).Message);
    }

    [Fact]
    public void ACastToAnInteger_UnderTryCast_IsNull() =>
        Assert.Equal("NULL|NULL|NULL|NULL", One("TRY_CAST(b AS SMALLINT), TRY_CAST(f * 100 AS TINYINT), TRY_CAST(m AS TINYINT), TRY_CAST(s AS SMALLINT)"));

    /// <summary>The other dialects keep their messages.</summary>
    [Fact]
    public void ACastToAnInteger_OtherDialects_KeepTheirMessages()
    {
        Assert.DoesNotContain("Type INT64", Fails("SELECT CAST(b AS SMALLINT) FROM t", SqlDialect.Default).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Failed to cast", Fails("SELECT CAST(m AS TINYINT) FROM t", SqlDialect.Feldera).Message, StringComparison.Ordinal);
    }

    // ---- DATE and TIMESTAMP ----

    /// <summary>TIMESTAMP - DATE and DATE - TIMESTAMP: DuckDB casts the DATE to a TIMESTAMP (midnight), an INTERVAL; a
    /// DATE beside a TIMESTAMP in date_diff the same; DuckDB's weeks are whole weeks of days.</summary>
    [Theory]
    [InlineData("CAST(ts - d AS VARCHAR)", "10:20:30.75")]
    [InlineData("CAST(d - ts AS VARCHAR)", "-10:20:30.75")]
    [InlineData("CAST((d + INTERVAL '1' DAY) - DATE '2019-12-29' AS VARCHAR)", "34 days")]
    [InlineData("datediff('day', d + INTERVAL '1' DAY, DATE '2019-12-29')", "-34")]
    [InlineData("date_diff('hour', d, ts)", "10")]
    [InlineData("date_diff('week', d, DATE '2019-12-29')", "-4")]
    [InlineData("date_diff('week', DATE '2001-01-01', DATE '2000-12-31')", "0")]
    [InlineData("date_diff('week', ts, d - 13)", "-1")]
    public void DateBesideTimestamp_IsDuckDbs(string expression, string expected) => Assert.Equal(expected, One(expression));

    [Fact]
    public void DateBesideTimestamp_OtherDialects_AsBefore()
    {
        Assert.Equal("cannot subtract DATE from TIMESTAMP", Refusal("SELECT ts - d FROM t", SqlDialect.Default));
        Assert.Contains("must be the same temporal kind", Refusal("SELECT datediff('day', d, ts) FROM t", SqlDialect.Feldera), StringComparison.Ordinal);
        Assert.Equal("-1", One("datediff('week', DATE '2001-01-01', DATE '2000-12-31')", SqlDialect.Default));
        Assert.Equal("INTERVAL DAY TO SECOND", TypeOf("ts - d"));
    }

    /// <summary>A day number past DuckDB's 32-bit day count raises DuckDB's message.</summary>
    [Theory]
    [InlineData("d - (-2147483647 - 1)")]
    [InlineData("d + 2147483647")]
    [InlineData("2147483647 + d")]
    public void ADatePastDuckDbsDays_RaisesItsMessage(string expression) =>
        Assert.Equal("Date out of range", Fails($"SELECT {expression} FROM t").Message);

    // ---- functions ----

    [Theory]
    [InlineData("strlen(s)", "8", "BIGINT")]
    [InlineData("char_length(s)", "4", "BIGINT")]
    [InlineData("character_length(s)", "4", "BIGINT")]
    [InlineData("instr(s, 'b')", "4", "BIGINT")]
    [InlineData("instr(s, '😀')", "3", "BIGINT")]
    [InlineData("left(s, 2)", "aü", "VARCHAR")]
    [InlineData("right(s, 2)", "😀b", "VARCHAR")]
    [InlineData("left(s, -1)", "aü😀", "VARCHAR")]
    [InlineData("right(s, -1)", "ü😀b", "VARCHAR")]
    [InlineData("left(s, 0)", "", "VARCHAR")]
    [InlineData("left(s, -9223372036854775808)", "", "VARCHAR")]
    [InlineData("right(s, -9223372036854775808)", "", "VARCHAR")]
    [InlineData("right(s, 9223372036854775807)", "aü😀b", "VARCHAR")]
    [InlineData("left(s, i)", "aü😀b", "VARCHAR")]
    [InlineData("second(ts)", "30", "BIGINT")]
    [InlineData("second(d)", "0", "BIGINT")]
    [InlineData("second(CAST('10:20:59.5' AS TIME))", "59", "BIGINT")]
    [InlineData("second(INTERVAL '-90' SECOND)", "-30", "BIGINT")]
    [InlineData("second(ts - d)", "30", "BIGINT")]
    public void DuckDbsFunctions(string expression, string value, string type)
    {
        Assert.Equal(value, One(expression));
        Assert.Equal(type, TypeOf(expression));
    }

    [Fact]
    public void Left_PastDuckDbsSubstringRange_Raises()
    {
        Assert.Equal("Substring length outside of supported range (> 4294967295)", Fails("SELECT left(s, 9223372036854775807) FROM t").Message);
        Assert.Equal("aü😀b", One("left(s, 4294967295)"));
    }

    /// <summary>LEFT and RIGHT are still a join's keywords.</summary>
    [Fact]
    public void LeftAndRightJoins_StillParse() =>
        Assert.Equal(["1|1|aü"], Rows("SELECT a.k, b.k, left(a.s, 2) FROM t AS a LEFT JOIN t AS b ON a.k = b.k"));

    // ---- FILTER ----

    /// <summary>DuckDB computes an aggregate's argument on every row, before its FILTER, so a division by zero the
    /// filter would drop raises; the other dialects compute it only where the filter holds (their integer quotient is
    /// <c>/</c>).</summary>
    [Theory]
    [InlineData("COUNT(i {0} z) FILTER (WHERE z <> 0)")]
    [InlineData("SUM(i % z) FILTER (WHERE z > 0)")]
    [InlineData("MIN(i {0} z) FILTER (WHERE z <> 0)")]
    [InlineData("COUNT(DISTINCT i {0} z) FILTER (WHERE z <> 0)")]
    [InlineData("arg_max(i {0} z, i) FILTER (WHERE z <> 0)")]
    [InlineData("string_agg(CAST(i {0} z AS VARCHAR), ',') FILTER (WHERE z <> 0)")]
    [InlineData("median(i {0} z) FILTER (WHERE z <> 0)")]
    public void AFilteredAggregate_ComputesItsArgumentFirst(string aggregate)
    {
        var e = Fails($"SELECT k, {string.Format(CultureInfo.InvariantCulture, aggregate, "//")} FROM t GROUP BY k");
        Assert.Equal("Division by zero in expression (i // z).", e.Message.Replace("(i % z)", "(i // z)", StringComparison.Ordinal));
        var other = Rows($"SELECT k, {string.Format(CultureInfo.InvariantCulture, aggregate, "/")} FROM t GROUP BY k", SqlDialect.Default);
        Assert.Equal(["1|0"], other.Select(r => r.Replace("|NULL", "|0", StringComparison.Ordinal)));
    }

    /// <summary>A column or a constant, which cannot raise, keeps the FILTER's CASE as it was.</summary>
    [Fact]
    public void AFilteredColumn_KeepsTheCase()
    {
        var plan = Plan("SELECT k, COUNT(i) FILTER (WHERE z <> 0) AS c, COUNT(i + 1) FILTER (WHERE z <> 0) AS d FROM t GROUP BY k", SqlDialect.DuckDb);
        var aggregate = Assert.IsType<AggregatePlan>(Descend(plan));
        Assert.Null(Assert.IsType<ResolvedCaseWhen>(aggregate.Aggregates[0].Argument).ElseResult);
        Assert.Equal(EvaluatedNullFunction.CallName, Assert.IsType<ResolvedFunctionCall>(Assert.IsType<ResolvedCaseWhen>(aggregate.Aggregates[1].Argument).ElseResult).FunctionName);
        Assert.Equal(["1|0|0"], Rows("SELECT k, COUNT(i) FILTER (WHERE z <> 0), COUNT(i + 1) FILTER (WHERE z <> 0) FROM t GROUP BY k"));
    }

    private static LogicalPlan Descend(LogicalPlan plan) => plan is ProjectPlan p ? Descend(p.Input) : plan;

    // ---- casts in an aggregate query's SELECT list ----

    /// <summary>A cast over a group's keys and aggregates is checked as a row's is: a LIST or STRUCT to VARCHAR outside
    /// DuckDB's dialect and a number to a LIST are refused by the resolver, not when compiled.</summary>
    [Theory]
    [InlineData("SELECT k, CAST(list(s) AS VARCHAR) FROM t GROUP BY k", SqlDialect.Default, "cannot cast VARCHAR[] to VARCHAR")]
    [InlineData("SELECT k, CAST(list(s) AS VARCHAR) FROM t GROUP BY k", SqlDialect.Feldera, "cannot cast VARCHAR[] to VARCHAR")]
    [InlineData("SELECT CAST(max(k) AS INTEGER[]) FROM t", SqlDialect.DuckDb, "cannot cast INTEGER to INTEGER[]")]
    [InlineData("SELECT CAST(max(k) AS STRUCT(a INTEGER)) FROM t", SqlDialect.DuckDb, "cannot cast INTEGER to STRUCT(a INTEGER)")]
    [InlineData("SELECT k, CAST(max(d) AS BOOLEAN) FROM t GROUP BY k", SqlDialect.DuckDb, "Unimplemented type for cast (DATE -> BOOLEAN)")]
    public void ACastOfAnAggregate_IsChecked(string sql, SqlDialect dialect, string message) =>
        Assert.StartsWith(message, Refusal(sql, dialect), StringComparison.Ordinal);

    [Fact]
    public void ACastOfAnAggregate_UnderDuckDb_IsItsText() =>
        Assert.Equal(["1|[aü😀b]"], Rows("SELECT k, CAST(list(s) AS VARCHAR) FROM t GROUP BY k"));
}
