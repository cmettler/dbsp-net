// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// DuckDB's <c>hash</c> against DuckDB 2.0.1 (2026-12-20, docs/design-hugeint.md "DuckDB's hash"): every value
/// DuckDB gives, bit for bit, for each type DbspNet has (integers of every width, HUGEINT, REAL and DOUBLE with -0.0
/// and NaN, DECIMAL in each storage width, VARCHAR, BOOLEAN, DATE, TIME, TIMESTAMP, INTERVAL, LIST and STRUCT, nested
/// in each other), NULL, and several arguments; random values of every type; and Logica's <c>Fingerprint</c> as
/// Logicanet prints it for DbspNet. DbspNet's value is a HUGEINT holding DuckDB's UBIGINT.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class HashDuckDbTests
{
    /// <summary>The rows of <paramref name="select"/> (a select list, a FROM) on DuckDB, each as its cells joined by
    /// <c>|</c>.</summary>
    private static string[] DuckDb(string select)
    {
        using var duck = new DuckDBConnection("Data Source=:memory:");
        duck.Open();
        using var cmd = duck.CreateCommand();
        cmd.CommandText = "SELECT " + select;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        rows.Sort(StringComparer.Ordinal);
        return [.. rows];
    }

    /// <summary>The same on DbspNet, a view of a program under <see cref="SqlDialect.DuckDb"/>.</summary>
    private static string[] DbspNet(string select)
    {
        var program = SqlProgram.Compile(["CREATE VIEW v AS SELECT " + select], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
        program.Step();
        var rows = program.Outputs["v"].CurrentView
            .SelectMany(kv => Enumerable.Repeat(
                string.Join("|", Enumerable.Range(0, kv.Key.Count).Select(i => kv.Key[i] is null ? "NULL" : Convert.ToString(kv.Key[i], CultureInfo.InvariantCulture))),
                (int)kv.Value.Value))
            .ToList();
        rows.Sort(StringComparer.Ordinal);
        return [.. rows];
    }

    public static TheoryData<string> Constants => new()
    {
        // Integers of each width: a negative INTEGER, SMALLINT, TINYINT and BOOLEAN as 32 bits, a BIGINT as 64.
        "hash(1), hash(CAST(1 AS BIGINT)), hash(-1), hash(CAST(-1 AS BIGINT)), hash(CAST(-1 AS TINYINT)), hash(CAST(-1 AS SMALLINT)), hash(true), hash(false)",
        "hash(2147483647), hash(-2147483648), hash(CAST(-9223372036854775807 AS BIGINT) - 1), hash(CAST(9223372036854775807 AS BIGINT))",
        "hash(CAST('170141183460469231731687303715884105727' AS HUGEINT)), hash(CAST(-1 AS HUGEINT)), hash(CAST(1 AS HUGEINT)), hash(CAST('18446744073709551616' AS HUGEINT)), hash(CAST('-170141183460469231731687303715884105728' AS HUGEINT))",
        // NULL, typed or not, and NULL inside nested values.
        "hash(NULL), hash(CAST(NULL AS INTEGER)), hash(CAST(NULL AS INTEGER[])), hash(CAST(NULL AS STRUCT(a INTEGER))), hash({'a': CAST(NULL AS INTEGER)}), hash(CAST([] AS INTEGER[])), hash([CAST(NULL AS INTEGER)])",
        "hash(CAST(NULL AS STRUCT(a INTEGER, b VARCHAR))), hash({'a': CAST(NULL AS INTEGER), 'b': CAST(NULL AS VARCHAR)}), hash(CAST(NULL AS STRUCT(a INTEGER[], b INTEGER))), hash(1, CAST(NULL AS STRUCT(a INTEGER[], b INTEGER)))",
        // Several arguments: a STRUCT's fields and a LIST's elements one by one, an empty or NULL list nothing.
        "hash(1, 2), hash(1, NULL), hash(1, CAST([] AS INTEGER[])), hash(1, CAST(NULL AS INTEGER[])), hash(1, [2]), hash(1, [2, 3]), hash(1, {'a': 2, 'b': 3}), hash(1, 2, 3)",
        "hash([1]), hash([1, 2]), hash([[1, 2], [3]]), hash([{'a': 1}]), hash({'a': [1, 2], 'b': 'x'}), hash([CAST([] AS INTEGER[]), [1]]), hash({'s': {'t': 5}})",
        // -0.0 and NaN, of a DOUBLE and a REAL.
        "hash(CAST(0.0 AS DOUBLE)), hash(CAST(-0.0 AS DOUBLE)), hash(CAST('nan' AS DOUBLE)), hash(-CAST('nan' AS DOUBLE)), hash(CAST(1.5 AS DOUBLE)), hash(CAST(1.5 AS REAL)), hash(CAST(-0.0 AS REAL)), hash(CAST('nan' AS REAL)), hash(-(CAST(1 AS DOUBLE) / 0))",
        // A DECIMAL in each storage width, negative too.
        "hash(1.5), hash(CAST(1.5 AS DECIMAL(4,1))), hash(CAST(1.5 AS DECIMAL(9,1))), hash(CAST(1.5 AS DECIMAL(18,1))), hash(CAST(1.5 AS DECIMAL(38,1))), hash(CAST(-1.5 AS DECIMAL(38,1))), hash(CAST(-1.5 AS DECIMAL(9,1))), hash(CAST(-1.5 AS DECIMAL(4,1))), hash(CAST(-1.5 AS DECIMAL(18,1))), hash(CAST(-1.5 AS DECIMAL(2,1)))",
        // Text of each length around the 8-byte blocks, and of several bytes a character.
        "hash(''), hash('a'), hash('abcdefg'), hash('abcdefgh'), hash('abcdefghi'), hash('abcdefghijkl'), hash('abcdefghijklm'), hash('abcdefghijklmnopq'), hash('ü😀')",
        // Time: days, microseconds, an INTERVAL normalized.
        "hash(DATE '1970-01-02'), hash(DATE '1969-12-31'), hash(TIMESTAMP '2020-01-02 03:04:05.5'), hash(TIME '01:02:03'), hash(TIMESTAMP '1900-01-01 00:00:00')",
        "hash(INTERVAL '1' DAY), hash(INTERVAL '30' DAY), hash(INTERVAL '1' MONTH), hash(INTERVAL '25' HOUR), hash(INTERVAL '-1' DAY), hash(INTERVAL '-25' HOUR), hash(INTERVAL '14' MONTH), hash(INTERVAL '1.5' SECOND)",
    };

    [Theory]
    [MemberData(nameof(Constants))]
    public void Constant_IsDuckDbs(string selectList) => Same(DuckDb(selectList), DbspNet(selectList));

    // ---- Random values of every type ----

    /// <summary>A column: its name, and a literal of its type (both engines read the same text) or a NULL of it.</summary>
    private sealed record Column(string Name, string Type, Func<Random, string> Literal);

    private static string Pick(Random rng, params string[] options) => options[rng.Next(options.Length)];

    private static string Text(Random rng, int maxLength)
    {
        string[] pieces = ["a", "b", "Z", "0", " ", "''", "\u00fc", "\u00df", "\u20ac", "\U0001F600", "\t", "-"];
        var sb = new StringBuilder();
        var n = rng.Next(maxLength + 1);
        for (var i = 0; i < n; i++)
        {
            sb.Append(pieces[rng.Next(pieces.Length)]);
        }

        return "'" + sb + "'";
    }

    private static string Long(Random rng) => rng.Next(4) switch
    {
        0 => Pick(rng, "0", "1", "-1", "9223372036854775807", "-9223372036854775808", "4294967295", "-4294967296"),
        1 => rng.Next(-1000, 1000).ToString(CultureInfo.InvariantCulture),
        _ => rng.NextInt64(long.MinValue, long.MaxValue).ToString(CultureInfo.InvariantCulture),
    };

    private static string Decimal(Random rng, int precision, int scale)
    {
        var digits = new StringBuilder();
        var n = rng.Next(1, precision + 1);
        for (var i = 0; i < n; i++)
        {
            digits.Append((char)('0' + rng.Next(10)));
        }

        var text = digits.ToString().PadLeft(scale + 1, '0');
        var sign = rng.Next(2) == 0 ? "-" : "";
        return $"CAST('{sign}{text[..^scale]}.{text[^scale..]}' AS DECIMAL({precision},{scale}))";
    }

    private static string Double(Random rng) => rng.Next(6) switch
    {
        0 => Pick(rng, "0.0", "-0.0", "nan", "1.5", "-2.25", "1e300", "-5e-324"),
        1 => ((double)rng.Next(-100, 100)).ToString("R", CultureInfo.InvariantCulture),
        _ => (BitConverter.Int64BitsToDouble(rng.NextInt64()) is var d && double.IsFinite(d) ? d : 1.0).ToString("R", CultureInfo.InvariantCulture),
    };

    private static string Real(Random rng) => rng.Next(6) switch
    {
        0 => Pick(rng, "0.0", "-0.0", "nan", "1.5", "-2.25", "3.4e38", "1e-45"),
        1 => ((float)rng.Next(-100, 100)).ToString("R", CultureInfo.InvariantCulture),
        _ => (BitConverter.Int32BitsToSingle(rng.Next()) is var f && float.IsFinite(f) ? f : 1f).ToString("R", CultureInfo.InvariantCulture),
    };

    private static string Date(Random rng) => new DateOnly(1000, 1, 1).AddDays(rng.Next(730_000)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Time(Random rng) =>
        TimeOnly.FromTimeSpan(TimeSpan.FromTicks(rng.NextInt64(TimeSpan.TicksPerDay) / 10 * 10)).ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

    private static string ListOf(Random rng, string type, Func<Random, string> element) => rng.Next(6) switch
    {
        0 => $"CAST(NULL AS {type})",
        1 => $"CAST([] AS {type})",
        _ => $"CAST([{string.Join(", ", Enumerable.Range(0, rng.Next(1, 4)).Select(_ => rng.Next(5) == 0 ? "NULL" : element(rng)))}] AS {type})",
    };

    private static readonly Column[] Columns =
    [
        new("i", "INTEGER", r => $"CAST({r.Next(int.MinValue, int.MaxValue)} AS INTEGER)"),
        new("si", "SMALLINT", r => $"CAST({r.Next(short.MinValue, short.MaxValue + 1)} AS SMALLINT)"),
        new("ti", "TINYINT", r => $"CAST({r.Next(-128, 128)} AS TINYINT)"),
        new("bi", "BIGINT", r => $"CAST({Long(r)} AS BIGINT)"),
        new("hi", "HUGEINT", r => $"CAST('{(Int128)r.NextInt64() * r.NextInt64() * (r.Next(2) == 0 ? 1 : r.Next(-3, 3))}' AS HUGEINT)"),
        new("re", "REAL", r => $"CAST('{Real(r)}' AS REAL)"),
        new("db", "DOUBLE", r => $"CAST('{Double(r)}' AS DOUBLE)"),
        new("d4", "DECIMAL(4,1)", r => Decimal(r, 4, 1)),
        new("d9", "DECIMAL(9,2)", r => Decimal(r, 9, 2)),
        new("d18", "DECIMAL(18,3)", r => Decimal(r, 18, 3)),
        new("d38", "DECIMAL(38,5)", r => Decimal(r, 38, 5)),
        new("s", "VARCHAR", r => Text(r, 20)),
        new("bo", "BOOLEAN", r => Pick(r, "true", "false")),
        new("dt", "DATE", r => $"CAST('{Date(r)}' AS DATE)"),
        new("tm", "TIME", r => $"CAST('{Time(r)}' AS TIME)"),
        new("ts", "TIMESTAMP", r => $"CAST('{Date(r)} {Time(r)}' AS TIMESTAMP)"),
        new("im", "INTERVAL", r => $"INTERVAL '{r.Next(-40, 40)}' MONTH"),
        new("ids", "INTERVAL", r => $"INTERVAL '{(r.NextInt64(-10_000_000_000_000, 10_000_000_000_000) / 1e6).ToString("0.000000", CultureInfo.InvariantCulture)}' SECOND"),
        new("li", "INTEGER[]", r => ListOf(r, "INTEGER[]", q => q.Next(-5, 5).ToString(CultureInfo.InvariantCulture))),
        new("lls", "VARCHAR[][]", r => ListOf(r, "VARCHAR[][]", q => ListOf(q, "VARCHAR[]", p => Text(p, 9)))),
        new("st", "STRUCT(a INTEGER, b VARCHAR)", r => r.Next(5) == 0 ? "CAST(NULL AS STRUCT(a INTEGER, b VARCHAR))"
            : $"CAST({{'a': {(r.Next(4) == 0 ? "NULL" : r.Next(-9, 9).ToString(CultureInfo.InvariantCulture))}, 'b': {(r.Next(4) == 0 ? "NULL" : Text(r, 10))}}} AS STRUCT(a INTEGER, b VARCHAR))"),
        new("sn", "STRUCT(x INTEGER[], y STRUCT(p DOUBLE, q DATE))", r => r.Next(5) == 0 ? "CAST(NULL AS STRUCT(x INTEGER[], y STRUCT(p DOUBLE, q DATE)))"
            : $"CAST({{'x': {ListOf(r, "INTEGER[]", q => q.Next(9).ToString(CultureInfo.InvariantCulture))}, 'y': {(r.Next(4) == 0 ? "NULL" : $"{{'p': CAST('{Double(r)}' AS DOUBLE), 'q': CAST('{Date(r)}' AS DATE)}}")}}} AS STRUCT(x INTEGER[], y STRUCT(p DOUBLE, q DATE)))"),
        new("ls", "STRUCT(a INTEGER, b BIGINT)[]", r => ListOf(r, "STRUCT(a INTEGER, b BIGINT)[]",
            q => $"{{'a': {(q.Next(4) == 0 ? "NULL" : q.Next(-9, 9).ToString(CultureInfo.InvariantCulture))}, 'b': CAST({Long(q)} AS BIGINT)}}")),
    ];

    /// <summary>Hashes of more than one value: a struct's fields and a list's elements combined one by one.</summary>
    private static readonly string[] Combinations =
    [
        "hash(i, s)", "hash(li, i)", "hash(st, li, bi)", "hash(d38, ts, im, ids)", "hash(NULL, i)", "hash(ls, sn)",
        "hash(lls, re, db)", "hash(bo, dt, tm, si, ti, hi)", "hash(s, st, lls)", "hash(d4, d9, d18)", "hash(sn, ls, li, st)",
    ];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomValues_OfEveryType_AreDuckDbs(int seed)
    {
        var rng = new Random(seed);
        var rows = Enumerable.Range(0, 120).Select(id =>
            "(" + id.ToString(CultureInfo.InvariantCulture) + ", " +
            string.Join(", ", Columns.Select(c => rng.Next(8) == 0 && c.Type is not "INTERVAL" && !c.Type.EndsWith(']') && !c.Type.StartsWith("STRUCT", StringComparison.Ordinal)
                ? $"CAST(NULL AS {c.Type})" : c.Literal(rng))) + ")");
        var select = "id, " + string.Join(", ", Columns.Select(c => $"hash({c.Name})").Concat(Combinations)) +
            " FROM (VALUES " + string.Join(", ", rows) + ") AS t(id, " + string.Join(", ", Columns.Select(c => c.Name)) + ")";
        Same(DuckDb(select), DbspNet(select));
    }

    // ---- Logica's Fingerprint, as Logicanet prints it for DbspNet ----

    /// <summary>
    /// <c>NaturalHash(x)</c> (and <c>Fingerprint</c>, which is it) as Logicanet prints it for DbspNet:
    /// <c>ToInt64(SqlExpr("hash(cast({x} as string)) // cast(2 as ubigint)"))</c>, its <c>ToInt64</c> a CAST to BIGINT;
    /// and as Logica's programs use it, modulo a number. Over a table of random values, both engines.
    /// </summary>
    [Fact]
    public void LogicasFingerprint_IsDuckDbs()
    {
        const string Ddl = "CREATE TABLE t (id INTEGER, i INTEGER, b BIGINT, d DOUBLE, s VARCHAR, o BOOLEAN, dt DATE)";
        string[] expressions =
        [
            "CAST((hash(cast(i as string)) // cast(2 as ubigint)) AS BIGINT)",
            "CAST((hash(cast(b as string)) // cast(2 as ubigint)) AS BIGINT)",
            "CAST((hash(cast(d as string)) // cast(2 as ubigint)) AS BIGINT)",
            "CAST((hash(cast(s as string)) // cast(2 as ubigint)) AS BIGINT)",
            "CAST((hash(cast(o as string)) // cast(2 as ubigint)) AS BIGINT)",
            "CAST((hash(cast(dt as string)) // cast(2 as ubigint)) AS BIGINT)",
            "CAST((hash(cast(('a' || CAST(i AS VARCHAR)) as string)) // cast(2 as ubigint)) AS BIGINT) % 100",
            "hash(s) % 1000", "hash(s) // 3", "hash(s) > hash(cast(i as string))", "CAST(hash(i) AS VARCHAR)",
        ];
        var rng = new Random(7);
        var rows = Enumerable.Range(0, 300).Select(id => (object?[])
        [
            id, rng.Next(int.MinValue, int.MaxValue), rng.NextInt64(long.MinValue, long.MaxValue),
            rng.Next(3) == 0 ? (double)rng.Next(-50, 50) : rng.NextDouble() * Math.Pow(10, rng.Next(-20, 20)),
            Text(rng, 12)[1..^1].Replace("''", "'", StringComparison.Ordinal),
            rng.Next(2) == 0, new DateOnly(1950, 1, 1).AddDays(rng.Next(40_000)),
        ]).ToList();
        foreach (var row in rows.Where((_, k) => k % 17 == 0))
        {
            row[1 + (rows.IndexOf(row) % 6)] = null;
        }

        using var duck = new DuckDBConnection("Data Source=:memory:");
        duck.Open();
        using (var cmd = duck.CreateCommand())
        {
            cmd.CommandText = Ddl;
            cmd.ExecuteNonQuery();
        }

        using (var appender = duck.CreateAppender("t"))
        {
            foreach (var row in rows)
            {
                var r = appender.CreateRow();
                foreach (var v in row)
                {
                    _ = v switch
                    {
                        null => r.AppendNullValue(),
                        int x => r.AppendValue(x),
                        long x => r.AppendValue(x),
                        double x => r.AppendValue(x),
                        string x => r.AppendValue(x),
                        bool x => r.AppendValue(x),
                        DateOnly x => r.AppendValue((DateOnly?)x),
                        _ => throw new InvalidOperationException(),
                    };
                }

                r.EndRow();
            }
        }

        var select = "id, " + string.Join(", ", expressions) + " FROM t";
        using var query = duck.CreateCommand();
        query.CommandText = "SELECT " + select;
        using var reader = query.ExecuteReader();
        var expected = new List<string>();
        while (reader.Read())
        {
            expected.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        expected.Sort(StringComparer.Ordinal);

        var program = SqlProgram.Compile([Ddl, "CREATE VIEW v AS SELECT " + select], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
        program.Inputs["t"].Push(rows.Select(r => (r.Select(v => v is DateOnly d ? (object?)new Date32(d.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber) : v).ToArray(), 1L)));
        program.Step();
        var actual = program.Outputs["v"].CurrentView
            .Select(kv => string.Join("|", Enumerable.Range(0, kv.Key.Count).Select(i => kv.Key[i] switch
            {
                null => "NULL",
                bool b => b ? "True" : "False",
                var x => Convert.ToString(x, CultureInfo.InvariantCulture),
            })))
            .ToList();
        actual.Sort(StringComparer.Ordinal);
        Same([.. expected], [.. actual]);
    }

    // ---- UBIGINT, the type of DuckDB's hash, and STRING ----

    /// <summary>A CAST to UBIGINT (a HUGEINT in DbspNet) gives DuckDB's value or fails with DuckDB's message (its
    /// <c>Conversion Error: </c> left off, and the <c> when casting from source column x</c> it adds to a column's), on
    /// the structural path (a program) and the typed one (a query over a table of one row, the value a column); STRING
    /// is VARCHAR.</summary>
    [Theory]
    [InlineData("CAST(-1 AS UBIGINT)", "INTEGER", "-1")]
    [InlineData("CAST(-1 AS UBIGINT)", "BIGINT", "-1")]
    [InlineData("CAST(-1 AS UBIGINT)", "HUGEINT", "-1")]
    [InlineData("CAST(18446744073709551615 AS UBIGINT)", "HUGEINT", "18446744073709551615")]
    [InlineData("CAST(18446744073709551616 AS UBIGINT)", "HUGEINT", "18446744073709551616")]
    [InlineData("CAST(-1.5 AS UBIGINT)", "DECIMAL(2,1)", "-1.5")]
    [InlineData("CAST(-0.4 AS UBIGINT)", "DECIMAL(2,1)", "-0.4")]
    [InlineData("CAST(12 AS UBIGINT)", "INTEGER", "12")]
    [InlineData("TRY_CAST(-1 AS UBIGINT)", "INTEGER", "-1")]
    [InlineData("CAST(hash(7) AS UBIGINT) // 2", "INTEGER", "7")]
    [InlineData("CAST(42 AS STRING)", "INTEGER", "42")]
    [InlineData("CAST(-2.5 AS string) || 'x'", "DOUBLE", "-2.5")]
    public void UbigintAndString_AreDuckDbs(string expression, string type, string value)
    {
        string Expected()
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            using var cmd = duck.CreateCommand();
            cmd.CommandText = $"SELECT {Over(expression, "x")} FROM (SELECT CAST({value} AS {type}) AS x)";
            try
            {
                return "value " + Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            catch (DuckDBException e)
            {
                // The first line: DuckDB adds the query's text below.
                return "error " + e.Message.Split('\n')[0].Replace("Conversion Error: ", "", StringComparison.Ordinal)
                    .Replace(" when casting from source column x", "", StringComparison.Ordinal);
            }
        }

        // The literal replaced by a column, so the cast is not of a constant.
        static string Over(string e, string column) => e.Replace("CAST(" + Literal(e), "CAST(" + column, StringComparison.Ordinal);

        var expected = Expected();
        string[] ddl = [$"CREATE TABLE t (x {type})", $"CREATE VIEW v AS SELECT {Over(expression, "x")} AS r FROM t"];
        object? cell = type switch
        {
            "INTEGER" => int.Parse(value, CultureInfo.InvariantCulture),
            "BIGINT" => long.Parse(value, CultureInfo.InvariantCulture),
            "HUGEINT" => Int128.Parse(value, CultureInfo.InvariantCulture),
            "DOUBLE" => double.Parse(value, CultureInfo.InvariantCulture),
            _ => value, // a DECIMAL's text
        };

        string Run(Func<(Action<object?> Insert, Action Step, Func<object?> Value)> engine)
        {
            try
            {
                var (insert, step, read) = engine();
                insert(cell);
                step();
                return "value " + Convert.ToString(read(), CultureInfo.InvariantCulture);
            }
            catch (OverflowException e)
            {
                return "error " + e.Message;
            }
        }

        Assert.Equal(expected, Run(() =>
        {
            var p = SqlProgram.Compile(ddl, new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb);
            return (x => p.Inputs["t"].Insert(x), p.Step, () => Assert.Single(p.Outputs["v"].CurrentView).Key[0]);
        }));
        var plan = SqlProgram.Resolve(ddl, new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb).Views.Single().Query;
        Assert.Equal(expected, Run(() =>
        {
            var q = PlanToCircuit.Compile(plan);
            return (x => q.Table("t").Insert(x), q.Step, () => Assert.Single(q.Current).Key[0]);
        }));
    }

    private static string Literal(string expression)
    {
        var start = expression.IndexOf("CAST(", StringComparison.Ordinal) + 5;
        return expression[start..expression.IndexOf(" AS ", start, StringComparison.Ordinal)];
    }

    /// <summary>Equal rows, a difference shown by its row and column.</summary>
    private static void Same(string[] expected, string[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var r = 0; r < expected.Length; r++)
        {
            var e = expected[r].Split('|');
            var a = actual[r].Split('|');
            Assert.Equal(e.Length, a.Length);
            for (var c = 0; c < e.Length; c++)
            {
                Assert.True(e[c] == a[c], $"row {r}, column {c}: DuckDB {e[c]}, DbspNet {a[c]} (row {expected[r]})");
            }
        }
    }
}
