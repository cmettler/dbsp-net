// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Compiler;

/// <summary>
/// One lookup for all branches of a trampoline that look in the same table under the same key (docs/design-trampoline.md, One
/// lookup for all branches): a rewrite of the trampoline's program.
/// </summary>
/// <remarks>
/// <para>
/// <c>σ₁F ⋈ T ∪ σ₂F ⋈ T = (σ₁F ∪ σ₂F) ⋈ T</c>. The rows of several branches go through one join together, each with the number of the
/// branch it is from, and what a branch does with what it finds is an arm of a <c>CASE</c> over that number. So the table is there
/// once, and with several workers a tick has two exchanges, however many branches there are. The result is a plan like any other:
/// checkpoints, spilling and re-sharding know nothing of it.
/// </para>
/// <para>
/// A use is a join with a table, an outer join that keeps the rows, a semi- or anti-join, or a correlated scalar subquery. Two are
/// made one if they are of the same kind, look in the same table under the same columns, and neither needs what the other gives.
/// </para>
/// </remarks>
internal sealed class SharedLookups
{
    private const string UseName = "$use";

    private static readonly SqlType UseType = new SqlIntegerType(false);

    private readonly Dictionary<LogicalPlan, LogicalPlan> _tables = PlanCse.NewInterner();
    private readonly Dictionary<CteRef, LogicalPlan> _ctes = [];
    private readonly string _inFlight;
    private readonly bool _staged;

    // Who reads a node: null for what reads a body or a CTE.
    private readonly Dictionary<LogicalPlan, List<LogicalPlan?>> _readers = new(ReferenceEqualityComparer.Instance);
    private readonly List<LogicalPlan> _nodes = [];
    private List<LogicalPlan> _bodies;
    private List<Use> _uses = [];

    private SharedLookups(List<LogicalPlan> bodies, string inFlight, bool staged)
    {
        _bodies = bodies;
        _inFlight = inFlight;
        _staged = staged;
    }

    /// <summary>
    /// The optimized <paramref name="bodies"/> with their lookups shared; themselves if there are none to share. The CTEs they read
    /// are the program's own and change with them.
    /// </summary>
    /// <param name="bodies">Plans over tables only: <paramref name="inFlight"/>, the rows in flight, and what is looked up.</param>
    /// <param name="inFlight">The name of the rows in flight.</param>
    /// <param name="staged">Whether the program runs in rounds.</param>
    public static List<LogicalPlan> Share(List<LogicalPlan> bodies, string inFlight, bool staged)
    {
        var program = new SharedLookups(bodies, inFlight, staged);
        var isShared = false;
        while (true)
        {
            program.Survey();
            if (program.NextSame() is { } same)
            {
                program.ReadOne(same);
            }
            else if (program.NextAlike() is { } alike)
            {
                program.Join(alike);
            }
            else
            {
                break;
            }

            isShared = true;
        }

        if (!isShared)
        {
            return bodies;
        }

        foreach (var (cte, plan) in program._ctes)
        {
            (cte.Plan, cte.IsOptimized) = (plan, true);
        }

        return program._bodies;
    }

    // ---- Which uses are one ----

    // The program as it is now. What uses are made is a use like any other, so what follows them in each branch may be next.
    private void Survey()
    {
        _nodes.Clear();
        _readers.Clear();
        foreach (var body in _bodies)
        {
            Visit(body, null);
        }

        _uses = [.. _nodes.Select(UseOf).OfType<Use>()];
    }

    // Uses that look the same rows up. Not where what is found is compared as the reader sees it, so that a change it does not
    // see sends no row round (docs/design-trampoline.md, Lookups): then each reader has rows of its own.
    private List<Use>? NextSame() => Next(
        _uses.FindAll(u => _staged || u.Node is SemiJoinPlan or JoinPlan { JoinType: JoinType.Inner }),
        (u, others) => IsOfTheSameRows(u, others[0]));

    // Uses that look different rows up, none in what another finds. A use comes after those it needs.
    private List<Use>? NextAlike() => Next(_uses, (u, others) => others.TrueForAll(o => !Needs(u.Node, o.Node)));

    private static List<Use>? Next(List<Use> uses, Func<Use, List<Use>, bool> isOneWith)
    {
        for (var i = 0; i < uses.Count; i++)
        {
            var one = new List<Use> { uses[i] };
            foreach (var other in uses.Skip(i + 1))
            {
                if (other.IsLike(uses[i]) && isOneWith(other, one))
                {
                    one.Add(other);
                }
            }

            if (one.Count > 1)
            {
                return one;
            }
        }

        return null;
    }

    // Notes the nodes of a plan, what they read first. A loop in a branch is a program of its own.
    private void Visit(LogicalPlan plan, LogicalPlan? reader)
    {
        if (_readers.TryGetValue(plan, out var readers))
        {
            readers.Add(reader);
            return;
        }

        _readers[plan] = [reader];
        if (plan is CteScanPlan c)
        {
            if (_ctes.TryGetValue(c.Cte, out var known))
            {
                if (!_readers.ContainsKey(known))
                {
                    Visit(known, null);
                }
            }
            else
            {
                Visit(_ctes[c.Cte] = PlanToCircuit.OptimizedBody(c.Cte), null);
            }
        }
        else if (plan is not RecursivePlan)
        {
            PlanToCircuit.ForEachChild(plan, child => Visit(child, plan));
        }

        _nodes.Add(plan);
    }

    private bool Needs(LogicalPlan plan, LogicalPlan other)
    {
        var seen = new HashSet<LogicalPlan>(ReferenceEqualityComparer.Instance);
        return Search(plan);

        bool Search(LogicalPlan p)
        {
            if (ReferenceEquals(p, other))
            {
                return true;
            }

            if (!seen.Add(p))
            {
                return false;
            }

            if (p is CteScanPlan c)
            {
                return Search(_ctes.GetValueOrDefault(c.Cte, c.Cte.Plan));
            }

            var found = false;
            PlanToCircuit.ForEachChild(p, child => found = found || Search(child));
            return found;
        }
    }

    /// <summary>A plan that looks the rows of another up in a table.</summary>
    /// <param name="Node">The plan.</param>
    /// <param name="Rows">Those rows.</param>
    /// <param name="Table">The table, of which the plan may read some columns only. One table is one instance.</param>
    /// <param name="Columns">These columns.</param>
    /// <param name="Keys">What a row is looked up by, in the order of the table's columns.</param>
    /// <param name="Residual">What a pair has to satisfy besides: over the rows' columns and then all of the table's.</param>
    /// <param name="Output">The columns of the plan's result, in the same.</param>
    private sealed record Use(
        LogicalPlan Node, LogicalPlan Rows, LogicalPlan Table, int[] Columns, List<Key> Keys, ResolvedExpression? Residual, List<ResolvedExpression> Output)
    {
        public bool IsLike(Use other) =>
            ReferenceEquals(Table, other.Table)
            && Keys.Count == other.Keys.Count
            && Keys.Zip(other.Keys).All(k =>
                k.First.Column == k.Second.Column && k.First.NullSafe == k.Second.NullSafe && IsSameType(k.First.Probe.Type, k.Second.Probe.Type))
            && (Node, other.Node) switch
            {
                (JoinPlan a, JoinPlan b) => (a.JoinType == JoinType.Inner) == (b.JoinType == JoinType.Inner),
                (SemiJoinPlan a, SemiJoinPlan b) => a.IsAnti == b.IsAnti,
                (CorrelatedScalarSubqueryJoinPlan a, CorrelatedScalarSubqueryJoinPlan b) =>
                    Columns[a.ScalarColumnIndex] == other.Columns[b.ScalarColumnIndex] && PlanCse.ExprEqual(a.EmptyValue, b.EmptyValue),
                _ => false,
            };
    }

    private readonly record struct Key(ResolvedExpression Probe, int Column, SqlType Type, bool NullSafe);

    private Use? UseOf(LogicalPlan plan) => plan switch
    {
        JoinPlan { JoinType: JoinType.Inner or JoinType.LeftOuter } j when IsTable(j.Right) && !IsTable(j.Left) => OfJoin(j, rowsFirst: true),
        JoinPlan { JoinType: JoinType.Inner or JoinType.RightOuter } j when IsTable(j.Left) && !IsTable(j.Right) => OfJoin(j, rowsFirst: false),
        SemiJoinPlan sj when IsTable(sj.Subquery) && !IsTable(sj.Input) => Of(sj, sj.Input, sj.Subquery, sj.EquiKeys, []),
        CorrelatedScalarSubqueryJoinPlan s when IsTable(s.Subquery) && !IsTable(s.Input) =>
            Of(s, s.Input, s.Subquery, s.CorrelationKeys, [new(s.ScalarColumnIndex, s.Schema[^1].Type)]),
        _ => null,
    };

    private Use OfJoin(JoinPlan j, bool rowsFirst)
    {
        var (rows, table) = rowsFirst ? (j.Left, j.Right) : (j.Right, j.Left);
        var keys = j.EquiKeys.Select(e =>
        {
            var (row, entry) = rowsFirst ? (e.LeftIndex, e.RightIndex) : (e.RightIndex, e.LeftIndex);
            return new Key(new ResolvedColumn(row, rows.Schema[row].Type), entry, e.KeyType, j.AllowNullKeys);
        });
        var (whole, columns) = TableOf(table);

        // The join's columns as the rows' and then the table's.
        var first = j.Left.Schema.Count;
        ResolvedExpression Column(int i) => new ResolvedColumn(
            (i < first) == rowsFirst
                ? (rowsFirst ? i : i - first)
                : rows.Schema.Count + columns[rowsFirst ? i - first : i],
            j.Schema[i].Type);
        var output = Enumerable.Range(0, j.Schema.Count).Select(Column).ToList();
        return new Use(j, rows, whole, columns, Ordered(keys, columns), j.Residual is null ? null : Over(j.Residual, output), output);
    }

    private Use Of(LogicalPlan plan, LogicalPlan rows, LogicalPlan table, IReadOnlyList<SemiJoinEqui> equi, List<ResolvedColumn> found)
    {
        var (whole, columns) = TableOf(table);
        return new Use(
            plan,
            rows,
            whole,
            columns,
            Ordered(equi.Select(k => new Key(k.OuterKey, k.InnerColumnIndex, k.Type, k.NullSafe)), columns),
            null,
            [
                .. rows.Schema.Columns.Select((c, i) => new ResolvedColumn(i, c.Type)),
                .. found.Select(f => f with { Index = rows.Schema.Count + columns[f.Index] }),
            ]);
    }

    private static List<Key> Ordered(IEnumerable<Key> keys, int[] columns) =>
        [.. keys.Select(k => k with { Column = columns[k.Column] }).OrderBy(k => k.Column)];

    // All that does not read the rows in flight is a table; filters and projections may have been pushed down to it.
    private bool IsTable(LogicalPlan plan) => plan switch
    {
        ScanPlan s => s.TableName != _inFlight,
        FilterPlan f => IsTable(f.Input),
        ProjectPlan p => IsTable(p.Input),
        _ => false,
    };

    private (LogicalPlan Table, int[] Columns) TableOf(LogicalPlan plan)
    {
        int[]? columns = null;
        if (plan is ProjectPlan p && p.Projections.All(i => i.Expression is ResolvedColumn))
        {
            columns = [.. p.Projections.Select(i => ((ResolvedColumn)i.Expression).Index)];
            plan = p.Input;
        }

        return (PlanCse.Canonicalize(plan, _tables), columns ?? [.. Enumerable.Range(0, plan.Schema.Count)]);
    }

    // ---- Making them one ----

    // Whether two uses look the same rows up, whatever columns of them they have, by the same and with the same condition.
    private bool IsOfTheSameRows(Use a, Use b)
    {
        var (x, y) = (SourceOf(a.Rows), SourceOf(b.Rows));
        return IsSame(x.Plan, y.Plan)
            && x.Conjuncts.Count == y.Conjuncts.Count
            && x.Conjuncts.Zip(y.Conjuncts).All(c => PlanCse.ExprEqual(c.First, c.Second))
            && IsByTheSame([Probes(a, x), Probes(b, y)], a)
            && PlanCse.ExprEqual(Residual(a, x), Residual(b, y));

        static ResolvedExpression? Residual(Use u, Source of) => u.Residual is null ? null : Over(u.Residual, [.. of.Columns, .. ColumnsOf(u.Table, of.Plan.Schema.Count)]);
    }

    // All read the first one, with the columns that any of them has.
    private void ReadOne(List<Use> uses)
    {
        var use = uses[0];
        var sources = uses.ConvertAll(u => SourceOf(u.Rows));
        var source = sources[0];
        var probes = Probes(use, source);
        var residual = use.Residual is null ? null : Over(use.Residual, [.. source.Columns, .. ColumnsOf(use.Table, source.Plan.Schema.Count)]);
        var (rows, now) = Narrowed(
            source.Conjuncts.Count == 0 ? source.Plan : new FilterPlan(source.Plan, ExpressionRewriter.AndAll(source.Conjuncts)),
            sources.SelectMany(s => s.Columns).Concat(probes).Append(residual));
        var (table, columns) = Narrowed(use, uses.SelectMany(u => u.Columns));
        List<ResolvedExpression?> found = [.. now, .. Found(use, rows, columns)];
        var one = Lookup(
            use, new TogetherRows(rows, -1, [], probes.ConvertAll(p => Over(p, now)), []), table, columns, residual is null ? null : Over(residual, found));
        var replaced = new Dictionary<LogicalPlan, LogicalPlan>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < uses.Count; i++)
        {
            var (node, own) = (uses[i].Node, sources[i].Columns.ConvertAll(c => (ResolvedExpression?)Over(c, now)));
            own.AddRange(found.Skip(now.Count));
            replaced[node] = new ProjectPlan(one, [.. uses[i].Output.Select((e, c) => new ProjectionItem(Over(e, own), node.Schema[c].Name))], node.Schema);
        }

        Replace(replaced);
    }

    private static List<ResolvedExpression> Probes(Use use, Source of) => use.Keys.ConvertAll(k => Over(k.Probe, of.Columns));

    // A join's keys are columns.
    private static bool IsByTheSame(List<List<ResolvedExpression>> probes, Use use) =>
        probes.TrueForAll(p => p.Zip(probes[0]).All(q => PlanCse.ExprEqual(q.First, q.Second)))
        && (use.Node is not JoinPlan || probes[0].TrueForAll(p => p is ResolvedColumn));

    private static IEnumerable<ResolvedExpression> ColumnsOf(LogicalPlan plan, int from = 0) =>
        plan.Schema.Columns.Select((c, i) => new ResolvedColumn(from + i, c.Type));

    // The table's columns behind the rows', of which there are now some.
    private static IEnumerable<ResolvedExpression?> Found(Use use, LogicalPlan rows, int[] columns) =>
        use.Table.Schema.Columns.Select((c, i) => Array.IndexOf(columns, i) is >= 0 and var at ? new ResolvedColumn(rows.Schema.Count + at, c.Type) : null);

    // Rows with those of their columns that are read (beyond them are a table's), and what each column is now.
    private static (LogicalPlan Rows, List<ResolvedExpression?> Now) Narrowed(LogicalPlan rows, IEnumerable<ResolvedExpression?> read)
    {
        List<int> kept = [.. read.OfType<ResolvedExpression>().SelectMany(ExpressionRewriter.CollectColumnIndices).Where(c => c < rows.Schema.Count).Distinct().Order()];
        List<ResolvedExpression?> now = [.. rows.Schema.Columns.Select((c, i) => kept.IndexOf(i) is >= 0 and var at ? new ResolvedColumn(at, c.Type) : null)];
        return (kept.Count == rows.Schema.Count ? rows : Columns(rows, kept), now);
    }

    private static ProjectPlan Columns(LogicalPlan of, IReadOnlyCollection<int> columns) => new(
        of, [.. columns.Select(c => new ProjectionItem(new ResolvedColumn(c, of.Schema[c].Type), of.Schema[c].Name))], of.Schema.SubsetByIndex([.. columns]));

    // The table with some of its columns, and those of the key.
    private static (LogicalPlan Table, int[] Columns) Narrowed(Use use, IEnumerable<int> read)
    {
        int[] columns = [.. read.Concat(use.Keys.Select(k => k.Column)).Distinct().Order()];
        return (columns.Length == use.Table.Schema.Count ? use.Table : Columns(use.Table, columns), columns);
    }

    private void Join(List<Use> uses)
    {
        var gives = uses.ConvertAll(GivesOf);
        var rows = AsTheyAre(uses, gives) ?? Numbered(uses, gives);
        var (table, columns) = Narrowed(uses[0], uses.SelectMany(
            (u, i) => gives[i].Read().Where(c => c >= u.Rows.Schema.Count).Select(c => c - u.Rows.Schema.Count)));

        // What the columns of a use are now.
        var found = uses.Select((u, i) => (IReadOnlyList<ResolvedExpression?>)[.. rows.Columns[i], .. Found(u, rows.Plan, columns)]).ToList();
        var residuals = uses.Select((u, i) => u.Residual is null ? null : Over(u.Residual, found[i])).ToList();
        var plan = Lookup(uses[0], rows, table, columns, residuals.TrueForAll(r => r is null) ? null : rows.Case(residuals.ConvertAll(r => r ?? Truth)));

        var filters = gives.Select((g, i) => g.Filter is null ? null : Over(g.Filter, found[i])).ToList();
        if (filters.Exists(f => f is not null))
        {
            plan = new FilterPlan(plan, rows.Case(filters.ConvertAll(f => f ?? Truth)));
        }

        var values = gives.Select((g, i) => g.Values.ConvertAll(v => Over(v, found[i]))).ToList();
        Replace(TogetherIn(gives) is { } union
            ? new(ReferenceEqualityComparer.Instance) { [union] = TogetherAgain(union, gives, plan, rows, values) }
            : Apart(gives, plan, rows, values));
    }

    /// <summary>What becomes of what a use finds: the filter and the projection that alone read it, <paramref name="Top"/> the last of
    /// them, over the columns of <see cref="Use.Output"/>.</summary>
    private sealed record Gives(LogicalPlan Top, ResolvedExpression? Filter, List<ResolvedExpression> Values, ResolvedExpression? Residual)
    {
        public HashSet<int> Read()
        {
            var read = new HashSet<int>();
            foreach (var e in Values.Append(Filter).Append(Residual).OfType<ResolvedExpression>())
            {
                read.UnionWith(ExpressionRewriter.CollectColumnIndices(e));
            }

            return read;
        }
    }

    private Gives GivesOf(Use use)
    {
        var top = use.Node;
        ResolvedExpression? filter = null;
        if (OnlyReader(top) is FilterPlan f)
        {
            (top, filter) = (f, Over(f.Predicate, use.Output));
        }

        return OnlyReader(top) is ProjectPlan p
            ? new Gives(p, filter, [.. p.Projections.Select(i => Over(i.Expression, use.Output))], use.Residual)
            : new Gives(top, filter, use.Output, use.Residual);
    }

    private LogicalPlan? OnlyReader(LogicalPlan plan) => _readers[plan] is [{ } reader] ? reader : null;

    /// <summary>The rows of several uses in one plan.</summary>
    /// <param name="Plan">The plan.</param>
    /// <param name="Column">The column that says which use a row is of,</param>
    /// <param name="Uses">and what it then is.</param>
    /// <param name="Probes">What a row is looked up by.</param>
    /// <param name="Columns">Per use, what its rows' columns are; null for one that nobody reads.</param>
    private sealed record TogetherRows(
        LogicalPlan Plan, int Column, List<ResolvedLiteral> Uses, List<ResolvedExpression> Probes, List<List<ResolvedExpression?>> Columns)
    {
        /// <summary>For a row of each use, its expression of <paramref name="each"/>.</summary>
        public ResolvedExpression Case(List<ResolvedExpression> each) => CaseOver(IsOf, each, null);

        public ResolvedExpression IsOf(int use) => IsEqual(new ResolvedColumn(Column, Plan.Schema[Column].Type), Uses[use]);
    }

    // The arm that most have is the ELSE, so that what all do the same is no CASE. With `none` there may be rows of no use.
    private static ResolvedExpression CaseOver(Func<int, ResolvedExpression> isOf, List<ResolvedExpression> each, ResolvedExpression? none)
    {
        var otherwise = none ?? each.MaxBy(e => each.Count(o => PlanCse.ExprEqual(e, o)))!;
        var arms = Enumerable.Range(0, each.Count).Where(i => none is not null || !PlanCse.ExprEqual(each[i], otherwise))
            .Select(i => new ResolvedCaseClause(isOf(i), each[i])).ToList();
        return arms.Count == 0
            ? otherwise
            : new ResolvedCaseWhen(arms, otherwise, otherwise.Type.WithNullable(otherwise.Type.Nullable || each.Exists(e => e.Type.Nullable)));
    }

    /// <summary>Rows that are different ones of the same relation, a column says which, and are looked up by the same: the usual
    /// case, the branches' rows in flight.</summary>
    private TogetherRows? AsTheyAre(List<Use> uses, List<Gives> gives)
    {
        var sources = uses.ConvertAll(u => SourceOf(u.Rows));
        var probes = uses.Select((u, i) => Probes(u, sources[i])).ToList();
        if (!sources.TrueForAll(s => IsSame(s.Plan, sources[0].Plan)) || !IsByTheSame(probes, uses[0]))
        {
            return null;
        }

        var labels = sources.ConvertAll(s => s.Labels());
        var column = labels[0].Keys.FirstOrDefault(
            c => labels.TrueForAll(l => l.ContainsKey(c)) && labels.Select(l => l[c].Value).Distinct().Count() == uses.Count, -1);
        if (column < 0)
        {
            return null;
        }

        var plan = sources[0].Plan;
        var others = sources.ConvertAll(s => s.Conjuncts.Where(c => !IsLabel(c, column, s.Labels()[column])).ToList());
        ResolvedExpression IsOf(int i) => IsEqual(new ResolvedColumn(column, plan.Schema[column].Type), labels[i][column]);
        var rows = new FilterPlan(
            plan,
            others.TrueForAll(o => o.Count == 0)
                ? Enumerable.Range(0, uses.Count).Select(IsOf).Aggregate((a, b) => new ResolvedBinary(BinaryOperator.Or, a, b, a.Type))
                : CaseOver(IsOf, others.ConvertAll(o => o.Count == 0 ? Truth : ExpressionRewriter.AndAll(o)), Falsehood));

        // Of the columns those that are read; the one that says which use is the same for all rows of a use.
        var columns = uses.Select((u, i) => Read(u, gives[i], c => sources[i].Columns[c] is ResolvedColumn r && r.Index == column ? labels[i][column] : sources[i].Columns[c]))
            .ToList();
        var (kept, now) = Narrowed(rows, columns.SelectMany(c => c).Concat(probes[0]).Append(new ResolvedColumn(column, plan.Schema[column].Type)));
        return new TogetherRows(
            kept,
            ((ResolvedColumn)now[column]!).Index,
            labels.ConvertAll(l => l[column]),
            probes[0].ConvertAll(p => Over(p, now)),
            columns.ConvertAll(c => c.ConvertAll(e => e is null ? null : Over(e, now))));
    }

    /// <summary>Any rows: with the number of the use, what they are looked up by, and their other columns, those of different uses in
    /// one where they are of one type.</summary>
    private TogetherRows Numbered(List<Use> uses, List<Gives> gives)
    {
        var keys = uses[0].Keys.Count;
        var slots = new List<SqlType>();
        var values = new List<Dictionary<int, ResolvedExpression>>();
        var columns = new List<List<ResolvedExpression?>>();
        for (var i = 0; i < uses.Count; i++)
        {
            var use = uses[i];
            var constants = SourceOf(use.Rows);
            var labels = constants.Labels();
            var taken = new Dictionary<int, ResolvedExpression>();
            values.Add(taken);
            columns.Add(Read(use, gives[i], c =>
            {
                var type = use.Rows.Schema[c].Type;
                if (constants.Columns[c] is ResolvedLiteral same)
                {
                    return same;
                }

                if (constants.Columns[c] is ResolvedColumn source && labels.TryGetValue(source.Index, out var label))
                {
                    return label;
                }

                if (use.Keys.FindIndex(k => k.Probe is ResolvedColumn p && p.Index == c) is >= 0 and var key)
                {
                    return new ResolvedColumn(1 + key, type);
                }

                var slot = Enumerable.Range(0, slots.Count).FirstOrDefault(s => !taken.ContainsKey(s) && IsSameType(slots[s], type), slots.Count);
                if (slot == slots.Count)
                {
                    slots.Add(type);
                }

                taken[slot] = new ResolvedColumn(c, type);
                return new ResolvedColumn(1 + keys + slot, type);
            }));
        }

        var schema = new Schema(
            [
                new SchemaColumn(UseName, UseType),
                .. Enumerable.Range(0, keys).Select(k => Slot("$key" + Text(k), uses[0].Keys[k].Probe.Type, uses.ConvertAll(u => (ResolvedExpression?)u.Keys[k].Probe))),
                .. slots.Select((t, s) => Slot("$column" + Text(s), t, values.ConvertAll(v => v.GetValueOrDefault(s)))),
            ]);
        return new TogetherRows(
            new UnionAllPlan(
                [.. uses.Select((u, i) => new ProjectPlan(
                    u.Rows,
                    [
                        new ProjectionItem(Number(i), UseName),
                        .. u.Keys.Select((k, j) => new ProjectionItem(k.Probe, schema[1 + j].Name)),
                        .. slots.Select((t, s) => new ProjectionItem(
                            values[i].GetValueOrDefault(s) ?? Null(t), schema[1 + keys + s].Name)),
                    ],
                    schema))],
                schema),
            0,
            [.. Enumerable.Range(0, uses.Count).Select(Number)],
            [.. Enumerable.Range(1, keys).Select(k => new ResolvedColumn(k, schema[k].Type))],
            columns);

        static ResolvedLiteral Number(int use) => new(LiteralKind.Integer, use, UseType);
        static SchemaColumn Slot(string name, SqlType type, List<ResolvedExpression?> of) =>
            new(name, type.WithNullable(of.Exists(e => e is null || e.Type.Nullable)));
    }

    private static List<ResolvedExpression?> Read(Use use, Gives gives, Func<int, ResolvedExpression> value)
    {
        var read = gives.Read();
        return [.. Enumerable.Range(0, use.Rows.Schema.Count).Select(c => read.Contains(c) ? value(c) : null)];
    }

    private static LogicalPlan Lookup(Use use, TogetherRows rows, LogicalPlan table, int[] columns, ResolvedExpression? residual)
    {
        int At(Key k) => Array.IndexOf(columns, k.Column);
        List<SemiJoinEqui> Equi() => [.. use.Keys.Select((k, i) => new SemiJoinEqui(rows.Probes[i], At(k), k.Type, k.NullSafe))];
        switch (use.Node)
        {
            case JoinPlan j:
                var isInner = j.JoinType == JoinType.Inner;
                return new JoinPlan(
                    rows.Plan,
                    table,
                    isInner ? JoinType.Inner : JoinType.LeftOuter,
                    [.. use.Keys.Select((k, i) => new JoinEquality(((ResolvedColumn)rows.Probes[i]).Index, At(k), k.Type))],
                    residual,
                    rows.Plan.Schema.Concat(isInner ? table.Schema : new Schema([.. table.Schema.Columns.Select(c => c with { Type = c.Type.WithNullable(true) })])),
                    j.AllowNullKeys);
            case SemiJoinPlan sj:
                return new SemiJoinPlan(rows.Plan, table, Equi(), sj.IsAnti);
            case CorrelatedScalarSubqueryJoinPlan s:
                // Its result has the one value behind the rows, which is where the callers look for the table's columns: there are the
                // keys before it, unless it is asked for by its place.
                var value = Array.IndexOf(columns, use.Columns[s.ScalarColumnIndex]);
                var plan = new CorrelatedScalarSubqueryJoinPlan(
                    rows.Plan, table, Equi(), value, rows.Plan.Schema.Concat(new Schema([s.Schema[^1]])), s.EmptyValue);
                return new ProjectPlan(
                    plan,
                    [
                        .. rows.Plan.Schema.Columns.Select((c, i) => new ProjectionItem(new ResolvedColumn(i, c.Type), c.Name)),
                        .. columns.Select((c, i) => new ProjectionItem(
                            i == value
                                ? new ResolvedColumn(rows.Plan.Schema.Count, s.Schema[^1].Type)
                                : Null(table.Schema[i].Type),
                            table.Schema[i].Name)),
                    ],
                    rows.Plan.Schema.Concat(new Schema(
                        [.. table.Schema.Columns.Select((c, i) => c with { Type = i == value ? s.Schema[^1].Type : c.Type.WithNullable(true) })])));
            default:
                throw new InvalidOperationException($"internal: no lookup {use.Node.GetType().Name}");
        }
    }

    // ---- What reads them ----

    // The union that reads what all of them give, and nothing else does: as a rule all that the branches send.
    private UnionAllPlan? TogetherIn(List<Gives> gives) =>
        OnlyReader(gives[0].Top) is UnionAllPlan union
        && gives.TrueForAll(g => ReferenceEquals(OnlyReader(g.Top), union)
            && g.Values.Select((v, i) => IsSameType(v.Type, union.Schema[i].Type)).All(same => same))
            ? union
            : null;

    private static UnionAllPlan TogetherAgain(
        UnionAllPlan union, List<Gives> gives, LogicalPlan plan, TogetherRows rows, List<List<ResolvedExpression>> values)
    {
        var together = new ProjectPlan(
            plan, [.. union.Schema.Columns.Select((c, i) => new ProjectionItem(rows.Case(values.ConvertAll(v => v[i])), c.Name))], union.Schema);
        var tops = gives.Select(g => g.Top).ToHashSet(ReferenceEqualityComparer.Instance);
        return union with { Branches = [.. union.Branches.Where(b => !tops.Contains(b)), together] };
    }

    // Else each reads its own, by the number of the use.
    private Dictionary<LogicalPlan, LogicalPlan> Apart(
        List<Gives> gives, LogicalPlan plan, TogetherRows rows, List<List<ResolvedExpression>> values)
    {
        var use = new ResolvedColumn(rows.Column, rows.Plan.Schema[rows.Column].Type);
        var slots = new List<List<ResolvedExpression?>>();
        var at = values.ConvertAll(of =>
        {
            var taken = new HashSet<int>();
            var index = values.IndexOf(of);
            return of.ConvertAll(value =>
            {
                if (value is ResolvedLiteral)
                {
                    return value;
                }

                var slot = Enumerable.Range(0, slots.Count).FirstOrDefault(s => !taken.Contains(s) && IsSameType(slots[s].OfType<ResolvedExpression>().First().Type, value.Type), slots.Count);
                if (slot == slots.Count)
                {
                    slots.Add([.. values.Select(_ => (ResolvedExpression?)null)]);
                }

                taken.Add(slot);
                slots[slot][index] = value;
                return new ResolvedColumn(1 + slot, value.Type);
            });
        });

        // A use without a value for a slot does not mind what is there, but another's expression may fail for its rows.
        var items = slots.ConvertAll(s =>
        {
            var any = s.OfType<ResolvedExpression>().First();
            return rows.Case(s.ConvertAll(v => v ?? (any is ResolvedColumn ? any : Null(any.Type))));
        });
        var schema = new Schema([new SchemaColumn(UseName, use.Type), .. items.Select((e, i) => new SchemaColumn("$column" + Text(i), e.Type))]);
        var shared = new ProjectPlan(plan, [new ProjectionItem(use, UseName), .. items.Select((e, i) => new ProjectionItem(e, schema[1 + i].Name))], schema);

        var replaced = new Dictionary<LogicalPlan, LogicalPlan>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < gives.Count; i++)
        {
            var top = gives[i].Top;
            replaced[top] = new ProjectPlan(
                new FilterPlan(shared, IsEqual(new ResolvedColumn(0, use.Type), rows.Uses[i])),
                [.. at[i].Select((e, c) => new ProjectionItem(e, top.Schema[c].Name))],
                top.Schema);
        }

        return replaced;
    }

    private void Replace(Dictionary<LogicalPlan, LogicalPlan> replaced)
    {
        var done = new Dictionary<LogicalPlan, LogicalPlan>(ReferenceEqualityComparer.Instance);
        _bodies = _bodies.ConvertAll(Map);
        foreach (var cte in _ctes.Keys.ToList())
        {
            _ctes[cte] = Map(_ctes[cte]);
        }

        LogicalPlan Map(LogicalPlan plan)
        {
            if (!done.TryGetValue(plan, out var mapped))
            {
                done[plan] = mapped = replaced.GetValueOrDefault(plan) ?? RankTopK.MapChildren(plan, Map);
            }

            return mapped;
        }
    }

    // ---- Where rows come from ----

    /// <summary>A plan as a relation, what its rows satisfy, and what its columns are there: the relation's, or constants.</summary>
    private sealed record Source(LogicalPlan Plan, List<ResolvedExpression> Conjuncts, List<ResolvedExpression> Columns)
    {
        /// <summary>The relation's columns that are the same number in all of the rows.</summary>
        public Dictionary<int, ResolvedLiteral> Labels()
        {
            var labels = new Dictionary<int, ResolvedLiteral>();
            foreach (var c in Conjuncts)
            {
                if (LabelOf(c) is { } label)
                {
                    labels.TryAdd(label.Column, label.Value);
                }
            }

            return labels;
        }
    }

    private Source SourceOf(LogicalPlan plan)
    {
        switch (plan)
        {
            case FilterPlan f:
                var filtered = SourceOf(f.Input);
                return filtered with { Conjuncts = [.. filtered.Conjuncts, .. ExpressionRewriter.SplitAnd(Over(f.Predicate, filtered.Columns))] };
            case ProjectPlan p when p.Projections.All(i => i.Expression is ResolvedColumn or ResolvedLiteral):
                var projected = SourceOf(p.Input);
                return projected with { Columns = [.. p.Projections.Select(i => Over(i.Expression, projected.Columns))] };
            case CteScanPlan c when _ctes.TryGetValue(c.Cte, out var body) && SourceOf(body) is { Plan: ScanPlan or CteScanPlan } read:
                return read;
            default:
                return new Source(plan, [], [.. plan.Schema.Columns.Select((c, i) => new ResolvedColumn(i, c.Type))]);
        }
    }

    // Whether two plans give the same rows. Those further down that do are one by the time it matters.
    private static bool IsSame(LogicalPlan a, LogicalPlan b) => ReferenceEquals(a, b) || (a, b) switch
    {
        (ScanPlan x, ScanPlan y) => x.TableName == y.TableName,
        (CteScanPlan x, CteScanPlan y) => ReferenceEquals(x.Cte, y.Cte),
        (FilterPlan x, FilterPlan y) => PlanCse.ExprEqual(x.Predicate, y.Predicate) && IsSame(x.Input, y.Input),
        (ProjectPlan x, ProjectPlan y) => x.Projections.Count == y.Projections.Count
            && x.Projections.Zip(y.Projections).All(p => PlanCse.ExprEqual(p.First.Expression, p.Second.Expression)) && IsSame(x.Input, y.Input),
        _ => false,
    };

    private static (int Column, ResolvedLiteral Value)? LabelOf(ResolvedExpression e) =>
        e is ResolvedBinary { Operator: BinaryOperator.Equal, Left: ResolvedColumn c, Right: ResolvedLiteral { Value: not null } v }
        && c.Type is SqlIntegerType or SqlBigintType && IsSameType(c.Type, v.Type)
            ? (c.Index, v)
            : null;

    private static bool IsLabel(ResolvedExpression e, int column, ResolvedLiteral value) =>
        LabelOf(e) is { } label && label.Column == column && Equals(label.Value.Value, value.Value);

    // ---- Expressions ----

    private static ResolvedLiteral Truth { get; } = new(LiteralKind.Boolean, true, new SqlBooleanType(false));

    private static ResolvedLiteral Falsehood { get; } = new(LiteralKind.Boolean, false, new SqlBooleanType(false));

    private static ResolvedLiteral Null(SqlType type) => new(LiteralKind.Null, null, type.WithNullable(true));

    private static ResolvedBinary IsEqual(ResolvedExpression column, ResolvedLiteral value) =>
        new(BinaryOperator.Equal, column, value, new SqlBooleanType(column.Type.Nullable));

    private static bool IsSameType(SqlType a, SqlType b) => a.WithNullable(false).EqualsExactly(b.WithNullable(false));

    private static string Text(int i) => i.ToString(CultureInfo.InvariantCulture);

    private static ResolvedExpression Over(ResolvedExpression e, IReadOnlyList<ResolvedExpression?> columns) =>
        ExpressionRewriter.SubstituteViaProjection(e, columns.Select(c => new ProjectionItem(c!, "")).ToList());
}
