// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections;
using System.Globalization;
using System.Numerics;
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
/// HUGEINT against DuckDB 2.0.1 (docs/design-hugeint.md), under <see cref="SqlDialect.DuckDb"/>: after every step of
/// random multiset inserts and deletes, the accumulated output of every compile path equals DuckDB's rows for the table
/// as it stands, and every column's type is DuckDB's (<c>DESCRIBE</c>). The values sit near the ends of each integer
/// type: INTEGER near ±2^31, BIGINT near ±2^63 (whose SUM is a HUGEINT), HUGEINT near ±2^127. A step whose result
/// DuckDB refuses (a SUM past the HUGEINT range) must be refused by every path too, which ends the history; the
/// sums that can pass the range sum values of one sign, so DuckDB's running sum raises exactly when the total is past
/// it, as DbspNet's exact sum does. Where DuckDB spells a query differently, its side gives the spelling.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class HugeintDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
    }

    private const string Ddl = "CREATE TABLE t (g INT NOT NULL, i INT, b BIGINT, h HUGEINT)";

    private static readonly int?[] Ints = [null, 0, 1, -1, 7, int.MaxValue, int.MinValue + 1, int.MaxValue - 1];

    private static readonly long?[] Bigints = [null, 0, 1, -1, long.MaxValue, long.MinValue, long.MaxValue - 1, 1L << 62, -(1L << 62)];

    private static readonly Int128?[] Hugeints =
    [
        null, 0, 1, -1, (Int128)long.MaxValue + 1, (Int128)long.MinValue - 1, ((Int128)1 << 125) + 3, ((Int128)1 << 126) - 1,
        Int128.MaxValue, Int128.MinValue, Int128.Parse("10000000000000000000000000000000000000", CultureInfo.InvariantCulture),
        -Int128.Parse("10000000000000000000000000000000000000", CultureInfo.InvariantCulture),
        Int128.Parse("12345678901234567890123", CultureInfo.InvariantCulture),

        // Ties and near-ties of a DOUBLE (2^64 + 2^11 (+1)) and a REAL (2^60 + 2^36 + 1).
        ((Int128)1 << 64) + 2048, ((Int128)1 << 64) + 2049, ((Int128)1 << 60) + ((Int128)1 << 36) + 1,
    ];

    /// <summary>Our query, and DuckDB's spelling of it where it differs.</summary>
    public static TheoryData<string, string, string?> Queries => new()
    {
        { "sums-of-each-width", "SELECT g, SUM(i), SUM(b), SUM(h) FILTER (WHERE h >= 0), SUM(h) FILTER (WHERE h < 0), COUNT(h) FROM t GROUP BY g", null },
        { "global-sums", "SELECT SUM(b), SUM(i), SUM(b) FILTER (WHERE b > 0), MIN(h), MAX(h) FROM t", null },
        { "averages-and-extremes", "SELECT g, AVG(i), AVG(b), AVG(h) FILTER (WHERE h >= 0), MIN(h), MAX(h), MIN(b), MAX(i), COUNT(DISTINCT h) FROM t GROUP BY g", null },
        { "arithmetic", "SELECT g, h, h % 1000000007, h // 1000, h / 1000, CAST(b AS HUGEINT) + 1, CAST(b AS HUGEINT) * 3, -CAST(b AS HUGEINT), i + h % 1000, (h % 1000) * 2.5, CAST(b AS HUGEINT) + i FROM t", null },
        { "comparisons-and-common-types", "SELECT g, h > b, h = CAST(b AS HUGEINT), greatest(h, b), least(h, i), coalesce(h, b, i), CASE WHEN h > 0 THEN h ELSE b END, h + CAST(0.5 AS DOUBLE), h IN (1, -1, 7), h IN (b, i) FROM t", null },
        { "casts-and-text", "SELECT g, CAST(h AS VARCHAR), CAST(h AS DOUBLE), CAST(h AS REAL), TRY_CAST(h AS BIGINT), TRY_CAST(h AS INT), CAST(CAST(h AS VARCHAR) AS HUGEINT), " +
            "TRY_CAST(CAST(h AS DOUBLE) AS HUGEINT), CAST(b AS HUGEINT), CAST(i AS HUGEINT), CAST(h AS BOOLEAN), CAST(TRY_CAST(h AS DECIMAL(38,0)) AS VARCHAR), " +
            "CAST(TRY_CAST(h AS DECIMAL(20,2)) AS VARCHAR), CAST(CAST(b AS VARCHAR) || '.5' AS HUGEINT) FROM t", null },
        { "group-by-a-hugeint", "SELECT h, COUNT(*), SUM(g), SUM(b) FILTER (WHERE b >= 0) FROM t GROUP BY h", null },
        { "distinct", "SELECT DISTINCT h FROM t", null },
        { "order-by-limit", "SELECT h, g FROM t ORDER BY h NULLS LAST, g LIMIT 3", null },
        { "join-on-a-hugeint", "SELECT a.g, c.g, a.h FROM t a JOIN t c ON a.h = c.h", null },
        { "join-of-a-bigint-and-a-hugeint", "SELECT a.g, c.g, a.b FROM t a JOIN t c ON a.b = c.h", null },
        { "window-sums", "SELECT g, b, SUM(b) OVER (PARTITION BY g), SUM(i) OVER (PARTITION BY g), MAX(h) OVER (PARTITION BY g) FROM t", null },
        { "lists-and-structs", "SELECT g, LIST(h ORDER BY h NULLS LAST), list_value(MAX(h), MIN(b)), MAX({'a': h, 'b': i}) FROM t GROUP BY g", null },
        // SIGN is DuckDB's TINYINT, which DbspNet holds as an INTEGER (2026-12-21).
        { "functions", "SELECT g, abs(h % 99999999999999999999999999999999999999), sign(h), printf('%d|%x|%5d|%lld|%llu|%Lx|%hd', h, h % 4096, i, h, h, h, h), nullif(h, 1), sqrt(abs(h % 1000)) FROM t",
            "SELECT g, abs(h % 99999999999999999999999999999999999999), CAST(sign(h) AS INTEGER), printf('%d|%x|%5d|%lld|%llu|%Lx|%hd', h, h % 4096, i, h, h, h, h), nullif(h, 1), sqrt(abs(h % 1000)) FROM t" },
        // A HUGEINT with a DECIMAL: a quotient a DOUBLE, a remainder a DOUBLE or (with a scale-0 decimal) a DECIMAL(38, 0).
        { "with-decimals", "SELECT g, h % 2.5, h / 2.5, h % CAST(7 AS DECIMAL(10,0)), h % CAST(7 AS DECIMAL(10,2)), (h % 1000) * CAST(2.5 AS DECIMAL(10,2)), " +
            "-(-9223372036854775808), -(+9223372036854775808) FROM t", null },
        // An ordered window keyed by a HUGEINT, running and bounded, and an interval scaled by one.
        { "ordered-by-a-hugeint", "SELECT g, h, SUM(i) OVER (PARTITION BY g ORDER BY h % 1000), COUNT(*) OVER (ORDER BY h % 1000 RANGE BETWEEN 5 PRECEDING AND CURRENT ROW), " +
            "CAST(INTERVAL '1' SECOND * (h % 1000) AS VARCHAR) = CAST(INTERVAL '1' SECOND * CAST(h % 1000 AS BIGINT) AS VARCHAR) FROM t", null },
        { "a-sum-as-a-key-and-a-bound", "SELECT g, s, SUM(g) OVER (ORDER BY s), list_slice([1, 2, 3, 4, 5], 1, s % 5) FROM (SELECT g, SUM(i) AS s FROM t GROUP BY g) AS q", null },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql, string? duckDbSql)
    {
        var plan = SqlProgram.Resolve([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var types = plan.Schema.Columns.Select(c => DuckDbName(c.Type).Replace(" ", "", StringComparison.Ordinal)).ToList();
        var genRow = Gen.Select(Gen.Int[0, 2], Gen.Int[0, Ints.Length - 1], Gen.Int[0, Bigints.Length - 1], Gen.Int[0, Hugeints.Length - 1]);
        var genOp = Gen.Select(genRow, Gen.Int[0, 9], Gen.Int[0, 999]);
        genOp.Array[0, 6].Array[1, 8].Sample(steps =>
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            Execute(duck, Ddl);
            Assert.Equal(DescribeTypes(duck, duckDbSql ?? sql), types);
            var queries = Enum.GetValues<CompilePath>().ToDictionary(p => p, p => Compile(plan, p));
            var accumulated = queries.Keys.ToDictionary(p => p, _ => ZSet<StructuralRow, Z64>.Empty);
            var bag = new Dictionary<string, (object?[] Row, long Count)>(StringComparer.Ordinal);
            var history = new List<string>();
            for (var s = 0; s < steps.Length; s++)
            {
                var delta = new Dictionary<string, (object?[] Row, long Weight)>(StringComparer.Ordinal);
                foreach (var ((g, i, b, h), kind, pick) in steps[s])
                {
                    object?[] row;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        row = kind < 2 && bag.Count > 0 ? bag.Values.ElementAt(pick % bag.Count).Row : [g, Ints[i], Bigints[b], Hugeints[h]];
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

                    delta[key] = (row, (delta.TryGetValue(key, out var d) ? d.Weight : 0) + weight);
                }

                history.Add($"step {s}: " + string.Join(", ", delta.Where(x => x.Value.Weight != 0).Select(x => $"{x.Key} {x.Value.Weight:+#;-#}")));
                var changes = delta.Values.Where(x => x.Weight != 0).Select(x => (x.Row, x.Weight)).ToList();

                Execute(duck, "DELETE FROM t");
                foreach (var (row, n) in bag.Values)
                {
                    for (var k = 0; k < n; k++)
                    {
                        Execute(duck, "INSERT INTO t VALUES (" + string.Join(", ", row.Select(Literal)) + ")");
                    }
                }

                Dictionary<string, long>? expected;
                try
                {
                    expected = Query(duck, duckDbSql ?? sql);
                }
                catch (DuckDBException e) when (e.Message.Contains("Overflow", StringComparison.Ordinal))
                {
                    expected = null;
                }

                foreach (var (path, q) in queries)
                {
                    if (changes.Count > 0)
                    {
                        q.Table("t").Push(changes);
                    }

                    try
                    {
                        q.Step();
                    }
                    catch (OverflowException) when (expected is null)
                    {
                        continue;
                    }

                    Assert.True(expected is not null, $"{name}, {path} path, step {s}: DuckDB raised an overflow, the path gave rows\n  " + string.Join("\n  ", history));
                    accumulated[path] += q.Current;
                    var actual = Normalize(accumulated[path], plan.Schema);

                    // Where DuckDB's long double is wider than a double, its AVG over a 128-bit state may differ in
                    // the last bit (PlatformAverages).
                    var why = string.Empty;
                    Assert.True(
                        Same(actual, expected!) || PlatformAverages.Accepts(expected!, actual, plan.Schema.Columns.Count, duckDbSql ?? sql, states => Query(duck, states), out why),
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
        Int128 h => h.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>A cell as text: integers by their digits, whatever their width; a DECIMAL at its scale; a double by its
    /// shortest round-trip text; a list or struct (ours a row, DuckDB's a list or dictionary) by its elements.</summary>
    private static string Cell(object? v, SqlType? type = null) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        Int128 h => h.ToString(CultureInfo.InvariantCulture),
        BigInteger h => h.ToString(CultureInfo.InvariantCulture),
        Clast.DatabaseDecimal.Values.Decimal128 m when type is SqlDecimalType dt => DecimalText(m.Mantissa, dt.Scale),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i], Part(type, i)))) + "]",
        string s => s,
        IDictionary d => "[" + string.Join(", ", d.Values.Cast<object?>().Select(x => Cell(x))) + "]",
        IList l => "[" + string.Join(", ", l.Cast<object?>().Select(x => Cell(x))) + "]",
        _ => v.ToString()!,
    };

    private static SqlType? Part(SqlType? type, int i) => type switch
    {
        SqlListType l => l.Element,
        SqlStructType s => s.Fields[i].Type,
        _ => null,
    };

    private static string DecimalText(Int128 mantissa, int scale)
    {
        var digits = Int128.Abs(mantissa).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        return (mantissa < 0 ? "-" : "") + (scale == 0 ? digits : digits[..^scale] + "." + digits[^scale..]);
    }

    private static Dictionary<string, long> Normalize(ZSet<StructuralRow, Z64> rows, Schema schema)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (row, weight) in rows)
        {
            var key = string.Join("|", Enumerable.Range(0, row.Count).Select(i => Cell(row[i], schema[i].Type)));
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

    /// <summary>A cell; a list as a list of nullable elements (DuckDB.NET's List&lt;T&gt; refuses NULL elements).</summary>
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
