// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Recursive CTEs against DuckDB: after random inserts and deletes, the circuit's accumulated
/// output equals what DuckDB computes for the same SQL over the final tables. Only queries on which
/// the meanings agree: <c>UNION</c> (a set in both), a linear step that reads the recursion once and
/// not in a subquery (what standard SQL allows), and a monotone body (DuckDB accumulates its
/// iterations, the nested circuit iterates from the empty relation; on a monotone body both reach
/// the least fixpoint).
/// </summary>
public class RecursiveCteDuckDbTests
{
    public static TheoryData<string, string[], string> Queries => new()
    {
        {
            "closure",
            ["edges"],
            "WITH RECURSIVE reach AS (SELECT src, dst FROM edges " +
            "UNION SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) SELECT src, dst FROM reach"
        },
        {
            "same-generation",
            ["flat", "up", "down"],
            "WITH RECURSIVE sg AS (SELECT src, dst FROM flat " +
            "UNION SELECT u.src, d.dst FROM up u JOIN sg ON u.dst = sg.src JOIN down d ON sg.dst = d.src) " +
            "SELECT src, dst FROM sg"
        },
        {
            "aggregate-beside",
            ["edges"],
            "WITH RECURSIVE far AS (SELECT src, dst FROM edges " +
            "UNION SELECT f.src, m.dst FROM far f JOIN (SELECT src, MAX(dst) AS dst FROM edges GROUP BY src) m " +
            "ON f.dst = m.src) SELECT src, dst FROM far"
        },
        {
            "not-exists-on-an-input",
            ["starts", "edges", "blocked"],
            "WITH RECURSIVE r AS (SELECT src AS n, src AS m FROM starts " +
            "UNION SELECT e.dst, r.m FROM r JOIN edges e ON r.n = e.src " +
            "WHERE NOT EXISTS (SELECT 1 FROM blocked b WHERE b.src = e.dst)) SELECT n, m FROM r"
        },
        {
            "ordinary-cte-beside",
            ["edges"],
            "WITH RECURSIVE e AS (SELECT src, dst FROM edges WHERE src <> dst), " +
            "r AS (SELECT src, dst FROM e UNION SELECT r.src, e.dst FROM r JOIN e ON r.dst = e.src) " +
            "SELECT src, dst FROM r"
        },
        {
            "outer-aggregate",
            ["edges"],
            "WITH RECURSIVE reach AS (SELECT src, dst FROM edges " +
            "UNION SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, COUNT(*) AS dst FROM reach GROUP BY src"
        },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void MonotoneRecursion_EqualsDuckDb(string name, string[] tables, string sql)
    {
        _ = name;
        var genOp = Gen.Select(Gen.Int[0, tables.Length - 1], Gen.Int[0, 5], Gen.Int[0, 5], Gen.Int[0, 4].Select(n => n < 3));
        genOp.Array[0, 8].Array[1, 6].Sample(plan =>
        {
            var resolver = new Resolver(new Catalog());
            foreach (var table in tables)
            {
                resolver.Resolve(Parser.ParseStatement(Ddl(table)));
            }

            var q = PlanToCircuit.Compile(((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query);
            var contents = tables.ToDictionary(t => t, _ => new HashSet<(int, int)>(), StringComparer.Ordinal);
            var accumulated = ZSet<StructuralRow, Z64>.Empty;
            foreach (var step in plan)
            {
                foreach (var (t, src, dst, insert) in step)
                {
                    if (insert ? contents[tables[t]].Add((src, dst)) : contents[tables[t]].Remove((src, dst)))
                    {
                        if (insert)
                        {
                            q.Table(tables[t]).Insert(src, dst);
                        }
                        else
                        {
                            q.Table(tables[t]).Delete(src, dst);
                        }
                    }
                }

                q.Step();
                accumulated += q.Current;
            }

            var ours = new HashSet<(int, int)>();
            foreach (var (row, weight) in accumulated)
            {
                if (weight.Value != 1)
                {
                    return false;
                }

                ours.Add((Int(row[0]), Int(row[1])));
            }

            return ours.SetEquals(DuckDb(tables, contents, sql));
        }, iter: 60);
    }

    [Fact]
    public void TheReferenceIsDuckDb2()
    {
        using var duck = new DuckDBConnection("Data Source=:memory:");
        duck.Open();
        using var cmd = duck.CreateCommand();
        cmd.CommandText = "SELECT version()";
        Assert.StartsWith("v2.", (string)cmd.ExecuteScalar()!, StringComparison.Ordinal);
    }

    private static int Int(object? value) => Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);

    private static string Ddl(string table) => $"CREATE TABLE {table} (src INT NOT NULL, dst INT NOT NULL)";

    private static HashSet<(int, int)> DuckDb(string[] tables, Dictionary<string, HashSet<(int, int)>> contents, string sql)
    {
        using var duck = new DuckDBConnection("Data Source=:memory:");
        duck.Open();
        foreach (var table in tables)
        {
            Execute(duck, Ddl(table));
            if (contents[table].Count > 0)
            {
                Execute(duck, $"INSERT INTO {table} VALUES " + string.Join(", ", contents[table].Select(r => $"({r.Item1}, {r.Item2})")));
            }
        }

        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new HashSet<(int, int)>();
        while (reader.Read())
        {
            rows.Add((Int(reader.GetValue(0)), Int(reader.GetValue(1))));
        }

        return rows;
    }

    private static void Execute(DuckDBConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
