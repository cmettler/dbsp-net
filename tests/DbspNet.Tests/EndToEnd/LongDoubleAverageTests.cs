// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Clast.DatabaseDecimal.Values;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// <see cref="LongDoubleAverage"/>, DuckDB's AVG over a 128-bit state at a <c>long double</c> of p bits, and
/// <see cref="PlatformAverages"/>, the acceptance of DuckDB's platform value in the oracle tests (2026-12-21,
/// docs/design-hugeint.md).
/// </summary>
public class LongDoubleAverageTests
{
    /// <summary>
    /// The 30 AVGs upstream's CI (2026-12-21) found differing, each cell's state read off the rows its failure message
    /// shows: the width DuckDB ran with (64 on Linux x86-64, 113 on Linux AArch64), the DECIMAL's scale, the argument's
    /// values in the cell's group, DuckDB's value and DbspNet's.
    /// </summary>
    public static TheoryData<string, int, int, string[], string, string> CiFailures => new()
    {
        { "x64 windows", 64, 5, ["964851007360079.90968", "964851007360079.90968"], "964851007360079.9", "964851007360080" },
        { "x64 a-cross-join", 64, 5, ["964851007360079.90968"], "964851007360079.9", "964851007360080" },
        { "x64 not-exists-beside-a-selection", 64, 5, ["54786661333492437658.59131"], "5.478666133349244E+19", "5.478666133349243E+19" },
        { "x64 filtered-means", 64, 4, ["545740981.7235", "24358470720997.1492"], "12179508230989.436", "12179508230989.438" },
        { "x64 left-join", 64, 5, ["211442382963.15711", "211442382963.15711"], "211442382963.1571", "211442382963.15714" },
        { "x64 grouped-means-of-e", 64, 10, ["60388406.8735945395", "0.0967997981"], "30194203.485197168", "30194203.48519717" },
        { "x64 a-filter-above-a-select-lists-count", 64, 5, ["2187291383780.99280"], "2187291383780.993", "2187291383780.9927" },
        { "x64 grouped-means-of-c", 64, 4, ["577777.7249", "99999999999999.9999"], "50000000288888.86", "50000000288888.87" },
        { "x64 cast-arguments", 64, 8, ["99999999999999.9999", "99999999999999.9999", "-7.8479"], "66666666666664.05", "66666666666664.055" },
        { "x64 averages-and-extremes", 64, 0, ["18446744073709553664", "1152921573326323713"], "9.799832823517938E+18", "9.79983282351794E+18" },
        { "x64 a-filter-above-a-select-lists-exists", 64, 5, ["0.00279", "0.00279", "728352229695173436.58714", "678376596785117155988.34621"],
            "1.6977623725370307E+20", "1.697762372537031E+20" },
        { "x64 a-correlated-max-beside-a-selection", 64, 5, ["8919214692311696.27263"], "8919214692311696", "8919214692311697" },
        { "x64 correlated-subquery", 64, 4, ["6543600810909.9916"], "6543600810909.991", "6543600810909.992" },
        { "x64 lists", 64, 5, ["5292340016593.88324"], "5292340016593.883", "5292340016593.884" },
        { "x64 the-native-mean-near-the-range", 64, 0,
            ["3550285827194504409624910626820900", "60738148587500372015534551441491796502", "60738148587500372015534551441491796502"],
            "4.049328248694265E+37", "4.0493282486942644E+37" },
        { "arm64 a-filter-above-a-select-lists-count", 113, 5, ["0.71806", "0.71806", "698031343796.48415"], "232677114599.30676", "232677114599.30673" },
        { "arm64 left-join", 113, 5, ["0.00025", "0.00025", "0.00025", "964851007360079.90968", "964851007360079.90968"], "385940402944031.94", "385940402944032" },
        { "arm64 a-cross-join", 113, 5, ["571332481677.98918"], "571332481677.9891", "571332481677.9893" },
        { "arm64 the-native-mean-near-the-range", 113, 0, ["294746645059823319", "294746645059823319", "11638631432"], "1.9649776725275936E+17", "1.9649776725275933E+17" },
        { "arm64 grouped-means-of-c", 113, 4, ["7192627196190.8482"], "7192627196190.849", "7192627196190.848" },
        { "arm64 filtered-means", 113, 4, ["20.9119", "99999999999999.9999"], "50000000000010.45", "50000000000010.46" },
        { "arm64 a-filter-above-a-select-lists-exists", 113, 5, ["298.34203", "183.20174", "7836320026280223.20732", "4720327.44924"],
            "1959080007750258", "1959080007750258.2" },
        { "arm64 averages-and-extremes", 113, 0, ["1152921573326323713", "1152921573326323713", "18446744073709553664"], "6.917529073454067E+18", "6.917529073454068E+18" },
        { "arm64 not-exists-beside-a-selection", 113, 5, ["964851007360079.90968", "964851007360079.90968"], "964851007360079.9", "964851007360080" },
        { "arm64 correlated-subquery", 113, 4, ["-4732355980056.5602"], "-4732355980056.561", "-4732355980056.56" },
        { "arm64 windows", 113, 5, ["-9999999999999999999999.99999", "-53440456224591.30582", "217315.19138"], "-3.333333351146819E+21", "-3.3333333511468184E+21" },
        { "arm64 cast-arguments", 113, 8, ["-78237180973.8614"], "-78237180973.8614", "-78237180973.86139" },
        { "arm64 grouped-means-of-e", 113, 10, ["-9770.8664051288", "-3332161942874073.0688364348", "5444392557981461.4240530092"],
            "704076871699205.9", "704076871699205.8" },
        { "arm64 a-correlated-max-beside-a-selection", 113, 5, ["-7931678512180678106524.70368", "-715146385418429.43349", "-715146385418429.43349"],
            "-2.643893314157816E+21", "-2.6438933141578166E+21" },
        { "arm64 lists", 113, 5, ["-93645056140112.37371"], "-93645056140112.38", "-93645056140112.36" },
    };

    [Theory]
    [MemberData(nameof(CiFailures))]
    public void TheCiFailures_AreDuckDbsLongDoubleSteps_AndDbspNetsAre53Bits(string name, int precision, int scale, string[] values, string duckDb, string dbspNet)
    {
        var sum = values.Aggregate(BigInteger.Zero, (acc, v) => acc + LongDoubleAverage.Mantissa(v, scale));
        Assert.True(Bits(LongDoubleAverage.Mean(sum, values.Length, scale, precision)) == Bits(Parse(duckDb)), $"{name}: DuckDB's {duckDb}");
        Assert.True(Bits(LongDoubleAverage.Mean(sum, values.Length, scale, 53)) == Bits(Parse(dbspNet)), $"{name}: DbspNet's {dbspNet}");
    }

    /// <summary>The three widths give three DOUBLEs only where the 53-bit divisor rounds (DECIMAL(38,30)); and each of
    /// the calibration's means tells the widths apart as its summary says.</summary>
    [Fact]
    public void TheCalibrationsMeans_TellTheWidthsApart()
    {
        var results = LongDoubleAverage.CalibrationCases.Select(c =>
            LongDoubleAverage.Precisions.Select(p => LongDoubleAverage.Mean(
                c.Values.Aggregate(BigInteger.Zero, (acc, v) => acc + LongDoubleAverage.Mantissa(v, c.Scale)), c.Values.Length, c.Scale, p)).ToArray()).ToList();
        Assert.All(results.Take(2), r => Assert.Equal(3, r.Distinct().Count()));
        Assert.True(results[2][1] != results[2][0] && results[2][0] == results[2][2], "HUGEINT: 64 apart from 53 and 113");
        Assert.True(results[3][0] != results[3][1] && results[3][1] == results[3][2], "DECIMAL(27,5): 53 apart from 64 and 113");
        Assert.True(results[4][0] != results[4][1] && results[4][1] == results[4][2], "BIGINT: 53 apart from 64 and 113");
        Assert.Single(results[5].Distinct());
    }

    [Theory]
    [InlineData(53)]
    [InlineData(64)]
    [InlineData(113)]
    public void Calibrate_FindsTheWidthThatGivesEveryMean(int precision)
    {
        var k = 0;
        var found = LongDoubleAverage.Calibrate(_ =>
        {
            var (_, scale, values) = LongDoubleAverage.CalibrationCases[k++];
            return LongDoubleAverage.Mean(values.Aggregate(BigInteger.Zero, (acc, v) => acc + LongDoubleAverage.Mantissa(v, scale)), values.Length, scale, precision);
        });
        Assert.Equal(precision, found);
    }

    [Fact]
    public void Calibrate_FailsLoudly_WhereNoWidthGivesDuckDbsMeans()
    {
        var e = Assert.Throws<InvalidOperationException>(() => LongDoubleAverage.Calibrate(_ => 1.0));
        Assert.Contains("matches no long double width", e.Message, StringComparison.Ordinal);
    }

    /// <summary>The DuckDB the tests run against: one width reproduces all its means (else the calibration throws), and
    /// it is the platform's: a double on Windows (so nothing is accepted there) and Apple's arm64, x87's 64 bits on
    /// x86-64 Linux and macOS, quad's 113 on AArch64 Linux.</summary>
    [Fact]
    public void TheCalibration_GivesThisPlatformsLongDouble()
    {
        var p = LongDoubleAverage.PlatformPrecision;
        Assert.Contains(p, LongDoubleAverage.Precisions);
        var arch = RuntimeInformation.OSArchitecture;
        int? expected =
            OperatingSystem.IsWindows() ? 53
            : OperatingSystem.IsMacOS() ? (arch == Architecture.Arm64 ? 53 : arch == Architecture.X64 ? 64 : null)
            : OperatingSystem.IsLinux() ? (arch == Architecture.X64 ? 64 : arch == Architecture.Arm64 ? 113 : null)
            : null;
        if (expected is { } width)
        {
            Assert.Equal(width, p);
        }
    }

    /// <summary>DbspNet's AVG over a 128-bit state, under DuckDB's dialect, is the 53-bit mean of its exact state, for
    /// every argument type with such a state: random groups of values near each type's ends.</summary>
    [Theory]
    [InlineData("INTEGER", 0)]
    [InlineData("BIGINT", 0)]
    [InlineData("HUGEINT", 0)]
    [InlineData("DECIMAL(9,3)", 3)]
    [InlineData("DECIMAL(18,4)", 4)]
    [InlineData("DECIMAL(27,5)", 5)]
    [InlineData("DECIMAL(38,10)", 10)]
    [InlineData("DECIMAL(38,30)", 30)]
    public void DbspNetsMean_IsThe53BitMean(string type, int scale)
    {
        var plan = SqlProgram.Resolve(
                [$"CREATE TABLE t (g INT NOT NULL, x {type})", "CREATE VIEW v AS SELECT g, AVG(x) AS m FROM t GROUP BY g"],
                new HashSet<string>(["v"]),
                dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var q = PlanToCircuit.Compile(plan);
        var rng = new Random(20261221 + scale + type.Length);
        var groups = new Dictionary<int, List<BigInteger>>();
        var rows = new List<(object?[] Row, long Weight)>();
        for (var g = 0; g < 300; g++)
        {
            var values = Enumerable.Range(0, rng.Next(1, 7)).Select(_ => RandomValue(rng, type)).ToList();
            groups[g] = values;
            rows.AddRange(values.Select(v => ((object?[])[g, Box(v, type)], 1L)));
        }

        q.Table("t").Push(rows);
        q.Step();
        var means = new Dictionary<int, double>();
        foreach (var (row, weight) in q.Current)
        {
            Assert.Equal(1, weight.Value);
            means.Add((int)row[0]!, (double)row[1]!);
        }

        Assert.Equal(groups.Count, means.Count);
        foreach (var (g, values) in groups)
        {
            var sum = values.Aggregate(BigInteger.Zero, (acc, v) => acc + v);
            var expected = LongDoubleAverage.Mean(sum, values.Count, scale, 53);
            Assert.True(Bits(means[g]) == Bits(expected), $"{type}, group {g} ({string.Join(", ", values)}): {Show(means[g])}, not {Show(expected)}");
        }
    }

    /// <summary>A value of <paramref name="type"/> (a DECIMAL's mantissa) of a random size up to its type's end, of
    /// either sign; six of them sum within the 128-bit range (a DECIMAL(38, s) up to 10^37).</summary>
    private static BigInteger RandomValue(Random rng, string type)
    {
        var magnitude = type switch
        {
            "INTEGER" => Below(rng, BigInteger.One << rng.Next(1, 32)),
            "BIGINT" => rng.Next(3) == 0 ? long.MaxValue - rng.NextInt64(1 << 20) : Below(rng, BigInteger.One << rng.Next(1, 64)),
            "HUGEINT" => Below(rng, BigInteger.One << rng.Next(1, 125)),
            _ when rng.Next(8) == 0 => BigInteger.Pow(10, Digits(type)) - 1,
            _ => Below(rng, BigInteger.Pow(10, rng.Next(1, Digits(type) + 1))),
        };
        return rng.Next(2) == 0 ? magnitude : -magnitude;

        static int Digits(string decimalType) =>
            Math.Min(37, int.Parse(decimalType["DECIMAL(".Length..decimalType.IndexOf(',', StringComparison.Ordinal)], CultureInfo.InvariantCulture));
    }

    private static BigInteger Below(Random rng, BigInteger bound)
    {
        var bytes = new byte[bound.GetByteCount() + 8];
        rng.NextBytes(bytes);
        bytes[^1] = 0;
        return new BigInteger(bytes) % bound;
    }

    private static object Box(BigInteger value, string type) => type switch
    {
        "INTEGER" => (int)value,
        "BIGINT" => (long)value,
        "HUGEINT" => (Int128)value,
        _ => new Decimal128((Int128)value),
    };

    /// <summary>The states DuckDB gives for the forms of AVG the oracle tests use, each with the exact sum of its
    /// mantissas, its count and its argument's type; and DuckDB's own AVG is the emulation's at this platform's width
    /// for each.</summary>
    [Fact]
    public void TheStateQuery_ReadsEachFormOfAvg_AndDuckDbsMeansAreTheEmulations()
    {
        using var duck = Open(
            "CREATE TABLE t (g INT NOT NULL, b DECIMAL(9,3), h HUGEINT, f DECIMAL(27,5))",
            "INSERT INTO t VALUES (1, 1.500, 7, 964851007360079.90968), (1, -0.250, -3, 964851007360079.90968), (1, 1.500, NULL, 0.00001), " +
            "(2, NULL, 5, NULL)");
        const string sql = "SELECT g, AVG(b) AS ab, AVG(h) FILTER (WHERE h > 0) AS ah, mean(DISTINCT b) AS db, list_avg(LIST(b)) AS lb, " +
                           "list_aggregate(LIST(h), 'mean') AS lh, AVG(f) AS af FROM t GROUP BY g";
        var states = Query(duck, PlatformAverages.StateSql(sql)!);
        Assert.Equal(
            new Dictionary<string, long>
            {
                ["1|avgstate:DECIMAL(9,3):2750:3|avgstate:HUGEINT:7:1|avgstate:DECIMAL(9,3):1250:2|avgstate:DECIMAL(9,3)[]:2750:3|avgstate:HUGEINT[]:4:2" +
                    "|avgstate:DECIMAL(27,5):192970201472015981937:3"] = 1,
                ["2|NULL|avgstate:HUGEINT:5:1|NULL|NULL|avgstate:HUGEINT[]:5:1|NULL"] = 1,
            },
            states);

        // A window's, and a correlated subquery's.
        Assert.Equal(
            new Dictionary<string, long> { ["1|avgstate:DECIMAL(27,5):192970201472015981937:3"] = 3, ["2|NULL"] = 1 },
            Query(duck, PlatformAverages.StateSql("SELECT g, AVG(f) OVER (PARTITION BY g) FROM t")!));
        Assert.Equal(
            new Dictionary<string, long> { ["1|avgstate:DECIMAL(9,3):2750:3"] = 1, ["2|NULL"] = 1 },
            Query(duck, PlatformAverages.StateSql("SELECT o.g, (SELECT AVG(i.b) FROM t i WHERE i.g = o.g) FROM (SELECT DISTINCT g FROM t) o")!));

        // DuckDB's means are the emulation's at the width the calibration found, here as on every platform.
        var means = Query(duck, sql).Keys.Single(k => k.StartsWith("1|", StringComparison.Ordinal)).Split('|');
        var stateCells = states.Keys.Single(k => k.StartsWith("1|", StringComparison.Ordinal)).Split('|');
        for (var j = 1; j < means.Length; j++)
        {
            var parts = stateCells[j][PlatformAverages.Marker.Length..].Split(':');
            var expected = LongDoubleAverage.Mean(
                BigInteger.Parse(parts[1], CultureInfo.InvariantCulture), BigInteger.Parse(parts[2], CultureInfo.InvariantCulture),
                PlatformAverages.HugeintStateScale(parts[0])!.Value, LongDoubleAverage.PlatformPrecision);
            Assert.True(Bits(Parse(means[j])) == Bits(expected), $"column {j}: DuckDB {means[j]}, the emulation {Show(expected)}");
        }
    }

    [Theory]
    [InlineData("SELECT SUM(x), 'AVG(x)', \"avg(\" FROM t")]
    [InlineData("SELECT t.avg FROM t")]
    [InlineData("SELECT favg(x), AVG(x ORDER BY y), AVG(x, y) FROM t")]
    public void TheStateQuery_LeavesWhatIsNoAvgOfOneArgument(string sql) => Assert.Null(PlatformAverages.StateSql(sql));

    [Fact]
    public void TheStateQuery_KeepsAnAvgsClausesAndTheRestOfTheText()
    {
        var state = PlatformAverages.StateSql("SELECT g, Avg( DISTINCT c ) FILTER (WHERE c > ')') OVER w AS x, 'avg(' FROM t WINDOW w AS (PARTITION BY g)");
        Assert.Equal(
            "SELECT g, ('avgstate:' || MIN(typeof(c)) FILTER (WHERE c > ')') OVER w || ':' || " +
            "CAST(SUM(DISTINCT TRY_CAST(replace(CAST((c) AS VARCHAR), '.', '') AS HUGEINT)) FILTER (WHERE c > ')') OVER w AS VARCHAR) || ':' || " +
            "CAST(COUNT(DISTINCT c) FILTER (WHERE c > ')') OVER w AS VARCHAR)) AS x, 'avg(' FROM t WINDOW w AS (PARTITION BY g)",
            state);
    }

    [Theory]
    [InlineData("INTEGER", 0)]
    [InlineData("BIGINT", 0)]
    [InlineData("HUGEINT", 0)]
    [InlineData("DECIMAL(5,2)", 2)]
    [InlineData("DECIMAL(38,30)", 30)]
    [InlineData("DECIMAL(27,5)[]", 5)]
    [InlineData("DECIMAL(4,2)", null)]
    [InlineData("SMALLINT", null)]
    [InlineData("DOUBLE", null)]
    [InlineData("UBIGINT", null)]
    public void OnlyAvgsOverA128BitStateAreRead(string type, int? scale) => Assert.Equal(scale, PlatformAverages.HugeintStateScale(type));

    /// <summary>HugeintDuckDbTests' failure on Linux x86-64 (seed 3NXvgk1Dxzk5, step 2): DuckDB's x87 mean of an AVG of
    /// a HUGEINT with FILTER beside AVGs of an INTEGER and a BIGINT is accepted at 64 bits, and at no other width; a
    /// value an ulp off, or another cell differing, is not.</summary>
    [Fact]
    public void Acceptance_OfTheHugeintFailure()
    {
        using var duck = Open(
            "CREATE TABLE t (g INT NOT NULL, i INT, b BIGINT, h HUGEINT)",
            "INSERT INTO t VALUES (1, 7, 4611686018427387904, 0), (1, 7, 4611686018427387904, 0), (0, -2147483647, -4611686018427387904, 18446744073709553664), " +
            "(0, 2147483647, 0, 1152921573326323713)");
        const string sql = "SELECT g, AVG(i), AVG(b), AVG(h) FILTER (WHERE h >= 0), MIN(h), MAX(h), MIN(b), MAX(i), COUNT(DISTINCT h) FROM t GROUP BY g";
        var states = Query(duck, PlatformAverages.StateSql(sql)!);
        var linux = Rows(
            "0|0|-2.305843009213694E+18|9.799832823517938E+18|1152921573326323713|18446744073709553664|-4611686018427387904|2147483647|2",
            "1|7|4.611686018427388E+18|0|0|0|4611686018427387904|7|1");
        var ours = Rows(
            "0|0|-2.305843009213694E+18|9.79983282351794E+18|1152921573326323713|18446744073709553664|-4611686018427387904|2147483647|2",
            "1|7|4.611686018427388E+18|0|0|0|4611686018427387904|7|1");
        // The DuckDB the tests run gives its platform's: Linux x86-64's, or (a double, or the same at 113 bits) ours.
        Assert.Equal(LongDoubleAverage.PlatformPrecision == 64 ? linux : ours, Query(duck, sql));

        Assert.True(PlatformAverages.Accepts(linux, ours, states, 9, 64, out var why), why);
        Assert.False(PlatformAverages.Accepts(linux, ours, states, 9, 113, out _));
        Assert.False(PlatformAverages.Accepts(linux, ours, states, 9, 53, out _));

        var anUlpOff = Rows(
            "0|0|-2.305843009213694E+18|9.799832823517942E+18|1152921573326323713|18446744073709553664|-4611686018427387904|2147483647|2",
            "1|7|4.611686018427388E+18|0|0|0|4611686018427387904|7|1");
        Assert.False(PlatformAverages.Accepts(linux, anUlpOff, states, 9, 64, out why));
        Assert.Contains("53-bit and the 64-bit", why, StringComparison.Ordinal);

        var anotherCell = Rows(
            "0|0|-2.305843009213694E+18|9.79983282351794E+18|1152921573326323713|18446744073709553664|-4611686018427387904|2147483646|2",
            "1|7|4.611686018427388E+18|0|0|0|4611686018427387904|7|1");
        Assert.False(PlatformAverages.Accepts(linux, anotherCell, states, 9, 64, out why));
        Assert.Contains("more than AVGs", why, StringComparison.Ordinal);
    }

    /// <summary>DecimalAggregatesDuckDbTests' "windows" failure on Linux x86-64 (seed 62wgkgj4X11O, step 0): a window's
    /// AVG of a DECIMAL(27,5) on two equal rows; beside it a window's AVG of a DECIMAL(4,2), whose state is no 128-bit one,
    /// so a difference there is never accepted.</summary>
    [Fact]
    public void Acceptance_OfTheWindowFailure()
    {
        using var duck = Open(
            "CREATE TABLE t (g INT NOT NULL, a DECIMAL(4,2) NOT NULL, b DECIMAL(9,3), c DECIMAL(18,4), d DECIMAL(38,0), e DECIMAL(38,10), f DECIMAL(27,5) NOT NULL)",
            "INSERT INTO t VALUES (1, -39.38, -89.636, -419768731886.1649, NULL, -4.9470816509, 964851007360079.90968), " +
            "(1, -39.38, -89.636, -419768731886.1649, NULL, -4.9470816509, 964851007360079.90968), " +
            "(2, 3.90, -999999.999, -0.0002, 4730947810608, -99999999999999999999999999.9999999999, 4125.51031)");
        const string sql = "SELECT g, a, SUM(b) OVER (PARTITION BY g) AS sb, AVG(c) OVER (PARTITION BY g) AS ac, AVG(f) OVER (PARTITION BY g) AS af, " +
                           "SUM(e) OVER (ORDER BY g) AS se, AVG(a) OVER (ORDER BY g) AS aa FROM t";
        var states = Query(duck, $"SELECT CAST(COLUMNS(*) AS VARCHAR) FROM ({PlatformAverages.StateSql(sql)}) AS q");
        var linux = new Dictionary<string, long>
        {
            ["1|-39.38|-179.272|-419768731886.1649|964851007360079.9|-9.8941633018|-39.38"] = 2,
            ["2|3.90|-999999.999|-0.0002|4125.51031|-100000000000000000000000009.8941633017|-24.953333333333333"] = 1,
        };
        var ours = new Dictionary<string, long>
        {
            ["1|-39.38|-179.272|-419768731886.1649|964851007360080|-9.8941633018|-39.38"] = 2,
            ["2|3.90|-999999.999|-0.0002|4125.51031|-100000000000000000000000009.8941633017|-24.953333333333333"] = 1,
        };
        Assert.True(PlatformAverages.Accepts(linux, ours, states, 7, 64, out var why), why);
        Assert.False(PlatformAverages.Accepts(linux, ours, states, 7, 53, out _));

        // A copy fewer is a difference of counts, not of a mean.
        var aCopyFewer = new Dictionary<string, long>
        {
            ["1|-39.38|-179.272|-419768731886.1649|964851007360080|-9.8941633018|-39.38"] = 1,
            ["2|3.90|-999999.999|-0.0002|4125.51031|-100000000000000000000000009.8941633017|-24.953333333333333"] = 1,
        };
        Assert.False(PlatformAverages.Accepts(linux, aCopyFewer, states, 7, 64, out var why2));
        Assert.Contains("more than AVGs", why2, StringComparison.Ordinal);

        // The DECIMAL(4,2)'s mean is a double's everywhere: never accepted.
        var otherSmallMean = new Dictionary<string, long>
        {
            ["1|-39.38|-179.272|-419768731886.1649|964851007360080|-9.8941633018|-39.38"] = 2,
            ["2|3.90|-999999.999|-0.0002|4125.51031|-100000000000000000000000009.8941633017|-24.95333333333334"] = 1,
        };
        Assert.False(PlatformAverages.Accepts(linux, otherSmallMean, states, 7, 64, out _));
    }

    private static DuckDBConnection Open(params string[] statements)
    {
        var duck = new DuckDBConnection("Data Source=:memory:");
        duck.Open();
        foreach (var statement in statements)
        {
            using var cmd = duck.CreateCommand();
            cmd.CommandText = statement;
            cmd.ExecuteNonQuery();
        }

        return duck;
    }

    /// <summary>A query's rows, cells joined by <c>|</c>: integers by their digits, a DOUBLE by its shortest round trip,
    /// text as it is.</summary>
    private static Dictionary<string, long> Query(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var key = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : reader.GetValue(i) switch
            {
                double d => Show(d),
                var v => Convert.ToString(v, CultureInfo.InvariantCulture)!,
            }));
            rows[key] = rows.GetValueOrDefault(key) + 1;
        }

        return rows;
    }

    private static Dictionary<string, long> Rows(params string[] keys) => keys.ToDictionary(k => k, _ => 1L, StringComparer.Ordinal);

    private static double Parse(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string Show(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    private static long Bits(double d) => BitConverter.DoubleToInt64Bits(d);
}
