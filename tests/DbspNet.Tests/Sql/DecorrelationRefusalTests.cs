// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// What the decorrelation over the outer values refuses, by name (docs/design-decorrelation.md): an outer value read
/// below the subquery's ORDER BY … LIMIT, below a window function, or on the NULL-padded side of an outer join. Each
/// would need more than the push has (a per-value top-k, the domain in a window's partition, a null-safe outer join);
/// a wrong answer instead of the refusal would be silent, so the message is asserted.
/// </summary>
public class DecorrelationRefusalTests
{
    private static void Resolve(string query)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE a (k INT, x INT)"));
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE b (k INT, y INT)"));
        resolver.Resolve(Parser.ParseStatement(query));
    }

    [Fact]
    public void AnOuterValueBelowOrderByLimit_IsRefused()
    {
        var e = Assert.Throws<ResolveException>(() => Resolve(
            "SELECT a.k, (SELECT b.y FROM b WHERE b.k < a.k ORDER BY b.y LIMIT 1) AS y FROM a"));
        Assert.Contains("ORDER BY … LIMIT", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOuterValueBelowAWindowFunction_IsRefused()
    {
        var e = Assert.Throws<ResolveException>(() => Resolve(
            "SELECT a.k FROM a WHERE EXISTS (SELECT SUM(b.y) OVER (PARTITION BY b.k) AS r FROM b WHERE b.k < a.k)"));
        Assert.Contains("window function", e.Message, StringComparison.Ordinal);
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
        Assert.Contains("aggregate of that query", e.Message, StringComparison.Ordinal);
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
    [InlineData("b LEFT JOIN (SELECT c.y FROM b AS c WHERE c.y > a.x) AS q ON b.y = q.y")]
    [InlineData("(SELECT b.y FROM b WHERE b.k < a.k) AS p RIGHT JOIN b AS c ON p.y = c.y")]
    [InlineData("b FULL JOIN b AS c ON b.y = c.y AND b.k < a.x")]
    public void AnOuterValueOnTheNullPaddedSideOfAnOuterJoin_IsRefused(string from)
    {
        var e = Assert.Throws<ResolveException>(() => Resolve($"SELECT a.k, (SELECT COUNT(*) FROM {from}) AS n FROM a"));
        Assert.Contains("NULL-padded side of an outer join", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("(SELECT b.y FROM b WHERE b.k < a.k) AS p LEFT JOIN b AS c ON p.y = c.y")]
    [InlineData("b AS c RIGHT JOIN (SELECT b.y FROM b WHERE b.k < a.k) AS p ON p.y = c.y")]
    [InlineData("b LEFT JOIN b AS c ON b.y = c.y AND b.k < a.x")]
    public void AnOuterValueOnThePreservedSideOfAnOuterJoin_IsDecorrelated(string from)
    {
        // The preserved side (or the ON condition alone) reads it: the domain goes on that side, and the other is
        // joined to each value's rows, padded where none match.
        Resolve($"SELECT a.k, (SELECT COUNT(*) FROM {from}) AS n FROM a");
    }
}
