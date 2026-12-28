// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Recursion against an oracle that shares no code with DbspNet: the meaning of
/// <c>WITH MUTUALLY RECURSIVE</c> (Materialize's) iterated step by step, each binding a DuckDB table
/// that starts empty, each iteration evaluating the bodies in order with DuckDB's engine and replacing
/// each binding's rows before the next body runs, until no binding changes as a multiset or for the
/// <c>RETURN AT</c> rounds. <c>WITH RECURSIVE r AS (b UNION [ALL] s)</c> is the binding
/// <c>SELECT DISTINCT * FROM (b UNION ALL s)</c>. Unlike DuckDB's own recursive CTE, which reads only
/// the last iteration's new rows (<see cref="RecursiveCteDuckDbTests"/>), this is valid for multisets,
/// aggregates, outer joins, NULLs, negation and non-linear bodies.
/// <para>After every step of random multiset inserts and deletes (duplicates, one copy deleted, all
/// copies deleted, empty steps), the accumulated output of every compile path equals the oracle's rows
/// over the tables as they stand. The batch oracle (<see cref="BatchPlanEvaluator"/>) evaluates the
/// resolver's plan, so a fault in a rewrite is invisible to it; this test found the decorrelated
/// <c>COUNT</c> that read NULL instead of 0 for an outer row with no match.</para>
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class RecursionAgainstIteratedDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,

        /// <summary>The loop's traces in blocks from the first step on.</summary>
        Blocks,

        /// <summary>On three of them: the loop on one, what is around it on all.</summary>
        Workers,
    }

    private sealed record Binding(string Name, string Columns, string Body);

    private sealed record Case(string[] Tables, string Sql, Binding[] Bindings, int? Rounds, string Final)
    {
        /// <summary>The dialect the loop is resolved in.</summary>
        public SqlDialect Dialect { get; init; }
    }

    /// <summary>The input tables: pairs, single values, and single values with NULLs.</summary>
    private static readonly Dictionary<string, string> TableColumns = new(StringComparer.Ordinal)
    {
        ["edges"] = "src INT NOT NULL, dst INT NOT NULL",
        ["links"] = "src INT NOT NULL, dst INT NOT NULL",
        ["moves"] = "src INT NOT NULL, dst INT NOT NULL",
        ["starts"] = "x INT NOT NULL",
        ["t"] = "x INT NOT NULL",
        ["vals"] = "x INT",
        ["nstarts"] = "x INT",
    };

    private static Case Mutual(string[] tables, int? rounds, string final, params Binding[] bindings)
    {
        var option = rounds is { } r ? $"(RETURN AT RECURSION LIMIT {r}) " : string.Empty;
        var sql = "WITH MUTUALLY RECURSIVE " + option +
                  string.Join(", ", bindings.Select(b => $"{b.Name} ({b.Columns}) AS ({b.Body})")) + " " + final;
        return new Case(tables, sql, bindings, rounds, final);
    }

    /// <summary>A loop whose DuckDB side spells a body differently: where DuckDB's answer depends on the order it
    /// reads rows (a tie of ARG_MIN), DbspNet's rule written out.</summary>
    private static Case Spelled(string[] tables, string final, Binding ours, Binding duckDb) =>
        new(tables, $"WITH MUTUALLY RECURSIVE {ours.Name} ({ours.Columns}) AS ({ours.Body}) {final}", [duckDb], null, final);

    private static Case Recursive(string[] tables, string name, string columns, string baseSql, string stepSql, string final) =>
        new(
            tables,
            $"WITH RECURSIVE {name} AS ({baseSql} UNION ALL {stepSql}) {final}",
            [new Binding(name, columns, $"SELECT DISTINCT * FROM ({baseSql} UNION ALL {stepSql}) AS u")],
            null,
            final);

    private static Binding B(string name, string columns, string body) => new(name, columns, body);

    private static readonly Dictionary<string, Case> Cases = new(StringComparer.Ordinal)
    {
        ["closure"] = Recursive(["edges"], "reach", "src INT, dst INT",
            "SELECT src, dst FROM edges", "SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src",
            "SELECT src, dst FROM reach"),
        ["non-linear-closure"] = Recursive(["edges"], "tc", "src INT, dst INT",
            "SELECT src, dst FROM edges", "SELECT a.src, b.dst FROM tc a JOIN tc b ON a.dst = b.src",
            "SELECT src, dst FROM tc"),
        ["null-from-the-step-under-a-not-null-base"] = Recursive(["edges", "links"], "r", "n INT, d INT, e INT",
            "SELECT src AS n, dst AS d, dst AS e FROM edges", "SELECT r.n, l.dst, r.d FROM r LEFT JOIN links l ON r.d = l.src",
            "SELECT n, d, e FROM r"),
        ["walks-as-a-multiset"] = Mutual(["edges"], 4, "SELECT src, dst FROM walk",
            B("walk", "src INT, dst INT", "SELECT src, dst FROM edges UNION ALL SELECT w.src, e.dst FROM walk w JOIN edges e ON w.dst = e.src")),
        ["walks-counted-in-a-later-binding"] = Mutual(["edges"], 3, "SELECT src, n, s FROM cnt",
            B("walk", "src INT, dst INT", "SELECT src, dst FROM edges UNION ALL SELECT w.src, e.dst FROM walk w JOIN edges e ON w.dst = e.src"),
            B("cnt", "src INT, n BIGINT, s BIGINT", "SELECT src, COUNT(*), SUM(dst) FROM walk GROUP BY src")),
        ["global-aggregate"] = Mutual(["t", "edges"], null, "SELECT k, m, s FROM c",
            B("r", "n INT", "SELECT x FROM t UNION SELECT e.dst FROM r JOIN edges e ON r.n = e.src"),
            B("c", "k BIGINT, m INT, s BIGINT", "SELECT COUNT(*), MAX(n), SUM(n) FROM r")),
        ["global-aggregate-read-back"] = Mutual(["t", "edges"], 6, "SELECT 'r', n, NULL FROM r UNION ALL SELECT 'c', k, m FROM c",
            B("r", "n INT", "SELECT x FROM t UNION SELECT e.dst FROM r JOIN edges e ON r.n = e.src WHERE e.dst > (SELECT COALESCE(MAX(m), -1) FROM c) - 3"),
            B("c", "k BIGINT, m INT", "SELECT COUNT(*), MAX(n) FROM r")),
        ["global-aggregate-read-forward"] = Mutual(["starts", "edges"], null, "SELECT 'r', n, NULL FROM r UNION ALL SELECT 'c', k, NULL FROM c",
            B("c", "k BIGINT", "SELECT COUNT(*) FROM r"),
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM r JOIN edges e ON r.n = e.src")),
        ["win-move"] = Mutual(["moves"], 5, "SELECT n FROM win",
            B("win", "n INT", "SELECT DISTINCT m.src FROM moves m WHERE NOT EXISTS (SELECT 1 FROM win w WHERE w.n = m.dst)")),
        ["left-join"] = Mutual(["starts", "links"], null, "SELECT n, d FROM r",
            B("r", "n INT, d INT", "SELECT x, x FROM starts UNION SELECT r.n, l.dst FROM r LEFT JOIN links l ON r.d = l.src WHERE r.d IS NOT NULL")),
        ["left-join-multiset"] = Mutual(["starts", "links"], 3, "SELECT n, d FROM r",
            B("r", "n INT, d INT", "SELECT x, x FROM starts UNION ALL SELECT r.n, l.dst FROM r LEFT JOIN links l ON r.d = l.src WHERE r.d IS NOT NULL")),
        ["left-join-residual"] = Mutual(["starts", "links"], null, "SELECT n, d FROM r",
            B("r", "n INT, d INT", "SELECT x, x FROM starts UNION SELECT r.n, l.dst FROM r LEFT JOIN links l ON r.d = l.src AND l.dst > r.n WHERE r.d IS NOT NULL")),
        ["right-join"] = Mutual(["starts", "links"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT COALESCE(r.n, l.src) FROM links l RIGHT JOIN r ON r.n = l.dst")),
        ["full-join"] = Mutual(["starts", "links"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT COALESCE(l.dst, r.n) FROM r FULL JOIN links l ON r.n = l.src")),
        ["cross-join-residual"] = Mutual(["starts", "edges"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM r JOIN edges e ON r.n < e.src")),
        ["min-distance"] = Mutual(["starts", "edges"], null, "SELECT n, MIN(dist) FROM d GROUP BY n",
            B("d", "n INT, dist INT", "SELECT x, 0 FROM starts UNION SELECT e.dst, MIN(d.dist + 1) FROM d JOIN edges e ON d.n = e.src GROUP BY e.dst")),
        ["min-distance-and-its-predecessor"] = Spelled(["starts", "edges"], "SELECT n, dist, via FROM d",
            B("d", "n INT, dist INT, via INT", "SELECT x, 0, x FROM starts UNION SELECT e.dst, MIN(d.dist + 1), ARG_MIN(d.n, d.dist) FROM d JOIN edges e ON d.n = e.src GROUP BY e.dst"),
            B("d", "n INT, dist INT, via INT", "SELECT x, 0, x FROM starts UNION SELECT e.dst, MIN(d.dist + 1), arg_min(d.n, (d.dist, d.n)) FROM d JOIN edges e ON d.n = e.src GROUP BY e.dst")),
        ["closure-of-struct-pairs"] = Mutual(["edges"], null, "SELECT p.s, p.d FROM r",
            B("r", "p STRUCT(s INT, d INT)", "SELECT {s: src, d: dst} FROM edges UNION SELECT {s: r.p.s, d: e.dst} FROM r JOIN edges e ON r.p.d = e.src")),
        ["structs-as-group-keys-in-rounds"] = Mutual(["starts", "edges"], 4, "SELECT k.n, k.m, c FROM r",
            B("r", "k STRUCT(n INT, m INT), c BIGINT", "SELECT {n: x, m: x}, CAST(1 AS BIGINT) FROM starts " +
                "UNION ALL SELECT {n: e.dst, m: r.k.m}, COUNT(*) FROM r JOIN edges e ON r.k.n = e.src GROUP BY {n: e.dst, m: r.k.m}")),
        ["paths-as-lists-in-rounds"] = Mutual(["starts", "edges"], 4, "SELECT n, len(path), path[1], path[-1], list_sort(path)[1] FROM r",
            B("r", "n INT, path INT[]", "SELECT x, [x] FROM starts UNION ALL SELECT e.dst, list_append(r.path, e.dst) FROM r JOIN edges e ON r.n = e.src")),
        ["unnest-in-the-loop"] = Mutual(["starts", "edges"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT u.y FROM r, (SELECT src, list(dst) AS ds FROM edges GROUP BY src) a, UNNEST(a.ds) AS u(y) WHERE a.src = r.n")),
        ["having"] = Mutual(["starts", "edges"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM r JOIN edges e ON r.n = e.src GROUP BY e.dst HAVING COUNT(*) >= 2")),
        ["sum-multiset-rounds"] = Mutual(["starts", "edges"], 4, "SELECT n, v FROM s",
            B("s", "n INT, v BIGINT", "SELECT x, CAST(1 AS BIGINT) FROM starts UNION ALL SELECT e.dst, SUM(s.v) FROM s JOIN edges e ON s.n = e.src GROUP BY e.dst")),
        ["count-rounds"] = Mutual(["starts", "edges"], 5, "SELECT n, c FROM s",
            B("s", "n INT, c BIGINT", "SELECT x, CAST(0 AS BIGINT) FROM starts UNION SELECT e.dst, COUNT(*) FROM s JOIN edges e ON s.n = e.src GROUP BY e.dst")),
        ["three-bindings-in-order"] = Mutual(["edges", "links"], 3, "SELECT 'a', s, d FROM a UNION ALL SELECT 'b', s, d FROM b UNION ALL SELECT 'c', s, d FROM c",
            B("a", "s INT, d INT", "SELECT src, dst FROM edges UNION SELECT c.s, e.dst FROM c JOIN edges e ON c.d = e.src"),
            B("b", "s INT, d INT", "SELECT a.s, l.dst FROM a JOIN links l ON a.d = l.src"),
            B("c", "s INT, d INT", "SELECT DISTINCT b.s, b.d FROM b UNION ALL SELECT a.s, a.d FROM a WHERE a.s = a.d")),
        ["mutual-multisets-rounds"] = Mutual(["edges", "links"], 4, "SELECT 'a', s, d FROM a UNION ALL SELECT 'b', s, d FROM b",
            B("a", "s INT, d INT", "SELECT src, dst FROM edges UNION ALL SELECT b.s, e.dst FROM b JOIN edges e ON b.d = e.src"),
            B("b", "s INT, d INT", "SELECT a.s, l.dst FROM a JOIN links l ON a.d = l.src")),
        ["mutual-sets"] = Mutual(["edges", "links"], null, "SELECT 'a', s, d FROM a UNION ALL SELECT 'b', s, d FROM b",
            B("a", "s INT, d INT", "SELECT src, dst FROM edges UNION SELECT a.s, e.dst FROM a JOIN edges e ON a.d = e.src"),
            B("b", "s INT, d INT", "SELECT a.s, l.dst FROM a JOIN links l ON a.d = l.src UNION SELECT b.s, a.d FROM b JOIN a ON b.d = a.s")),
        ["distinct-of-a-multiset"] = Mutual(["edges"], 3, "SELECT src, dst FROM d",
            B("w", "src INT, dst INT", "SELECT src, dst FROM edges UNION ALL SELECT w.src, e.dst FROM w JOIN edges e ON w.dst = e.src"),
            B("d", "src INT, dst INT", "SELECT DISTINCT src, dst FROM w WHERE src <> dst")),
        ["not-in-an-input-with-nulls"] = Mutual(["starts", "edges", "vals"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM r JOIN edges e ON r.n = e.src WHERE e.dst NOT IN (SELECT x FROM vals)")),
        ["not-in-a-null-probe"] = Mutual(["nstarts", "edges", "vals"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM nstarts UNION SELECT e.dst FROM r JOIN edges e ON r.n = e.src WHERE r.n NOT IN (SELECT x FROM vals)")),
        ["not-in-the-recursion"] = Mutual(["nstarts", "edges"], 4, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM nstarts UNION SELECT e.dst FROM edges e WHERE e.src IN (SELECT n FROM r) AND e.dst NOT IN (SELECT n FROM r)")),
        ["null-keys"] = Mutual(["nstarts", "edges"], null, "SELECT n, m FROM r",
            B("r", "n INT, m INT", "SELECT x, x FROM nstarts UNION SELECT e.dst, r.m FROM r JOIN edges e ON r.n = e.src UNION SELECT r.n, NULL FROM r WHERE r.m IS NULL")),
        ["exists-correlated"] = Mutual(["starts", "edges"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM edges e WHERE EXISTS (SELECT 1 FROM r WHERE r.n = e.src)")),
        ["not-exists-uncorrelated-rounds"] = Mutual(["starts", "edges"], 5, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM edges e WHERE NOT EXISTS (SELECT 1 FROM r)")),
        ["correlated-count-zero"] = Mutual(["starts", "edges"], 4, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM edges e WHERE (SELECT COUNT(*) FROM r r2 WHERE r2.n = e.src) = 0")),
        ["correlated-min"] = Mutual(["starts", "edges"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM edges e WHERE e.dst > (SELECT MIN(r2.n) FROM r r2 WHERE r2.n = e.src)")),
        ["uncorrelated-scalar"] = Mutual(["starts", "edges"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM r JOIN edges e ON r.n = e.src WHERE e.dst > (SELECT MIN(n) FROM r)")),
        ["uncorrelated-count"] = Mutual(["starts", "edges"], 5, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM r JOIN edges e ON r.n = e.src WHERE e.dst <= (SELECT COUNT(*) FROM r) + 1")),
        ["equal-to-the-maximum"] = Mutual(["starts", "edges"], 6, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT e.dst FROM edges e WHERE e.src = (SELECT MAX(n) FROM r)")),
        ["except-rounds"] = Mutual(["starts", "edges"], 5, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT q.n FROM (SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src EXCEPT SELECT n FROM r) q")),
        ["intersect"] = Mutual(["starts", "edges", "links"], null, "SELECT n FROM r",
            B("r", "n INT", "SELECT x FROM starts UNION SELECT q.n FROM (SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src INTERSECT SELECT l.dst FROM links l) q")),
        ["ordinary-cte-read-twice"] = Mutual(["starts", "edges"], null, "SELECT n FROM r",
            B("r", "n INT", "WITH s AS (SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src) SELECT x FROM starts UNION SELECT a.n FROM s a JOIN s b ON a.n = b.n")),

        // HUGEINT (docs/design-hugeint.md): counts of walks, each round's multiplied by 2^16, past BIGINT by the fifth
        // round; and BIGINTs near 2^62 whose SUM is a HUGEINT, as in DuckDB, under its dialect.
        ["hugeint-walk-counts-past-bigint"] = Mutual(["starts", "edges"], 5, "SELECT n, v FROM s",
            B("s", "n INT, v HUGEINT", "SELECT x, CAST(1 AS HUGEINT) FROM starts UNION ALL SELECT e.dst, SUM(s.v) * 65536 FROM s JOIN edges e ON s.n = e.src GROUP BY e.dst"))
            with { Dialect = SqlDialect.DuckDb },
        ["bigint-sums-into-a-hugeint"] = Mutual(["edges"], 3, "SELECT src, s FROM cnt",
            B("walk", "src INT, dst INT", "SELECT src, dst FROM edges UNION ALL SELECT w.src, e.dst FROM walk w JOIN edges e ON w.dst = e.src"),
            B("cnt", "src INT, s HUGEINT", "SELECT src, SUM(CAST(4611686018427387904 AS BIGINT) + dst) FROM walk GROUP BY src"))
            with { Dialect = SqlDialect.DuckDb },

        // DECIMAL SUM and AVG under DuckDB's dialect (decided 2026-12-20): sums of DECIMAL(4,2) values past four digits,
        // which a DECIMAL(38, 2) holds, in rounds; and means of walks' decimals, grouped (DuckDB's avg function) and
        // without GROUP BY (its SUM / COUNT), whose DOUBLEs differ in their last digits.
        ["decimal-sums-past-their-precision"] = Mutual(["starts", "edges"], 4, "SELECT n, CAST(v AS VARCHAR) FROM s",
            B("s", "n INT, v DECIMAL(38,2)", "SELECT x, CAST(9.99 - x * 0.37 AS DECIMAL(4,2)) FROM starts " +
                "UNION ALL SELECT e.dst, SUM(CAST(9.99 - s.n * 0.37 AS DECIMAL(4,2))) + SUM(s.v) FROM s JOIN edges e ON s.n = e.src GROUP BY e.dst"))
            with { Dialect = SqlDialect.DuckDb },
        ["decimal-means-in-rounds"] = Mutual(["starts", "edges"], 3, "SELECT 'a', n, m, NULL FROM a UNION ALL SELECT 'g', NULL, m, CAST(t AS VARCHAR) FROM g",
            B("s", "n INT, v DECIMAL(9,2)", "SELECT x, CAST(x * 0.37 AS DECIMAL(9,2)) FROM starts " +
                "UNION ALL SELECT e.dst, CAST(s.v + e.src * 1.13 AS DECIMAL(9,2)) FROM s JOIN edges e ON s.n = e.src"),
            B("a", "n INT, m DOUBLE", "SELECT n, AVG(v) FROM s GROUP BY n"),
            B("g", "m DOUBLE, t DECIMAL(38,2)", "SELECT AVG(v), SUM(v) FROM s"))
            with { Dialect = SqlDialect.DuckDb },
    };

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in Cases.Keys)
        {
            data.Add(name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void EveryStep_EqualsTheIteratedDefinition(string name)
    {
        var c = Cases[name];
        var plan = Resolve(c);

        // A step: up to six operations, each (table, two values, kind, which existing row).
        var genOp = Gen.Select(Gen.Int[0, c.Tables.Length - 1], Gen.Int[0, 7], Gen.Int[0, 7], Gen.Int[0, 9], Gen.Int[0, 999]);
        Gen.Select(Gen.OneOfConst(3, 4, 6, 8), genOp.Array[0, 6].Array[1, 8]).Sample((domain, steps) =>
        {
            using var oracle = new IteratedDuckDb(c);
            var queries = Enum.GetValues<CompilePath>().Where(p => p != CompilePath.Workers).ToDictionary(p => p, p => Compile(plan, p));
            Assert.True(PlanToCircuit.TryCompileParallel(PlanOptimizer.Optimize(plan), 3, out var parallel), name + " refused");
            using var workers = parallel!;
            var accumulated = Enum.GetValues<CompilePath>().ToDictionary(p => p, _ => ZSet<StructuralRow, Z64>.Empty);
            var contents = c.Tables.ToDictionary(t => t, _ => new Dictionary<string, (object?[] Row, long Count)>(), StringComparer.Ordinal);
            var history = new List<string>();
            for (var s = 0; s < steps.Length; s++)
            {
                var deltas = Apply(c, contents, steps[s], domain, history);
                foreach (var (path, q) in queries)
                {
                    foreach (var (table, delta) in deltas)
                    {
                        if (delta.Count > 0)
                        {
                            q.Table(table).Push(delta);
                        }
                    }

                    q.Step();
                    accumulated[path] += q.Current;
                }

                foreach (var (table, delta) in deltas)
                {
                    if (delta.Count > 0)
                    {
                        workers.Table(table).Push(delta);
                    }
                }

                workers.Step();
                accumulated[CompilePath.Workers] += workers.Current;

                var expected = oracle.Evaluate(contents);
                foreach (var (path, rows) in accumulated)
                {
                    // Where DuckDB's long double is wider than a double, its AVG over a 128-bit state may differ in
                    // the last bit (PlatformAverages).
                    var actual = Normalize(rows);
                    var why = string.Empty;
                    Assert.True(
                        Same(actual, expected) || PlatformAverages.Accepts(expected, actual, plan.Schema.Columns.Count, () => oracle.EvaluateStates(contents), out why),
                        $"{name}, {path} path, step {s}: expected {Show(expected)}, got {Show(actual)}{why}\n  " +
                        string.Join("\n  ", history));
                }
            }
        }, iter: OracleDepth.Iterations(8));
    }

    /// <summary>
    /// The oracle's states (<see cref="PlatformAverages"/>) of the loop with a grouped AVG of a DECIMAL: run with each
    /// AVG as its state, each row of the final query has its state at the same place, and DuckDB's mean of each group is
    /// the emulation's at this platform's width (<see cref="LongDoubleAverage"/>). The groups have 222 to 753 rows, where
    /// the divisor, the count times 100, passes 2^11; node 3's mean (36799 hundredths over 222 rows) is one whose last bit
    /// x87's 64 bits change, so a DuckDB of that width is accepted there through these states, and no other.
    /// </summary>
    [Fact]
    public void TheIteratedStates_OfTheDecimalMeans_GiveDuckDbsMeans()
    {
        using var oracle = new IteratedDuckDb(Cases["decimal-means-in-rounds"]);
        var contents = new Dictionary<string, Dictionary<string, (object?[] Row, long Count)>>(StringComparer.Ordinal)
        {
            ["starts"] = new(StringComparer.Ordinal) { ["0"] = ([0], 19), ["1"] = ([1], 35), ["2"] = ([2], 16), ["3"] = ([3], 41) },
            ["edges"] = new(StringComparer.Ordinal)
            {
                ["0|2"] = ([0, 2], 3), ["1|0"] = ([1, 0], 2), ["0|1"] = ([0, 1], 4), ["1|1"] = ([1, 1], 2), ["1|3"] = ([1, 3], 1),
            },
        };
        var expected = oracle.Evaluate(contents);
        var states = oracle.EvaluateStates(contents)!;
        Assert.Equal(expected.Count, states.Count);
        var narrow = new Dictionary<string, long>(StringComparer.Ordinal);
        var wide = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, count) in expected)
        {
            var cells = key.Split('|');
            if (cells[0] != "a")
            {
                narrow[key] = count;
                wide[key] = count;
                continue;
            }

            var state = states.Keys.Single(k => k.StartsWith($"a|{cells[1]}|", StringComparison.Ordinal)).Split('|')[2];
            var parts = state[PlatformAverages.Marker.Length..].Split(':');
            Assert.Equal("DECIMAL(9,2)", parts[0]);
            var sum = System.Numerics.BigInteger.Parse(parts[1], CultureInfo.InvariantCulture);
            var rows = long.Parse(parts[2], CultureInfo.InvariantCulture);
            Assert.InRange(rows, 222, 753);
            string Mean(int precision) => LongDoubleAverage.Mean(sum, rows, 2, precision).ToString("R", CultureInfo.InvariantCulture);
            Assert.Equal(Mean(LongDoubleAverage.PlatformPrecision), cells[2]);
            Assert.True((cells[1] == "3") == (Mean(53) != Mean(64)), $"node {cells[1]}: {Mean(53)} at 53 bits, {Mean(64)} at 64");
            narrow[$"a|{cells[1]}|{Mean(53)}|{cells[3]}"] = count;
            wide[$"a|{cells[1]}|{Mean(64)}|{cells[3]}"] = count;
        }

        Assert.True(PlatformAverages.Accepts(wide, narrow, states, 4, 64, out var why), why);
        Assert.False(PlatformAverages.Accepts(wide, narrow, states, 4, 113, out _));
    }

    /// <summary>One step's operations on the tables' multisets; returns each table's delta.</summary>
    private static Dictionary<string, List<(object?[] Row, long Weight)>> Apply(
        Case c,
        Dictionary<string, Dictionary<string, (object?[] Row, long Count)>> contents,
        (int Table, int A, int B, int Kind, int Pick)[] ops,
        int domain,
        List<string> history)
    {
        var deltas = c.Tables.ToDictionary(t => t, _ => new Dictionary<string, (object?[] Row, long Weight)>(), StringComparer.Ordinal);
        var log = new List<string>();
        foreach (var (tableIndex, a, b, kind, pick) in ops)
        {
            var table = c.Tables[tableIndex];
            var bag = contents[table];
            object?[] row;
            long weight;
            if (kind < 6 || bag.Count == 0)
            {
                // Insert one copy: a new row, or (kind 0, 1) one more copy of an existing one.
                row = kind < 2 && bag.Count > 0 ? bag.Values.ElementAt(pick % bag.Count).Row : NewRow(table, a, b, domain);
                weight = 1;
            }
            else
            {
                // Delete one copy (kind 6 to 8), or every copy (kind 9).
                var existing = bag.Values.ElementAt(pick % bag.Count);
                row = existing.Row;
                weight = kind == 9 ? -existing.Count : -1;
            }

            var key = Key(row);
            var count = (bag.TryGetValue(key, out var e) ? e.Count : 0) + weight;
            if (count == 0)
            {
                bag.Remove(key);
            }
            else
            {
                bag[key] = (row, count);
            }

            var delta = deltas[table];
            delta[key] = (row, (delta.TryGetValue(key, out var d) ? d.Weight : 0) + weight);
            log.Add($"{table} {(weight > 0 ? "+" : string.Empty)}{weight} ({key})");
        }

        history.Add($"step {history.Count}: " + string.Join(", ", log));
        return deltas.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Values.Where(x => x.Weight != 0).ToList(),
            StringComparer.Ordinal);
    }

    private static object?[] NewRow(string table, int a, int b, int domain)
    {
        var columns = TableColumns[table];
        if (columns.Contains(',', StringComparison.Ordinal))
        {
            return [a % domain, b % domain];
        }

        // A nullable single column holds NULL about one time in eight.
        return [!columns.Contains("NOT NULL", StringComparison.Ordinal) && a == 7 ? null : a % domain];
    }

    private static LogicalPlan Resolve(Case c)
    {
        if (c.Dialect != SqlDialect.Default)
        {
            return SqlProgram.Resolve(
                    [.. c.Tables.Select(t => $"CREATE TABLE {t} ({TableColumns[t]})"), "CREATE VIEW v AS " + c.Sql],
                    new HashSet<string>(["v"]),
                    dialect: c.Dialect)
                .Views.Single(v => v.ViewName == "v").Query;
        }

        var resolver = new Resolver(new Catalog());
        foreach (var table in c.Tables)
        {
            resolver.Resolve(Parser.ParseStatement($"CREATE TABLE {table} ({TableColumns[table]})"));
        }

        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(c.Sql))).Query;
    }

    private static CompiledQuery CompileInBlocks(LogicalPlan plan)
    {
        _ = ArrowSqlSnapshotCodecs.Instance; // blocks need what it lies in
        using var loops = TraceBlocksMode.UseLoops(0);
        return PlanToCircuit.Compile(plan);
    }

    private static CompiledQuery Compile(LogicalPlan plan, CompilePath path) => path switch
    {
        CompilePath.Typed => PlanToCircuit.Compile(plan),
        CompilePath.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
        CompilePath.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
        CompilePath.Optimized => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
        CompilePath.Blocks => CompileInBlocks(PlanOptimizer.Optimize(plan)),
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    private static string Key(object?[] row) => string.Join("|", row.Select(Cell));

    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        sbyte or byte or short or ushort or int or uint or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        System.Numerics.BigInteger i => i.ToString(CultureInfo.InvariantCulture),
        Int128 i => i.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => v.ToString()!,
    };

    private static Dictionary<string, long> Normalize(ZSet<StructuralRow, Z64> rows)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (row, weight) in rows)
        {
            var key = string.Join("|", Enumerable.Range(0, row.Count).Select(i => Cell(row[i])));
            result[key] = result.GetValueOrDefault(key) + weight.Value;
        }

        foreach (var key in result.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList())
        {
            result.Remove(key);
        }

        return result;
    }

    private static bool Same(Dictionary<string, long> a, Dictionary<string, long> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var w) && w == kv.Value);

    private static string Show(Dictionary<string, long> rows) =>
        "{" + string.Join(", ", rows.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Value == 1 ? kv.Key : $"{kv.Key} x{kv.Value}")) + "}";

    /// <summary>The definition, iterated in DuckDB: each binding a table of its declared columns.</summary>
    private sealed class IteratedDuckDb : IDisposable
    {
        private const int MaxIterations = 1000;
        private readonly Case _case;
        private readonly DuckDBConnection _duck;

        public IteratedDuckDb(Case c)
        {
            _case = c;
            _duck = DuckDbOracle.Open([.. c.Tables.Select(table => $"CREATE TABLE {table} ({TableColumns[table]})")]);
        }

        public void Dispose()
        {
            // The connection is this thread's (DuckDbOracle), kept for the next iteration.
        }

        /// <summary>The final query's rows over <paramref name="contents"/>, the loop run from empty bindings.</summary>
        public Dictionary<string, long> Evaluate(Dictionary<string, Dictionary<string, (object?[] Row, long Count)>> contents) =>
            Evaluate(contents, _case.Bindings, _case.Final);

        /// <summary>
        /// The rows Evaluate gives with each AVG of the bodies and the final query replaced by its state
        /// (<see cref="PlatformAverages.StateSql"/>), a binding's column that holds one declared VARCHAR; null where
        /// the loop has no AVG.
        /// </summary>
        public Dictionary<string, long>? EvaluateStates(Dictionary<string, Dictionary<string, (object?[] Row, long Count)>> contents)
        {
            var final = PlatformAverages.StateSql(_case.Final);
            var bodies = _case.Bindings.Select(b => PlatformAverages.StateSql(b.Body)).ToList();
            if (final is null && bodies.All(b => b is null))
            {
                return null;
            }

            // The declared tables, which the bodies read, so each body can be described.
            foreach (var b in _case.Bindings)
            {
                Execute($"CREATE OR REPLACE TABLE {b.Name} ({b.Columns})");
            }

            var bindings = _case.Bindings.Select((b, k) => bodies[k] is { } body ? b with { Body = body, Columns = StateColumns(b, body) } : b).ToList();
            return Evaluate(contents, bindings, final ?? _case.Final);
        }

        /// <summary>A binding's columns, each that its state body makes a VARCHAR where its body does not declared
        /// VARCHAR.</summary>
        private string StateColumns(Binding binding, string stateBody)
        {
            var declared = PlatformAverages.TopLevel(binding.Columns);
            var types = Describe(binding.Body);
            var stateTypes = Describe(stateBody);
            return string.Join(", ", declared.Select((column, j) =>
                stateTypes[j] == "VARCHAR" && types[j] != "VARCHAR" ? column.Trim().Split(' ')[0] + " VARCHAR" : column.Trim()));
        }

        private List<string> Describe(string sql)
        {
            using var cmd = _duck.CreateCommand();
            cmd.CommandText = "DESCRIBE " + sql;
            using var reader = cmd.ExecuteReader();
            var types = new List<string>();
            while (reader.Read())
            {
                types.Add(reader.GetString(1));
            }

            return types;
        }

        private Dictionary<string, long> Evaluate(
            Dictionary<string, Dictionary<string, (object?[] Row, long Count)>> contents,
            IReadOnlyList<Binding> bindingsInOrder,
            string final)
        {
            foreach (var (table, bag) in contents)
            {
                Execute($"DELETE FROM {table}");
                var values = bag.Values.SelectMany(e => Enumerable.Repeat("(" + string.Join(", ", e.Row.Select(Literal)) + ")", (int)e.Count)).ToList();
                if (values.Count > 0)
                {
                    Execute($"INSERT INTO {table} VALUES " + string.Join(", ", values));
                }
            }

            foreach (var b in bindingsInOrder)
            {
                Execute($"CREATE OR REPLACE TABLE {b.Name} ({b.Columns})");
            }

            for (var i = 0; i < (_case.Rounds ?? int.MaxValue); i++)
            {
                if (i == MaxIterations)
                {
                    throw new InvalidOperationException($"the definition did not converge in {MaxIterations} iterations");
                }

                var changed = false;
                foreach (var b in bindingsInOrder)
                {
                    // The body's rows, cast to the binding's declared columns.
                    Execute($"CREATE OR REPLACE TEMP TABLE next_rows AS SELECT * FROM {b.Name} LIMIT 0");
                    Execute($"INSERT INTO next_rows SELECT * FROM ({b.Body}) AS body");
                    var differ = Scalar(
                        $"SELECT COUNT(*) FROM ((SELECT * FROM next_rows EXCEPT ALL SELECT * FROM {b.Name}) " +
                        $"UNION ALL (SELECT * FROM {b.Name} EXCEPT ALL SELECT * FROM next_rows))");
                    if (differ != 0)
                    {
                        changed = true;
                        Execute($"DELETE FROM {b.Name}");
                        Execute($"INSERT INTO {b.Name} SELECT * FROM next_rows");
                    }
                }

                if (!changed)
                {
                    break;
                }
            }

            using var cmd = _duck.CreateCommand();
            cmd.CommandText = final;
            using var reader = cmd.ExecuteReader();
            var rows = new Dictionary<string, long>(StringComparer.Ordinal);
            while (reader.Read())
            {
                var key = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.IsDBNull(i) ? null : reader.GetValue(i))));
                rows[key] = rows.GetValueOrDefault(key) + 1;
            }

            return rows;
        }

        private static string Literal(object? v) => v is null ? "NULL" : Convert.ToString(v, CultureInfo.InvariantCulture)!;

        private void Execute(string sql)
        {
            using var cmd = _duck.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private long Scalar(string sql)
        {
            using var cmd = _duck.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }
}
