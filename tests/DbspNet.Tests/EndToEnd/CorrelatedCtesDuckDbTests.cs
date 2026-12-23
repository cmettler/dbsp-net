// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// <see cref="CorrelatedSubqueriesDuckDbTests"/> for subqueries that read an outer column in a CTE, in a recursion or on
/// the padded side of an outer join (docs/design-decorrelation.md): over the same tables, compared the same way.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class CorrelatedCtesDuckDbTests
{
    /// <summary>Our query, and DuckDB's spelling of it where it differs.</summary>
    public static TheoryData<string, string, string?> Queries => new()
    {
        // Outer joins: a side that is padded reads the outer value; NULL is a value of it like any other.
        { "left-join-padded-side", "SELECT a.k, (SELECT COUNT(q.y) * 100 + COUNT(*) FROM b LEFT JOIN (SELECT c.y FROM b AS c WHERE c.k < a.k OR a.k IS NULL) AS q ON b.y = q.y) AS n FROM a", null },
        { "left-join-both-sides", "SELECT a.k, a.x, (SELECT COUNT(q.y) * 100 + COUNT(*) FROM (SELECT b.y FROM b WHERE b.k IS DISTINCT FROM a.x) AS p LEFT JOIN (SELECT c.y FROM b AS c WHERE c.k < a.k OR a.k IS NULL) AS q ON p.y = q.y) AS n FROM a", null },
        { "left-join-padded-side-and-on", "SELECT a.k, a.x, (SELECT COUNT(q.y) * 100 + COUNT(*) FROM b LEFT JOIN (SELECT c.y, c.k FROM b AS c WHERE c.k = a.k OR a.k IS NULL) AS q ON b.y = q.y AND (b.k < q.k OR b.k > a.x)) AS n FROM a", null },
        { "right-join-padded-side", "SELECT a.k, (SELECT COUNT(q.y) * 100 + COUNT(*) FROM (SELECT c.y FROM b AS c WHERE c.k < a.k OR a.k IS NULL) AS q RIGHT JOIN b ON b.y = q.y) AS n FROM a", null },
        { "right-join-on-reads-the-outer-value", "SELECT a.k, a.x, (SELECT COUNT(c.y) * 100 + COUNT(*) FROM b AS c RIGHT JOIN b ON b.y = c.y AND b.k < a.x) AS n FROM a", null },
        { "full-join-left-side", "SELECT a.k, (SELECT COUNT(p.y) * 100 + COUNT(c.y) * 10 + COUNT(*) FROM (SELECT b.y FROM b WHERE b.k < a.k OR a.k IS NULL) AS p FULL JOIN b AS c ON p.y = c.y) AS n FROM a", null },
        { "full-join-right-side", "SELECT a.k, (SELECT COUNT(p.y) * 100 + COUNT(c.y) * 10 + COUNT(*) FROM b AS c FULL JOIN (SELECT b.y FROM b WHERE b.k < a.k OR a.k IS NULL) AS p ON p.y = c.y) AS n FROM a", null },
        { "full-join-both-sides", "SELECT a.k, a.x, (SELECT COUNT(p.k) * 100 + COUNT(q.k) * 10 + COUNT(*) FROM (SELECT b.k, b.y FROM b WHERE b.k = a.k OR a.k IS NULL) AS p FULL JOIN (SELECT b.k, b.y FROM b WHERE b.y IS DISTINCT FROM a.x) AS q ON p.y = q.y) AS n FROM a", null },
        { "full-join-both-sides-and-on", "SELECT a.k, a.x, (SELECT COUNT(p.k) * 100 + COUNT(q.k) * 10 + COUNT(*) FROM (SELECT b.k, b.y FROM b WHERE b.k = a.k OR a.k IS NULL) AS p FULL JOIN (SELECT b.k, b.y FROM b WHERE b.y IS DISTINCT FROM a.x) AS q ON p.y = q.y AND p.k <= q.k) AS n FROM a", null },
        { "full-join-of-two-keys", "SELECT a.k, (SELECT COUNT(p.k) * 100 + COUNT(q.k) * 10 + COUNT(*) FROM (SELECT b.k, b.y FROM b WHERE b.k <> a.k) AS p FULL JOIN (SELECT b.k, b.y FROM b WHERE b.y <> a.k) AS q ON p.y = q.y AND p.k = q.k) AS n FROM a", null },
        { "lateral-left-join-padded-side", "SELECT a.k, a.x, t.y, t.z FROM a, LATERAL (SELECT b.y, q.y AS z FROM b LEFT JOIN (SELECT c.y, c.k FROM b AS c WHERE c.k = a.k OR a.k IS NULL) AS q ON b.y = q.k) AS t", null },
        { "lateral-full-join", "SELECT a.k, a.x, t.y, t.z FROM a, LATERAL (SELECT p.y, q.y AS z FROM (SELECT b.k, b.y FROM b WHERE b.k = a.k OR a.k IS NULL) AS p FULL JOIN (SELECT b.k, b.y FROM b WHERE b.y > a.x) AS q ON p.y = q.k) AS t", null },

        // CTEs. One is computed once for all the values, however often it is read.
        { "cte", "SELECT a.k, a.x, (WITH c AS (SELECT b.y FROM b WHERE b.k < a.k) SELECT SUM(c.y) FROM c) AS s FROM a", null },
        { "cte-read-twice", "SELECT a.k, a.x, (WITH c AS (SELECT b.k, b.y FROM b WHERE b.k <> a.k) SELECT COUNT(*) FROM c AS p JOIN c AS q ON p.y = q.k AND q.y <> a.x) AS n FROM a", null },
        { "cte-of-a-cte", "SELECT a.k, a.x, (WITH c AS (SELECT b.k, b.y FROM b WHERE b.k <> a.k), d AS (SELECT c.y FROM c WHERE c.y < a.x UNION ALL SELECT c.k FROM c) SELECT SUM(d.y) FROM d) AS s FROM a", null },
        { "cte-in-exists", "SELECT a.k, a.x FROM a WHERE EXISTS (WITH c AS (SELECT b.k, b.y FROM b WHERE b.y > a.x) SELECT 1 FROM c WHERE c.k = a.k)", null },
        { "cte-in-in", "SELECT a.k, a.x FROM a WHERE a.x NOT IN (WITH c AS (SELECT b.k, b.y FROM b WHERE b.k <> a.k) SELECT c.y FROM c)", null },
        { "cte-of-the-outer-query", "WITH c AS (SELECT b.k, b.y FROM b WHERE b.y > 0) SELECT a.k, a.x, (SELECT COUNT(*) FROM c WHERE c.k < a.k) AS n FROM a WHERE EXISTS (SELECT 1 FROM c WHERE c.y <> a.x)", null },
        { "cte-in-lateral", "SELECT a.k, a.x, t.y FROM a, LATERAL (WITH c AS (SELECT b.k, b.y FROM b WHERE b.k = a.k) SELECT c.y FROM c WHERE c.y <> a.x) AS t", null },
        { "cte-read-twice-in-lateral", "SELECT a.k, a.x, t.y, t.z FROM a, LATERAL (WITH c AS (SELECT b.k, b.y FROM b WHERE b.k <= a.k) SELECT p.y, q.y AS z FROM c AS p JOIN c AS q ON p.y = q.k AND q.y <> a.x) AS t", null },
        { "cte-in-left-join-lateral", "SELECT a.k, a.x, t.y FROM a LEFT JOIN LATERAL (WITH c AS (SELECT b.k, b.y FROM b WHERE b.k = a.k) SELECT c.y FROM c WHERE c.y <> a.x) AS t ON true", null },
        { "cte-read-further-in", "SELECT a.k, a.x, (WITH c AS (SELECT b.k, b.y FROM b WHERE b.k <> a.k) SELECT COUNT(*) FROM b WHERE b.y > (SELECT MIN(c.y) FROM c WHERE c.k <= b.k)) AS n FROM a", null },
        { "cte-that-reads-one-further-out", "SELECT a.k, a.x, (WITH c AS (SELECT b.k, b.y FROM b WHERE b.k <> a.k) SELECT SUM((WITH d AS (SELECT c.y FROM c WHERE c.k <= b.k) SELECT COUNT(*) FROM d WHERE d.y <> a.x)) FROM b) AS n FROM a", null },
        { "cte-two-levels-out", "SELECT a.k, a.x, (SELECT COUNT(*) FROM b WHERE EXISTS (WITH c AS (SELECT c.y FROM b AS c WHERE c.k = b.k AND c.y > a.x) SELECT 1 FROM c)) AS n FROM a", null },

        // Recursions: each outer row's goes its own way.
        { "recursion", "SELECT a.k, a.x, (WITH RECURSIVE r AS (SELECT a.k AS n UNION SELECT b.y FROM r JOIN b ON b.k = r.n WHERE b.y IS DISTINCT FROM a.x) SELECT COUNT(*) * 10 + COUNT(n) FROM r) AS n FROM a", null },
        { "recursion-in-lateral", "SELECT a.k, a.x, t.n FROM a, LATERAL (WITH RECURSIVE r AS (SELECT a.k AS n UNION SELECT b.y FROM r JOIN b ON b.k = r.n WHERE b.y IS DISTINCT FROM a.x) SELECT n FROM r) AS t", null },
        { "recursion-in-left-join-lateral", "SELECT a.k, a.x, t.n FROM a LEFT JOIN LATERAL (WITH RECURSIVE r AS (SELECT b.y AS n FROM b WHERE b.k = a.k UNION SELECT b.y FROM r JOIN b ON b.k = r.n) SELECT n FROM r WHERE n <> a.x) AS t ON true", null },
        { "recursion-in-exists", "SELECT a.k, a.x FROM a WHERE EXISTS (WITH RECURSIVE r AS (SELECT a.k AS n UNION SELECT b.y FROM r JOIN b ON b.k = r.n) SELECT 1 FROM r WHERE r.n = a.x + 1)", null },
        { "recursion-in-in", "SELECT a.k, a.x FROM a WHERE a.x NOT IN (WITH RECURSIVE r AS (SELECT a.k AS n UNION SELECT b.y FROM r JOIN b ON b.k = r.n) SELECT n FROM r)", null },
        {
            // WITH RECURSIVE gives a set, with UNION ALL too (docs/skipped.md); this one gives a row for each way.
            "recursion-that-counts",
            "SELECT a.k, a.x, t.d, t.n FROM a, LATERAL (WITH MUTUALLY RECURSIVE r (d INT, n INT) AS (SELECT 0, a.k UNION ALL SELECT r.d + 1, b.y FROM r JOIN b ON b.k = r.n WHERE r.d < a.x) SELECT d, n FROM r) AS t",
            "SELECT a.k, a.x, t.d, t.n FROM a, LATERAL (WITH RECURSIVE r AS (SELECT 0 AS d, a.k AS n UNION ALL SELECT r.d + 1, b.y FROM r JOIN b ON b.k = r.n WHERE r.d < a.x) SELECT d, n FROM r) AS t"
        },
        { "recursion-over-a-cte", "SELECT a.k, a.x, (WITH RECURSIVE c AS (SELECT b.k, b.y FROM b WHERE b.y IS DISTINCT FROM a.x), r AS (SELECT a.k AS n UNION SELECT c.y FROM r JOIN c ON c.k = r.n) SELECT SUM(r.n) FROM r) AS n FROM a", null },
        { "recursion-that-starts-from-the-table", "SELECT a.k, a.x, (WITH RECURSIVE r AS (SELECT b.k, b.y FROM b WHERE b.k <> a.k UNION SELECT r.k, b.y FROM r JOIN b ON b.k = r.y) SELECT COUNT(*) FROM r WHERE r.y = a.x) AS n FROM a", null },
        { "recursion-that-reads-nothing-outside", "SELECT a.k, (WITH RECURSIVE r AS (SELECT b.k, b.y FROM b UNION SELECT r.k, b.y FROM r JOIN b ON b.k = r.y) SELECT COUNT(*) FROM r WHERE r.k = a.k) AS n FROM a", null },
        { "recursion-two-levels-out", "SELECT a.k, a.x, (SELECT SUM((WITH RECURSIVE r AS (SELECT b.y AS n UNION SELECT c.y FROM r JOIN b AS c ON c.k = r.n WHERE c.y IS DISTINCT FROM a.x) SELECT COUNT(*) FROM r)) FROM b WHERE b.k = a.k) AS n FROM a", null },
        { "recursion-with-a-scalar-inside", "SELECT a.k, (WITH RECURSIVE r AS (SELECT 0 AS n UNION SELECT r.n + 1 FROM r WHERE r.n < 4 AND (SELECT COUNT(*) FROM b WHERE b.y <= r.n AND b.k IS DISTINCT FROM a.k) <= 1) SELECT MAX(n) FROM r) AS m FROM a", null },
        {
            "mutual-recursion",
            "SELECT a.k, a.x, t.o, t.n FROM a, LATERAL (WITH MUTUALLY RECURSIVE even (n INT) AS (SELECT a.k UNION SELECT b.y FROM odd JOIN b ON b.k = odd.n), odd (n INT) AS (SELECT DISTINCT b.y FROM even JOIN b ON b.k = even.n WHERE b.y IS DISTINCT FROM a.x) SELECT 0 AS o, n FROM even UNION ALL SELECT 1, n FROM odd) AS t",
            "SELECT a.k, a.x, t.o, t.n FROM a, LATERAL (WITH RECURSIVE r AS (SELECT 0 AS o, a.k AS n UNION SELECT 1 - r.o, b.y FROM r JOIN b ON b.k = r.n WHERE r.o = 1 OR b.y IS DISTINCT FROM a.x) SELECT o, n FROM r) AS t"
        },
        {
            "mutual-recursion-in-a-scalar",
            "SELECT a.k, a.x, (WITH MUTUALLY RECURSIVE even (n INT) AS (SELECT a.k UNION SELECT b.y FROM odd JOIN b ON b.k = odd.n), odd (n INT) AS (SELECT DISTINCT b.y FROM even JOIN b ON b.k = even.n WHERE b.y IS DISTINCT FROM a.x) SELECT COUNT(*) FROM even) AS n FROM a",
            "SELECT a.k, a.x, (WITH RECURSIVE r AS (SELECT 0 AS o, a.k AS n UNION SELECT 1 - r.o, b.y FROM r JOIN b ON b.k = r.n WHERE r.o = 1 OR b.y IS DISTINCT FROM a.x) SELECT COUNT(*) FROM r WHERE o = 0) AS n FROM a"
        },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql, string? duckDbSql) => CorrelatedSubqueriesDuckDbTests.Check(name, sql, duckDbSql);
}
