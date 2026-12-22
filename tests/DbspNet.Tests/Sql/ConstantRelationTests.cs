// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// Constant relations (<see cref="ValuesPlan"/>): <c>VALUES</c>, a SELECT without FROM and an UNNEST alone in
/// FROM, with DuckDB 2.0.1's results. Their rows come on the first step and never again; they join tables that
/// change, read a scalar subquery, start recursive loops (the base of a WITH RECURSIVE, the round counter of a
/// WITH MUTUALLY RECURSIVE), agree with the batch oracle and run in a program; a parallel compile refuses them.
/// </summary>
public class ConstantRelationTests
{
    private static readonly string[] Ddl =
    [
        "CREATE TABLE t (g INT NOT NULL, s VARCHAR)",
        "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
        "CREATE TABLE w (values INT NOT NULL)",
    ];

    private static LogicalPlan Plan(string sql)
    {
        var resolver = new Resolver(new Catalog());
        foreach (var ddl in Ddl)
        {
            resolver.Resolve(Parser.ParseStatement(ddl));
        }

        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query;
    }

    private static CompiledQuery Compile(string sql, bool structural) =>
        PlanToCircuit.Compile(Plan(sql), options: new CompileOptions { ShareArrangements = structural });

    /// <summary>A Z-set as text: each row's cells joined by <c>|</c> (integers as integers), and its weight
    /// when it is not one.</summary>
    private static string[] Rows(ZSet<StructuralRow, Z64> z) =>
    [
        .. z.Select(kv => string.Join("|", Enumerable.Range(0, kv.Key.Count).Select(i => Cell(kv.Key[i])))
            + (kv.Value.Value == 1 ? "" : $" x{kv.Value.Value}"))
            .Order(StringComparer.Ordinal),
    ];

    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>A query of constants and its rows, as DuckDB 2.0.1 gives them.</summary>
    public static TheoryData<string, string[]> FirstStep => new()
    {
        { "SELECT 1 AS a, 'x' AS b", ["1|x"] },
        { "SELECT 1 + 2 AS a WHERE 1 < 2", ["3"] },
        { "SELECT 1 AS a WHERE false", [] },
        { "SELECT count(*) AS n", ["1"] },
        { "SELECT * FROM (VALUES (1, 'a'), (2, NULL), (1, 'a')) AS v(n, s)", ["1|a x2", "2|NULL"] },
        { "VALUES (3), (1)", ["1", "3"] },
        { "SELECT a, col1 FROM (VALUES (1, 2)) t(a)", ["1|2"] },
        { "SELECT sum(x) FROM (VALUES (1), (2)) v(x)", ["3"] },
        { "SELECT x FROM UNNEST([1, 2, 2]) AS u(x)", ["1", "2 x2"] },
        { "SELECT unnest([1, NULL]) AS e", ["1", "NULL"] },
        { "SELECT * FROM (SELECT unnest([3, 4]) AS c) AS t", ["3", "4"] },
        { "SELECT 7 UNION ALL VALUES (7), (8)", ["7 x2", "8"] },
        { "WITH RECURSIVE r AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM r WHERE n < 5) SELECT n FROM r", ["1", "2", "3", "4", "5"] },
        // Logicanet's round counter (step 5d): empty at the start, 0 in the first iteration, then one more each.
        {
            "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 3) " +
            "c (n INT) AS (SELECT 0 WHERE NOT EXISTS (SELECT 1 FROM c) UNION ALL SELECT n + 1 FROM c) SELECT n FROM c",
            ["2"]
        },
    };

    [Theory]
    [MemberData(nameof(FirstStep))]
    public void Constants_OnTheFirstStep_AndNeverAgain(string sql, string[] expected)
    {
        foreach (var structural in new[] { false, true })
        {
            var q = Compile(sql, structural);
            q.Step();
            Assert.Equal(expected, Rows(q.Current));
            q.Step();
            Assert.Empty(q.Current);
        }
    }

    [Fact]
    public void Values_TakeTheRowsCommonType_AndDuckDbsColumnNames()
    {
        var plan = Plan("SELECT * FROM (VALUES (1, NULL), (2.5, 'b')) AS v");
        Assert.Equal(["col0", "col1"], plan.Schema.Columns.Select(c => c.Name));
        Assert.StartsWith("DECIMAL", plan.Schema[0].Type.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("VARCHAR", plan.Schema[1].Type.Name, ignoreCase: true);

        var q = PlanToCircuit.Compile(Plan("SELECT col0 FROM (VALUES (1), (2.5)) WHERE col0 > 2"));
        q.Step();
        Assert.Single(q.Current);

        // 1 and 1.0 are one value of the common type, as in DuckDB.
        var distinct = PlanToCircuit.Compile(Plan("SELECT DISTINCT col0 FROM (VALUES (1), (1.0), (2))"));
        distinct.Step();
        Assert.Equal(2, distinct.Current.Count);

        // VALUES stays a name where it is not a query.
        Assert.Equal("values", Plan("SELECT values FROM w").Schema[0].Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Joined_WithATableThatChanges(bool structural)
    {
        var q = Compile("SELECT t.g, v.name FROM t JOIN (VALUES (1, 'one'), (2, 'two'), (2, 'zwei')) AS v(k, name) ON t.g = v.k", structural);
        q.Table("t").Insert(1, "a");
        q.Table("t").Insert(3, "c");
        q.Step();
        Assert.Equal(["1|one"], Rows(q.Current));

        q.Table("t").Insert(2, "b");
        q.Step();
        Assert.Equal(["2|two", "2|zwei"], Rows(q.Current));

        q.Table("t").Delete(1, "a");
        q.Step();
        Assert.Equal(["1|one x-1"], Rows(q.Current));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BesideATable_ASubqueryOverIt_AndALeftJoinFromIt(bool structural)
    {
        var union = Compile("SELECT g FROM t UNION ALL SELECT 7", structural);
        var count = Compile("SELECT (SELECT COUNT(*) FROM t) AS n, 'x' AS s", structural);
        var left = Compile("SELECT c.x, COUNT(t.g) FROM (SELECT unnest([0, 1, 2]) AS x) AS c LEFT JOIN t ON t.g = c.x GROUP BY c.x", structural);
        var queries = new[] { union, count, left };
        foreach (var q in queries)
        {
            q.Step();
        }

        Assert.Equal(["7"], Rows(union.Current));
        Assert.Equal(["0|x"], Rows(count.Current));
        Assert.Equal(["0|0", "1|0", "2|0"], Rows(left.Current));

        foreach (var q in queries)
        {
            q.Table("t").Insert(7, "a");
            q.Table("t").Insert(1, "b");
            q.Step();
        }

        Assert.Equal(["1", "7"], Rows(union.Current));
        Assert.Equal(["0|x x-1", "2|x"], Rows(count.Current));
        Assert.Equal(["1|0 x-1", "1|1"], Rows(left.Current));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheBaseOfALoop(bool structural)
    {
        var q = Compile("WITH RECURSIVE r AS (SELECT 1 AS n UNION SELECT e.dst FROM r JOIN edges e ON e.src = r.n) SELECT n FROM r", structural);
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(4, 5);
        q.Step();
        Assert.Equal(["1", "2", "3"], Rows(q.Current));

        q.Table("edges").Delete(1, 2);
        q.Table("edges").Insert(1, 4);
        q.Step();
        Assert.Equal(["2 x-1", "3 x-1", "4", "5"], Rows(q.Current));
    }

    [Fact]
    public void TheBatchOracle_GivesTheSameRows()
    {
        var plan = Plan(
            "SELECT v.k, COUNT(t.g), MIN(t.s) FROM (VALUES (1), (2), (3)) AS v(k) LEFT JOIN t ON t.g = v.k " +
            "WHERE v.k IN (SELECT x FROM UNNEST([1, 2]) AS u(x)) GROUP BY v.k");
        object?[][] rows = [[1, "a"], [1, "b"], [3, "c"]];
        var q = PlanToCircuit.Compile(plan);
        foreach (var row in rows)
        {
            q.Table("t").Insert(row);
        }

        q.Step();
        var batch = BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
            new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal)
            {
                ["t"] = ZSet.FromEntries(rows.Select(r => (new StructuralRow(r), Z64.One))),
                ["edges"] = ZSet<StructuralRow, Z64>.Empty,
                ["w"] = ZSet<StructuralRow, Z64>.Empty,
            },
            new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
        Assert.Equal(["1|2|a", "2|0|NULL"], Rows(q.Current));
        Assert.Equal(Rows(q.Current), Rows(batch));
    }

    [Fact]
    public void InAProgram_FactsAsAView_AndNoParallelCompile()
    {
        string[] sql =
        [
            "CREATE TABLE t (g INT NOT NULL)",
            "CREATE VIEW facts AS VALUES (1, 'one'), (2, 'two')",
            "CREATE VIEW q AS SELECT t.g, f.col1 AS name FROM t JOIN facts f ON t.g = f.col0",
        ];
        var outputs = new HashSet<string>(["facts", "q"], StringComparer.Ordinal);
        var program = SqlProgram.Compile(sql, outputs);
        program.Table("t").Insert(2);
        program.Step();
        Assert.Equal(["1|one", "2|two"], Rows(program.Outputs["facts"].CurrentView));
        Assert.Equal(["2|two"], Rows(program.Outputs["q"].CurrentView));

        program.Table("t").Insert(1);
        program.Step();
        Assert.Equal(["1|one", "2|two"], Rows(program.Outputs["facts"].CurrentView));
        Assert.Equal(["1|one", "2|two"], Rows(program.Outputs["q"].CurrentView));

        Assert.False(SqlProgram.TryCompileParallel(sql, outputs, 2, out _));
        Assert.Contains(
            SqlProgram.ParallelBlockers(sql, outputs).SelectMany(b => b.Blockers),
            b => b.Contains("a constant relation", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SELECT * FROM (VALUES (1), (2, 3))", "VALUES lists must all be the same length (1 and 2)")]
    [InlineData("SELECT * FROM (VALUES (1, 2)) t(a, b, c)", "VALUES has 2 column(s), but its alias names 3")]
    [InlineData("VALUES (g)", "g")]
    public void Refusals(string sql, string message)
    {
        var e = Assert.ThrowsAny<Exception>(() => Plan(sql));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }
}
