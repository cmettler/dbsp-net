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
/// DuckDB's LIST as one value of a column: the type (<c>T[]</c>), literals, indexes and slices, the list
/// functions with DuckDB 2.0.1's results and NULL rules (each expected value below is what DuckDB gives),
/// casts and comparisons, and a list as a key, on both compile paths. Random histories against DuckDB are
/// in <c>ListsDuckDbTests</c>.
/// </summary>
public class ListTests
{
    private const string Ddl = "CREATE TABLE t (g INT NOT NULL, l INT[], s VARCHAR[])";

    private static LogicalPlan Plan(string sql)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement(Ddl));
        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query;
    }

    private static StructuralRow L(params object?[] items) => new(SqlTestHelpers.EncodeStrings(items));

    private static readonly StructuralRow Empty = new([]);

    /// <summary>The value of <paramref name="expr"/> over the one row <c>(1, [10, 20, 30], ['a', NULL])</c>.</summary>
    private static object? Eval(string expr, bool structural)
    {
        var q = PlanToCircuit.Compile(Plan($"SELECT {expr} FROM t"), options: new CompileOptions { ShareArrangements = structural });
        q.Table("t").Insert(1, L(10, 20, 30), L("a", null));
        q.Step();
        var (row, w) = Assert.Single(q.Current);
        Assert.Equal(1, w.Value);
        return row[0];
    }

    public static TheoryData<string, object?> Values => new()
    {
        { "[1, 2]", L(1, 2) },
        { "ARRAY[1, NULL]", L(1, null) },
        { "l[1]", 10 },
        { "l[0]", null },
        { "l[4]", null },
        { "l[-1]", 30 },
        { "l[-4]", null },
        { "array_extract(l, 2)", 20 },
        { "l[2:3]", L(20, 30) },
        { "l[:2]", L(10, 20) },
        { "l[2:]", L(20, 30) },
        { "l[-2:]", L(20, 30) },
        { "l[0:2]", L(10, 20) },
        { "l[2:1]", Empty },
        { "l[-5:2]", L(10, 20) },
        { "l[2:9]", L(20, 30) },
        { "len(l)", 3L },
        { "length(l)", 3L },
        { "array_length(s)", 2L },
        { "len([])", 0L },
        { "length('abc')", 3 },
        { "list_contains(l, 20)", true },
        { "list_contains(l, 5)", false },
        { "list_contains([1, NULL], NULL)", null },
        { "list_contains([1, NULL], 2)", false },
        { "array_contains(s, 'a')", true },
        { "list_concat(l, [40])", L(10, 20, 30, 40) },
        { "list_concat(CAST(NULL AS INT[]), CAST(NULL AS INT[]))", Empty },
        { "CAST(NULL AS INT[]) || [1]", null },
        { "[1] || [2]", L(1, 2) },
        { "list_sort([3, NULL, 1])", L(1, 3, null) },
        { "list_sort([3, NULL, 1], 'DESC')", L(3, 1, null) },
        { "list_sort([3, NULL, 1], 'ASC', 'NULLS FIRST')", L(null, 1, 3) },
        { "list_reverse_sort([1, 3, 2])", L(3, 2, 1) },
        { "list_distinct([3, 1, NULL, 3, 1])", L(3, 1) },
        { "list_reverse([1, 2, NULL])", L(null, 2, 1) },
        { "array_to_string([1, NULL, 2], ',')", "1,2" },
        { "array_to_string(s, '-')", "a" },
        { "array_to_string([], ',')", "" },
        { "array_to_string([NULL], ',')", null },
        { "flatten([[1, 2], NULL, [3]])", L(1, 2, 3) },
        { "range(3)", L(0L, 1L, 2L) },
        { "range(1, 4)", L(1L, 2L, 3L) },
        { "range(0, 10, 3)", L(0L, 3L, 6L, 9L) },
        { "range(-2)", Empty },
        { "list_position([1, 2, 1], 1)", 1L },
        { "list_position([1, 2], 3)", null },
        { "array_position([NULL, 1], NULL)", 1L },
        { "list_append(l, 40)", L(10, 20, 30, 40) },
        { "list_append(CAST(NULL AS INT[]), 1)", L(1) },
        { "list_prepend(0, l)", L(0, 10, 20, 30) },
        { "list_has_any([1, NULL], [NULL])", false },
        { "list_has_any(l, [30, 40])", true },
        { "list_min([NULL, 2])", 2 },
        { "list_max(l)", 30 },
        { "CAST(l AS BIGINT[])", L(10L, 20L, 30L) },
        { "[1, 2]::DOUBLE[]", L(1.0, 2.0) },
        { "[1] < [1, 2]", true },
        { "[1, NULL] < [1, 2]", false },
        { "[1, NULL] = [1, NULL]", true },
        { "CAST(NULL AS INT[]) = [1]", null },
        { "{a: l}.a[2]", 20 },
        { "[[1], [2, 3]][2][1]", 2 },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void AsDuckDbGivesIt(string expr, object? expected)
    {
        foreach (var structural in new[] { false, true })
        {
            var actual = Eval(expr, structural);
            expected = expected is string text ? Utf8String.Of(text) : expected;
            Assert.True(Equals(expected, actual), $"{expr} ({(structural ? "structural" : "typed")}): expected {expected}, got {actual}");
        }
    }

    [Theory]
    [InlineData("SELECT l FROM t", "INTEGER[]")]
    [InlineData("SELECT [1, 2::BIGINT] FROM t", "BIGINT[]")]
    [InlineData("SELECT [] FROM t", "NULL[]")]
    [InlineData("SELECT [[1], [2, 3]] FROM t", "INTEGER[][]")]
    [InlineData("SELECT range(3) FROM t", "BIGINT[]")]
    [InlineData("SELECT s[1] FROM t", "VARCHAR")]
    public void Types(string sql, string type) => Assert.Equal(type, Plan(sql).Schema[0].Type.Name);

    [Theory]
    [InlineData("SELECT len(g) FROM t", "VARCHAR")]
    [InlineData("SELECT l[1.5] FROM t", "takes an integer")]
    [InlineData("SELECT list_contains(g, 1) FROM t", "takes a list")]
    [InlineData("SELECT CAST(l AS INT) FROM t", "cannot cast")]
    [InlineData("SELECT CAST(g AS INT[]) FROM t", "cannot cast")]
    [InlineData("SELECT flatten(l) FROM t", "a list of lists")]
    [InlineData("SELECT list_sort(l, 'UP') FROM t", "option")]
    [InlineData("SELECT l = s FROM t", "not comparable")]
    public void Refusals(string sql, string message)
    {
        var e = Assert.ThrowsAny<Exception>(() => Plan(sql));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AsAKey_EqualListsGroupTogether(bool structural)
    {
        var q = PlanToCircuit.Compile(Plan("SELECT l, COUNT(*) FROM t GROUP BY l"), options: new CompileOptions { ShareArrangements = structural });
        q.Table("t").Insert(1, L(1, null), null);
        q.Table("t").Insert(2, L(1, null), null);
        q.Table("t").Insert(3, Empty, null);
        q.Table("t").Insert(4, null, null);
        q.Step();
        Assert.Equal(1, q.Current.WeightOf(new StructuralRow([L(1, null), 2L])).Value);
        Assert.Equal(1, q.Current.WeightOf(new StructuralRow([Empty, 1L])).Value);
        Assert.Equal(1, q.Current.WeightOf(new StructuralRow([null, 1L])).Value);
    }

    /// <summary>The list aggregates over <c>x = 2, NULL, 1, 2, NULL</c> and <c>(a, v) = (1, 5), (2, 3), (3, 4), (NULL, 1),
    /// (4, NULL)</c>, as DuckDB 2.0.1 gives them (it keeps NULLs in a list).</summary>
    public static TheoryData<string, object?> Aggregates => new()
    {
        { "ARRAY_AGG(x ORDER BY x)", L(1, 2, 2, null, null) },
        { "LIST(x ORDER BY x DESC NULLS LAST)", L(2, 2, 1, null, null) },
        { "ARRAY_AGG(DISTINCT x ORDER BY x)", L(1, 2, null) },
        { "ARRAY_AGG(x ORDER BY x NULLS FIRST)", L(null, null, 1, 2, 2) },
        { "LIST(x)", L(1, 2, 2, null, null) },
        { "ARG_MIN(a, v, 2)", L(2, 3) },
        { "ARG_MAX(a, v, 2)", L(1, 3) },
        { "ARG_MIN(a, v, 5)", L(2, 3, 1) },
        { "FLATTEN(ARRAY_AGG([x] ORDER BY x))", L(1, 2, 2, null, null) },
    };

    [Theory]
    [MemberData(nameof(Aggregates))]
    public void ListAggregates_AsDuckDbGivesThem(string aggregate, object? expected)
    {
        foreach (var structural in new[] { false, true })
        {
            var resolver = new Resolver(new Catalog());
            resolver.Resolve(Parser.ParseStatement("CREATE TABLE u (x INT, a INT, v INT)"));
            var plan = ((SelectPlan)resolver.Resolve(Parser.ParseStatement($"SELECT {aggregate} FROM u"))).Query;
            var q = PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = structural });
            q.Table("u").Insert(2, 1, 5);
            q.Table("u").Insert(null, 2, 3);
            q.Table("u").Insert(1, 3, 4);
            q.Table("u").Insert(2, null, 1);
            q.Table("u").Insert(null, 4, null);
            q.Step();
            var (row, _) = Assert.Single(q.Current);
            Assert.True(Equals(expected, row[0]), $"{aggregate}: expected {expected}, got {row[0]}");
        }
    }

    [Theory]
    [InlineData("SELECT ARRAY_AGG(x) FILTER (WHERE x > 1) FROM u", "keeps NULL values")]
    [InlineData("SELECT ARG_MIN(a, v, 0) FROM u", "positive integer constant")]
    [InlineData("SELECT ARRAY_AGG(DISTINCT x ORDER BY v) FROM u", "may only name the aggregated value")]
    public void ListAggregateRefusals(string sql, string message)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE u (x INT, a INT, v INT)"));
        var e = Assert.ThrowsAny<Exception>(() => resolver.Resolve(Parser.ParseStatement(sql)));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AValueOfTheWrongShape_IsARowError()
    {
        var q = PlanToCircuit.Compile(Plan("SELECT l, s FROM t"));
        q.Table("t").Insert(1, L("x"), null);   // text in an INT list
        q.Table("t").Insert(2, L(1, 2), L("y"));
        q.Step();
        Assert.Equal(1, q.Current.Count);
        Assert.NotEmpty(q.IngestErrorStats());
    }
}
