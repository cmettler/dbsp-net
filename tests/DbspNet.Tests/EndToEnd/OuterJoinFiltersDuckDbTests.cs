// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// A WHERE over an outer join, against DuckDB (docs/skipped.md, the logical-plan optimizer): after
/// every step of random multiset inserts and deletes into two tables, every compile path (the plan as written,
/// typed, structural and spine; the optimized plan; a serial and a parallel program, which optimize) and the
/// batch oracle equal DuckDB's rows. A conjunct on a side the join fills with NULLs must stay above it: below
/// it, it removes that side's rows, and the OTHER side's rows that matched them are padded and returned
/// instead of dropped. The values are few and often NULL, so rows match, miss and pad. The same, under DuckDB's
/// dialect, for <c>JOIN … USING</c>'s columns and their order.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class OuterJoinFiltersDuckDbTests
{
    public static TheoryData<string, string> Queries => new()
    {
        // The reported case: a FULL join filtered on one side returned the other side's unmatched rows padded.
        { "full-right-side", "SELECT a.g, b.g FROM a FULL JOIN b ON a.g = b.g WHERE b.g = 1" },
        { "full-self-join", "SELECT x.g, y.g FROM a AS x FULL JOIN a AS y ON x.g = y.g WHERE y.g = 1" },
        { "full-left-side", "SELECT a.g, a.v, b.v FROM a FULL JOIN b ON a.g = b.g WHERE a.v > 0" },
        { "full-both-sides", "SELECT a.g, b.g FROM a FULL JOIN b ON a.g = b.g WHERE a.v >= 1 AND b.v <= 1" },
        { "full-across", "SELECT a.v, b.v FROM a FULL JOIN b ON a.g = b.g WHERE a.v < b.v" },
        { "full-unmatched-right", "SELECT b.g, b.v FROM a FULL JOIN b ON a.g = b.g WHERE a.g IS NULL" },
        { "full-unmatched-either", "SELECT a.g, b.g FROM a FULL JOIN b ON a.g = b.g WHERE a.g IS NULL OR b.g IS NULL" },
        { "full-coalesce", "SELECT a.g, b.g, b.v FROM a FULL JOIN b ON a.g = b.g WHERE COALESCE(a.v, b.v) = 1" },
        { "full-or-of-sides", "SELECT a.g, b.g FROM a FULL JOIN b ON a.g = b.g WHERE a.v = 0 OR b.v = 2" },
        { "full-false", "SELECT a.g, b.g FROM a FULL JOIN b ON a.g = b.g WHERE 1 = 0" },
        { "full-true-and-a-side", "SELECT a.g, b.g FROM a FULL JOIN b ON a.g = b.g WHERE 1 = 1 AND b.v IS NOT NULL" },
        { "full-with-a-residual", "SELECT a.g, a.v, b.v FROM a FULL JOIN b ON a.g = b.g AND a.v < b.v WHERE b.v = 2" },
        { "full-keyless", "SELECT a.v, b.v FROM a FULL JOIN b ON a.v < b.v WHERE a.g = 1" },
        { "left-padded-side", "SELECT a.g, b.v FROM a LEFT JOIN b ON a.g = b.g WHERE b.v = 1" },
        { "left-padded-side-is-null", "SELECT a.g, a.v FROM a LEFT JOIN b ON a.g = b.g WHERE b.g IS NULL" },
        { "left-preserved-side", "SELECT a.g, a.v, b.v FROM a LEFT JOIN b ON a.g = b.g WHERE a.v <> 1" },
        { "left-false", "SELECT a.g, b.v FROM a LEFT JOIN b ON a.g = b.g WHERE 1 = 0" },
        { "right-padded-side", "SELECT a.v, b.g FROM a RIGHT JOIN b ON a.g = b.g WHERE a.v = 1" },
        { "right-padded-side-coalesce", "SELECT a.v, b.g FROM a RIGHT JOIN b ON a.g = b.g WHERE COALESCE(a.v, 0) = 0" },
        { "right-preserved-side", "SELECT a.v, b.g, b.v FROM a RIGHT JOIN b ON a.g = b.g WHERE b.v > 0" },
        { "nested-full-in-left", "SELECT a.g, j.bg, j.cv FROM a LEFT JOIN (SELECT b.g AS bg, c.v AS cv FROM b FULL JOIN a AS c ON b.g = c.g WHERE c.v = 1) AS j ON a.g = j.bg WHERE j.cv IS NULL" },
        { "full-under-an-aggregate", "SELECT b.g, COUNT(*) AS n FROM a FULL JOIN b ON a.g = b.g WHERE a.v = 1 GROUP BY b.g" },
    };

    /// <summary>
    /// <c>JOIN … USING</c> under <see cref="SqlDialect.DuckDb"/>, whose <c>SELECT *</c> has DuckDB's columns in DuckDB's
    /// order (2026-12-21): the left side's in their order, the USING column merged where the left side has it (here not
    /// first), then the right side's others; RIGHT takes the right side's value, FULL the first that is not NULL.
    /// </summary>
    public static TheoryData<string, string> UsingQueries => new()
    {
        { "using-inner", "SELECT * FROM a JOIN b USING (v)" },
        { "using-left", "SELECT * FROM a LEFT JOIN b USING (v)" },
        { "using-right", "SELECT * FROM a RIGHT JOIN b USING (v)" },
        { "using-full", "SELECT * FROM a FULL JOIN b USING (v)" },
        { "using-two-columns-out-of-order", "SELECT * FROM a FULL JOIN b USING (v, g)" },
        { "using-left-star", "SELECT a.* FROM a LEFT JOIN b USING (v)" },
        { "using-filtered", "SELECT * FROM a RIGHT JOIN b USING (v) WHERE a.g IS NOT NULL OR v > 0" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql) => DuckDbStepOracle.EveryStep_EqualsDuckDb(name, sql);

    [Theory]
    [MemberData(nameof(UsingQueries))]
    public void EveryStep_UnderDuckDbsDialect_EqualsDuckDb(string name, string sql) =>
        DuckDbStepOracle.EveryStep_EqualsDuckDb(name, sql, dialect: SqlDialect.DuckDb);

    /// <summary>
    /// The conjuncts that stay above an outer join keep their written order, so a guard written first still keeps
    /// a conjunct after it from the rows it removes: <c>b.v &lt;&gt; 0</c> before an integer division by <c>b.v</c>
    /// (the default dialect's, which raises by 0). The optimizer used to put the conjuncts over both sides first.
    /// </summary>
    [Fact]
    public void AGuardWrittenFirst_StaysFirst()
    {
        string[] program =
        [
            "CREATE TABLE a (g INT, v INT)", "CREATE TABLE b (g INT, v INT)",
            "CREATE VIEW v AS SELECT a.g, b.v FROM a LEFT JOIN b ON a.g = b.g WHERE b.v <> 0 AND 10 / b.v > a.v",
        ];
        var compiled = SqlProgram.Compile(program, new HashSet<string>(["v"]));
        compiled.Inputs["a"].Push([([1, 1], 1), ([2, 1], 1)]);
        compiled.Inputs["b"].Push([([1, 0], 1), ([1, 2], 1)]);
        compiled.Step();
        var (row, weight) = Assert.Single(compiled.Outputs["v"].CurrentView);
        Assert.Equal((1, 2, 1L), ((int)row[0]!, (int)row[1]!, weight.Value));
    }
}
