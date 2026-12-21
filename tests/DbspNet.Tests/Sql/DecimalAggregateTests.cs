// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using Clast.DatabaseDecimal.Values;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// SUM and AVG of a DECIMAL under <see cref="SqlDialect.DuckDb"/> (decided with the user on 2026-12-20): SUM of a
/// <c>DECIMAL(p, s)</c> is a <c>DECIMAL(38, s)</c>, AVG a DOUBLE with DuckDB 2.0.1's digits, which depend on whether
/// DuckDB's optimizer rewrites the AVG to <c>SUM(x) / COUNT(x)</c>; the other dialects keep the argument's type. Every
/// expected value is DuckDB 2.0.1's (its CLI); every value is computed on eight engines (the typed-first query with
/// the linear aggregate and without it, the structural, spine and optimized ones, the batch oracle, a program and a
/// program on two workers), which must agree. The incremental checks against DuckDB are in
/// <c>EndToEnd/DecimalAggregatesDuckDbTests</c>.
/// </summary>
public class DecimalAggregateTests
{
    private const string Ddl = "CREATE TABLE t (g INT NOT NULL, x DECIMAL(9,2) NOT NULL, y DECIMAL(9,2), z DECIMAL(38,0), w DECIMAL(2,1))";

    private const string Max38 = "99999999999999999999999999999999999999";

    /// <summary>The mean of 817.74, 20.66 and 693.55 as DuckDB's <c>avg</c> function gives it: 153195 / (3 · 100).</summary>
    private const string Native = "510.65";

    /// <summary>The same mean as DuckDB's <c>SUM(x) / COUNT(x)</c>: 1531.95 / 3, rounded twice.</summary>
    private const string SumOverCount = "510.65000000000003";

    private enum Engine
    {
        Typed,
        TypedTraced,
        Structural,
        Spine,
        Optimized,
        Batch,
        Program,
        Parallel,
    }

    private static Decimal128 Dec(string text, int precision, int scale) =>
        Clast.DatabaseDecimal.Text.DecimalText.ParseDecimal128(text, Clast.DatabaseDecimal.DecimalType.Numeric(precision, scale));

    /// <summary>A row of <see cref="Ddl"/>'s table, its decimals as text.</summary>
    private static object?[] Row(int g, string x = "0", string? y = null, string? z = null, string? w = null) =>
        [g, Dec(x, 9, 2), y is null ? null : Dec(y, 9, 2), z is null ? null : Dec(z, 38, 0), w is null ? null : Dec(w, 2, 1)];

    /// <summary>Group 1 holds 817.74, 20.66 and 693.55 in <c>x</c> and <c>y</c>, whose mean has other digits as a
    /// <c>SUM(x) / COUNT(x)</c>; group 2 holds 1.00 and a NULL <c>y</c>.</summary>
    private static readonly object?[][] Groups =
    [
        Row(1, "817.74", "817.74"), Row(1, "20.66", "20.66"), Row(1, "693.55", "693.55"), Row(2, "1.00"),
    ];

    private static LogicalPlan Plan(string sql, SqlDialect dialect = SqlDialect.DuckDb) =>
        SqlProgram.Resolve([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect)
            .Views.Single(v => v.ViewName == "v").Query;

    private static string TypeOf(string expression, SqlDialect dialect) =>
        Plan($"SELECT {expression} AS c FROM t", dialect).Schema[0].Type.Name;

    /// <summary>The rows of <paramref name="sql"/> over <paramref name="rows"/>, each as its cells joined by <c>|</c>, in
    /// order, after every engine gave the same; or the one exception every engine raised.</summary>
    private static string[] Rows(string sql, SqlDialect dialect, params object?[][] rows)
    {
        var plan = Plan(sql, dialect);
        var results = new Dictionary<Engine, (string[]? Rows, Exception? Error)>();
        foreach (var engine in Enum.GetValues<Engine>())
        {
            try
            {
                if (Run(sql, plan, engine, dialect, rows) is { } result)
                {
                    results[engine] = (Text(result, plan.Schema), null);
                }
            }
            catch (Exception e) when (Unwrap(e) is ArithmeticException)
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

    private static string[] Rows(string sql, params object?[][] rows) => Rows(sql, SqlDialect.DuckDb, rows);

    private static Exception Unwrap(Exception e) => e is AggregateException { InnerExceptions: [var inner] } ? Unwrap(inner) : e;

    private static string Show(string[]? rows) => rows is null ? "an error" : "[" + string.Join(", ", rows) + "]";

    /// <summary>The engine's rows; null where it does not take the query (a program the parallel compile refuses).</summary>
    private static ZSet<StructuralRow, Z64>? Run(string sql, LogicalPlan plan, Engine engine, SqlDialect dialect, object?[][] rows)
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

                    var ctx = new BatchEvalContext(
                        new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal) { ["t"] = input.Build() },
                        new Dictionary<CteRef, ZSet<StructuralRow, Z64>>());
                    return BatchPlanEvaluator.Evaluate(plan, ctx);
                }

            case Engine.Program:
                {
                    var program = SqlProgram.Compile([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: dialect);
                    program.Table("t").Push(deltas);
                    program.Step();
                    return program.Outputs["v"].CurrentView;
                }

            case Engine.Parallel:
                {
                    if (!SqlProgram.TryCompileParallel([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), 2, out var parallel, dialect: dialect))
                    {
                        return null;
                    }

                    using (parallel)
                    {
                        parallel!.Table("t").Push(deltas);
                        parallel.Step();
                        return parallel.Outputs["v"].CurrentView;
                    }
                }
        }

        var prior = LinearAggregateMode.Enabled;
        LinearAggregateMode.Enabled = engine != Engine.TypedTraced;
        try
        {
            var q = engine switch
            {
                Engine.Typed or Engine.TypedTraced => PlanToCircuit.Compile(plan),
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
        finally
        {
            LinearAggregateMode.Enabled = prior;
        }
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
        Decimal128 m when type is SqlDecimalType dt => DecimalText(m.Mantissa, dt.Scale),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i]))) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static string DecimalText(Int128 mantissa, int scale)
    {
        var digits = Int128.Abs(mantissa).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        return (mantissa < 0 ? "-" : "") + (scale == 0 ? digits : digits[..^scale] + "." + digits[^scale..]);
    }

    private static Exception Fails(string sql, SqlDialect dialect, params object?[][] rows) =>
        Record.Exception(() => Rows(sql, dialect, rows)) ?? throw new Xunit.Sdk.XunitException($"no error for {sql}");

    // ---- types ----

    [Theory]
    [InlineData("SUM(x)", "DECIMAL(38,2)", "DECIMAL(9,2)")]
    [InlineData("SUM(w)", "DECIMAL(38,1)", "DECIMAL(2,1)")]
    [InlineData("SUM(z)", "DECIMAL(38,0)", "DECIMAL(38,0)")]
    [InlineData("SUM(CAST(g AS DECIMAL(4,3)))", "DECIMAL(38,3)", "DECIMAL(4,3)")]
    [InlineData("AVG(x)", "DOUBLE PRECISION", "DECIMAL(9,2)")]
    [InlineData("AVG(z)", "DOUBLE PRECISION", "DECIMAL(38,0)")]
    [InlineData("AVG(x) FILTER (WHERE g > 0)", "DOUBLE PRECISION", "DECIMAL(9,2)")]
    [InlineData("SUM(x) OVER (PARTITION BY g)", "DECIMAL(38,2)", "DECIMAL(9,2)")]
    [InlineData("AVG(w) OVER (PARTITION BY x ORDER BY g)", "DOUBLE PRECISION", "DECIMAL(2,1)")]
    [InlineData("list_sum([x, x])", "DECIMAL(38,2)", "DECIMAL(9,2)")]
    [InlineData("list_avg([w])", "DOUBLE PRECISION", "DECIMAL(2,1)")]
    public void Types_AreDuckDbs_UnderItsDialect(string expression, string duckDb, string others)
    {
        Assert.Equal(duckDb, TypeOf(expression, SqlDialect.DuckDb));
        Assert.Equal(others, TypeOf(expression, SqlDialect.Default));
        Assert.Equal(others, TypeOf(expression, SqlDialect.Feldera));
    }

    // ---- values ----

    [Fact]
    public void SumAndAvg_GiveDuckDbsValues()
    {
        Assert.Equal(["3.5|1.75|1.5"], Rows("SELECT SUM(w), AVG(w), AVG(CAST(g AS DECIMAL(4,0))) FROM t", Row(1, w: "1.5"), Row(2, w: "2.0")));
        Assert.Equal(["3.5|1.7|1"], Rows("SELECT SUM(w), AVG(w), AVG(CAST(g AS DECIMAL(4,0))) FROM t", SqlDialect.Default, Row(1, w: "1.5"), Row(2, w: "2.0")));
    }

    [Fact]
    public void ASum_PastTheArgumentsPrecision_FitsDecimal38()
    {
        Assert.Equal(["19.8"], Rows("SELECT SUM(w) FROM t", Row(1, w: "9.9"), Row(2, w: "9.9")));
        Assert.Equal(["1|19.8", "2|9.9"], Rows("SELECT g, SUM(w) FROM t GROUP BY g", Row(1, w: "9.9"), Row(1, w: "9.9"), Row(2, w: "9.9")));
        Assert.Equal("The result does not fit NUMERIC(2,1).",
            Assert.IsType<OverflowException>(Fails("SELECT SUM(w) FROM t", SqlDialect.Default, Row(1, w: "9.9"), Row(2, w: "9.9"))).Message);
    }

    [Theory]
    [InlineData("SELECT SUM(z) FROM t")]
    [InlineData("SELECT g, SUM(z) FROM t GROUP BY g")]
    [InlineData("SELECT AVG(z) FROM t")]
    [InlineData("SELECT g, AVG(z), SUM(z) FROM t GROUP BY g")]
    [InlineData("SELECT g, SUM(z) OVER (PARTITION BY g) FROM t")]
    [InlineData("SELECT list_sum([z, z]) FROM t")]
    public void ASumOf39Digits_IsDuckDbsOverflow(string sql)
    {
        foreach (var big in new[] { "60000000000000000000000000000000000000", "-60000000000000000000000000000000000000" })
        {
            object?[][] rows = sql.Contains("list_sum", StringComparison.Ordinal)
                ? [Row(1, z: big)]
                : [Row(1, z: big), Row(1, z: big)];
            var e = Assert.IsType<OverflowException>(Fails(sql, SqlDialect.DuckDb, rows));
            Assert.Equal("Overflow in SUM of DECIMAL: the result does not fit in DECIMAL(38)", e.Message);
        }
    }

    /// <summary>DuckDB's <c>avg</c> function checks only the 128-bit range, so a mean of 39-digit sum is a value where its
    /// <c>SUM(x) / COUNT(x)</c> raises; past the 128-bit range both raise DuckDB's HUGEINT overflow.</summary>
    [Fact]
    public void TheNativeMean_ChecksOnlyThe128BitRange()
    {
        var big = "60000000000000000000000000000000000000";
        Assert.Equal(["1|6E+37"], Rows("SELECT g, AVG(z) FROM t GROUP BY g", Row(1, z: big), Row(1, z: big)));
        Assert.Equal(["1|6E+37", "1|6E+37"], Rows("SELECT g, AVG(z) OVER (PARTITION BY g) FROM t", Row(1, z: big), Row(1, z: big)));
        Assert.Equal(["6E+37"], Rows($"SELECT list_avg([z, z]) FROM t", Row(1, z: big)));
        foreach (var sql in new[] { "SELECT g, AVG(z) FROM t GROUP BY g", "SELECT AVG(z) FROM t", "SELECT SUM(z) FROM t" })
        {
            Assert.StartsWith("Overflow in HUGEINT addition",
                Assert.IsType<OverflowException>(Fails(sql, SqlDialect.DuckDb, Row(1, z: Max38), Row(1, z: Max38))).Message);
        }
    }

    /// <summary>Whether a SUM raises depends only on its total, not on the order its rows come in (DuckDB's running sum
    /// raises at the 128-bit range when the first two come first).</summary>
    [Fact]
    public void ASum_DependsOnlyOnItsTotal()
    {
        var rows = new[] { Row(1, z: Max38), Row(2, z: Max38), Row(3, z: "-" + Max38) };
        Assert.Equal([Max38], Rows("SELECT SUM(z) FROM t", rows));
        Assert.Equal([Max38], Rows("SELECT SUM(z) FROM t", [.. rows.Reverse()]));

        // Tick by tick, on each incremental engine: MAX and -MAX first, then MAX.
        foreach (var linear in new[] { true, false })
        {
            var prior = LinearAggregateMode.Enabled;
            LinearAggregateMode.Enabled = linear;
            try
            {
                foreach (var sql in new[] { "SELECT g > 0, SUM(z) FROM t GROUP BY g > 0", "SELECT SUM(z) FROM t" })
                {
                    var plan = Plan(sql);
                    var q = PlanToCircuit.Compile(plan);
                    var all = ZSet<StructuralRow, Z64>.Empty;
                    q.Table("t").Push([(rows[0], 1L), (rows[2], 1L)]);
                    q.Step();
                    all += q.Current;
                    q.Table("t").Push([(rows[1], 1L)]);
                    q.Step();
                    all += q.Current;
                    Assert.EndsWith(Max38, Assert.Single(Text(all, plan.Schema)));
                }
            }
            finally
            {
                LinearAggregateMode.Enabled = prior;
            }
        }
    }

    // ---- AVG's two forms ----

    /// <summary>DuckDB 2.0.1's optimizer rewrites an AVG to <c>SUM(x) / COUNT(x)</c> (<c>AvgRewriteRule</c>), whose
    /// DOUBLE has other digits than its <c>avg</c> function's: always without GROUP BY, with GROUP BY where a SUM or
    /// COUNT of the same argument is beside it or, where the argument is provably not NULL, any COUNT or AVG of a
    /// provably non-NULL value. A FILTER, a window, a correlated subquery and <c>list_avg</c> keep the function.</summary>
    [Theory]
    [InlineData("SELECT AVG(x) FROM t WHERE g = 1", SumOverCount)]
    [InlineData("SELECT AVG(x) FILTER (WHERE g = 1) FROM t", Native)]
    [InlineData("SELECT AVG(CASE WHEN g = 1 THEN x END) FROM t", SumOverCount)]
    [InlineData("SELECT AVG(x), SUM(x) FILTER (WHERE g > 0) FROM t WHERE g = 1", SumOverCount + "|1531.95")]
    [InlineData("SELECT g, AVG(x) FROM t WHERE g = 1 GROUP BY g", "1|" + Native)]
    [InlineData("SELECT g, AVG(x), SUM(x) FROM t WHERE g = 1 GROUP BY g", "1|" + SumOverCount + "|1531.95")]
    [InlineData("SELECT g, AVG(x), COUNT(x) FROM t WHERE g = 1 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(y) FROM t WHERE g = 1 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM t WHERE g = 1 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(x), COUNT(1) FROM t WHERE g = 1 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(x) FROM t WHERE g = 1 GROUP BY g HAVING COUNT(*) > 0", "1|" + SumOverCount)]
    [InlineData("SELECT g, AVG(x), AVG(g) FROM t WHERE g = 1 GROUP BY g", "1|" + SumOverCount + "|1")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE g = 1 AND y > 0 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE (y > 0 OR y < -5) AND g = 1 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE (y > 0 OR g = 2) AND g = 1 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y IS NOT NULL GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0.5 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y >= x GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > g GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y + 1 > 0 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(x), COUNT(NULL) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|0")]
    [InlineData("SELECT g, AVG(x), COUNT(y) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(x), AVG(y) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|" + Native)]
    [InlineData("SELECT g, AVG(x), AVG(x * 1) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|" + Native)]
    [InlineData("SELECT g, AVG(x), COUNT(*) FILTER (WHERE x > 0) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(x), SUM(x + 0) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|1531.95")]
    [InlineData("SELECT g, AVG(x), COUNT(DISTINCT g) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|1")]
    [InlineData("SELECT g, AVG(x), MAX(x) FROM t WHERE g = 1 GROUP BY g", "1|" + Native + "|817.74")]
    [InlineData("SELECT g, AVG(v), COUNT(*) FROM (SELECT g, x + 0 AS v FROM t WHERE g = 1) s GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(v), COUNT(*) FROM (SELECT g, x AS v FROM t WHERE g = 1) s GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("WITH s AS (SELECT g, x FROM t) SELECT g, AVG(x), COUNT(*) FROM s WHERE g = 1 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("WITH s AS (SELECT g, x + 0 AS x FROM t) SELECT g, AVG(x), COUNT(*) FROM s WHERE g = 1 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT a.g, AVG(b.x), COUNT(*) FROM t a JOIN t b ON a.g = b.g WHERE a.g = 1 GROUP BY a.g", "1|" + SumOverCount + "|9")]
    [InlineData("SELECT a.g, AVG(b.x), COUNT(*) FROM t a LEFT JOIN t b ON a.g = b.g WHERE a.g = 1 GROUP BY a.g", "1|" + Native + "|9")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a LEFT JOIN t b ON a.g = b.g WHERE a.g = 1 GROUP BY a.g", "1|" + SumOverCount + "|9")]
    [InlineData("SELECT b.g, AVG(b.x), COUNT(*) FROM t a RIGHT JOIN t b ON a.g = b.g WHERE b.g = 1 GROUP BY b.g", "1|" + SumOverCount + "|9")]
    [InlineData("SELECT a.g, AVG(b.x), COUNT(*) FROM t a, t b WHERE a.g = b.g AND a.g = 1 GROUP BY a.g", "1|" + Native + "|9")]
    [InlineData("SELECT a.g, (SELECT AVG(x) FROM t b WHERE b.g = a.g) FROM t a WHERE a.g = 1 AND a.x > 700", "1|" + Native)]
    [InlineData("SELECT a.g, (SELECT AVG(x) FROM t b WHERE b.g <= a.g AND b.g = 1) FROM t a WHERE a.g = 2", "2|" + Native)]
    [InlineData("SELECT AVG(x) FILTER (WHERE g = 1), AVG(CASE WHEN g = 1 THEN x END) FROM t", Native + "|" + SumOverCount)]
    [InlineData("SELECT g, (SELECT AVG(x) FROM t WHERE g = 1) FROM t WHERE g = 2", "2|" + SumOverCount)]
    [InlineData("SELECT list_avg(LIST(x)) FROM t WHERE g = 1", Native)]
    public void AnAverage_IsComputedAsDuckDbComputesItThere(string sql, string expected)
    {
        var rows = Rows(sql, Groups);
        Assert.Equal(expected, Assert.Single(rows));
    }

    /// <summary>
    /// The proofs DuckDB 2.0.1's <c>NotNullExpressionAnalyzer</c> makes and does not make, after its expression
    /// rewriter, through filters, joins and subqueries (after the inversion review of 2026-12-20): a BETWEEN, a cast the
    /// rewriter cannot move onto the constant (a DOUBLE, a constant the column's type does not hold, a narrowing) and
    /// <c>NOT (y IS NULL)</c> prove nothing; a NOT of a comparison, of NOT, and of an OR do; a comparison join (an
    /// inequality too), an inner join's condition on one side, IN, NOT IN, and EXISTS or a scalar subquery correlated by
    /// equalities of columns pass a proof on; a join on other conditions, a subquery correlated otherwise, a scalar
    /// subquery of a count and an uncorrelated one do not; a constant DuckDB folds is not NULL. Each expected row is
    /// DuckDB's (its CLI), whose double has the last digit of the formula it chose.
    /// </summary>
    [Theory]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y BETWEEN 0 AND 1000 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y NOT BETWEEN 1000 AND 2000 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0.5e0 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0.001 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE CAST(y AS INTEGER) > 0 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y < 10000000 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y < 1000 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > CAST(0 AS DECIMAL(10,4)) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE NOT (y <= 0) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE NOT (y <= 0 OR g <= 0) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE NOT (y <= 0 AND g <= 0) GROUP BY g", "1|" + Native + "|3;2|NULL|1")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE NOT NOT (y > 0) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE NOT (y IS NULL) GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE (y > 0) = true GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > CAST(g AS DECIMAL(8,0)) GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > CAST(g AS DECIMAL(7,0)) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM t WHERE y NOT IN (SELECT x + 1000 FROM t) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT a.g, AVG(b.y), COUNT(*) FROM t a JOIN t b ON a.g = b.g AND b.y > 0 GROUP BY a.g", "1|" + SumOverCount + "|9")]
    [InlineData("SELECT a.g, AVG(a.y), COUNT(*) FROM t a LEFT JOIN t b ON a.g = b.g AND a.y > 0 GROUP BY a.g", "1|" + Native + "|9;2|NULL|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a JOIN t b ON a.g <= b.g AND a.g >= b.g GROUP BY a.g", "1|" + SumOverCount + "|9;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a JOIN t b ON a.g <> b.g + 5 GROUP BY a.g", "1|" + SumOverCount + "|12;2|1|4")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a JOIN t b ON a.g + b.g > 2 GROUP BY a.g", "1|" + Native + "|3;2|1|4")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM t WHERE g IN (SELECT g FROM t WHERE g = 1) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM t WHERE g NOT IN (SELECT g + 10 FROM t) GROUP BY g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE EXISTS (SELECT 1 FROM t b WHERE b.g = a.g AND b.y > 0) GROUP BY a.g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE EXISTS (SELECT 1 FROM t b WHERE b.g = a.g + 0) GROUP BY a.g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE NOT EXISTS (SELECT 1 FROM t b WHERE b.g = a.g + 10) GROUP BY a.g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE NOT EXISTS (SELECT 1 FROM t b WHERE b.g = a.g AND b.y < 0) GROUP BY a.g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE COALESCE((SELECT MAX(b.y) FROM t b WHERE b.g = a.g), 0) >= 0 GROUP BY a.g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE (SELECT COUNT(*) FROM t b WHERE b.g = a.g) > 0 GROUP BY a.g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE COALESCE((SELECT MAX(b.y) FROM t b), 0) >= 0 GROUP BY a.g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT g, AVG(-0.1), COUNT(*) FROM t GROUP BY g", "1|-0.09999999999999999|3;2|-0.1|1")]
    [InlineData("SELECT g, AVG(CAST(0.1 AS DECIMAL(10,2))), COUNT(*) FROM t GROUP BY g", "1|0.09999999999999999|3;2|0.1|1")]
    [InlineData("SELECT g, AVG(y), COUNT(1 + 1) FROM t WHERE y > 0 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(x), COUNT(CAST(NULL AS INT)) FROM t GROUP BY g", "1|" + Native + "|0;2|1|0")]
    public void AnAverage_IsProvedAsDuckDbProvesIt(string sql, string expected) =>
        Assert.Equal(expected.Split(';'), Rows(sql, Groups));

    /// <summary>
    /// The review of 55fc1c3 (2026-12-21), each expected row DuckDB 2.0.1's on <see cref="Groups"/>: a cast of another
    /// type family on a filter's side fails nothing and proves nothing; a cast written on the other side keeps the
    /// proof; a correlated NOT EXISTS, NOT IN, or a subquery whose aggregate reads the outer values, beside a selection
    /// of the outer rows, proves nothing (DuckDB keeps its delim join as a CTE), and without one passes the proof on, as
    /// an EXISTS does; two aggregates that differ in their AVG decision, separator or order are not shared; the rewriter
    /// shapes of DuckDB's that move a negation, fold constants and CASE, read IS TRUE, GREATEST of one value and IS
    /// DISTINCT FROM NULL; the WHERE's other conjuncts beside an uncorrelated subquery.
    /// </summary>
    [Theory]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM t WHERE CAST(y AS VARCHAR) > '0' GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE CAST(y AS VARCHAR) > '0' GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0 AND CAST(g AS VARCHAR) <> 'z' GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM t GROUP BY g HAVING CAST(g AS VARCHAR) > '0'", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.y), COUNT(*) FROM t a JOIN t b ON a.g = b.g AND CAST(a.y AS VARCHAR) > '0' GROUP BY a.g", "1|" + Native + "|9")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > CAST(g AS DECIMAL(9,2)) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE CAST(x + 1 AS DECIMAL(9,2)) > y GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y <> CAST(g AS DECIMAL(9,2)) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(CAST(y AS DECIMAL(38,10))), COUNT(*) FROM t WHERE CAST(y AS DECIMAL(38,10)) > CAST(g AS DECIMAL(38,0)) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(CAST(y AS DECIMAL(38,10))), COUNT(*) FROM t WHERE CAST(y AS DECIMAL(38,10)) > CAST(g AS DECIMAL(30,0)) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(CAST(y AS DECIMAL(38,2))), COUNT(*) FROM t WHERE CAST(y AS DECIMAL(38,2)) > 1.00 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE CAST(y AS DECIMAL(38,2)) > 1.00 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE NOT EXISTS (SELECT 1 FROM t b WHERE b.g = a.g AND b.y < 0) AND a.x > 0 GROUP BY a.g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE a.g = a.g AND NOT EXISTS (SELECT 1 FROM t b WHERE b.g = a.g AND b.y < 0) GROUP BY a.g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE a.x > 0 AND a.g NOT IN (SELECT b.g + 5 FROM t b WHERE b.x = a.x) GROUP BY a.g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE a.g NOT IN (SELECT b.g + 5 FROM t b WHERE b.x = a.x) GROUP BY a.g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE a.x > 0 AND COALESCE((SELECT MAX(b.y) FROM t b WHERE b.g = a.g), 0) >= 0 GROUP BY a.g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM (SELECT a.*, (SELECT MAX(b.y) FROM t b WHERE b.g = a.g) AS m FROM t a WHERE a.x > 0) s GROUP BY g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM (SELECT a.*, (SELECT MAX(b.y) FROM t b WHERE b.g = a.g) AS m FROM t a) s GROUP BY g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE a.x > 0 AND a.g >= COALESCE((SELECT b.g FROM t b WHERE b.g = a.g AND b.y IS NULL), 0) GROUP BY a.g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE EXISTS (SELECT 1 FROM t b WHERE b.g = a.g AND b.y > 0) AND a.x > 0 GROUP BY a.g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM t a WHERE a.x > 0 AND EXISTS (SELECT 1 FROM t b WHERE b.g = a.g GROUP BY b.y) GROUP BY a.g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT 1 AS w, g, AVG(y), COUNT(*) FROM t WHERE y BETWEEN 0 AND 1000 GROUP BY g UNION ALL SELECT 2, g, AVG(y), COUNT(*) FROM t WHERE y >= 0 AND y <= 1000 GROUP BY g", "1|1|" + Native + "|3;2|1|" + SumOverCount + "|3")]
    [InlineData("SELECT 1 AS w, g, STRING_AGG(CAST(x AS VARCHAR), ',' ORDER BY x) FROM t GROUP BY g UNION ALL SELECT 2, g, STRING_AGG(CAST(x AS VARCHAR), '-' ORDER BY x) FROM t GROUP BY g", "1|1|20.66,693.55,817.74;1|2|1.00;2|1|20.66-693.55-817.74;2|2|1.00")]
    [InlineData("SELECT 1 AS w, g, STRING_AGG(CAST(x AS VARCHAR), ',' ORDER BY x) FROM t GROUP BY g UNION ALL SELECT 2, g, STRING_AGG(CAST(x AS VARCHAR), ',' ORDER BY x DESC) FROM t GROUP BY g", "1|1|20.66,693.55,817.74;1|2|1.00;2|1|817.74,693.55,20.66;2|2|1.00")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE -y < 0 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE -(-y) > 1 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE 0 > -y GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE -y < 0.001 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y IS DISTINCT FROM NULL GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y + 0 IS DISTINCT FROM NULL GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE (y > 0) IS TRUE GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE (y > 0) IS NOT FALSE GROUP BY g", "1|" + Native + "|3;2|NULL|1")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE (y <= 0) IS FALSE GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE COALESCE(y > 0, false) GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE NOT (y <= 0 AND NULL) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM (SELECT a.*, (SELECT MAX(b.y) FROM t b WHERE b.g = a.g) AS m FROM t a) s WHERE x > 0 GROUP BY g", "1|" + Native + "|3;2|1|1")]
    [InlineData("SELECT g, AVG(x), COUNT(*) FROM (SELECT a.*, (SELECT MAX(b.y) FROM t b WHERE b.g = a.g) AS m FROM t a) s WHERE g = g GROUP BY g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, (SELECT MAX(b.y) FROM t b WHERE b.g = a.g) AS m FROM t a) s WHERE y > 0 AND m > 0 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT a.g, AVG(a.x), COUNT(*) FROM (SELECT * FROM t WHERE NOT EXISTS (SELECT 1 FROM t b WHERE b.g = t.g AND b.y < 0)) a WHERE a.x > 0 GROUP BY a.g", "1|" + SumOverCount + "|3;2|1|1")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE false = (y <= 0) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0 OR false GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0 OR NULL GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE (y > 0 OR NULL) OR g = 5 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE CASE WHEN true THEN y > 0 END GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE CASE WHEN g > 0 THEN y > 0 END GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE GREATEST(y, y) > 0 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE GREATEST(y, x) > 0 GROUP BY g", "1|" + Native + "|3;2|NULL|1")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE NOT (y <= 0.5 OR g IS NULL) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0 AND EXISTS (SELECT 1 FROM t) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM t WHERE y > 0 AND g > (SELECT MIN(g) - 1 FROM t) GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT * FROM t WHERE y > 0) s WHERE g > (SELECT MIN(g) - 1 FROM t) GROUP BY g", "1|" + Native + "|3")]
    public void AnAverage_IsDecidedAsDuckDbDecidesIt_AfterTheReviewOf55fc1c3(string sql, string expected) =>
        Assert.Equal(expected.Split(';'), Rows(sql, Groups));

    /// <summary>
    /// The review of de325f2 (2026-12-21), each expected row DuckDB 2.0.1's on <see cref="Groups"/>: a filter of the outer
    /// columns above a select list's correlated subquery whose delim join DuckDB keeps anyway (an EXISTS beside a selection
    /// of the outer rows, a count) is pushed into the join's outer side by DuckDB's planner before it decides, so it proves
    /// nothing (it proved the column before).
    /// </summary>
    [Theory]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, (EXISTS (SELECT 1 FROM t b WHERE b.g = a.g)) AS m FROM t a WHERE a.x > 0) s WHERE y > 0 GROUP BY g")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, (NOT EXISTS (SELECT 1 FROM t b WHERE b.g = a.g)) AS m FROM t a WHERE a.x > 0) s WHERE y > 0 GROUP BY g")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, ((SELECT COUNT(*) FROM t b WHERE b.g = a.g) >= 0) AS m FROM t a) s WHERE y > 0 GROUP BY g")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, ((SELECT COUNT(*) FROM t b WHERE b.g = a.g) >= 0) AS m FROM t a WHERE a.x > 0) s WHERE y > 0 GROUP BY g")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, ((SELECT COUNT(*) FROM t b WHERE b.g = a.g) >= 0) AS m FROM t a) s WHERE y > 0 AND m IS NOT NULL GROUP BY g")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, (a.y >= (SELECT MAX(b.y) FROM t b WHERE b.g = a.g)) AS m FROM t a WHERE a.x > 0) s WHERE y > 0 GROUP BY g")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, (EXISTS (SELECT 1 FROM t b WHERE b.g = a.g)) AS m FROM t a) s WHERE y > 0 GROUP BY g")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, ((SELECT COUNT(*) FROM t b WHERE b.g = a.g) >= 0) AS m FROM t a) s WHERE y > 0 AND g = g GROUP BY g")]
    [InlineData("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, ((SELECT COUNT(*) FROM t b WHERE b.g = a.g) >= 0) AS m FROM t a) s WHERE y = x GROUP BY g")]
    public void AFilterPushedIntoAKeptDelimJoin_ProvesNothing(string sql) =>
        Assert.Equal(["1|" + Native + "|3"], Rows(sql, Groups));

    /// <summary>An equality of two columns pushed into a delim join DuckDB keeps only where it is selected does not
    /// select, so DuckDB removes the join and the equality proves (DuckDB 2.0.1's row on <see cref="Groups"/>).</summary>
    [Fact]
    public void AnEqualityPushedIntoADelimJoinKeptIfSelected_Proves() =>
        Assert.Equal(
            ["1|" + SumOverCount + "|3"],
            Rows("SELECT g, AVG(y), COUNT(*) FROM (SELECT a.*, (SELECT MAX(b.y) FROM t b WHERE b.g = a.g) AS m FROM t a) s WHERE y = x GROUP BY g", Groups));

    /// <summary>At 38 digits the comparison's type narrows the digits before the point, as DuckDB's does, so its cast of
    /// the column does not move onto the constant: <c>z &gt; 1.000</c> of a <c>DECIMAL(38,2)</c> proves nothing, <c>z &gt;
    /// 1.00</c> does (2026-12-21, each DuckDB 2.0.1's).</summary>
    [Theory]
    [InlineData("SELECT g, AVG(z), COUNT(*) FROM w WHERE z > 1.000 GROUP BY g", "1|" + Native + "|3")]
    [InlineData("SELECT g, AVG(z), COUNT(*) FROM w WHERE z > 1.00 GROUP BY g", "1|" + SumOverCount + "|3")]
    [InlineData("SELECT g, AVG(z), COUNT(*) FROM w WHERE z > 1 GROUP BY g", "1|" + SumOverCount + "|3")]
    public void ADecimalOf38Digits_IsProvedAsDuckDbProvesIt(string sql, string expected)
    {
        string[] program = ["CREATE TABLE w (g INT NOT NULL, z DECIMAL(38,2))", "CREATE VIEW v AS " + sql];
        var serial = SqlProgram.Compile(program, new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
        serial.Table("w").Push(
        [
            ([1, Dec("817.74", 38, 2)], 1L), ([1, Dec("20.66", 38, 2)], 1L), ([1, Dec("693.55", 38, 2)], 1L), ([2, null], 1L),
        ]);
        serial.Step();
        Assert.Equal([expected], Text(serial.Outputs["v"].CurrentView, serial.Outputs["v"].Schema));
    }

    /// <summary>The typed compile takes a DECIMAL's DOUBLE mean and DECIMAL(38, s) sum itself, with the linear aggregate
    /// and without it, in a GROUP BY and in a window, rather than leaving them to the structural one.</summary>
    [Theory]
    [InlineData("SELECT g, AVG(x), SUM(y), AVG(y) FROM t GROUP BY g", true, "LinearAggregateOp")]
    [InlineData("SELECT g, AVG(x), SUM(y), AVG(y) FROM t GROUP BY g", false, "IncrementalAggregateOp")]
    [InlineData("SELECT AVG(x), SUM(y), AVG(y) FROM t", true, "LinearAggregateOp")]
    [InlineData("SELECT g, AVG(x) OVER (PARTITION BY g), SUM(y) OVER (PARTITION BY g) FROM t", true, "PartitionedWindowAggregateOp")]
    public void TheTypedCompile_TakesTheDecimalAggregates(string sql, bool linear, string op)
    {
        var prior = LinearAggregateMode.Enabled;
        LinearAggregateMode.Enabled = linear;
        try
        {
            var q = PlanToCircuit.Compile(Plan(sql));
            var aggregates = q.Circuit.Operators.Select(o => o.GetType())
                .Where(t => t.Name.Contains("Aggregate", StringComparison.Ordinal) && t.Name.StartsWith(op, StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(aggregates);
            Assert.All(aggregates, t => Assert.NotEqual(typeof(StructuralRow), t.GetGenericArguments()[1]));
        }
        finally
        {
            LinearAggregateMode.Enabled = prior;
        }
    }

    /// <summary>A view's column is proved not NULL by looking into the view, as DuckDB does: a column a WHERE in it
    /// compares is, one computed in it is not.</summary>
    [Fact]
    public void AViewsColumn_IsProvedNotNullInTheView()
    {
        string[] sql =
        [
            Ddl,
            "CREATE VIEW vy AS SELECT g, y FROM t WHERE y > 0",
            "CREATE VIEW vx AS SELECT g, x + 0 AS x FROM t",
            "CREATE VIEW v1 AS SELECT g, AVG(y) AS a, COUNT(*) AS n FROM vy GROUP BY g",
            "CREATE VIEW v2 AS SELECT g, AVG(x) AS a, COUNT(*) AS n FROM vx WHERE g = 1 GROUP BY g",
        ];
        var outputs = new HashSet<string>(["v1", "v2"]);
        var serial = SqlProgram.Compile(sql, outputs, dialect: SqlDialect.DuckDb);
        serial.Table("t").Push([.. Groups.Select(r => (r, 1L))]);
        serial.Step();
        Assert.Equal(["1|" + SumOverCount + "|3"], Text(serial.Outputs["v1"].CurrentView, serial.Outputs["v1"].Schema));
        Assert.Equal(["1|" + Native + "|3"], Text(serial.Outputs["v2"].CurrentView, serial.Outputs["v2"].Schema));
        Assert.True(SqlProgram.TryCompileParallel(sql, outputs, 2, out var parallel, dialect: SqlDialect.DuckDb));
        using (parallel)
        {
            parallel!.Table("t").Push([.. Groups.Select(r => (r, 1L))]);
            parallel.Step();
            Assert.Equal(["1|" + SumOverCount + "|3"], Text(parallel.Outputs["v1"].CurrentView, serial.Outputs["v1"].Schema));
            Assert.Equal(["1|" + Native + "|3"], Text(parallel.Outputs["v2"].CurrentView, serial.Outputs["v2"].Schema));
        }
    }

    /// <summary>A group of more than eight rows, whose state the structural aggregate keeps rather than refolds, on
    /// every engine and, tick by tick (a row added, one deleted), on the incremental ones.</summary>
    [Fact]
    public void AGroupOfManyRows_HasDuckDbsMean()
    {
        var rows = Enumerable.Range(0, 20).Select(i => Row(1, ((1000 + (i * 7)) / 100m).ToString("0.00", CultureInfo.InvariantCulture), i.ToString(CultureInfo.InvariantCulture))).ToArray();
        Assert.Equal(["1|10.665|0.00"], Rows("SELECT g, AVG(x), MIN(y) FROM t GROUP BY g", rows));
        Assert.Equal(["10.665000000000001|0.00"], Rows("SELECT AVG(x), MIN(y) FROM t", rows));

        var plan = Plan("SELECT g, AVG(x), MIN(y) FROM t GROUP BY g");
        foreach (var options in new[] { null, new CompileOptions { ShareArrangements = true }, new CompileOptions { TraceFamily = TraceFamily.Spine } })
        {
            var q = PlanToCircuit.Compile(plan, options: options);
            var all = ZSet<StructuralRow, Z64>.Empty;
            foreach (var tick in new (object?[] Row, long Weight)[][] { [.. rows.Select(r => (r, 1L))], [(Row(1, "50.00", "3"), 1L)], [(rows[0], -1L)] })
            {
                q.Table("t").Push(tick);
                q.Step();
                all += q.Current;
            }

            Assert.Equal(["1|12.665|1.00"], Text(all, plan.Schema));
        }
    }

    /// <summary>A FULL JOIN keeps neither side's NOT NULL.</summary>
    [Fact]
    public void AFullJoin_ProvesNothingNotNull()
    {
        Assert.Equal(["1|" + Native + "|9", "2|1|1"],
            Rows("SELECT b.g, AVG(b.x), COUNT(*) FROM t a FULL JOIN t b ON a.g = b.g GROUP BY b.g", Groups));
        Assert.Equal(["1|" + Native + "|9", "2|1|1"],
            Rows("SELECT a.g, AVG(a.x), COUNT(*) FROM t a FULL JOIN t b ON a.g = b.g GROUP BY a.g", Groups));
    }

    /// <summary>A FILTER on a sibling keeps it from counting: <c>COUNT(*) FILTER</c> and <c>SUM(x) FILTER</c> are not the
    /// <c>COUNT(*)</c> and <c>SUM(x)</c> DuckDB matches.</summary>
    [Fact]
    public void AFilteredSibling_DoesNotCount() =>
        Assert.Equal(["1|" + Native + "|3|1531.95"],
            Rows("SELECT g, AVG(x), COUNT(*) FILTER (WHERE g > 0), SUM(x) FILTER (WHERE g > 0) FROM t WHERE g = 1 GROUP BY g", Groups));

    [Fact]
    public void AWindowAverage_IsTheNativeMean() =>
        Assert.Equal(["1|20.66|" + Native, "1|693.55|" + Native, "1|817.74|" + Native, "2|1.00|1"],
            Rows("SELECT g, x, AVG(x) OVER (PARTITION BY g) FROM t", Groups));

    /// <summary>Both forms of a mean are the same in the other dialects (a DECIMAL, truncated).</summary>
    [Fact]
    public void OtherDialects_KeepTheDecimalMean()
    {
        foreach (var dialect in new[] { SqlDialect.Default, SqlDialect.Feldera })
        {
            Assert.Equal(["510.65"], Rows("SELECT AVG(x) FROM t WHERE g = 1", dialect, Groups));
            Assert.Equal(["1|510.65", "2|1.00"], Rows("SELECT g, AVG(x) FROM t GROUP BY g", dialect, Groups));
        }
    }

    // ---- loops and steps ----

    /// <summary>A loop's aggregates are the structural ones: a decimal sum in rounds past the argument's precision is
    /// a DECIMAL(38, s), its mean DuckDB's.</summary>
    [Fact]
    public void ALoop_SumsDecimalsAsDuckDb()
    {
        var sql = """
            WITH MUTUALLY RECURSIVE
              r (n INT, s DECIMAL(38,1)) AS (
                SELECT 0, SUM(w) FROM t
                UNION
                SELECT n + 1, SUM(s) * 3 FROM r WHERE n < 3 GROUP BY n)
            SELECT n, s, AVG(s) OVER () FROM r
            """;
        Assert.Equal("DECIMAL(38,1)", Plan(sql).Schema[1].Type.Name);
        Assert.Equal(["0|19.8|198", "1|59.4|198", "2|178.2|198", "3|534.6|198"],
            Rows(sql, Row(1, w: "9.9"), Row(2, w: "9.9")));
    }

    /// <summary>An incremental mean folds its rows in and out, tick by tick, and gives the mean of the rows left as
    /// DuckDB computes it from scratch.</summary>
    [Fact]
    public void AMean_AfterRetractions_IsTheMeanOfTheRowsLeft()
    {
        foreach (var linear in new[] { true, false })
        {
            var prior = LinearAggregateMode.Enabled;
            LinearAggregateMode.Enabled = linear;
            try
            {
                var plan = Plan("SELECT g, AVG(x), SUM(x), AVG(y) FROM t GROUP BY g");
                var q = PlanToCircuit.Compile(plan);
                var all = ZSet<StructuralRow, Z64>.Empty;
                q.Table("t").Push([.. Groups.Select(r => (r, 1L)), (Row(1, "0.01", "0.01"), 1L)]);
                q.Step();
                all += q.Current;
                q.Table("t").Push([(Row(1, "0.01", "0.01"), -1L)]);
                q.Step();
                all += q.Current;
                Assert.Equal(["1|" + SumOverCount + "|1531.95|" + Native, "2|1|1.00|NULL"], Text(all, plan.Schema));
            }
            finally
            {
                LinearAggregateMode.Enabled = prior;
            }
        }
    }
}
