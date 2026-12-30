// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.EndToEnd;

/// <summary><see cref="TrampolinePbtTests"/> for programs that look in the same table under the same key in several places
/// (docs/design-trampoline.md, One lookup for all branches).</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineSharedLookupsPbtTests
{
    /// <summary>The programs, whether they run in the linear mode, and how many lookups they have: each for itself, and shared.</summary>
    public static TheoryData<string, string, bool, int, int> Shared => new()
    {
        {
            // What the branches have in common and what not: a filter on what is found, the columns that are read. The last one reads the
            // key only, of which there is a table of its own.
            "ways",
            """
            WITH TRAMPOLINE w(b, n, start, at) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, id, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 + e.dst % 3 ELSE 0 END, w.n - 1, w.start, e.dst FROM w JOIN e ON w.at = e.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 + e.dst % 3 ELSE 0 END, w.n - 1, e.src, e.dst + 1 FROM w JOIN e ON w.at = e.src WHERE e.dst > w.start
              BRANCH 3: SELECT 0, w.n, 7, w.at FROM w JOIN e ON e.src = w.at)
            SELECT * FROM w
            """,
            true, 3, 2
        },
        {
            // More than the number of the branch says which rows a branch takes.
            "some-of-a-branch",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v, w.x FROM w JOIN f ON w.x = f.k WHERE w.y > 1 OR w.x = 2
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, f.v FROM w JOIN f ON w.x = f.k WHERE w.y IS NOT NULL)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // Each branch reads the whole row, so the rows go in as they are, with the branch's number for the use's.
            "the-whole-row",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT CAST(1 + id % 3 AS BIGINT), 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, COALESCE(f.v, 1), w.x + w.y FROM w LEFT JOIN f ON w.x = f.k WHERE w.y > 0 OR w.x > 1
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, w.y, COALESCE(f.v, w.x) FROM w LEFT JOIN f ON w.x = f.k
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, w.x FROM w LEFT JOIN f ON w.x = f.k WHERE f.v IS NULL OR f.v > w.y)
            SELECT * FROM w
            """,
            true, 3, 1
        },
        {
            // Rows of one branch, which no column tells apart, and by another column.
            "twice-in-a-branch",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, f.v, w.y FROM w JOIN f ON w.x = f.k
                        UNION ALL
                        SELECT CASE WHEN w.n > 1 THEN 1 ELSE 0 END, w.n - 1, w.x, f.v FROM w JOIN f ON w.y = f.k)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // One in the results of the other: these are two.
            "one-after-the-other",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, a.dst, c.dst FROM w JOIN e a ON w.x = a.src JOIN e c ON a.dst = c.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, c.dst, w.x FROM w JOIN e a ON w.y = a.src JOIN e c ON a.dst = c.src)
            SELECT * FROM w
            """,
            true, 4, 2
        },
        {
            // What follows a shared one is shared in its turn, a column of either type.
            "then-another-table",
            """
            WITH TRAMPOLINE w(b, n, x, r) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, CAST(y AS DOUBLE) FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v, w.r + 0.5 FROM w JOIN e ON w.x = e.src JOIN f ON e.dst = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x + f.v, CAST(e.dst AS DOUBLE) FROM w JOIN e ON w.x = e.src JOIN f ON e.dst = f.k WHERE w.r > 1.0)
            SELECT * FROM w
            """,
            true, 4, 2
        },
        {
            // Either of the two tables may be looked in once, but not both.
            "the-other-way-round",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w JOIN e ON w.x = e.src JOIN f ON e.dst = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN f ON w.x = f.k JOIN e ON f.v = e.src)
            SELECT * FROM w
            """,
            true, 4, 3
        },
        {
            // By another column of the table, in some of its rows, and in all: not the same.
            "not-the-same",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.x = e.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, e.src FROM w JOIN e ON w.x = e.dst
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.x = e.src WHERE e.dst > 2)
            SELECT * FROM w
            """,
            true, 3, 3
        },
        {
            // The same rows of a table, and a table that is a query.
            "in-a-query",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, m.v
                        FROM w JOIN e ON w.x = e.src AND e.dst > 1 JOIN (SELECT k, MAX(v) AS v FROM f GROUP BY k) m ON m.k = e.dst
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, m.v + 1
                        FROM w JOIN e ON w.x = e.src AND e.dst > 1 JOIN (SELECT k, MAX(v) AS v FROM f GROUP BY k) m ON m.k = e.dst)
            SELECT * FROM w
            """,
            true, 4, 2
        },
        {
            // By two columns, in either order.
            "by-two-columns",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.y, f.k FROM w JOIN f ON w.x = f.k AND w.y = f.v
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x, f.v FROM w JOIN f ON w.x = f.v AND f.k = w.y)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // By the table's INTEGER and by the same as a BIGINT.
            "of-two-types",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, CAST(y AS BIGINT) FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v, w.y FROM w JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x, CAST(f.v AS BIGINT) FROM w JOIN f ON w.y = f.k)
            SELECT * FROM w
            """,
            true, 2, 2
        },
        {
            // A NULL finds a NULL in one branch only.
            "null-or-not",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON w.x IS NOT DISTINCT FROM f.k
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON f.k IS NOT DISTINCT FROM w.x)
            SELECT * FROM w
            """,
            true, 3, 2
        },
        {
            // The same rows of the same table under the same columns, but a NULL finds a NULL only in the INTERSECT.
            "intersect-or-join",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN c.x > 1 THEN 0 ELSE 2 END, 1, c.x, c.y FROM (SELECT x, y FROM w INTERSECT SELECT k, v FROM f) c
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, d.v FROM w JOIN (SELECT DISTINCT k, v FROM f) d ON w.x = d.k AND w.y = d.v)
            SELECT * FROM w
            """,
            false, 2, 2
        },
        {
            // A query of all columns of a table is that table.
            "all-of-it",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, d.a FROM w JOIN (SELECT k AS b, v AS a FROM f) d ON w.x = d.b)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // Rows that find nothing stay, in one branch only if a pair is as it should be.
            "left",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, COALESCE(f.v, 1), w.y FROM w LEFT JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, f.v, f.k FROM w LEFT JOIN f ON w.x = f.k AND f.v > w.y
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, f.v FROM f RIGHT JOIN w ON w.x = f.k WHERE f.v IS NULL OR w.y > 1)
            SELECT * FROM w
            """,
            true, 3, 1
        },
        {
            // Rows that find nothing stay in one branch and go in the other.
            "left-or-not",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, f.v FROM w LEFT JOIN f ON w.x = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, f.v FROM w JOIN f ON w.x = f.k)
            SELECT * FROM w
            """,
            true, 2, 2
        },
        {
            // A value for each row, 0 where there is none.
            "scalar",
            """
            WITH TRAMPOLINE w(b, n, x, c) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, 0 FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.x + 1, (SELECT CAST(COUNT(*) AS INT) FROM f WHERE f.k = w.x) FROM w
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, (SELECT CAST(COUNT(*) AS INT) FROM f WHERE f.k = w.x), w.c FROM w WHERE w.c < 3)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // The join computes the value, which is of another type than what is grouped: a DECIMAL of another scale,
            "scalar-of-another-scale",
            """
            WITH TRAMPOLINE w(b, n, x, c) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, CAST(0 AS DOUBLE) FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.x + 1, CAST((SELECT MAX(CAST(v AS DECIMAL(10, 2))) * 1.25 FROM f WHERE f.k = w.x) AS DOUBLE) FROM w
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x, CAST((SELECT MAX(CAST(v AS DECIMAL(10, 2))) * 1.25 FROM f WHERE f.k = w.x) + 1 AS DOUBLE) FROM w WHERE w.c < 9 OR w.n = 3)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // or whether a condition on it holds.
            "scalar-that-is-a-condition",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.y, w.x FROM w WHERE (SELECT COUNT(*) + 1 FROM f WHERE f.k = w.x) > 1
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x + 1, w.y FROM w WHERE (SELECT COUNT(*) + 1 FROM f WHERE f.k = w.x) > 1)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // Nobody reads the value, but the table has it still.
            "scalar-that-nobody-reads",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 2, x, y FROM t
              BRANCH 1: SELECT CASE WHEN q.n > 0 THEN 2 ELSE 0 END, q.n - 1, q.x, q.y FROM (SELECT n, x, y, (SELECT MAX(v) FROM f WHERE f.k = w.x) AS m FROM w) q
              BRANCH 2: SELECT CASE WHEN q.n > 0 THEN 1 ELSE 0 END, q.n - 1, q.y, q.x FROM (SELECT n, x, y, (SELECT MAX(v) FROM f WHERE f.k = w.x) AS m FROM w) q)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // The rows of both are the same, but behind the first lookup only one of them says what was found.
            "one-tells-more",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, x, id FROM t
              BRANCH 1: SELECT CASE WHEN c.n > 0 THEN 1 ELSE 0 END, c.n - 1, e.dst, c.m FROM (SELECT n, x, (SELECT MAX(v) FROM f WHERE f.k = w.x) AS m FROM w) c JOIN e ON c.x = e.src
                        UNION ALL
                        SELECT CASE WHEN c.n > 0 THEN 1 ELSE 0 END, c.n - 1, e.dst, 7 FROM (SELECT n, x, (SELECT MAX(v) FROM f WHERE f.k = w.x) AS m FROM w) c JOIN e ON c.x = e.src)
            SELECT * FROM w
            """,
            true, 4, 2
        },
        {
            // In rounds each branch groups all that it finds, which takes one pass over all. The condition on the table makes it another.
            "each-groups",
            """
            WITH TRAMPOLINE w(b, n, x, c) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x, 0 FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.x, MAX(e.dst + 1) FROM w JOIN e ON w.x = e.src GROUP BY w.n, w.x
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, MIN(e.dst), w.c FROM w JOIN e ON w.x = e.src WHERE e.dst > 0 GROUP BY w.n, w.c
              BRANCH 3: SELECT DISTINCT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst, 0 FROM w JOIN e ON w.x = e.src)
            SELECT * FROM w
            """,
            false, 3, 2
        },
        {
            "exists",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 3, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.x + 1, w.y FROM w WHERE EXISTS (SELECT 1 FROM e WHERE e.src = w.x)
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, w.y, w.x FROM w WHERE EXISTS (SELECT 1 FROM e WHERE e.src = w.x)
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.y, w.x FROM w WHERE NOT EXISTS (SELECT 1 FROM e WHERE e.src = w.x))
            SELECT * FROM w
            """,
            true, 3, 2
        },
        {
            // What is found is read twice, by two unions.
            "read-twice",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, y FROM t
              BRANCH 1: WITH c AS (SELECT w.n AS n, w.y AS y, e.dst AS d FROM w JOIN e ON w.x = e.src)
                        SELECT CASE WHEN n > 0 THEN 2 ELSE 0 END, n - 1, d, y FROM c UNION ALL SELECT 0, n, y, d FROM c WHERE d > 2
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst, w.y FROM w JOIN e ON w.x = e.src)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // Labels that are BIGINT, and a constant that the branches do not have in common.
            "wide-labels",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT CAST(1 + id % 2 AS BIGINT), 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.x = e.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 2, w.b + e.dst FROM w JOIN e ON w.x = e.src)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // In rounds: what is found is counted, in each branch for itself.
            "in-rounds",
            """
            WITH TRAMPOLINE w(b, n, x, c) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, 0 FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, e.dst, CAST(COUNT(*) AS INT) FROM w JOIN e ON w.x = e.src GROUP BY w.n, e.dst
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, MIN(e.dst), w.c FROM w JOIN e ON w.x = e.src GROUP BY w.n, w.c)
            SELECT * FROM w
            """,
            false, 2, 1
        },
        {
            // Of the two parts that are grouped together only one has the key in the first column. What is grouped is computed of both,
            // behind them.
            "two-in-one-group",
            """
            WITH TRAMPOLINE w(b, n, x, c) BRANCH(b) AS (
              SELECT 1 + id % 2, 3, x, 0 FROM t
              BRANCH 1: WITH u AS (SELECT w.n AS n, w.x AS k, e.dst AS v FROM w JOIN e ON w.x = e.src WHERE w.c < 2
                                   UNION ALL SELECT w.n, e.dst, w.x FROM w JOIN e ON w.x = e.src WHERE w.c > 0),
                             d AS (SELECT n, k, v * 2 + 1 AS v FROM u WHERE v <> 3)
                        SELECT CASE WHEN d.n > 0 THEN 2 ELSE 0 END, d.n - 1, d.k, MAX(d.v) FROM d GROUP BY d.n, d.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst, w.c + 1 FROM w JOIN e ON w.x = e.src)
            SELECT * FROM w
            """,
            false, 3, 1
        },
        {
            // Rows of one lookup, some by the one column of them and some by the other. What computes those may raise, so the filters
            // stay behind the lookup, and both read all the columns, so they are of the same rows.
            "by-either-column",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, x, id FROM t
              BRANCH 1: SELECT CASE WHEN c.x > 1 THEN 1 ELSE 0 END, c.n - 1, c.x, c.y + c.q
                        FROM (SELECT *, (SELECT MAX(v) FROM f WHERE f.k = d.x) AS m FROM (SELECT n, x, y, 6 / (n * n + 1) AS p, 6 / (y * y + 1) AS q FROM w) d) c
                        WHERE c.p = 1 AND COALESCE(c.m, c.x) > 1
                        UNION ALL
                        SELECT 0, c.n, c.x + c.y, c.p
                        FROM (SELECT *, (SELECT MAX(v) FROM f WHERE f.k = d.x) AS m FROM (SELECT n, x, y, 6 / (n * n + 1) AS p, 6 / (y * y + 1) AS q FROM w) d) c
                        WHERE c.q = 3 AND c.m < 9)
            SELECT * FROM w
            """,
            true, 2, 1
        },
        {
            // Pairs without an equality, which are where the row and the entry meet, not where a key says. Each branch has a join
            // of its own behind them, which gives a row that has no pair its 0.
            "without-a-key",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 2, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, CAST((SELECT COUNT(*) FROM f WHERE f.v < w.x) AS INT), w.x FROM w
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, CAST((SELECT COUNT(*) FROM f WHERE f.v < w.x) AS INT) + 1, w.y FROM w)
            SELECT * FROM w
            """,
            false, 4, 3
        },
        {
            // Two lots of such pairs in one group: a column of the entry is the key, in another place in each. The lookup's own
            // place for the pairs says nothing of them behind what tells the two lots apart.
            "without-a-key-in-one-group",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, CAST(
                (SELECT COUNT(*) FROM (SELECT u.k, COUNT(*) AS c FROM (SELECT f.v AS k FROM f WHERE f.k < w.x UNION ALL SELECT f.k FROM f WHERE f.v <> w.x) AS u
                                       GROUP BY u.k) AS g WHERE g.c > 1) AS INT), w.y FROM w)
            SELECT * FROM w
            """,
            false, 3, 2
        },
    };

    private static readonly string[] Kinds = ["IncrementalJoinOp", "IncrementalLeftJoinOp", "BlockedJoinOp", "FilteredScalarJoinOp", "TrampolineLookupOp"];

    [Theory]
    [MemberData(nameof(Shared))]
    public void EveryStep_IsTheDefinition(string name, string query, bool linear, int apart, int shared)
    {
        var plan = TrampolineHarness.Resolve(query);
        Assert.Equal(linear, !Assert.Single(TrampolineHarness.Loops(plan)).Trampoline!.Staged);
        Assert.Equal((apart, shared), (Lookups(plan, false), Lookups(plan, true)));
        TrampolinePbtTests.Check(name, query, linear);
    }

    /// <summary>With several workers the rows of all branches go to the table's keys together: one exchange for them and one for what
    /// they send, where each branch had its own.</summary>
    [Theory]
    [InlineData(false, 6)]
    [InlineData(true, 2)]
    public void OnSeveralWorkers_TwoExchangesATick(bool shares, int exchanges)
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, start, at) BRANCH(b) AS (
              SELECT 1 + id % 3, id, x FROM t
              BRANCH 1: SELECT e.dst % 4, w.start, e.dst FROM w JOIN e ON w.at = e.src WHERE e.src < e.dst
              BRANCH 2: SELECT e.dst % 4, w.at, e.dst FROM w JOIN e ON w.at = e.src WHERE e.src < e.dst
              BRANCH 3: SELECT e.dst % 4, w.start, e.dst + 1 FROM w JOIN e ON w.at = e.src WHERE e.src < e.dst)
            SELECT * FROM w
            """);
        Assert.True(PlanToCircuit.TryCompileParallel(plan, 4, out var q, options: new CompileOptions { TrampolineSharesLookups = shares }));
        using (q)
        {
            Assert.All(q!.Circuit.Replicas, r => Assert.Equal(exchanges, Exchanges(r)));
        }
    }

    /// <summary>Every worker has its part of the pairs without a key, whether the branches look for themselves or together.</summary>
    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 2)]
    public void PairsWithoutAKey_AreOfAllWorkers(bool shares, int grids)
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, x, n) BRANCH(b) AS (
              SELECT 1 + id % 2, x, CAST(0 AS BIGINT) FROM t
              BRANCH 1: SELECT 0, w.x, (SELECT COUNT(*) FROM f WHERE f.v < w.x) FROM w
              BRANCH 2: SELECT 0, w.x, 1 + (SELECT COUNT(*) FROM f WHERE f.v < w.x) FROM w)
            SELECT * FROM w
            """);
        Assert.True(PlanToCircuit.TryCompileParallel(plan, 4, out var q, options: new CompileOptions { TrampolineSharesLookups = shares }));
        using (q)
        {
            Assert.All(q!.Circuit.Replicas, r => Assert.Equal(grids, Assert.Single(r.Operators.OfType<TrampolineOp>())
                .Circuit.Operators.Count(o => o.GetType().Name.StartsWith("GridExchange", StringComparison.Ordinal))));
        }
    }

    private static int Exchanges(Core.Circuit.RootCircuit replica) => Assert.Single(replica.Operators.OfType<TrampolineOp>())
        .Circuit.Operators.Count(o => o.GetType().Name.StartsWith("Exchange", StringComparison.Ordinal));

    private static int Exchanges(LogicalPlan plan, bool shares)
    {
        Assert.True(PlanToCircuit.TryCompileParallel(plan, 4, out var q, options: new CompileOptions { TrampolineSharesLookups = shares }));
        using (q)
        {
            return Exchanges(q!.Circuit.Replicas[0]);
        }
    }

    /// <summary>What a branch computes from what it finds, it computes for its own rows: here one divides by what is 0 in those of the
    /// other, which has fewer columns.</summary>
    [Fact]
    public void WhatABranchDividesBy_IsOfItsOwnRows()
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, x, y) BRANCH(b) AS (
              SELECT 1 + id, x, y FROM t
              BRANCH 1: SELECT 0, w.y, e.dst FROM w JOIN f ON w.x = f.k JOIN e ON e.src = 12 / f.v
              BRANCH 2: SELECT 0, g.v, 0 FROM w JOIN f ON w.x = f.k JOIN f g ON g.k = w.y)
            SELECT x, y FROM w
            """);
        Assert.Equal((4, 3), (Lookups(plan, false), Lookups(plan, true)));
        var q = PlanToCircuit.Compile(plan);
        q.Table("e").Push([([4, 9], 1)]);
        q.Table("f").Push([([1, 3], 1), ([2, 0], 1)]);
        q.Table("t").Push([([0, 1, 7], 1), ([1, 2, 1], 1)]);
        q.Step();
        Assert.Equal("(3,0)*1 (7,9)*1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>A filter that divides, over one that sees to it that it can, is asked second, whether the rows of the two are the same
    /// or not.</summary>
    [Theory]
    [InlineData("1", "c AS (SELECT n, x, y FROM w WHERE y > 1)", "", "12 / c.x > 1", "(1,1,5)*1 (2,2,6)*1 (9,2,5)*1 (9,3,6)*1")]
    [InlineData("1 + id % 2", "c AS (SELECT n, x, y FROM w WHERE y > 1)", "c.n = 1 AND ", "c.n = 2", "(1,2,6)*1 (9,3,5)*1")]
    [InlineData("1", "a AS (SELECT n, x, y FROM w WHERE y > 1), c AS (SELECT n, x, y FROM a WHERE 12 / x > 1)", "", "12 / c.x > 1", "(1,1,5)*1 (2,2,6)*1 (9,2,5)*1 (9,3,6)*1")]
    public void AFilterOverAnother_IsAskedSecond(string n, string of, string first, string second, string expected)
    {
        foreach (var (rounds, shares) in new[] { (false, false), (false, true), (true, false), (true, true) })
        {
            var q = PlanToCircuit.Compile(
                TrampolineHarness.Resolve($"""
                    WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
                      SELECT 1, {n}, x, y FROM t
                      BRANCH 1: WITH {of}
                                SELECT 0, c.n{(first.Length == 0 ? " * c.x" : "")}, c.x, f.v FROM c JOIN f ON c.x = f.k WHERE {first}12 / c.x > 1
                                UNION ALL SELECT 0, 9, c.x + c.n, f.v FROM c JOIN f ON c.x = f.k WHERE {second})
                    SELECT n, x, y FROM w
                    """, rounds),
                options: new CompileOptions { TrampolineSharesLookups = shares });
            q.Table("t").Push([([0, 0, null], 1), ([1, 1, 2], 1), ([2, 2, 4], 1)]);
            q.Table("f").Push([([1, 5], 1), ([2, 6], 1), ([0, 8], 1), ([4, 4], 1)]);
            q.Step();
            Assert.Equal(expected, TrampolineHarness.Show(q.Current));
        }
    }

    /// <summary>What the rows of a branch find is grouped where it was found, if that is by the key: there is no third exchange for each
    /// of them.</summary>
    [Theory]
    [InlineData("w.at", 4, 2)]
    [InlineData("e.dst", 6, 4)]
    public void WhatIsGroupedByTheKey_IsWhereItIsFound(string by, int apart, int shared)
    {
        var plan = TrampolineHarness.Resolve($"""
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1 + id % 2, 2, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, MAX(e.dst) FROM w JOIN e ON w.at = e.src GROUP BY w.n, {by}
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, MIN(e.dst) FROM w JOIN e ON w.at = e.src GROUP BY w.n, {by})
            SELECT * FROM w
            """);
        Assert.Equal((apart, shared), (Exchanges(plan, false), Exchanges(plan, true)));
    }

    /// <summary>But if two parts are grouped together, by the key in the one and by what was found in the other, the rows of a group come
    /// from more than one worker.</summary>
    [Fact]
    public void WhatIsGroupedByTheKeyInOnePartOnly_IsBroughtTogether()
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, x, y) BRANCH(b) AS (
              SELECT 1, x, y FROM t
              BRANCH 1: SELECT 0, u.k, SUM(u.v) FROM (SELECT w.x AS k, e.dst AS v FROM w JOIN e ON w.x = e.src WHERE w.y < 2
                                                      UNION ALL SELECT e.dst, w.x FROM w JOIN e ON w.x = e.src WHERE w.y > 0) u GROUP BY u.k
              BRANCH 2: SELECT 0, e.dst, w.y FROM w JOIN e ON w.x = e.src)
            SELECT x, y FROM w
            """);
        Assert.True(PlanToCircuit.TryCompileParallel(plan, 4, out var q));
        using (q)
        {
            q!.Table("t").Push(Enumerable.Range(0, 20).Select(i => (new object?[] { i, i, 1 }, 1L)));
            q.Table("e").Push(Enumerable.Range(0, 20).Select(i => (new object?[] { i, (i + 1) % 20 }, 1L)));
            q.Step();
            var sums = Enumerable.Range(0, 20).Select(k => $"({k},{((k + 1) % 20) + ((k + 19) % 20)})*1");
            Assert.Equal(string.Join(" ", sums.Order(StringComparer.Ordinal)), TrampolineHarness.Show(q.Current));
        }
    }

    /// <summary>Rows that have a default where a key is missing are most of them: they stay on their workers, also where the branches look
    /// them up together.</summary>
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public void AKeyThatMostRowsHave_IsSplit(bool shares, int splits)
    {
        var plan = TrampolineHarness.Resolve(
            """
            WITH TRAMPOLINE w(b, n, id, at) BRANCH(b) AS (
              SELECT 1 + id % 2, 2, id, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 2 ELSE 0 END, w.n - 1, w.id + COALESCE(e.dst, 0), w.at FROM w LEFT JOIN e ON e.src = COALESCE(w.at, -1)
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.id - COALESCE(e.dst, 1), w.at FROM w LEFT JOIN e ON e.src = COALESCE(w.at, -1))
            SELECT * FROM w
            """,
            rounds: true);
        var before = HotKeySplitMode.BuiltOnThisThread;
        Assert.True(PlanToCircuit.TryCompileParallel(plan, 4, out var q, options: new CompileOptions { TrampolineSharesLookups = shares }));
        using (q)
        {
            Assert.Equal(4 * splits, HotKeySplitMode.BuiltOnThisThread - before);
            q!.Table("t").Push(Enumerable.Range(0, 4000).Select(i => (new object?[] { i, i % 20 == 0 ? i % 100 : null, 0 }, 1L)));
            q.Table("e").Push(Enumerable.Range(0, 100).Select(i => (new object?[] { i, i + 1 }, 1L)));
            q.Step();
            var one = PlanToCircuit.Compile(plan);
            one.Table("t").Push(Enumerable.Range(0, 4000).Select(i => (new object?[] { i, i % 20 == 0 ? i % 100 : null, 0 }, 1L)));
            one.Table("e").Push(Enumerable.Range(0, 100).Select(i => (new object?[] { i, i + 1 }, 1L)));
            one.Step();
            Assert.Equal(TrampolineHarness.Show(one.Current), TrampolineHarness.Show(q.Current));
        }
    }

    /// <summary>Each of many lookups in a row is read by all branches. There are 4¹⁶ ways through them, and no part of the compiler
    /// takes them all.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ManyLookupsInARow_AreCompiledOnce(int workers)
    {
        const int depth = 16;
        var joins = string.Concat(Enumerable.Range(1, depth).Select(i => $" JOIN e e{i} ON e{i}.src = {(i == 1 ? "w.x" : $"e{i - 1}.dst")}"));
        var branches = string.Concat(Enumerable.Range(1, 4).Select(b => $" BRANCH {b}: SELECT 0, w.x + {b}, e{depth}.dst FROM w{joins}"));
        var plan = TrampolineHarness.Resolve(
            $"WITH TRAMPOLINE w(b, x, y) BRANCH(b) AS (SELECT 1 + id % 4, x, 0 FROM t{branches}) SELECT x, y FROM w");
        Assert.Equal((4 * depth, depth), (Lookups(plan, false), Lookups(plan, true)));
        Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var q, ArrowSqlSnapshotCodecs.Instance));
        using (q)
        {
            q!.Table("e").Push([([1, 2], 1), ([2, 1], 1)]);
            q.Table("t").Push(Enumerable.Range(0, 4).Select(i => (new object?[] { i, 1, 0 }, 1L)));
            q.Step();
            Assert.Equal("(2,1)*1 (3,1)*1 (4,1)*1 (5,1)*1", TrampolineHarness.Show(q.Current));
        }
    }

    /// <summary>With inputs that may be less than nothing nothing is shared: a row that finds two entries which make up for each other has
    /// found something for one of the branches and nothing for the other.</summary>
    [Fact]
    public void SignedInputs_ShareNothing()
    {
        SignedInputsMode.Enabled = true;
        try
        {
            var plan = TrampolineHarness.Resolve("""
                WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
                  SELECT 1 + id % 2, 1, x, y FROM t
                  BRANCH 1: SELECT 0, w.n, f.k, 1 FROM w LEFT JOIN f ON f.k = w.x
                  BRANCH 2: SELECT 0, 5, f.k, 1 FROM w LEFT JOIN f ON f.k = w.y)
                SELECT n, x, y FROM w
                """);
            Assert.Equal(2, Lookups(plan, true));
            var q = PlanToCircuit.Compile(plan);
            q.Table("t").Push([([0, 1, 2], 1), ([1, 1, 2], 1)]);
            q.Table("f").Push([([1, 5], 1), ([1, 6], -1)]);
            q.Step();
            Assert.Equal("(5,NULL,1)*1", TrampolineHarness.Show(q.Current));
        }
        finally
        {
            SignedInputsMode.Reset();
        }
    }

    /// <summary>A recursion in a branch reads what a lookup finds before the query around it does.</summary>
    [Fact]
    public void ARecursionOverWhatIsFound_IsCompiled()
    {
        var q = PlanToCircuit.Compile(TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, x) BRANCH(b) AS (
              SELECT 1, x FROM t
              BRANCH 1: WITH c AS (SELECT e.dst AS d FROM w JOIN e ON w.x = e.src)
                        SELECT 0, e.dst FROM (WITH RECURSIVE p(d) AS (SELECT d FROM c UNION SELECT p.d FROM p WHERE p.d < 0) SELECT * FROM p) q JOIN e ON q.d = e.src
                        UNION ALL SELECT 0, c.d FROM c)
            SELECT x FROM w
            """));
        q.Table("t").Insert(0, 1, 2);
        q.Table("e").Push([([1, 2], 1), ([2, 3], 1)]);
        q.Step();
        Assert.Equal("(2)*1 (3)*1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>What changes in a table and none of the readers sees sends nothing round, and what one of them sees only its rows.</summary>
    [Theory]
    [InlineData("t", "c.x < (SELECT MAX(id) FROM t)", "c.x < (SELECT MAX(id) FROM t)", 0)]
    [InlineData("f", "c.m > 2", "TRUE", 0)]
    [InlineData("f", "c.m > 6", "TRUE", 1)]
    [InlineData("f", "c.m <> 1", "c.m > 6", 1)]
    public void AChange_GoesRoundForThoseWhoSeeIt(string changed, string first, string second, int rows)
    {
        const string C = "(SELECT n, x, (SELECT MAX(v) FROM f WHERE f.k = w.x) AS m FROM w) c";
        var plan = TrampolineHarness.Resolve($"""
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1, 1, src FROM e
              BRANCH 1: SELECT 2, c.n, c.x + 1 FROM {C} WHERE {first} UNION ALL SELECT 2, c.n, c.x + 2 FROM {C} WHERE {second}
              BRANCH 2: SELECT 0, n, x FROM w)
            SELECT * FROM w
            """);
        var seen = "";
        foreach (var shares in new[] { false, true })
        {
            var q = PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolineSharesLookups = shares });
            Insert(q, "t", 100, 0, 0);
            q.Table("e").Push(Enumerable.Range(0, 10).Select(i => (new object?[] { i, 0 }, 1L)));
            q.Table("f").Push(Enumerable.Range(0, 10).Select(i => (new object?[] { i, 5 }, 1L)));
            q.Step();
            q.Table(changed).Insert(changed == "t" ? [101, 0, 0] : [3, 9]);
            q.Step();
            seen += $"{shares} {q.Circuit.Operators.OfType<TrampolineOp>().Single().LastInFlight}; ";
        }

        Assert.Equal($"False {rows}; True {rows}; ", seen);
    }

    /// <summary>Two look the same rows up in one table, but only the one says what an earlier lookup found: if that changes, the other's
    /// stay.</summary>
    [Fact]
    public void AChange_GoesRoundForTheOneOfTwoThatTellsIt()
    {
        const string C = "(SELECT n, x, (SELECT MAX(v) FROM f WHERE f.k = w.x) AS m FROM w) c JOIN e ON c.x = e.src";
        var plan = TrampolineHarness.Resolve($"""
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 1, src, 0 FROM e
              BRANCH 1: SELECT 2, c.n, c.x + e.dst, c.m FROM {C} UNION ALL SELECT 2, c.n, c.x + e.dst + 100, 7 FROM {C}
              BRANCH 2: SELECT 0, n, x, y FROM w)
            SELECT * FROM w
            """);
        foreach (var shares in new[] { false, true })
        {
            var q = PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolineSharesLookups = shares });
            q.Table("e").Push(Enumerable.Range(0, 10).Select(i => (new object?[] { i, 0 }, 1L)));
            q.Table("f").Push(Enumerable.Range(0, 10).Select(i => (new object?[] { i, 5 }, 1L)));
            q.Step();
            q.Table("f").Insert(3, 9);
            q.Step();
            Assert.Equal("(2,1,3,5)*-1 (2,1,3,9)*1", TrampolineHarness.Show(q.Current));

            // One that goes and one that comes, both of the first.
            Assert.Equal((shares, 2), (shares, q.Circuit.Operators.OfType<TrampolineOp>().Single().LastInFlight));
        }
    }

    /// <summary>The rows of two uses are read once if one of them has all the columns that are read. If neither has, they are not: there
    /// would be a row for each pair of what the two read.</summary>
    [Theory]
    [InlineData("w.y", "w.n", true)]
    [InlineData("w.y", "w.y + w.z", true)]
    [InlineData("w.y", "w.z", false)]
    public void TheSameRows_AreReadOnceIfOneTellsAll(string first, string second, bool once)
    {
        var plan = TrampolineHarness.Resolve($"""
            WITH TRAMPOLINE w(b, n, x, y, z) BRANCH(b) AS (
              SELECT 1, 1, x, y, id FROM t
              BRANCH 1: SELECT 0, w.n, e.dst, {first}, 0 FROM w JOIN e ON w.x = e.src UNION ALL SELECT 0, w.n, e.dst, 0, {second} FROM w JOIN e ON w.x = e.src)
            SELECT * FROM w
            """);
        Assert.Equal(once, TheJoin(plan).Left is not UnionAllPlan);
    }

    /// <summary>Uses that read different columns of a table look it up apart, whether for the same rows or not: together they would find
    /// for a row each pair of a value of the one column and a value of the other.</summary>
    [Theory]
    [InlineData("q.id", "q.id + 1", "", 1)]
    [InlineData("q.id", "q.y", "", 2)]
    [InlineData("q.id", "7", "", 2)]
    [InlineData("q.id", "7", "WHERE q.id > w.n", 1)]
    [InlineData("q.x", "7", "", 1)]
    [InlineData("q.id + q.y", "q.id", "WHERE q.y > w.n", 1)]
    [InlineData("q.id + q.y", "q.id", "WHERE q.x > w.n", 2)]
    public void ATable_IsLookedUpOnceByThoseWhoReadTheSameOfIt(string first, string second, string where, int shared)
    {
        foreach (var join in new[] { "JOIN", "LEFT JOIN" })
        {
            foreach (var rounds in new[] { false, true })
            {
                foreach (var next in new[] { "BRANCH 2:", "UNION ALL" })
                {
                    var plan = TrampolineHarness.Resolve($"""
                        WITH TRAMPOLINE w(b, n, at, found) BRANCH(b) AS (
                          SELECT 1 + src % 2, dst, src, 0 FROM e
                          BRANCH 1: SELECT 0, w.n, w.at, {first} FROM w {join} t q ON w.at = q.x
                          {next} SELECT 0, w.n, w.at, {second} FROM w {join} t q ON w.at = q.x {where})
                        SELECT * FROM w
                        """, rounds);
                    Assert.Equal((2, shared), (Lookups(plan, false), Lookups(plan, true)));
                }
            }
        }
    }

    /// <summary>Two uses of the same rows are one, and a third with rows of its own joins them: still each of the two sees only the change
    /// that it tells. One does not here, and it goes round thirty times.</summary>
    [Fact]
    public void AChange_GoesRoundForTheOneOfTwoThatTellsIt_AlsoWithAThird()
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 28, x, y FROM t
              BRANCH 1: SELECT 0, w.n, w.x, q.v FROM w LEFT JOIN f q ON q.k = w.y
                        UNION ALL SELECT 0, w.n, w.x, w.y FROM w LEFT JOIN f q ON q.k = w.y AND q.v > w.x
                        UNION ALL SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, w.x, w.y FROM w LEFT JOIN f q ON q.k = w.y WHERE q.v IS NULL OR w.x > 0)
            SELECT * FROM w
            """);
        Assert.Equal((3, 1), (Lookups(plan, false), Lookups(plan, true)));
        foreach (var shares in new[] { false, true })
        {
            var q = PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolineSharesLookups = shares });
            q.Table("t").Insert(1, 2, 3);
            q.Table("f").Insert(3, 1);
            q.Step();
            q.Table("f").Push([([3, 1], -1), ([3, 4], 1)]);
            q.Step();
            Assert.Equal((shares, 58), (shares, q.Current.Count));
            Assert.Equal((shares, 0), (shares, q.Circuit.Operators.OfType<TrampolineOp>().Single().LastInFlight));
        }
    }

    /// <summary>The counts by which a <c>NOT IN</c> over a column with NULLs is told are one subplan, however often it is written.</summary>
    [Fact]
    public void WhatACommonNotInCounts_IsLookedUpOnce()
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT x, 1, y FROM t
              BRANCH 1: SELECT 0, w.n, w.x FROM w WHERE w.x NOT IN (SELECT k FROM f)
              BRANCH 2: SELECT 0, w.n + 1, w.x FROM w WHERE w.x NOT IN (SELECT k FROM f))
            SELECT n, x FROM w
            """);
        Assert.Equal((4, 2), (Lookups(plan, false), Lookups(plan, true)));
        var q = PlanToCircuit.Compile(plan);
        q.Table("t").Push([([1, 1, 3], 1), ([2, 2, 4], 1), ([3, 2, 5], 1)]);
        q.Table("f").Insert(3, 1);
        q.Step();
        Assert.Equal("(2,4)*1 (2,5)*1", TrampolineHarness.Show(q.Current));
        q.Table("f").Push([([3, 1], -1), ([4, 1], 1)]);
        q.Step();
        Assert.Equal("(1,3)*1 (2,4)*-1", TrampolineHarness.Show(q.Current));
        q.Table("f").Insert(null, 1);
        q.Step();
        Assert.Equal("(1,3)*-1 (2,5)*-1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>The one row of the same two scalar subqueries is one table, in however many branches they are.</summary>
    [Fact]
    public void TheSameTwoScalars_AreOneRow()
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT id, 1, x FROM t
              BRANCH 1: SELECT 0, w.n + (SELECT MAX(k) FROM f), w.x + (SELECT MIN(v) FROM f) FROM w
              BRANCH 2: SELECT 0, w.n - (SELECT MAX(k) FROM f), w.x - (SELECT MIN(v) FROM f) FROM w)
            SELECT n, x FROM w
            """);
        Assert.Equal((2, 1), (Lookups(plan, false), Lookups(plan, true)));
        var q = PlanToCircuit.Compile(plan);
        q.Table("t").Push([([1, 10, 0], 1), ([2, 20, 0], 1)]);
        q.Table("f").Push([([3, 1], 1), ([4, 2], 1)]);
        q.Step();
        Assert.Equal("(-3,19)*1 (5,11)*1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>In front of a shared lookup the rows in flight are told apart in one pass, too, also where a branch reads them as a CTE:
    /// more branches are not more operators.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MoreBranches_AreNoMoreOperators(bool rounds)
    {
        int Operators(int branches)
        {
            var q = PlanToCircuit.Compile(TrampolineHarness.Resolve(
                $"WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (SELECT 1 + id % {branches}, 3, x FROM t"
                + string.Concat(Enumerable.Range(1, branches).Select(b =>
                    $" BRANCH {b}: WITH c AS (SELECT n + {b} AS n, x FROM w WHERE n > 0) SELECT {(b % branches) + 1}, c.n - {b + 1}, e.dst FROM c JOIN e ON c.x = e.src"))
                + ") SELECT * FROM w",
                rounds));
            return Assert.Single(q.Circuit.Operators.OfType<TrampolineOp>()).Circuit.Operators.Count;
        }

        Assert.Equal(Operators(2), Operators(12));
    }

    /// <summary>More uses than a word has bits, all of one table: the second look of a branch needs what the first one finds, that of
    /// another branch does not.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManyBranchesThatLookTwice_HaveTwoLookups(bool rounds)
    {
        const int branches = 50;
        var plan = TrampolineHarness.Resolve(
            "WITH TRAMPOLINE w(b, x) BRANCH(b) AS (SELECT id, x FROM t" + string.Concat(Enumerable.Range(1, branches).Select(b =>
                $" BRANCH {b}: SELECT 0, q.dst + {100 * b} FROM w JOIN e p ON w.x = p.src JOIN e q ON p.dst = q.src")) + ") SELECT x FROM w",
            rounds);
        Assert.Equal((2 * branches, 2), (Lookups(plan, false), Lookups(plan, true)));
        var q = PlanToCircuit.Compile(plan);
        q.Table("t").Push([([1, 1, 0], 1), ([branches, 2, 0], 1)]);
        q.Table("e").Push([([1, 2], 1), ([2, 3], 1), ([3, 4], 1)]);
        q.Step();
        Assert.Equal("(103)*1 (5004)*1", TrampolineHarness.Show(q.Current));
    }

    /// <summary>Two that read nothing of their rows: how many there are is all that is left of them, also after a restore.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowsOfWhichNothingIsRead_AreCounted(bool rounds)
    {
        var plan = TrampolineHarness.Resolve("""
            WITH TRAMPOLINE w(b, x) BRANCH(b) AS (
              SELECT 1, x FROM t
              BRANCH 1: SELECT 0, q.v FROM w, (SELECT MAX(v) AS v FROM f) q UNION ALL SELECT 0, q.v + 1 FROM w, (SELECT MAX(v) AS v FROM f) q
                        UNION ALL SELECT 0, (SELECT MIN(k) FROM f) + (SELECT MIN(k) FROM f) FROM w)
            SELECT x FROM w
            """, rounds);
        var store = new InMemoryTableFileSystem();
        var before = PlanToCircuit.Compile(plan, ArrowSqlSnapshotCodecs.Instance);
        before.Table("t").Push([([1, 1, 3], 1), ([2, 2, 4], 1), ([3, 2, 5], 1)]);
        before.Table("f").Push([([10, 100], 1), ([20, 200], 1)]);
        before.Step();
        Assert.Equal("(20)*3 (200)*3 (201)*3", TrampolineHarness.Show(before.Current));
        await Snapshot.WriteAsync(before.Circuit, store);
        var after = PlanToCircuit.Compile(plan, ArrowSqlSnapshotCodecs.Instance);
        await Snapshot.ReadAsync(after.Circuit, store);
        after.Table("t").Delete(1, 1, 3);
        after.Step();
        Assert.Equal("(20)*-1 (200)*-1 (201)*-1", TrampolineHarness.Show(after.Current));
    }

    /// <summary>Rows in flight go into a shared lookup as they are if the branch's number tells the uses apart and each reads the rest of
    /// the row: with less there would be more rows than one that it cannot tell apart.</summary>
    [Theory]
    [InlineData("", "w.y", "w.x = e.src", true)]
    [InlineData("WHERE w.n > 0", "w.y", "w.x = e.src WHERE w.y > 1", true)]
    [InlineData("", "7", "w.x = e.src", false)]
    [InlineData("", "7", "w.x = e.src WHERE w.y > 1", false)]
    [InlineData("", "w.x", "w.y = e.src", false)]
    [InlineData("WHERE w.n > 0 UNION ALL SELECT 2, w.n, w.y, e.dst FROM w JOIN e ON w.x = e.src WHERE w.n < 0", "w.y", "w.x = e.src", false)]
    public void TheWholeRow_GoesInAsItIs(string first, string read, string second, bool asItIs)
    {
        var plan = TrampolineHarness.Resolve($"""
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 1, x, y FROM t
              BRANCH 1: SELECT 2, w.n - 1, w.y, e.dst FROM w JOIN e ON w.x = e.src {first}
              BRANCH 2: SELECT 0, w.n, e.dst, {read} FROM w JOIN e ON {second})
            SELECT * FROM w
            """);
        var rows = Assert.IsType<UnionAllPlan>(TheJoin(plan).Left).Branches;
        Assert.Equal((asItIs, true), (rows.All(r => r is FilterPlan), rows.All(r => r is FilterPlan) || rows.All(r => r is ProjectPlan)));
    }

    // The one join that a trampoline is left with.
    private static JoinPlan TheJoin(LogicalPlan plan)
    {
        var joins = new HashSet<LogicalPlan>(ReferenceEqualityComparer.Instance);
        new PlanToCircuit.TrampolineProgram(Assert.Single(TrampolineHarness.Loops(plan)), CompileOptions.Default).Optimized().ForEach(Find);
        return Assert.IsType<JoinPlan>(Assert.Single(joins));

        void Find(LogicalPlan p)
        {
            if (p is JoinPlan)
            {
                joins.Add(p);
            }

            if (p is CteScanPlan c)
            {
                Find(c.Cte.Plan);
            }

            PlanToCircuit.ForEachChild(p, Find);
        }
    }

    private static void Insert(CompiledQuery q, string table, params object?[] row)
    {
        if (q.Inputs.ContainsKey(table))
        {
            q.Table(table).Insert(row);
        }
    }

    /// <summary>Random programs, also in others: sharing never makes a lookup more, and often some fewer.</summary>
    [Fact]
    public void OfAnyShape_NoneMore()
    {
        var (programs, share, saved) = (0, 0, 0);
        Gen.Int.Sample(
            seed =>
            {
                var r = new Random(seed);
                var shape = new TrampolineShape(r, errors: false, cyclic: r.Next(3) == 0);
                var sql = shape.Build();
                var plan = TrampolineHarness.Resolve(r.Next(3) == 0 ? shape.Within(sql) : sql, rounds: r.Next(4) == 0, TrampolineShape.G);
                var (apart, shared) = (Lookups(plan, false), Lookups(plan, true));
                Assert.True(shared <= apart, $"{shared} lookups instead of {apart}\n{sql}");
                Interlocked.Increment(ref programs);
                Interlocked.Add(ref share, shared < apart ? 1 : 0);
                Interlocked.Add(ref saved, apart - shared);
            },
            iter: OracleDepth.Iterations(1200));
        Assert.True(share * 8 > programs && saved * 4 > share * 5, $"{share} of {programs} programs share, {saved} lookups less");
    }

    private static int Lookups(LogicalPlan plan, bool shares) =>
        PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolineSharesLookups = shares })
            .Circuit.Operators.OfType<TrampolineOp>().Sum(Lookups);

    private static int Lookups(TrampolineOp trampoline) => trampoline.Circuit.Operators.Sum(o =>
        o is TrampolineOp inner ? Lookups(inner) : Kinds.Any(k => o.GetType().Name.StartsWith(k, StringComparison.Ordinal)) ? 1 : 0);
}
