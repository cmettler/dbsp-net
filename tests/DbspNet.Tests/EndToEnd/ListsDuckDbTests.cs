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
/// LIST against DuckDB 2.0.1: after every step of random multiset inserts and deletes, the accumulated
/// output of every compile path equals DuckDB's rows for the tables as they stand. List columns with NULL
/// lists, empty lists and NULL elements: the list functions, lists as keys (<c>GROUP BY</c>,
/// <c>DISTINCT</c>) and ordered (<c>MIN</c>, <c>MAX</c>, <c>ORDER BY … LIMIT</c>), the list aggregates,
/// and <c>UNNEST</c> in a select list and in FROM (both spellings), followed by an aggregate. Where
/// DuckDB's answer depends on the order it reads rows, its side spells out DbspNet's rule.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class ListsDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
    }

    private const string Ddl = "CREATE TABLE t (g INT NOT NULL, l INT[], s VARCHAR[])";

    /// <summary>Our query, and DuckDB's spelling of it where it differs.</summary>
    public static TheoryData<string, string, string?> Queries => new()
    {
        { "access", "SELECT g, len(l), l[1], l[-1], l[2:3], l[:1], list_contains(l, 1), list_position(l, 2) FROM t", null },
        { "functions", "SELECT g, list_sort(l), list_reverse(l), list_concat(l, [9]), array_to_string(l, ','), list_has_any(l, [1, 2]), list_append(l, 0) FROM t", null },
        { "more-functions", "SELECT g, list_sort(list_distinct(l)), list_min(l), list_max(l), flatten([l, [5]]), array_to_string(s, '-'), len(s) FROM t", null },
        { "group-by-a-list", "SELECT l, COUNT(*), SUM(g) FROM t GROUP BY l", null },
        { "distinct", "SELECT DISTINCT s FROM t", null },
        { "min-max-of-lists", "SELECT g, MIN(l), MAX(s) FROM t GROUP BY g", null },
        { "order-by-limit", "SELECT l, g FROM t ORDER BY l NULLS LAST, g LIMIT 3", null },
        { "list-aggregate", "SELECT g, LIST(l[1] ORDER BY l[1] NULLS LAST), ARRAY_AGG(DISTINCT s[1] ORDER BY s[1] NULLS LAST) FROM t GROUP BY g", null },
        { "arg-min-n", "SELECT g, ARG_MIN(l[1], len(l), 2) FROM t GROUP BY g",
            "SELECT g, arg_min(l[1], (len(l), l[1]), 2) FILTER (WHERE len(l) IS NOT NULL) FROM t GROUP BY g" },
        { "unnest-in-select", "SELECT g, unnest(l) FROM t", null },
        { "unnest-in-from", "SELECT t.g, u.x FROM t, UNNEST(t.l) AS u(x)", null },
        { "unnest-as-duckdb-derived", "SELECT t.g, u.e FROM t, (SELECT unnest(t.s) AS e) AS u", null },
        { "unnest-then-aggregate", "SELECT u.x, COUNT(*) FROM t, UNNEST(t.l) AS u(x) GROUP BY u.x", null },
        { "x-in-list", "SELECT g FROM t WHERE list_contains(l, 2) OR list_contains(s, 'a')", null },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql, string? duckDbSql) => EveryStepEqualsDuckDb(name, sql, duckDbSql);

    /// <summary>The check of <see cref="EveryStep_EqualsDuckDb"/> for a query over <see cref="Ddl"/>'s table: after
    /// every step of random inserts and deletes, every compile path's accumulated output equals DuckDB's rows.</summary>
    internal static void EveryStepEqualsDuckDb(string name, string sql, string? duckDbSql)
    {
        var plan = Resolve(sql);
        // A list: NULL (length -1), or 0 to 3 elements from a small domain, an element NULL now and then.
        var genList = Gen.Select(Gen.Int[-1, 3], Gen.Int[-1, 3].Array[3]);
        var genRow = Gen.Select(Gen.Int[0, 2], genList, genList);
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
                foreach (var ((g, ints, texts), kind, pick) in steps[s])
                {
                    object?[] row;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        row = kind < 2 && bag.Count > 0
                            ? bag.Values.ElementAt(pick % bag.Count).Row
                            : [g, List(ints, v => v), List(texts, Text)];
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

                var expected = Query(duck, duckDbSql ?? sql);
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

    private static StructuralRow? List((int Length, int[] Items) spec, Func<int, object?> element) =>
        spec.Length < 0 ? null : new StructuralRow([.. spec.Items.Take(spec.Length).Select(v => v < 0 ? null : element(v))]);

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
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Literal(r[i]))) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>A cell as text: numbers as integers, a list (ours a row, DuckDB's a list) as its elements.</summary>
    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i]))) + "]",
        string s => s,
        IList l => "[" + string.Join(", ", l.Cast<object?>().Select(Cell)) + "]",
        IDictionary d => "[" + string.Join(", ", d.Values.Cast<object?>().Select(Cell)) + "]", // DuckDB's STRUCT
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
            var key = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.IsDBNull(i) ? null : Read(reader, i))));
            rows[key] = rows.GetValueOrDefault(key) + 1;
        }

        return rows;
    }

    /// <summary>A cell; a list as a list of nullable elements (DuckDB.NET's List&lt;int&gt; refuses NULL elements).</summary>
    private static object? Read(System.Data.Common.DbDataReader reader, int i)
    {
        var type = reader.GetFieldType(i);
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>))
        {
            return reader.GetValue(i);
        }

        var element = type.GetGenericArguments()[0];
        var nullable = element.IsValueType && Nullable.GetUnderlyingType(element) is null ? typeof(Nullable<>).MakeGenericType(element) : element;
        var read = typeof(System.Data.Common.DbDataReader).GetMethod(nameof(System.Data.Common.DbDataReader.GetFieldValue))!
            .MakeGenericMethod(typeof(List<>).MakeGenericType(nullable));
        return read.Invoke(reader, [i]);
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
