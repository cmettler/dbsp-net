// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// DuckDB's <c>UNNEST</c> of a list (<see cref="UnnestPlan"/>): in a select list, as <c>UNNEST(x) AS t(c)</c>
/// in FROM and as DuckDB's <c>(SELECT unnest(x) AS c) AS t</c> (Logicanet's spelling of <c>x in l</c>), each
/// lateral over the FROM items before it; a NULL or empty list gives no row; incremental, in the batch
/// oracle, and in a recursive loop.
/// </summary>
public class UnnestTests
{
    private static readonly string[] Ddl =
    [
        "CREATE TABLE t (g INT NOT NULL, l INT[])",
        "CREATE TABLE adj (src INT NOT NULL, nbrs INT[])",
        "CREATE TABLE starts (x INT NOT NULL)",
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

    private static StructuralRow L(params object?[] items) => new(items);

    private static long WeightOf(ZSet<StructuralRow, Z64> z, params object?[] row) => z.WeightOf(new StructuralRow(row)).Value;

    [Theory]
    [InlineData("SELECT g, unnest(l) FROM t")]
    [InlineData("SELECT t.g, u.x FROM t, UNNEST(t.l) AS u(x)")]
    [InlineData("SELECT t.g, u.unnested_pod FROM t, (select unnest(t.l) as unnested_pod) as u")]
    [InlineData("SELECT t.g, u.x FROM t CROSS JOIN UNNEST(l) u(x)")]
    [InlineData("SELECT t.g, u.x FROM t JOIN UNNEST(t.l) AS u(x) ON TRUE")]
    public void ARowPerElement_NoneForNullOrEmpty_AndDeletesRetract(string sql)
    {
        foreach (var structural in new[] { false, true })
        {
            var q = PlanToCircuit.Compile(Plan(sql), options: new CompileOptions { ShareArrangements = structural });
            q.Table("t").Insert(1, L(10, 20, 10));
            q.Table("t").Insert(2, L((object?)null));
            q.Table("t").Insert(3, L());
            q.Table("t").Insert(4, null);
            q.Step();
            Assert.Equal(2, WeightOf(q.Current, 1, 10));
            Assert.Equal(1, WeightOf(q.Current, 1, 20));
            Assert.Equal(1, WeightOf(q.Current, 2, null));
            Assert.Equal(3, q.Current.Count);

            q.Table("t").Delete(1, L(10, 20, 10));
            q.Step();
            Assert.Equal(-2, WeightOf(q.Current, 1, 10));
            Assert.Equal(-1, WeightOf(q.Current, 1, 20));
            Assert.Equal(2, q.Current.Count);
        }
    }

    [Fact]
    public void AnOnCondition_Filters_AndAnUncorrelatedUnnestFirst_KeepsItsColumnFirst()
    {
        var q = PlanToCircuit.Compile(Plan("SELECT t.g, u.x FROM t JOIN UNNEST(t.l) AS u(x) ON u.x > t.g * 10"));
        q.Table("t").Insert(1, L(5, 20));
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 20));
        Assert.Equal(1, q.Current.Count);

        var first = Plan("SELECT * FROM UNNEST([7, 8]) AS u(x), t");
        Assert.Equal(["x", "g", "l"], first.Schema.Columns.Select(c => c.Name));
        var r = PlanToCircuit.Compile(first);
        r.Table("t").Insert(1, null);
        r.Step();
        Assert.Equal(1, WeightOf(r.Current, 7, 1, null));
        Assert.Equal(1, WeightOf(r.Current, 8, 1, null));
    }

    [Fact]
    public void TheBatchOracle_GivesTheSameRows()
    {
        var plan = Plan("SELECT u.x, COUNT(*) FROM t, UNNEST(t.l) AS u(x) GROUP BY u.x");
        object?[][] rows = [[1, L(1, 2)], [2, L(2, null)], [3, null]];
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
            },
            new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
        Assert.Equal(1, WeightOf(q.Current, 2, 2L));
        Assert.Equal(1, WeightOf(q.Current, null, 1L));
        Assert.Equal(3, q.Current.Count);
        Assert.All(q.Current, kv => Assert.Equal(kv.Value, batch.WeightOf(kv.Key)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InALoop_ReachabilityOverAdjacencyLists(bool structural)
    {
        var plan = Plan(
            "WITH RECURSIVE r AS (SELECT x AS n FROM starts UNION SELECT u.y FROM r, adj a, UNNEST(a.nbrs) AS u(y) WHERE a.src = r.n) " +
            "SELECT n FROM r");
        var q = PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = structural });
        q.Table("starts").Insert(1);
        q.Table("adj").Insert(1, L(2, 3));
        q.Table("adj").Insert(3, L(4));
        q.Step();
        Assert.Equal([1, 2, 3, 4], q.Current.Select(kv => (int)kv.Key[0]!).Order());

        q.Table("adj").Delete(1, L(2, 3));
        q.Table("adj").Insert(1, L(2));
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 3));
        Assert.Equal(-1, WeightOf(q.Current, 4));
        Assert.Equal(2, q.Current.Count);
    }

    /// <summary>A name for the element from the column list of the derived table or CTE.</summary>
    [Theory]
    [InlineData("SELECT s.x FROM t, (SELECT unnest(t.l) AS y) AS s(x)")]
    [InlineData("SELECT s.x FROM (SELECT unnest(l) FROM t) AS s(x)")]
    [InlineData("WITH c(x) AS (SELECT unnest(l) FROM t) SELECT x FROM c")]
    public void AColumnList_NamesTheElement(string sql)
    {
        var q = PlanToCircuit.Compile(Plan(sql));
        q.Table("t").Insert(1, L(10, 20));
        q.Step();
        Assert.Equal(2, q.Current.Count);
        Assert.Equal(1, WeightOf(q.Current, 20));
    }

    /// <summary>A LATERAL behind an UNNEST reads its elements; a name both have is the nearer one's.</summary>
    [Theory]
    [InlineData("SELECT u.x, s.y FROM UNNEST([1, 2]) AS u(x), LATERAL (SELECT u.x * 2 AS y) AS s", "1,2 2,4")]
    [InlineData("SELECT u.x, s.y FROM (SELECT unnest([1, 2]) AS x) u, LATERAL (SELECT u.x * 2 AS y) AS s", "1,2 2,4")]
    [InlineData("SELECT o.x, (SELECT SUM(s.y) FROM UNNEST([1, 2]) AS u(x), LATERAL (SELECT x * 2 AS y) AS s) FROM starts o", "100,6")]
    public void ALateralReadsTheUnnestBeforeIt(string sql, string expected)
    {
        var q = PlanToCircuit.Compile(Plan(sql));
        if (sql.Contains("starts", StringComparison.Ordinal))
        {
            q.Table("starts").Insert(100);
        }

        q.Step();
        Assert.Equal(expected, string.Join(" ", q.Current.Select(r => $"{r.Key[0]},{r.Key[1]}").Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("SELECT * FROM t, (SELECT unnest(t.l) AS y) AS s(a, b)", "names 2 columns")]
    [InlineData("SELECT g, COUNT(*), unnest(l) FROM t GROUP BY g", "aggregates")]
    [InlineData("SELECT unnest(l), unnest([1]) FROM t", "one UNNEST per SELECT")]
    [InlineData("SELECT t.g FROM t LEFT JOIN UNNEST(t.l) AS u(x) ON TRUE", "CROSS JOIN")]
    [InlineData("SELECT u.x FROM t, UNNEST(t.g) AS u(x)", "takes a list")]
    public void Refusals(string sql, string message)
    {
        var e = Assert.ThrowsAny<Exception>(() => Plan(sql));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }
}
