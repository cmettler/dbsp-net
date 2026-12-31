// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Diagnostics;
using System.Globalization;
using DbspNet.Core.Circuit;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Benchmarks;

/// <summary>
/// Small steps of a parallel circuit (docs/design-trampoline.md, Small steps on one thread): the median of the steps that
/// change some rows, if every worker always runs its part (<c>all</c>), if the thread that asks for the step runs it for them
/// (<c>one</c>), and as it is (<c>rule</c>, with how many of the steps that thread did to the end). The ways take turns on one
/// circuit. <c>dotnet run -c Release -- small-steps [program,..|all] [W,W,..] [rows]</c>, best with one program and one number
/// of workers in a process: what ran before changes what the JIT compiler makes of a small step.
/// </summary>
internal static class SmallStepsBenchmark
{
    private const string Climb = """
        WITH RECURSIVE w(b, start, at) USING TRAMPOLINE (b) AS (
          SELECT 1, id, id FROM t
          BRANCH 1: SELECT CASE WHEN t.g = 0 THEN 0 ELSE 1 END, w.start, CASE WHEN t.g = 0 THEN t.id ELSE t.g END
                    FROM w JOIN t ON w.at = t.id)
        SELECT start, at FROM w
        """;

    private static readonly string[] Tables =
    [
        "CREATE TABLE t (id INT NOT NULL, g INT NOT NULL, v INT NOT NULL)", "CREATE TABLE c (g INT NOT NULL, r INT NOT NULL)",
        "CREATE TABLE r (r INT NOT NULL, z INT NOT NULL)",
    ];

    private static readonly (string Name, string Query)[] Programs =
    [
        ("filter", "SELECT id, v * 2 AS w FROM t WHERE v > 10"),
        ("group", "SELECT g, SUM(v) AS s, COUNT(*) AS n FROM t GROUP BY g"),
        ("joins", "SELECT r.z, SUM(t.v) AS s, COUNT(*) AS n FROM t JOIN c ON t.g = c.g JOIN r ON c.r = r.r GROUP BY r.z"),
        ("rank", "SELECT id, g, RANK() OVER (PARTITION BY g ORDER BY v) AS p FROM t"),
        ("many", string.Join(" UNION ALL ", Enumerable.Range(0, 6).SelectMany(k => new[]
        {
            $"SELECT g + {k} AS k, SUM(v + {k}) AS s, COUNT(*) AS n FROM t WHERE v % 7 <> {k} GROUP BY g + {k}",
            $"SELECT c.r AS k, MAX(t.v + {k}) AS s, COUNT(*) AS n FROM t JOIN c ON t.g = c.g WHERE t.v % 5 <> {k % 5} GROUP BY c.r",
        }))),
        ("climb", Climb),
    ];

    private static readonly StepTogether Always = new(int.MaxValue, double.PositiveInfinity) { Longest = double.PositiveInfinity, LongestRest = 0 };

    public static int Run(string[] args)
    {
        var programs = args.Length > 1 ? args[1] : "all";
        var workers = (args.Length > 2 ? args[2] : "2,4,8").Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        var rows = int.Parse(args.Length > 3 ? args[3] : "100000", CultureInfo.InvariantCulture);
        Console.WriteLine($"{"program",-10}{"W",3}{"changed",9}{"pause ms",10}{"all µs",10}{"one µs",10}{"rule µs",10}{"by one",8}");
        foreach (var (name, query) in Programs.Where(p => programs == "all" || programs.Split(',').Contains(p.Name)))
        {
            foreach (var w in workers)
            {
                Measure(name, query, w, rows);
            }
        }

        return 0;
    }

    private static void Measure(string name, string query, int workers, int n)
    {
        var catalog = new Catalog();
        foreach (var table in Tables)
        {
            new Resolver(catalog).Resolve(Parser.ParseStatement(table));
        }

        var plan = PlanOptimizer.Optimize(((SelectPlan)new Resolver(catalog).Resolve(Parser.ParseStatement(query))).Query);
        if (!PlanToCircuit.TryCompileParallel(plan, workers, out var compiled))
        {
            throw new InvalidOperationException("not parallel: " + name);
        }

        using var program = compiled!;
        void Push(string table, (object?[], long)[] changes)
        {
            if (program.Inputs.ContainsKey(table))
            {
                program.Table(table).Push(changes);
            }
        }

        // For `climb`, g is the parent in a tree: a smaller id.
        var random = new Random(3);
        var groups = Math.Max(1, n / 100);
        int Group(int id) => name == "climb" ? random.Next(id) : random.Next(groups);
        var rows = Enumerable.Range(1, n).Select(id => (Id: id, G: Group(id), V: random.Next(1000))).ToArray();
        Push("t", [.. rows.Select(r => (new object?[] { r.Id, r.G, r.V }, 1L))]);
        Push("c", [.. Enumerable.Range(0, groups).Select(g => (new object?[] { g, g % 97 }, 1L))]);
        Push("r", [.. Enumerable.Range(0, 97).Select(r => (new object?[] { r, r % 11 }, 1L))]);
        program.Step();

        (object?[], long)[] Change(int k)
        {
            var changes = new List<(object?[], long)>();
            var seen = new HashSet<int>();
            while (seen.Count < k)
            {
                // A node with many below it would be another measurement.
                var at = random.Next(name == "climb" ? n / 2 : 0, n);
                if (seen.Add(at))
                {
                    var old = rows[at];
                    var now = rows[at] = (old.Id, Group(old.Id), random.Next(1000));
                    changes.Add(([old.Id, old.G, old.V], -1));
                    changes.Add(([now.Id, now.G, now.V], 1));
                }
            }

            return [.. changes];
        }

        StepTogether?[] ways = [null, Always, StepTogether.For(workers, program.Circuit.Replicas[0].Meetings)];
        foreach (var (k, pause) in new[] { (1, 0), (1, 2), (3, 0), (10, 0), (10, 2), (30, 0), (100, 0), (1000, 0) })
        {
            // Blocks of steps, so that every way meets the same state; the first turn and the first steps of a block do not count.
            var (turns, block) = (pause > 0 ? 4 : 6, pause > 0 ? 15 : k >= 1000 ? 12 : 60);
            var took = ways.Select(_ => new List<double>()).ToArray();
            long done = 0;
            for (var turn = -1; turn < turns; turn++)
            {
                foreach (var way in turn % 2 == 0 ? new[] { 0, 1, 2 } : [2, 1, 0])
                {
                    program.Circuit.Together = ways[way];
                    for (var i = 0; i < block; i++)
                    {
                        var changes = Change(k);
                        if (pause > 0)
                        {
                            Thread.Sleep(pause);
                        }

                        var before = program.Circuit.StepsHere.Done;
                        var start = Stopwatch.GetTimestamp();
                        Push("t", changes);
                        program.Step();
                        var us = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                        if (turn >= 0 && i >= block / 5)
                        {
                            took[way].Add(us);
                            done += way == 2 ? program.Circuit.StepsHere.Done - before : 0;
                        }
                    }
                }
            }

            var medians = took.Select(t => t.Order().ElementAt(t.Count / 2)).ToArray();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{name,-10}{workers,3}{k,9}{pause,10}{medians[0],10:F0}{medians[1],10:F0}{medians[2],10:F0}{100.0 * done / took[2].Count,7:F0}%"));
        }
    }
}
