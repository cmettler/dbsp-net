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
/// <c>right</c> and <c>second</c>; an aggregate's argument computed only where its FILTER holds (2026-12-21, DuckDB's rows
/// where it does not compute the argument for a row the filter drops); the cast checks of an
/// aggregate query's SELECT list in every dialect; and text beside a number, which issue #116's list found refused
/// (2026-12-22): cast to the number's type in an equality, and a string literal in an order; and DuckDB's FLOAT, a REAL.
/// The other dialects keep their behaviour. Every result is computed on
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

    private static LogicalPlan Plan(string sql, SqlDialect dialect, string ddl = Ddl) =>
        SqlProgram.Resolve([ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect)
            .Views.Single(v => v.ViewName == "v").Query;

    /// <summary>The rows of <paramref name="sql"/> over <see cref="OneRow"/> (or the rows of <paramref name="table"/>,
    /// <c>t</c> as <paramref name="ddl"/> declares it), each as its cells joined by <c>|</c>, after every engine gave the
    /// same; or the one exception every engine raised.</summary>
    private static string[] Rows(string sql, SqlDialect dialect = SqlDialect.DuckDb, object?[][]? table = null, string ddl = Ddl)
    {
        var plan = Plan(sql, dialect, ddl);
        var results = new Dictionary<Engine, (string[]? Rows, Exception? Error)>();
        foreach (var engine in Enum.GetValues<Engine>())
        {
            try
            {
                results[engine] = (Text(Run(sql, dialect, plan, engine, table ?? [OneRow], ddl), plan.Schema), null);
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

    private static ZSet<StructuralRow, Z64> Run(string sql, SqlDialect dialect, LogicalPlan plan, Engine engine, object?[][] table, string ddl)
    {
        List<(object?[] Row, long Weight)> deltas = [.. table.Select(row => (row, 1L))];
        switch (engine)
        {
            case Engine.Batch:
                {
                    var input = new ZSetBuilder<StructuralRow, Z64>();
                    foreach (var row in table)
                    {
                        input.Add(new StructuralRow(row), new Z64(1));
                    }

                    return BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
                        new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal) { ["t"] = input.Build() },
                        new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
                }

            case Engine.Program:
                {
                    var program = SqlProgram.Compile([ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect);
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

    /// <summary>Two aggregates of one SELECT that differ only in the case of a STRUCT field name inside their arguments
    /// are two (2026-12-21: the resolver kept one, whose text both printed); likewise two expressions. DuckDB's binder
    /// and optimizer share them there, so it prints the first's names twice (documented, not followed).</summary>
    [Fact]
    public void ExpressionsThatDifferInANamesCase_AreNotShared()
    {
        Assert.Equal(["{'Abc': 1}|{'abc': 1}"], Rows("SELECT string_agg(CAST({Abc: k} AS VARCHAR), ','), string_agg(CAST({abc: k} AS VARCHAR), ',') FROM t"));
        Assert.Equal(["{'Abc': 1}|{'abc': 1}"], Rows("SELECT CAST({Abc: k} AS VARCHAR), CAST({abc: k} AS VARCHAR) FROM t"));
    }

    /// <summary>A CASE's type takes its STRUCT field names as DuckDB's binder folds it, from the ELSE, then each WHEN in
    /// order (before 2026-12-21 from the first WHEN); without an ELSE, or with an untyped NULL there, the first WHEN's.
    /// The other dialects fold from the first WHEN.</summary>
    [Theory]
    [InlineData("CAST(CASE WHEN k = 1 THEN {abc: i} ELSE {Abc: k} END AS VARCHAR)", "{'Abc': 7}")]
    [InlineData("CAST(CASE WHEN k = 1 THEN {abc: i} WHEN k = 2 THEN {aBc: k} ELSE {ABC: k} END AS VARCHAR)", "{'ABC': 7}")]
    [InlineData("CAST(CASE WHEN k = 2 THEN {abc: i} WHEN k = 1 THEN {aBc: k} END AS VARCHAR)", "{'abc': 1}")]
    [InlineData("CAST(CASE WHEN k = 2 THEN {abc: i} WHEN k = 1 THEN {aBc: k} ELSE NULL END AS VARCHAR)", "{'abc': 1}")]
    [InlineData("CAST(CASE WHEN k = 1 THEN [{abc: i}] ELSE [{Abc: k}] END AS VARCHAR)", "[{'Abc': 7}]")]
    [InlineData("CAST(CASE WHEN k = 1 THEN {o: {abc: i}} ELSE {O: {Abc: k}} END AS VARCHAR)", "{'O': {'Abc': 7}}")]
    public void ACase_TakesTheElsesNames(string expression, string expected)
    {
        Assert.Equal(expected, One(expression));
        Assert.Equal("STRUCT(abc INTEGER)", TypeOf("CASE WHEN k = 1 THEN {'abc': i} ELSE {'Abc': k} END", SqlDialect.Default));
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

    /// <summary>DbspNet computes a filtered aggregate's argument only for the rows that pass its FILTER, in every dialect
    /// (the parser's <c>CASE WHEN p THEN x END</c>), so a division by zero the filter drops does not raise. DuckDB 2.0.1
    /// computes the argument in a projection below the aggregate and raises here; but which rows reach that projection
    /// depends on its pushdowns and on the aggregates it drops (<see cref="AFilteredAggregate_GivesDuckDbsRows"/>), which
    /// DbspNet cannot mirror, so it never raises for a row the FILTER drops (SqlDialect's remarks).</summary>
    [Theory]
    [InlineData("COUNT(i {0} z) FILTER (WHERE z <> 0)")]
    [InlineData("SUM(i % z) FILTER (WHERE z > 0)")]
    [InlineData("MIN(i {0} z) FILTER (WHERE z <> 0)")]
    [InlineData("COUNT(DISTINCT i {0} z) FILTER (WHERE z <> 0)")]
    [InlineData("arg_max(i {0} z, i) FILTER (WHERE z <> 0)")]
    [InlineData("string_agg(CAST(i {0} z AS VARCHAR), ',') FILTER (WHERE z <> 0)")]
    [InlineData("median(i {0} z) FILTER (WHERE z <> 0)")]
    public void AFilteredAggregate_ComputesItsArgumentOnlyWhereTheFilterHolds(string aggregate)
    {
        var duckDb = Rows($"SELECT k, {string.Format(CultureInfo.InvariantCulture, aggregate, "//")} FROM t GROUP BY k");
        Assert.Equal(["1|0"], duckDb.Select(r => r.Replace("|NULL", "|0", StringComparison.Ordinal)));
        var other = Rows($"SELECT k, {string.Format(CultureInfo.InvariantCulture, aggregate, "/")} FROM t GROUP BY k", SqlDialect.Default);
        Assert.Equal(["1|0"], other.Select(r => r.Replace("|NULL", "|0", StringComparison.Ordinal)));
    }

    /// <summary>The rows <see cref="AFilteredAggregate_GivesDuckDbsRows"/> reads: k, i and z of (1, 5, 0), (1, 6, 2),
    /// (2, 7, 1) and (3, 8, NULL).</summary>
    private static readonly object?[][] FilterRows =
    [
        .. new (int K, int I, int? Z)[] { (1, 5, 0), (1, 6, 2), (2, 7, 1), (3, 8, null) }
            .Select(r => new object?[] { r.K, r.I, r.Z, null, null, null, null, null, null, null, null, null }),
    ];

    /// <summary>Where DuckDB 2.0.1 never computes the argument for the row the FILTER drops (z = 0 in group 1: a filter
    /// on the group's key pushed below the aggregate, an aggregate nobody reads dropped, a LIMIT 0), it returns rows, and
    /// so does DbspNet: before 2026-12-21 the argument was computed on every row under DuckDB's dialect and these
    /// failed the step.</summary>
    [Theory]
    [InlineData("SELECT k, SUM(i // z) FILTER (WHERE z <> 0) AS a FROM t GROUP BY k HAVING k > 1", "2|7,3|NULL")]
    [InlineData("SELECT * FROM (SELECT k, COUNT(i // z) FILTER (WHERE z <> 0) AS a FROM t GROUP BY k) q WHERE k = 2", "2|1")]
    [InlineData("SELECT q.* FROM (SELECT k, COUNT(i // z) FILTER (WHERE z <> 0) AS a FROM t GROUP BY k) q JOIN (SELECT 2 AS kk) w ON q.k = w.kk", "2|1")]
    [InlineData("SELECT k FROM (SELECT k, SUM(i // z) FILTER (WHERE z <> 0) AS a FROM t GROUP BY k) q", "1,2,3")]
    [InlineData("SELECT COUNT(*) FROM (SELECT k, SUM(i // z) FILTER (WHERE z <> 0) AS a FROM t GROUP BY k) q", "3")]
    [InlineData("SELECT k, SUM(i // z) FILTER (WHERE z <> 0) AS a FROM t GROUP BY k LIMIT 0", "")]
    public void AFilteredAggregate_GivesDuckDbsRows(string sql, string expected) =>
        Assert.Equal(expected.Length == 0 ? [] : expected.Split(','), Rows(sql, table: FilterRows));

    /// <summary>Where DuckDB computes the argument for a row its FILTER drops (here every group is read), it raises; DbspNet
    /// gives the rows the filter leaves (documented).</summary>
    [Fact]
    public void AFilteredAggregate_DoesNotRaiseForARowTheFilterDrops() =>
        Assert.Equal(["1|1", "2|1", "3|0"], Rows("SELECT k, COUNT(i // z) FILTER (WHERE z <> 0) AS a FROM t GROUP BY k", table: FilterRows));

    // ---- DuckDB's common DECIMAL type of a set operation ----

    private const string DecimalDdl = "CREATE TABLE t (k INT NOT NULL, z DECIMAL(38,0), d DECIMAL(5,2))";

    /// <summary>The rows of <see cref="DecimalDdl"/>: (1, 7, 1.25) and (2, a 38-digit z, -1.25).</summary>
    private static readonly object?[][] DecimalRows =
    [
        [1, new Decimal128(7), new Decimal128(125)],
        [2, new Decimal128(Int128.Parse("12345678901234567890123456789012345678", CultureInfo.InvariantCulture)), new Decimal128(-125)],
    ];

    /// <summary>A set operation's column takes DuckDB's common type of its branches' DECIMALs, which cuts the scale past 38
    /// digits, whatever form a branch has: a SELECT DISTINCT, a <c>*</c> over a derived table, VALUES, a derived table's
    /// or a CTE's column holding a decimal literal (DbspNet's type of one is wider), a join's, a nested set operation, an
    /// ORDER BY … LIMIT. Before 2026-12-21 only a plain SELECT list was read, and the others kept DbspNet's type: the
    /// 38-digit z did not fit DECIMAL(38,1), and <c>0.5</c> beside a DECIMAL(5,2) cut its values to one digit.</summary>
    [Theory]
    [InlineData("SELECT DISTINCT z AS c FROM t UNION ALL SELECT 0.5", "DECIMAL(38,0)", "1,12345678901234567890123456789012345678,7")]
    [InlineData("SELECT * FROM (SELECT z FROM t) q UNION ALL SELECT 0.5", "DECIMAL(38,0)", "1,12345678901234567890123456789012345678,7")]
    [InlineData("SELECT z AS c FROM t UNION ALL VALUES (0.5)", "DECIMAL(38,0)", "1,12345678901234567890123456789012345678,7")]
    [InlineData("SELECT z FROM t EXCEPT SELECT 0.5 UNION ALL SELECT 0.5", "DECIMAL(38,0)", "1,12345678901234567890123456789012345678,7")]
    [InlineData("SELECT q.c FROM (SELECT 0.5 AS c) q UNION ALL SELECT d FROM t", "DECIMAL(5,2)", "-1.25,0.50,1.25")]
    [InlineData("WITH q AS (SELECT 0.5 AS c) SELECT c FROM q UNION ALL SELECT d FROM t", "DECIMAL(5,2)", "-1.25,0.50,1.25")]
    [InlineData("SELECT d FROM t UNION ALL SELECT 0.125 INTERSECT SELECT 0.125", "DECIMAL(6,3)", "-1.250,0.125,1.250")]
    [InlineData("SELECT b.e FROM t a JOIN (SELECT 1 AS k, 0.125 AS e) b ON a.k = b.k UNION ALL SELECT d FROM t", "DECIMAL(6,3)", "-1.250,0.125,1.250")]
    [InlineData("SELECT d FROM t UNION ALL SELECT * FROM (SELECT 0.125 ORDER BY 1 LIMIT 1) q", "DECIMAL(6,3)", "-1.250,0.125,1.250")]
    public void ASetOperation_TakesDuckDbsCommonDecimal(string sql, string type, string expected)
    {
        Assert.Equal(type, Plan(sql, SqlDialect.DuckDb, DecimalDdl).Schema[0].Type.Name);
        Assert.Equal(expected.Split(','), Rows(sql, table: DecimalRows, ddl: DecimalDdl));
    }

    // ---- untyped NULL arguments, a string precision, an exponent after "5." ----

    /// <summary>An untyped NULL argument is taken as DuckDB binds it, so the call gives NULL of DuckDB's type (2026-12-21;
    /// refused before): a DECIMAL's ROUND with a NULL precision a NULL of no type, DuckDB's <c>"NULL"</c>; a SMALLINT's
    /// an INTEGER, as DbspNet holds one.</summary>
    [Theory]
    [InlineData("ROUND(i, NULL)", "INTEGER")]
    [InlineData("ROUND(b, NULL)", "BIGINT")]
    [InlineData("ROUND(h, NULL)", "HUGEINT")]
    [InlineData("ROUND(e, NULL)", "NULL")]
    [InlineData("ROUND(m, NULL)", "NULL")]
    [InlineData("ROUND(f, NULL)", "DOUBLE PRECISION")]
    [InlineData("ROUND(r, NULL)", "REAL")]
    [InlineData("ROUND(CAST(i AS SMALLINT), NULL)", "INTEGER")]
    [InlineData("ROUND(1.5, NULL)", "NULL")]
    [InlineData("ROUND(e, NULL) + 1", "INTEGER")]
    [InlineData("ROUND(NULL, 2)", "BIGINT")]
    [InlineData("ROUND(NULL, NULL)", "BIGINT")]
    [InlineData("left(s, NULL)", "VARCHAR")]
    [InlineData("right(NULL, 2)", "VARCHAR")]
    [InlineData("left(NULL, NULL)", "VARCHAR")]
    [InlineData("instr(s, NULL)", "BIGINT")]
    [InlineData("instr(NULL, s)", "BIGINT")]
    [InlineData("strpos(s, NULL)", "BIGINT")]
    [InlineData("position(NULL IN s)", "BIGINT")]
    public void AnUntypedNullArgument_GivesNull(string expression, string type)
    {
        Assert.Equal(type, TypeOf(expression));
        Assert.Equal("NULL", One(expression));
    }

    [Fact]
    public void AnUntypedNullArgument_InTheOtherDialects_IsRefusedAsBefore() =>
        Assert.Equal("LEFT requires integer position/length arguments", Refusal("SELECT left(s, NULL) FROM t", SqlDialect.Default));

    /// <summary>A string literal as ROUND's precision is cast to an INTEGER as DuckDB casts its STRING_LITERAL where it
    /// binds the call ('2.5' is 3); text that is no number is DuckDB's cast error, a VARCHAR column DuckDB's binder
    /// error.</summary>
    [Theory]
    [InlineData("ROUND(e, '1')", "DECIMAL(4,1)", "2.5")]
    [InlineData("ROUND(m, '2.5')", "DECIMAL(6,1)", "1000.5")]
    [InlineData("ROUND(f, '1')", "DOUBLE PRECISION", "2.7")]
    [InlineData("ROUND(i, '-1')", "INTEGER", "10")]
    public void AStringPrecision_IsCastToAnInteger(string expression, string type, string value)
    {
        Assert.Equal(type, TypeOf(expression));
        Assert.Equal(value, One(expression));
        Assert.Equal("Failed to cast value: Could not convert string 'x' to INT32", Refusal("SELECT ROUND(e, 'x') FROM t"));
        Assert.StartsWith("No function matches the given name and argument types 'round(DECIMAL(4,2), VARCHAR)'", Refusal("SELECT ROUND(e, s) FROM t"), StringComparison.Ordinal);
    }

    /// <summary>"5." followed by an exponent is DuckDB's DOUBLE (2026-12-21: "5.e1" was 5 and a field e1); a letter after
    /// the dot without digits after it stays a field.</summary>
    [Theory]
    [InlineData("5.e1", "50")]
    [InlineData("5.E1", "50")]
    [InlineData("5.e-1", "0.5")]
    [InlineData("5.e+1", "50")]
    [InlineData("k * 5.e1", "50")]
    public void ANumberWithADotAndAnExponent_IsADouble(string expression, string value)
    {
        Assert.Equal("DOUBLE PRECISION", TypeOf(expression));
        Assert.Equal(value, One(expression));
        Assert.Contains("STRUCT_EXTRACT", Refusal("SELECT 5.e FROM t"), StringComparison.Ordinal);
    }

    /// <summary>A cast DuckDB has no function for is refused when resolved, with DuckDB's message, over a row and over a
    /// group's aggregates alike (2026-12-21: a compile error before; a number to a TIMESTAMP gave a value, which DbspNet
    /// still gives in the other dialects); DuckDB's TRY_CAST gives NULL. DuckDB raises it only for a value that is not
    /// NULL.</summary>
    [Theory]
    [InlineData("SELECT CAST(max(i) AS DATE) FROM t", "Unimplemented type for cast (INTEGER -> DATE)")]
    [InlineData("SELECT CAST(i AS DATE) FROM t", "Unimplemented type for cast (INTEGER -> DATE)")]
    [InlineData("SELECT k, CAST(max(d) AS INTEGER) FROM t GROUP BY k", "Unimplemented type for cast (DATE -> INTEGER)")]
    [InlineData("SELECT CAST(max(d) AS SMALLINT) FROM t", "Unimplemented type for cast (DATE -> SMALLINT)")]
    [InlineData("SELECT CAST(sum(f) AS DATE) FROM t", "Unimplemented type for cast (DOUBLE -> DATE)")]
    [InlineData("SELECT CAST(count(*) AS TIMESTAMP) FROM t", "Unimplemented type for cast (BIGINT -> TIMESTAMP)")]
    [InlineData("SELECT CAST(max(e) AS TIMESTAMP) FROM t", "Unimplemented type for cast (DECIMAL(4,2) -> TIMESTAMP)")]
    [InlineData("SELECT CAST(max(d) AS TIME) FROM t", "Unimplemented type for cast (DATE -> TIME)")]
    [InlineData("SELECT CAST(max(ts) AS DECIMAL(10,2)) FROM t", "Unimplemented type for cast (TIMESTAMP -> DECIMAL(10,2))")]
    [InlineData("SELECT CAST(max(ts - ts) AS INTEGER) FROM t", "Unimplemented type for cast (INTERVAL -> INTEGER)")]
    public void ACastDuckDbHasNot_IsRefused(string sql, string message)
    {
        Assert.Equal(message, Refusal(sql));
        Assert.Equal("NULL", Assert.Single(Rows(sql.Replace("CAST(", "TRY_CAST(", StringComparison.Ordinal))).Split('|')[^1]);
    }

    /// <summary>The casts DuckDB has between those types are built (each DuckDB 2.0.1's value); one DbspNet cannot build,
    /// a TIMESTAMP to a TIME, is refused with DbspNet's message (DuckDB's is 10:20:30.75 here).</summary>
    [Theory]
    [InlineData("CAST(CAST(ts AS DATE) AS VARCHAR)", "2020-01-31")]
    [InlineData("CAST(CAST(d AS TIMESTAMP) AS VARCHAR)", "2020-01-31 00:00:00")]
    [InlineData("CAST(CAST(i AS BOOLEAN) AS VARCHAR)", "true")]
    [InlineData("CAST(z = 0 AS DECIMAL(4,1))", "1.0")]
    public void ACastDuckDbHas_IsBuilt(string expression, string expected)
    {
        Assert.Equal(expected, One(expression));
        Assert.Equal("cannot cast TIMESTAMP to TIME", Refusal("SELECT CAST(ts AS TIME) FROM t"));
    }

    [Fact]
    public void ACastOfANumberToATimestamp_InTheOtherDialects_GivesItsValue()
    {
        Assert.Equal("1970-01-01 00:00:00.000007", One("CAST(i AS TIMESTAMP)", SqlDialect.Default));
        Assert.Equal("cannot cast INTEGER to DATE", Refusal("SELECT CAST(max(i) AS DATE) FROM t", SqlDialect.Default));
    }

    // ---- casts in an aggregate query's SELECT list ----

    /// <summary>A cast over a group's keys and aggregates is checked as a row's is: a LIST or STRUCT to VARCHAR outside
    /// DuckDB's dialect and a number to a LIST are refused by the resolver, not when compiled.</summary>
    [Theory]
    [InlineData("SELECT k, CAST(list(s) AS VARCHAR) FROM t GROUP BY k", SqlDialect.Default, "cannot cast VARCHAR[] to VARCHAR")]
    [InlineData("SELECT k, CAST(list(s) AS VARCHAR) FROM t GROUP BY k", SqlDialect.Feldera, "cannot cast VARCHAR[] to VARCHAR")]
    [InlineData("SELECT CAST(max(k) AS INTEGER[]) FROM t", SqlDialect.DuckDb, "cannot cast INTEGER to INTEGER[]")]
    [InlineData("SELECT CAST(max(k) AS STRUCT(a INTEGER)) FROM t", SqlDialect.DuckDb, "cannot cast INTEGER to STRUCT(a INTEGER)")]
    [InlineData("SELECT k, CAST(max(d) AS BOOLEAN) FROM t GROUP BY k", SqlDialect.DuckDb, "Unimplemented type for cast (DATE -> BOOLEAN)")]
    [InlineData("SELECT k, CAST(max(d) AS BOOLEAN) FROM t GROUP BY k", SqlDialect.Default, "Unimplemented type for cast (DATE -> BOOLEAN)")]
    public void ACastOfAnAggregate_IsChecked(string sql, SqlDialect dialect, string message) =>
        Assert.StartsWith(message, Refusal(sql, dialect), StringComparison.Ordinal);

    /// <summary>...and under TRY_CAST a value that casts to no BOOLEAN is a NULL, in every dialect.</summary>
    [Theory]
    [InlineData(SqlDialect.DuckDb)]
    [InlineData(SqlDialect.Default)]
    public void ATryCastOfADateToBoolean_IsNull(SqlDialect dialect) => Assert.Equal("NULL", One("TRY_CAST(d AS BOOLEAN)", dialect));

    [Fact]
    public void ACastOfAnAggregate_UnderDuckDb_IsItsText() =>
        Assert.Equal(["1|[aü😀b]"], Rows("SELECT k, CAST(list(s) AS VARCHAR) FROM t GROUP BY k"));

    // ---- text beside a number (issue #116's list, 2026-12-22) ----

    private const string TextDdl = "CREATE TABLE t (k INT NOT NULL, i INT, s VARCHAR, f DOUBLE, m DECIMAL(4,1), h HUGEINT)";

    /// <summary>The rows of <see cref="TextDdl"/>'s table: text that is a number (one padded, with a leading zero) and
    /// NULL.</summary>
    private static readonly object?[][] TextRows =
    [
        [1, 2, Utf8String.Of("1.5"), 1.5, new Decimal128(15), (Int128)2],
        [2, 2, Utf8String.Of("2"), 2.0, new Decimal128(20), (Int128)3],
        [3, null, null, null, null, null],
        [4, 10, Utf8String.Of(" 010 "), 10.0, new Decimal128(100), (Int128)10],
    ];

    /// <summary>
    /// Under DuckDB's dialect an equality of text and a number casts the text to the number's type, as DuckDB 2.0.1's
    /// binder does (<c>TryBindComparison</c>), so the text reads as a cast reads it (<c>'1.5'</c> is the INTEGER 2,
    /// <c>' 010 '</c> 10): <c>=</c>, <c>&lt;&gt;</c>, <c>IS [NOT] DISTINCT FROM</c>, a simple CASE, an IN list (folded from
    /// its probe), a join's ON, a correlated subquery's equality and a HAVING. Every row is DuckDB 2.0.1's.
    /// </summary>
    [Theory]
    [InlineData("SELECT k, s = i, s <> i, i = s, s = 2, s = f, s = m, s = h FROM t",
        "1|True|False|True|True|True|True|True", "2|True|False|True|True|True|True|False", "3|NULL|NULL|NULL|NULL|NULL|NULL|NULL",
        "4|True|False|True|False|True|True|True")]
    [InlineData("SELECT k, s IS DISTINCT FROM i, s IS NOT DISTINCT FROM h, CASE s WHEN 2 THEN 'two' WHEN 10 THEN 'ten' ELSE 'other' END FROM t",
        "1|False|True|two", "2|False|False|two", "3|False|True|other", "4|False|True|ten")]
    [InlineData("SELECT k, s IN (2, 3), s NOT IN (i, 3), i IN (s, '7'), s IN ('2', 10), 10 IN (s, k) FROM t",
        "1|True|False|True|True|False", "2|True|False|True|True|False", "3|NULL|NULL|NULL|NULL|NULL", "4|False|False|True|True|True")]
    [InlineData("SELECT a.k, b.k FROM t a JOIN t b ON a.s = b.i", "1|1", "1|2", "2|1", "2|2", "4|4")]
    [InlineData("SELECT a.k, b.k FROM t a LEFT JOIN t b ON a.s = b.h", "1|1", "2|1", "3|NULL", "4|4")]
    [InlineData("SELECT i, COUNT(*) FROM t GROUP BY i HAVING MAX(s) = i", "10|1", "2|2")]
    [InlineData("SELECT k FROM t WHERE EXISTS (SELECT 1 FROM t u WHERE u.s = t.k + 1)", "1")]
    public void TextBesideANumber_InAnEquality_IsTheNumber(string sql, params string[] expected) =>
        Assert.Equal(expected, Rows(sql, table: TextRows, ddl: TextDdl));

    /// <summary>A string literal beside a number is cast to the number's type in an order too, as DuckDB binds its
    /// STRING_LITERAL, and so in a BETWEEN (<c>'2.4'</c> is the INTEGER 2, <c>'1.55'</c> the <c>DECIMAL(4,1)</c> 1.6).</summary>
    [Fact]
    public void AStringLiteralBesideANumber_InAnOrder_IsTheNumber() =>
        Assert.Equal(
            ["1|True|True|True|True|True|False", "2|True|True|True|True|False|True", "3|NULL|NULL|NULL|NULL|NULL|NULL", "4|False|False|False|True|False|True"],
            Rows("SELECT k, i < '3', i BETWEEN '1' AND '2.4', '3' > i, f >= '1.5', m <= '1.55', h > '2' FROM t", table: TextRows, ddl: TextDdl));

    /// <summary>Text that is no number raises the cast's error, as in DuckDB (whose message adds <c>when casting from
    /// source column s</c>).</summary>
    [Fact]
    public void TextThatIsNoNumber_InAnEquality_RaisesTheCastsError() =>
        Assert.Equal("Could not convert string 'aü😀b' to INT32", Fails("SELECT k FROM t WHERE s = k").Message);

    /// <summary>
    /// Where DuckDB 2.0.1 refuses text beside a number, so does its dialect: a VARCHAR that is no literal in an order or a
    /// BETWEEN, among a CASE's, a COALESCE's, GREATEST's or a list's values, in arithmetic, and beside an IN subquery's
    /// column. Where DuckDB takes it and DbspNet does not follow, DbspNet refuses too: a set operation's column, which
    /// DuckDB makes a VARCHAR (the number cast to text); JOIN USING, whose merged column DuckDB takes from one side as it
    /// is; NULLIF, which DuckDB compares as <c>=</c> does (SqlDialect's remarks).
    /// </summary>
    [Theory]
    [InlineData("SELECT s < i FROM t")]
    [InlineData("SELECT s >= 1 FROM t")]
    [InlineData("SELECT s BETWEEN 1 AND 3 FROM t")]
    [InlineData("SELECT CASE WHEN k > 0 THEN s ELSE i END FROM t")]
    [InlineData("SELECT CASE WHEN k > 0 THEN s ELSE 5 END FROM t")]
    [InlineData("SELECT COALESCE(s, i) FROM t")]
    [InlineData("SELECT GREATEST(s, 5) FROM t")]
    [InlineData("SELECT [s, i] FROM t")]
    [InlineData("SELECT s + 1 FROM t")]
    [InlineData("SELECT k FROM t WHERE s IN (SELECT i FROM t)")]
    [InlineData("SELECT s FROM t UNION ALL SELECT i FROM t")]
    [InlineData("SELECT * FROM (SELECT s AS n FROM t) a JOIN (SELECT i AS n FROM t) b USING (n)")]
    [InlineData("SELECT NULLIF(s, 2) FROM t")]
    public void TextBesideANumber_ElseUnderDuckDb_IsRefused(string sql) => Assert.NotEmpty(Refusal(sql));

    /// <summary>The other dialects refuse text beside a number unless numeric-string coercion is on (PostgreSQL's
    /// rule).</summary>
    [Theory]
    [InlineData(SqlDialect.Default)]
    [InlineData(SqlDialect.Feldera)]
    public void TextBesideANumber_InTheOtherDialects_IsRefused(SqlDialect dialect)
    {
        Assert.Contains("are not comparable", Refusal("SELECT s = i FROM t", dialect), StringComparison.Ordinal);
        Assert.Contains("are not comparable", Refusal("SELECT k FROM t WHERE i < '3'", dialect), StringComparison.Ordinal);
        Assert.Contains("are not comparable", Refusal("SELECT k FROM t WHERE s IN (1, 2)", dialect), StringComparison.Ordinal);
    }

    // ---- FLOAT (issue #116's list, 2026-12-22) ----

    /// <summary>DuckDB 2.0.1's FLOAT and FLOAT4 are its 4-byte FLOAT, DbspNet's REAL, under its dialect; FLOAT8, DOUBLE and
    /// DOUBLE PRECISION its DOUBLE; FLOAT(p) a REAL for p from 1 to 24 and a DOUBLE from 25 to 53, in every dialect, as in
    /// PostgreSQL. A bare FLOAT stays a DOUBLE PRECISION in the other dialects, as in PostgreSQL and Calcite.</summary>
    [Theory]
    [InlineData("CAST(i AS FLOAT)", SqlDialect.DuckDb, "REAL")]
    [InlineData("CAST(i AS FLOAT4)", SqlDialect.DuckDb, "REAL")]
    [InlineData("CAST(i AS REAL)", SqlDialect.DuckDb, "REAL")]
    [InlineData("i::float", SqlDialect.DuckDb, "REAL")]
    [InlineData("CAST(i AS FLOAT(1))", SqlDialect.DuckDb, "REAL")]
    [InlineData("CAST(i AS FLOAT(24))", SqlDialect.DuckDb, "REAL")]
    [InlineData("CAST(i AS FLOAT(25))", SqlDialect.DuckDb, "DOUBLE PRECISION")]
    [InlineData("CAST(i AS FLOAT(53))", SqlDialect.DuckDb, "DOUBLE PRECISION")]
    [InlineData("CAST(i AS FLOAT8)", SqlDialect.DuckDb, "DOUBLE PRECISION")]
    [InlineData("CAST(i AS DOUBLE)", SqlDialect.DuckDb, "DOUBLE PRECISION")]
    [InlineData("CAST(i AS DOUBLE PRECISION)", SqlDialect.DuckDb, "DOUBLE PRECISION")]
    [InlineData("CAST(i AS FLOAT)", SqlDialect.Default, "DOUBLE PRECISION")]
    [InlineData("CAST(i AS FLOAT)", SqlDialect.Feldera, "DOUBLE PRECISION")]
    [InlineData("CAST(i AS FLOAT4)", SqlDialect.Default, "REAL")]
    [InlineData("CAST(i AS FLOAT8)", SqlDialect.Feldera, "DOUBLE PRECISION")]
    [InlineData("CAST(i AS FLOAT(24))", SqlDialect.Default, "REAL")]
    [InlineData("CAST(i AS FLOAT(25))", SqlDialect.Feldera, "DOUBLE PRECISION")]
    public void FloatTypeNames(string expression, SqlDialect dialect, string type) => Assert.Equal(type, TypeOf(expression, dialect));

    /// <summary>Under DuckDB's dialect a FLOAT holds DuckDB's 4-byte values, a column so declared too.</summary>
    [Fact]
    public void AFloat_UnderDuckDb_HoldsAReal()
    {
        Assert.Equal("0.10000000149011612", One("CAST(CAST(0.1 AS FLOAT) AS DOUBLE)"));
        Assert.Equal("16777216", One("CAST(CAST(16777217 AS FLOAT) AS BIGINT)"));
        Assert.Equal("0.1", One("CAST(CAST(0.1 AS FLOAT) AS VARCHAR)"));
        var program = SqlProgram.Compile(
            ["CREATE TABLE x (a FLOAT, b FLOAT4, c FLOAT8, d FLOAT(10), e FLOAT(40))", "CREATE VIEW v AS SELECT * FROM x"],
            new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
        Assert.Equal(["REAL", "REAL", "DOUBLE PRECISION", "REAL", "DOUBLE PRECISION"], program.Outputs["v"].Schema.Columns.Select(c => c.Type.Name));
    }

    /// <summary>A FLOAT's precision outside 1 to 53 bits is refused with PostgreSQL's and DuckDB's message.</summary>
    [Theory]
    [InlineData("FLOAT(0)", "precision for type float must be at least 1 bit")]
    [InlineData("FLOAT(54)", "precision for type float must be less than 54 bits")]
    public void AFloatsPrecision_OutOfRange_IsRefused(string type, string message) =>
        Assert.Contains(message, Assert.IsType<DbspNet.Sql.Parser.ParseException>(Record.Exception(() => Plan($"SELECT CAST(i AS {type}) FROM t", SqlDialect.DuckDb))).Message, StringComparison.Ordinal);
}
