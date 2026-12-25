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
/// The decorrelation over the outer values (docs/design-decorrelation.md) beyond its results, which
/// <c>EndToEnd/CorrelatedSubqueriesDuckDbTests</c> checks: what it costs (the circuit grows linearly with the
/// subqueries of one query, an equality with an outer value keys a join), and the answers where the order of
/// evaluation shows (a filter before a subquery, a subquery's own GROUP BY), each DuckDB 2.0.1's.
/// </summary>
public class DecorrelationTests
{
    private const string TableA = "CREATE TABLE a (k INT, x INT)";
    private const string TableB = "CREATE TABLE b (k INT, y INT)";

    private static CompiledProgram Program(string view) => SqlProgram.Compile(
        [TableA, TableB, "CREATE VIEW v AS " + view], new HashSet<string>(["v"], StringComparer.Ordinal));

    private static LogicalPlan Plan(string query, params string[] tables)
    {
        var resolver = new Resolver(new Catalog());
        foreach (var table in (string[])[TableA, TableB, .. tables])
        {
            resolver.Resolve(Parser.ParseStatement(table));
        }

        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
    }

    private static long WeightOf(ZSet<StructuralRow, Z64> z, params object?[] row) =>
        z.WeightOf(new StructuralRow(SqlTestHelpers.EncodeStrings(row))).Value;

    /// <summary>
    /// The program's circuit (the program path optimizes every view) for <paramref name="n"/> copies of a correlated
    /// subquery in one query. Each copy adds the same operators: a later subquery's domain is over the plan before
    /// the earlier ones' joins. It was over the plan after them, and the optimizer's copies of it doubled with each
    /// subquery (640 operators for eight scalar subqueries, 10,240 for twelve; review of 5b3).
    /// </summary>
    [Theory]
    [InlineData("SELECT a.k, {0} FROM a", "(SELECT COUNT(*) FROM b WHERE b.y < a.x + {0}) AS c{0}", ", ")]
    [InlineData("SELECT a.k, {0} FROM a", "(SELECT COUNT(*) + a.x FROM b WHERE b.y > a.k + {0}) AS c{0}", ", ")]
    [InlineData("SELECT a.k FROM a WHERE {0}", "NOT EXISTS (SELECT 1 FROM b WHERE b.y = a.x + {0})", " AND ")]
    [InlineData("SELECT a.k FROM a WHERE {0}", "(SELECT COUNT(*) FROM b WHERE b.y < a.x + {0}) > 0", " AND ")]
    public void SubqueriesOfOneQuery_GrowTheCircuitLinearly(string query, string subquery, string separator)
    {
        int Operators(int n) => Program(string.Format(CultureInfo.InvariantCulture, 
            query, string.Join(separator, Enumerable.Range(0, n).Select(i => string.Format(CultureInfo.InvariantCulture, subquery, i))))).Circuit.Operators.Count;

        // Few subqueries, so that the old growth fails fast (×2 or ×7 a subquery) instead of running for minutes.
        var (two, three, four) = (Operators(2), Operators(3), Operators(4));
        Assert.True(four - three <= three - two, $"operators for 2, 3 and 4 subqueries: {two}, {three}, {four}");
    }

    /// <summary>A LIMIT so large that with its OFFSET it is past the largest BIGINT is no limit.</summary>
    [Theory]
    [InlineData("LIMIT 9223372036854775807 OFFSET 1", 2)]
    [InlineData("LIMIT 9223372036854775806 OFFSET 1", 2)]
    [InlineData("LIMIT 1 OFFSET 9223372036854775807", 0)]
    [InlineData("LIMIT 1 OFFSET 1", 1)]
    public void ALargeLimitForEachOuterRow(string limit, int rows)
    {
        var p = Program($"SELECT a.k, l.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k = a.k AND a.x = 5 ORDER BY b.y {limit}) AS l");
        p.Table("a").Insert(1, 5);
        foreach (var y in new[] { 5, 6, 7 })
        {
            p.Table("b").Insert(1, y);
        }

        p.Step();
        Assert.Equal(rows, p.Outputs["v"].CurrentView.Count);
    }

    [Fact]
    public void AnEqualityWithAnOuterValueInJoinOn_KeysTheDomainsJoin()
    {
        // c.y = a.x in ON: an inner join's ON conjunct that reads an outer value is pushed as a filter above it,
        // so the domain joins on the equality instead of being crossed with b (review of 5b3).
        var plan = Plan("SELECT a.k, (SELECT COUNT(*) FROM b JOIN b AS c ON b.k = c.k AND c.y = a.x) AS n FROM a");
        var domainJoins = Joins(plan).Where(j => j.Left is DistinctPlan { Input: ProjectPlan }).ToList();
        Assert.NotEmpty(domainJoins);
        Assert.All(domainJoins, j => Assert.NotEmpty(j.EquiKeys));
    }

    [Fact]
    public void AFilterBeforeAScalarSubquery_DropsItsRowsFirst()
    {
        // a.k = 1 holds no subquery: it filters first, so the subquery's second row for a.k = 2, a row the filter
        // drops, is no error (DuckDB answers 1; DbspNet raised "more than one row"; review of 5b3).
        var q = Program("SELECT a.k FROM a WHERE a.k = 1 AND (SELECT b.y FROM b WHERE b.k < a.k) IS NOT NULL");
        q.Table("a").Insert(1, 1);
        q.Table("a").Insert(2, 2);
        q.Table("b").Insert(0, 7);
        q.Table("b").Insert(1, 2);
        q.Table("b").Insert(1, null);
        q.Step();
        Assert.Equal(1, WeightOf(q.Outputs["v"].CurrentView, 1));
        Assert.Equal(1, q.Outputs["v"].CurrentView.Count);
    }

    [Fact]
    public void AScalarSubqueryWithAGroupByOfItsOwn_IsGuardedForEachOuterValue()
    {
        // GROUP BY b.y: two groups for b.k = 5, which no outer row has. DuckDB answers NULL for both rows; the
        // guard counted the groups of every inner key and failed the step (review of 5b3).
        var q = Program("SELECT a.k, (SELECT SUM(b.y) FROM b WHERE b.k = a.k GROUP BY b.y) AS s FROM a");
        q.Table("a").Insert(1, 10);
        q.Table("a").Insert(2, 20);
        q.Table("b").Insert(5, 1);
        q.Table("b").Insert(5, 2);
        q.Table("b").Insert(0, 7);
        q.Step();
        Assert.Equal(1, WeightOf(q.Outputs["v"].CurrentView, 1, null));
        Assert.Equal(1, WeightOf(q.Outputs["v"].CurrentView, 2, null));

        // An outer value with two groups is DuckDB's error.
        q.Table("a").Insert(5, 50);
        Assert.Throws<InputContractException>(q.Step);
    }

    /// <summary>A later subquery's domain is over the query's rows, not over the plan with the earlier subqueries joined
    /// in: that plan inside every later one is what doubled with each subquery before the optimizer took a node that
    /// several read once, and hides from a count of operators now.</summary>
    [Fact]
    public void ALaterSubquerysDomain_IsOverThePlanBeforeTheEarlierOnes()
    {
        var scalars = Nodes(Plan("SELECT (SELECT COUNT(*) FROM b WHERE b.y < a.x), (SELECT COUNT(*) FROM b WHERE b.y > a.k) FROM a"))
            .OfType<CorrelatedScalarSubqueryJoinPlan>().ToList();
        Assert.Equal(2, scalars.Count);
        Assert.All(scalars, j => Assert.Empty(Nodes(j.Subquery).OfType<CorrelatedScalarSubqueryJoinPlan>()));

        var exists = Nodes(Plan("SELECT a.k FROM a WHERE NOT EXISTS (SELECT 1 FROM b WHERE b.y < a.x) AND NOT EXISTS (SELECT 1 FROM b WHERE b.y > a.k)"))
            .OfType<SemiJoinPlan>().ToList();
        Assert.Equal(2, exists.Count);
        Assert.All(exists, j => Assert.Empty(Nodes(j.Subquery).OfType<SemiJoinPlan>()));
    }

    /// <summary>A TIMESTAMP cast to a DATE cannot raise, so an equality of it with an outer value is a key by itself:
    /// the subquery's rows are only its own table's. The domain of the outer values gives the same rows, and keeps the
    /// outer table a second time.</summary>
    [Fact]
    public void AnEqualityUnderATruncatingCast_NeedsNoDomain()
    {
        var plan = Plan(
            "SELECT o.k FROM o WHERE EXISTS (SELECT 1 FROM e WHERE CAST(e.ts AS DATE) = o.d)",
            "CREATE TABLE o (k INT, d DATE)", "CREATE TABLE e (ts TIMESTAMP)");
        var exists = Assert.Single(Nodes(plan).OfType<SemiJoinPlan>());
        Assert.Equal("e", Assert.Single(Nodes(exists.Subquery).OfType<ScanPlan>()).TableName);
    }

    private static IEnumerable<JoinPlan> Joins(LogicalPlan plan) => Nodes(plan).OfType<JoinPlan>();

    private static IEnumerable<LogicalPlan> Nodes(LogicalPlan plan)
    {
        var stack = new Stack<LogicalPlan>([plan]);
        while (stack.Count > 0)
        {
            var p = stack.Pop();
            yield return p;

            IEnumerable<LogicalPlan> children = p switch
            {
                FilterPlan f => [f.Input],
                ProjectPlan pr => [pr.Input],
                AggregatePlan a => [a.Input],
                DistinctPlan d => [d.Input],
                JoinPlan jp => [jp.Left, jp.Right],
                UnionAllPlan u => u.Branches,
                DifferencePlan diff => [diff.Left, diff.Right],
                SemiJoinPlan s => [s.Input, s.Subquery],
                CorrelatedScalarSubqueryJoinPlan c => [c.Input, c.Subquery],
                ScalarSubqueryJoinPlan ss => [ss.Input, .. ss.Subqueries],
                UnnestPlan un => [un.Input],
                _ => [],
            };
            foreach (var c in children)
            {
                stack.Push(c);
            }
        }
    }
}
