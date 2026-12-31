// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>The values a plan gives a trampoline's branch column, as far as its text tells.</summary>
/// <param name="Labels">The values, null if they can be any.</param>
/// <param name="CanBeNull">Whether it can be NULL.</param>
internal readonly record struct BranchTargets(HashSet<long>? Labels, bool CanBeNull)
{
    private static readonly BranchTargets Any = new(null, true);

    /// <summary>The values of column <paramref name="column"/> of <paramref name="plan"/>.</summary>
    public static BranchTargets Of(LogicalPlan plan, int column) => plan switch
    {
        ProjectPlan p => p.Projections[column].Expression is ResolvedColumn c ? Of(p.Input, c.Index) : Of(p.Projections[column].Expression),
        FilterPlan f => Of(f.Input, column),
        DistinctPlan d => Of(d.Input, column),
        UnionAllPlan u => Union(u.Branches.Select(b => Of(b, column))),
        ValuesPlan v => Union(v.Rows.Select(r => Of(r[column]))),
        _ => Any,
    };

    private static BranchTargets Of(ResolvedExpression e) => e switch
    {
        ResolvedLiteral { Value: null } => new([], true),
        ResolvedLiteral { Kind: LiteralKind.Integer, Value: int or long } l => new([Convert.ToInt64(l.Value, CultureInfo.InvariantCulture)], false),
        ResolvedCaseWhen w => Union([.. w.Whens.Select(c => Of(c.Result)), w.ElseResult is null ? new([], true) : Of(w.ElseResult)]),
        ResolvedCast { Type: SqlIntegerType or SqlBigintType } c => Of(c.Operand),
        _ => Any,
    };

    private static BranchTargets Union(IEnumerable<BranchTargets> parts)
    {
        var labels = new HashSet<long>();
        var canBeNull = false;
        foreach (var part in parts)
        {
            if (part.Labels is null)
            {
                return Any;
            }

            labels.UnionWith(part.Labels);
            canBeNull |= part.CanBeNull;
        }

        return new BranchTargets(labels, canBeNull);
    }
}

/// <summary>
/// The ways rows can take through a trampoline's branches, and what they say about its waves
/// (docs/design-trampoline.md, Waves). A branch that looks at several rows sees one wave at a time, so two waves
/// that reach it in the same round have to be told apart. They are the ends of two different ways of the same
/// length, which a search over the pairs of branches finds: usually there are none, since the program says which
/// branch comes next.
/// </summary>
internal static class TrampolineRoutes
{
    /// <summary>The branches at which rows of different waves must be told apart, for themselves or for a branch after
    /// them; null if two waves never meet where that could be seen.</summary>
    /// <param name="start">Where the initial query sends rows; each target an index, null for all.</param>
    /// <param name="targets">Where each branch sends rows.</param>
    /// <param name="arrivals">What each branch sees at once.</param>
    /// <param name="oneByOne">Whether a branch treats rows one by one, so waves are nothing to it.</param>
    public static bool[]? Tracked(
        IReadOnlyList<int>? start,
        IReadOnlyList<IReadOnlyList<int>?> targets,
        IReadOnlyList<TrampolineArrival> arrivals,
        IReadOnlyList<bool> oneByOne)
    {
        var n = targets.Count;
        int[] all = [.. Enumerable.Range(0, n)];
        IReadOnlyList<int> Next(int branch) => targets[branch] ?? all;
        bool Sees(int branch) => arrivals[branch] == TrampolineArrival.Wave && !oneByOne[branch];

        // Pairs of branches that two different waves of a round can be at.
        var met = false;
        var pairs = new HashSet<(int, int)>();
        var work = new Stack<(int A, int B)>();
        void Pair(int a, int b, bool sameRun)
        {
            if (a == b && (sameRun || arrivals[a] != TrampolineArrival.Wave))
            {
                return; // one wave
            }

            met |= a == b && Sees(a);
            if (pairs.Add((Math.Min(a, b), Math.Max(a, b))))
            {
                work.Push((a, b));
            }
        }

        void Fork(IReadOnlyList<int> to)
        {
            foreach (var a in to)
            {
                foreach (var b in to)
                {
                    Pair(a, b, sameRun: true);
                }
            }
        }

        var reached = new HashSet<int>();
        var singles = new Stack<int>(start ?? all);
        Fork(start ?? all);
        while (singles.TryPop(out var branch))
        {
            if (reached.Add(branch))
            {
                Fork(Next(branch));
                foreach (var to in Next(branch))
                {
                    singles.Push(to);
                }
            }
        }

        while (work.TryPop(out var pair))
        {
            foreach (var a in Next(pair.A))
            {
                foreach (var b in Next(pair.B))
                {
                    Pair(a, b, sameRun: false);
                }
            }
        }

        if (!met)
        {
            return null;
        }

        var tracked = Enumerable.Range(0, n).Select(Sees).ToArray();
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 0; i < n; i++)
            {
                if (!tracked[i] && arrivals[i] == TrampolineArrival.Wave && Next(i).Any(t => tracked[t]))
                {
                    tracked[i] = changed = true;
                }
            }
        }

        return tracked;
    }
}
