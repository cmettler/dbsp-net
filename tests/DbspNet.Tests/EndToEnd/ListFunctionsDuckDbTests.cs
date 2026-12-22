// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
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
/// The list aggregates and the structural list functions against DuckDB 2.0.1 (docs/design-list-functions.md), under
/// <see cref="SqlDialect.DuckDb"/>: after every step of random multiset inserts and deletes on two tables, the
/// accumulated output of every compile path equals DuckDB's rows for the tables as they stand, and every column's type
/// is DuckDB's (<c>DESCRIBE</c>). The lists are NULL, empty, or short with NULL elements and duplicates now and then: of
/// INTEGERs and BIGINTs at their types' ends, of DOUBLEs whose sums are exact, of text, BOOLEANs, lists and structs.
/// The queries put the functions where the optimizer and the compilers move, renumber, compare and share expressions:
/// WHERE, GROUP BY keys and aggregates over groups' lists, join keys and conditions, lambdas, UNNEST, windows,
/// correlated subqueries and a recursive loop. Where DbspNet gives another answer on purpose, DuckDB's side spells the
/// query so that both mean the same (a type DbspNet does not have cast to the one it gives), and the variance and
/// entropy, whose last digits differ by design, are compared to twelve digits.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class ListFunctionsDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
    }

    private const string TableT =
        "CREATE TABLE t (g INT NOT NULL, l INT[], h BIGINT[], d DOUBLE[], s VARCHAR[], b BOOLEAN[], n INT[][], st STRUCT(a INT, b VARCHAR)[], x INT)";

    private const string TableU = "CREATE TABLE u (g INT NOT NULL, m INT[], y INT)";

    private static readonly object?[] Ints = [null, 0, 1, 2, 3, -1, int.MaxValue, int.MinValue];

    private static readonly object?[] Bigints = [null, 0L, 1L, -1L, 2L, long.MaxValue, long.MinValue, 1L << 62];

    private static readonly object?[] Doubles = [null, 0.0, 0.5, -1.5, 2.0, 3.25, -0.5, 1.0];

    /// <summary>Our query; DuckDB's spelling of it where it differs, its columns' types DESCRIBEd unless they are to be
    /// our spelling's (DuckDB.NET reads a TUPLE's fields, which have no names, as one); and whether DOUBLEs are compared
    /// to twelve digits (where the last ones differ by design, or DuckDB.NET's build fuses the multiply-adds of DuckDB's
    /// online moments, which the reference DuckDB 2.0.1 does not: <c>Sql/ListFunctionTests</c> checks their digits).</summary>
    public static TheoryData<string, string, string?, bool, bool> Queries => new()
    {
        { "sums-and-counts", "SELECT g, list_sum(l), list_sum(h), list_avg(l), list_count(s), list_sum(d), list_avg(d), list_sum(b), list_aggregate(h, 'mean') FROM t", null, false, false },
        { "order-statistics",
            "SELECT g, list_min(l), list_max(s), list_max(n), list_median(l), list_median(h), list_median(d), list_median(s), list_median(n), list_median(b), " +
            "list_mode(l), list_mode(s), list_mode(st), list_mad(l), list_mad(d) FROM t", null, false, false },
        { "first-last-bits",
            "SELECT g, list_first(l), list_last(s), list_any_value(n), list_aggregate(l, 'arbitrary'), list_bool_and(b), list_bool_or(b), " +
            "list_bit_and(l), list_bit_or(h), list_bit_xor(l), list_count(n) FROM t", null, false, false },
        { "text",
            "SELECT g, list_string_agg(s), list_aggregate(l, 'string_agg', '-'), list_aggregate(d, 'group_concat', ' '), list_string_agg(b), " +
            "array_to_string(s, NULL), list_aggregate(h, 'listagg', '') FROM t", null, false, false },
        { "online-moments",
            "SELECT g, list_kurtosis(l), list_kurtosis_pop(d), list_skewness(l), list_skewness(d), list_sem(l), list_sem(d), list_product(l), list_product(d) FROM t",
            null, true, false },
        { "variance-and-entropy",
            "SELECT g, list_var_samp(l), list_var_pop(d), list_stddev_samp(d), list_stddev_pop(l), list_aggregate(h, 'variance'), list_entropy(l), list_entropy(s), " +
            "list_approx_count_distinct(l), list_approx_count_distinct(s) FROM t", null, true, false },
        // DECIMALs past 2^53 read as DOUBLEs, rounded once; the medians in DuckDB's storage widths.
        { "decimal-lists",
            "SELECT g, list_product(list_transform(l, lambda e: CAST(CAST(e AS DECIMAL(38,0)) * 1234567.0007 AS DECIMAL(38,10)))), " +
            "list_median(list_transform(l, lambda e: CAST(CAST(e AS DECIMAL(38,0)) * 1234567.0007 AS DECIMAL(38,10)))), list_mad(list_transform(l, lambda e: CAST(CAST(e AS DECIMAL(38,0)) * 13.0007 AS DECIMAL(18,4)))), " +
            "list_median(list_transform(l, lambda e: CAST(CAST(e AS DECIMAL(38,0)) * 13.0007 AS DECIMAL(18,4)))) FROM t", null, false, false },
        { "decimal-moments",
            "SELECT g, list_sem(list_transform(l, lambda e: CAST(CAST(e AS DECIMAL(38,0)) * 1234567.0007 AS DECIMAL(38,10)))), list_skewness(list_transform(l, lambda e: CAST(CAST(e AS DECIMAL(38,0)) * 13.0007 AS DECIMAL(18,4)))), " +
            "list_kurtosis_pop(list_transform(h, lambda e: CAST(e AS DECIMAL(38,2)) / 7)) FROM t", null, true, false },

        // DuckDB's text of a REAL, a TIME and an INTERVAL (an hour count under a day, which DbspNet cannot tell from days).
        { "text-of-reals-times-intervals",
            "SELECT g, list_string_agg(list_transform(l, lambda e: CAST(e AS REAL) / CAST(7 AS REAL))), " +
            "array_to_string(list_transform(l, lambda e: TIME '10:00:00' + INTERVAL '1' SECOND * (e % 1000)), '|'), " +
            "list_string_agg(list_transform(l, lambda e: INTERVAL '1' DAY * (e % 1000))), list_string_agg(list_transform(l, lambda e: INTERVAL '1' MINUTE * (e % 100))), " +
            "list_string_agg(list_transform(l, lambda e: INTERVAL '1' MONTH * (e % 100))) FROM t", null, false, false },
        { "zip", "SELECT g, list_zip(l, s), list_zip(l, h, true), list_zip(s, l, x > 1), list_zip(l, s)[1][2], list_zip(n, l)[1][1] FROM t",
            "SELECT g, CAST(list_zip(l, s) AS STRUCT(a INT, b VARCHAR)[]), CAST(list_zip(l, h, true) AS STRUCT(a INT, b BIGINT)[]), " +
            "CAST(list_zip(s, l, x > 1) AS STRUCT(a VARCHAR, b INT)[]), list_zip(l, s)[1][2], list_zip(n, l)[1][1] FROM t", false, true },
        { "select-and-where",
            "SELECT g, list_select(l, [1, 3, 0, -1]), list_select(s, [coalesce(x, 1), 2]), list_select(n, [2]), " +
            "list_where(l, list_transform(l, lambda e: coalesce(e > 1, false))), list_where(s, [true, false, true, true, true]) FROM t", null, false, false },
        { "grade-and-resize",
            "SELECT g, list_grade_up(l), list_grade_up(s, 'DESC'), list_grade_up(n, 'ASC', 'NULLS FIRST'), list_grade_up(st), " +
            "list_resize(l, 3), list_resize(s, coalesce(x, 0), 'z'), list_resize(st, 1), list_resize(n, x, []) FROM t", null, false, false },
        { "sets",
            "SELECT g, list_intersect(l, [1, 2, 3, 2]), list_intersect(s, ['a', 'c']), list_intersect(n, n), list_unique(l), list_unique(n), " +
            "list_has_all(l, [1, 2]), list_has_all(s, s), array_has(l, x), list_has_all([0, 1, 2, 3], l) FROM t",
            "SELECT g, list_intersect(l, [1, 2, 3, 2]), list_intersect(s, ['a', 'c']), list_intersect(n, n), list_unique(l)::BIGINT, list_unique(n)::BIGINT, " +
            "list_has_all(l, [1, 2]), list_has_all(s, s), array_has(l, x), list_has_all([0, 1, 2, 3], l) FROM t", false, false },
        { "pops-repeats-series",
            "SELECT g, array_pop_back(l), array_pop_front(s), repeat(l, x), repeat(array_to_string(s, ''), x), generate_series(coalesce(x, 0)), " +
            "range(g, coalesce(x, 5)), generate_series(x, 0, -1), range(x, 4, 2), array_value(g, x) FROM t",
            "SELECT g, array_pop_back(l), array_pop_front(s), repeat(l, x), repeat(array_to_string(s, ''), x), generate_series(coalesce(x, 0)), " +
            "range(g, coalesce(x, 5)), generate_series(x, 0, -1), range(x, 4, 2), array_value(g, x)::INTEGER[] FROM t", false, false },
        { "where", "SELECT g, x FROM t WHERE list_has_all(generate_series(0, 3), l) AND list_count(l) > 1 OR list_median(d) > 1", null, false, false },
        { "group-by-a-list-aggregate", "SELECT list_sum(l), list_mode(s), COUNT(*), SUM(x) FROM t GROUP BY list_sum(l), list_mode(s)", null, false, false },
        { "aggregates-over-a-groups-list",
            "SELECT g, list_sum(list(x)), list_string_agg(list(x ORDER BY x NULLS LAST)), list_median(list(x)), list_grade_up(list(x ORDER BY x NULLS LAST)) FROM t GROUP BY g",
            null, false, false },
        { "join-condition", "SELECT t.g AS tg, u.g AS ug, u.y FROM t JOIN u ON t.g = u.g AND list_has_all(u.m, t.l)", null, false, false },
        { "join-key", "SELECT t.g AS tg, u.y FROM t JOIN u ON list_sort(list_distinct(t.l)) = list_sort(list_intersect(u.m, u.m))", null, false, false },
        { "in-lambdas",
            "SELECT g, list_transform(n, lambda e: list_sum(e)), list_filter(n, lambda e: list_count(e) > 1), [list_resize(e, 2, x) FOR e IN n], " +
            "list_transform(l, lambda e: generate_series(1, e % 4)) FROM t", null, false, false },
        { "unnest", "SELECT g, unnest(generate_series(1, list_count(l))) FROM t", null, false, false },
        { "window", "SELECT g, x, SUM(list_count(l)) OVER (PARTITION BY g), MAX(list_median(l)) OVER (PARTITION BY g) FROM t", null, false, false },
        { "correlated", "SELECT g, x, (SELECT list_sum(list(u.y)) FROM u WHERE list_has_all(u.m, t.l)) FROM t", null, false, false },
        // A NULL among list_select's indexes or list_where's mask is DuckDB's error, and every path's.
        { "selector-errors", "SELECT g, list_select(l, [x, 1]), list_where(s, list_transform(s, lambda e: e > 'b')) FROM t", null, false, false },
        { "recursion",
            "WITH RECURSIVE r AS (SELECT g, l AS v, 0 AS d FROM t UNION SELECT g, list_resize(v, list_count(v) + 1, d), d + 1 FROM r WHERE d < 2) SELECT g, v, d FROM r",
            null, false, false },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql, string? duckDbSql, bool approximate, bool describeOurs)
    {
        var plan = SqlProgram.Resolve([TableT, TableU, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var types = plan.Schema.Columns.Select(c => DuckDbName(c.Type).Replace(" ", "", StringComparison.Ordinal)).ToList();

        // A list: NULL (length -1), or 0 to 4 elements from a small domain, an element NULL now and then.
        var genList = Gen.Select(Gen.Int[-1, 4], Gen.Int[0, 7].Array[4]);
        var genNested = Gen.Select(Gen.Int[-1, 3], genList.Array[3]);
        var genRowT = Gen.Select(Gen.Int[0, 2], Gen.Select(genList, genList, genList, genList), Gen.Select(genList, genNested, genList), Gen.Int[-1, 3]);
        var genRowU = Gen.Select(Gen.Int[0, 2], genList, Gen.Int[-1, 3]);
        var genOp = Gen.Select(Gen.Bool, genRowT, genRowU, Gen.Int[0, 9], Gen.Int[0, 999]);
        genOp.Array[0, 6].Array[1, 6].Sample(steps =>
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            Execute(duck, TableT);
            Execute(duck, TableU);
            Assert.Equal(DescribeTypes(duck, describeOurs ? sql : duckDbSql ?? sql), types);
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
                foreach (var (onT, (g, (l, h, d, texts), (bools, n, st), x), (ug, m, y), kind, pick) in steps[s])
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
                                ? [g, List(l, v => Ints[v]), List(h, v => Bigints[v]), List(d, v => Doubles[v]), List(texts, Text), List(bools, Bool),
                                    Nested(n), List(st, Struct), x < 0 ? null : x]
                                : [ug, List(m, v => Ints[v % 5]), y < 0 ? null : y];
                        weight = 1;
                    }
                    else
                    {
                        var e = bag.Values.ElementAt(pick % bag.Count);
                        row = e.Row;
                        weight = kind == 9 ? -e.Count : -1;
                    }

                    var key = string.Join("|", row.Select(v => Cell(v, false)));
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
                    delta[key] = (row, (delta.TryGetValue(key, out var dw) ? dw.Weight : 0) + weight);
                }

                history.Add($"step {s}: " + string.Join(", ", deltas.SelectMany(t => t.Value.Where(x => x.Value.Weight != 0).Select(x => $"{t.Key} {x.Key} {x.Value.Weight:+#;-#}"))));
                foreach (var (table, bag) in bags)
                {
                    Execute(duck, $"DELETE FROM {table}");
                    foreach (var (row, c) in bag.Values)
                    {
                        for (var k = 0; k < c; k++)
                        {
                            Execute(duck, $"INSERT INTO {table} VALUES (" + string.Join(", ", row.Select((v, i) => Literal(v, Columns[table][i]))) + ")");
                        }
                    }
                }

                Dictionary<string, long>? expected;
                try
                {
                    expected = Query(duck, duckDbSql ?? sql, approximate);
                }
                catch (DuckDBException e) when (e.Message.Contains(NullSelector, StringComparison.Ordinal))
                {
                    expected = null;
                }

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

                    try
                    {
                        q.Step();
                    }
                    catch (Exception e) when (expected is null && Unwrap(e) is ArgumentException { Message: NullSelector })
                    {
                        continue;
                    }

                    Assert.True(expected is not null, $"{name}, {path} path, step {s}: DuckDB raised its error, the path gave rows\n  " + string.Join("\n  ", history));
                    accumulated[path] += q.Current;
                    var actual = Normalize(accumulated[path], approximate, plan.Schema);

                    // Where DuckDB's long double is wider than a double, its AVG over a 128-bit state may differ in
                    // the last bit (PlatformAverages).
                    var why = string.Empty;
                    Assert.True(
                        Same(actual, expected!)
                        || PlatformAverages.Accepts(expected!, actual, plan.Schema.Columns.Count, duckDbSql ?? sql, states => Query(duck, states, approximate), out why),
                        $"{name}, {path} path, step {s}: expected {Show(expected!)}, got {Show(actual)}{why}\n  " + string.Join("\n  ", history));
                }

                if (expected is null)
                {
                    // Every path raised as DuckDB did; a failed step leaves a circuit poisoned, so the history ends.
                    return;
                }
            }
        }, iter: OracleDepth.Iterations(25));
    }

    /// <summary>DuckDB's error for a NULL among list_select's indexes or list_where's mask.</summary>
    private const string NullSelector = "NULLs are not allowed as list elements in the second input parameter.";

    private static Exception Unwrap(Exception e) => e is AggregateException { InnerExceptions: [var inner] } ? Unwrap(inner) : e;


    private static string? Text(int v) => v is 0 or 7 ? null : ((char)('a' + ((v - 1) % 4))).ToString();

    private static object? Bool(int v) => v is 0 ? null : v % 2 == 1;

    /// <summary>A struct {a, b} from one number: a NULL struct, or its fields from the number (a NULL field now and then).</summary>
    private static StructuralRow? Struct(int v) => v == 0 ? null : new StructuralRow([v == 3 ? null : v % 3, Utf8String.Of(((char)('a' + (v % 2))).ToString())]);

    private static StructuralRow? List((int Length, int[] Items) spec, Func<int, object?> element) =>
        spec.Length < 0 ? null : new StructuralRow([.. spec.Items.Take(spec.Length).Select(element)]);

    private static StructuralRow? Nested((int Length, (int Length, int[] Items)[] Items) spec) =>
        spec.Length < 0 ? null : new StructuralRow([.. spec.Items.Take(spec.Length).Select(inner => (object?)List(inner, v => Ints[v % 5]))]);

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
        SqlStructType { IsTuple: true } s => "TUPLE(" + string.Join(", ", s.Fields.Select(f => DuckDbName(f.Type))) + ")",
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
            Int, new SqlListType(Int, true), new SqlListType(new SqlBigintType(true), true), new SqlListType(new SqlDoubleType(true), true),
            new SqlListType(Varchar, true), new SqlListType(new SqlBooleanType(true), true), new SqlListType(new SqlListType(Int, true), true),
            new SqlListType(new SqlStructType([new SqlStructField("a", Int), new SqlStructField("b", Varchar)], true), true), Int,
        ],
        ["u"] = [Int, new SqlListType(Int, true), Int],
    };

    private static string Literal(object? v, SqlType type) => (v, type) switch
    {
        (null, _) => "NULL",
        (Utf8String s, _) => "'" + s + "'",
        (bool b, _) => b ? "true" : "false",
        (double d, _) => d.ToString("R", CultureInfo.InvariantCulture),
        (StructuralRow r, SqlStructType st) => "{" + string.Join(", ", st.Fields.Select((f, i) => $"'{f.Name}': {Literal(r[i], f.Type)}")) + "}",
        (StructuralRow r, SqlListType l) => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Literal(r[i], l.Element))) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>A cell as text: integers by their digits, whatever their width; a DOUBLE by its shortest digits, or to
    /// twelve digits where the query is <paramref name="approximate"/>; a list, struct or tuple (ours a row, DuckDB's a
    /// list or dictionary) by its elements.</summary>
    private static string Cell(object? v, bool approximate, SqlType? type = null) => v switch
    {
        null => "NULL",
        Clast.DatabaseDecimal.Values.Decimal128 m when type is SqlDecimalType d => DecimalText(m.Mantissa, d.Scale),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        sbyte or byte or short or int or long or ulong => Convert.ToString(v, CultureInfo.InvariantCulture)!,
        System.Numerics.BigInteger h => h.ToString(CultureInfo.InvariantCulture),
        Int128 h => h.ToString(CultureInfo.InvariantCulture),
        double d => approximate ? d.ToString("G12", CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i], approximate))) + "]",
        string s => s,
        IDictionary d => "[" + string.Join(", ", d.Values.Cast<object?>().Select(x => Cell(x, approximate))) + "]",
        ITuple t => "[" + string.Join(", ", Enumerable.Range(0, t.Length).Select(i => Cell(t[i], approximate))) + "]",
        IList l => "[" + string.Join(", ", l.Cast<object?>().Select(x => Cell(x, approximate))) + "]",
        _ => v.ToString()!,
    };

    /// <summary>A DECIMAL's digits at its scale, as DuckDB.NET's decimal writes them.</summary>
    private static string DecimalText(Int128 mantissa, int scale)
    {
        var digits = Int128.Abs(mantissa).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        return (mantissa < 0 ? "-" : "") + (scale == 0 ? digits : digits[..^scale] + "." + digits[^scale..]);
    }

    private static Dictionary<string, long> Normalize(ZSet<StructuralRow, Z64> rows, bool approximate, Schema schema)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (row, weight) in rows)
        {
            var key = string.Join("|", Enumerable.Range(0, row.Count).Select(i => Cell(row[i], approximate, schema[i].Type)));
            result[key] = result.GetValueOrDefault(key) + weight.Value;
        }

        foreach (var key in result.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList())
        {
            result.Remove(key);
        }

        return result;
    }

    private static Dictionary<string, long> Query(DuckDBConnection duck, string sql, bool approximate)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var key = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.IsDBNull(i) ? null : Read(reader, i), approximate)));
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
