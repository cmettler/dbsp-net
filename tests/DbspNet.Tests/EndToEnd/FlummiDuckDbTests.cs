// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Flummi;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Tests.Sql;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Flummi programs (docs/design-flummi.md) over random steps of inserts and deletes: after every step the sum of the
/// outputs is what DuckDB 2.0.1 gives for the program as a recursive CTE over a working table. The program runs as a
/// trampoline in each of its ways, and as Materialize's mutual recursion on the nested circuit. After the last step it is
/// what the program means, too (<see cref="FlummiByDefinition"/>).
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class FlummiDuckDbTests
{
    /// <summary>Programs, and how their trampoline goes round: not at all, as runs, one by one, or in rounds.</summary>
    public static TheoryData<string, string, string> Programs => new()
    {
        { "straight", "none", "{ FORK a, b = §SELECT id, x FROM t§; IF §{a} > 1§ THEN LET b = a, a = b ELSE EMIT a, b; LET a = §{a} + {b}§; EMIT a, b }" },
        {
            "collatz", "runs",
            """
            { FORK n = §SELECT id + 1 FROM t§; LET at = n, steps = §0§;
              LOOP {
                IF §{at} = 1§ THEN BREAK;
                IF §{at} % 2 = 0§ THEN LET at = §{at} / 2§ ELSE LET at = §3 * {at} + 1§;
                LET steps = §{steps} + 1§ };
              EMIT n, steps }
            """
        },
        {
            // A loop in a loop, and a result on the way.
            "gcds", "runs",
            """
            { FORK a, m = §SELECT id, coalesce(x, 1) FROM t§; LET b = §0§;
              LOOP {
                IF §{b} > {m}§ THEN STOP;
                LET x = a, y = b;
                LOOP { IF §{y} = 0§ THEN BREAK; LET x = y, y = §{x} % {y}§ };
                EMIT a, b, x;
                LET b = §{b} + 1§;
                IF §{x} = 1§ THEN CONTINUE;
                LET b = §{b} + 1§ } }
            """
        },
        {
            // Text, a character at a time.
            "digits", "runs",
            """
            { FORK s = §SELECT CAST(id * 37 + coalesce(x, 0) AS VARCHAR) FROM t§; LET sum = §0§;
              LOOP {
                IF §length({s}) = 0§ THEN BREAK;
                LET sum = §{sum} + CAST(substring({s}, 1, 1) AS INT)§, s = §substring({s}, 2)§ };
              EMIT sum }
            """
        },
        {
            "walk", "linear",
            """
            { FORK start = §SELECT id FROM t§; LET at = start, n = §0§;
              LOOP {
                EMIT start, at, n;
                IF §{n} = 3§ THEN STOP;
                FORK at = §SELECT dst FROM e WHERE src = {at}§;
                LET n = §{n} + 1§ } }
            """
        },
        {
            // One loop after the other, the second begun from two places.
            "two-loops", "linear",
            """
            { FORK at, n = §SELECT id, coalesce(y, 0) FROM t§;
              IF §{n} % 2 = 0§ THEN {
                LOOP { IF §{n} >= 3§ THEN BREAK; LET n = §{n} + 1§; FORK at = §SELECT dst FROM e WHERE src = {at}§ } }
              ELSE LET n = §2§;
              EMIT at, n;
              LOOP { IF §{n} = 0§ THEN BREAK; LET n = §{n} - 1§, at = §{at} + 1§ };
              EMIT at, n }
            """
        },
        {
            "scalar-subqueries", "linear",
            """
            { FORK at = §SELECT id FROM t§; LET n = §0§;
              LOOP {
                LET n = §{n} + 1§;
                IF §{n} > 3 OR NOT EXISTS (SELECT 1 FROM e WHERE src = {at})§ THEN BREAK;
                LET at = §(SELECT max(dst) FROM e WHERE src = {at})§ };
              EMIT at, n }
            """
        },
        {
            "least-label", "rounds",
            """
            { FORK v = §SELECT src FROM e UNION SELECT dst FROM e§; LET label = v, n = §0§;
              LOOP {
                EMIT n, v, label;
                IF §{n} = 3§ THEN STOP;
                LET n = §{n} + 1§;
                FORK v = §SELECT {v} UNION ALL SELECT dst FROM e WHERE src = {v}§;
                GATHER label = §min({label})§ BY v } }
            """
        },
        { "gather-of-nobody", "none", "{ FORK i = §SELECT id FROM t WHERE x > 2§; GATHER c = §CAST(count(*) AS INT)§; EMIT c }" },
        {
            // Siblings that are here in different rounds do not meet.
            "gather-of-one-round", "rounds",
            """
            { FORK i, g = §SELECT id, x FROM t§; LET n = §0§;
              LOOP { IF §{n} >= {i}§ THEN BREAK; LET n = §{n} + 1§ };
              GATHER c = §CAST(count(*) AS INT)§, s = §CAST(sum({i}) AS INT)§ BY g; EMIT c, s }
            """
        },
        {
            "gather-of-all", "rounds",
            """
            { FORK i, g = §SELECT id, x FROM t§; LET n = §0§;
              LOOP { IF §{n} >= {i}§ THEN BREAK; LET n = §{n} + 1§ };
              SYNC; GATHER c = §CAST(count(*) AS INT)§, s = §CAST(sum({i}) AS INT)§ BY g; EMIT c, s }
            """
        },
        {
            // Each group waits for its own.
            "sync-by", "rounds",
            """
            { FORK i, g = §SELECT id, x FROM t§; LET n = §0§;
              LOOP { IF §{n} >= {i}§ THEN BREAK; LET n = §{n} + 1§ };
              SYNC BY g; GATHER c = §CAST(count(*) AS INT)§; LOOP { EMIT c; IF §{c} < 1§ THEN BREAK; LET c = §{c} - 1§ } }
            """
        },
        {
            // Groups that meet again and again, some gone before the end.
            "tournament", "rounds",
            """
            { FORK i, v = §SELECT id, coalesce(x, y) FROM t§;
              LOOP {
                GATHER v = §max({v})§, c = §CAST(count(*) AS INT)§ BY i;
                EMIT i, v, c;
                IF §{i} = 0§ THEN BREAK;
                LET i = §({i} - {i} % 2) / 2§;
                LET w = §0§;
                LOOP { IF §{w} >= coalesce({v}, 0)§ THEN BREAK; LET w = §{w} + 1§ };
                SYNC BY i } }
            """
        },
    };

    [Theory]
    [MemberData(nameof(Programs))]
    public void EveryStep_IsDuckDbs(string name, string how, string program)
    {
        var loops = TrampolineHarness.Loops(TrampolineHarness.Resolve(Compile(program, FlummiTarget.Trampoline)));
        var actual = loops.Count == 0 ? "none"
            : Assert.Single(loops).Trampoline!.Staged ? "rounds"
            : PlanToCircuit.Compile(TrampolineHarness.Resolve(Compile(program, FlummiTarget.Trampoline)))
                .Circuit.Operators.OfType<DbspNet.Core.Operators.Trampoline.TrampolineOp>().Any() ? "linear" : "runs";
        Assert.True(how == actual, $"{name} is {actual}");
        Steps.Sample(steps => Check(program, steps), iter: OracleDepth.Iterations(40));
    }

    /// <summary>Programs that fork over recursions, and whether a recursion reads the sibling that forks: then it is a loop
    /// in a loop, which only a trampoline has, on one worker.</summary>
    public static TheoryData<string, bool, string> OverRecursions => new()
    {
        {
            "before-the-loop", false,
            """
            { FORK v = §WITH RECURSIVE r(v) AS (SELECT id FROM t UNION SELECT e.dst FROM r JOIN e ON e.src = r.v) SELECT v FROM r§; LET n = v;
              LOOP { IF §{n} <= 0§ THEN BREAK; LET n = §{n} - 1§; EMIT v, n } }
            """
        },
        {
            "in-the-loop", false,
            """
            { FORK at = §SELECT id FROM t§; LET n = §0§;
              LOOP {
                EMIT at, n;
                IF §{n} = 2§ THEN BREAK;
                LET n = §{n} + 1§;
                FORK at = §WITH RECURSIVE r(a, b) AS (SELECT src, dst FROM e UNION SELECT r.a, e.dst FROM r JOIN e ON e.src = r.b)
                           SELECT b FROM r WHERE a = {at} AND b <> {at}§ } }
            """
        },
        {
            "for-each-sibling", true,
            """
            { FORK at = §SELECT id FROM t§; LET n = §0§;
              LOOP {
                EMIT at, n;
                IF §{n} = 2§ THEN BREAK;
                LET n = §{n} + 1§;
                FORK at = §WITH RECURSIVE r(v) AS (SELECT {at} UNION SELECT e.dst FROM r JOIN e ON e.src = r.v AND e.dst <> {n}) SELECT max(v) FROM r§ } }
            """
        },
        {
            // Where siblings meet again after it.
            "for-each-sibling-and-gather", true,
            """
            { FORK at, g = §SELECT id, x FROM t§; LET n = §2§;
              LOOP {
                FORK at = §WITH RECURSIVE r(v) AS (SELECT {at} UNION SELECT e.dst FROM r JOIN e ON e.src = r.v) SELECT v FROM r WHERE v >= {n}§;
                GATHER at = §min({at})§, c = §CAST(count(*) AS INT)§ BY g, n;
                EMIT g, at, c;
                IF §{n} = 0§ THEN BREAK;
                LET n = §{n} - 1§ } }
            """
        },
    };

    [Theory]
    [MemberData(nameof(OverRecursions))]
    public void ForksOverRecursions_EveryStep_AreDuckDbs(string name, bool ofTheSibling, string program)
    {
        var plan = TrampolineHarness.Resolve(Compile(program, FlummiTarget.Trampoline));
        Assert.True(PlanToCircuit.ParallelBlockers(plan).Distinct().SequenceEqual(["recursive CTE"]), name);
        var ways = Ways.Where(w => w.Workers == 1 && !(ofTheSibling && (w.Options.TrampolinesAsRecursion || w.Target != FlummiTarget.Trampoline))).ToArray();
        Steps.Sample(steps => Check(program, steps, ways), iter: OracleDepth.Iterations(40));
    }

    /// <summary>The same for programs made at random.</summary>
    [Fact]
    public void RandomPrograms_EveryStep_AreDuckDbs() =>
        Gen.Select(Gen.Int, Steps).Sample((seed, steps) => Check(new Writer(seed).Program(), steps), iter: OracleDepth.Iterations(400));

    private static readonly Gen<int?> Value = Gen.Int[0, 5].Select(n => n == 5 ? (int?)null : n);

    private static readonly Gen<(string Table, StructuralRow Row, bool Add)[][]> Steps = Gen.Select(
        Gen.Int[0, 4], Value, Value, Value, Gen.Int[0, 4],
        (table, a, b, c, add) => table switch
        {
            0 or 1 => ("e", new StructuralRow(a ?? 0, b ?? 1), add < 3),
            _ => ("t", new StructuralRow(a ?? 0, b, c), add < 3),
        }).Array[0, 6].Array[1, 5];

    private static string Compile(string program, FlummiTarget target) => FlummiCompiler.Compile(program, TrampolineHarness.Catalog(), target);

    private static readonly (string Name, FlummiTarget Target, bool Optimized, CompileOptions Options, int Workers)[] Ways =
    [
        ("trampoline", FlummiTarget.Trampoline, false, new CompileOptions(), 1),
        ("trampoline, optimized, small ticks", FlummiTarget.Trampoline, true, new CompileOptions { TrampolineTickRows = 2, TrampolineRuns = new(3, 0) }, 1),
        ("trampoline, no runs, spine", FlummiTarget.Trampoline, true, new CompileOptions { TrampolineRuns = null, TraceFamily = TraceFamily.Spine }, 1),
        ("trampoline on the nested circuit", FlummiTarget.Trampoline, false, new CompileOptions { TrampolinesAsRecursion = true }, 1),
        ("trampoline, three workers", FlummiTarget.Trampoline, true, new CompileOptions(), 3),
        ("mutual recursion", FlummiTarget.MutuallyRecursive, false, new CompileOptions(), 1),
        ("mutual recursion, optimized", FlummiTarget.MutuallyRecursive, true, new CompileOptions(), 1),
    ];

    private static void Check(
        string program, (string Table, StructuralRow Row, bool Add)[][] steps,
        (string Name, FlummiTarget Target, bool Optimized, CompileOptions Options, int Workers)[]? ways = null)
    {
        ways ??= Ways;
        using var duck = new DuckDBConnection("DataSource=:memory:");
        duck.Open();
        foreach (var table in TrampolineHarness.Tables)
        {
            Execute(duck, table);
        }

        var recursive = Compile(program, FlummiTarget.WorkingTable);
        var running = new List<TrampolineRunning>();
        try
        {
            foreach (var way in ways)
            {
                var plan = TrampolineHarness.Resolve(Compile(program, way.Target));
                running.Add(new TrampolineRunning(way.Optimized ? PlanOptimizer.Optimize(plan) : plan, way.Options, way.Workers, way.Name));
            }

            var tables = new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal);
            foreach (var step in steps)
            {
                foreach (var (table, row, add) in step)
                {
                    var rows = tables.GetValueOrDefault(table, ZSet<StructuralRow, Z64>.Empty);
                    if (!add && rows.WeightOf(row).Value <= 0)
                    {
                        continue;
                    }

                    tables[table] = rows + ZSet.Singleton(row, add ? Z64.One : new Z64(-1));
                    running.ForEach(q => q.Change(table, row, add));
                }

                foreach (var (table, rows) in tables)
                {
                    Execute(duck, $"DELETE FROM {table}");
                    foreach (var (row, weight) in rows)
                    {
                        Execute(duck, $"INSERT INTO {table} SELECT {string.Join(", ", TrampolineHarness.Values(row).Select(v => v ?? "NULL"))} FROM range({weight.Value})");
                    }
                }

                // First, for a program that does not end is an error here, and runs on in DuckDB.
                running.ForEach(q => q.Step());
                var expected = Query(duck, recursive);
                for (var i = 0; i < ways.Length; i++)
                {
                    var actual = TrampolineHarness.Show(running[i].Sum);
                    Assert.True(expected == actual, $"{ways[i].Name}:\n{program}\nexpected {expected}\ngot      {actual}");
                }
            }

            // All of them, DuckDB's too, are queries of the compiler. This is what it was given.
            var meant = Show(FlummiByDefinition.Run(program, duck));
            var gave = Query(duck, recursive);
            Assert.True(meant == gave, $"by definition:\n{program}\nexpected {meant}\ngot      {gave}");
        }
        finally
        {
            running.ForEach(q => q.Dispose());
        }
    }

    private static void Execute(DuckDBConnection duck, string sql)
    {
        using var command = duck.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // The rows as TrampolineHarness.Show has them.
    private static string Query(DuckDBConnection duck, string sql)
    {
        using var command = duck.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join(",", Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return Show(rows);
    }

    private static string Show(List<string> rows) =>
        string.Join(" ", rows.CountBy(r => r).Select(r => $"({r.Key})*{r.Value}").Order(StringComparer.Ordinal));

    /// <summary>Writes programs that end: every loop counts, and only one SYNC makes siblings wait.</summary>
    private sealed class Writer(int seed)
    {
        private static readonly string[] Variables = ["a", "b", "c"];
        private readonly Random _random = new(seed);
        private int _counters;
        private int _forks;
        private bool _synced;
        private bool _concurrent;

        public string Program()
        {
            _concurrent = Chance(0.6);
            var program = new StringBuilder("{ ").Append(Pick(
                "LET a = §1§, b = §2§, c = §3§",
                "FORK a, b = §SELECT id, coalesce(x, 0) FROM t§; LET c = §{a} * 2§",
                "FORK a = §SELECT src FROM e§; LET b = a, c = §0§"));
            for (var i = _random.Next(2, 6); i > 0; i--)
            {
                program.Append(";\n  ").Append(Statement(3, 0));
            }

            return program.Append(";\n  EMIT a, c }").ToString();
        }

        private bool Chance(double p) => _random.NextDouble() < p;

        private string Pick(params string[] choices) => choices[_random.Next(choices.Length)];

        private string[] Some(int count) => [.. Variables.OrderBy(_ => _random.Next()).Take(count)];

        private string Scalar()
        {
            var (x, y, k) = (Pick(Variables), Pick(Variables), _random.Next(5));
            return Pick(
                $"§{{{x}}} + {k}§",
                $"§({{{x}}} * 2 + {{{y}}}) % 7§",
                $"§{k}§",
                x,
                $"§abs({{{x}}} - {{{y}}}) % 5§",
                $"§{{0}} % 3 + {{1}} % 2§[{x}, {y}]",
                $"§coalesce((SELECT max(e.dst) FROM e WHERE e.src = {{{x}}}), {k})§");
        }

        private string Condition()
        {
            var (x, y, k) = (Pick(Variables), Pick(Variables), _random.Next(5));
            return Pick(
                $"§{{{x}}} < {k}§",
                $"§{{{x}}} % 2 = {k % 2}§",
                $"§{{{x}}} >= {{{y}}}§",
                $"§nullif({{{x}}}, {k}) > 1§",
                $"§EXISTS (SELECT 1 FROM e WHERE e.src = {{{x}}})§");
        }

        private string Block(int depth, int loops) =>
            string.Join("; ", Enumerable.Range(0, _random.Next(1, 5)).Select(_ => Statement(depth, loops)));

        private string Statement(int depth, int loops)
        {
            var p = _random.NextDouble();
            if (depth > 0 && p < 0.22)
            {
                return $"IF {Condition()} THEN {{ {Block(depth - 1, loops)} }}" + (Chance(0.5) ? $" ELSE {{ {Block(depth - 1, loops)} }}" : string.Empty);
            }

            if (depth > 0 && p < 0.36 && loops < 2)
            {
                var n = $"n{++_counters}";
                return $"LET {n} = §0§; LOOP {{ LET {n} = §{{{n}}} + 1§; IF §{{{n}}} > {_random.Next(1, 4)}§ THEN "
                    + $"{Pick("BREAK", "{ EMIT a, b; BREAK }")}; {Block(depth - 1, loops + 1)} }}";
            }

            switch (p)
            {
                case < 0.55:
                    return "LET " + string.Join(", ", Some(Chance(0.25) ? 2 : 1).Select(v => $"{v} = {Scalar()}"));
                case < 0.66:
                    return $"EMIT {Pick(Variables)}, {Pick(Variables)}";
                case < 0.72 when loops > 0:
                    return $"IF {Condition()} THEN {Pick("BREAK", "BREAK", "CONTINUE", "STOP")}";
                case < 0.74:
                    return $"IF {Condition()} THEN STOP";
                case < 0.80 when _forks < 2 - loops:
                    _forks++;
                    var x = Pick(Variables);
                    return Pick(
                        $"FORK {Pick(Variables)} = §SELECT dst FROM e WHERE src = {{{x}}}§",
                        $"FORK {string.Join(", ", Some(2))} = §SELECT id, coalesce(x, 0) FROM t§",
                        $"FORK {Pick(Variables)} = §SELECT u FROM (VALUES (1), ({{{x}}} + 1)) v(u)§");
                case < 0.90 when _concurrent:
                    var gathered = Some(_random.Next(0, 4)).Select(v => $"{v} = " + Pick(
                        $"§CAST(sum({{{Pick(Variables)}}}) % 11 AS INT)§", "§CAST(count(*) AS INT)§", $"§min({{{Pick(Variables)}}})§")).ToList();
                    return "GATHER " + string.Join(", ", gathered) + (gathered.Count == 0 || Chance(0.4) ? $" BY {string.Join(", ", Some(_random.Next(1, 3)))}" : string.Empty);
                case < 0.95 when _concurrent && !_synced:
                    _synced = true;
                    return "SYNC" + Pick(string.Empty, " BY a", " BY b");
                default:
                    return $"LET {Pick(Variables)} = {Scalar()}";
            }
        }
    }
}
