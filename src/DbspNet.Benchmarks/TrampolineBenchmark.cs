// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Flummi;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Benchmarks;

/// <summary>
/// Trampolines (docs/design-trampoline.md) against the nested circuit that runs the same loop as a recursion: the first
/// step over all rows, the median of steps that change one row, and the live bytes after a full GC.
/// <c>dotnet run -c Release -- trampoline [rows] [program,..|all] [arm,..|all] [W,W,..] [ops] [rows,µs|never]</c>: <c>ops</c> to list
/// what the inner circuit's operators cost on one worker, the last to say when one thread runs a tick for all.
/// </summary>
internal static class TrampolineBenchmark
{
    private sealed record Program(string Name, string[] Tables, string Query, Func<int, IEnumerable<(string, object?[])>> Rows,
        Func<int, Random, (string, object?[] Old, object?[] New)> Change);

    private const string Edges = "CREATE TABLE e (src INT NOT NULL, dst INT NOT NULL)";

    // A tree: the parent of a node is a smaller one, so a way to the root 0 is about 2 ln n long.
    private static int Parent(int node) => new Random(node).Next(node);

    private static (string, object?[], object?[]) MoveNode(int n, Random random, HashSet<int> moved)
    {
        int node;
        do
        {
            node = random.Next(n / 2, n);
        }
        while (!moved.Add(node));
        return ("e", [node, Parent(node)], [node, random.Next(node)]);
    }

    private static readonly Program[] Programs =
    [
        // No lookup: about a hundred rounds of arithmetic a row, nothing kept.
        new("collatz", ["CREATE TABLE t (id INT NOT NULL)"],
            """
            WITH TRAMPOLINE w(b, id, n, k) BRANCH(b) AS (
              SELECT 1, id, CAST(id AS BIGINT), 0 FROM t
              BRANCH 1: SELECT CASE WHEN n = 1 THEN 0 ELSE 1 END, id, CASE WHEN n % 2 = 0 THEN n / 2 ELSE 3 * n + 1 END, k + 1 FROM w)
            SELECT id, k FROM w
            """,
            n => Enumerable.Range(1, n).Select(i => ("t", new object?[] { i })),
            (n, random) => ("t", [random.Next(1, n)], [n + random.Next(1, n)])),

        // One lookup a round: every node climbs to the root.
        new("climb", [Edges],
            """
            WITH TRAMPOLINE w(b, start, at) BRANCH(b) AS (
              SELECT 1, src, src FROM e
              BRANCH 1: SELECT CASE WHEN e.dst = 0 THEN 0 ELSE 1 END, w.start, e.dst FROM w JOIN e ON w.at = e.src)
            SELECT start, at FROM w
            """,
            n => Enumerable.Range(1, n - 1).Select(i => ("e", new object?[] { i, Parent(i) })),
            null!),

        // A set: the nodes from which a tenth of the nodes can be reached, with cycles.
        new("reach", [Edges, "CREATE TABLE s (id INT NOT NULL)"],
            """
            WITH RECURSIVE w(b, at) USING TRAMPOLINE (b) AS (
              (SELECT 1, id FROM s)
              BRANCH 1 DISTINCT TEE: (SELECT 1, e.dst FROM w JOIN e ON w.at = e.src))
            SELECT at FROM w
            """,
            n => Graph(n).Select(e => ("e", new object?[] { e.Src, e.Dst }))
                .Concat(Enumerable.Range(0, 1 + (n / 1000)).Select(i => ("s", new object?[] { i }))),
            null!),

        // A round is grouped: twelve rounds of label propagation.
        new("labels", [Edges],
            """
            WITH TRAMPOLINE w(b, r, v, l) BRANCH(b) AS (
              SELECT DISTINCT 1, 0, src, src FROM e
              BRANCH 1: SELECT CASE WHEN r = 12 THEN 0 ELSE 1 END, r + 1, v, MIN(l)
                        FROM (SELECT r, v, l FROM w UNION ALL SELECT w.r, e.dst, w.l FROM w JOIN e ON w.v = e.src) c GROUP BY r, v)
            SELECT v, l FROM w
            """,
            n => Graph(n).Select(e => ("e", new object?[] { e.Src, e.Dst })),
            null!),

        // Programs in Flummi (docs/design-flummi.md), which the arm "mutual" runs as WITH MUTUALLY RECURSIVE.
        new("f-collatz", ["CREATE TABLE t (id INT NOT NULL)"],
            """
            { FORK id = §SELECT id FROM t§; LET n = §CAST({id} AS BIGINT)§, k = §0§;
              LOOP {
                LET k = §{k} + 1§;
                IF §{n} = 1§ THEN BREAK;
                IF §{n} % 2 = 0§ THEN LET n = §{n} / 2§ ELSE LET n = §3 * {n} + 1§ };
              EMIT id, k }
            """,
            n => Enumerable.Range(1, n).Select(i => ("t", new object?[] { i })),
            (n, random) => ("t", [random.Next(1, n)], [n + random.Next(1, n)])),
        new("f-climb", [Edges],
            """
            { FORK node = §SELECT src FROM e§; LET at = node, k = §0§;
              LOOP {
                IF §{at} = 0§ THEN BREAK;
                FORK at = §SELECT dst FROM e WHERE src = {at}§;
                LET k = §{k} + 1§ };
              EMIT node, k }
            """,
            n => Enumerable.Range(1, n - 1).Select(i => ("e", new object?[] { i, Parent(i) })),
            null!),

        // Every node is told how many came through it, level by level.
        new("f-gather", [Edges],
            """
            { FORK at = §SELECT src FROM e§; LET c = §CAST(1 AS BIGINT)§;
              LOOP {
                GATHER c = §CAST(sum({c}) AS BIGINT)§ BY at;
                EMIT at, c;
                IF §{at} = 0§ THEN BREAK;
                FORK at = §SELECT dst FROM e WHERE src = {at}§ } }
            """,
            n => Enumerable.Range(1, n - 1).Select(i => ("e", new object?[] { i, Parent(i) })),
            null!),
    ];

    private static IEnumerable<(int Src, int Dst)> Graph(int n)
    {
        var random = new Random(7);
        for (var i = 0; i < 2 * n; i++)
        {
            yield return (random.Next(n), random.Next(n));
        }
    }

    // Enough of them that the median one runs compiled code.
    private const int SmallSteps = 400;

    private static TrampolineTogether? _together = new();

    private const string ReachRecursive =
        "WITH RECURSIVE r AS (SELECT id AS at FROM s UNION SELECT e.dst AS at FROM r JOIN e ON r.at = e.src) SELECT at FROM r";

    public static int Run(string[] args)
    {
        string Arg(int i, string fallback) => args.Length > i ? args[i] : fallback;
        var rows = int.Parse(Arg(1, "20000"), CultureInfo.InvariantCulture);
        var programs = Arg(2, "all");
        var arms = Arg(3, "all") is var a && a == "all" ? ["linear", "rounds", "nested", "recursive", "mutual"] : a.Split(',');
        _together = Arg(6, "") switch
        {
            "" => new(),
            "never" => null,
            var s => new(int.Parse(s.Split(',')[0], CultureInfo.InvariantCulture), double.Parse(s.Split(',')[1], CultureInfo.InvariantCulture)),
        };
        var workers = Arg(4, "1").Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        Console.WriteLine($"{"program",-10}{"arm",-10}{"W",3}{"first step ms",15}{"one row µs",13}{"live KB",10}{"alloc MB",10}{"rows out",10}{"ticks",7}{"exch.",7}{"one th.",8}");
        foreach (var program in Programs.Where(p => programs == "all" || programs.Split(',').Contains(p.Name)))
        {
            foreach (var arm in arms)
            {
                foreach (var w in workers)
                {
                    if (Plan(program, arm) is { } plan && (arm is "linear" or "rounds" || w == 1))
                    {
                        Measure(program, arm, plan, w, rows, Arg(5, "") == "ops");
                    }
                }
            }
        }

        return 0;
    }

    // An arm that does not exist for a program is null.
    private static LogicalPlan? Plan(Program program, string arm)
    {
        var isFlummi = program.Query.StartsWith('{');
        if ((arm == "recursive" && program.Name != "reach") || (arm == "mutual" && !isFlummi))
        {
            return null;
        }

        var catalog = new Catalog();
        foreach (var table in program.Tables)
        {
            new Resolver(catalog).Resolve(Parser.ParseStatement(table));
        }

        var resolver = new Resolver(catalog) { ForceTrampolineRounds = arm == "rounds" };
        var query = arm == "recursive" ? ReachRecursive
            : isFlummi ? FlummiCompiler.Compile(program.Query, catalog, arm == "mutual" ? FlummiTarget.MutuallyRecursive : FlummiTarget.Trampoline)
            : program.Query;
        var plan = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
        return arm == "linear" && IsStaged(plan) ? null : PlanOptimizer.Optimize(plan);
    }

    private static bool IsStaged(LogicalPlan plan)
    {
        while (plan is ProjectPlan or FilterPlan)
        {
            plan = plan is ProjectPlan p ? p.Input : ((FilterPlan)plan).Input;
        }

        return plan is CteScanPlan { Cte.Plan: RecursivePlan { Loop.Trampoline.Staged: true } } or RecursivePlan { Loop.Trampoline.Staged: true };
    }

    private static void Measure(Program program, string arm, LogicalPlan plan, int workers, int rows, bool profile)
    {
        var runs = new List<Numbers>();
        for (var run = 0; run < 3; run++)
        {
            // A run in a method of its own, so that nothing of it is alive when the next one starts.
            runs.Add(RunOnce(program, arm, plan, workers, rows, profile && run == 2));
        }

        double Median(Func<Numbers, double> of) => runs.Select(of).Order().ElementAt(runs.Count / 2);
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{program.Name,-10}{arm,-10}{workers,3}{Median(r => r.FirstMs),15:F1}{Median(r => r.StepUs),13:F0}{Median(r => r.Live) / 1024,10:F0}{Median(r => r.Allocated) / 1048576,10:F1}{runs[0].RowsOut,10}{runs[0].Ticks,7:F1}{runs[0].Exchanges,7}{runs[0].Together,8:F1}"));
    }

    private sealed record Numbers(double FirstMs, double StepUs, long Live, long Allocated, int RowsOut, double Ticks, int Exchanges, double Together);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Numbers RunOnce(Program program, string arm, LogicalPlan plan, int workers, int rows, bool profile)
    {
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var options = new CompileOptions { TrampolinesAsRecursion = arm == "nested", TrampolineTogether = _together };
        ParallelStructuralCompiledQuery? many = null;
        var one = workers == 1 ? PlanToCircuit.Compile(plan, options: options) : null;
        if (one is null && !PlanToCircuit.TryCompileParallel(plan, workers, out many, options: options))
        {
            throw new InvalidOperationException("not parallel: " + string.Join("; ", PlanToCircuit.ParallelBlockers(plan)));
        }

        using var _ = many;
        void Push(string table, IEnumerable<(object?[], long)> changes)
        {
            if (one is not null)
            {
                one.Table(table).Push(changes);
            }
            else
            {
                many!.Table(table).Push(changes);
            }
        }

        double Step()
        {
            var watch = Stopwatch.StartNew();
            one?.Step();
            many?.Step();
            return watch.Elapsed.TotalMilliseconds;
        }

        foreach (var table in program.Rows(rows).GroupBy(r => r.Item1))
        {
            Push(table.Key, table.Select(r => (r.Item2, 1L)));
        }

        var inner = profile && one is not null ? one.Circuit.Operators.OfType<TrampolineOp>().Select(t => t.Circuit).FirstOrDefault() : null;
        if (inner is not null)
        {
            inner.ProfileOperators = true;
        }

        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var first = Step();
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        var count = (one?.Current ?? many!.Current).Count;
        if (inner is not null)
        {
            foreach (var op in inner.CollectOperatorProfile())
            {
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture, $"    {op.Index,3} {op.Name,-60}{op.CumulativeMs,9:F1} ms{op.AllocBytes / 1048576.0,9:F1} MB"));
            }
        }

        var random = new Random(3);
        var small = new List<double>();
        var ops = (one?.Circuit ?? many!.Circuit.Replicas[0]).Operators.OfType<TrampolineOp>().ToList();
        double ticks = 0;
        var together = ops.Sum(t => t.Driver.TicksTogether);
        var moved = new HashSet<int>();
        for (var i = 0; i < SmallSteps; i++)
        {
            var (table, old, now) = program.Name switch
            {
                "climb" or "f-climb" or "f-gather" => MoveNode(rows, random, moved),
                "collatz" or "f-collatz" => program.Change(rows, random),
                _ => MoveEdge(rows, random, moved),
            };
            Push(table, [(old, -1), (now, 1)]);
            small.Add(Step());
            ticks += ops.Sum(t => t.LastTicks) / (double)SmallSteps;
        }

        small.Sort();
        var live = GC.GetTotalMemory(forceFullCollection: true) - before;
        GC.KeepAlive(one);
        GC.KeepAlive(many);
        return new Numbers(first, small[small.Count / 2] * 1000, live, allocated, count, ticks,
            ops.Sum(t => t.Circuit.Operators.Count(o => o.GetType().Name.Contains("Exchange", StringComparison.Ordinal))),
            ops.Sum(t => t.Driver.TicksTogether - together) / (double)SmallSteps);
    }

    // An edge that is there: one of the first ones, not moved before.
    private static (string, object?[], object?[]) MoveEdge(int n, Random random, HashSet<int> moved)
    {
        int edge;
        do
        {
            edge = random.Next(2 * n);
        }
        while (!moved.Add(edge));
        var (src, dst) = Graph(n).ElementAt(edge);
        return ("e", [src, dst], [random.Next(n), random.Next(n)]);
    }
}
