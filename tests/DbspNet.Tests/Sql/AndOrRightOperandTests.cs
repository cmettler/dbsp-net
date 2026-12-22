// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Linq.Expressions;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using Row = DbspNet.Tests.EndToEnd.SqlLogicTest.SltFindingsTests.Row;

namespace DbspNet.Tests.Sql;

/// <summary>
/// AND and OR read their right operand only where the left does not decide the result when the right may raise
/// (<see cref="DbspNet.Sql.Optimizer.PlanOptimizer.MayRaise"/>: arithmetic, a cast, a function, a lambda); one that
/// cannot raise is read always, through the plain three-valued call, in both expression compilers. The guards
/// themselves are checked on every path in <see cref="LambdaTests.AGuard_KeepsAnErrorAway_OnEveryPath"/>.
/// </summary>
public class AndOrRightOperandTests
{
    [Theory]
    [InlineData("i > 1 AND s = 'x'", false)]
    [InlineData("i > 1 OR s IS NULL", false)]
    [InlineData("i > 1 AND NOT (s = 'y' OR b)", false)]
    [InlineData("b AND ts IS NOT NULL OR d IS NULL", false)]
    [InlineData("i <> 0 AND 10 / i > 1", true)]
    [InlineData("i = 0 OR CAST(s AS INTEGER) > 1", true)]
    [InlineData("b OR i + 1 > 2", true)]
    [InlineData("i > 1 AND (s IS NULL OR length(s) > 2)", true)]
    public void TheRightOperand_IsReadOnlyWhereTheLeftDoesNotDecide_WhereItMayRaise(string predicate, bool guarded)
    {
        var resolved = SqlProgram.Resolve(
            ["CREATE TABLE t (i INTEGER, d DOUBLE, s VARCHAR, n DECIMAL(10,2), b BOOLEAN, ts TIMESTAMP)", $"CREATE VIEW v AS SELECT {predicate} AS c FROM t"],
            new HashSet<string> { "v" });
        var expr = ((ProjectPlan)resolved.Views[0].Query).Projections[0].Expression;

        var structural = LogicalCalls(ExpressionCompiler.BuildLambda(expr));
        Assert.NotEmpty(structural);
        Assert.Equal(guarded, structural[^1]);

        var typed = TypedExpressionCompiler.TryBuildInto(expr, Expression.Parameter(typeof(Row), "row"));
        Assert.NotNull(typed);
        var calls = LogicalCalls(typed);
        Assert.NotEmpty(calls);
        Assert.Equal(guarded, calls[^1]);
    }

    /// <summary>Every three-valued AND or OR call in the tree, outermost last: whether it reads its left operand from
    /// a local, the form that tests the left before it reads the right.</summary>
    private static List<bool> LogicalCalls(Expression e)
    {
        var finder = new Finder();
        finder.Visit(e);
        return finder.Calls;
    }

    private sealed class Finder : ExpressionVisitor
    {
        public List<bool> Calls { get; } = [];

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var result = base.VisitMethodCall(node);
            if (node.Method.DeclaringType == typeof(ThreeValuedLogic) && node.Method.Name is nameof(ThreeValuedLogic.And) or nameof(ThreeValuedLogic.Or))
            {
                Calls.Add(node.Arguments[0] is ParameterExpression);
            }

            return result;
        }
    }
}
