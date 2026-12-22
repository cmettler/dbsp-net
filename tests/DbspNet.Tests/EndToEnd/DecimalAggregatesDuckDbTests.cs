// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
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
/// SUM and AVG of a DECIMAL against DuckDB 2.0.1, under <see cref="SqlDialect.DuckDb"/> (decided with the user on
/// 2026-12-20): after every step of random multiset inserts and deletes, the accumulated output of every compile path
/// equals DuckDB's rows for the table as it stands, and every column's type is DuckDB's (<c>DESCRIBE</c>). The
/// decimals are random, of every width from one digit to the column's precision and at its end, in columns of
/// DuckDB's four storage widths (DECIMAL(4,2) to DECIMAL(38,10)). The queries put an AVG where DuckDB computes it with
/// its <c>avg</c> function and where its optimizer rewrites it to <c>SUM(x) / COUNT(x)</c>, whose DOUBLEs differ in
/// their last digits; DOUBLEs are compared bit for bit (where DuckDB's <c>long double</c> is wider than a double, its
/// function's mean is accepted as that platform's, <see cref="PlatformAverages"/>). Column <c>d</c> holds non-negative values near 10^38, whose sums
/// pass 39 digits and the 128-bit range: a step DuckDB refuses with an overflow must be refused by every path with
/// the same error, which ends the history (its values have one sign, so DuckDB's running sum raises exactly where the
/// total does).
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class DecimalAggregatesDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        TypedTraced,
        Structural,
        Spine,
        Optimized,
    }

    private const string Ddl =
        "CREATE TABLE t (g INT NOT NULL, a DECIMAL(4,2) NOT NULL, b DECIMAL(9,3), c DECIMAL(18,4), d DECIMAL(38,0), e DECIMAL(38,10), f DECIMAL(27,5) NOT NULL)";

    private static readonly (int Precision, int Scale)[] Columns = [(4, 2), (9, 3), (18, 4), (38, 0), (38, 10), (27, 5)];

    /// <summary>Our query, and DuckDB's spelling of it where it differs.</summary>
    public static TheoryData<string, string> Queries => new()
    {
        { "sums-of-every-width", "SELECT g, SUM(a) AS sa, SUM(b) AS sb, SUM(c) AS sc, SUM(e) AS se, SUM(f) AS sf, COUNT(*) AS n FROM t GROUP BY g" },

        // Without GROUP BY DuckDB rewrites every AVG to SUM / COUNT.
        { "means-without-group-by", "SELECT SUM(a) AS sa, AVG(a) AS aa, AVG(b) AS ab, AVG(c) AS ac, AVG(e) AS ae, AVG(f) AS af FROM t" },

        // With GROUP BY, beside no COUNT or AVG, its avg function. (A nullable column's mean beside another COUNT or
        // AVG is left out: DuckDB then proves it not NULL from its table's statistics, which depend on the data; see
        // SqlDialect's remarks.)
        { "grouped-means-of-a-nullable-value", "SELECT g, AVG(b) AS ab, SUM(c) AS sc, MIN(e) AS me FROM t GROUP BY g" },
        { "grouped-means-of-c", "SELECT g, AVG(c) AS ac, SUM(e) AS se FROM t GROUP BY g" },
        { "grouped-means-of-e", "SELECT g, AVG(e) AS ae, MAX(b) AS mb FROM t GROUP BY g" },

        // Beside a SUM or COUNT of the same argument, SUM / COUNT.
        { "grouped-means-beside-their-sums", "SELECT g, AVG(b) AS ab, SUM(b) AS sb, AVG(c) AS ac, COUNT(c) AS nc FROM t GROUP BY g" },

        // NOT NULL columns beside a COUNT(*) or each other: SUM / COUNT.
        { "not-null-means-beside-a-count", "SELECT g, AVG(a) AS aa, AVG(f) AS af, COUNT(*) AS n FROM t GROUP BY g" },
        { "not-null-means-beside-each-other", "SELECT g, AVG(a) AS aa, AVG(f) AS af FROM t GROUP BY g" },

        // A FILTER keeps the avg function, also without GROUP BY.
        { "filtered-means", "SELECT AVG(b) FILTER (WHERE g > 0) AS ab, AVG(c) FILTER (WHERE c > 0) AS ac, SUM(e) FILTER (WHERE g <> 1) AS se FROM t" },

        // A comparison in WHERE proves b not NULL: SUM / COUNT.
        { "a-filter-proves-not-null", "SELECT g, AVG(b) AS ab, COUNT(*) AS n FROM t WHERE b > 0 GROUP BY g" },

        // HAVING's aggregates are beside the others: SUM / COUNT for both means.
        { "having", "SELECT g, AVG(c) AS ac, AVG(f) AS af FROM t GROUP BY g HAVING SUM(c) IS NOT NULL OR COUNT(*) > 1" },

        // Windows compute the function.
        { "windows", "SELECT g, a, SUM(b) OVER (PARTITION BY g) AS sb, AVG(c) OVER (PARTITION BY g) AS ac, AVG(f) OVER (PARTITION BY g) AS af, " +
            "SUM(e) OVER (ORDER BY g) AS se, AVG(a) OVER (ORDER BY g) AS aa FROM t" },

        // An inner join keeps the right side's NOT NULL; a left join keeps only the left side's.
        { "joins", "SELECT x.g, AVG(y.a) AS aa, AVG(y.b) AS ab, SUM(y.b) AS sb, COUNT(*) AS n FROM t x JOIN t y ON x.g = y.g GROUP BY x.g" },
        { "left-join", "SELECT x.g, AVG(y.f) AS yf, AVG(x.f) AS xf, COUNT(*) AS n FROM t x LEFT JOIN t y ON x.g = y.g + 1 GROUP BY x.g" },

        // Proofs that hold whatever the data (after the inversion review of 2026-12-20): a join on an inequality, an inner
        // join's condition on one side, IN, NOT IN, EXISTS and a scalar subquery correlated by an equality of columns,
        // a NOT of an OR, a folded constant; not a cross join with a WHERE.
        { "a-comparison-join", "SELECT x.g, AVG(y.f) AS yf, COUNT(*) AS n FROM t x JOIN t y ON x.g <= y.g AND x.g >= y.g GROUP BY x.g" },
        { "a-join-condition-on-one-side", "SELECT x.g, AVG(x.b) AS xb, COUNT(*) AS n FROM t x JOIN t y ON x.g = y.g AND x.b > 0 GROUP BY x.g" },
        { "a-cross-join", "SELECT x.g, AVG(x.f) AS xf, COUNT(*) AS n FROM t x, t y WHERE x.g = y.g GROUP BY x.g" },
        { "in-and-exists", "SELECT g, AVG(f) AS af, COUNT(*) AS n FROM t o WHERE g IN (SELECT g FROM t WHERE b > 0) " +
            "AND EXISTS (SELECT 1 FROM t i WHERE i.g = o.g AND i.c > 0) GROUP BY g" },
        { "not-in", "SELECT g, AVG(a) AS aa, COUNT(*) AS n FROM t WHERE g NOT IN (SELECT g + 5 FROM t WHERE b > 0) GROUP BY g" },
        { "a-correlated-scalar-subquery", "SELECT o.g, AVG(o.f) AS af, COUNT(*) AS n FROM t o " +
            "WHERE COALESCE((SELECT MAX(i.a) FROM t i WHERE i.g = o.g), 0) > -1000 GROUP BY o.g" },
        { "negated-comparisons", "SELECT g, AVG(b) AS ab, AVG(c) AS ac, COUNT(*) AS n FROM t WHERE NOT (b <= 0 OR c <= 0) GROUP BY g" },
        { "folded-constants", "SELECT g, AVG(-0.1) AS m, AVG(CAST(0.1 AS DECIMAL(10,2))) AS p, COUNT(*) AS n FROM t GROUP BY g" },

        // After the review of 55fc1c3 (2026-12-21): a cast of another type family on a filter's side fails nothing; a cast
        // written on the other side keeps the proof; a correlated NOT EXISTS or a subquery's aggregate of the outer values
        // beside a selection of the outer rows proves nothing (DuckDB keeps its delim join), alone it passes the proof on;
        // DuckDB's rewriter moves a negation and folds a FALSE. (Two AVGs DuckDB decides otherwise in a UNION depend on a
        // nullable column, which DuckDB's statistics may prove: in Sql/DecimalAggregateTests over fixed rows.)
        { "a-cast-to-text", "SELECT g, AVG(f) AS af, COUNT(*) AS n FROM t WHERE CAST(b AS VARCHAR) <> 'z' GROUP BY g" },
        { "a-written-cast-on-the-other-side", "SELECT g, AVG(b) AS ab, COUNT(*) AS n FROM t WHERE b <> CAST(g AS DECIMAL(9,3)) GROUP BY g" },
        { "not-exists-beside-a-selection", "SELECT o.g, AVG(o.f) AS af, COUNT(*) AS n FROM t o WHERE o.a > -100 " +
            "AND NOT EXISTS (SELECT 1 FROM t i WHERE i.g = o.g AND i.c > 99999999) GROUP BY o.g" },
        { "not-exists-alone", "SELECT o.g, AVG(o.f) AS af, COUNT(*) AS n FROM t o " +
            "WHERE NOT EXISTS (SELECT 1 FROM t i WHERE i.g = o.g AND i.c > 99999999) GROUP BY o.g" },
        { "a-correlated-max-beside-a-selection", "SELECT o.g, AVG(o.f) AS af, COUNT(*) AS n FROM t o WHERE o.a > -100 " +
            "AND COALESCE((SELECT MAX(i.a) FROM t i WHERE i.g = o.g), 0) > -1000 GROUP BY o.g" },
        // After the review of de325f2 (2026-12-21): a filter above a select list's correlated subquery whose delim join
        // DuckDB keeps anyway is pushed into it first, and proves nothing.
        { "a-filter-above-a-select-lists-exists", "SELECT g, AVG(f) AS af, COUNT(*) AS n FROM (SELECT o.*, (EXISTS (SELECT 1 FROM t i WHERE i.g = o.g)) AS m " +
            "FROM t o WHERE o.a > -100) s WHERE f > -100000 GROUP BY g" },
        { "a-filter-above-a-select-lists-count", "SELECT g, AVG(f) AS af, COUNT(*) AS n FROM (SELECT o.*, ((SELECT COUNT(*) FROM t i WHERE i.g = o.g) >= 0) AS m " +
            "FROM t o) s WHERE f > -100000 GROUP BY g" },
        { "rewritten-filters", "SELECT g, AVG(b) AS ab, AVG(c) AS ac, COUNT(*) AS n FROM t WHERE (-b < 100000 OR false) AND c IS DISTINCT FROM NULL GROUP BY g" },

        // A correlated subquery's aggregate is grouped by the outer value (the function); an uncorrelated one is not.
        { "correlated-subquery", "SELECT o.g, (SELECT AVG(i.c) FROM t i WHERE i.g = o.g) AS ac FROM (SELECT DISTINCT g FROM t) o" },
        { "uncorrelated-subquery", "SELECT (SELECT AVG(b) FROM t) AS ab, COUNT(*) AS n FROM t" },

        // list_avg calls the function; list_sum is a DECIMAL(38, s).
        { "lists", "SELECT g, list_avg(LIST(b)) AS lb, list_sum(LIST(c)) AS lc, list_avg(LIST(f)) AS lf FROM t GROUP BY g" },

        // A cast argument, and a sum of sums.
        { "cast-arguments", "SELECT g, SUM(CAST(b AS DECIMAL(30,8))) AS sb, AVG(CAST(c AS DECIMAL(30,8))) AS ac FROM t GROUP BY g" },
        { "a-sum-of-sums", "SELECT SUM(s) AS ss, AVG(s) AS a, MAX(s) AS m FROM (SELECT g, SUM(c) AS s FROM t GROUP BY g) AS q" },

        // Sums near 10^38: the function's mean raises only past the 128-bit range, SUM and SUM / COUNT past 38 digits.
        { "the-native-mean-near-the-range", "SELECT g, AVG(d) AS ad FROM t GROUP BY g" },
        { "a-sum-near-the-range", "SELECT g, SUM(d) AS sd FROM t GROUP BY g" },
        { "sum-over-count-near-the-range", "SELECT AVG(d) AS ad FROM t" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql)
    {
        var plan = SqlProgram.Resolve([Ddl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var types = plan.Schema.Columns.Select(c => DuckDbName(c.Type)).ToList();
        var genRow = Gen.Select(Gen.Int[0, 2], Gen.ULong);
        var genOp = Gen.Select(genRow, Gen.Int[0, 9], Gen.Int[0, 999]);
        genOp.Array[0, 6].Array[1, 8].Sample(steps =>
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            Execute(duck, Ddl);
            Assert.Equal(DescribeTypes(duck, sql), types);
            var queries = Enum.GetValues<CompilePath>().ToDictionary(p => p, p => Compile(plan, p));
            var accumulated = queries.Keys.ToDictionary(p => p, _ => ZSet<StructuralRow, Z64>.Empty);
            var bag = new Dictionary<string, (object?[] Row, long Count)>(StringComparer.Ordinal);
            var history = new List<string>();
            for (var s = 0; s < steps.Length; s++)
            {
                var delta = new Dictionary<string, (object?[] Row, long Weight)>(StringComparer.Ordinal);
                foreach (var ((g, seed), kind, pick) in steps[s])
                {
                    object?[] row;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        row = kind < 2 && bag.Count > 0 ? bag.Values.ElementAt(pick % bag.Count).Row : NewRow(g, seed);
                        weight = 1;
                    }
                    else
                    {
                        var e = bag.Values.ElementAt(pick % bag.Count);
                        row = e.Row;
                        weight = kind == 9 ? -e.Count : -1;
                    }

                    var key = Key(row);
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
                var values = bag.Values.SelectMany(e => Enumerable.Repeat("(" + string.Join(", ", e.Row.Select((v, i) => Literal(v, i))) + ")", (int)e.Count)).ToList();
                if (values.Count > 0)
                {
                    Execute(duck, "INSERT INTO t VALUES " + string.Join(", ", values));
                }

                Dictionary<string, long>? expected;
                string? duckError = null;
                try
                {
                    expected = Query(duck, sql, types);
                }
                catch (DuckDBException e) when (e.Message.Contains("Overflow", StringComparison.Ordinal))
                {
                    expected = null;
                    duckError = e.Message;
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
                    catch (OverflowException e) when (duckError is not null)
                    {
                        // The same error: DuckDB's message starts as ours does (its HUGEINT one names its operands).
                        // DuckDB adds a group's values into its HUGEINT state in the order it reads them, so two
                        // large ones in a row can overflow the 128 bits before its 38-digit check: then it names the
                        // HUGEINT addition where DbspNet names the SUM. Which one depends on DuckDB's order (threads,
                        // platform); both are the sum's overflow.
                        var kind = e.Message.Split(':')[0];
                        bool sameOverflow = duckError.Contains(kind, StringComparison.Ordinal)
                            || (kind.StartsWith("Overflow in SUM", StringComparison.Ordinal)
                                && duckError.Contains("Overflow in HUGEINT addition", StringComparison.Ordinal));
                        Assert.True(sameOverflow,
                            $"{name}, {path} path, step {s}: DuckDB raised {duckError}, the path {e.Message}\n  " + string.Join("\n  ", history));
                        continue;
                    }

                    Assert.True(expected is not null, $"{name}, {path} path, step {s}: DuckDB raised {duckError}, the path gave rows\n  " + string.Join("\n  ", history));
                    accumulated[path] += q.Current;
                    var actual = Normalize(accumulated[path], plan.Schema);

                    // Where DuckDB's long double is wider than a double, its AVG over a 128-bit state may differ in
                    // the last bit (PlatformAverages).
                    var why = string.Empty;
                    Assert.True(
                        Same(actual, expected!) || PlatformAverages.Accepts(expected!, actual, plan.Schema.Columns.Count, sql, states => Query(duck, states, types), out why),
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

    /// <summary>A row of <see cref="Ddl"/>'s table from <paramref name="seed"/>: each decimal a random mantissa of one
    /// to all its precision's digits, or the precision's largest; b, c, d and e NULL one time in eight; d non-negative
    /// and often near 10^38; e within 10^36, so its sums never overflow.</summary>
    private static object?[] NewRow(int g, ulong seed)
    {
        var rng = new Random(unchecked((int)seed ^ (int)(seed >> 32)));
        Decimal128? Value(int column, bool nullable)
        {
            if (nullable && rng.Next(8) == 0)
            {
                return null;
            }

            var precision = Columns[column].Precision;
            if (column == 3)
            {
                // d: non-negative; a third of the values near 10^38 (two of them pass 39 digits, three the 128-bit range).
                return rng.Next(3) switch
                {
                    0 => new Decimal128(Pow10(37) * rng.Next(5, 10) + Random(rng, 36)),
                    _ => new Decimal128(Random(rng, rng.Next(1, 39))),
                };
            }

            var digits = column == 4 ? 36 : precision;
            var mantissa = rng.Next(10) == 0 ? Pow10(digits) - 1 : Random(rng, rng.Next(1, digits + 1));
            return new Decimal128(rng.Next(2) == 0 ? mantissa : -mantissa);
        }

        return [g, Value(0, false), Value(1, true), Value(2, true), Value(3, true), Value(4, true), Value(5, false)];
    }

    private static Int128 Pow10(int n)
    {
        Int128 p = 1;
        for (var i = 0; i < n; i++)
        {
            p *= 10;
        }

        return p;
    }

    /// <summary>A random non-negative integer of at most <paramref name="digits"/> digits.</summary>
    private static Int128 Random(Random rng, int digits)
    {
        var wide = ((UInt128)(ulong)rng.NextInt64() << 64) | (ulong)rng.NextInt64();
        return (Int128)(wide % (UInt128)Pow10(digits));
    }

    private static CompiledQuery Compile(LogicalPlan plan, CompilePath path)
    {
        var prior = LinearAggregateMode.Enabled;
        LinearAggregateMode.Enabled = path != CompilePath.TypedTraced;
        try
        {
            return path switch
            {
                CompilePath.Typed or CompilePath.TypedTraced => PlanToCircuit.Compile(plan),
                CompilePath.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
                CompilePath.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
                CompilePath.Optimized => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
                _ => throw new ArgumentOutOfRangeException(nameof(path)),
            };
        }
        finally
        {
            LinearAggregateMode.Enabled = prior;
        }
    }

    /// <summary>The name DuckDB's <c>DESCRIBE</c> gives a type.</summary>
    private static string DuckDbName(SqlType type) => type switch
    {
        SqlDoubleType => "DOUBLE",
        _ => type.Name.Replace(" ", "", StringComparison.Ordinal),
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

    /// <summary>A value as a DuckDB literal: a DECIMAL as text, which DuckDB casts to the column exactly.</summary>
    private static string Literal(object? v, int column) => v switch
    {
        null => "NULL",
        Decimal128 m => "'" + DecimalText(m.Mantissa, Columns[column - 1].Scale) + "'",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static string Key(object?[] row) => string.Join("|", row.Select((v, i) => v is Decimal128 m ? DecimalText(m.Mantissa, Columns[i - 1].Scale) : Cell(v)));

    private static string Cell(object? v, SqlType? type = null) => v switch
    {
        null => "NULL",
        Decimal128 m when type is SqlDecimalType dt => DecimalText(m.Mantissa, dt.Scale),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static string DecimalText(Int128 mantissa, int scale)
    {
        var digits = UInt128Abs(mantissa).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        return (mantissa < 0 ? "-" : "") + (scale == 0 ? digits : digits[..^scale] + "." + digits[^scale..]);
    }

    private static UInt128 UInt128Abs(Int128 v) => v < 0 ? (UInt128)(-(v + 1)) + 1 : (UInt128)v;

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

    /// <summary>DuckDB's rows, each column read as text (DuckDB.NET reads no DECIMAL past 28 digits); a DOUBLE's text
    /// parsed back to its double, which DuckDB writes as its shortest round trip; an AVG's state
    /// (<see cref="PlatformAverages.StateSql"/>) as its text.</summary>
    private static Dictionary<string, long> Query(DuckDBConnection duck, string sql, List<string> types)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = $"SELECT CAST(COLUMNS(*) AS VARCHAR) FROM ({sql}) AS q";
        using var reader = cmd.ExecuteReader();
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var key = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i =>
                reader.IsDBNull(i) ? "NULL"
                : types[i] == "DOUBLE" && !PlatformAverages.IsState(reader.GetString(i))
                    ? double.Parse(reader.GetString(i), CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture)
                : reader.GetString(i)));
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
