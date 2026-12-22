// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// The DuckDB side of the oracle tests: one in-memory database per thread, with one DuckDB thread (the tests and
/// their CsCheck samples run in parallel already, as <c>DuckDbReference</c>'s programs do), kept across iterations and
/// tests. Opening a database per iteration and inserting a row per statement was most of these tests' time.
/// </summary>
internal static class DuckDbOracle
{
    [ThreadStatic]
    private static DuckDBConnection? t_connection;

    /// <summary>This thread's DuckDB, holding nothing an earlier use made (every table and view is dropped, temporary
    /// ones too), with <paramref name="ddl"/> run.</summary>
    public static DuckDBConnection Open(params string[] ddl)
    {
        var duck = t_connection ??= Connect();
        foreach (var drop in Objects(duck))
        {
            Execute(duck, drop);
        }

        foreach (var statement in ddl)
        {
            Execute(duck, statement);
        }

        return duck;
    }

    /// <summary>
    /// <paramref name="table"/>'s rows replaced by <paramref name="rows"/>, each <c>Count</c> times, in one INSERT; a row is
    /// written by <paramref name="values"/> as the values of a VALUES row. DuckDB binds an INSERT's VALUES with the
    /// table's column types, so each value is cast to its column as in a one-row INSERT.
    /// </summary>
    public static void Replace<TRow>(DuckDBConnection duck, string table, IEnumerable<(TRow Row, long Count)> rows, Func<TRow, string> values)
    {
        Execute(duck, "DELETE FROM " + table);
        var all = rows.SelectMany(r => Enumerable.Repeat("(" + values(r.Row) + ")", checked((int)r.Count))).ToList();
        if (all.Count > 0)
        {
            Execute(duck, $"INSERT INTO {table} VALUES " + string.Join(", ", all));
        }
    }

    public static void Execute(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static DuckDBConnection Connect()
    {
        var duck = new DuckDBConnection("Data Source=:memory:;threads=1");
        duck.Open();
        return duck;
    }

    /// <summary>A DROP for every view, then every table, the database holds (temporary ones in <c>temp</c>).</summary>
    private static List<string> Objects(DuckDBConnection duck)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText =
            "SELECT 0, 'VIEW', database_name, schema_name, view_name FROM duckdb_views() WHERE NOT internal " +
            "UNION ALL SELECT 1, 'TABLE', database_name, schema_name, table_name FROM duckdb_tables() WHERE NOT internal ORDER BY 1";
        using var reader = cmd.ExecuteReader();
        var drops = new List<string>();
        while (reader.Read())
        {
            drops.Add($"DROP {reader.GetString(1)} IF EXISTS {Quote(reader.GetString(2))}.{Quote(reader.GetString(3))}.{Quote(reader.GetString(4))}");
        }

        return drops;
    }

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
