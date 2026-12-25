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
    private readonly Dictionary<LogicalPlan, bool> _linear = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether <paramref name="plan"/> reads the rows, also through other CTEs and loops.</summary>
    public bool Reads(LogicalPlan plan)
    {
        if (_reads.TryGetValue(plan, out var known))
        {
            return known;
        }

        // Of a loop in the plan, what one body does not read another may: only all that was searched together reads none.
        var searched = new HashSet<LogicalPlan>(ReferenceEqualityComparer.Instance);
        if (Search(plan))
        {
            return true;
        }

        foreach (var p in searched)
        {
            _reads[p] = false;
        }

        return false;

        bool Search(LogicalPlan p)
        {
            if (_reads.TryGetValue(p, out var before))
            {
                return before;
            }

            if (!searched.Add(p))
            {
                return false;
            }

            var reads = false;
            if (p is CteScanPlan c)
            {
                reads = ReferenceEquals(c.Cte, rows) || ReferenceEquals(c.Cte, frontier) || Search(c.Cte.Plan);
            }
            else
            {
                PlanToCircuit.ForEachChild(p, child => reads = reads || Search(child));
            }

            if (reads)
            {
                _reads[p] = true;
            }

            return reads;
        }
    }

    /// <summary>
    /// Whether <paramref name="plan"/>, which reads the rows, treats them one by one: it is a sum over them, each
    /// with what other relations hold for it. What it reads beside them it uses monotonically, or, the right side of
    /// an anti-join, antitonically (<see cref="Antitone"/>), or it looks it up (<see cref="LookedUp"/>).
    /// </summary>
    public bool IsLinear(LogicalPlan plan)
    {
        // Several may read a plan, each of which several may read again.
        if (!_linear.TryGetValue(plan, out var known))
        {
            _linear[plan] = known = Judge(plan);
        }

        return known;
    }

    private bool Judge(LogicalPlan plan) => plan switch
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
        JoinPlan { JoinType: JoinType.LeftOuter } j => !Reads(j.Right) && IsLinear(j.Left),
        JoinPlan { JoinType: JoinType.RightOuter } j => !Reads(j.Left) && IsLinear(j.Right),
        ScalarSubqueryJoinPlan s => !s.Subqueries.Any(Reads) && IsLinear(s.Input),
        CorrelatedScalarSubqueryJoinPlan s => !Reads(s.Subquery) && IsLinear(s.Input),
        SemiJoinPlan sj => !Reads(sj.Subquery) && IsLinear(sj.Input),
        _ => false,
    };

    /// <summary>The subplans of <paramref name="plan"/>, a node of a linear plan, that it uses antitonically.</summary>
    public static LogicalPlan? Antitone(LogicalPlan plan) => plan is SemiJoinPlan { IsAnti: true } anti ? anti.Subquery : null;

    /// <summary>The table in which <paramref name="plan"/>, a node of a linear plan, looks each row up and says also when it finds
    /// nothing: more rows of it may make more or fewer of the plan's.</summary>
    public static LogicalPlan? LookedUp(LogicalPlan plan) => plan switch
    {
        JoinPlan { JoinType: JoinType.LeftOuter } j => j.Right,
        JoinPlan { JoinType: JoinType.RightOuter } j => j.Left,
        CorrelatedScalarSubqueryJoinPlan s => s.Subquery,
        _ => null,
    };
}
