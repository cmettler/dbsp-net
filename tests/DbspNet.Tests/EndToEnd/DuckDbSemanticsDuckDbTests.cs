// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Step 5b2's DuckDB meaning (<c>Sql/DuckDbSemanticsTests</c>) against DuckDB 2.0.1, through
/// <see cref="ListsDuckDbTests"/>' check: after every step of random inserts and deletes, every compile path's
/// accumulated output equals DuckDB's rows. <c>GROUP BY</c> of a position, <c>mod</c>, <c>printf</c>, the
/// trigonometric functions (rounded: two libraries' last bits), <c>POWER</c> of a DECIMAL, <c>ROW</c> cast to a
/// STRUCT, a STRUCT cast by name (no list in a struct: DuckDB.NET cannot read one with a NULL element), VARCHAR cast to
/// BOOLEAN, a LIST and a STRUCT, BOOLEAN cast to a number. Where
/// DuckDB's answer depends on the order it reads rows (<c>any_value</c>), its side spells out DbspNet's rule.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class DuckDbSemanticsDuckDbTests
{
    public static TheoryData<string, string, string?> Queries => new()
    {
        { "group-by-position", "SELECT g % 2, len(l), COUNT(*) FROM t GROUP BY 1, 2", null },
        { "mod", "SELECT g, mod(g, 2), mod(len(l), 2), mod(l[1], 2) FROM t", null },
        { "any-value", "SELECT g, any_value(l[1]), any_value(s[1]) FROM t GROUP BY g", "SELECT g, min(l[1]), min(s[1]) FROM t GROUP BY g" },
        { "printf", "SELECT g, printf('%d|%5.2f|%s|%x', g, CAST(len(l) AS DOUBLE) / 3, array_to_string(s, ','), l[1]) FROM t", null },
        { "trigonometry", "SELECT g, round(sin(g), 12), round(cos(len(l)), 12), round(atan2(g, 1), 12), round(degrees(l[1]), 9), round(tan(0.5), 12) FROM t", null },
        { "power-of-a-decimal", "SELECT g, round(power(len(l), 0.5), 12), round(sqrt(1.5 + g), 12) FROM t", null },
        { "row-to-struct", "SELECT g, CAST(ROW(g, len(l)) AS ROW(a INT, b BIGINT)), CAST(ROW(s[1], l[1]) AS STRUCT(x VARCHAR, y BIGINT)) FROM t", null },
        { "struct-by-name", "SELECT g, CAST({'b': len(l), 'a': g} AS STRUCT(a BIGINT, c INT)), CAST({'y': l[1], 'x': g} AS STRUCT(x VARCHAR, y BIGINT)) FROM t", null },
        { "text-to-list", "SELECT g, CAST('[' || array_to_string(l, ',') || ']' AS INT[]) FROM t", null },
        { "text-to-struct", "SELECT g, CAST('{a: ' || CAST(g AS VARCHAR) || ', b: [' || array_to_string(l, ', ') || ']}' AS STRUCT(a INT, b INT[])) FROM t", null },
        { "text-to-boolean", "SELECT g, CAST(CASE WHEN g = 0 THEN 'false' WHEN g = 1 THEN 'T' ELSE 'yes' END AS BOOLEAN), TRY_CAST(s[1] AS BOOLEAN) FROM t", null },
        { "boolean-to-number", "SELECT g, CAST(g > 0 AS BIGINT) + CAST(list_contains(l, 1) AS INT), SUM(CAST(len(l) > 1 AS INT)) FROM t GROUP BY g, l", null },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql, string? duckDbSql) =>
        ListsDuckDbTests.EveryStepEqualsDuckDb(name, sql, duckDbSql);

    /// <summary>printf's width and precision at fmt's limits (2026-12-20): DbspNet gives DuckDB's string, or fails
    /// with DuckDB's message (its <c>Invalid Input Error: </c> left off).</summary>
    [Theory]
    [InlineData("printf('[%*d]', 4294967296, 5)")]
    [InlineData("printf('[%*d]', CAST(4294967296 AS HUGEINT), 5)")]
    [InlineData("printf('[%*d]', 2147483648, 5)")]
    [InlineData("printf('[%*d]', -2147483648, 5)")]
    [InlineData("printf('[%*d]', CAST(-2147483648 AS INTEGER), 5)")]
    [InlineData("printf('[%*d]', -9223372036854775808, 5)")]
    [InlineData("printf('[%*d]', CAST('-170141183460469231731687303715884105728' AS HUGEINT), 5)")]
    [InlineData("printf('[%*d]', CAST('170141183460469231731687303715884105727' AS HUGEINT), 5)")]
    [InlineData("printf('[%*s]', 4294967296, 'x')")]
    [InlineData("printf('[%*d]', 4294967296, 'x')")]
    [InlineData("printf('[%.*d]', -4294967296, 7)")]
    [InlineData("printf('[%.*d]', -2147483649, 7)")]
    [InlineData("printf('[%.*d]', -2147483648, 7)")]
    [InlineData("printf('[%.*d]', 2147483648, 7)")]
    [InlineData("printf('[%.*d]', CAST(-3 AS HUGEINT), 1)")]
    [InlineData("printf('[%.*f]', CAST('170141183460469231731687303715884105727' AS HUGEINT), CAST(1.5 AS DOUBLE))")]
    [InlineData("printf('[%2147483648d]', 5)")]
    [InlineData("printf('[%.2147483648d]', 5)")]
    [InlineData("printf('[%99999999999$d]', 5)")]
    [InlineData("printf('[%*d|%-*d|%.*s|%*d]', 3, 1, -4, 2, 1, 'ab', true, 3)")]
    [InlineData("printf('[%*d]', 'a', 5)")]
    [InlineData("printf('[%.*d]', 'a', 5)")]
    public void PrintfLimits_AreDuckDbs(string call)
    {
        string? expected;
        using (var duck = new DuckDB.NET.Data.DuckDBConnection("Data Source=:memory:"))
        {
            duck.Open();
            using var cmd = duck.CreateCommand();
            cmd.CommandText = "SELECT " + call;
            try
            {
                expected = "value " + cmd.ExecuteScalar();
            }
            catch (DuckDB.NET.Data.DuckDBException e)
            {
                expected = "error " + e.Message.Replace("Invalid Input Error: ", "", StringComparison.Ordinal);
            }
        }

        string actual;
        try
        {
            var program = DbspNet.Sql.Compiler.SqlProgram.Compile(
                ["CREATE TABLE t (x INT)", "CREATE VIEW v AS SELECT " + call + " AS p FROM t"], new HashSet<string>(["v"]),
                dialect: DbspNet.Sql.TypeSystem.SqlDialect.DuckDb);
            program.Inputs["t"].Insert(1);
            program.Step();
            var row = Assert.Single(program.Outputs["v"].CurrentView).Key;
            actual = "value " + row[0];
        }
        catch (FormatException e)
        {
            actual = "error " + e.Message;
        }

        Assert.Equal(expected, actual);
    }
}
