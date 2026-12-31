// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// For which rows the value of a correlated scalar subquery is computed: for every outer row, and for no key that no outer row has.
/// It was computed in the subquery's own groups, so <c>6 / COUNT(f.v)</c> failed for a key of <c>f</c> that nothing asks for.
/// </summary>
public class ScalarSubqueryErrorTests
{
    public static TheoryData<string, string> Views => new()
    {
        { "SELECT t.x, (SELECT 6 / COUNT(f.v) FROM f WHERE f.k = t.x) AS c FROM t", "(1,3)*1" },
        { "SELECT t.x, (SELECT 6 / MIN(f.v) FROM f WHERE f.k = t.x) AS c FROM t", "(1,3)*1" },
        { "SELECT t.x, (SELECT 6 / MIN(f.v) FROM f WHERE f.k = t.x AND f.v <= t.x + 9) AS c FROM t", "(1,3)*1" },
        { "SELECT t.x, (SELECT SUM(f.v) / MIN(f.v) FROM f WHERE f.k = t.x) AS c FROM t", "(1,4)*1" },
        { "SELECT t.x, (SELECT 6 / COUNT(f.v) + MAX(f.v) + 1 FROM f WHERE f.k = t.x) AS c FROM t", "(1,10)*1" },
        { "SELECT t.x FROM t WHERE (SELECT 6 / MIN(f.v) FROM f WHERE f.k = t.x) > 1", "(1)*1" },
        { "SELECT t.x, 1 + (SELECT 6 / MIN(f.v) FROM f WHERE f.k = t.x) + (SELECT 6 / COUNT(f.v) FROM f WHERE f.k = t.x) AS c FROM t", "(1,7)*1" },
        { "SELECT t.x, CASE WHEN t.x = 1 THEN 0 ELSE (SELECT 6 / COUNT(f.v) FROM f WHERE f.k = t.x) END AS c FROM t", "(1,0)*1" },
    };

    private static string Run(string view, SqlDialect dialect, int workers, params (string Table, object?[] Row, long Weight)[][] steps)
    {
        string[] program = ["CREATE TABLE t (x INT)", "CREATE TABLE f (k INT, v INT)", "CREATE VIEW v AS " + view];
        Assert.True(SqlProgram.TryCompileParallel(program, new HashSet<string>(["v"], StringComparer.Ordinal), workers, out var compiled, dialect: dialect));
        using var p = compiled!;
        foreach (var step in steps)
        {
            foreach (var (table, row, weight) in step)
            {
                p.Table(table).Push([((object?[])row.Clone(), weight)]);
            }

            p.Step();
        }

        return TrampolineHarness.Show(p.Outputs["v"].CurrentView);
    }

    private static readonly (string, object?[], long)[] Good = [("f", [1, 2], 1), ("f", [1, 6], 1)];

    // A COUNT and a MIN of zero.
    private static (string, object?[], long)[] Bad(int k, long weight = 1) => [("f", [k, null], weight), ("f", [k + 10, 0], weight)];

    private static void OnAll(string view, string expected, params (string, object?[], long)[][] steps)
    {
        foreach (var dialect in new[] { SqlDialect.Default, SqlDialect.DuckDb })
        {
            foreach (var workers in new[] { 1, 3 })
            {
                Assert.Equal((dialect, workers, expected), (dialect, workers, Run(view, dialect, workers, steps)));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void AKeyThatNoOuterRowHas_RaisesNothing(string view, string expected) =>
        OnAll(view, expected, [("t", [1], 1), .. Good, .. Bad(8)], [.. Bad(9), .. Bad(8, -1)]);

    /// <summary>The row and the group that turns bad, or was bad, change in one step.</summary>
    [Theory]
    [MemberData(nameof(Views))]
    public void ARowAndAGroupThatWereNeverTogether_RaiseNothing(string view, string expected)
    {
        (string, object?[], long)[] bad = [("f", [2, null], 1), ("f", [3, 0], 1)];
        (string, object?[], long)[] rows = [("t", [2], 1), ("t", [3], 1)];
        static (string, object?[], long)[] Gone((string Table, object?[] Row, long)[] changes) => [.. changes.Select(c => (c.Table, c.Row, -1L))];
        (string, object?[], long)[] fine = [("f", [2, 1], 1), ("f", [3, 1], 1)];
        (string, object?[], long)[] first = [("t", [1], 1), .. Good];

        OnAll(view, expected, [.. first, .. fine, .. rows], [.. Gone(rows), .. Gone(fine), .. bad]);
        OnAll(view, expected, [.. first, .. bad], [.. Gone(bad), .. fine, .. rows], [.. Gone(rows)]);
    }

    /// <summary>For an outer row it is computed also where a CASE does not read it: there is one plan of the query, whatever is
    /// merged in it.</summary>
    [Fact]
    public void AValueThatACaseDoesNotRead_StillRaises()
    {
        const string View = "SELECT t.x, CASE WHEN t.x = 8 THEN 0 ELSE (SELECT 6 / COUNT(f.v) FROM f WHERE f.k = t.x) END AS c FROM t";
        foreach (var workers in new[] { 1, 3 })
        {
            Assert.Equal("(1,3)*1", Run(View, SqlDialect.Default, workers, [("t", [1], 1), .. Good, .. Bad(8)]));
            Assert.Throws<DivideByZeroException>(() => Run(View, SqlDialect.Default, workers, [("t", [1], 1), ("t", [8], 1), .. Good, .. Bad(8)]));
        }
    }

    /// <summary>For an outer row it is computed.</summary>
    [Theory]
    [MemberData(nameof(Views))]
    public void AnOuterRowsOwnGroup_StillRaises(string view, string expected)
    {
        Assert.NotEmpty(expected);
        foreach (var workers in new[] { 1, 3 })
        {
            // COUNT(v) = 0 for the one, MIN(v) = 0 for the other. (In DuckDB's dialect a division by zero gives NULL.)
            Assert.Throws<DivideByZeroException>(
                () => Run(view, SqlDialect.Default, workers, [("t", [1], 1), ("t", [8], 1), ("t", [18], 1), .. Good, .. Bad(8)]));
            Assert.Throws<DivideByZeroException>(
                () => Run(view, SqlDialect.Default, workers, [("t", [1], 1), .. Good, .. Bad(8)], [("t", [8], 1), ("t", [18], 1)]));
        }
    }
}
