// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// Coverage for <c>JOIN ... USING (c1, …)</c>. USING resolves to an equi-join
/// on the named columns plus a projection that merges each shared column to a
/// single unqualified copy (taken from the preserved side for outer joins).
/// Output order is: merged USING columns, then remaining left, then remaining
/// right; under <see cref="SqlDialect.DuckDb"/> DuckDB's (2026-12-21): the left
/// side's columns in their order, each USING column merged where the left side
/// has it, then the right side's others.
/// </summary>
public class JoinUsingTests
{
    private static CompiledQuery Compile(string[] ddl, string query)
    {
        var catalog = new Catalog();
        var resolver = new Resolver(catalog);
        foreach (var s in ddl)
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        var plan = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
        return PlanToCircuit.Compile(plan);
    }

    private static long WeightOf(ZSet<StructuralRow, Z64> z, params object?[] row) =>
        z.WeightOf(new StructuralRow(SqlTestHelpers.EncodeStrings(row))).Value;

    private static readonly string[] TwoTables =
    [
        "CREATE TABLE a (k INT NOT NULL, x INT NOT NULL)",
        "CREATE TABLE b (k INT NOT NULL, y INT NOT NULL)",
    ];

    [Fact]
    public void InnerUsing_MergesJoinColumn()
    {
        var q = Compile(TwoTables, "SELECT * FROM a JOIN b USING (k)");
        q.Table("a").Insert(1, 10);
        q.Table("a").Insert(2, 20);
        q.Table("b").Insert(1, 100);
        q.Table("b").Insert(3, 300);
        q.Step();

        // Only k=1 matches; output is the merged [k, x, y].
        Assert.Equal(1, q.Current.Count);
        Assert.Equal(1, WeightOf(q.Current, 1, 10, 100));
    }

    [Fact]
    public void Using_MergedColumnReferencedUnqualified()
    {
        // The merged column is unqualified; selecting it by bare name works,
        // and the per-side columns remain reachable.
        var q = Compile(TwoTables, "SELECT k, x, y FROM a JOIN b USING (k)");
        q.Table("a").Insert(5, 50);
        q.Table("b").Insert(5, 500);
        q.Step();

        Assert.Equal(1, WeightOf(q.Current, 5, 50, 500));
    }

    [Fact]
    public void LeftJoinUsing_PreservesUnmatchedLeftRow()
    {
        var q = Compile(TwoTables, "SELECT * FROM a LEFT JOIN b USING (k)");
        q.Table("a").Insert(1, 10);
        q.Table("a").Insert(2, 20);
        q.Table("b").Insert(1, 100);
        q.Step();

        Assert.Equal(2, q.Current.Count);
        Assert.Equal(1, WeightOf(q.Current, 1, 10, 100));
        Assert.Equal(1, WeightOf(q.Current, 2, 20, null));   // unmatched: y is NULL
    }

    [Fact]
    public void MultiColumnUsing()
    {
        var q = Compile(
            [
                "CREATE TABLE a (k1 INT NOT NULL, k2 INT NOT NULL, x INT NOT NULL)",
                "CREATE TABLE b (k1 INT NOT NULL, k2 INT NOT NULL, y INT NOT NULL)",
            ],
            "SELECT * FROM a JOIN b USING (k1, k2)");
        q.Table("a").Insert(1, 2, 10);
        q.Table("a").Insert(1, 9, 11);
        q.Table("b").Insert(1, 2, 100);
        q.Step();

        // Merged [k1, k2, x, y] for the (1,2) match only.
        Assert.Equal(1, q.Current.Count);
        Assert.Equal(1, WeightOf(q.Current, 1, 2, 10, 100));
    }

    [Fact]
    public void InnerUsing_SurvivesOptimizer()
    {
        var catalog = new Catalog();
        var resolver = new Resolver(catalog);
        foreach (var s in TwoTables)
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        var plan = ((SelectPlan)resolver.Resolve(
            Parser.ParseStatement("SELECT k, x, y FROM a JOIN b USING (k)"))).Query;
        var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(plan));
        q.Table("a").Insert(1, 10);
        q.Table("b").Insert(1, 100);
        q.Step();

        Assert.Equal(1, WeightOf(q.Current, 1, 10, 100));
    }

    [Fact]
    public void QualifiedStar_IncludesMergedUsingKey()
    {
        // `a.*` must include the merged USING key (attributed to the source
        // side), matching PostgreSQL. Regression for the ivm-bench SCD2 models
        // (`select s1.* … using (symbol)`), which lost the key when it was
        // null-qualified.
        var q = Compile(TwoTables, "SELECT a.* FROM a JOIN b USING (k)");
        q.Table("a").Insert(3, 30);
        q.Table("b").Insert(3, 300);
        q.Step();
        // a.* = (k, x); the merged k survives.
        Assert.Equal(1, WeightOf(q.Current, 3, 30));
    }

    [Fact]
    public void UsingKey_SurvivesCteStar_AndDownstreamBareReference()
    {
        // The exact watches_history → watches shape: a CTE joins USING (k) and
        // projects `cte.*`; a downstream query then selects the bare key.
        var catalog = new Catalog();
        var resolver = new Resolver(catalog);
        foreach (var s in TwoTables)
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        // A view whose body is `SELECT s1.* FROM a s1 JOIN b USING (k)` must
        // expose `k` in its output schema.
        var viewPlan = ((CreateViewPlan)resolver.Resolve(Parser.ParseStatement(
            "CREATE VIEW v AS SELECT s1.* FROM a s1 JOIN b USING (k)"))).Query;
        var names = viewPlan.Schema.Columns.Select(c => c.Name).ToArray();
        Assert.Contains("k", names);   // the merged key reached the view output
        Assert.Contains("x", names);
    }

    // ---- DuckDB's order (SqlDialect.DuckDb) ----

    /// <summary>Two tables whose USING columns are not first, and some of whose keys are NULL or unmatched.</summary>
    private static readonly string[] Offset =
    [
        "CREATE TABLE a (x INT, k INT, y VARCHAR, j INT)",
        "CREATE TABLE b (j INT, z INT, k INT, w VARCHAR)",
    ];

    /// <summary>The columns and rows of <paramref name="sql"/> over <see cref="Offset"/>'s rows under
    /// <paramref name="dialect"/>, on a program (which optimizes) and on the plan typed.</summary>
    private static (string Columns, string[] Rows) RunOffset(string sql, SqlDialect dialect)
    {
        string[] statements = [.. Offset, "CREATE VIEW v AS " + sql];
        var outputs = new HashSet<string>(["v"]);
        var plan = SqlProgram.Resolve(statements, outputs, dialect: dialect).Views.Single(v => v.ViewName == "v").Query;
        var program = SqlProgram.Compile(statements, outputs, dialect: dialect);
        var query = PlanToCircuit.Compile(plan);
        object?[][] a = [[1, 10, "a1", 100], [2, 20, "a2", 200], [3, null, "a3", 300]];
        object?[][] b = [[100, 7, 10, "b1"], [999, 8, 30, "b2"], [200, 9, 20, "b3"]];
        program.Table("a").Push([.. a.Select(r => (SqlTestHelpers.EncodeStrings(r), 1L))]);
        program.Table("b").Push([.. b.Select(r => (SqlTestHelpers.EncodeStrings(r), 1L))]);
        program.Step();
        query.Table("a").Push([.. a.Select(r => (SqlTestHelpers.EncodeStrings(r), 1L))]);
        query.Table("b").Push([.. b.Select(r => (SqlTestHelpers.EncodeStrings(r), 1L))]);
        query.Step();
        string[] Text(ZSet<StructuralRow, Z64> rows) =>
        [
            .. rows.Select(kv => string.Join("|", Enumerable.Range(0, kv.Key.Count).Select(i => kv.Key[i]?.ToString() ?? "NULL")))
                .Order(StringComparer.Ordinal),
        ];
        var programRows = Text(program.Outputs["v"].CurrentView);
        Assert.Equal(programRows, Text(query.Current));
        return (string.Join(",", plan.Schema.Columns.Select(c => c.Name)), programRows);
    }

    /// <summary>Each as DuckDB 2.0.1 gives it: INNER and LEFT take the left side's key, RIGHT the right side's, FULL the
    /// first that is not NULL; a qualified star of the left side keeps its columns.</summary>
    [Theory]
    [InlineData("SELECT * FROM a JOIN b USING (k)", "x,k,y,j,j,z,w", "1|10|a1|100|100|7|b1;2|20|a2|200|200|9|b3")]
    [InlineData("SELECT * FROM a LEFT JOIN b USING (k)", "x,k,y,j,j,z,w", "1|10|a1|100|100|7|b1;2|20|a2|200|200|9|b3;3|NULL|a3|300|NULL|NULL|NULL")]
    [InlineData("SELECT * FROM a RIGHT JOIN b USING (k)", "x,k,y,j,j,z,w", "1|10|a1|100|100|7|b1;2|20|a2|200|200|9|b3;NULL|30|NULL|NULL|999|8|b2")]
    [InlineData("SELECT * FROM a FULL JOIN b USING (k)", "x,k,y,j,j,z,w", "1|10|a1|100|100|7|b1;2|20|a2|200|200|9|b3;3|NULL|a3|300|NULL|NULL|NULL;NULL|30|NULL|NULL|999|8|b2")]
    [InlineData("SELECT * FROM a JOIN b USING (k, j)", "x,k,y,j,z,w", "1|10|a1|100|7|b1;2|20|a2|200|9|b3")]
    [InlineData("SELECT * FROM a JOIN b USING (j, k)", "x,k,y,j,z,w", "1|10|a1|100|7|b1;2|20|a2|200|9|b3")]
    [InlineData("SELECT * FROM a FULL JOIN b USING (j, k)", "x,k,y,j,z,w", "1|10|a1|100|7|b1;2|20|a2|200|9|b3;3|NULL|a3|300|NULL|NULL;NULL|30|NULL|999|8|b2")]
    [InlineData("SELECT * FROM a RIGHT JOIN b USING (k, j)", "x,k,y,j,z,w", "1|10|a1|100|7|b1;2|20|a2|200|9|b3;NULL|30|NULL|999|8|b2")]
    [InlineData("SELECT a.* FROM a JOIN b USING (k)", "x,k,y,j", "1|10|a1|100;2|20|a2|200")]
    [InlineData("SELECT * FROM b JOIN a USING (k)", "j,z,k,w,x,y,j", "100|7|10|b1|1|a1|100;200|9|20|b3|2|a2|200")]
    [InlineData("SELECT k, * FROM a JOIN b USING (k)", "k,x,k,y,j,j,z,w", "10|1|10|a1|100|100|7|b1;20|2|20|a2|200|200|9|b3")]
    public void UnderDuckDb_TheLeftSidesOrder(string sql, string columns, string rows)
    {
        var (names, actual) = RunOffset(sql, SqlDialect.DuckDb);
        Assert.Equal(columns, names);
        Assert.Equal(rows.Split(';').Order(StringComparer.Ordinal), actual);
    }

    [Fact]
    public void InTheOtherDialects_TheMergedColumnsFirst()
    {
        Assert.Equal("k,x,y,j,j,z,w", RunOffset("SELECT * FROM a FULL JOIN b USING (k)", SqlDialect.Default).Columns);
        Assert.Equal("k,j,x,y,z,w", RunOffset("SELECT * FROM a JOIN b USING (k, j)", SqlDialect.Feldera).Columns);
    }

    [Fact]
    public void Using_UnknownColumn_Throws()
    {
        var catalog = new Catalog();
        var resolver = new Resolver(catalog);
        foreach (var s in TwoTables)
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        Assert.ThrowsAny<Exception>(() =>
            resolver.Resolve(Parser.ParseStatement("SELECT * FROM a JOIN b USING (nope)")));
    }
}
