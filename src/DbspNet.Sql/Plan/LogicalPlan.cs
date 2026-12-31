// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Generic;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// Root of the logical-plan tree. Every plan carries its output
/// <see cref="Schema"/>; the plan→circuit compiler
/// (<c>DbspNet.Sql.Compiler.PlanToCircuit</c>) walks these records to build
/// the DBSP runtime graph.
/// </summary>
public abstract record LogicalPlan(Schema Schema);

/// <summary>
/// Scan of a base table. <see cref="ColumnLateness"/> maps a column index to
/// its declared <c>LATENESS</c> bound in the column's native units (microseconds
/// for temporal columns, a raw offset for integer logical-time columns); absent
/// keys carry no lateness. The monotonicity analyzer seeds from these, and the
/// compiler uses the bound to build the column's frontier.
/// </summary>
/// <param name="AppendOnly">
/// The table's declared <c>WITH ('append_only' = 'true')</c> property, lifted from
/// the catalog. True ⇒ the scan's Z-set weights are non-negative at every tick,
/// which unlocks the rewrites gated on that (<c>PlanWeightPositivity</c>). A
/// contract the engine does not police — see <c>docs/design-row-representation.md</c> §18.6.
/// </param>
public sealed record ScanPlan(
    string TableName,
    Schema Schema,
    IReadOnlyDictionary<int, long>? ColumnLateness = null,
    bool AppendOnly = false) : LogicalPlan(Schema);

/// <summary>
/// Reference to a <c>WITH name AS (...)</c> CTE definition. Reference
/// equality (not structural) drives the plan→circuit compiler's deduplication:
/// two <see cref="CteScanPlan"/>s that share a <see cref="CteRef"/> instance
/// compile to a single shared subcircuit stream.
/// </summary>
/// <remarks>
/// <see cref="Plan"/> is settable so recursive-CTE resolution can create the
/// ref before the plan exists (the recursive body references itself, so the
/// ref must be in scope while the body is resolved, and the body becomes the
/// ref's plan once constructed).
/// </remarks>
public sealed class CteRef
{
    public CteRef(string name, LogicalPlan plan)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(plan);
        Name = name;
        Plan = plan;
    }

    public string Name { get; }

    public LogicalPlan Plan { get; internal set; }

    /// <summary>Whether <see cref="Plan"/> is to compile as it stands: what it has in common with other plans are the same
    /// instances, which optimizing it once more would make two.</summary>
    internal bool IsOptimized { get; set; }

    /// <summary>Whether <see cref="Plan"/> reads the loop in whose body the CTE is written, so that it is computed in every
    /// iteration (<see cref="Optimizer.PlanOptimizer.OptimizeLoopBody"/>).</summary>
    internal bool IsInLoop { get; set; }

    /// <summary>
    /// What the query that declares the CTE sees outside itself, which the correlation references in
    /// <see cref="Plan"/> index; null for a query at the top. They are that query's as if the CTE were written in its
    /// place, so they are replaced when it is decorrelated, whatever subquery further in reads the CTE.
    /// </summary>
    internal OuterScope? Outer { get; init; }
}

/// <summary>
/// Reads rows produced by a CTE. The runtime stream is identical for every
/// scan of the same <see cref="CteRef"/>; the <see cref="Schema"/> may differ
/// per scan only in column qualifier (<c>FROM cte AS c</c> vs <c>FROM cte</c>).
/// </summary>
public sealed record CteScanPlan(CteRef Cte, Schema Schema) : LogicalPlan(Schema);

/// <summary>
/// One relation of a <see cref="RecursiveLoop"/>: the reference its body, the other bodies and the
/// outer query read it through (<see cref="CteScanPlan"/> of <see cref="Ref"/>), and its body.
/// </summary>
/// <remarks>
/// <see cref="Body"/> is settable because the bodies read the relations: resolution creates the
/// relations and their references first, then resolves the bodies in a scope that holds them.
/// </remarks>
public sealed class RecursiveRelation
{
    public RecursiveRelation(CteRef reference, LogicalPlan body)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(body);
        Ref = reference;
        Body = body;
    }

    /// <summary>What the bodies and the outer query scan.</summary>
    public CteRef Ref { get; }

    /// <summary>The relation's next value, computed from the current values of the loop's relations.</summary>
    public LogicalPlan Body { get; internal set; }

    /// <summary>The loop this is a relation of.</summary>
    internal RecursiveLoop? Loop { get; set; }
}

/// <summary>
/// The loop of a recursive query: relations whose bodies read one another, computed from the
/// empty relations by evaluating the bodies again and again until no relation changes.
/// </summary>
/// <remarks>
/// <para><b>Meaning</b> (Materialize's <c>WITH MUTUALLY RECURSIVE</c>): every relation starts empty;
/// each iteration updates the relations in order, a body reading the new values of the relations
/// before it and the current values of itself and those after it; the loop ends when an iteration
/// changes nothing. A body is a multiset like any query: a relation is a set when its body says so
/// (<c>WITH RECURSIVE</c>'s body ends in a <see cref="DistinctPlan"/>).</para>
/// <para><see cref="Rounds"/> ends the loop after that many iterations, its value then the result
/// (<c>RETURN AT RECURSION LIMIT</c>); <see cref="ErrorLimit"/> fails the step that would need more
/// (<c>ERROR AT RECURSION LIMIT</c>), and without it the compile options' limit does.</para>
/// <para>A loop compiles onto the nested circuit (<c>NestedOperators.Nested</c>) once, however
/// many <see cref="RecursivePlan"/>s read it; identity is by reference.</para>
/// </remarks>
public sealed class RecursiveLoop
{
    public RecursiveLoop(
        IReadOnlyList<RecursiveRelation> relations, int? rounds = null, int? errorLimit = null, TrampolineLoop? trampoline = null)
    {
        ArgumentNullException.ThrowIfNull(relations);
        if (relations.Count == 0)
        {
            throw new ArgumentException("a recursive loop needs at least one relation", nameof(relations));
        }

        if (rounds is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rounds), rounds, "rounds must be positive");
        }

        if (errorLimit is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(errorLimit), errorLimit, "the limit must be positive");
        }

        Relations = relations;
        Rounds = rounds;
        ErrorLimit = errorLimit;
        Trampoline = trampoline;
        foreach (var relation in relations)
        {
            relation.Loop = this;
        }
    }

    /// <summary>What makes the loop a trampoline (docs/design-trampoline.md), so that it can run as one; null for a
    /// recursion that needs the nested circuit. Read as a recursion, it means the same.</summary>
    public TrampolineLoop? Trampoline { get; }

    /// <summary>
    /// This loop over relations of its own, with <paramref name="columnsInFront"/> more columns before those of each: once,
    /// for all that read it, by <paramref name="loops"/>.
    /// </summary>
    /// <param name="loops">The loops done.</param>
    /// <param name="relation">The new reference of a relation, with a plan of its new columns; what
    /// <paramref name="body"/> finds for the old one.</param>
    /// <param name="body">A body over the new references.</param>
    /// <param name="columnsInFront">How many columns come before a relation's own.</param>
    internal RecursiveLoop Over(
        Dictionary<RecursiveLoop, RecursiveLoop> loops, Func<CteRef, CteRef> relation, Func<LogicalPlan, LogicalPlan> body, int columnsInFront = 0)
    {
        if (loops.TryGetValue(this, out var over))
        {
            return over;
        }

        // All references before any body: the bodies read them.
        var relations = Relations.Select(r => relation(r.Ref)).Select(r => new RecursiveRelation(r, r.Plan)).ToList();
        over = loops[this] = new RecursiveLoop(
            relations, Rounds, ErrorLimit, Trampoline is { } t ? t with { RoundColumn = t.RoundColumn + columnsInFront } : null);
        for (var i = 0; i < relations.Count; i++)
        {
            relations[i].Ref.Plan = new RecursivePlan(over, i, relations[i].Ref.Plan.Schema);
        }

        for (var i = 0; i < relations.Count; i++)
        {
            relations[i].Body = body(Relations[i].Body);
        }

        return over;
    }

    /// <summary>The relations, in the order an iteration updates them.</summary>
    public IReadOnlyList<RecursiveRelation> Relations { get; }

    /// <summary>When set, the loop runs at most this many iterations and its result is their value.</summary>
    public int? Rounds { get; }

    /// <summary>When set, a step that needs more iterations than this fails.</summary>
    public int? ErrorLimit { get; }

    /// <summary>The index of the relation <paramref name="reference"/> names, or -1.</summary>
    public int IndexOf(CteRef reference)
    {
        for (var i = 0; i < Relations.Count; i++)
        {
            if (ReferenceEquals(Relations[i].Ref, reference))
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>
/// A <see cref="RecursiveLoop"/> that is a trampoline (docs/design-trampoline.md): its first relation holds the rows
/// in flight, a multiset, and is the only one its bodies read; the others are results.
/// </summary>
/// <param name="RoundColumn">
/// The column of the rows in flight that is the round, a BIGINT from 0 that every way round the loop raises: then the
/// bodies may hold any operator. Null without one: then they are linear in the rows in flight.
/// </param>
/// <param name="MaxRounds">The rounds of the branches after which rows still in flight are an error; null for the
/// global recursion limit.</param>
public sealed record TrampolineLoop(int? RoundColumn, int? MaxRounds = null)
{
    /// <summary>Whether the rows in flight have their round.</summary>
    public bool Staged => RoundColumn is not null;
}

/// <summary>
/// The value of relation <see cref="Index"/> of <see cref="Loop"/> at the end of the loop: the plan
/// of that relation's <see cref="CteRef"/>.
/// </summary>
/// <remarks>
/// Equality is by reference: the plan holds the loop, whose bodies scan the reference whose plan
/// is this record; structural equality would walk that cycle.
/// </remarks>
public sealed record RecursivePlan(RecursiveLoop Loop, int Index, Schema Schema) : LogicalPlan(Schema)
{
    /// <summary>The relation this plan reads.</summary>
    public RecursiveRelation Relation => Loop.Relations[Index];

    public bool Equals(RecursivePlan? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
}

public sealed record FilterPlan(LogicalPlan Input, ResolvedExpression Predicate)
    : LogicalPlan(Input.Schema);

/// <summary>The value space an advancing-clock temporal filter compares in —
/// fixed by the niladic clock spelling and the type of its time-key.</summary>
public enum TemporalClock
{
    /// <summary><c>NOW()</c> / <c>CURRENT_TIMESTAMP</c> against a <c>TIMESTAMP</c>
    /// key: clock, key, and offsets are all microseconds since epoch. The
    /// comparison is linear in the raw clock.</summary>
    Timestamp,

    /// <summary><c>CURRENT_DATE</c> against a <c>DATE</c> key: clock, key, and
    /// offsets are all <em>whole days</em> since epoch. The µs clock is floored
    /// to its day-number (<see cref="DbspNet.Sql.TypeSystem.Date32.DayNumberFloor"/>)
    /// before the comparison, so it is linear in <c>truncate_to_day(now)</c>, not
    /// in <c>now</c> — which is why this needs its own clock unit rather than
    /// being a third spelling of the timestamp case.</summary>
    Date,
}

/// <summary>
/// A temporal filter (the <c>mz_now()</c>-style advancing-clock predicate).
/// Keeps each input row only while the logical clock lies inside the row's
/// validity window, derived from the row's <see cref="TimeKey"/> and the
/// constant offsets the user wrote (e.g.
/// <c>WHERE ts &gt; NOW() - INTERVAL '1' HOUR AND ts &lt;= NOW()</c>). Unlike an
/// ordinary <see cref="FilterPlan"/>, validity changes <i>as the clock
/// advances, with no new input</i>: a row is retracted on the tick the clock
/// crosses its upper bound and inserted when the clock reaches its lower bound.
/// Compiles to the time-driven <c>TemporalFilterOp</c>.
/// </summary>
/// <remarks>
/// <para>All bounds are affine in <see cref="TimeKey"/>. The row is valid at
/// logical time <c>now</c> iff
/// <c>now {&gt;|&gt;=} TimeKey + AppearOffset</c> (when an appear bound is
/// present) <b>and</b> <c>now {&lt;|&lt;=} TimeKey + DisappearOffset</c>
/// (when a disappear bound is present); inclusivity is carried by
/// <see cref="AppearInclusive"/> / <see cref="DisappearInclusive"/>. A null
/// offset means that side is unbounded. A null <see cref="TimeKey"/> value at
/// runtime (nullable key) is never valid.</para>
/// <para><see cref="Clock"/> fixes the unit of <c>now</c>, the extracted
/// <see cref="TimeKey"/>, and the offsets: microseconds since epoch for
/// <see cref="TemporalClock.Timestamp"/>, whole days since epoch for
/// <see cref="TemporalClock.Date"/>. The compiler runs the µs logical clock
/// through the matching transform before the operator (and the downstream-GC
/// frontier) sees it.</para>
/// <para>Schema is the input's, unchanged — a temporal filter only restricts
/// which rows survive, never their shape.</para>
/// </remarks>
public sealed record TemporalFilterPlan(
    LogicalPlan Input,
    ResolvedExpression TimeKey,
    long? AppearOffset,
    bool AppearInclusive,
    long? DisappearOffset,
    bool DisappearInclusive,
    TemporalClock Clock) : LogicalPlan(Input.Schema);

/// <summary>
/// One <c>ORDER BY</c> sort key for a <see cref="TopKPlan"/>: an expression
/// evaluated over the input row, a direction, and where NULLs sort.
/// <see cref="NullsFirst"/> is already resolved from the SQL default
/// (<c>ASC</c> ⇒ NULLS LAST, <c>DESC</c> ⇒ NULLS FIRST) or the explicit
/// <c>NULLS FIRST|LAST</c> the user wrote.
/// </summary>
public sealed record SortKey(ResolvedExpression Expression, bool Descending, bool NullsFirst);

/// <summary>
/// Incremental TOP-K: keep the rows of <see cref="Input"/> occupying sort
/// positions <c>[Offset, Offset + Limit)</c> under the <see cref="SortKeys"/>
/// order (a total order — ties broken by the full row). Maintained as rows
/// enter/leave that window under retraction. <see cref="Limit"/> null means
/// "to the end" (an <c>OFFSET</c> with no <c>LIMIT</c>); <see cref="Offset"/>
/// null means 0. Schema is the input's, unchanged — TOP-K only restricts
/// which rows survive, never their shape.
/// </summary>
/// <remarks>
/// Row order is unobservable in the output Z-set, so a bare <c>ORDER BY</c>
/// (no limit/offset) never produces this node — the resolver returns the input
/// plan directly. This node is therefore only built when a bound is present.
/// </remarks>
public sealed record TopKPlan(
    LogicalPlan Input,
    IReadOnlyList<SortKey> SortKeys,
    long? Limit,
    long? Offset) : LogicalPlan(Input.Schema);

/// <summary>
/// Incremental partitioned TOP-K — the <c>ROW_NUMBER</c> / <c>RANK</c> /
/// <c>DENSE_RANK</c> window functions restricted to the SQL filter pattern
/// <c>… OVER (PARTITION BY p ORDER BY o) &lt;= Limit</c>. Within each partition
/// (the <see cref="PartitionKeys"/> grouping) it keeps the rows whose rank under
/// <see cref="SortKeys"/> is <c>&lt;= Limit</c>, maintained as rows enter and
/// leave that window under retraction.
/// </summary>
/// <remarks>
/// The rank value is never materialised — it only drives the cut at
/// <see cref="Limit"/>, so the schema is the input's, unchanged (rows are
/// filtered, never widened). <see cref="PartitionKeys"/> and the
/// <see cref="SortKey.Expression"/>s are resolved against <see cref="Input"/>;
/// any that reference a column not in the inner select list are carried as
/// hidden trailing columns on <see cref="Input"/> and stripped by a projection
/// the resolver places above this node.
/// </remarks>
public sealed record PartitionedTopKPlan(
    LogicalPlan Input,
    IReadOnlyList<ResolvedExpression> PartitionKeys,
    IReadOnlyList<SortKey> SortKeys,
    RankFunction Function,
    long Limit) : LogicalPlan(Input.Schema);

/// <summary>
/// A ranking window function — <c>ROW_NUMBER</c> / <c>RANK</c> / <c>DENSE_RANK</c>
/// <c>OVER (PARTITION BY p ORDER BY o …)</c> — emitted as a new output column
/// appended to every input row (the general form, not the <c>… &lt;= k</c>
/// TOP-K filter pattern of <see cref="PartitionedTopKPlan"/>). Within each
/// partition (the <see cref="PartitionKeys"/> grouping) every row is assigned its
/// rank under <see cref="SortKeys"/> and re-emitted widened by that rank; an
/// insert shifts the rank of every later row in the partition, so the operator
/// recomputes the whole touched partition (positional, no value-range bound).
/// </summary>
/// <remarks>
/// Unlike a window aggregate, ranking is positional — it never measures distance
/// between key values — so it accepts any number of ORDER BY keys with mixed
/// directions (mirroring <see cref="WindowOffsetPlan"/>); <c>RANK</c> /
/// <c>DENSE_RANK</c> detect tie groups from the ORDER BY keys alone.
/// <see cref="Schema"/> is <see cref="Input"/>'s columns followed by one BIGINT
/// rank column. The widened rows are mapped to the user's select list (including
/// when the rank is nested in an expression, e.g. <c>ROW_NUMBER() OVER (…) = 1</c>
/// inside a CASE) by a <see cref="ProjectPlan"/> the resolver places above.
/// </remarks>
public sealed record PartitionedRankPlan(
    LogicalPlan Input,
    IReadOnlyList<ResolvedExpression> PartitionKeys,
    IReadOnlyList<SortKey> SortKeys,
    RankFunction Function,
    Schema Schema) : LogicalPlan(Schema);

/// <summary>
/// Resolved <c>RANGE</c> frame for a <see cref="WindowAggregatePlan"/>. The upper
/// bound is always <c>CURRENT ROW</c> in v1; <see cref="Preceding"/> is the lower
/// bound's distance in the <see cref="WindowAggregatePlan.OrderKey"/>'s native
/// units (µs for <c>TIMESTAMP</c>/<c>TIME</c>, whole days for <c>DATE</c>, the
/// integer itself for <c>INT</c>/<c>BIGINT</c>), or <c>null</c> for
/// <c>UNBOUNDED PRECEDING</c> (a running aggregate). Membership is by ORDER BY
/// <em>value</em>, so equal-key peers — including the current row — share a frame.
/// </summary>
public sealed record WindowFrameBounds(long? Preceding);

/// <summary>
/// Window aggregates — <c>SUM/COUNT/AVG/MIN/MAX(x) OVER (PARTITION BY p
/// [ORDER BY o RANGE …])</c> emitted as new output columns appended to every
/// input row. The per-row window is one of three shapes:
/// <list type="bullet">
/// <item><see cref="OrderKey"/> null ⇒ the whole partition (every row gets the
/// partition-wide aggregate).</item>
/// <item><see cref="OrderKey"/> set, <see cref="Frame"/>.<see cref="WindowFrameBounds.Preceding"/>
/// null ⇒ a running aggregate (<c>UNBOUNDED PRECEDING AND CURRENT ROW</c>).</item>
/// <item><see cref="OrderKey"/> set, <see cref="WindowFrameBounds.Preceding"/>
/// a constant ⇒ a bounded rolling aggregate (GC-able under LATENESS / clock
/// watermarks).</item>
/// </list>
/// </summary>
/// <remarks>
/// <see cref="PartitionKeys"/>, the <see cref="SortKey.Expression"/>, and each
/// <see cref="AggregateCall.Argument"/> are resolved against <see cref="Input"/>
/// (which exposes the full pre-window FROM/WHERE schema, so they may be any
/// scalar expression). <see cref="Schema"/> is <see cref="Input"/>'s columns
/// followed by one result column per aggregate. The widened rows are mapped to
/// the user's select list by a <see cref="ProjectPlan"/> the resolver places
/// above this node.
/// </remarks>
public sealed record WindowAggregatePlan(
    LogicalPlan Input,
    IReadOnlyList<ResolvedExpression> PartitionKeys,
    SortKey? OrderKey,
    WindowFrameBounds? Frame,
    IReadOnlyList<AggregateCall> Aggregates,
    Schema Schema) : LogicalPlan(Schema);

/// <summary>
/// One window offset-function call inside a <see cref="WindowOffsetPlan"/>.
/// <see cref="Value"/> is the expression read from the selected row;
/// <see cref="Kind"/> selects which row (LAG/LEAD use <see cref="Offset"/>, the
/// non-negative row distance; FIRST_VALUE/LAST_VALUE read the partition's first /
/// last row); <see cref="Default"/> is the constant returned when the selected
/// row falls outside the partition (<c>null</c> ⇒ SQL NULL; unused by
/// FIRST_VALUE/LAST_VALUE, whose row always exists).
/// </summary>
public sealed record OffsetFunctionCall(
    ResolvedExpression Value,
    long Offset,
    OffsetKind Kind,
    object? Default,
    SqlType ResultType);

/// <summary>
/// Window offset functions — <c>LAG/LEAD(expr [, offset [, default]])</c> and
/// <c>FIRST_VALUE/LAST_VALUE(expr)</c> <c>OVER (PARTITION BY p ORDER BY o)</c> —
/// emitted as new output column(s) appended to every input row. Positional (by
/// row, not value): the value is read from the row selected by each function's
/// <see cref="OffsetFunctionCall.Kind"/> in the partition's <see cref="OrderKeys"/>
/// ordering (keys applied left to right; ties broken by the full row; a weight-<c>w</c>
/// row occupies <c>w</c> consecutive positions). FIRST_VALUE/LAST_VALUE span the whole
/// partition (UNLIMITED RANGE). Lowered to a <c>PartitionedOffsetOp</c>.
///
/// Unlike <see cref="WindowAggregatePlan"/>, this family accepts any number of ORDER BY
/// keys with mixed directions: it only ever compares rows, never measures distance
/// between key values, so no single-scalar arithmetic key is required.
/// <see cref="OrderKeys"/> is non-empty (an ORDER BY is mandatory).
/// </summary>
public sealed record WindowOffsetPlan(
    LogicalPlan Input,
    IReadOnlyList<ResolvedExpression> PartitionKeys,
    IReadOnlyList<SortKey> OrderKeys,
    IReadOnlyList<OffsetFunctionCall> Functions,
    Schema Schema) : LogicalPlan(Schema);

/// <summary>
/// <c>UNION ALL</c> of two or more branches. Every branch has been
/// projection-aligned to <see cref="Schema"/> (same arity and per-column
/// types). Compiles to successive Z-set additions in the runtime.
/// </summary>
public sealed record UnionAllPlan(
    IReadOnlyList<LogicalPlan> Branches,
    Schema Schema) : LogicalPlan(Schema);

/// <summary>
/// Dedup a Z-set to set semantics — every row with strictly-positive
/// accumulated weight emits as weight 1; transitions to non-positive
/// weight emit retractions. Compiles to the Core <c>Distinct</c> operator.
/// Used by <c>UNION</c> / <c>INTERSECT</c> / <c>EXCEPT</c> rewrites.
/// </summary>
public sealed record DistinctPlan(LogicalPlan Input)
    : LogicalPlan(Input.Schema);

/// <summary>
/// Pointwise Z-set difference — <c>A − B</c>. Same-schema inputs.
/// Used by <c>EXCEPT</c> rewrites: <c>Distinct(a) − Intersect(a, b)</c>.
/// </summary>
public sealed record DifferencePlan(LogicalPlan Left, LogicalPlan Right)
    : LogicalPlan(Left.Schema);

/// <summary>
/// Appends one "hidden" column per (uncorrelated) scalar subquery to the
/// input schema, each computed by cross-joining the input with the
/// subquery's output on a unit key. An empty subquery result contributes
/// <c>NULL</c>; a non-empty result contributes its single value. &gt;1 rows in
/// the subquery at runtime is undefined (v1 does not validate).
/// </summary>
public sealed record ScalarSubqueryJoinPlan(
    LogicalPlan Input,
    IReadOnlyList<LogicalPlan> Subqueries,
    Schema Schema) : LogicalPlan(Schema);

public sealed record ProjectionItem(ResolvedExpression Expression, string Name, ColumnQualifier? Qualifier = null);

public sealed record ProjectPlan(
    LogicalPlan Input,
    IReadOnlyList<ProjectionItem> Projections,
    Schema Schema) : LogicalPlan(Schema);

/// <param name="Spread">The pairs of an inner join without a key are spread over the workers
/// (<see cref="DbspNet.Core.Circuit.WorkerGrid"/>) instead of joined on one. Set where a correlated subquery is evaluated
/// for the values of the outer rows and no equality links the two; the state of a cross join a query writes stays where
/// it has been.</param>
public sealed record JoinPlan(
    LogicalPlan Left,
    LogicalPlan Right,
    DbspNet.Sql.Parser.Ast.JoinType JoinType,
    IReadOnlyList<JoinEquality> EquiKeys,
    ResolvedExpression? Residual,
    Schema Schema,
    bool AllowNullKeys = false,
    [property: FingerprintedWhenSet] bool Spread = false) : LogicalPlan(Schema);

/// <summary>One equi-join key for a <see cref="SemiJoinPlan"/> or a <see cref="CorrelatedScalarSubqueryJoinPlan"/>:
/// an outer-side expression matched against a fixed inner-side column index. A key is SQL's equality, where NULL
/// matches nothing, unless it is a <see cref="NullSafeSemiJoinEqui"/>.</summary>
public record SemiJoinEqui(
    ResolvedExpression OuterKey,
    int InnerColumnIndex,
    SqlType Type);

/// <summary>A key that is <c>IS NOT DISTINCT FROM</c>: NULL matches NULL. The decorrelator's keys over the outer
/// values a subquery reads are, since a subquery is evaluated for a NULL as for any other value.</summary>
/// <remarks>A record of its own and not a property of the other, so that the <see cref="PlanFingerprint"/> of a plan
/// without one is what it was.</remarks>
public sealed record NullSafeSemiJoinEqui(
    ResolvedExpression OuterKey,
    int InnerColumnIndex,
    SqlType Type) : SemiJoinEqui(OuterKey, InnerColumnIndex, Type);

/// <summary>
/// Semi-join (equi-keyed): keep every row of <see cref="Input"/> whose
/// projection of <see cref="EquiKeys"/>' outer-side expressions matches at
/// least one row in <see cref="Subquery"/> on the corresponding inner-column
/// indices. Output schema is <see cref="Input"/>'s schema unchanged (the
/// subquery side is consumed by the match check). Compiles to
/// <c>Distinct(Subquery) ⋈ Input</c> on the equi-key tuple + project outer
/// columns. Used for both the WHERE-level <c>x IN (subquery)</c> rewrite
/// (uncorrelated → one equi-key) and the correlated-IN decorrelation
/// (correlated → N+1 equi-keys covering the IN-probe plus each correlation
/// column).
/// </summary>
/// <remarks>
/// <para>NULL semantics match the SQL WHERE shape: <c>NULL</c> outer-key
/// rows are dropped (equi-join filters NULL keys); <c>NULL</c> values in the
/// subquery never match (same).</para>
/// <para><see cref="IsAnti"/> is reserved for future <c>NOT IN (subquery)</c>
/// (anti-semi-join). Always <c>false</c> in v1; resolver rejects the
/// negated form with an explicit "deferred" message.</para>
/// </remarks>
public sealed record SemiJoinPlan(
    LogicalPlan Input,
    LogicalPlan Subquery,
    IReadOnlyList<SemiJoinEqui> EquiKeys,
    bool IsAnti = false) : LogicalPlan(Input.Schema)
{
    /// <summary>How DuckDB plans this join of a correlated <c>EXISTS</c> or <c>IN</c> (<see cref="DuckDbDelim"/>), which
    /// the resolver's mirror of DuckDB's AVG decision reads; <see cref="DuckDbDelim.None"/> for an uncorrelated one.
    /// Read only there, during resolve; a rewriter may drop it.</summary>
    public DuckDbDelim DuckDbDelim { get; init; }
}

/// <summary>
/// How DuckDB 2.0.1 plans the join of a correlated subquery, as its <c>AvgRewriteRule</c> sees the plan
/// (<c>Resolver.MarkDuckDbAverages</c>): DuckDB decorrelates it with a delim join, which its planner then rewrites
/// (<c>DelimJoinCTERewriter</c>, <c>delim_join_cte_rewriter.cpp</c>): it removes the join to the duplicate-eliminated
/// outer values where it can, leaving a comparison join its <c>NotNullExpressionAnalyzer</c> reads through
/// (<see cref="Eliminated"/>); it keeps them as a materialized CTE, which the analyzer reads nothing through
/// (<see cref="Kept"/>), where the outer side has a selection and the join is a <c>NOT EXISTS</c>'s or a
/// <c>NOT IN</c>'s or under an aggregate of the subquery, or where the subquery is correlated other than by equalities of
/// columns. <see cref="None"/>: not a subquery DuckDB decorrelates so (uncorrelated, or a join DbspNet adds).
/// </summary>
public enum DuckDbDelim
{
    /// <summary>Not a delim join of DuckDB's; the resolver reads the node by its keys.</summary>
    None,

    /// <summary>DuckDB removes the delim: the outer side is read through.</summary>
    Eliminated,

    /// <summary>DuckDB keeps the delim as a materialized CTE: nothing is read through.</summary>
    Kept,

    /// <summary>DuckDB removes the delim unless a filter above, of the outer columns alone, selects: it pushes such a
    /// filter into the outer side, and then keeps the delim (<c>Resolver.PushedIntoKeptDelim</c>; a select list's subquery,
    /// as an EXISTS or IN in a WHERE has DuckDB's filter on its mark above it, which stops the push).</summary>
    KeptIfSelected,
}

/// <summary>
/// Correlated scalar-subquery LEFT JOIN: appends one nullable column to
/// every row of <see cref="Input"/>, computed as the
/// <see cref="ScalarColumnIndex"/> column of the inner subquery for the
/// row whose correlation tuple (per <see cref="CorrelationKeys"/>)
/// matches the outer row, or <see cref="EmptyValue"/> when no inner row matches.
/// </summary>
/// <remarks>
/// <para><b>Why a separate node from <see cref="ScalarSubqueryJoinPlan"/>:</b>
/// uncorrelated scalar subqueries are batched in a single node (one
/// hidden column per subquery) using a 0-column unit key. Correlated
/// scalar subqueries each need their own key tuple, so they're layered
/// individually — mirrors the IN/EXISTS separation between
/// <see cref="SemiJoinPlan"/> and the uncorrelated batched form.</para>
/// <para><b>Subquery shape (post-decorrelation):</b>
/// <c>[__corr_0, ..., __corr_N, scalar_value]</c>. The first N columns
/// are projected from the inner's aggregate GROUP BY (the correlation
/// columns); the last column is the original scalar value the user
/// referenced.</para>
/// <para><b>No matching row:</b> the subquery then runs over no rows. Grouped only by the
/// correlation keys, it still has one row there, the empty-set row of its aggregate (COUNT 0, the
/// rest NULL), which the decorrelated aggregate cannot produce: it has no group for the key.
/// <see cref="EmptyValue"/> is the scalar over that row, a closed expression evaluated for each
/// outer row with no match, also one whose key is NULL; null pads NULL (the subquery has no row,
/// or a lifted count read through <c>COALESCE</c>). Without it <c>(SELECT COUNT(*) …)</c> read
/// NULL instead of 0 (the decorrelation "COUNT bug").</para>
/// <para><b>A value that may raise:</b> the subquery has a group for every key of its own table, also for
/// one no outer row has, and <c>6 / COUNT(e.d)</c> must not fail the step for such a key (issue #183).
/// <see cref="Value"/> is then the scalar as an expression over the subquery's columns, which are its keys
/// and aggregates, and the join computes it, for a key that an outer row has. A key's outer rows still
/// change only when their value does.</para>
/// </remarks>
public sealed record CorrelatedScalarSubqueryJoinPlan(
    LogicalPlan Input,
    LogicalPlan Subquery,
    IReadOnlyList<SemiJoinEqui> CorrelationKeys,
    int ScalarColumnIndex,
    Schema Schema,
    ResolvedExpression? EmptyValue = null,
    [property: FingerprintedWhenSet] ResolvedExpression? Value = null) : LogicalPlan(Schema)
{
    /// <summary>How DuckDB plans this join of a correlated scalar subquery (<see cref="DuckDbDelim"/>), which the
    /// resolver's mirror of DuckDB's AVG decision reads; <see cref="DuckDbDelim.None"/> for a join DbspNet adds (the
    /// counts of a <c>NOT IN</c> or of an <c>EXISTS</c> in a select list). Read only there, during resolve; a rewriter
    /// may drop it.</summary>
    public DuckDbDelim DuckDbDelim { get; init; }
}

/// <summary>
/// DuckDB's <c>UNNEST</c> of a list: each row of <see cref="Input"/> once per element of
/// <see cref="List"/> over it (a NULL or empty list gives none), the element appended as the last column.
/// Linear, so incremental as a flat-map: a row's weight goes to each of its elements' rows. The resolver
/// builds it for <c>unnest(x)</c> in a select list, for <c>UNNEST(x) AS t(c)</c> in FROM and for DuckDB's
/// <c>(SELECT unnest(x) AS c) AS t</c>, each over the FROM items before it (lateral).
/// </summary>
public sealed record UnnestPlan(LogicalPlan Input, ResolvedExpression List, Schema Schema) : LogicalPlan(Schema);

/// <summary>
/// A constant relation: each of <see cref="Rows"/> a row of constant expressions (they read no column), in the
/// circuit once, on its first step; a restored circuit does not emit it again (a restore restores the tick count).
/// The resolver builds it for <c>VALUES</c> and, as one row of no column (<see cref="OneRow"/>), for a SELECT
/// without FROM and for an UNNEST alone in FROM, which then read it like any other input. A loop reads it as an
/// import, like everything else that reads no relation of the loop.
/// </summary>
public sealed record ValuesPlan(IReadOnlyList<IReadOnlyList<ResolvedExpression>> Rows, Schema Schema) : LogicalPlan(Schema)
{
    /// <summary>One row of no column: the input of a SELECT without FROM. A new node each time, as plans are
    /// told apart by reference.</summary>
    public static ValuesPlan OneRow() => new([Array.Empty<ResolvedExpression>()], Schema.Empty);
}

/// <summary>One equi-join conjunct: <c>left[LeftIndex] = right[RightIndex]</c>.</summary>
public sealed record JoinEquality(int LeftIndex, int RightIndex, SqlType KeyType);

/// <summary>One equality key of an <see cref="AsofJoinPlan"/>: <c>left[LeftIndex] = right[RightIndex]</c>, both
/// columns of <see cref="KeyType"/>; <see cref="NullSafe"/> for <c>IS NOT DISTINCT FROM</c>, where NULL matches
/// NULL.</summary>
public sealed record AsofKey(int LeftIndex, int RightIndex, SqlType KeyType, bool NullSafe);

/// <summary>
/// An ASOF join (docs/design-asof-join.md), with DuckDB 2.0.1's semantics: each row of <see cref="Left"/> with
/// the one row of <see cref="Right"/> whose <see cref="Keys"/> equal its own and whose time
/// (<see cref="RightTime"/>) is the closest one <see cref="Comparison"/> admits against its time
/// (<see cref="LeftTime"/>), among the right rows <see cref="Residual"/> passes; ties go to the greatest right row
/// in DbspNet's row order (DuckDB's pick is arbitrary). <see cref="JoinType"/> is INNER or LEFT; under LEFT a left
/// row without a match, or one <see cref="LeftGate"/> does not pass, is padded with NULLs. A right row counts once
/// whatever its multiplicity; a left row's multiplicity is its output's. A NULL time, or a NULL in a key that is
/// not <see cref="AsofKey.NullSafe"/>, matches nothing.
/// </summary>
/// <remarks>
/// The resolver hoists the keys and the times to columns of one type on each side (a DATE against a TIMESTAMP
/// compares as TIMESTAMP), pushes an ON conjunct of the right side alone into a filter of <see cref="Right"/>, and
/// one of the left side alone (or a constant) into a filter of <see cref="Left"/> under INNER and into
/// <see cref="LeftGate"/> under LEFT. <see cref="LeftGate"/> reads <see cref="Left"/>'s columns,
/// <see cref="Residual"/> those of <see cref="Left"/> then <see cref="Right"/>. <see cref="Schema"/> is the left
/// columns then the right ones, nullable under LEFT. A plan rule for joins never applies: the right side's rows
/// break ties, so it is neither narrowed nor filtered from above.
/// </remarks>
public sealed record AsofJoinPlan(
    LogicalPlan Left,
    LogicalPlan Right,
    DbspNet.Sql.Parser.Ast.JoinType JoinType,
    IReadOnlyList<AsofKey> Keys,
    int LeftTime,
    int RightTime,
    SqlType TimeType,
    AsofComparison Comparison,
    ResolvedExpression? LeftGate,
    ResolvedExpression? Residual,
    Schema Schema) : LogicalPlan(Schema);

public enum AggregateKind
{
    CountStar,
    Count,
    Sum,
    Min,
    Max,
    Avg,
    ApproxCountDistinct,
    ApproxPercentile,

    /// <summary>
    /// Exact <c>COUNT(DISTINCT x)</c> — the number of distinct non-NULL values
    /// of the argument in the group. Appended after the approximate kinds so the
    /// existing ordinals (and thus persisted fingerprints) are unchanged.
    /// </summary>
    CountDistinct,

    /// <summary>Sample variance, <c>VAR_SAMP</c> / <c>VARIANCE</c> — divides by n−1.</summary>
    VarSamp,

    /// <summary>Population variance, <c>VAR_POP</c> — divides by n.</summary>
    VarPop,

    /// <summary>Sample standard deviation, <c>STDDEV_SAMP</c> / <c>STDDEV</c> — sqrt of <see cref="VarSamp"/>.</summary>
    StddevSamp,

    /// <summary>Population standard deviation, <c>STDDEV_POP</c> — sqrt of <see cref="VarPop"/>.</summary>
    StddevPop,

    /// <summary>
    /// <c>ARG_MIN(a, v)</c> (also <c>ARGMIN</c>, <c>MIN_BY</c>): the <c>a</c> of the row with the least
    /// <c>v</c>, rows whose <c>a</c> or <c>v</c> is NULL left out, as in DuckDB. Of tied rows the least
    /// <c>a</c>, where DuckDB takes the first it reads. <see cref="AggregateCall.Argument2"/> is <c>v</c>.
    /// </summary>
    ArgMin,

    /// <summary><c>ARG_MAX(a, v)</c> (also <c>ARGMAX</c>, <c>MAX_BY</c>): as <see cref="ArgMin"/> for the
    /// greatest <c>v</c>; of tied rows also the least <c>a</c>.</summary>
    ArgMax,

    /// <summary>
    /// <c>LIST(x [ORDER BY …])</c> / <c>ARRAY_AGG</c> (DuckDB): the values as a list, NULLs included, each as
    /// often as it occurs (once under <see cref="AggregateCall.Distinct"/>), in the order's order, ties and an
    /// unordered call by the value (NULL last); NULL for a group with no rows.
    /// </summary>
    ListAgg,

    /// <summary>
    /// <c>STRING_AGG(x [, sep] [ORDER BY …])</c> (also <c>GROUP_CONCAT</c>, <c>LISTAGG</c>): the non-NULL
    /// values as text joined by <see cref="AggregateCall.Separator"/> (<c>,</c> by default), each as often
    /// as it occurs, in <see cref="AggregateCall.OrderBy"/>'s order, ties and an unordered call by the
    /// value (DuckDB takes the order it reads); NULL when there is none. With
    /// <see cref="AggregateCall.Distinct"/> each value once.
    /// </summary>
    StringAgg,
}

/// <summary>
/// One aggregate call inside an <see cref="AggregatePlan"/>. For
/// <see cref="AggregateKind.CountStar"/>, <see cref="Argument"/> is null.
/// <see cref="Fraction"/> is the requested quantile in [0, 1] for
/// <see cref="AggregateKind.ApproxPercentile"/> and null otherwise.
/// <see cref="Discrete"/> distinguishes <c>PERCENTILE_DISC</c> (true) from
/// <c>PERCENTILE_CONT</c>/MEDIAN/APPROX_PERCENTILE (false); it is honoured only by
/// the exact DATE/TIMESTAMP path (the DDSketch numeric/INTERVAL path is
/// approximate either way). <see cref="Argument2"/> is a second argument (the ordering value of
/// <see cref="AggregateKind.ArgMin"/> and <see cref="AggregateKind.ArgMax"/>); <see cref="OrderBy"/> an
/// ordered aggregate's order (<see cref="AggregateKind.StringAgg"/>); <see cref="Distinct"/> its
/// <c>DISTINCT</c>; <see cref="Separator"/> <see cref="AggregateKind.StringAgg"/>'s constant separator;
/// <see cref="TopN"/> the count of <c>ARG_MIN(a, v, n)</c>, which gives a list of the first n. A
/// rewrite of the input's columns goes through <see cref="MapExpressions"/>, which reaches them all.
/// <see cref="Filtered"/>: the call was written with <c>FILTER (WHERE p)</c>, folded into <see cref="Argument"/>.
/// <see cref="Dialect"/>: the <see cref="SqlDialect"/> it was resolved under, which decides a DECIMAL
/// <c>SUM</c>'s overflow error. <see cref="SumOverCount"/>: an <c>AVG</c> of a DECIMAL under
/// <see cref="SqlDialect.DuckDb"/> that DuckDB's optimizer rewrites to <c>SUM(x) / COUNT(x)</c>, whose DOUBLE has other
/// digits than DuckDB's <c>avg</c> function gives (the remarks of <see cref="SqlDialect"/>).
/// A rewriter that rebuilds a call must use <c>with</c> to keep the fields it does not change.
/// </summary>
public sealed record AggregateCall(
    AggregateKind Kind, ResolvedExpression? Argument, SqlType ResultType,
    double? Fraction = null, bool Discrete = false,
    ResolvedExpression? Argument2 = null,
    IReadOnlyList<SortKey>? OrderBy = null,
    bool Distinct = false,
    string? Separator = null,
    int? TopN = null,
    bool Filtered = false,
    SqlDialect Dialect = SqlDialect.Default,
    bool SumOverCount = false)
{
    /// <summary>How an <c>AVG</c> of a DECIMAL makes its value: in the argument's type (a DECIMAL result), or as
    /// one of DuckDB's two DOUBLEs (<see cref="SumOverCount"/>).</summary>
    internal DbspNet.Sql.Expressions.DecimalMean DecimalMean =>
        ResultType is not SqlDoubleType
            ? DbspNet.Sql.Expressions.DecimalMean.Decimal
            : SumOverCount ? DbspNet.Sql.Expressions.DecimalMean.SumOverCount : DbspNet.Sql.Expressions.DecimalMean.Native;

    /// <summary>A DECIMAL <c>SUM</c> is DuckDB's (<c>DECIMAL(38, s)</c>, DuckDB's overflow errors).</summary>
    internal bool DuckDbDecimalSum => Dialect == SqlDialect.DuckDb;

    /// <summary>Every expression the call evaluates over its input row.</summary>
    public IEnumerable<ResolvedExpression> Expressions()
    {
        if (Argument is not null)
        {
            yield return Argument;
        }

        if (Argument2 is not null)
        {
            yield return Argument2;
        }

        if (OrderBy is not null)
        {
            foreach (var key in OrderBy)
            {
                yield return key.Expression;
            }
        }
    }

    /// <summary>The call with each of its expressions replaced by <paramref name="map"/>'s result.</summary>
    public AggregateCall MapExpressions(Func<ResolvedExpression, ResolvedExpression> map) => this with
    {
        Argument = Argument is null ? null : map(Argument),
        Argument2 = Argument2 is null ? null : map(Argument2),
        OrderBy = OrderBy?.Select(k => k with { Expression = map(k.Expression) }).ToList(),
    };
}

/// <summary>
/// Group-by + aggregation. Output schema is
/// <c>[group-key columns..., aggregate-result columns...]</c>; the outer
/// <see cref="ProjectPlan"/> remaps and aliases these for the user's
/// <c>SELECT</c> list.
/// </summary>
public sealed record AggregatePlan(
    LogicalPlan Input,
    IReadOnlyList<ResolvedExpression> GroupKeys,
    IReadOnlyList<AggregateCall> Aggregates,
    Schema Schema) : LogicalPlan(Schema);

// Statement-level plans (sit outside the relational algebra tree).
public abstract record PlanStatement;

/// <param name="AppendOnly">Declared <c>WITH ('append_only' = 'true')</c>: the table's inputs
/// reject a negative weight (docs/input-contract.md, row B).</param>
public sealed record CreateTablePlan(string TableName, Schema Schema, bool AppendOnly = false) : PlanStatement;

public sealed record CreateViewPlan(string ViewName, LogicalPlan Query) : PlanStatement;

public sealed record SelectPlan(LogicalPlan Query) : PlanStatement;
