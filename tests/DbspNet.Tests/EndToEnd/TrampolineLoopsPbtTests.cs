// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Tests.EndToEnd;

/// <summary><see cref="TrampolinePbtTests"/> for programs whose branches have loops of their own: every round's loop goes
/// its own way, whatever the other rounds' do.</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineLoopsPbtTests
{
    public static TheoryData<string, string> WithLoops => new()
    {
        {
            "recursion-in-a-branch",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1 + id % 2, 2, id FROM t
              BRANCH 1:
                WITH RECURSIVE r AS (SELECT n, at FROM w UNION SELECT r.n, e.dst FROM r JOIN e ON e.src = r.at)
                SELECT CASE WHEN n > 0 THEN 2 ELSE 0 END, n - 1, at FROM r
              BRANCH 2: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, (at + 1) % 5 FROM w)
            SELECT * FROM w
            """
        },
        {
            // What a branch finds is read by a trampoline of its own, and by what is around that.
            "trampoline-over-what-a-branch-finds",
            """
            WITH TRAMPOLINE w(b INTEGER, x INTEGER) BRANCH(b) AS (
              SELECT 1, x FROM t
              BRANCH 1: WITH c AS (SELECT e.dst AS d FROM w JOIN e ON w.x = e.src)
                        SELECT 0, e.dst FROM (WITH TRAMPOLINE p(b INTEGER, d INTEGER) BRANCH(b) AS (SELECT 1, d FROM c BRANCH 1: SELECT 0, p.d FROM p) SELECT d FROM p) q
                          JOIN e ON q.d = e.src
                        UNION ALL SELECT 0, c.d FROM c)
            SELECT * FROM w
            """
        },
        {
            // Every way is a row of its own.
            "recursion-that-counts",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 1, id FROM t
              BRANCH 1:
                WITH MUTUALLY RECURSIVE r (d INT, n INT, at INT) AS (
                  SELECT 0, n, at FROM w UNION ALL SELECT r.d + 1, r.n, e.dst FROM r JOIN e ON e.src = r.at WHERE r.d < 2)
                SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, at FROM r WHERE d = 2)
            SELECT * FROM w
            """
        },
        {
            "mutual-recursion-in-a-branch",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 1, id FROM t
              BRANCH 1:
                WITH MUTUALLY RECURSIVE
                  even (n INT, at INT) AS (SELECT n, at FROM w UNION SELECT odd.n, e.dst FROM odd JOIN e ON e.src = odd.at),
                  odd (n INT, at INT) AS (SELECT DISTINCT even.n, e.dst FROM even JOIN e ON e.src = even.at)
                SELECT CASE WHEN even.n > 0 THEN 1 ELSE 0 END, even.n - 1, even.at FROM even LEFT JOIN odd ON even.at = odd.at WHERE odd.at IS NULL)
            SELECT * FROM w
            """
        },
        {
            // A loop for each row of the round.
            "recursion-for-each-row",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 2, x FROM t
              BRANCH 1:
                SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, l.m
                FROM w, LATERAL (
                  WITH RECURSIVE r AS (SELECT w.at AS at UNION SELECT e.dst FROM r JOIN e ON e.src = r.at WHERE e.dst >= w.n)
                  SELECT MAX(at) AS m FROM r) l)
            SELECT * FROM w
            """
        },
        {
            // The same loop in every round.
            "recursion-beside-the-round",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 2, id FROM t
              BRANCH 1:
                WITH RECURSIVE r AS (SELECT src, dst FROM e UNION SELECT r.src, e.dst FROM r JOIN e ON e.src = r.dst)
                SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, r.dst FROM w JOIN r ON r.src = w.at WHERE r.dst <> w.at
                UNION ALL
                SELECT 0, -1, COUNT(*) FROM r)
            SELECT * FROM w
            """
        },
        {
            "trampoline-in-a-branch",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 2, x FROM t
              BRANCH 1:
                WITH TRAMPOLINE v(c, n, at, d) BRANCH(c) AS (
                  SELECT 1, n, at, 0 FROM w
                  BRANCH 1: SELECT CASE WHEN v.d >= v.n THEN 0 ELSE 1 END, v.n, e.dst, v.d + 1 FROM v JOIN e ON v.at = e.src)
                SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, at FROM v)
            SELECT * FROM w
            """
        },
        {
            // The inner one looks at the rows of its round together, and keeps its waves apart.
            "trampoline-in-a-branch-by-rounds",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1 + id % 2, 2, x FROM t
              BRANCH 1:
                WITH TRAMPOLINE v(c, n, at, d) BRANCH(c) AS (
                  SELECT 1 + COALESCE(at, 0) % 2, n, at, 1 FROM w
                  BRANCH 1: SELECT 3, n, at + 1, d FROM v
                  BRANCH 2: SELECT 3, n, at, d FROM v
                  BRANCH 3: SELECT CASE WHEN d > 0 THEN 1 ELSE 0 END, n, MIN(at), d - 1 FROM v GROUP BY n, d)
                SELECT CASE WHEN n > 0 THEN 2 ELSE 0 END, n - 1, at FROM v
              BRANCH 2: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, SUM(at) FROM w GROUP BY n)
            SELECT * FROM w
            """
        },
        {
            "trampoline-for-each-row",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 2, x FROM t
              BRANCH 1:
                SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, l.at
                FROM w, LATERAL (
                  WITH TRAMPOLINE v(c, at, d) BRANCH(c) AS (
                    SELECT 1, w.at, w.n
                    BRANCH 1: SELECT CASE WHEN v.d > 0 THEN 1 ELSE 0 END, e.dst, v.d - 1 FROM v JOIN e ON v.at = e.src AND e.dst <> w.n)
                  SELECT at FROM v) l)
            SELECT * FROM w
            """
        },
    };

    [Theory]
    [MemberData(nameof(WithLoops))]
    public void EveryStep_IsTheDefinition(string name, string query) =>
        TrampolinePbtTests.Check(name, query, linear: false, asRecursion: false);
}

/// <summary><see cref="TrampolineCorrelated"/> for programs whose branches have loops of their own.</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineCorrelatedLoopsPbtTests
{
    public static TheoryData<string, string, string> Programs => TrampolineCorrelated.Programs(TrampolineLoopsPbtTests.WithLoops);

    [Theory]
    [MemberData(nameof(Programs))]
    public void EveryOuterRow_HasTheProgramWithItsValues(string name, string query, string filtered) =>
        TrampolineCorrelated.Check(name, query, filtered, linear: false);
}
