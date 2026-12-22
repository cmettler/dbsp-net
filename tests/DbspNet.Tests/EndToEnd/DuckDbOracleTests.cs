// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// The oracle tests' DuckDB (<see cref="DuckDbOracle"/>): a reused database starts empty, runs one DuckDB thread, and a
/// table replaced in one INSERT holds what one INSERT per row gives.
/// </summary>
public class DuckDbOracleTests
{
    [Fact]
    public void Open_DropsEveryTableAndView_AnEarlierUseMade()
    {
        var duck = DuckDbOracle.Open("CREATE TABLE a (x INT)", "CREATE TABLE b (y INT)");
        DuckDbOracle.Execute(duck, "CREATE VIEW v AS SELECT x, y FROM a, b");
        DuckDbOracle.Execute(duck, "CREATE TEMP TABLE scratch AS SELECT * FROM a");
        DuckDbOracle.Execute(duck, "INSERT INTO a VALUES (1)");

        var again = DuckDbOracle.Open("CREATE TABLE a (z VARCHAR)");
        Assert.Same(duck, again);
        Assert.Equal(["a"], Strings(again, "SELECT table_name FROM duckdb_tables() WHERE NOT internal"));
        Assert.Empty(Strings(again, "SELECT view_name FROM duckdb_views() WHERE NOT internal"));
        Assert.Empty(Strings(again, "SELECT z FROM a"));
    }

    [Fact]
    public void TheDatabase_RunsOneDuckDbThread() =>
        Assert.Equal(["1"], Strings(DuckDbOracle.Open(), "SELECT current_setting('threads')"));

    [Fact]
    public void AnotherThread_HasADatabaseOfItsOwn()
    {
        var here = DuckDbOracle.Open();
        DuckDBConnection? there = null;
        var thread = new Thread(() => there = DuckDbOracle.Open());
        thread.Start();
        thread.Join();
        Assert.NotNull(there);
        Assert.NotSame(here, there);
    }

    /// <summary>One INSERT of every row, each value spelled as the tests spell them, gives the rows of one INSERT per
    /// row: DuckDB casts each value of an INSERT's VALUES to its column's type, and does not first find a common type
    /// of the VALUES column (which would make the DECIMAL below a DOUBLE first).</summary>
    [Fact]
    public void Replace_GivesTheRowsOfAnInsertPerRow_EachCopy()
    {
        const string Columns = "(i INT, d DECIMAL(38,20), f DOUBLE, s VARCHAR, l INT[], h HUGEINT)";
        string[] rows =
        [
            "1, CAST(0.1 AS DOUBLE), 1, 'a', [1, 2], 170141183460469231731687303715884105727",
            "2.5, 0.12345678901234567891, 2.5, NULL, NULL, -1",
            "'3', '0.5', '1e300', 'b', [], NULL",
            "NULL, 7, CAST(1 AS REAL) / 3, 'c''d', [NULL, 3], 2",
        ];
        int[] copies = [1, 2, 1, 3];
        var duck = DuckDbOracle.Open($"CREATE TABLE one {Columns}", $"CREATE TABLE each {Columns}");
        DuckDbOracle.Replace(duck, "one", rows.Select((r, k) => (r, (long)copies[k])), r => r);
        for (var k = 0; k < rows.Length; k++)
        {
            for (var c = 0; c < copies[k]; c++)
            {
                DuckDbOracle.Execute(duck, $"INSERT INTO each VALUES ({rows[k]})");
            }
        }

        var one = Strings(duck, "SELECT CAST(COLUMNS(*) AS VARCHAR) FROM one ORDER BY ALL");
        Assert.Equal(7, one.Count);
        Assert.Equal(Strings(duck, "SELECT CAST(COLUMNS(*) AS VARCHAR) FROM each ORDER BY ALL"), one);

        // Replacing again drops the earlier rows; an empty bag leaves the table empty.
        DuckDbOracle.Replace(duck, "one", rows.Take(1).Select(r => (r, 2L)), r => r);
        Assert.Equal(2, Strings(duck, "SELECT i FROM one").Count);
        DuckDbOracle.Replace(duck, "one", Array.Empty<(string, long)>(), r => r);
        Assert.Empty(Strings(duck, "SELECT i FROM one"));
    }

    private static List<string> Strings(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i)
                ? "NULL"
                : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return rows;
    }
}
