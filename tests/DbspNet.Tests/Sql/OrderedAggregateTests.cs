// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// <c>ARG_MIN</c> / <c>ARG_MAX</c> and <c>STRING_AGG</c> (DuckDB's names and meaning): the parser's
/// <c>ORDER BY</c> inside an aggregate's parentheses, the resolver's calls and refusals, and worked
/// results on both compile paths and in the batch oracle. Random histories against DuckDB are in
/// <c>OrderedAggregatesDuckDbTests</c>.
/// </summary>
public class OrderedAggregateTests
{
    private const string Ddl = "CREATE TABLE t (g INT NOT NULL, a INT, v INT, s VARCHAR)";

    private static Resolver Resolver()
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement(Ddl));
        return resolver;
    }

    private static LogicalPlan Plan(string sql) => ((SelectPlan)Resolver().Resolve(Parser.ParseStatement(sql))).Query;

    private static AggregatePlan Aggregate(string sql)
    {
        var plan = Plan(sql);
        while (plan is not AggregatePlan)
        {
            plan = plan switch
            {
                ProjectPlan p => p.Input,
                FilterPlan f => f.Input,
                _ => throw new InvalidOperationException(plan.GetType().Name),
            };
        }

        return (AggregatePlan)plan;
    }

    private static long WeightOf(ZSet<StructuralRow, Z64> z, params object?[] row) =>
        z.WeightOf(new StructuralRow(SqlTestHelpers.EncodeStrings(row))).Value;

    // ---- parser and resolver ----

    [Fact]
    public void Parser_ReadsAnOrderByInsideTheParentheses()
    {
        var call = Assert.IsType<FunctionCallExpression>(Assert.IsType<ExpressionSelectItem>(
            ((SelectStatement)Parser.ParseStatement("SELECT string_agg(DISTINCT s, '-' ORDER BY v DESC NULLS FIRST, a) FROM t")).Items[0]).Expression);
        Assert.True(call.Distinct);
        Assert.Equal(2, call.Arguments.Count);
        Assert.Equal(2, call.OrderBy!.Count);
        Assert.Equal(SortDirection.Descending, call.OrderBy[0].Direction);
        Assert.Equal(NullOrdering.NullsFirst, call.OrderBy[0].Nulls);
    }

    [Fact]
    public void Resolver_BuildsTheCalls()
    {
        var calls = Aggregate("SELECT g, ARG_MIN(a, v), MAX_BY(s, v), STRING_AGG(a ORDER BY v DESC), GROUP_CONCAT(s, ' ') FROM t GROUP BY g").Aggregates;
        Assert.Equal(AggregateKind.ArgMin, calls[0].Kind);
        Assert.IsType<SqlIntegerType>(calls[0].ResultType);
        Assert.True(calls[0].ResultType.Nullable);
        Assert.NotNull(calls[0].Argument2);
        Assert.Equal(AggregateKind.ArgMax, calls[1].Kind);
        Assert.IsType<SqlVarcharType>(calls[1].ResultType);

        // STRING_AGG of an integer reads it as text, as DuckDB casts it; the separator defaults to a comma.
        Assert.Equal(AggregateKind.StringAgg, calls[2].Kind);
        Assert.IsType<ResolvedCast>(calls[2].Argument);
        Assert.Equal(",", calls[2].Separator);
        Assert.True(Assert.Single(calls[2].OrderBy!).Descending);
        Assert.Equal(" ", calls[3].Separator);
        Assert.Null(calls[3].OrderBy);
    }

    [Fact]
    public void Resolver_SharesOneCall_AndKeepsDifferentOnesApart()
    {
        var calls = Aggregate(
            "SELECT ARG_MIN(a, v), ARGMIN(a, v), ARG_MIN(a, g), STRING_AGG(s, ',' ORDER BY v), STRING_AGG(s ORDER BY v), " +
            "STRING_AGG(s, ',' ORDER BY v DESC), STRING_AGG(DISTINCT s ORDER BY s), STRING_AGG(s ORDER BY s) FROM t").Aggregates;
        Assert.Equal(6, calls.Count);
    }

    [Theory]
    [InlineData("SELECT SUM(a ORDER BY v) FROM t", "ORDER BY inside the arguments is not supported for SUM")]
    [InlineData("SELECT ARG_MIN(a, v ORDER BY v) FROM t", "ORDER BY inside the arguments is not supported for ARG_MIN")]
    [InlineData("SELECT ABS(a ORDER BY v) FROM t", "ORDER BY inside the arguments is for an ordered aggregate, not ABS")]
    [InlineData("SELECT ARG_MIN(a) FROM t", "takes a value, the argument it is chosen by, and an optional count")]
    [InlineData("SELECT ARG_MIN(a, v, 0) FROM t", "ARG_MIN's count must be a positive integer constant")]
    [InlineData("SELECT ARG_MAX(a, v, g) FROM t", "ARG_MAX's count must be a positive integer constant")]
    [InlineData("SELECT ARG_MIN(DISTINCT a, v) FROM t", "DISTINCT is not supported for ARG_MIN")]
    [InlineData("SELECT STRING_AGG(s, s) FROM t", "separator must be a constant string")]
    [InlineData("SELECT STRING_AGG(DISTINCT s ORDER BY v) FROM t", "may only name the aggregated value")]
    [InlineData("SELECT STRING_AGG() FROM t", "takes a value and an optional separator")]
    [InlineData("SELECT g, ARG_MIN(a, v) OVER (PARTITION BY g) FROM t", "is not supported as a window function")]
    public void Resolver_Refuses(string sql, string message)
    {
        var e = Assert.ThrowsAny<Exception>(() => Plan(sql));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    // ---- results ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArgMinAndArgMax_SkipNulls_TieToTheLeastArgument_AndFollowDeletes(bool structural)
    {
        var q = PlanToCircuit.Compile(
            Plan("SELECT g, ARG_MIN(a, v), ARG_MAX(a, v), ARG_MIN(s, v) FROM t GROUP BY g"),
            options: new CompileOptions { ShareArrangements = structural });
        q.Table("t").Insert(1, 7, 2, "x");
        q.Table("t").Insert(1, 5, 2, "y");      // ties v = 2 with 7: the least a, 5
        q.Table("t").Insert(1, 9, 8, null);     // the greatest v; no s
        q.Table("t").Insert(1, null, 1, "z");   // the least v, but a is NULL: left out of the ARGs of a
        q.Table("t").Insert(1, 3, null, "w");   // v is NULL: left out
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 5, 9, "z"));
        Assert.Equal(1, q.Current.Count);

        q.Table("t").Delete(1, 5, 2, "y");
        q.Table("t").Delete(1, null, 1, "z");
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 1, 5, 9, "z"));
        Assert.Equal(1, WeightOf(q.Current, 1, 7, 9, "x"));
        Assert.Equal(2, q.Current.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StringAgg_Orders_Repeats_SkipsNulls_AndIsNullWithoutValues(bool structural)
    {
        var q = PlanToCircuit.Compile(
            Plan("SELECT g, STRING_AGG(s, '-' ORDER BY v DESC NULLS LAST), STRING_AGG(DISTINCT s), STRING_AGG(a) FROM t GROUP BY g"),
            options: new CompileOptions { ShareArrangements = structural });
        q.Table("t").Push([([1, 10, 1, "b"], 2L), ([1, 9, null, "a"], 1L), ([1, null, 3, null], 1L), ([2, null, 1, null], 1L)]);
        q.Step();

        // b twice (weight 2), then a whose v is NULL last; DISTINCT once each, by value; the integers as
        // text, by text (10 before 9).
        Assert.Equal(1, WeightOf(q.Current, 1, "b-b-a", "a,b", "10,10,9"));
        Assert.Equal(1, WeightOf(q.Current, 2, null, null, null));
        Assert.Equal(2, q.Current.Count);
    }

    [Fact]
    public void TheBatchOracle_GivesTheSameRows()
    {
        var plan = Plan("SELECT g, ARG_MAX(s, v), STRING_AGG(s, '' ORDER BY a DESC) FROM t GROUP BY g");
        object?[][] rows = [[1, 1, 5, "p"], [1, 2, 5, "q"], [1, 3, 4, "r"], [2, 1, null, "s"]];
        var q = PlanToCircuit.Compile(plan);
        foreach (var row in rows)
        {
            q.Table("t").Insert(row);
        }

        q.Step();
        var batch = BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
            new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal)
            {
                ["t"] = ZSet.FromEntries(rows.Select(r => (new StructuralRow(SqlTestHelpers.EncodeStrings(r)), Z64.One))),
            },
            new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
        Assert.Equal(1, WeightOf(q.Current, 1, "p", "rqp"));
        Assert.Equal(1, WeightOf(q.Current, 2, null, "s"));
        Assert.Equal(q.Current.Count, batch.Count);
        Assert.All(q.Current, kv => Assert.Equal(kv.Value, batch.WeightOf(kv.Key)));
    }
}
