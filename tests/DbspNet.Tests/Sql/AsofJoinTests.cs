// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// ASOF joins in SQL (docs/design-asof-join.md): DuckDB's and Feldera's spellings, the plan the resolver builds,
/// each refusal by name with DuckDB's message where DuckDB has one, and DuckDB 2.0.1's answers to the cases probed
/// with its CLI. <c>AsofJoinDuckDbTests</c> compares against DuckDB itself over random histories.
/// </summary>
public class AsofJoinTests
{
    private static readonly string[] Tables =
    [
        "CREATE TABLE l (k INT, t INT, lid VARCHAR)",
        "CREATE TABLE r (k INT, t INT, v VARCHAR)",
    ];

    private static LogicalPlan Resolve(string query, string[]? ddl = null)
    {
        var resolver = new Resolver(new Catalog());
        foreach (var s in ddl ?? Tables)
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
    }

    private static CompiledQuery Compile(string query, string[]? ddl = null) => PlanToCircuit.Compile(Resolve(query, ddl));

    private static T Find<T>(LogicalPlan plan)
        where T : LogicalPlan =>
        plan as T ?? StateAttribution.Children(plan).Select(Find<T>).First(p => p is not null);

    private static List<string> Rows(ZSet<StructuralRow, Z64> z)
    {
        var rows = new List<string>();
        foreach (var (row, w) in z)
        {
            for (var i = 0; i < w.Value; i++)
            {
                rows.Add(string.Join("|", Enumerable.Range(0, row.Count).Select(c => row[c] switch
                {
                    null => "NULL",
                    Utf8String u => u.ToStringDecoded(),
                    var v => v.ToString(),
                })));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    // The data of DuckDB's probe p1 (docs/design-asof-join.md, §1).
    private static CompiledQuery WithProbeData(string query)
    {
        var q = Compile(query);
        foreach (var row in new object?[][]
                 {
                     [1, 5, "a"], [1, 10, "b"], [1, 1, "c"], [2, 5, "d"], [null, 5, "e"], [1, null, "f"], [3, 5, "g"],
                 })
        {
            q.Table("l").Insert(SqlTestHelpers.EncodeStrings(row));
        }

        foreach (var row in new object?[][] { [1, 2, "r2"], [1, 5, "r5"], [1, 8, "r8"], [2, 6, "r6"], [null, 1, "rn"], [1, null, "rnt"] })
        {
            q.Table("r").Insert(SqlTestHelpers.EncodeStrings(row));
        }

        q.Step();
        return q;
    }

    [Theory]
    [InlineData(">=", new[] { "a|r5", "b|r8" })]
    [InlineData(">", new[] { "a|r2", "b|r8" })]
    [InlineData("<=", new[] { "a|r5", "c|r2", "d|r6" })]
    [InlineData("<", new[] { "a|r8", "c|r2", "d|r6" })]
    public void EachComparison_GivesDuckDbsRows(string op, string[] expected)
    {
        var q = WithProbeData($"SELECT l.lid, r.v FROM l ASOF JOIN r ON l.k = r.k AND l.t {op} r.t");
        Assert.Equal(expected, Rows(q.Current));
    }

    [Fact]
    public void ALeftAsofJoin_PadsTheRowsWithoutAMatch()
    {
        var q = WithProbeData("SELECT l.lid, r.v FROM l ASOF LEFT JOIN r ON l.k = r.k AND l.t >= r.t");
        Assert.Equal(["a|r5", "b|r8", "c|NULL", "d|NULL", "e|NULL", "f|NULL", "g|NULL"], Rows(q.Current));
    }

    [Theory]
    [InlineData("SELECT l.lid, r.v FROM l ASOF JOIN r ON r.k = l.k AND r.t <= l.t")]
    [InlineData("SELECT l.lid, r.v FROM l ASOF INNER JOIN r ON l.k = r.k AND l.t >= r.t")]
    [InlineData("SELECT l.lid, r.v FROM l ASOF JOIN r MATCH_CONDITION(l.t >= r.t) ON l.k = r.k")]
    [InlineData("SELECT lid, v FROM l ASOF JOIN r USING (k, t)")]
    public void TheOtherSpellings_GiveTheSameRows(string query)
    {
        Assert.Equal(["a|r5", "b|r8"], Rows(WithProbeData(query).Current));
    }

    [Theory]
    [InlineData("SELECT l.lid, r.v FROM l LEFT ASOF JOIN r MATCH_CONDITION(l.t >= r.t) ON l.k = r.k")]
    [InlineData("SELECT l.lid, r.v FROM l ASOF LEFT OUTER JOIN r ON l.k = r.k AND l.t >= r.t")]
    public void FelderasLeftSpelling_IsALeftAsofJoin(string query)
    {
        Assert.Equal(["a|r5", "b|r8", "c|NULL", "d|NULL", "e|NULL", "f|NULL", "g|NULL"], Rows(WithProbeData(query).Current));
    }

    [Fact]
    public void Using_MergesTheColumnsInTheLeftSidesPlace()
    {
        var plan = Resolve("SELECT * FROM l ASOF LEFT JOIN r USING (k, t)");
        Assert.Equal(["k", "t", "lid", "v"], plan.Schema.Columns.Select(c => c.Name));
        var asof = Find<AsofJoinPlan>(plan);
        Assert.Equal(AsofComparison.GreaterEqual, asof.Comparison);
        Assert.Single(asof.Keys);
    }

    [Fact]
    public void TheResolver_ReadsTheOnAsDuckDbDoes()
    {
        var asof = Find<AsofJoinPlan>(Resolve(
            "SELECT * FROM l ASOF LEFT JOIN r ON l.k IS NOT DISTINCT FROM r.k AND r.t < l.t AND r.v <> 'x' " +
            "AND l.lid <> 'y' AND l.lid || r.v <> 'zz'"));
        Assert.Equal(AsofComparison.Greater, asof.Comparison);
        Assert.True(Assert.Single(asof.Keys).NullSafe);
        Assert.NotNull(asof.LeftGate);
        Assert.NotNull(asof.Residual);
        Assert.IsType<FilterPlan>(asof.Right);

        // Under INNER the left side's conjunct filters the left.
        var inner = Find<AsofJoinPlan>(Resolve("SELECT * FROM l ASOF JOIN r ON l.k = r.k AND l.t >= r.t AND l.lid <> 'y'"));
        Assert.Null(inner.LeftGate);
        Assert.IsType<FilterPlan>(inner.Left);
    }

    [Fact]
    public void ADateAgainstATimestamp_ComparesAsTimestamps()
    {
        var asof = Find<AsofJoinPlan>(Resolve(
            "SELECT * FROM a ASOF JOIN b ON a.t >= b.t",
            ["CREATE TABLE a (t DATE)", "CREATE TABLE b (t TIMESTAMP)"]));
        Assert.IsType<SqlTimestampType>(asof.TimeType);
        Assert.Equal(1, asof.LeftTime);
    }

    [Theory]
    [InlineData("SELECT * FROM l ASOF JOIN r ON l.k = r.k", "Missing ASOF JOIN inequality")]
    [InlineData("SELECT * FROM l ASOF JOIN r ON l.t >= r.t OR l.k = r.k", "Missing ASOF JOIN inequality")]
    [InlineData("SELECT * FROM l ASOF JOIN r ON l.k = r.k AND l.t >= l.k", "Missing ASOF JOIN inequality")]
    [InlineData("SELECT * FROM l ASOF JOIN r ON l.k = r.k AND 5 >= r.t", "Missing ASOF JOIN inequality")]
    [InlineData("SELECT * FROM l ASOF JOIN r ON l.k = r.k AND l.t >= r.t AND l.t <= r.t + 10", "Multiple ASOF JOIN inequalities")]
    [InlineData("SELECT * FROM l ASOF JOIN r ON l.k = r.k AND l.t BETWEEN r.t AND r.t + 10", "Multiple ASOF JOIN inequalities")]
    [InlineData("SELECT * FROM l ASOF RIGHT JOIN r ON l.k = r.k AND l.t >= r.t", "ASOF RIGHT JOIN is not supported")]
    [InlineData("SELECT * FROM l ASOF FULL JOIN r ON l.k = r.k AND l.t >= r.t", "ASOF FULL JOIN is not supported")]
    [InlineData("SELECT * FROM l LEFT ASOF JOIN r MATCH_CONDITION(l.k = r.k) ON l.t >= r.t", "MATCH_CONDITION must compare")]
    public void TheResolver_RefusesByName(string query, string message)
    {
        var e = Assert.Throws<ResolveException>(() => Resolve(query));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT * FROM l ASOF SEMI JOIN r ON l.k = r.k AND l.t >= r.t", "ASOF SEMI JOIN is not supported")]
    [InlineData("SELECT * FROM l ASOF ANTI JOIN r ON l.k = r.k AND l.t >= r.t", "ASOF ANTI JOIN is not supported")]
    [InlineData("SELECT * FROM l SEMI JOIN r ON l.k = r.k", "SEMI JOIN is not supported")]
    [InlineData("SELECT * FROM l ANTI JOIN r ON l.k = r.k", "ANTI JOIN is not supported")]
    [InlineData("SELECT * FROM l ASOF CROSS JOIN r", "an ASOF join takes an ON or a USING")]
    [InlineData("SELECT * FROM l JOIN r MATCH_CONDITION(l.t >= r.t) ON l.k = r.k", "MATCH_CONDITION belongs to an ASOF join")]
    public void TheParser_RefusesByName(string query, string message)
    {
        var e = Assert.Throws<ParseException>(() => Resolve(query));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AsofAndMatchCondition_StayNames()
    {
        Assert.Equal(3, Resolve("SELECT asof.k, asof.t, asof.lid FROM l asof").Schema.Count);
        Assert.Equal(2, Resolve("SELECT x.k AS asof, x.t AS match_condition FROM l x").Schema.Count);
        Assert.Single(Resolve(
            "SELECT match_condition FROM m",
            ["CREATE TABLE m (match_condition INT)"]).Schema.Columns);
    }

    [Fact]
    public void ACorrelatedSubqueryBelowAnAsofJoin_IsRefused_AndAboveItResolves()
    {
        var e = Assert.Throws<ResolveException>(() => Resolve(
            "SELECT l.lid, (SELECT max(r.v) FROM (SELECT * FROM l AS x WHERE x.k = l.k) AS y " +
            "ASOF JOIN r ON y.k = r.k AND y.t >= r.t) FROM l"));
        Assert.Contains("below an ASOF join is not supported", e.Message, StringComparison.Ordinal);

        Assert.Equal(2, Resolve(
            "SELECT l.lid, (SELECT max(r.v) FROM l AS x ASOF JOIN r ON x.k = r.k AND x.t >= r.t WHERE x.lid = l.lid) FROM l")
            .Schema.Count);
    }

    [Fact]
    public void AnAsofJoinReadingTheRecursion_IsRefused_AndOneBesideItRuns()
    {
        var e = Assert.Throws<InvalidOperationException>(() => Compile(
            "WITH RECURSIVE w AS (SELECT 1 AS k, 9 AS t, 0 AS n UNION ALL SELECT w.k, r.t - 1, w.n + 1 " +
            "FROM w ASOF JOIN r ON w.k = r.k AND w.t >= r.t WHERE w.n < 5) SELECT * FROM w"));
        Assert.Contains("an ASOF join is not supported where it reads the recursion", e.Message, StringComparison.Ordinal);

        // An ASOF join of relations the loop does not read enters it as an import.
        var q = Compile(
            "WITH RECURSIVE w AS (SELECT 0 AS n UNION ALL SELECT w.n + 1 FROM w " +
            "JOIN (SELECT l.lid FROM l ASOF JOIN r ON l.k = r.k AND l.t >= r.t) AS m ON m.lid = 'a' WHERE w.n < 2) " +
            "SELECT n FROM w");
        q.Table("l").Insert(SqlTestHelpers.EncodeStrings([1, 5, "a"]));
        q.Table("r").Insert(SqlTestHelpers.EncodeStrings([1, 4, "x"]));
        q.Step();
        Assert.Equal(["0", "1", "2"], Rows(q.Current));
    }
}
