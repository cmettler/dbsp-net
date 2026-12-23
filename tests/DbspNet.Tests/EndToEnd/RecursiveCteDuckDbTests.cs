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
/// the least fixpoint). DuckDB has no <c>WITH MUTUALLY RECURSIVE</c>: a linear mutual recursion is
/// compared with one recursive CTE whose rows carry which relation they belong to.
/// </summary>
[Trait("Category", OracleDepth.Category)]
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
            "named-columns",
            ["edges"],
            "WITH RECURSIVE e(a, b) AS (SELECT src, dst FROM edges WHERE src <> dst), " +
            "r(x, y) AS (SELECT a, b FROM e UNION SELECT r.x, e.b FROM r JOIN e ON r.y = e.a) " +
            "SELECT x, u.n FROM r JOIN (SELECT dst, MAX(src) FROM edges GROUP BY dst) u(n, m) ON r.y = u.n AND r.x <> u.m"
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
        AssertEqualsDuckDb(tables, sql, sql);
    }

    /// <summary>A <c>WITH MUTUALLY RECURSIVE</c> query, and DuckDB's query of the same relation.</summary>
    public static TheoryData<string, string[], string, string> MutualQueries => new()
    {
        {
            "one-binding",
            ["edges"],
            "WITH MUTUALLY RECURSIVE reach (src INT, dst INT) AS (SELECT src, dst FROM edges " +
            "UNION SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) SELECT src, dst FROM reach",
            "WITH RECURSIVE reach AS (SELECT src, dst FROM edges " +
            "UNION SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) SELECT src, dst FROM reach"
        },
        {
            // Paths of odd and of even length.
            "even-odd",
            ["edges"],
            "WITH MUTUALLY RECURSIVE " +
            "odd (src INT, dst INT) AS (SELECT src, dst FROM edges " +
            "UNION SELECT e.src, v.dst FROM edges e JOIN even v ON e.dst = v.src), " +
            "even (src INT, dst INT) AS (SELECT DISTINCT e.src, o.dst FROM edges e JOIN odd o ON e.dst = o.src) " +
            "SELECT src, dst, 1 AS parity FROM odd UNION ALL SELECT src, dst, 0 AS parity FROM even",
            "WITH RECURSIVE u (parity, src, dst) AS (SELECT 1, src, dst FROM edges " +
            "UNION SELECT 1 - u.parity, e.src, u.dst FROM edges e JOIN u ON e.dst = u.src) " +
            "SELECT src, dst, parity FROM u"
        },
        {
            // Walks that alternate an edge and a link, ending in a link.
            "alternating",
            ["edges", "links"],
            "WITH MUTUALLY RECURSIVE " +
            "a (src INT, dst INT) AS (SELECT src, dst FROM edges UNION SELECT b.src, e.dst FROM b JOIN edges e ON b.dst = e.src), " +
            "b (src INT, dst INT) AS (SELECT DISTINCT a.src, l.dst FROM a JOIN links l ON a.dst = l.src) " +
            "SELECT src, dst FROM b",
            "WITH RECURSIVE u (k, src, dst) AS (SELECT 0, src, dst FROM edges " +
            "UNION SELECT 1 - u.k, u.src, x.dst FROM u JOIN " +
            "(SELECT 0 AS k, src, dst FROM links UNION ALL SELECT 1 AS k, src, dst FROM edges) x " +
            "ON u.k = x.k AND u.dst = x.src) " +
            "SELECT src, dst FROM u WHERE k = 1"
        },
    };

    [Theory]
    [MemberData(nameof(MutualQueries))]
    public void MutualRecursion_EqualsDuckDbsRecursionOverTaggedRows(string name, string[] tables, string sql, string duckDbSql)
    {
        _ = name;
        AssertEqualsDuckDb(tables, sql, duckDbSql);
    }

    private static void AssertEqualsDuckDb(string[] tables, string sql, string duckDbSql)
    {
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

            var ours = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (row, weight) in accumulated)
            {
                if (weight.Value != 1)
                {
                    return false;
                }

                ours.Add(string.Join(",", Enumerable.Range(0, row.Count).Select(i => Int(row[i]))));
            }

            return ours.SetEquals(DuckDb(tables, contents, duckDbSql));
        }, iter: OracleDepth.Iterations(60));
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

    private static HashSet<string> DuckDb(string[] tables, Dictionary<string, HashSet<(int, int)>> contents, string sql)
    {
        var duck = DuckDbOracle.Open([.. tables.Select(Ddl)]);
        foreach (var table in tables)
        {
            if (contents[table].Count > 0)
            {
                Execute(duck, $"INSERT INTO {table} VALUES " + string.Join(", ", contents[table].Select(r => $"({r.Item1}, {r.Item2})")));
            }
        }

        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            rows.Add(string.Join(",", Enumerable.Range(0, reader.FieldCount).Select(i => Int(reader.GetValue(i)))));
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
