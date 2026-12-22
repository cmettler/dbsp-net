// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// The batch evaluator compiles each expression once per thread (<see cref="BatchPlanEvaluator"/>): a plan evaluated
/// again, over other tables, compiles nothing and gives the same rows as a plan resolved anew; another thread compiles
/// its own.
/// </summary>
public class BatchPlanEvaluatorCompileCacheTests
{
    private const string Sql =
        "SELECT t.k, t.x + 1 AS y, (SELECT COUNT(*) FROM u WHERE u.k = t.k) AS n FROM t JOIN u ON t.k = u.k AND t.x < u.y " +
        "WHERE t.x > 0 OR t.k IS NULL";

    private static LogicalPlan Plan()
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE t (k INT, x INT)"));
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE u (k INT, y INT)"));
        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(Sql))).Query;
    }

    private static ZSet<StructuralRow, Z64> Rows(params object?[][] rows) =>
        ZSet.FromEntries(rows.Select(r => (new StructuralRow(r), Z64.One)));

    private static ZSet<StructuralRow, Z64> Evaluate(LogicalPlan plan, int n)
    {
        var tables = new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal)
        {
            ["t"] = Rows([.. Enumerable.Range(0, n).Select(i => new object?[] { i % 3, i })]),
            ["u"] = Rows([.. Enumerable.Range(0, n).Select(i => new object?[] { i % 2, i + 1 })]),
        };
        return BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(tables, []));
    }

    [Fact]
    public void APlanEvaluatedAgain_CompilesNothing_AndGivesAFreshPlansRows()
    {
        var plan = Plan();
        var before = BatchPlanEvaluator.CompiledOnThisThread;
        var first = Evaluate(plan, 4);
        var compiled = BatchPlanEvaluator.CompiledOnThisThread - before;
        Assert.True(compiled > 0);

        for (var n = 0; n < 6; n++)
        {
            var again = Evaluate(plan, n);
            Assert.Equal(Evaluate(Plan(), n), again);
        }

        // The fresh plans compiled their own expressions; this one compiled no more.
        var mark = BatchPlanEvaluator.CompiledOnThisThread;
        Assert.Equal(first, Evaluate(plan, 4));
        Assert.Equal(mark, BatchPlanEvaluator.CompiledOnThisThread);
    }

    [Fact]
    public void AnotherThread_CompilesItsOwn()
    {
        var plan = Plan();
        var here = Evaluate(plan, 5);
        var (rows, compiled) = (default(ZSet<StructuralRow, Z64>)!, 0);
        var thread = new Thread(() =>
        {
            var before = BatchPlanEvaluator.CompiledOnThisThread;
            rows = Evaluate(plan, 5);
            compiled = BatchPlanEvaluator.CompiledOnThisThread - before;
        });
        thread.Start();
        thread.Join();
        Assert.True(compiled > 0);
        Assert.Equal(here, rows);
    }
}
