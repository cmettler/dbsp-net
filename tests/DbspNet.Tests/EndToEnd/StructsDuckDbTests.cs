// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections;
using System.Globalization;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// STRUCT against DuckDB 2.0.1: after every step of random multiset inserts and deletes, the accumulated
/// output of every compile path equals DuckDB's rows for the tables as they stand. A struct column of
/// the table and structs built from columns, as keys (<c>GROUP BY</c>, <c>DISTINCT</c>, a join), ordered
/// (<c>MIN</c>, <c>MAX</c>, comparisons, <c>ORDER BY … LIMIT</c>, <c>ARG_MIN</c> by a struct), with NULL
/// structs and NULL fields, nested, accessed and cast. A struct value is compared by its fields in
/// order, rendered alike on both sides.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class StructsDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
    }

    private const string Ddl = "CREATE TABLE t (g INT NOT NULL, a INT, b VARCHAR, s STRUCT(x INT, y VARCHAR))";

    private const string Pairs = "(SELECT g, {x: a, y: b} AS p FROM t)";

    public static TheoryData<string, string> Queries => new()
    {
        { "group-by-a-struct-column", "SELECT s, COUNT(*), SUM(g) FROM t GROUP BY s" },
        { "group-by-a-built-struct", $"SELECT p, COUNT(*) FROM {Pairs} q GROUP BY p" },
        { "distinct", "SELECT DISTINCT s FROM t" },
        { "count-distinct", "SELECT g, COUNT(DISTINCT s) FROM t GROUP BY g" },
        { "join-on-structs", $"SELECT l.g, r.g FROM {Pairs} l JOIN {Pairs} r ON l.p = r.p AND l.g < r.g" },
        { "join-a-column-to-a-built-struct", $"SELECT l.g, r.g FROM t l JOIN {Pairs} r ON l.s = r.p" },
        { "min-and-max", "SELECT g, MIN(s), MAX({x: a, y: b}) FROM t GROUP BY g" },
        { "comparisons", "SELECT g, s = {x: a, y: b}, s < {x: a, y: b}, s >= {x: 1, y: 'b'} FROM t" },
        { "order-by-limit", "SELECT s, g FROM t ORDER BY s, g LIMIT 3" },
        { "arg-min-by-a-struct", "SELECT g, ARG_MIN(a, {u: b, v: a}) FROM t GROUP BY g" },
        { "fields-and-nesting", "SELECT g, s.x, t.s.y, {p: s, q: {r: a}}.q.r, s['x'] FROM t WHERE s.x > 0 OR s IS NULL" },
        { "cast", "SELECT CAST(s AS STRUCT(x BIGINT, y VARCHAR)), g FROM t" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql)
    {
        var plan = Resolve(sql);
        var genRow = Gen.Select(Gen.Int[0, 2], Gen.Int[-1, 3], Gen.Int[-1, 3], Gen.Int[-2, 3], Gen.Int[-1, 3]);
        var genOp = Gen.Select(genRow, Gen.Int[0, 9], Gen.Int[0, 999]);
        genOp.Array[0, 6].Array[1, 8].Sample(steps =>
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            Execute(duck, Ddl);
            var queries = Enum.GetValues<CompilePath>().ToDictionary(p => p, p => Compile(plan, p));
            var accumulated = queries.Keys.ToDictionary(p => p, _ => ZSet<StructuralRow, Z64>.Empty);
            var bag = new Dictionary<string, (object?[] Row, long Count)>(StringComparer.Ordinal);
            var history = new List<string>();
            for (var s = 0; s < steps.Length; s++)
            {
                var delta = new Dictionary<string, (object?[] Row, long Weight)>(StringComparer.Ordinal);
                foreach (var ((g, a, b, sx, sy), kind, pick) in steps[s])
                {
                    object?[] row;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        // s: NULL (sx = -2), or a struct whose fields may be NULL.
                        row = kind < 2 && bag.Count > 0
                            ? bag.Values.ElementAt(pick % bag.Count).Row
                            : [g, a < 0 ? null : a, Text(b), sx == -2 ? null : new StructuralRow(sx < 0 ? null : sx, Text(sy))];
                        weight = 1;
                    }
                    else
                    {
                        var e = bag.Values.ElementAt(pick % bag.Count);
                        row = e.Row;
                        weight = kind == 9 ? -e.Count : -1;
                    }

                    var key = string.Join("|", row.Select(Cell));
                    var count = (bag.TryGetValue(key, out var have) ? have.Count : 0) + weight;
                    if (count == 0)
                    {
                        bag.Remove(key);
                    }
                    else
                    {
                        bag[key] = (row, count);
                    }

                    delta[key] = (row, (delta.TryGetValue(key, out var d) ? d.Weight : 0) + weight);
                }

                history.Add($"step {s}: " + string.Join(", ", delta.Where(x => x.Value.Weight != 0).Select(x => $"{x.Key} {x.Value.Weight:+#;-#}")));
                var changes = delta.Values.Where(x => x.Weight != 0).Select(x => (x.Row, x.Weight)).ToList();
                foreach (var (path, q) in queries)
                {
                    if (changes.Count > 0)
                    {
                        q.Table("t").Push(changes);
                    }

                    q.Step();
                    accumulated[path] += q.Current;
                }

                Execute(duck, "DELETE FROM t");
                foreach (var (row, n) in bag.Values)
                {
                    for (var i = 0; i < n; i++)
                    {
                        Execute(duck, "INSERT INTO t VALUES (" + string.Join(", ", row.Select(Literal)) + ")");
                    }
                }

                var expected = Query(duck, sql);
                foreach (var (path, rows) in accumulated)
                {
                    var actual = Normalize(rows);
                    Assert.True(
                        Same(actual, expected),
                        $"{name}, {path} path, step {s}: expected {Show(expected)}, got {Show(actual)}\n  " + string.Join("\n  ", history));
                }
            }
        }, iter: OracleDepth.Iterations(25));
    }

    private static string? Text(int v) => v < 0 ? null : ((char)('a' + v)).ToString();

    private static LogicalPlan Resolve(string sql)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement(Ddl));
        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query;
    }

    private static CompiledQuery Compile(LogicalPlan plan, CompilePath path) => path switch
    {
        CompilePath.Typed => PlanToCircuit.Compile(plan),
        CompilePath.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
        CompilePath.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
        CompilePath.Optimized => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    private static string Literal(object? v) => v switch
    {
        null => "NULL",
        string s => "'" + s + "'",
        StructuralRow r => "{'x': " + Literal(r[0]) + ", 'y': " + Literal(r[1]?.ToString()) + "}",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>A cell as text: numbers as integers, a struct (ours a row, DuckDB's a dictionary) as its
    /// fields in order.</summary>
    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        StructuralRow r => "{" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i]))) + "}",
        IDictionary d => "{" + string.Join(", ", d.Values.Cast<object?>().Select(Cell)) + "}",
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

    private static Dictionary<string, long> Query(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var key = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.IsDBNull(i) ? null : reader.GetValue(i))));
            rows[key] = rows.GetValueOrDefault(key) + 1;
        }

        return rows;
    }

    private static void Execute(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static bool Same(Dictionary<string, long> a, Dictionary<string, long> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var w) && w == kv.Value);

    private static string Show(Dictionary<string, long> rows) =>
        "{" + string.Join(", ", rows.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value == 1 ? kv.Key : $"{kv.Key} x{kv.Value}")) + "}";
}
