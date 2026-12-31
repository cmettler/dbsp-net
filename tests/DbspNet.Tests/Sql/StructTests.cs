// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// DuckDB's STRUCT as one value of a column: the type and its spellings, constructors, field access,
/// casts and comparisons, and its use as a key (equality by content, a NULL field equal to a NULL field)
/// on both compile paths. Random histories against DuckDB are in <c>StructsDuckDbTests</c>.
/// </summary>
public class StructTests
{
    private const string Ddl = "CREATE TABLE t (g INT NOT NULL, s STRUCT(a INT, b VARCHAR), n STRUCT(p STRUCT(q INT)))";

    private static LogicalPlan Plan(string sql)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement(Ddl));
        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query;
    }

    private static CompiledQuery Compile(string sql, bool structural) =>
        PlanToCircuit.Compile(Plan(sql), options: new CompileOptions { ShareArrangements = structural });

    private static StructuralRow S(params object?[] fields) => new(SqlTestHelpers.EncodeStrings(fields));

    private static long WeightOf(ZSet<StructuralRow, Z64> z, params object?[] row) =>
        z.WeightOf(new StructuralRow(SqlTestHelpers.EncodeStrings(row))).Value;

    // ---- types and resolution ----

    [Fact]
    public void ATableColumn_IsOneStructValue()
    {
        var plan = Plan("SELECT s, n FROM t");
        var s = Assert.IsType<SqlStructType>(plan.Schema[0].Type);
        Assert.Equal(["a", "b"], s.Fields.Select(f => f.Name));
        Assert.IsType<SqlIntegerType>(s.Fields[0].Type);
        Assert.Equal("STRUCT(a INTEGER, b VARCHAR)", s.Name);
        Assert.IsType<SqlStructType>(Assert.IsType<SqlStructType>(plan.Schema[1].Type).Fields[0].Type);
    }

    [Theory]
    [InlineData("SELECT s.a FROM t", typeof(SqlIntegerType))]
    [InlineData("SELECT t.s.b FROM t", typeof(SqlVarcharType))]
    [InlineData("SELECT s['B'] FROM t", typeof(SqlVarcharType))]
    [InlineData("SELECT struct_extract(s, 'a') FROM t", typeof(SqlIntegerType))]
    [InlineData("SELECT n.p.q FROM t", typeof(SqlIntegerType))]
    [InlineData("SELECT (n).p.q FROM t", typeof(SqlIntegerType))]
    [InlineData("SELECT {x: g, 'y': s}.y.a FROM t", typeof(SqlIntegerType))]
    [InlineData("SELECT struct_pack(x := g + 1).x FROM t", typeof(SqlIntegerType))]
    [InlineData("SELECT g::BIGINT FROM t", typeof(SqlBigintType))]
    public void FieldAccess_AndItsSpellings(string sql, Type type)
    {
        var column = Plan(sql).Schema[0].Type;
        Assert.IsType(type, column);
        Assert.True(column.Nullable || column is SqlBigintType);
    }

    [Theory]
    [InlineData("SELECT s.c FROM t", "has no field 'c'")]
    [InlineData("SELECT {a: 1, A: 2} FROM t", "duplicate field")]
    [InlineData("SELECT CAST(s AS INT) FROM t", "cannot cast")]
    [InlineData("SELECT CAST(g AS STRUCT(a INT)) FROM t", "cannot cast")]
    // DuckDB casts a STRUCT to a STRUCT by field name; one without a name in common is refused.
    [InlineData("SELECT CAST(s AS STRUCT(x INT, y VARCHAR)) FROM t", "at least one matching member")]
    [InlineData("SELECT s = {a: 1} FROM t", "not comparable")]
    [InlineData("SELECT s = {x: 1, b: 'b'} FROM t", "not comparable")]
    [InlineData("SELECT struct_extract(g, 'a') FROM t", "is not supported")]
    [InlineData("SELECT struct_extract(s, b) FROM t", "unknown column")]
    public void Refusals(string sql, string message)
    {
        var e = Assert.ThrowsAny<Exception>(() => Plan(sql));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    // ---- results ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fields_Constructors_AndCasts(bool structural)
    {
        var q = Compile(
            "SELECT g, s.a, s.b, {x: g, y: s}, CAST(s AS STRUCT(a BIGINT, b VARCHAR)), n.p.q FROM t", structural);
        q.Table("t").Insert(1, S(5, "x"), S(S(7)));
        q.Table("t").Insert(2, null, S((object?)null));
        q.Table("t").Insert(3, S(null, null), null);
        q.Step();

        Assert.Equal(1, WeightOf(q.Current, 1, 5, "x", S(1, S(5, "x")), S(5L, "x"), 7));
        // A NULL struct's fields are NULL; a struct of NULL fields is not NULL.
        Assert.Equal(1, WeightOf(q.Current, 2, null, null, S(2, null), null, null));
        Assert.Equal(1, WeightOf(q.Current, 3, null, null, S(3, S(null, null)), S(null, null), null));
        Assert.Equal(3, q.Current.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AsAKey_ANullFieldEqualsANullField(bool structural)
    {
        var q = Compile("SELECT s, COUNT(*) FROM t GROUP BY s", structural);
        q.Table("t").Insert(1, S(1, null), null);
        q.Table("t").Insert(2, S(1, null), null);
        q.Table("t").Insert(3, S(1, "b"), null);
        q.Table("t").Insert(4, null, null);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, S(1, null), 2L));
        Assert.Equal(1, WeightOf(q.Current, S(1, "b"), 1L));
        Assert.Equal(1, WeightOf(q.Current, null, 1L));
        Assert.Equal(3, q.Current.Count);

        q.Table("t").Delete(1, S(1, null), null);
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, S(1, null), 2L));
        Assert.Equal(1, WeightOf(q.Current, S(1, null), 1L));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Comparisons_AreFieldByField_ANullFieldLast(bool structural)
    {
        var q = Compile(
            "SELECT g, s = {a: 1, b: NULL}, s < {a: 1, b: 'b'}, s > {a: 0, b: 'z'} FROM t", structural);
        q.Table("t").Insert(1, S(1, null), null);   // equal to {1, NULL}; NULL above 'b'; 1 > 0
        q.Table("t").Insert(2, S(1, "a"), null);    // 'a' below 'b'
        q.Table("t").Insert(3, null, null);         // a NULL struct compares NULL
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, true, false, true));
        Assert.Equal(1, WeightOf(q.Current, 2, false, true, true));
        Assert.Equal(1, WeightOf(q.Current, 3, null, null, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JoinMinAndArgMin_OnStructs(bool structural)
    {
        var q = Compile(
            "SELECT x.g, y.g FROM t x JOIN t y ON x.s = y.s AND x.g < y.g", structural);
        q.Table("t").Insert(1, S(1, null), null);
        q.Table("t").Insert(2, S(1, null), null);
        q.Table("t").Insert(3, S(1, "b"), null);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 2));
        Assert.Equal(1, q.Current.Count);

        var m = Compile("SELECT MIN(s), MAX(s), ARG_MIN(g, s) FROM t", structural);
        m.Table("t").Insert(1, S(2, "a"), null);
        m.Table("t").Insert(2, S(1, null), null);
        m.Table("t").Insert(3, S(1, "b"), null);
        m.Step();
        Assert.Equal(1, WeightOf(m.Current, S(1, "b"), S(2, "a"), 3));
    }

    [Fact]
    public void TheBatchOracle_GivesTheSameRows()
    {
        var plan = Plan("SELECT s, COUNT(*), MAX(n.p.q) FROM t GROUP BY s");
        object?[][] rows = [[1, S(1, null), S(S(4))], [2, S(1, null), S(S(9))], [3, null, null]];
        var q = PlanToCircuit.Compile(plan);
        foreach (var row in rows)
        {
            q.Table("t").Insert(row);
        }

        q.Step();
        var batch = BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
            new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal)
            {
                ["t"] = ZSet.FromEntries(rows.Select(r => (new StructuralRow(r), Z64.One))),
            },
            new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
        Assert.Equal(1, WeightOf(q.Current, S(1, null), 2L, 9));
        Assert.Equal(2, q.Current.Count);
        Assert.All(q.Current, kv => Assert.Equal(kv.Value, batch.WeightOf(kv.Key)));
    }

    [Fact]
    public void AValueOfTheWrongShape_IsARowError()
    {
        var q = Compile("SELECT s FROM t", structural: false);
        q.Table("t").Insert(1, S(1), null);           // one field of two
        q.Table("t").Insert(2, S("x", "y"), null);    // text in the INT field
        q.Table("t").Insert(3, S(1, "y"), null);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, S(1, "y")));
        Assert.Equal(1, q.Current.Count);
        Assert.NotEmpty(q.IngestErrorStats());
    }
}
