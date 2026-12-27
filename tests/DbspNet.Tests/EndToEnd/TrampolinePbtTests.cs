// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Trampolines over random steps of inserts and deletes: after every step the sum of the outputs is what the
/// definition gives over the tables as they stand (<see cref="TrampolineHarness.ByDefinition"/>), however the
/// trampoline runs: linear, in small blocks, in rounds, or on the nested circuit as the recursion it is equivalent to.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolinePbtTests
{
    /// <summary>Programs whose branches treat rows one by one.</summary>
    public static TheoryData<string, string> Linear => new()
    {
        {
            // Joins by a WHERE: with the round first, last or between two tables, and with a comparison before the equality.
            "commas",
            """
            WITH TRAMPOLINE w(b, n, x) BRANCH(b) AS (
              SELECT 1 + id % 3, 2, x FROM t
              BRANCH 1: SELECT 2, w.n, e.dst FROM w, e WHERE w.n < e.dst AND w.x = e.src
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 + e.dst % 3 ELSE 0 END, w.n - 1, f.v FROM f, w, e WHERE f.k = w.x AND e.src = f.v
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, a.dst FROM e a, e, w WHERE a.src = e.dst AND w.x + 1 = e.src)
            SELECT * FROM w
            """
        },
        {
            "gcd",
            """
            WITH TRAMPOLINE g(b, id, x, y) BRANCH(b) AS (
              SELECT 1, id, COALESCE(x, 0), COALESCE(y, 0) FROM t
              BRANCH 1: SELECT CASE WHEN y = 0 THEN 0 ELSE 1 END, id, CASE WHEN y = 0 THEN x ELSE y END,
                               CASE WHEN y = 0 THEN 0 ELSE x % y END FROM g)
            SELECT * FROM g
            """
        },
        {
            "walk",
            """
            WITH TRAMPOLINE w(b, n, start, at) BRANCH(b) AS (
              SELECT 1, 3, id, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 1 THEN 1 ELSE 0 END, w.n - 1, w.start, e.dst FROM w JOIN e ON w.at = e.src)
            SELECT * FROM w
            """
        },
        {
            // Two states, each with a lookup of its own; the rows change places.
            "two-lookups",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT id % 3, 4, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n = 0 THEN 0 ELSE 2 END, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src
              BRANCH 2: SELECT 1, w.n - 1, f.v FROM w JOIN f ON w.at = f.k WHERE w.n > 0)
            SELECT * FROM w
            """
        },
        {
            "one-lookup-twice",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 3, x, y FROM t
              BRANCH 1: SELECT CASE WHEN w.n <= 1 THEN 0 ELSE 1 END, w.n - 1, a.dst, c.dst
                        FROM w JOIN e a ON w.x = a.src JOIN e c ON w.y = c.src)
            SELECT * FROM w
            """
        },
        {
            // Both polarities of a lookup, of the same table too.
            "semi-and-anti",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 3, src FROM e
              BRANCH 1: SELECT 1, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src
                          WHERE w.n > 0 AND NOT EXISTS (SELECT 1 FROM f WHERE f.k = e.dst)
                        UNION ALL
                        SELECT 0, w.n, w.at FROM w WHERE EXISTS (SELECT 1 FROM f WHERE f.v = w.at))
            SELECT * FROM w
            """
        },
        {
            // What the branches read is a query itself, an aggregate among them.
            "derived-lookup",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, m.dst
                        FROM w JOIN (SELECT src, MAX(dst) AS dst FROM e GROUP BY src) m ON w.at = m.src)
            SELECT * FROM w
            """
        },
        {
            // Ends only where no cycle is reached: a row taken back must not stay because a new edge, out of
            // reach now, leads back to it.
            "reached",
            """
            WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
              SELECT 1, id FROM t
              BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, e.dst FROM w JOIN e ON w.at = e.src)
            SELECT * FROM w
            """
        },
        {
            // The same where a row of a table ends the way, not begins it.
            "until-stopped",
            """
            WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
              SELECT 1, id FROM t
              BRANCH 1: SELECT 0, at FROM w
                        UNION ALL
                        SELECT 1, (at + 1) % 5 FROM w WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = w.at))
            SELECT * FROM w
            """
        },
        {
            // A row of a table takes a row out of the start.
            "start-that-stops",
            """
            WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
              SELECT 1, id FROM t WHERE NOT EXISTS (SELECT 1 FROM f WHERE f.k = t.id)
              BRANCH 1: SELECT 0, at FROM w UNION ALL SELECT 1, e.dst FROM w JOIN e ON w.at = e.src)
            SELECT * FROM w
            """
        },
        {
            // The same of what a branch reads, in each way a query takes rows out.
            "lookups-that-stop",
            """
            WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
              SELECT 1, id FROM t
              BRANCH 1: SELECT 0, at FROM w
                        UNION ALL SELECT 2, s.dst FROM w JOIN (SELECT src, dst FROM e EXCEPT SELECT k, v FROM f) s ON w.at = s.src
              BRANCH 2: SELECT 0, at FROM w
                        UNION ALL SELECT 1, p.dst FROM w JOIN (
                          SELECT e.src, e.dst FROM e LEFT JOIN f ON f.k = e.dst AND f.v > e.src WHERE f.k IS NULL) p ON w.at = p.src)
            SELECT * FROM w
            """
        },
        {
            // The old and the new graph are acyclic, both together are not.
            "ranked-paths",
            """
            WITH TRAMPOLINE w(b, at) BRANCH(b) AS (
              SELECT DISTINCT 1, src FROM e
              BRANCH 1: SELECT 0, at FROM w
                        UNION ALL
                        SELECT 1, up.dst FROM w JOIN (
                          SELECT DISTINCT e.src, e.dst FROM e
                          JOIN (SELECT k, MAX(v) AS v FROM f GROUP BY k) a ON a.k = e.src
                          JOIN (SELECT k, MAX(v) AS v FROM f GROUP BY k) b ON b.k = e.dst WHERE b.v > a.v) up
                        ON w.at = up.src)
            SELECT * FROM w
            """
        },
        {
            "unnest",
            """
            WITH TRAMPOLINE w(b, n, at) BRANCH(b) AS (
              SELECT 1, 2, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, u.v FROM w, UNNEST([w.at, w.at + w.n]) AS u(v))
            SELECT * FROM w
            """
        },
        {
            // Labels the text of the query does not tell.
            "computed-labels",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT COALESCE(y % 3, 0), 4, id FROM t
              BRANCH 2: SELECT v % 3, n - 1, v + 1 FROM w WHERE n > 0
              BRANCH 1: SELECT 2 * (n % 2), n - 1, v FROM w WHERE n > 0)
            SELECT * FROM w
            """
        },
        {
            "tee",
            """
            WITH RECURSIVE w(b, n, at) USING TRAMPOLINE (b) AS (
              (SELECT id % 3, 3, x FROM t)
              BRANCH 1 TEE: (SELECT CASE WHEN w.n > 1 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src)
              BRANCH 2 MERGE: (SELECT 1, w.n, w.at + 1 FROM w))
            SELECT * FROM w
            """
        },
        {
            "emit-distinct",
            """
            WITH RECURSIVE w(b, n, at) USING TRAMPOLINE (b) EMIT DISTINCT AS (
              (SELECT 1, 3, src FROM e)
              BRANCH 1 TEE: (SELECT CASE WHEN w.n > 1 THEN 1 ELSE 0 END, w.n - 1, e.dst FROM w JOIN e ON w.at = e.src))
            SELECT * FROM w
            """
        },
    };

    [Theory]
    [MemberData(nameof(Linear))]
    public void Linear_EveryStep_IsTheDefinition(string name, string query)
    {
        Assert.False(Assert.Single(TrampolineHarness.Loops(TrampolineHarness.Resolve(query))).Trampoline!.Staged, name);
        Check(name, query, linear: true);
    }

    /// <param name="Name">What a failure calls it.</param>
    /// <param name="Plan">The query's plan.</param>
    /// <param name="Options">How it is compiled.</param>
    /// <param name="Workers">On how many workers it runs.</param>
    /// <param name="GoOnAfter">The thread that runs a tick for all workers stops at every so many places where it can.</param>
    private sealed record Way(string Name, Func<string, LogicalPlan> Plan, CompileOptions Options, int Workers = 1, int? GoOnAfter = null)
    {
        public TrampolineRunning Run(LogicalPlan plan)
        {
            var asked = 0;
            var options = GoOnAfter is { } n
                ? Options with { TrampolineTogether = new(int.MaxValue) { Enough = () => ++asked % n == 0 } }
                : Options;
            return new TrampolineRunning(plan, options, Workers, Name);
        }
    }

    private static List<Way> Ways(bool linear, bool asRecursion, bool parallel, bool runs)
    {
        LogicalPlan Own(string q) => TrampolineHarness.Resolve(q);
        LogicalPlan Optimized(string q) => PlanOptimizer.Optimize(Own(q));
        List<Way> ways =
        [
            new("own mode", Own, new CompileOptions()),
            new("own mode, structural", Own, new CompileOptions { ShareArrangements = true }),
            new("own mode, optimized", Optimized, new CompileOptions()),
            new("own mode, spine", Optimized, new CompileOptions { TraceFamily = TraceFamily.Spine }),
        ];
        if (parallel)
        {
            ways.Add(new("two workers", Own, new CompileOptions(), Workers: 2));
            ways.Add(new("two workers, each at its part", Optimized, new CompileOptions { TrampolineTogether = null }, Workers: 2));
            ways.Add(new("three workers, one for all now and then", Own, new CompileOptions(), Workers: 3, GoOnAfter: 7));
            ways.Add(new("five workers", Optimized, new CompileOptions { TrampolineTickRows = 2 }, Workers: 5));
        }

        if (asRecursion)
        {
            ways.Add(new("recursion", Own, new CompileOptions { TrampolinesAsRecursion = true }));
        }

        if (linear)
        {
            ways.Add(new("one row a tick", Optimized, new CompileOptions { TrampolineTickRows = 1 }));
            ways.Add(new("three rows a tick", Own, new CompileOptions { TrampolineTickRows = 3 }));
            ways.Add(new("rounds", q => TrampolineHarness.Resolve(q, rounds: true), new CompileOptions()));
            ways.Add(new("rounds, optimized", q => PlanOptimizer.Optimize(TrampolineHarness.Resolve(q, rounds: true)), new CompileOptions()));
            ways.Add(new("rounds, recursion", q => TrampolineHarness.Resolve(q, rounds: true), new CompileOptions { TrampolinesAsRecursion = true }));
        }

        if (runs)
        {
            ways.Add(new("round by round", Optimized, new CompileOptions { TrampolineRuns = null }));
            ways.Add(new("interpreted runs of three", Own, new CompileOptions { TrampolineRuns = new(3, int.MaxValue) }));
            ways.Add(new("compiled runs of two", Optimized, new CompileOptions { TrampolineRuns = new(2, 0) }));
            ways.Add(new("compiled runs", Own, new CompileOptions { TrampolineRuns = new(BurstsBeforeFaster: 0) }));
            ways.Add(new("compiled runs, by rounds", q => TrampolineHarness.Resolve(q, rounds: true), new CompileOptions { TrampolineRuns = new(5, 0) }));
            ways.Add(new("compiled runs, two workers", Own, new CompileOptions { TrampolineRuns = new(7, 0) }, Workers: 2));
        }

        return ways;
    }

    private sealed class Together(List<TrampolineRunning> queries) : IDisposable
    {
        public void Dispose() => queries.ForEach(q => q.Dispose());
    }

    /// <summary>The programs that do not run on several workers, and why.</summary>
    private static readonly Dictionary<string, string> OnOneWorker = new(StringComparer.Ordinal)
    {
        ["recursion-in-a-branch"] = "recursive CTE",
        ["recursion-that-counts"] = "recursive CTE",
        ["mutual-recursion-in-a-branch"] = "recursive CTE",
        ["recursion-for-each-row"] = "recursive CTE",
        ["recursion-beside-the-round"] = "recursive CTE",
    };

    private static readonly Gen<int?> Value = Gen.Int[0, 5].Select(n => n == 5 ? (int?)null : n);

    // A table, a row of it and whether it is added; a row that is not there is not taken away.
    private static readonly Gen<(string Table, StructuralRow Row, bool Add)> Change = Gen.Select(
        Gen.Int[0, 2], Value, Value, Value, Gen.Int[0, 4],
        (table, a, b, c, add) => table switch
        {
            0 => ("e", new StructuralRow(a ?? 0, b ?? 1), add < 3),
            1 => ("f", new StructuralRow(a, b), add < 3),
            _ => ("t", new StructuralRow(a ?? 0, b, c), add < 3),
        });

    // The nested circuit has no windows (asRecursion false).
    internal static void Check(string name, string query, bool linear, bool asRecursion = true, bool runs = false) =>
        Check(name, query, linear, asRecursion, runs, tables => TrampolineHarness.ByDefinition(query, tables, maxRounds: 30), iterations: 100);

    /// <param name="name">Its name in <see cref="OnOneWorker"/>.</param>
    /// <param name="query">The query.</param>
    /// <param name="linear">Whether it runs in the linear mode.</param>
    /// <param name="asRecursion">Whether the nested circuit runs it too.</param>
    /// <param name="runs">Whether it runs as runs.</param>
    /// <param name="definition">What it gives over tables; null if it does not end.</param>
    /// <param name="iterations">How many histories of the tables, at the full depth of <see cref="OracleDepth"/>.</param>
    internal static void Check(
        string name, string query, bool linear, bool asRecursion, bool runs,
        Func<Dictionary<string, ZSet<StructuralRow, Z64>>, ZSet<StructuralRow, Z64>?> definition, int iterations)
    {
        var blockers = PlanToCircuit.ParallelBlockers(TrampolineHarness.Resolve(query)).Distinct().Order(StringComparer.Ordinal);
        var actual = string.Join("; ", blockers);
        Assert.True(OnOneWorker.GetValueOrDefault(name, string.Empty) == actual, actual);
        var parallel = !OnOneWorker.ContainsKey(name);
        var ways = Ways(linear, asRecursion, parallel, runs);
        var plans = ways.Select(w => w.Plan(query)).ToList();
        Gen.Select(Change.Array[0, 6].Array[1, 6], Gen.Bool).Sample(
            (steps, spilling) =>
            {
                // What a step holds goes to blocks two rows at a time, as it does when there is too much of it.
                using var spill = spilling ? SpillSettings.UseStepSpill(rows: 0, forcedChunk: 2) : null;
                var queries = plans.Zip(ways, (p, w) => w.Run(p)).ToList();
                using var all = new Together(queries);
                var tables = new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal);
                foreach (var step in steps)
                {
                    var after = new Dictionary<string, ZSet<StructuralRow, Z64>>(tables, StringComparer.Ordinal);
                    var changes = new List<(string Table, StructuralRow Row, bool Add)>();
                    foreach (var (table, row, add) in step)
                    {
                        var rows = after.GetValueOrDefault(table, ZSet<StructuralRow, Z64>.Empty);
                        if (add || rows.WeightOf(row).Value > 0)
                        {
                            after[table] = rows + ZSet.Singleton(row, add ? Z64.One : new Z64(-1));
                            changes.Add((table, row, add));
                        }
                    }

                    // A step after which the program does not end is not taken.
                    if (definition(after) is not { } expected)
                    {
                        continue;
                    }

                    tables = after;
                    foreach (var (table, row, add) in changes)
                    {
                        foreach (var q in queries)
                        {
                            q.Change(table, row, add);
                        }
                    }

                    Assert.Equal(TrampolineHarness.Show(expected), TrampolineHarness.Show(TrampolineHarness.Batch(plans[0], tables)));
                    for (var i = 0; i < queries.Count; i++)
                    {
                        queries[i].Step();
                        Assert.True(
                            TrampolineHarness.Show(expected) == TrampolineHarness.Show(queries[i].Sum),
                            $"{ways[i].Name}: expected {TrampolineHarness.Show(expected)}, got {TrampolineHarness.Show(queries[i].Sum)}");
                    }
                }
            },
            iter: OracleDepth.Iterations(iterations));
    }
}

/// <summary><see cref="TrampolinePbtTests"/> for programs that run round by round.</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineRoundsPbtTests
{
    /// <summary>Programs with a branch that looks at several rows of a round.</summary>
    public static TheoryData<string, string> InRounds => new()
    {
        {
            "commas-in-rounds",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT DISTINCT 1 + src % 2, 2, src, dst FROM e
              BRANCH 1: SELECT DISTINCT CASE WHEN p.n > 0 THEN 1 + q.y % 2 ELSE 0 END, p.n - 1, p.x, q.y FROM w p, w q WHERE p.y = q.x AND p.n = q.n
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, m.k, w.y
                        FROM w, (SELECT k, COUNT(*) AS c FROM f GROUP BY k) m, t WHERE m.c = w.n AND w.x = t.id AND m.k = t.x)
            SELECT * FROM w
            """
        },
        {
            "least-label",
            """
            WITH TRAMPOLINE w(b, n, v, l) BRANCH(b) AS (
              SELECT DISTINCT 1, 0, src, src FROM e
              BRANCH 1: SELECT CASE WHEN n >= 3 THEN 0 ELSE 1 END, n + 1, v, MIN(l)
                        FROM (SELECT n, v, l FROM w UNION ALL SELECT w.n, e.dst, w.l FROM w JOIN e ON w.v = e.src) c GROUP BY n, v)
            SELECT * FROM w
            """
        },
        {
            // A global aggregate, its input filtered away in some rounds.
            "gather",
            """
            WITH TRAMPOLINE w(b, n, v, c) BRANCH(b) AS (
              SELECT 1, id, x, 0 FROM t
              BRANCH 1: SELECT 2, MAX(n), CAST(SUM(v) AS INT), CAST(COUNT(*) AS INT) FROM w WHERE v > 1
              BRANCH 2: SELECT CASE WHEN c > 0 THEN 0 ELSE 1 END, n, v, c FROM w WHERE n IS NOT NULL OR c > 0
                        UNION ALL SELECT 0, NULL, NULL, c FROM w WHERE n IS NULL)
            SELECT * FROM w
            """
        },
        {
            // Rows of runs of different lengths arrive in different rounds.
            "late-arrivals",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT 1, id % 3, x FROM t
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 2 END, n - 1, v FROM w
              BRANCH 2: SELECT 0, CAST(COUNT(*) AS INT), v FROM w GROUP BY v HAVING COUNT(*) > 0)
            SELECT * FROM w
            """
        },
        {
            "windows",
            """
            WITH TRAMPOLINE w(b, n, g, v) BRANCH(b) AS (
              SELECT 1, 2, id % 2, x FROM t
              BRANCH 1: SELECT 2, n, g, CAST(ROW_NUMBER() OVER (PARTITION BY g ORDER BY v, n) AS INT) FROM w
              BRANCH 2: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, v % 2, CAST(SUM(v) OVER (PARTITION BY g) AS INT) FROM w)
            SELECT * FROM w
            """
        },
        {
            "lag",
            """
            WITH TRAMPOLINE w(b, n, id, v) BRANCH(b) AS (
              SELECT 1, 2, id, x FROM t
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, id, LAG(v) OVER (ORDER BY id, v) FROM w)
            SELECT * FROM w
            """
        },
        {
            "top-k",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT 1, 2, x FROM t
              BRANCH 1: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, w.n - 1, e.dst
                        FROM (SELECT n, v FROM w ORDER BY v, n LIMIT 2) w JOIN e ON w.v = e.src)
            SELECT * FROM w
            """
        },
        {
            "self-join",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, src, dst FROM e
              BRANCH 1: SELECT DISTINCT CASE WHEN a.n > 0 THEN 1 ELSE 0 END, a.n - 1, a.x, c.y FROM w a JOIN w c ON a.y = c.x)
            SELECT * FROM w
            """
        },
        {
            // Nothing but the join looks at two rows of a round.
            "self-join-of-all",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 1, src, dst FROM e
              BRANCH 1: SELECT CASE WHEN a.n > 0 THEN 1 ELSE 0 END, a.n - 1, a.x, c.y FROM w a JOIN w c ON a.y = c.x)
            SELECT * FROM w
            """
        },
        {
            // The rows of f that find none go on, in the round after.
            "full-join-that-goes-on",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, x, y FROM t
              BRANCH 1: SELECT CASE WHEN m.n > 0 THEN 1 ELSE 0 END, m.n - 1, COALESCE(w.x, f.k), f.v
                        FROM w FULL JOIN f ON w.y = f.k CROSS JOIN (SELECT MAX(n) AS n FROM w) m)
            SELECT * FROM w
            """
        },
        {
            "set-operations",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT id % 3, 3, x FROM t
              BRANCH 1: SELECT 2, n - 1, v FROM w WHERE n > 0 UNION SELECT 2, 0, v FROM f
              BRANCH 2: SELECT * FROM (SELECT 1, n, v FROM w WHERE n > 0 EXCEPT SELECT 1, 2, v FROM f) a
                        UNION ALL SELECT * FROM (SELECT 0, 0, v FROM w INTERSECT SELECT 0, 0, k FROM f) b)
            SELECT * FROM w
            """
        },
        {
            "not-exists-in-the-round",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 3, src, dst FROM e
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, x, y FROM w WHERE NOT EXISTS (SELECT 1 FROM w o WHERE o.x = w.y)
                        UNION ALL SELECT 0, n, x, y FROM w WHERE x IN (SELECT y FROM w))
            SELECT * FROM w
            """
        },
        {
            "scalar-of-the-round",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT 1, 3, x FROM t
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, v - (SELECT MIN(v) FROM w) FROM w WHERE v < (SELECT MAX(v) FROM w) + n)
            SELECT * FROM w
            """
        },
        {
            "correlated-in-the-round",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, src, dst FROM e
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, x, (SELECT MAX(o.y) FROM w o WHERE o.x = w.y) FROM w)
            SELECT * FROM w
            """
        },
        {
            "outer-joins",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT id % 4, 3, x, y FROM t
              BRANCH 1: SELECT 2, w.n - 1, w.x, f.v FROM w LEFT JOIN f ON w.y = f.k
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, f.k, w.y FROM w RIGHT JOIN f ON w.x = f.v
              BRANCH 3: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, COALESCE(w.n, 0) - 1, w.x, f.v FROM w FULL JOIN f ON w.x = f.k)
            SELECT * FROM w
            """
        },
        {
            // The closest row of a table, of the round for a table's row, and of the round for a row of the round.
            "asof",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT id % 5, 3, x, y FROM t
              BRANCH 1: SELECT 2, w.n - 1, w.x, e.dst FROM w ASOF JOIN e ON w.x = e.src AND w.y >= e.dst
              BRANCH 2: SELECT CASE WHEN w.n > 0 THEN 3 ELSE 0 END, w.n - 1, f.k, w.y FROM f ASOF LEFT JOIN w ON f.k = w.x AND f.v < w.y
              BRANCH 3: SELECT CASE WHEN o.n > 0 THEN 1 ELSE 0 END, o.n - 1, o.x, w.y
                        FROM w AS o ASOF LEFT JOIN w ON o.y > w.y AND o.x <> w.x AND o.n > 1
              BRANCH 4: SELECT 0, COUNT(*), MAX(e.dst), 0 FROM w ASOF JOIN e ON w.x = e.src AND w.y > e.dst)
            SELECT * FROM w
            """
        },
        {
            // Queries of a branch that do not read the round are given once for each round that reaches it.
            "beside-the-round",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT 1, id % 3, x FROM t
              BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 2 END, n - 1, v FROM w
              BRANCH 2: SELECT 0, k, v FROM f UNION ALL SELECT 0, -7, CAST(COUNT(*) AS INT) FROM e)
            SELECT * FROM w
            """
        },
        {
            "constant-branch",
            """
            WITH TRAMPOLINE w(b, n) BRANCH(b) AS (
              SELECT COALESCE(x % 4, 0), y FROM t
              BRANCH 1: SELECT 2, 7
              BRANCH 2: SELECT 0, n FROM w
              BRANCH 3: SELECT v.a, v.c FROM (VALUES (1, 1), (2, 5), (0, 9)) v(a, c))
            SELECT * FROM w
            """
        },
        {
            "cte-in-a-branch",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1, 2, src, dst FROM e
              BRANCH 1: WITH c AS (SELECT n, x, MAX(y) AS y FROM w GROUP BY n, x)
                        SELECT CASE WHEN a.n > 0 THEN 1 ELSE 0 END, a.n - 1, a.x, d.y FROM c a JOIN c d ON a.y = d.x)
            SELECT * FROM w
            """
        },
        {
            "tables-against-the-round",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT 1, 2, x FROM t
              BRANCH 1: SELECT 2, 1, e.dst FROM e WHERE e.src IN (SELECT v FROM w)
              BRANCH 2: SELECT 0, 0, e.dst FROM e WHERE e.src NOT IN (SELECT v FROM w))
            SELECT * FROM w
            """
        },
    };

    /// <summary>Whether a program has windows, ASOF joins or loops of its own, which the nested circuit does not run.</summary>
    internal static bool HasWindows(string name) =>
        name is "windows" or "lag" or "top-k" or "asof" or "waves-in-subqueries" || TrampolineLoopsPbtTests.WithLoops.Any(p => (string)p[0] == name);

    [Theory]
    [MemberData(nameof(InRounds))]
    public void InRounds_EveryStep_IsTheDefinition(string name, string query)
    {
        Assert.True(Assert.Single(TrampolineHarness.Loops(TrampolineHarness.Resolve(query))).Trampoline!.Staged, name);
        TrampolinePbtTests.Check(name, query, linear: false, asRecursion: !HasWindows(name));
    }
}

/// <summary><see cref="TrampolinePbtTests"/> for programs whose branches tell waves apart, coalesce them, admit a row
/// once, or look at the frontier.</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineWavesPbtTests
{
    /// <summary>The programs.</summary>
    public static TheoryData<string, string> InWaves => new()
    {
        {
            // Two ways of the same length lead to a branch that counts: it counts each wave.
            "two-waves-meet",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT CASE WHEN id > 1 THEN 1 ELSE 2 END, 2, x FROM t
              BRANCH 1: SELECT 3, n, v FROM w
              BRANCH 2: SELECT 3, n, v FROM w
              BRANCH 3: SELECT CASE WHEN n < 1 THEN 0 WHEN v % 2 = 0 THEN 1 ELSE 2 END, MAX(n) - 1, CAST(COUNT(*) AS INT) FROM w GROUP BY n, v)
            SELECT * FROM w
            """
        },
        {
            // The same waves through a linear branch, and with a query that does not read them.
            "waves-pass-through",
            """
            WITH TRAMPOLINE w(b, n) BRANCH(b) AS (
              SELECT 1 + id % 2, COALESCE(x, 0) FROM t
              BRANCH 1: SELECT 3, n FROM w
              BRANCH 2: SELECT 3, n FROM w
              BRANCH 3: SELECT CASE WHEN n > 2 THEN 0 ELSE 4 END, n + 1 FROM w
              BRANCH 4: SELECT 0, CAST(COUNT(*) AS INT) FROM w UNION ALL SELECT 0, 99 UNION ALL SELECT 5, 1
              BRANCH 5: SELECT 0, a.n + b.n FROM w a, w b)
            SELECT * FROM w
            """
        },
        {
            "waves-in-joins",
            """
            WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
              SELECT 1 + id % 2, 1, x, y FROM t
              BRANCH 1: SELECT 3, n, x, y FROM w
              BRANCH 2: SELECT 3, n, y, x FROM w
              BRANCH 3: SELECT 4, l.n, l.x, r.y FROM w l LEFT JOIN w r ON l.x = r.y
              BRANCH 4: SELECT CASE WHEN w.n > 0 THEN 1 ELSE 0 END, COALESCE(w.n, 1) - 1, f.k, w.y FROM w FULL JOIN f ON w.x = f.k)
            SELECT * FROM w
            """
        },
        {
            "waves-in-subqueries",
            """
            WITH TRAMPOLINE w(b, n, v) BRANCH(b) AS (
              SELECT 1 + id % 2, 2, x FROM t
              BRANCH 1: SELECT 3, n, v FROM w
              BRANCH 2: SELECT 3, n, v FROM w
              BRANCH 3: SELECT 4, n, v - (SELECT MIN(v) FROM w) FROM w WHERE v IN (SELECT dst FROM e) OR v >= (SELECT MAX(o.v) FROM w o WHERE o.n = w.n)
              BRANCH 4: SELECT CASE WHEN n > 0 THEN 1 + v % 2 ELSE 0 END, n - 1, v FROM (SELECT n, v FROM w WHERE v IS NOT NULL ORDER BY v DESC, n LIMIT 1) l)
            SELECT * FROM w
            """
        },
        {
            "merge",
            """
            WITH RECURSIVE w(b, n, v) USING TRAMPOLINE (b) AS (
              (SELECT 1 + id % 2, 2, x FROM t)
              BRANCH 1: (SELECT 3, n, v FROM w)
              BRANCH 2: (SELECT 3, n, v FROM w)
              BRANCH 3 MERGE: (SELECT CASE WHEN n > 0 THEN 1 + n % 2 ELSE 0 END, n - 1, CAST(COUNT(*) AS INT) FROM w GROUP BY n, v))
            SELECT * FROM w
            """
        },
        {
            // Which nodes are reached, on graphs with cycles.
            "distinct",
            """
            WITH RECURSIVE w(b, at) USING TRAMPOLINE (b) AS (
              (SELECT 1, id FROM t)
              BRANCH 1 DISTINCT: (SELECT 0, at FROM w UNION ALL SELECT 1, e.dst FROM w JOIN e ON w.at = e.src))
            SELECT * FROM w
            """
        },
        {
            "distinct-tee",
            """
            WITH RECURSIVE w(b, start, at) USING TRAMPOLINE (b) EMIT DISTINCT AS (
              (SELECT 1, src, dst FROM e)
              BRANCH 1 DISTINCT TEE: (SELECT 1, w.start, e.dst FROM w JOIN e ON w.at = e.src))
            SELECT * FROM w
            """
        },
        {
            // How many rows are new in a round, beside a bag of the same ones.
            "distinct-round-by-round",
            """
            WITH RECURSIVE w(b, at) USING TRAMPOLINE (b) AS (
              (SELECT 1, id FROM t)
              BRANCH 1 DISTINCT: (SELECT 1, e.dst FROM w JOIN e ON w.at = e.src UNION ALL SELECT 2, at FROM w)
              BRANCH 2: (SELECT 0, CAST(COUNT(*) AS INT) FROM w))
            SELECT * FROM w
            """
        },
        {
            // A branch that waits until the others are done.
            "barrier",
            """
            WITH RECURSIVE w(b, n, v) USING TRAMPOLINE (b) AS (
              (SELECT 1 + id % 2, id, x FROM t)
              BRANCH 1: (SELECT CASE WHEN n > 0 THEN 1 ELSE 2 END, n - 1, v FROM w)
              BRANCH 2 MERGE: (SELECT CASE WHEN EXISTS (SELECT 1 FROM frontier.w f WHERE f.b <> 2) THEN 2 ELSE 3 END, 0, v FROM w)
              BRANCH 3: (SELECT 0, CAST(COUNT(*) AS INT), v FROM w GROUP BY v))
            SELECT * FROM w
            """
        },
        {
            // Two waves of a round over the same frontier, which holds what DISTINCT admits.
            "frontier-of-waves",
            """
            WITH RECURSIVE w(b, n, v) USING TRAMPOLINE (b) AS (
              (SELECT 1 + id % 3, 2, x FROM t)
              BRANCH 1: (SELECT 4, n, v FROM w)
              BRANCH 2: (SELECT 4, n, v FROM w)
              BRANCH 3 DISTINCT: (SELECT CASE WHEN n > 0 THEN 3 ELSE 0 END, n - 1, v FROM w)
              BRANCH 4: (SELECT 0, (SELECT CAST(COUNT(*) AS INT) FROM frontier.w), (SELECT SUM(f.v) FROM frontier.w f JOIN w ON f.n <= w.n)
                         UNION ALL SELECT 0, f.b, f.v FROM frontier.w f))
            SELECT * FROM w
            """
        },
        {
            "values-once",
            """
            WITH TRAMPOLINE (RETURN AT RECURSION LIMIT 3) w(b, start, at) BRANCH(b) AS (
              SELECT 1, id, x FROM t
              BRANCH 1: SELECT 0, start, at FROM w UNION ALL SELECT 1, w.start, e.dst FROM w JOIN e ON w.at = e.src)
            SELECT * FROM w
            """
        },
    };

    [Theory]
    [MemberData(nameof(InWaves))]
    public void InWaves_EveryStep_IsTheDefinition(string name, string query)
    {
        Assert.True(Assert.Single(TrampolineHarness.Loops(TrampolineHarness.Resolve(query))).Trampoline!.Staged, name);
        TrampolinePbtTests.Check(name, query, linear: false, asRecursion: !TrampolineRoundsPbtTests.HasWindows(name));
    }
}

/// <summary>A compiled query on one worker or several.</summary>
internal sealed class TrampolineRunning : IDisposable
{
    private readonly CompiledQuery? _one;
    private readonly ParallelStructuralCompiledQuery? _many;

    public TrampolineRunning(LogicalPlan plan, CompileOptions options, int workers, string name)
    {
        if (workers == 1)
        {
            _one = PlanToCircuit.Compile(plan, options: options);
            return;
        }

        Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out _many, options: options), name + " refused");
    }

    public ZSet<StructuralRow, Z64> Sum { get; private set; } = ZSet<StructuralRow, Z64>.Empty;

    public void Change(string table, StructuralRow row, bool add)
    {
        var values = TrampolineHarness.Values(row);
        if (_one is not null && _one.Inputs.TryGetValue(table, out var input))
        {
            input.Push([(values, add ? 1 : -1)]);
        }
        else if (_many is not null && _many.Inputs.TryGetValue(table, out var sharded))
        {
            sharded.Push([(values, add ? 1 : -1)]);
        }
    }

    public void Step()
    {
        _one?.Step();
        _many?.Step();
        Sum += _one?.Current ?? _many!.Current;
    }

    public void Dispose() => _many?.Dispose();
}
