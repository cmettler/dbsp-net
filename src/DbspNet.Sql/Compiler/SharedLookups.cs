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
/// <c>R₁ ⋈ T ∪ R₂ ⋈ T = (R₁ ∪ R₂) ⋈ T</c>. The rows of several branches go through one join together, each with the number of the
/// use it is of, and what is found goes by that number to where the use goes on, with a filter and a projection of its own. So the
/// table is there once, and with several workers a tick has two exchanges, however many branches there are. The result is a plan
/// like any other: checkpoints, spilling and re-sharding know nothing of it, and that the uses take what is theirs in one pass is
/// the compiler's matter (<see cref="PlanToCircuit"/>, Dispatch).
/// </para>
/// <para>
/// A use is a join with a table, an outer join that keeps the rows, a semi- or anti-join, or a correlated scalar subquery. Two are
/// made one if they are of the same kind, look in the same table under the same columns, and neither needs what the other gives.
/// A table of which other columns are read is another one: under a key it has other rows, those that differ in what is read. A
/// lookup in a table with the columns of both would find each pair of them, up to as many as there are of the one times of the
/// other, where each on its own finds its few.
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

    // Of the program as it is now, what has been asked: which uses are under a plan, a bit for each, which number each use has there,
    // where the rows of a plan come from, and what is read of the rows of a use.
    private readonly Dictionary<LogicalPlan, ulong[]> _under = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LogicalPlan, int> _numbers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LogicalPlan, Source> _sources = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LogicalPlan, HashSet<int>> _readOfRows = new(ReferenceEqualityComparer.Instance);

    private SharedLookups(List<LogicalPlan> bodies, string inFlight, bool staged)
    {
        _bodies = bodies;
        _inFlight = inFlight;
        _staged = staged;
    }

    /// <summary>
    /// The optimized <paramref name="bodies"/> with their lookups shared. The CTEs they read are the program's own: they are optimized,
    /// too, and change with them.
    /// </summary>
    /// <param name="bodies">Plans over tables only: <paramref name="inFlight"/>, the rows in flight, and what is looked up.</param>
    /// <param name="inFlight">The name of the rows in flight.</param>
    /// <param name="staged">Whether the program runs in rounds.</param>
    public static List<LogicalPlan> Share(List<LogicalPlan> bodies, string inFlight, bool staged)
    {
        var program = new SharedLookups(bodies, inFlight, staged);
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
        _under.Clear();
        _numbers.Clear();
        _sources.Clear();
        _readOfRows.Clear();
        foreach (var body in _bodies)
        {
            Visit(body, null);
        }

        _uses = [.. _nodes.Select(UseOf).OfType<Use>().Select(u => u with { Gives = GivesOf(u) })];
        foreach (var use in _uses)
        {
            _numbers.Add(use.Node, _numbers.Count);
        }
    }

    // Uses that look the same rows up, of which one reads all the columns that any of them reads: the others would have fewer
    // rows, where some differ in what they do not read, but it has as many. Behind a lookup without rounds all have to read the same:
    // a change of what only one of them reads takes the rows of the others back, too, and brings them again.
    private List<Use>? NextSame() => Next(
        _uses,
        (u, others) => IsOfTheSameRows(u, others[0]) && others.TrueForAll(o => ReadOfRows(u) is var a && ReadOfRows(o) is var b
            && (_staged || SourceOf(u.Rows).Plan is ScanPlan ? a.IsSubsetOf(b) || b.IsSubsetOf(a) : a.SetEquals(b))));

    // Uses that look different rows up, none in what another finds.
    private List<Use>? NextAlike() => Next(_uses, (u, others) => others.TrueForAll(o => !Needs(u.Node, o.Node) && !Needs(o.Node, u.Node)));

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
        var (word, bit) = Math.DivRem(_numbers[other], 64);
        return ((Under(plan)[word] >> bit) & 1) != 0;

        // Also in the bodies of a loop, and in what they read.
        ulong[] Under(LogicalPlan p)
        {
            if (_under.TryGetValue(p, out var under))
            {
                return under;
            }

            _under[p] = under = new ulong[(_uses.Count + 63) / 64];
            if (p is CteScanPlan c)
            {
                Add(_ctes.GetValueOrDefault(c.Cte, c.Cte.Plan));
            }
            else
            {
                PlanToCircuit.ForEachChild(p, Add);
            }

            if (_numbers.TryGetValue(p, out var number))
            {
                under[number / 64] |= 1UL << (number % 64);
            }

            return under;

            void Add(LogicalPlan child)
            {
                var more = Under(child);
                for (var i = 0; i < under.Length; i++)
                {
                    under[i] |= more[i];
                }
            }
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
        private readonly Gives _gives = null!;

        /// <summary>What becomes of what it finds.</summary>
        public Gives Gives
        {
            get => _gives;
            init
            {
                _gives = value;
                Found = [.. value.Read().Where(c => c >= Rows.Schema.Count).Select(c => c - Rows.Schema.Count).Concat(NamedBy(this)).Concat(ValueReads(this)).Concat(Keys.Select(k => k.Column)).Distinct().Order()];
            }
        }

        /// <summary>The columns of the table that are read there, and the key's.</summary>
        public int[] Found { get; private init; } = [];

        public bool IsLike(Use other) =>
            ReferenceEquals(Table, other.Table)
            && Found.AsSpan().SequenceEqual(other.Found)
            && Keys.Count == other.Keys.Count
            && Keys.Zip(other.Keys).All(k =>
                k.First.Column == k.Second.Column && k.First.NullSafe == k.Second.NullSafe && IsSameType(k.First.Probe.Type, k.Second.Probe.Type))
            && (Node, other.Node) switch
            {
                (JoinPlan a, JoinPlan b) => (a.JoinType == JoinType.Inner) == (b.JoinType == JoinType.Inner),
                (SemiJoinPlan a, SemiJoinPlan b) => a.IsAnti == b.IsAnti,
                (CorrelatedScalarSubqueryJoinPlan a, CorrelatedScalarSubqueryJoinPlan b) =>
                    Columns[a.ScalarColumnIndex] == other.Columns[b.ScalarColumnIndex]
                    && PlanCse.ExprEqual(a.EmptyValue, b.EmptyValue)
                    && PlanCse.ExprEqual(ValueOver(this, c => c), ValueOver(other, c => c)),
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
            Ordered(equi.Select(k => new Key(k.OuterKey, k.InnerColumnIndex, k.Type, k is NullSafeSemiJoinEqui)), columns),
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
            && x.Filters.Count == y.Filters.Count
            && x.Filters.Zip(y.Filters).All(f => PlanCse.ExprEqual(f.First, f.Second))
            && IsByTheSame([Probes(a, x), Probes(b, y)], a)
            && PlanCse.ExprEqual(Residual(a, x), Residual(b, y));

        static ResolvedExpression? Residual(Use u, Source of) => u.Residual is null ? null : Over(u.Residual, [.. of.Columns, .. ColumnsOf(u.Table, of.Plan.Schema.Count)]);
    }

    // The columns of the relation that the rows are of, as far as they are read: to look them up, or of what is found.
    private HashSet<int> ReadOfRows(Use use)
    {
        if (_readOfRows.TryGetValue(use.Node, out var read))
        {
            return read;
        }

        var source = SourceOf(use.Rows);
        _readOfRows[use.Node] = read = Probes(use, source).SelectMany(ExpressionRewriter.CollectColumnIndices).ToHashSet();
        foreach (var column in use.Gives.Read().Where(c => c < use.Rows.Schema.Count))
        {
            read.UnionWith(ExpressionRewriter.CollectColumnIndices(source.Columns[column]));
        }

        return read;
    }

    // All read the first one, with the columns that any of them reads.
    private void ReadOne(List<Use> uses)
    {
        var use = uses[0];
        var source = SourceOf(use.Rows);
        var probes = Probes(use, source);
        var residual = use.Residual is null ? null : Over(use.Residual, [.. source.Columns, .. ColumnsOf(use.Table, source.Plan.Schema.Count)]);
        var (rows, now) = Narrowed(
            source.Filters.Aggregate(source.Plan, (plan, filter) => new FilterPlan(plan, filter)), uses.SelectMany(ReadOfRows));
        var (table, columns) = Narrowed(use);
        List<ResolvedExpression?> found = [.. now, .. Found(use, rows, columns)];
        var one = Lookup(use, rows, probes.ConvertAll(p => Over(p, now)), table, columns, residual is null ? null : Over(residual, found));
        var replaced = new Dictionary<LogicalPlan, LogicalPlan>(ReferenceEqualityComparer.Instance);
        foreach (var u in uses)
        {
            replaced[u.Gives.Top] = GivenOf(u, one, [.. SourceOf(u.Rows).Columns.Select(c => Over(c, now)), .. found.Skip(now.Count)]);
        }

        Replace(replaced);
    }

    // What a use gives, now that what it finds is in a plan, in which its columns are those.
    private static ProjectPlan GivenOf(Use use, LogicalPlan found, IReadOnlyList<ResolvedExpression?> columns)
    {
        var (top, filter, values, _) = use.Gives;
        return new(
            filter is null ? found : new FilterPlan(found, Over(filter, columns)),
            [.. values.Select((v, c) => new ProjectionItem(Over(v, columns), top.Schema[c].Name))],
            top.Schema);
    }

    private static List<ResolvedExpression> Probes(Use use, Source of) => use.Keys.ConvertAll(k => Over(k.Probe, of.Columns));

    // A join's keys are columns.
    private static bool IsByTheSame(List<List<ResolvedExpression>> probes, Use use) =>
        probes.TrueForAll(p => p.Zip(probes[0]).All(q => PlanCse.ExprEqual(q.First, q.Second)))
        && (use.Node is not JoinPlan || probes[0].TrueForAll(p => p is ResolvedColumn));

    private static IEnumerable<ResolvedExpression> ColumnsOf(LogicalPlan plan, int from = 0) =>
        plan.Schema.Columns.Select((c, i) => new ResolvedColumn(from + i, c.Type));

    // The table's columns behind the rows', of which there are now some. A scalar subquery gives the one it names, or what the join
    // computes of it, which may be of another type.
    private static IEnumerable<ResolvedExpression?> Found(Use use, LogicalPlan rows, int[] columns) => use.Table.Schema.Columns.Select((c, i) =>
        Array.IndexOf(use.Node is CorrelatedScalarSubqueryJoinPlan ? NamedBy(use) : columns, i) is >= 0 and var at
            ? new ResolvedColumn(rows.Schema.Count + at, use.Node switch
            {
                CorrelatedScalarSubqueryJoinPlan s => s.Schema[^1].Type.WithNullable(true),
                JoinPlan { JoinType: JoinType.Inner } => c.Type,
                _ => c.Type.WithNullable(true),
            })
            : null);

    // Rows with those of their columns that are read, and what each column is now.
    private static (LogicalPlan Rows, List<ResolvedExpression?> Now) Narrowed(LogicalPlan rows, IEnumerable<int> read)
    {
        List<int> kept = [.. read.Distinct().Order()];
        List<ResolvedExpression?> now = [.. rows.Schema.Columns.Select((c, i) => kept.IndexOf(i) is >= 0 and var at ? new ResolvedColumn(at, c.Type) : null)];
        return (kept.Count == rows.Schema.Count ? rows : Columns(rows, kept), now);
    }

    private static ProjectPlan Columns(LogicalPlan of, IReadOnlyCollection<int> columns) => new(
        of, [.. columns.Select(c => new ProjectionItem(new ResolvedColumn(c, of.Schema[c].Type), of.Schema[c].Name))], of.Schema.SubsetByIndex([.. columns]));

    // The table with the columns that are read, the same ones by all uses that are made one.
    private static (LogicalPlan Table, int[] Columns) Narrowed(Use use) =>
        (use.Found.Length == use.Table.Schema.Count ? use.Table : Columns(use.Table, use.Found), use.Found);

    // Each reads what is found for its rows, and does with it what it did.
    private void Join(List<Use> uses)
    {
        var rows = AsTheyAre(uses) ?? Numbered(uses);
        var (table, columns) = Narrowed(uses[0]);

        // What the columns of a use are now.
        var found = uses.Select((u, i) => (IReadOnlyList<ResolvedExpression?>)[.. rows.Columns[i], .. Found(u, rows.Plan, columns)]).ToList();
        var residuals = uses.Select((u, i) => u.Residual is null ? null : Over(u.Residual, found[i])).ToList();
        var one = Lookup(
            uses[0], rows.Plan, rows.Probes, table, columns, residuals.TrueForAll(r => r is null) ? null : Case(residuals.ConvertAll(r => r ?? Truth)));
        var replaced = new Dictionary<LogicalPlan, LogicalPlan>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < uses.Count; i++)
        {
            replaced[uses[i].Gives.Top] = GivenOf(uses[i], new FilterPlan(one, rows.IsOf(i)), found[i]);
        }

        Replace(replaced);

        // For a row of each use its expression; what most of them have is the ELSE.
        ResolvedExpression Case(List<ResolvedExpression> each)
        {
            var most = each.MaxBy(e => each.Count(o => PlanCse.ExprEqual(e, o)))!;
            var arms = Enumerable.Range(0, each.Count).Where(i => !PlanCse.ExprEqual(each[i], most)).Select(i => new ResolvedCaseClause(rows.IsOf(i), each[i])).ToList();
            return arms.Count == 0 ? most : new ResolvedCaseWhen(arms, most, most.Type.WithNullable(each.Exists(e => e.Type.Nullable)));
        }
    }

    // The column of the table that a scalar subquery names, whether its result is read or not.
    private static int[] NamedBy(Use use) => use.Node is CorrelatedScalarSubqueryJoinPlan s ? [use.Columns[s.ScalarColumnIndex]] : [];

    // Those that the value of a scalar subquery reads, where the join computes it.
    private static IEnumerable<int> ValueReads(Use use) => use.Node is CorrelatedScalarSubqueryJoinPlan { Value: { } value }
        ? ExpressionRewriter.CollectColumnIndices(value).Select(c => use.Columns[c])
        : [];

    // That value over the table's columns, or over where <paramref name="to"/> says that these are; null where there is none.
    private static ResolvedExpression? ValueOver(Use use, Func<int, int> to) => use.Node is CorrelatedScalarSubqueryJoinPlan { Value: { } value }
        ? ExpressionRewriter.Rewrite(value, c => new ResolvedColumn(to(use.Columns[c.Index]), c.Type), static r => r)
        : null;

    private static ResolvedLiteral Number(int use) => new(LiteralKind.Integer, use, UseType);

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
    /// <param name="Column">The column of it that says which use a row is of,</param>
    /// <param name="Numbers">and what it then is.</param>
    /// <param name="Probes">What a row is looked up by.</param>
    /// <param name="Columns">Per use, what its rows' columns are; null for one that nobody reads.</param>
    private sealed record TogetherRows(
        LogicalPlan Plan, int Column, List<ResolvedLiteral> Numbers, List<ResolvedExpression> Probes, List<List<ResolvedExpression?>> Columns)
    {
        public ResolvedBinary IsOf(int use)
        {
            var type = Plan.Schema[Column].Type;
            return new(BinaryOperator.Equal, new ResolvedColumn(Column, type), Numbers[use], new SqlBooleanType(type.Nullable));
        }
    }

    /// <summary>
    /// The rows of one relation as they are, where a column of it tells the uses apart: as a rule the rows in flight, which have the
    /// number of their branch. Only if each use reads all the other columns, for rows that it cannot tell apart are to be one.
    /// </summary>
    private TogetherRows? AsTheyAre(List<Use> uses)
    {
        var sources = uses.ConvertAll(u => SourceOf(u.Rows));
        var probes = uses.Select((u, i) => Probes(u, sources[i])).ToList();
        var plan = sources[0].Plan;
        if (!sources.TrueForAll(s => IsSame(s.Plan, plan)) || !IsByTheSame(probes, uses[0]))
        {
            return null;
        }

        var labels = sources.ConvertAll(s => s.Labels());
        var column = labels[0].Keys.FirstOrDefault(
            c => labels.TrueForAll(l => l.ContainsKey(c)) && labels.Select(l => l[c].Value).Distinct().Count() == uses.Count, -1);
        return column >= 0 && uses.TrueForAll(u => ReadOfRows(u).Append(column).Distinct().Count() == plan.Schema.Count)
            ? new TogetherRows(
                new UnionAllPlan([.. sources.Select(s => s.Filters.Aggregate(plan, (rows, filter) => new FilterPlan(rows, filter)))], plan.Schema),
                column,
                labels.ConvertAll(l => l[column]),
                probes[0],
                [.. uses.Select((u, i) => Read(
                    u, c => sources[i].Columns[c] is ResolvedColumn r && labels[i].TryGetValue(r.Index, out var label) ? label : sources[i].Columns[c]))])
            : null;
    }

    /// <summary>The rows with the number of the use, what they are looked up by, and their other columns, those of different uses in one
    /// where they are of one type. What a use does not read is NULL, so that its rows are as few as they were.</summary>
    private TogetherRows Numbered(List<Use> uses)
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
            columns.Add(Read(use, c =>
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

        static SchemaColumn Slot(string name, SqlType type, List<ResolvedExpression?> of) =>
            new(name, type.WithNullable(of.Exists(e => e is null || e.Type.Nullable)));
    }

    private static List<ResolvedExpression?> Read(Use use, Func<int, ResolvedExpression> value)
    {
        var read = use.Gives.Read();
        return [.. Enumerable.Range(0, use.Rows.Schema.Count).Select(c => read.Contains(c) ? value(c) : null)];
    }

    private static LogicalPlan Lookup(
        Use use, LogicalPlan rows, List<ResolvedExpression> probes, LogicalPlan table, int[] columns, ResolvedExpression? residual)
    {
        int At(Key k) => Array.IndexOf(columns, k.Column);
        List<SemiJoinEqui> Equi() => [.. use.Keys.Select((k, i) => k.NullSafe ? new NullSafeSemiJoinEqui(probes[i], At(k), k.Type) : new SemiJoinEqui(probes[i], At(k), k.Type))];
        switch (use.Node)
        {
            case JoinPlan j:
                var isInner = j.JoinType == JoinType.Inner;
                return new JoinPlan(
                    rows,
                    table,
                    isInner ? JoinType.Inner : JoinType.LeftOuter,
                    [.. use.Keys.Select((k, i) => new JoinEquality(((ResolvedColumn)probes[i]).Index, At(k), k.Type))],
                    residual,
                    rows.Schema.Concat(isInner ? table.Schema : new Schema([.. table.Schema.Columns.Select(c => c with { Type = c.Type.WithNullable(true) })])),
                    j.AllowNullKeys,
                    j.Spread);
            case SemiJoinPlan sj:
                return new SemiJoinPlan(rows, table, Equi(), sj.IsAnti);
            case CorrelatedScalarSubqueryJoinPlan s:
                return new CorrelatedScalarSubqueryJoinPlan(
                    rows, table, Equi(), Array.IndexOf(columns, NamedBy(use)[0]), rows.Schema.Concat(new Schema([s.Schema[^1]])), s.EmptyValue,
                    ValueOver(use, c => Array.IndexOf(columns, c)));
            default:
                throw new InvalidOperationException($"internal: no lookup {use.Node.GetType().Name}");
        }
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
    /// <param name="Plan">The relation.</param>
    /// <param name="Filters">What they satisfy, one after the other: a filter may count on what the one before it lets through.</param>
    /// <param name="Columns">The columns.</param>
    private sealed record Source(LogicalPlan Plan, List<ResolvedExpression> Filters, List<ResolvedExpression> Columns)
    {
        /// <summary>The relation's columns that are the same number in all of the rows.</summary>
        public Dictionary<int, ResolvedLiteral> Labels()
        {
            var labels = new Dictionary<int, ResolvedLiteral>();
            foreach (var c in Filters.SelectMany(ExpressionRewriter.SplitAnd))
            {
                if (RowLabel.Of(c) is { } label)
                {
                    labels.TryAdd(label.Column, label.Value);
                }
            }

            return labels;
        }
    }

    private Source SourceOf(LogicalPlan plan)
    {
        if (!_sources.TryGetValue(plan, out var source))
        {
            _sources[plan] = source = Find();
        }

        return source;

        Source Find()
        {
            switch (plan)
            {
                case FilterPlan f:
                    var filtered = SourceOf(f.Input);
                    return filtered with { Filters = [.. filtered.Filters, Over(f.Predicate, filtered.Columns)] };
                case ProjectPlan p when p.Projections.All(i => i.Expression is ResolvedColumn or ResolvedLiteral):
                    var projected = SourceOf(p.Input);
                    return projected with { Columns = [.. p.Projections.Select(i => Over(i.Expression, projected.Columns))] };
                case CteScanPlan c when _ctes.TryGetValue(c.Cte, out var body) && SourceOf(body) is { Plan: ScanPlan or CteScanPlan } read:
                    return read;
                default:
                    return new Source(plan, [], [.. plan.Schema.Columns.Select((c, i) => new ResolvedColumn(i, c.Type))]);
            }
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

    // ---- Expressions ----

    private static ResolvedLiteral Truth { get; } = new(LiteralKind.Boolean, true, new SqlBooleanType(false));

    private static ResolvedLiteral Null(SqlType type) => new(LiteralKind.Null, null, type.WithNullable(true));

    private static bool IsSameType(SqlType a, SqlType b) => a.WithNullable(false).EqualsExactly(b.WithNullable(false));

    private static string Text(int i) => i.ToString(CultureInfo.InvariantCulture);

    private static ResolvedExpression Over(ResolvedExpression e, IReadOnlyList<ResolvedExpression?> columns) =>
        ExpressionRewriter.SubstituteViaProjection(e, columns.Select(c => new ProjectionItem(c!, "")).ToList());
}
