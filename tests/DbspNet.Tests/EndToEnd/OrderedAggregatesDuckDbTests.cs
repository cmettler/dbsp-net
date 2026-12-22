// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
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
/// <c>ARG_MIN</c>, <c>ARG_MAX</c> and <c>STRING_AGG</c> against DuckDB 2.0.1: after every step of random
/// multiset inserts and deletes (NULLs, duplicates, ties), the accumulated output of every compile path
/// equals DuckDB's rows for the tables as they stand. Where DuckDB's answer depends on the order it reads
/// the rows (a tie of <c>ARG_MIN</c>, an unordered <c>STRING_AGG</c>), its side of the comparison is
/// written with DbspNet's rule spelled out (the tie to the least argument, the order by value), which
/// DuckDB computes deterministically; the queries name their NULL order, where DuckDB's default (NULLS
/// LAST either way) differs from DbspNet's (PostgreSQL's).
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class OrderedAggregatesDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
    }

    private const string Ddl = "CREATE TABLE t (g INT NOT NULL, a INT, v INT, s VARCHAR)";

    /// <summary>Our query and DuckDB's spelling of the same meaning.</summary>
    public static TheoryData<string, string, string> Queries => new()
    {
        {
            "arg-min-and-arg-max",
            "SELECT g, ARG_MIN(a, v), ARG_MAX(a, v), MIN_BY(s, v) FROM t GROUP BY g",
            "SELECT g, arg_min(a, (v, a)) FILTER (WHERE v IS NOT NULL), arg_max(a, (v, -a)) FILTER (WHERE v IS NOT NULL), " +
            "arg_min(s, (v, s)) FILTER (WHERE v IS NOT NULL) FROM t GROUP BY g"
        },
        {
            // Two aggregates that differ only in their separator or order are two (PlanCse shared them, 2026-12-21).
            "separators-and-orders-in-a-union",
            "SELECT 1 AS w, g, STRING_AGG(s, ',' ORDER BY s), STRING_AGG(s, ',' ORDER BY v NULLS LAST, s) FROM t GROUP BY g " +
            "UNION ALL SELECT 2, g, STRING_AGG(s, ';' ORDER BY s), STRING_AGG(s, ',' ORDER BY v DESC NULLS LAST, s) FROM t GROUP BY g " +
            "UNION ALL SELECT 3, g, STRING_AGG(s, ',' ORDER BY s DESC), STRING_AGG(s, ',' ORDER BY v NULLS FIRST, s) FROM t GROUP BY g",
            "SELECT 1 AS w, g, string_agg(s, ',' ORDER BY s), string_agg(s, ',' ORDER BY v NULLS LAST, s) FROM t GROUP BY g " +
            "UNION ALL SELECT 2, g, string_agg(s, ';' ORDER BY s), string_agg(s, ',' ORDER BY v DESC NULLS LAST, s) FROM t GROUP BY g " +
            "UNION ALL SELECT 3, g, string_agg(s, ',' ORDER BY s DESC), string_agg(s, ',' ORDER BY v NULLS FIRST, s) FROM t GROUP BY g"
        },
        {
            "global-arg-min",
            "SELECT ARGMIN(g, a) FROM t",
            "SELECT arg_min(g, (a, g)) FILTER (WHERE a IS NOT NULL) FROM t"
        },
        {
            "string-agg-ordered",
            "SELECT g, STRING_AGG(s, '-' ORDER BY v DESC NULLS LAST, a NULLS FIRST) FROM t GROUP BY g",
            "SELECT g, string_agg(s, '-' ORDER BY v DESC NULLS LAST, a NULLS FIRST, s) FROM t GROUP BY g"
        },
        {
            "string-agg-unordered-of-integers",
            "SELECT g, STRING_AGG(a), GROUP_CONCAT(v, '|') FROM t GROUP BY g",
            "SELECT g, string_agg(CAST(a AS VARCHAR), ',' ORDER BY CAST(a AS VARCHAR)), " +
            "string_agg(CAST(v AS VARCHAR), '|' ORDER BY CAST(v AS VARCHAR)) FROM t GROUP BY g"
        },
        {
            "string-agg-distinct",
            "SELECT g, STRING_AGG(DISTINCT s, ',' ORDER BY s DESC) FROM t GROUP BY g",
            "SELECT g, string_agg(DISTINCT s, ',' ORDER BY s DESC) FROM t GROUP BY g"
        },
        {
            "with-filter-and-having",
            "SELECT g, ARG_MAX(s, a) FILTER (WHERE v > 1), STRING_AGG(s, ';' ORDER BY a NULLS FIRST) FILTER (WHERE a > 0) " +
            "FROM t GROUP BY g HAVING COUNT(*) > 1",
            "SELECT g, arg_min(s, (-a, s)) FILTER (WHERE v > 1 AND a IS NOT NULL), " +
            "string_agg(s, ';' ORDER BY a NULLS FIRST, s) FILTER (WHERE a > 0) FROM t GROUP BY g HAVING COUNT(*) > 1"
        },
        {
            "in-an-expression",
            "SELECT g, ARG_MIN(a, v) + 1, LENGTH(STRING_AGG(s, '' ORDER BY s)) FROM t GROUP BY g",
            "SELECT g, arg_min(a, (v, a)) FILTER (WHERE v IS NOT NULL) + 1, length(string_agg(s, '' ORDER BY s)) FROM t GROUP BY g"
        },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql, string duckDbSql)
    {
        var plan = Resolve(sql);
        var genRow = Gen.Select(Gen.Int[0, 2], Gen.Int[-1, 3], Gen.Int[-1, 3], Gen.Int[-1, 3]);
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
                foreach (var ((g, a, v, text), kind, pick) in steps[s])
                {
                    object?[] row;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        row = kind < 2 && bag.Count > 0
                            ? bag.Values.ElementAt(pick % bag.Count).Row
                            : [g, a < 0 ? null : a, v < 0 ? null : v, text < 0 ? null : ((char)('a' + text)).ToString()];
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

                var expected = Query(duck, duckDbSql);
                foreach (var (path, rows) in accumulated)
                {
                    var actual = Normalize(rows);
                    Assert.True(
                        Same(actual, expected),
                        $"{name}, {path} path, step {s}: expected {Show(expected)}, got {Show(actual)}\n  " + string.Join("\n  ", history));
                }
            }
        }, iter: OracleDepth.Iterations(30));
    }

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
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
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
