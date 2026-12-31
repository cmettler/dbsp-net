// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Linq;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// What a branch of a trampoline sends for one row, from that row alone (docs/design-trampoline.md, Runs): filters and
/// projections, and behind them the row to send or, for a UNION ALL, each of the ways on.
/// </summary>
/// <param name="Steps">A chain of filters and projections over a scan of the rows that come in.</param>
/// <param name="Next">The ways on; none where what comes out is sent.</param>
internal sealed record TrampolineBranch(LogicalPlan Steps, IReadOnlyList<TrampolineBranch> Next)
{
    /// <summary>The most rows a branch may send for a row: each way is code of its own.</summary>
    private const int MostWays = 64;

    /// <summary>Whether it sends more than one row for some row.</summary>
    public bool Forks => Next.Count > 0;

    /// <summary>
    /// <paramref name="plan"/> as one, null if it reads anything but the rows of <paramref name="rows"/>, or looks at more
    /// than one of them.
    /// </summary>
    /// <param name="plan">The branch.</param>
    /// <param name="rows">Whether a node is the rows that come in.</param>
    public static TrampolineBranch? Of(LogicalPlan plan, Func<LogicalPlan, bool> rows)
    {
        var known = new Dictionary<LogicalPlan, IReadOnlyList<Way>?>(ReferenceEqualityComparer.Instance);

        // The ways from the rows to the top of a plan. A filter over a UNION ALL is one over each arm.
        IReadOnlyList<Way>? Ways(LogicalPlan p)
        {
            if (!known.TryGetValue(p, out var ways))
            {
                ways = p switch
                {
                    _ when rows(p) => [new Way(null, p)],
                    FilterPlan f => Ways(f.Input)?.Select(w => new Way(w, f)).ToList(),
                    ProjectPlan r => Ways(r.Input)?.Select(w => new Way(w, r)).ToList(),
                    CteScanPlan c => Ways(c.Cte.Plan),
                    UnionAllPlan u => u.Branches.Aggregate(
                        (IReadOnlyList<Way>?)[],
                        (all, b) => all is null || Ways(b) is not { } more || all.Count + more.Count > MostWays ? null : [.. all, .. more.Select(w => As(w, u.Schema))]),
                    _ => null,
                };
                known[p] = ways;
            }

            return ways;
        }

        // An arm in the types of the UNION ALL: a column can be NULL if it can in another arm.
        static Way As(Way way, Schema schema)
        {
            var arm = way.Node.Schema;
            return Enumerable.Range(0, arm.Count).All(i => arm[i].Type.Equals(schema[i].Type))
                ? way
                : new Way(way, new ProjectPlan(
                    way.Node,
                    [.. arm.Columns.Select((c, i) => new ProjectionItem(new ResolvedColumn(i, c.Type), schema[i].Name, schema[i].Qualifier))],
                    schema));
        }

        return Ways(plan) is { Count: > 0 } found ? Tree(found.Select(w => w.Nodes()).ToList(), 0) : null;
    }

    // The ways from the node `from` on: what they have in common, once, then each on its own.
    private static TrampolineBranch Tree(List<List<Way>> ways, int from)
    {
        LogicalPlan steps = new ScanPlan("$rows", ways[0][from].Node.Schema);
        var at = from + 1;
        for (; ways.TrueForAll(w => w.Count > at && ReferenceEquals(w[at], ways[0][at])); at++)
        {
            steps = ways[0][at].Node switch
            {
                FilterPlan f => f with { Input = steps },
                ProjectPlan p => p with { Input = steps },
                var other => throw new InvalidOperationException($"unexpected {other.GetType().Name}"),
            };
        }

        // A row sent from here, and ways that go on: a way of no step for it.
        return ways.Count == 1
            ? new TrampolineBranch(Optimized(steps), [])
            : new TrampolineBranch(steps, [.. ways.GroupBy(w => w.Count > at ? w[at] : null).SelectMany(g => g.Key is null
                ? g.Select(_ => new TrampolineBranch(new ScanPlan("$rows", steps.Schema), []))
                : [Tree([.. g], at - 1)])]);
    }

    // Optimized, as long as it stays a chain.
    private static LogicalPlan Optimized(LogicalPlan chain)
    {
        var optimized = PlanOptimizer.Optimize(chain);
        for (var p = optimized; ;)
        {
            switch (p)
            {
                case FilterPlan f:
                    p = f.Input;
                    break;
                case ProjectPlan r:
                    p = r.Input;
                    break;
                default:
                    return p is ScanPlan ? optimized : chain;
            }
        }
    }

    // A node and the way to it from the rows; the same one for every way that comes by.
    private sealed record Way(Way? Before, LogicalPlan Node)
    {
        public List<Way> Nodes()
        {
            var nodes = Before?.Nodes() ?? [];
            nodes.Add(this);
            return nodes;
        }

        public bool Equals(Way? other) => ReferenceEquals(this, other);

        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }
}
