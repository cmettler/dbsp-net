// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections;
using System.Globalization;
using System.Numerics;
using Clast.DatabaseDecimal.Values;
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
/// DuckDB 2.0.1's division against DuckDB 2.0.1 (decided with the user on 2026-12-20; <see cref="SqlDialect"/>'s
/// remarks), under <see cref="SqlDialect.DuckDb"/>: after every step of random multiset inserts and deletes, the
/// accumulated output of every compile path equals DuckDB's rows for the table as it stands, and every column's type is
/// DuckDB's (<c>DESCRIBE</c>). The operands are of every numeric type (INTEGER, BIGINT, HUGEINT, DECIMALs of three
/// storage widths, REAL, DOUBLE), zeros, ±1 and the ends of the ranges among them; the queries put <c>/</c>, <c>//</c>
/// and <c>%</c> in projections, a filter, a join condition, aggregates (SUM, AVG, MIN, MAX), a GROUP BY key, windows,
/// lambdas and list functions, and a recursive loop. DOUBLEs and REALs are compared bit for bit, but for the sign of a
/// zero, which DbspNet's rows do not keep apart (#23). A step DuckDB refuses (a zero divisor of <c>//</c> or <c>%</c>,
/// <c>MIN // -1</c>) must be refused by every path with the same error, which ends the history: the queries that can
/// divide by zero have one such divisor, whose text in DuckDB's message must hold ours; the others guard their divisors
/// and can only overflow. Table <c>u</c> holds <c>t</c>'s columns but the HUGEINT and the REAL, so its queries run on
/// the typed path (which the queries over <c>t</c> fall back from).
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class DivisionDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
    }

    private const string Ddl =
        "CREATE TABLE t (g INT NOT NULL, i INT, j INT, b BIGINT, c BIGINT, h HUGEINT, d DECIMAL(9,2), e DECIMAL(18,4), w DECIMAL(38,10), r REAL, f DOUBLE)";

    /// <summary>The columns of <c>t</c> the typed compiler's rows hold (no HUGEINT, no REAL), so a query over <c>u</c>
    /// runs on the typed path.</summary>
    private const string TypedDdl =
        "CREATE TABLE u (g INT NOT NULL, i INT, j INT, b BIGINT, c BIGINT, d DECIMAL(9,2), e DECIMAL(18,4), w DECIMAL(38,10), f DOUBLE)";

    /// <summary>The positions in a row of <c>t</c> of <c>u</c>'s columns.</summary>
    private static readonly int[] TypedColumns = [0, 1, 2, 3, 4, 6, 7, 8, 10];

    private static readonly int?[] Ints = [null, 0, 1, -1, 2, -3, 7, int.MaxValue, int.MinValue, 1000003];

    private static readonly long?[] Bigints = [null, 0, 1, -1, 3, -2, long.MaxValue, long.MinValue, (1L << 53) + 1, -(1L << 62) + 7];

    private static readonly Int128?[] Hugeints =
        [null, 0, 1, -1, 5, Int128.MaxValue, Int128.MinValue, ((Int128)1 << 64) + 2049, -Int128.Parse("1000000000000000000000000000000", CultureInfo.InvariantCulture)];

    /// <summary>Mantissas of a DECIMAL(9,2), a DECIMAL(18,4) and a DECIMAL(38,10).</summary>
    private static readonly Int128?[] D = [null, 0, 1, -1, 250, -725, 999999999, -999999999, 100];

    private static readonly Int128?[] E = [null, 0, 1, -31416, 999999999999999999, 20000, -5000];

    private static readonly Int128?[] W =
    [
        null, 0, 1, 25000000000, -Int128.Parse("123456789012345678900123456789", CultureInfo.InvariantCulture),
        Int128.Parse("10000000000000000000000000000000000003", CultureInfo.InvariantCulture),
    ];

    private static readonly float?[] Reals = [null, 0f, 1.5f, -2.25f, 3.0e38f, 1e-30f, 7f];

    private static readonly double?[] Doubles = [null, 0.0, 0.1, -2.5, 1e300, 5e-324, -7.0, 3.0];

    /// <summary>The query, and whether DuckDB's error must name our text of the expression (a query with one divisor
    /// that can be zero).</summary>
    public static TheoryData<string, string, bool> Queries => new()
    {
        // A / never raises: a DOUBLE, or a REAL where a REAL meets no DOUBLE; by zero ±Infinity or NaN.
        { "quotients", "SELECT g, i / j, i / b, b / c, h / i, h / c, d / e, i / d, w / e, i / r, r / d, f / i, f / r, d / f, i / 3, b / 7, 1 / j, e / 3, w / h FROM t", false },

        // // and % with their divisors guarded: integers in their type (MIN // -1 raises), DECIMALs as DOUBLEs, DuckDB's
        // DECIMAL widths for a remainder (past 38 digits a DOUBLE), IEEE's remainder of REALs and DOUBLEs.
        { "integer-quotients", "SELECT g, i // NZ(j), b // NZ(c), h // NZ(b), i // 3, b // -2, h // 7, d // NZ(e), f // NZ(r), r // NZ(r), e // NZ(i), w // 3, i // NZ(b) FROM t", false },
        { "remainders", "SELECT g, i % NZ(j), b % NZ(c), h % NZ(i), d % NZ(e), i % NZ(d), e % NZ(w), b % NZ(d), h % NZ(d), h % CASE WHEN CAST(e AS DECIMAL(18,0)) <> 0 THEN CAST(e AS DECIMAL(18,0)) END, " +
            "d % 2.5, i % 0.5, f % r, r % i, f % j, f % e, i % -1, b % -1 FROM t", false },

        // One divisor that can be zero: DuckDB's error, with our text of the expression.
        { "an-integer-quotient", "SELECT g, i // j FROM t WHERE j <> -1", true },
        { "a-bigint-remainder", "SELECT g, b % c FROM t", true },
        { "a-hugeint-quotient", "SELECT g, h // b FROM t WHERE b <> -1", true },
        { "a-decimal-remainder", "SELECT g, d % e FROM t", true },
        { "a-decimal-quotient", "SELECT g, d // j FROM t", true },
        { "a-double-quotient", "SELECT g, f // r FROM t", true },
        { "a-wide-remainder", "SELECT g, h % d FROM t", true },

        // Decimal literals inside expressions, read as DuckDB types them (DbspNet's own type of a literal is a
        // DECIMAL(38, s)): remainders, a product and a sum keeping DuckDB's scale. The results are cast to wide types,
        // which leaves their values, and stay within the 28 digits DuckDB.NET reads; the products' operands are past 18
        // digits, where DuckDB does not cut a product to 18 digits.
        { "decimal-literals", "SELECT g, CAST((d + 0.5) % 0.0001 AS DECIMAL(38,4)), CAST(COALESCE(d, 0.25) % 0.001 AS DECIMAL(38,3)), " +
            "CAST(CASE WHEN g > 0 THEN e ELSE 0.5 END % 0.00001 AS DECIMAL(38,5)), CAST((0.5 - e) % 0.0003 AS DECIMAL(38,4)), " +
            "e % 0.000000000000000000000000000003, CAST(CAST(d AS DECIMAL(20,2)) * 3.141592653589793 AS DECIMAL(38,17)), CAST(CAST(e AS DECIMAL(19,4)) * 3.14159 AS DECIMAL(38,9)), " +
            "CAST(b * 0.1234567 AS DECIMAL(38,7)), CAST(i * 0.1234567 AS DECIMAL(38,7)), CAST(d + 0.0000001 AS DECIMAL(38,7)), " +
            "CAST(e - 0.12345678901 AS DECIMAL(38,11)), CAST(e + 0.000000005 AS DECIMAL(38,9)) FROM t", false },

        // DuckDB's common type of DECIMALs (2026-12-21): past 38 digits the scale cut, the values rounded half away from
        // zero; a decimal literal by its digits.
        { "common-decimal-types", "SELECT g, COALESCE(CAST(d AS DECIMAL(20,10)), CAST(e AS DECIMAL(30,1))), " +
            "CASE WHEN g > 0 THEN CAST(d AS DECIMAL(20,10)) ELSE CAST(e AS DECIMAL(30,1)) END, " +
            "GREATEST(CAST(d AS DECIMAL(20,10)), CAST(e AS DECIMAL(30,1))), COALESCE(CAST(e AS DECIMAL(38,0)), 0.5), " +
            "COALESCE(CAST(d AS DECIMAL(20,10)), CAST(e AS DECIMAL(30,1))) * 2, COALESCE(d, 0.125), NULLIF(d, 1.25) * 2.5 FROM t", false },
        { "a-union-of-decimals", "SELECT g, CAST(d AS DECIMAL(20,10)) FROM t UNION ALL SELECT g, CAST(e AS DECIMAL(30,1)) FROM t " +
            "UNION ALL SELECT g, 0.5 FROM t", false },

        // On the typed path.
        { "typed-quotients", "SELECT g, i / j, b / c, d / e, f / i, i / d, w / e, i / 3 FROM u", false },
        { "typed-integer-quotients-and-remainders", "SELECT g, i // NZ(j), b // NZ(c), d // NZ(e), f // NZ(i), i % NZ(j), b % NZ(c), d % NZ(e), " +
            "i % NZ(d), e % NZ(w), f % j, d % 2.5, d % NZ(w) FROM u", false },
        { "a-typed-integer-quotient", "SELECT g, i // j FROM u WHERE j <> -1", true },
        { "a-typed-decimal-remainder", "SELECT g, d % e FROM u", true },
        { "a-typed-double-quotient", "SELECT g, f // j FROM u", true },

        // Where expressions move.
        { "a-filter-and-a-join", "SELECT a.g, c.g, a.i FROM t a JOIN t c ON a.i / 2 = c.j / 2 WHERE a.b // 3 >= 0 OR a.i / 4 > 1", false },
        { "aggregates", "SELECT g, SUM(i / 4), AVG(i // NZ(j)), SUM(d % NZ(e)), MAX(h / NZ(c)), MIN(f // NZ(r)), COUNT(DISTINCT b % 3) FROM t GROUP BY g", false },
        { "a-group-by-key", "SELECT i / 4 AS q, i // 3 AS p, COUNT(*), SUM(g) FROM t GROUP BY 1, 2", false },
        { "windows", "SELECT g, i, SUM(i / 4) OVER (PARTITION BY g), MAX(f / NZ(i)) OVER (PARTITION BY g), COUNT(*) OVER (PARTITION BY i // 1000) FROM t", false },
        { "lambdas", "SELECT g, list_transform([i, j, 7], lambda x: x / 2), list_transform([i, 7], lambda x: x // 3), list_reduce([b, 3, 2], lambda a, x: a // x), " +
            "list_sum(list_transform([i, j], lambda x: x / 4)), [x % 3 FOR x IN [i, j]], list_transform([d, e], lambda x: x % 2) FROM t", false },
        { "a-recursive-loop", "WITH RECURSIVE r AS (SELECT g, CAST(abs(i % 1000) AS BIGINT) AS n, CAST(i AS DOUBLE) AS x FROM t WHERE i IS NOT NULL " +
            "UNION SELECT g, n // 2, x / 2 FROM r WHERE n > 0) SELECT g, n, x FROM r", false },
    };

    /// <summary><c>NZ(x)</c> of a column x: x, NULL where it is zero, in x's type.</summary>
    private static string Spelled(string sql) =>
        System.Text.RegularExpressions.Regex.Replace(sql, @"NZ\((\w+)\)", m => $"CASE WHEN {m.Groups[1].Value} <> 0 THEN {m.Groups[1].Value} END");

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string query, bool exactMessages)
    {
        var sql = Spelled(query);
        var plan = SqlProgram.Resolve([Ddl, TypedDdl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var types = plan.Schema.Columns.Select(c => DuckDbName(c.Type).Replace(" ", "", StringComparison.Ordinal)).ToList();
        Assert.True(!sql.Contains(" FROM u", StringComparison.Ordinal) || TypedPlanCompiler.TryCompile(plan, out _), $"{name}: not on the typed path");
        var genRow = Gen.Select(Gen.Int[0, 2], Gen.Int[0, int.MaxValue].Array[10]);
        var genOp = Gen.Select(genRow, Gen.Int[0, 9], Gen.Int[0, 999]);
        genOp.Array[0, 6].Array[1, 8].Sample(steps =>
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            Execute(duck, Ddl);
            Execute(duck, TypedDdl);
            Assert.Equal(DescribeTypes(duck, sql), types);
            var queries = Enum.GetValues<CompilePath>().ToDictionary(p => p, p => Compile(plan, p));
            var accumulated = queries.Keys.ToDictionary(p => p, _ => ZSet<StructuralRow, Z64>.Empty);
            var bag = new Dictionary<string, (object?[] Row, long Count)>(StringComparer.Ordinal);
            var history = new List<string>();
            for (var s = 0; s < steps.Length; s++)
            {
                var delta = new Dictionary<string, (object?[] Row, long Weight)>(StringComparer.Ordinal);
                foreach (var ((g, picks), kind, pick) in steps[s])
                {
                    object?[] row;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        row = kind < 2 && bag.Count > 0 ? bag.Values.ElementAt(pick % bag.Count).Row : NewRow(g, picks);
                        weight = 1;
                    }
                    else
                    {
                        var e = bag.Values.ElementAt(pick % bag.Count);
                        row = e.Row;
                        weight = kind == 9 ? -e.Count : -1;
                    }

                    var key = string.Join("|", row.Select((v, c) => Literal(v, c)));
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

                history.Add($"step {s}: " + string.Join(", ", delta.Where(x => x.Value.Weight != 0).Select(x => $"({x.Key}) {x.Value.Weight:+#;-#}")));
                var changes = delta.Values.Where(x => x.Weight != 0).Select(x => (x.Row, x.Weight)).ToList();

                Execute(duck, "DELETE FROM t");
                Execute(duck, "DELETE FROM u");
                var values = bag.Values.SelectMany(e => Enumerable.Repeat("(" + string.Join(", ", e.Row.Select((v, c) => Literal(v, c))) + ")", (int)e.Count)).ToList();
                var typedValues = bag.Values.SelectMany(e => Enumerable.Repeat("(" + string.Join(", ", TypedColumns.Select(c => Literal(e.Row[c], c))) + ")", (int)e.Count)).ToList();
                if (values.Count > 0)
                {
                    Execute(duck, "INSERT INTO t VALUES " + string.Join(", ", values));
                    Execute(duck, "INSERT INTO u VALUES " + string.Join(", ", typedValues));
                }

                Dictionary<string, long>? expected;
                string? duckError = null;
                try
                {
                    expected = Query(duck, sql);
                }
                catch (DuckDBException e) when (e.Message.Contains("Division by zero", StringComparison.Ordinal) || e.Message.Contains("Overflow in division", StringComparison.Ordinal))
                {
                    expected = null;
                    duckError = e.Message;
                }

                foreach (var (path, q) in queries)
                {
                    if (changes.Count > 0 && q.Inputs.ContainsKey("t"))
                    {
                        q.Table("t").Push(changes);
                    }

                    if (changes.Count > 0 && q.Inputs.ContainsKey("u"))
                    {
                        q.Table("u").Push([.. changes.Select(x => ((object?[])[.. TypedColumns.Select(c => x.Row[c])], x.Weight))]);
                    }

                    try
                    {
                        q.Step();
                    }
                    catch (ArithmeticException e) when (duckError is not null)
                    {
                        // The same error: a zero divisor or an overflow, and where the query has one divisor that can be
                        // zero, DuckDB's message holds ours (which leaves out DuckDB's advice).
                        var where = $"{name}, {path} path, step {s}: DuckDB raised {duckError}, the path {e.Message}\n  " + string.Join("\n  ", history);
                        Assert.True(e is DivideByZeroException == duckError.Contains("Division by zero", StringComparison.Ordinal), where);
                        Assert.True(!exactMessages || duckError.Contains(e.Message, StringComparison.Ordinal), where);
                        Assert.True(e is DivideByZeroException || e.Message.StartsWith("Overflow in division of ", StringComparison.Ordinal), where);
                        continue;
                    }

                    Assert.True(expected is not null, $"{name}, {path} path, step {s}: DuckDB raised {duckError}, the path gave rows\n  " + string.Join("\n  ", history));
                    accumulated[path] += q.Current;
                    var actual = Normalize(accumulated[path], plan.Schema);

                    // Where DuckDB's long double is wider than a double, its AVG over a 128-bit state may differ in
                    // the last bit (PlatformAverages).
                    var why = string.Empty;
                    Assert.True(
                        Same(actual, expected!) || PlatformAverages.Accepts(expected!, actual, plan.Schema.Columns.Count, sql, states => Query(duck, states), out why),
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

    private static object?[] NewRow(int g, int[] picks)
    {
        static T Pick<T>(T[] domain, int p) => domain[p % domain.Length];
        static Decimal128? Dec(Int128? m) => m is { } v ? new Decimal128(v) : null;
        return
        [
            g, Pick(Ints, picks[0]), Pick(Ints, picks[1]), Pick(Bigints, picks[2]), Pick(Bigints, picks[3]), Pick(Hugeints, picks[4]),
            Dec(Pick(D, picks[5])), Dec(Pick(E, picks[6])), Dec(Pick(W, picks[7])), Pick(Reals, picks[8]), Pick(Doubles, picks[9]),
        ];
    }

    /// <summary>The scale of each DECIMAL column of <see cref="Ddl"/>, by position.</summary>
    private static int ScaleOf(int column) => column switch
    {
        6 => 2,
        7 => 4,
        _ => 10,
    };

    /// <summary>A value as DuckDB reads it in an INSERT: a REAL and a DOUBLE from their round-trip text, so DuckDB
    /// holds the very value.</summary>
    private static string Literal(object? v, int column) => v switch
    {
        null => "NULL",
        Int128 h => h.ToString(CultureInfo.InvariantCulture),
        Decimal128 m => DecimalText(m.Mantissa, ScaleOf(column)),
        float f => $"CAST('{f.ToString("R", CultureInfo.InvariantCulture)}' AS REAL)",
        double d => $"CAST('{d.ToString("R", CultureInfo.InvariantCulture)}' AS DOUBLE)",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>The name DuckDB's <c>DESCRIBE</c> gives a type.</summary>
    private static string DuckDbName(SqlType type) => type switch
    {
        SqlDoubleType => "DOUBLE",
        SqlRealType => "FLOAT",
        SqlListType l => DuckDbName(l.Element) + "[]",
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

    /// <summary>A cell as text: integers by their digits, whatever their width; a DECIMAL at its scale; a DOUBLE or a
    /// REAL by its shortest round-trip text, a zero without its sign; a list by its elements.</summary>
    private static string Cell(object? v, SqlType? type = null) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long => Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        Int128 h => h.ToString(CultureInfo.InvariantCulture),
        BigInteger h => h.ToString(CultureInfo.InvariantCulture),
        Decimal128 m when type is SqlDecimalType dt => DecimalText(m.Mantissa, dt.Scale),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        double d => (d == 0 ? 0.0 : d).ToString("R", CultureInfo.InvariantCulture),
        float f => (f == 0 ? 0f : f).ToString("R", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i], (type as SqlListType)?.Element))) + "]",
        IList l => "[" + string.Join(", ", l.Cast<object?>().Select(x => Cell(x))) + "]",
        _ => v.ToString()!,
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
