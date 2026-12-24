// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// A column that says where a row belongs, by a number: a row in flight to a branch, one that was looked up to a use of the lookup
/// (docs/design-trampoline.md, One lookup for all branches).
/// </summary>
internal static class RowLabel
{
    /// <summary>The column and the number, if <paramref name="e"/> is that the one is the other.</summary>
    public static (int Column, ResolvedLiteral Value)? Of(ResolvedExpression e) =>
        e is ResolvedBinary { Operator: BinaryOperator.Equal, Left: ResolvedColumn c, Right: ResolvedLiteral { Value: int or long } v }
        && c.Type is SqlIntegerType or SqlBigintType && c.Type.WithNullable(false).EqualsExactly(v.Type.WithNullable(false))
            ? (c.Index, v)
            : null;

    /// <summary>The numbers a filter asks for first, each with its column and what the filter asks also: what is before it can be
    /// asked after it, as it does not fail.</summary>
    public static IEnumerable<(int Column, long Number, ResolvedExpression? Also)> Of(FilterPlan filter)
    {
        var conjuncts = ExpressionRewriter.SplitAnd(filter.Predicate).ToList();
        for (var i = 0; i < conjuncts.Count && (i == 0 || !PlanOptimizer.MayRaise(conjuncts[i - 1])); i++)
        {
            if (Of(conjuncts[i]) is { } label)
            {
                var at = i;
                var rest = conjuncts.Where((_, j) => j != at).ToList();
                yield return (label.Column, NumberOf(label.Value.Value)!.Value, rest.Count == 0 ? null : ExpressionRewriter.AndAll(rest));
            }
        }
    }

    /// <summary>The number in a cell; null for NULL.</summary>
    public static long? NumberOf(object? cell) => cell switch { int i => i, long l => l, _ => null };
}
