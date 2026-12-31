// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// What the decorrelation over the outer values refuses, by name (docs/design-decorrelation.md): an aggregate of the
/// enclosing query, and a LATERAL that has no rows on its left; a wrong answer instead of the refusal would be silent, so
/// the message is asserted.
/// </summary>
public class DecorrelationRefusalTests
{
    private static LogicalPlan Resolve(string query)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE a (k INT, x INT)"));
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE b (k INT, y INT)"));
        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
    }

    [Theory]
    [InlineData("a RIGHT JOIN LATERAL (SELECT b.y FROM b WHERE b.k = a.k) AS t ON true", "LATERAL joins only as")]
    [InlineData("a FULL JOIN LATERAL (SELECT b.y FROM b WHERE b.k = a.k) AS t ON true", "LATERAL joins only as")]
    [InlineData("a JOIN LATERAL (SELECT b.k FROM b WHERE b.y = a.x) AS t USING (k)", "LATERAL joins only as")]
    [InlineData("a, (SELECT b.y FROM b WHERE b.k = a.k) AS t", "a.k")]
    [InlineData("LATERAL (SELECT b.y FROM b WHERE b.k = a.k) AS t, a", "a.k")]
    public void ALateralWithoutRowsOnItsLeft_IsRefused(string from, string message)
    {
        var e = Assert.Throws<ResolveException>(() => Resolve($"SELECT 1 AS one FROM {from}"));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT (SELECT SUM(a.x) FROM b) AS s FROM a")]
    [InlineData("SELECT a.k FROM a WHERE a.x > (SELECT AVG(a.x) FROM b)")]
    [InlineData("SELECT a.k FROM a WHERE EXISTS (SELECT 1 FROM b HAVING MAX(a.x) > 15)")]
    [InlineData("SELECT a.k, (SELECT COUNT(DISTINCT a.x + 1) FROM b WHERE b.y < 2) AS n FROM a")]
    public void AnAggregateReadingOnlyOuterColumns_IsRefused(string query)
    {
        // SQL makes it an aggregate of the enclosing query: (SELECT SUM(a.x) FROM b) over a is one row, the sum over
        // a, in DuckDB. Grouped by the outer values it was each row's own value, silently (review of 5b3).
        var e = Assert.Throws<ResolveException>(() => Resolve(query));
        Assert.Contains("the outer column 'a.x' in the argument of an aggregate that reads no column of its own query, which is not supported", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAggregateReadingItsOwnColumnsAndOuterOnes_IsTheSubquerys()
    {
        Resolve("SELECT a.k, (SELECT SUM(b.y * a.x) FROM b) AS s FROM a");
        Resolve("SELECT a.k, (SELECT COUNT(*) FROM b WHERE b.y < a.x) AS s FROM a");
    }

    [Fact]
    public void AnUngroupedColumnOfAnAggregatingQuery_HidesTheNameFurtherOut()
    {
        // Inside the subquery x is m.x, a column of the aggregating query that is neither a key nor an aggregate:
        // DuckDB's error. It was bound one level further out, to b.x (review of 5b3).
        var e = Assert.Throws<ResolveException>(() => Resolve(
            "SELECT b.k, (SELECT SUM(m.k) + (SELECT COUNT(*) FROM b AS c WHERE c.y < x) FROM a AS m) AS n "
            + "FROM (SELECT b.k, b.y AS x FROM b) AS b"));
        Assert.Contains("must appear in GROUP BY", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("(SELECT b.y FROM b WHERE b.k < a.k) AS p LEFT JOIN b AS c ON p.y = c.y", 1)]
    [InlineData("b AS c RIGHT JOIN (SELECT b.y FROM b WHERE b.k < a.k) AS p ON p.y = c.y", 1)]
    [InlineData("b LEFT JOIN b AS c ON b.y = c.y AND b.k < a.x", 1)]
    [InlineData("b LEFT JOIN (SELECT c.y FROM b AS c WHERE c.y > a.x) AS q ON b.y = q.y", 2)]
    [InlineData("(SELECT b.y FROM b WHERE b.k < a.k) AS p RIGHT JOIN b AS c ON p.y = c.y", 2)]
    [InlineData("b FULL JOIN b AS c ON b.y = c.y AND b.k < a.x", 2)]
    public void AnOuterValueInAnOuterJoin_GoesOnTheSidesThatNeedIt(string from, int sides)
    {
        // The preserved side, or the ON condition alone, reads it: the domain goes on that side, and the other is joined
        // to each value's rows, padded where none match. Else each side has it, and they are joined on it too, NULL to
        // NULL. (That the rows are right: SubqueryDomainsDuckDbTests, CorrelatedCtesDuckDbTests.)
        var join = Assert.Single(OuterJoins(Resolve($"SELECT a.k, (SELECT COUNT(*) FROM {from}) AS n FROM a")));
        Assert.Equal(sides == 2, join.AllowNullKeys);
        Assert.Equal(sides, join.EquiKeys.Count);
    }

    private static HashSet<JoinPlan> OuterJoins(LogicalPlan plan)
    {
        var joins = new HashSet<JoinPlan>(ReferenceEqualityComparer.Instance);
        void Walk(LogicalPlan p)
        {
            if (p is JoinPlan { JoinType: not JoinType.Inner } j)
            {
                joins.Add(j);
            }

            PlanToCircuit.ForEachChild(p, Walk);
        }

        Walk(plan);
        return joins;
    }
}
