// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections;
using System.Globalization;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Lambdas against DuckDB 2.0.1 (docs/design-lambdas.md), under <see cref="SqlDialect.DuckDb"/>: after every step of
/// random multiset inserts and deletes on two tables, the accumulated output of every compile path equals DuckDB's rows
/// for the tables as they stand, and every column's type is DuckDB's (<c>DESCRIBE</c>). The lists are NULL, empty, or
/// short with NULL elements now and then: of integers, of text, of lists, and of structs. The queries put lambdas
/// where the optimizer and the compilers move, renumber, compare and share expressions: filters pushed below
/// projections and into joins, projections pruned, GROUP BY keys, join keys and conditions, aggregate and window
/// arguments, aggregates and window functions in a lambda's body, correlated subqueries, a recursive loop, and an
/// ORDER BY with a LIMIT. Where DuckDB's answer depends on the order it reads rows, its side spells out DbspNet's rule.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class LambdasDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
    }

    private const string TableT = "CREATE TABLE t (g INT NOT NULL, l INT[], s VARCHAR[], n INT[][], st STRUCT(a INT, b VARCHAR)[], x INT)";

    private const string TableU = "CREATE TABLE u (g INT NOT NULL, m INT[], y INT)";

    /// <summary>Our query, and DuckDB's spelling of it where it differs.</summary>
    public static TheoryData<string, string, string?> Queries => new()
    {
        { "transform-filter-reduce",
            "SELECT g, list_transform(l, lambda e: e * 2 + x), list_filter(l, lambda e: e > x), list_reduce(l, lambda a, b: a + b, 0), " +
            "list_reduce(s, lambda a, b: a || b, ''), CASE WHEN len(l) > 0 THEN list_reduce(l, lambda a, b: a * 2 + b) END FROM t", null },
        { "index-and-comprehension",
            "SELECT g, list_transform(s, lambda e, i: e || CAST(i AS VARCHAR)), [e * i FOR e, i IN l IF e > i], list_filter(l, lambda e, i: i % 2 = 1), " +
            "list_reduce(l, lambda a, b, i: a + b * i, x), [e FOR e IN s] FROM t", null },
        { "nested-closures",
            "SELECT g, list_transform(n, lambda e: list_transform(e, lambda f: f + len(e) + x)), list_transform(n, lambda e: list_filter(e, lambda f: f > x)), " +
            "list_transform(l, lambda e: [f * e FOR f IN l IF f <> e]), list_transform(n, lambda e: list_reduce(e, lambda a, b: a + b + x, g)) FROM t", null },
        { "structs-in-lists",
            "SELECT g, list_transform(st, lambda r: r.a), list_filter(st, lambda r: r.b IS NOT NULL AND r.a > x), " +
            "list_transform(st, lambda r: {'a': r.a + x, 'b': upper(r.b)}), list_reduce(st, lambda p, q: {'a': p.a + q.a, 'b': p.b || q.b}, {'a': g, 'b': ''}) FROM t", null },
        { "names-that-hide",
            "SELECT g, list_transform(l, lambda x: x + 1), list_transform(l, lambda g: list_transform(l, lambda g: g * 10)), " +
            "list_transform(l, lambda e: list_transform(n, lambda f: len(f) + e + g)) FROM t", null },
        { "invoke", "SELECT g, invoke(lambda a, b: a + b, x, g), invoke(lambda v: list_filter(v, lambda e: e = x), l) FROM t", null },
        { "filter-pushed-below-a-projection", "SELECT g, w FROM (SELECT g, l, x + 1 AS w FROM t) AS q WHERE list_contains(list_transform(l, lambda e: e + w), 3)", null },
        { "projection-pruned", "SELECT g, r FROM (SELECT g, s, list_transform(l, lambda e: e * x) AS r, n FROM t) AS q WHERE len(r) > 1", null },
        { "group-by-a-lambda", "SELECT list_filter(l, lambda e: e > x), COUNT(*), SUM(g) FROM t GROUP BY list_filter(l, lambda e: e > x)", null },
        { "a-lambda-over-keys",
            "SELECT g, x, list_transform(list(l[1] ORDER BY l[1] NULLS LAST), lambda e: e + x + g) FROM t GROUP BY g, x", null },
        { "aggregates-in-a-lambda", "SELECT g, list_transform([1, 2], lambda e: e * COUNT(*) + SUM(x)), list_filter(list(x ORDER BY x NULLS LAST), lambda e: e > MIN(x)) FROM t GROUP BY g", null },
        { "logicanet-concatenation",
            "SELECT g, list_reduce(list(s[1]), lambda a, b: a || b), list_reduce(list(l), lambda a, b: a || b) FROM t GROUP BY g",
            "SELECT g, list_reduce(list(s[1] ORDER BY s[1] NULLS LAST), lambda a, b: a || b), list_reduce(list(l ORDER BY l NULLS LAST), lambda a, b: a || b) FROM t GROUP BY g" },
        { "having-a-lambda", "SELECT g, COUNT(*) FROM t GROUP BY g HAVING len(list_filter(list(x), lambda e: e > g)) > 0", null },
        { "a-condition-beyond-the-join-keys",
            "SELECT t.g AS tg, u.g AS ug, u.y FROM t JOIN u ON t.g = u.g AND list_has_any(list_transform(t.l, lambda e: e + u.y), u.m)", null },
        { "a-join-key-of-a-lambda", "SELECT t.g AS tg, u.y FROM t JOIN u ON list_filter(t.l, lambda e: e IS NOT NULL) = u.m", null },
        { "side-filters-into-a-join",
            "SELECT t.g AS tg, u.g AS ug FROM t, u WHERE t.g = u.g AND len(list_filter(u.m, lambda e: e > u.y)) > 0 AND list_contains(list_transform(t.l, lambda e: e + t.x), 2)", null },
        { "windows", "SELECT g, x, SUM(list_reduce(l, lambda a, b: a + b, 0)) OVER (PARTITION BY g), list_transform(l, lambda e: e + SUM(x) OVER (PARTITION BY g)) FROM t", null },
        { "correlated-scalar", "SELECT g, x, (SELECT COUNT(*) FROM u WHERE list_contains(list_transform(u.m, lambda e: e + t.x), 2)) FROM t", null },
        { "correlated-exists", "SELECT g, x FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.g = t.g AND len(list_filter(u.m, lambda e: e > t.x)) > 0)", null },
        { "correlated-in", "SELECT g, x FROM t WHERE g IN (SELECT u.g FROM u WHERE list_reduce(u.m, lambda a, b: a + b, 0) > t.x)", null },

        // In a correlated subquery's lambda, t.x is the STRUCT parameter t's field, not the enclosing query's column.
        { "a-parameter-field-before-an-enclosing-column",
            "SELECT g, x, (SELECT list_transform(list({'x': u.y} ORDER BY u.y NULLS LAST), lambda t: t.x) FROM u WHERE u.g = t.g) FROM t", null },
        { "guards",
            "SELECT g, x FROM t WHERE len(l) > 0 AND list_reduce(l, lambda a, b: a + b) > 2 OR len(s) = 0 OR list_reduce(s, lambda a, b: a || b) > 'b'", null },
        { "a-guard-below-a-filter",
            "SELECT g, r FROM (SELECT g, list_reduce(l, lambda a, b: a + b) AS r FROM t WHERE len(l) > 0) AS q WHERE r > 2", null },
        { "recursion",
            "WITH RECURSIVE r AS (SELECT g, l AS v, 0 AS d FROM t UNION SELECT g, list_transform(v, lambda e: e + d + g), d + 1 FROM r WHERE d < 2) SELECT g, v, d FROM r", null },
        { "order-by-limit", "SELECT g, l FROM t ORDER BY list_reduce(l, lambda a, b: a + b, 0) DESC NULLS LAST, g, l NULLS LAST LIMIT 3", null },
        { "distinct", "SELECT DISTINCT list_transform(l, lambda e: e % 2) FROM t", null },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql, string? duckDbSql)
    {
        var plan = SqlProgram.Resolve([TableT, TableU, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var types = plan.Schema.Columns.Select(c => DuckDbName(c.Type).Replace(" ", "", StringComparison.Ordinal)).ToList();

        // A list: NULL (length -1), or 0 to 3 elements from a small domain, an element NULL now and then.
        var genList = Gen.Select(Gen.Int[-1, 3], Gen.Int[-1, 3].Array[3]);
        var genNested = Gen.Select(Gen.Int[-1, 2], genList.Array[2]);
        var genRowT = Gen.Select(Gen.Int[0, 2], genList, genList, genNested, genList, Gen.Int[-1, 3]);
        var genRowU = Gen.Select(Gen.Int[0, 2], genList, Gen.Int[-1, 3]);
        var genOp = Gen.Select(Gen.Bool, genRowT, genRowU, Gen.Int[0, 9], Gen.Int[0, 999]);
        genOp.Array[0, 6].Array[1, 6].Sample(steps =>
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            Execute(duck, TableT);
            Execute(duck, TableU);
            Assert.Equal(DescribeTypes(duck, duckDbSql ?? sql), types);
            var queries = Enum.GetValues<CompilePath>().ToDictionary(p => p, p => Compile(plan, p));
            var accumulated = queries.Keys.ToDictionary(p => p, _ => ZSet<StructuralRow, Z64>.Empty);
            var bags = new Dictionary<string, Dictionary<string, (object?[] Row, long Count)>>(StringComparer.Ordinal)
            {
                ["t"] = new(StringComparer.Ordinal),
                ["u"] = new(StringComparer.Ordinal),
            };
            var history = new List<string>();
            for (var s = 0; s < steps.Length; s++)
            {
                var deltas = bags.Keys.ToDictionary(k => k, _ => new Dictionary<string, (object?[] Row, long Weight)>(StringComparer.Ordinal), StringComparer.Ordinal);
                foreach (var (onT, (g, l, texts, n, st, x), (ug, m, y), kind, pick) in steps[s])
                {
                    var table = onT ? "t" : "u";
                    var bag = bags[table];
                    object?[] row;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        row = kind < 2 && bag.Count > 0
                            ? bag.Values.ElementAt(pick % bag.Count).Row
                            : onT
                                ? [g, List(l, v => v), List(texts, Text), Nested(n), List(st, Struct), x < 0 ? null : x]
                                : [ug, List(m, v => v), y < 0 ? null : y];
                        weight = 1;
                    }
                    else
                    {
                        var e = bag.Values.ElementAt(pick % bag.Count);
                        row = e.Row;
                        weight = kind == 9 ? -e.Count : -1;
                    }

                    var key = string.Join("|", row.Select(v => Cell(v)));
                    var count = (bag.TryGetValue(key, out var have) ? have.Count : 0) + weight;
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
                }

                history.Add($"step {s}: " + string.Join(", ", deltas.SelectMany(t => t.Value.Where(x => x.Value.Weight != 0).Select(x => $"{t.Key} {x.Key} {x.Value.Weight:+#;-#}"))));
                foreach (var (table, bag) in bags)
                {
                    Execute(duck, $"DELETE FROM {table}");
                    foreach (var (row, n) in bag.Values)
                    {
                        for (var k = 0; k < n; k++)
                        {
                            Execute(duck, $"INSERT INTO {table} VALUES (" + string.Join(", ", row.Select((v, c) => Literal(v, Columns[table][c]))) + ")");
                        }
                    }
                }

                var expected = Query(duck, duckDbSql ?? sql);
                foreach (var (path, q) in queries)
                {
                    foreach (var (table, delta) in deltas)
                    {
                        var changes = delta.Values.Where(x => x.Weight != 0).Select(x => (x.Row, x.Weight)).ToList();
                        if (changes.Count > 0 && q.Inputs.ContainsKey(table))
                        {
                            q.Table(table).Push(changes);
                        }
                    }

                    q.Step();
                    accumulated[path] += q.Current;
                    var actual = Normalize(accumulated[path]);
                    Assert.True(
                        Same(actual, expected),
                        $"{name}, {path} path, step {s}: expected {Show(expected)}, got {Show(actual)}\n  " + string.Join("\n  ", history));
                }
            }
        }, iter: OracleDepth.Iterations(25));
    }

    private static string? Text(int v) => v < 0 ? null : ((char)('a' + v)).ToString();

    /// <summary>A struct {a, b} from one number: a NULL struct, or its fields from the number (a NULL field now and then).</summary>
    private static StructuralRow? Struct(int v) => v < 0 ? null : new StructuralRow([v == 3 ? null : v, Utf8String.Of(Text(v % 3)!)]);

    private static StructuralRow? List((int Length, int[] Items) spec, Func<int, object?> element) =>
        spec.Length < 0 ? null : new StructuralRow([.. spec.Items.Take(spec.Length).Select(v => v < 0 ? null : element(v))]);

    private static StructuralRow? Nested((int Length, (int Length, int[] Items)[] Items) spec) =>
        spec.Length < 0 ? null : new StructuralRow([.. spec.Items.Take(spec.Length).Select(inner => (object?)List(inner, v => v))]);

    private static StructuralRow? List((int Length, int[] Items) spec, Func<int, string?> element) =>
        List(spec, v => element(v) is { } text ? Utf8String.Of(text) : null);

    private static StructuralRow? List((int Length, int[] Items) spec, Func<int, StructuralRow?> element) =>
        List(spec, v => (object?)element(v));

    private static CompiledQuery Compile(LogicalPlan plan, CompilePath path) => path switch
    {
        CompilePath.Typed => PlanToCircuit.Compile(plan),
        CompilePath.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
        CompilePath.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
        CompilePath.Optimized => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    /// <summary>The name DuckDB's <c>DESCRIBE</c> gives a type.</summary>
    private static string DuckDbName(SqlType type) => type switch
    {
        SqlDoubleType => "DOUBLE",
        SqlRealType => "FLOAT",
        SqlListType l => DuckDbName(l.Element) + "[]",
        SqlStructType s => "STRUCT(" + string.Join(", ", s.Fields.Select(f => $"{f.Name} {DuckDbName(f.Type)}")) + ")",
        _ => type.Name,
    };

    private static List<string> DescribeTypes(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = "DESCRIBE " + sql;
        using var reader = cmd.ExecuteReader();
        var types = new List<string>();
        while (reader.Read())
        {
            types.Add(reader.GetString(1).Replace(" ", "", StringComparison.Ordinal));
        }

        return types;
    }

    private static readonly SqlType Int = new SqlIntegerType(true);

    private static readonly SqlType Varchar = new SqlVarcharType(null, true);

    /// <summary>The columns' types of each table, for its literals.</summary>
    private static readonly Dictionary<string, SqlType[]> Columns = new(StringComparer.Ordinal)
    {
        ["t"] =
        [
            Int, new SqlListType(Int, true), new SqlListType(Varchar, true), new SqlListType(new SqlListType(Int, true), true),
            new SqlListType(new SqlStructType([new SqlStructField("a", Int), new SqlStructField("b", Varchar)], true), true), Int,
        ],
        ["u"] = [Int, new SqlListType(Int, true), Int],
    };

    private static string Literal(object? v, SqlType type) => (v, type) switch
    {
        (null, _) => "NULL",
        (Utf8String s, _) => "'" + s + "'",
        (StructuralRow r, SqlStructType st) => "{" + string.Join(", ", st.Fields.Select((f, i) => $"'{f.Name}': {Literal(r[i], f.Type)}")) + "}",
        (StructuralRow r, SqlListType l) => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Literal(r[i], l.Element))) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>A cell as text: integers by their digits, whatever their width; a list or struct (ours a row, DuckDB's
    /// a list or dictionary) by its elements.</summary>
    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        System.Numerics.BigInteger h => h.ToString(CultureInfo.InvariantCulture),
        Int128 h => h.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i]))) + "]",
        string s => s,
        IDictionary d => "[" + string.Join(", ", d.Values.Cast<object?>().Select(Cell)) + "]",
        IList l => "[" + string.Join(", ", l.Cast<object?>().Select(Cell)) + "]",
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

    /// <summary>A cell; a list as a list of nullable elements, at every depth (DuckDB.NET's List&lt;int&gt; refuses NULL
    /// elements).</summary>
    private static object? Read(System.Data.Common.DbDataReader reader, int i)
    {
        var type = reader.GetFieldType(i);
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>))
        {
            return reader.GetValue(i);
        }

        var read = typeof(System.Data.Common.DbDataReader).GetMethod(nameof(System.Data.Common.DbDataReader.GetFieldValue))!
            .MakeGenericMethod(Nullable(type));
        return read.Invoke(reader, [i]);

        static Type Nullable(Type t) =>
            t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>)
                ? typeof(List<>).MakeGenericType(Nullable(t.GetGenericArguments()[0]))
                : t.IsValueType && System.Nullable.GetUnderlyingType(t) is null ? typeof(Nullable<>).MakeGenericType(t) : t;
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
