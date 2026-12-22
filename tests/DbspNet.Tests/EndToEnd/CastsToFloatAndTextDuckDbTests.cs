// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Casts whose results DbspNet now gives as DuckDB 2.0.1 does (docs/design-list-functions.md, "Changes to functions
/// DbspNet had"), against DuckDB 2.0.1 through DuckDB.NET, on random values: a DECIMAL of every width and scale cast to
/// DOUBLE and to REAL, each rounded once (compared bit for bit); a REAL, a TIME and an INTERVAL cast to VARCHAR under
/// <see cref="SqlDialect.DuckDb"/>. Each value is computed on the typed path, the structural one and the batch oracle,
/// which must agree.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class CastsToFloatAndTextDuckDbTests
{
    /// <summary>Random decimals of every precision from 1 to 38, each with a few scales, cast to DOUBLE and REAL.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ADecimal_CastToDoubleOrReal_IsRoundedOnce_AsDuckDbRoundsIt(int seed)
    {
        var random = new Random(seed);
        var expressions = new List<string>();
        for (var p = 1; p <= 38; p++)
        {
            foreach (var s in new[] { 0, random.Next(0, p + 1), p }.Distinct())
            {
                for (var k = 0; k < 4; k++)
                {
                    var digits = random.Next(1, p + 1);
                    var text = string.Concat(Enumerable.Range(0, digits).Select(_ => (char)('0' + random.Next(10)))).TrimStart('0');
                    text = text.Length == 0 ? "0" : text;
                    var literal = (random.Next(3) == 0 ? "-" : "") + (s == 0 ? text : Insert(text, s));
                    expressions.Add($"CAST(CAST('{literal}' AS DECIMAL({p},{s})) AS DOUBLE)");
                    expressions.Add($"CAST(CAST('{literal}' AS DECIMAL({p},{s})) AS REAL)");
                }
            }
        }

        Compare(expressions, bitwise: true);

        // The point before the last s digits, zeros in front where the digits are fewer.
        static string Insert(string digits, int scale)
        {
            var padded = digits.PadLeft(scale + 1, '0');
            return padded[..^scale] + "." + padded[^scale..];
        }
    }

    /// <summary>Decimals just past or short of the midpoint between two REALs, which a DOUBLE cannot tell from the
    /// midpoint: rounded once they go to the nearer REAL; through a DOUBLE they would tie, and go to the even one.</summary>
    [Fact]
    public void ADecimalJustOffAMidpoint_RoundsOnceToTheNearerReal() => Compare(
        [
            "CAST(CAST('1.00000005960464477539062500000001' AS DECIMAL(38,32)) AS REAL)",
            "CAST(CAST('1.00000005960464477539062499999999' AS DECIMAL(38,32)) AS REAL)",
            "CAST(CAST('-1.00000005960464477539062500000001' AS DECIMAL(38,32)) AS REAL)",
            "CAST(CAST('16777217.000000001' AS DECIMAL(38,9)) AS REAL)",
            "CAST(CAST('16777217' AS DECIMAL(38,0)) AS REAL)",
            "CAST(CAST('1.00000005960464477539062500000001' AS DECIMAL(38,32)) AS DOUBLE)",
        ],
        bitwise: true);

    /// <summary>A REAL's text: fmt's digits, the DOUBLE's where its Grisu cannot decide (395609.125); random bit
    /// patterns, subnormals among them.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ARealsText_IsDuckDbs(int seed)
    {
        var random = new Random(seed);
        var expressions = new List<string> { "CAST(CAST(395609.125 AS REAL) AS VARCHAR)", "CAST(CAST(0.1 AS REAL) AS VARCHAR)" };
        while (expressions.Count < 400)
        {
            var bits = (uint)random.NextInt64(0, 1L << 32);
            if (random.Next(6) == 0)
            {
                bits &= 0x807FFFFF; // a subnormal
            }

            var f = BitConverter.UInt32BitsToSingle(bits);
            if (float.IsFinite(f) && f != 0)
            {
                expressions.Add($"CAST(CAST(CAST({((double)f).ToString("R", CultureInfo.InvariantCulture)} AS DOUBLE) AS REAL) AS VARCHAR)");
            }
        }

        Compare(expressions, bitwise: false);
    }

    /// <summary>A TIME's and an INTERVAL's text: random times, differences of timestamps (DuckDB's days and time) and
    /// spans of months.</summary>
    [Fact]
    public void ATimesAndAnIntervalsText_AreDuckDbs()
    {
        var random = new Random(5);
        var expressions = new List<string> { "CAST(INTERVAL '0' DAY AS VARCHAR)", "CAST(INTERVAL '2' DAY AS VARCHAR)", "CAST(INTERVAL '-1' YEAR AS VARCHAR)" };
        for (var k = 0; k < 60; k++)
        {
            var micros = random.NextInt64(0, 86_400_000_000L) / (random.Next(3) == 0 ? 1 : 1_000_000) * (random.Next(3) == 0 ? 1 : 1_000_000);
            expressions.Add($"CAST(TIME '{Time(micros % 86_400_000_000L)}' AS VARCHAR)");
            var a = Timestamp(random);
            var b = Timestamp(random);
            expressions.Add($"CAST(TIMESTAMP '{a}' - TIMESTAMP '{b}' AS VARCHAR)");
            expressions.Add($"CAST(INTERVAL '{random.Next(-30, 31)}' MONTH AS VARCHAR)");
            expressions.Add($"CAST(INTERVAL '{random.Next(-400, 401)}' DAY AS VARCHAR)");
        }

        Compare(expressions, bitwise: false);

        static string Time(long micros) =>
            new TimeOnly(micros * 10).ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

        static string Timestamp(Random random) =>
            new DateTime(2020, 1, 1).AddTicks(random.NextInt64(0, 400L * 86_400_000_000L) * 10).ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);
    }

    /// <summary>Each expression's value on three DbspNet paths, which must agree, and in DuckDB: equal bit for bit
    /// (DOUBLE, REAL) or as text.</summary>
    private static void Compare(IReadOnlyList<string> expressions, bool bitwise)
    {
        foreach (var chunk in expressions.Chunk(100))
        {
            var sql = "SELECT " + string.Join(", ", chunk.Select((e, i) => $"{e} AS c{i}")) + " FROM t";
            var plan = SqlProgram.Resolve(["CREATE TABLE t (k INT NOT NULL)", "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
                .Views.Single(v => v.ViewName == "v").Query;
            var paths = new Dictionary<string, object?[]>(StringComparer.Ordinal);
            foreach (var (name, q) in new[] { ("typed", PlanToCircuit.Compile(plan)), ("structural", PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true })) })
            {
                q.Table("t").Push([(new object?[] { 1 }, 1L)]);
                q.Step();
                paths[name] = Row(q.Current);
            }

            var input = new ZSetBuilder<StructuralRow, Z64>();
            input.Add(new StructuralRow([1]), new Z64(1));
            paths["batch"] = Row(BatchPlanEvaluator.Evaluate(
                plan,
                new BatchEvalContext(new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal) { ["t"] = input.Build() }, new Dictionary<CteRef, ZSet<StructuralRow, Z64>>())));

            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            using var cmd = duck.CreateCommand();
            cmd.CommandText = "CREATE TABLE t (k INT NOT NULL); INSERT INTO t VALUES (1); " + sql;
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            for (var i = 0; i < chunk.Length; i++)
            {
                var expected = Cell(reader.GetValue(i), bitwise);
                foreach (var (name, row) in paths)
                {
                    Assert.True(expected == Cell(row[i], bitwise), $"{chunk[i]} on the {name} path: DuckDB {expected}, DbspNet {Cell(row[i], bitwise)}");
                }
            }
        }
    }

    private static object?[] Row(ZSet<StructuralRow, Z64> rows)
    {
        var (row, weight) = Assert.Single(rows);
        Assert.Equal(1, weight.Value);
        return [.. Enumerable.Range(0, row.Count).Select(i => row[i])];
    }

    /// <summary>A DOUBLE or REAL by its bits, with its digits for the message; text as it is.</summary>
    private static string Cell(object? v, bool bitwise) => v switch
    {
        double d when bitwise => $"{BitConverter.DoubleToInt64Bits(d):X16} ({d.ToString("R", CultureInfo.InvariantCulture)})",
        float f when bitwise => $"{BitConverter.SingleToInt32Bits(f):X8} ({f.ToString("R", CultureInfo.InvariantCulture)})",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "NULL",
    };
}
