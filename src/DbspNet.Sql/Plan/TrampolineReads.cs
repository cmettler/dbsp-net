// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser.Ast;

namespace DbspNet.Sql.Plan;

/// <summary>
/// How plans read the rows in flight of a trampoline, a CTE: whether at all, and whether one by one
/// (docs/design-trampoline.md, the linear mode).
/// </summary>
/// <param name="rows">The rows in flight that a branch works on.</param>
/// <param name="frontier">All rows in flight in the round, as a branch reads them; null if none can.</param>
internal sealed class TrampolineReads(CteRef rows, CteRef? frontier = null)
{
    private readonly Dictionary<LogicalPlan, bool> _reads = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether <paramref name="plan"/> reads the rows, also through other CTEs.</summary>
    public bool Reads(LogicalPlan plan)
    {
        if (_reads.TryGetValue(plan, out var known))
        {
            return known;
        }

        // False while it is computed: a loop's relation read by its own bodies adds nothing.
        _reads[plan] = false;
        var reads = false;
        if (plan is CteScanPlan c)
        {
            reads = ReferenceEquals(c.Cte, rows) || ReferenceEquals(c.Cte, frontier) || Reads(c.Cte.Plan);
        }
        else
        {
            PlanToCircuit.ForEachChild(plan, child => reads |= Reads(child));
        }

        _reads[plan] = reads;
        return reads;
    }

    /// <summary>
    /// Whether <paramref name="plan"/>, which reads the rows, treats them one by one: it is a sum over them, each
    /// with what other relations hold for it. What it reads beside them it uses monotonically, or, the right side of
    /// an anti-join, antitonically (<see cref="Antitone"/>).
    /// </summary>
    public bool IsLinear(LogicalPlan plan) => plan switch
    {
        CteScanPlan c => ReferenceEquals(c.Cte, rows)
            || (!ReferenceEquals(c.Cte, frontier) && Reads(c) && IsLinear(c.Cte.Plan)),
        FilterPlan f => IsLinear(f.Input),
        ProjectPlan p => IsLinear(p.Input),
        UnnestPlan u => IsLinear(u.Input),
        UnionAllPlan u => u.Branches.Count > 0 && u.Branches.All(IsLinear),
        JoinPlan { JoinType: JoinType.Inner } j => Reads(j.Left)
            ? !Reads(j.Right) && IsLinear(j.Left)
            : IsLinear(j.Right),
        SemiJoinPlan sj => !Reads(sj.Subquery) && IsLinear(sj.Input),
        _ => false,
    };

    /// <summary>The subplans of <paramref name="plan"/>, a node of a linear plan, that it uses antitonically.</summary>
    public static LogicalPlan? Antitone(LogicalPlan plan) => plan is SemiJoinPlan { IsAnti: true } anti ? anti.Subquery : null;
}
