// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// An equality in a WHERE as the key of a join without one (<c>FROM a, b WHERE a.x = b.y</c>; docs/skipped.md, comma
/// joins), against DuckDB 2.0.1: after every step of random changes every compile path and the batch oracle, which
/// evaluates the plan as written, all pairs under a filter, equal DuckDB's rows. And over each type whose equality is not
/// its representation's, a key pairs the rows that <c>=</c> does.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class WhereJoinKeysDuckDbTests
{
    public static TheoryData<string, string> Queries => new()
    {
        { "one-key", "SELECT a.v, b.v FROM a, b WHERE a.g = b.g" },
        { "written-the-other-way", "SELECT a.v, b.v FROM a, b WHERE b.g = a.g" },
        { "two-keys", "SELECT a.v, b.v FROM a, b WHERE a.g = b.g AND a.v = b.v" },
        { "crossed-keys", "SELECT a.v, b.v FROM a, b WHERE a.g = b.v AND a.v = b.g" },
        { "one-column-twice", "SELECT a.v, b.g, b.v FROM a, b WHERE a.g = b.g AND a.g = b.v" },
        { "a-key-and-a-residual", "SELECT a.v, b.v FROM a, b WHERE a.g = b.g AND a.v < b.v" },
        { "a-residual-and-a-key", "SELECT a.v, b.v FROM a, b WHERE a.v < b.v AND a.g = b.g" },
        { "a-key-and-each-side", "SELECT a.v, b.v FROM a, b WHERE a.g = b.g AND a.v > 0 AND b.v < 2" },
        { "keys-under-or", "SELECT a.v, b.v FROM a, b WHERE a.g = b.g OR a.v = b.v" },
        { "a-sum-is-no-key", "SELECT a.v, b.v FROM a, b WHERE a.g + b.g = 2" },
        { "cross-join", "SELECT a.v, b.v FROM a CROSS JOIN b WHERE a.g = b.g" },
        { "an-on-without-a-key", "SELECT a.v, b.v FROM a JOIN b ON a.v < b.v WHERE a.g = b.g" },
        { "an-on-with-a-key", "SELECT a.v, b.v FROM a JOIN b ON a.v = b.v WHERE a.g = b.g" },
        { "a-computed-key", "SELECT a.v, b.v FROM a, b WHERE a.g + 1 = b.g" },
        { "a-computed-key-that-cannot-raise", "SELECT a.v, b.v FROM a, b WHERE COALESCE(a.g, 7) = COALESCE(b.g, 7) AND a.v < b.v" },
        { "computed-keys-on-both-sides", "SELECT a.v, b.v FROM a, b WHERE a.g + 1 = b.g * 2 AND a.v = b.v" },
        { "three-tables", "SELECT a.v, b.v, c.v FROM a, b, a AS c WHERE a.g = b.g AND b.v = c.g" },
        { "three-tables-the-first-two-unlinked", "SELECT a.v, b.v, c.v FROM a, b, a AS c WHERE a.g = c.g AND c.v = b.v" },
        { "three-tables-two-keys-at-once", "SELECT a.v, b.v FROM a, b, a AS c WHERE a.g = b.g AND a.g = c.v AND b.v = c.g" },
        { "a-self-join", "SELECT x.v, y.v FROM a AS x, a AS y WHERE x.g = y.v" },
        { "below-an-outer-join", "SELECT a.v, b.v, c.v FROM a CROSS JOIN b LEFT JOIN a AS c ON c.g = b.v WHERE a.g = b.g" },
        { "above-an-outer-join", "SELECT a.v, j.v FROM a, (SELECT c.g, b.v FROM a AS c LEFT JOIN b ON c.g = b.g) AS j WHERE a.g = j.v" },
        { "through-a-projection", "SELECT s.x FROM (SELECT a.g AS x, b.g AS y FROM a, b) AS s WHERE s.x = s.y" },
        { "in-a-cte-read-twice", "WITH j AS (SELECT a.v AS av, b.v AS bv FROM a, b WHERE a.g = b.g) SELECT p.av, q.bv FROM j AS p, j AS q WHERE p.bv = q.av" },
        { "under-an-aggregate", "SELECT a.g, COUNT(*) AS n, SUM(b.v) AS s FROM a, b WHERE a.g = b.g GROUP BY a.g" },
        { "with-an-aggregate-of-one-row", "SELECT a.g, m.n FROM a, (SELECT COUNT(*) AS n FROM b) AS m WHERE a.v = m.n" },
        { "with-groups", "SELECT a.v, m.n FROM a, (SELECT g, COUNT(*) AS n FROM b GROUP BY g) AS m WHERE a.g = m.g" },
        { "exists", "SELECT a.g FROM a WHERE EXISTS (SELECT 1 FROM b, a AS c WHERE b.g = c.v AND b.v = a.v)" },
        { "in", "SELECT a.g FROM a WHERE a.v IN (SELECT b.v FROM b, a AS c WHERE b.g = c.g)" },
        { "union-all", "SELECT s.x FROM (SELECT a.g AS x, b.g AS y FROM a, b UNION ALL SELECT b.v, a.v FROM b, a) AS s WHERE s.x = s.y" },
        { "distinct", "SELECT DISTINCT a.v FROM a, b WHERE a.g = b.g" },
        {
            "in-a-recursion",
            "WITH RECURSIVE r(x, y) AS (SELECT g, v FROM a UNION SELECT r.x, b.v FROM r, b WHERE r.y = b.g) SELECT x, y FROM r"
        },
        {
            "in-a-recursion-over-two-tables",
            "WITH RECURSIVE r(x, y) AS (SELECT g, v FROM a UNION SELECT r.x, c.v FROM r, b, a AS c WHERE r.y = b.g AND b.v = c.g) " +
            "SELECT x, y FROM r"
        },
        {
            "in-a-recursion-over-a-cte",
            "WITH RECURSIVE s AS (SELECT a.g, b.v FROM a, b WHERE a.v = b.g), " +
            "r(x, y) AS (SELECT g, v FROM a UNION SELECT r.x, s.v FROM r, s WHERE r.y = s.g) SELECT x, y FROM r"
        },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql) =>
        OuterJoinFiltersDuckDbTests.EveryStep(name, sql, SqlDialect.DuckDb, onWorkers: !sql.Contains("RECURSIVE", StringComparison.Ordinal));

    /// <summary>A pair of types and values of each, as SQL: NULL, equal values written in two ways, neighbours.</summary>
    public static TheoryData<string, string, string[], string[]> Types => new()
    {
        { "INTEGER", "BIGINT", ["NULL", "0", "1", "-1", "2147483647"], ["NULL", "0", "1", "2147483647", "2147483648"] },
        { "BIGINT", "HUGEINT", ["NULL", "0", "-1", "9223372036854775807"], ["NULL", "0", "-1", "9223372036854775807", "9223372036854775808"] },
        {
            "DOUBLE",
            "DOUBLE",
            ["NULL", "'nan'::DOUBLE", "'-0.0'::DOUBLE", "'inf'::DOUBLE", "'-inf'::DOUBLE", "0.1", "1.5"],
            ["NULL", "'nan'::DOUBLE", "0.0", "'-0.0'::DOUBLE", "'inf'::DOUBLE", "0.1", "1.5"]
        },
        { "REAL", "DOUBLE", ["NULL", "'nan'::REAL", "'-0.0'::REAL", "0.1", "1.5"], ["NULL", "'nan'::DOUBLE", "0.0", "0.1", "1.5"] },
        { "INTEGER", "DOUBLE", ["NULL", "0", "1", "2"], ["NULL", "'-0.0'::DOUBLE", "1.0", "2.5", "'nan'::DOUBLE"] },
        { "BIGINT", "DOUBLE", ["NULL", "9007199254740992", "9007199254740993", "1"], ["NULL", "9007199254740992.0", "1.0"] },
        { "DECIMAL(5,2)", "DECIMAL(4,1)", ["NULL", "1.20", "1.25", "-0.10", "0.00"], ["NULL", "1.2", "1.3", "-0.1", "0.0"] },
        { "DECIMAL(5,2)", "INTEGER", ["NULL", "1.00", "1.25", "2.00"], ["NULL", "1", "2", "3"] },
        { "DECIMAL(5,2)", "DOUBLE", ["NULL", "1.00", "1.25", "0.10"], ["NULL", "1.0", "1.25", "0.1"] },
        { "VARCHAR", "VARCHAR", ["NULL", "''", "'a'", "'A'", "'a '", "'ä'"], ["NULL", "''", "'a'", "'a '", "'ä'"] },
        { "BOOLEAN", "BOOLEAN", ["NULL", "TRUE", "FALSE"], ["NULL", "TRUE", "FALSE"] },
        { "DATE", "DATE", ["NULL", "DATE '2026-01-01'", "DATE '1969-12-31'"], ["NULL", "DATE '2026-01-01'", "DATE '1969-12-31'"] },
        {
            "DATE",
            "TIMESTAMP",
            ["NULL", "DATE '2026-01-01'", "DATE '2026-01-02'"],
            ["NULL", "TIMESTAMP '2026-01-01 00:00:00'", "TIMESTAMP '2026-01-01 12:00:00'", "TIMESTAMP '2026-01-02 00:00:00'"]
        },
        { "TIME", "TIME", ["NULL", "TIME '00:00:00'", "TIME '12:30:00'"], ["NULL", "TIME '00:00:00'", "TIME '12:30:00'"] },
        {
            "INTERVAL",
            "INTERVAL",
            ["INTERVAL '12' MONTH", "INTERVAL '1' DAY", "INTERVAL '1' HOUR", "NULL"],
            ["INTERVAL '1' YEAR", "INTERVAL '24' HOUR", "INTERVAL '60' MINUTE", "INTERVAL '61' MINUTE", "NULL"]
        },
        {
            "INTEGER[]",
            "INTEGER[]",
            ["NULL", "[]", "[1]", "[1, NULL]", "[NULL]", "[1, 2]"],
            ["NULL", "[]", "[1]", "[1, NULL]", "[NULL]", "[2, 1]"]
        },
        { "DOUBLE[]", "INTEGER[]", ["NULL", "['-0.0'::DOUBLE]", "[1.0, NULL]", "['nan'::DOUBLE]"], ["NULL", "[0]", "[1, NULL]", "[2]"] },
        {
            "STRUCT(p INTEGER, q VARCHAR)",
            "STRUCT(p INTEGER, q VARCHAR)",
            ["NULL", "{p: 1, q: 'a'}", "{p: 1, q: NULL}", "{p: NULL, q: NULL}"],
            ["NULL", "{p: 1, q: 'a'}", "{p: 1, q: NULL}", "{p: NULL, q: NULL}", "{p: 2, q: 'a'}"]
        },
    };

    /// <summary>Every value of one type beside every value of the other: the key pairs those that DuckDB's <c>=</c> does,
    /// and so does the plan as written, which has no key.</summary>
    [Theory]
    [MemberData(nameof(Types))]
    public void OverEachType_AKeyPairsWhatEqualityDoes(string left, string right, string[] lefts, string[] rights)
    {
        // The values are rows of the program, so that both engines read the same text.
        // (DbspNet has no cast to INTERVAL, and to it a month is no 30 days, which it is to DuckDB's =.)
        string Rows(string[] values, string type) => string.Join(" UNION ALL ", values.Select((v, i) => string.Create(
            CultureInfo.InvariantCulture, $"SELECT {i} AS id, {(type == "INTERVAL" ? v : $"CAST({v} AS {type})")} AS x")));
        string[] tables = [$"CREATE VIEW l AS {Rows(lefts, left)}", $"CREATE VIEW r AS {Rows(rights, right)}"];
        const string Pairs = "SELECT l.id AS l, r.id AS r FROM l, r WHERE l.x = r.x";

        var duck = DuckDbOracle.Open(tables);
        using var command = duck.CreateCommand();
        command.CommandText = Pairs + " ORDER BY ALL";
        using var reader = command.ExecuteReader();
        var expected = new List<string>();
        while (reader.Read())
        {
            expected.Add($"{reader.GetInt32(0)}-{reader.GetInt32(1)}");
        }

        string[] program = [.. tables, "CREATE VIEW v AS " + Pairs];
        var outputs = new HashSet<string>(["v"]);
        var views = SqlProgram.Resolve(program, outputs, dialect: SqlDialect.DuckDb).Views;
        var join = Joins(PlanOptimizer.Optimize(views.Single(v => v.ViewName == "v").Query)).Single();
        Assert.Single(join.EquiKeys);
        Assert.Null(join.Residual);

        // The plan as written: = on every pair.
        var sides = views.Where(v => v.ViewName != "v").ToDictionary(
            v => v.ViewName, v => BatchPlanEvaluator.Evaluate(v.Query, new BatchEvalContext(new Dictionary<string, ZSet<StructuralRow, Z64>>(), [])));
        Assert.Equal(expected, Shown(BatchPlanEvaluator.Evaluate(views.Single(v => v.ViewName == "v").Query, new BatchEvalContext(sides, []))));

        var compiled = SqlProgram.Compile(program, outputs, dialect: SqlDialect.DuckDb);
        compiled.Step();
        Assert.Equal(expected, Shown(compiled.Outputs["v"].CurrentView));

        Assert.True(SqlProgram.TryCompileParallel(program, outputs, 2, out var parallel, dialect: SqlDialect.DuckDb));
        using (parallel)
        {
            parallel!.Step();
            Assert.Equal(expected, Shown(parallel.Outputs["v"].CurrentView));
        }

        static List<string> Shown(ZSet<StructuralRow, Z64> rows)
        {
            var shown = new List<(int L, int R)>();
            foreach (var (row, weight) in rows)
            {
                Assert.Equal(1, weight.Value);
                shown.Add((Convert.ToInt32(row[0], CultureInfo.InvariantCulture), Convert.ToInt32(row[1], CultureInfo.InvariantCulture)));
            }

            return [.. shown.Order().Select(p => $"{p.L}-{p.R}")];
        }
    }

    private static IEnumerable<JoinPlan> Joins(LogicalPlan plan)
    {
        if (plan is JoinPlan join)
        {
            yield return join;
        }

        var children = new List<LogicalPlan>();
        PlanToCircuit.ForEachChild(plan, children.Add);
        foreach (var found in children.SelectMany(Joins))
        {
            yield return found;
        }
    }
}
