// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using Clast.DatabaseDecimal.Values;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Expressions;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Sql.Plan;

/// <summary>
/// Walks a parsed <see cref="SqlStatement"/> and produces a
/// <see cref="PlanStatement"/> with fully-typed scalar expressions and
/// positional column references. The resolver is the sole source of
/// truth for v1 SQL semantic rules: type coercion, name resolution,
/// <c>GROUP BY</c> well-formedness, and equi-join extraction.
/// </summary>
public sealed partial class Resolver
{
    private readonly Catalog _catalog;

    /// <summary>The set operations resolved so far, each with whether each column's type is DuckDB's
    /// (<see cref="BranchValue"/>, which reads a nested one as a branch).</summary>
    private readonly Dictionary<LogicalPlan, bool[]> _setOpColumnsAsDuckDbs = new(ReferenceEqualityComparer.Instance);

    /// <summary>Each ordinary CTE resolved so far, with its query as written (<see cref="BranchValue"/> reads a column
    /// of it through its query).</summary>
    private readonly Dictionary<CteRef, SqlQuery> _cteQueries = new(ReferenceEqualityComparer.Instance);

    public Resolver(Catalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _catalog = catalog;
    }

    /// <summary>Plans of subqueries resolved only to see what they read (<see cref="ResolveAhead"/>), for the place
    /// that resolves them again.</summary>
    private readonly Dictionary<SqlQuery, AheadPlan> _resolvedAhead = new(ReferenceEqualityComparer.Instance);

    private readonly record struct AheadPlan(
        LogicalPlan Plan, IReadOnlyDictionary<string, CteRef> Ctes, OuterScope Scope, bool ReadsOuter)
    {
        /// <summary>Whether resolving the subquery under these CTEs and this scope gives the same plan.</summary>
        public bool HoldsUnder(IReadOnlyDictionary<string, CteRef> ctes, OuterScope? scope) =>
            ReferenceEquals(ctes, Ctes) && (!ReadsOuter || scope?.HasColumnsOf(Scope) == true);
    }

    // The sides' own columns of USING keys that the statement reads, by table and column (ColumnQualifier).
    private readonly HashSet<(string Table, string Column)> _ownKeysRead = [];

    /// <summary>The catalog of the statement being resolved on this thread, for the static parts of the resolver that
    /// look into a view's plan (<see cref="ProvablyNotNull"/>).</summary>
    [ThreadStatic]
    private static Catalog? _resolving;

    public PlanStatement Resolve(SqlStatement statement)
    {
        var prior = _resolving;
        _resolving = _catalog;
        try
        {
            return ResolveCarryingKeys(statement);
        }
        finally
        {
            _resolving = prior;
        }
    }

    private PlanStatement ResolveCarryingKeys(SqlStatement statement)
    {
        _ownKeysRead.Clear();
        while (true)
        {
            _resolvedAhead.Clear();
            try
            {
                return statement switch
                {
                    CreateTableStatement ct => ResolveCreateTable(ct),
                    CreateViewStatement cv => ResolveCreateView(cv),
                    SqlQuery q => new SelectPlan(ResolveQuery(q, EmptyCteScope)),
                    _ => throw new ResolveException($"unsupported statement kind: {statement.GetType().Name}"),
                };
            }
            catch (UncarriedKeyException e) when (_ownKeysRead.Add(e.Key))
            {
                // FROM is resolved before what reads it. Now the key is carried, by all joins of that table and
                // column in the statement, so each pass finds a key that none before it did.
            }
        }
    }

    private LogicalPlan ResolveQuery(
        SqlQuery query,
        IReadOnlyDictionary<string, CteRef> outerCteScope,
        OuterScope? outer = null)
    {
        if (_resolvedAhead.Remove(query, out var ahead) && ahead.HoldsUnder(outerCteScope, outer))
        {
            return ahead.Plan;
        }

        return query switch
        {
            SelectStatement s => ResolveSelect(s, outerCteScope, outer),
            SetOpQuery u => ResolveSetOp(u, outerCteScope, outer),
            OrderLimitQuery o => ResolveOrderLimit(o, outerCteScope, outer),
            _ => throw new ResolveException($"unsupported query kind: {query.GetType().Name}"),
        };
    }

    /// <summary>
    /// The columns of <paramref name="scope"/> a subquery reads, for a caller that has no use for its plan: another
    /// place resolves the subquery again. The plan is kept for that place, if it is the same there
    /// (<see cref="AheadPlan.HoldsUnder"/>). Resolved twice at every level, nested subqueries would take time
    /// exponential in their depth.
    /// </summary>
    /// <remarks>The plan is handed out once, so that no two places share it: a shared plan is compiled to one set of
    /// operators, and saved state depends on that.</remarks>
    private HashSet<int> ResolveAhead(SqlQuery query, IReadOnlyDictionary<string, CteRef> cteScope, OuterScope scope)
    {
        var plan = ResolveQuery(query, cteScope, scope);
        var reads = FindAllCorrelations(plan, scope);
        _resolvedAhead[query] = new AheadPlan(plan, cteScope, scope, reads.Count > 0);
        return reads;
    }

    private static readonly Schema NoColumns = new([]);

    private static readonly IReadOnlyDictionary<string, CteRef> EmptyCteScope =
        new Dictionary<string, CteRef>(StringComparer.Ordinal);

    /// <summary>
    /// Maps each scalar-subquery AST node (by structural equality) to the
    /// hidden column index and type assigned to it in the augmented schema.
    /// When non-empty, the "current plan" has been wrapped in a
    /// <see cref="ScalarSubqueryJoinPlan"/> that materialises those columns.
    /// </summary>
    private readonly record struct SubqueryBinding(int ColumnIndex, SqlType Type);

    /// <summary>
    /// Maps an <see cref="ExistsExpression"/> or
    /// <see cref="InSubqueryExpression"/> (by reference identity) to the
    /// hidden match-count column the non-WHERE pre-pass layered onto the
    /// running plan. The expression resolves to
    /// <c>COALESCE(match_count, 0) &gt; 0</c> (or the negated form for
    /// <c>NOT IN</c> / a wrapping <c>NOT EXISTS</c>).
    /// </summary>
    private readonly record struct BooleanSubqueryBinding(int CountColumnIndex, bool IsNegated)
    {
        /// <summary>
        /// Set for the nullable-operand <c>IN</c> / <c>NOT IN</c> 3VL path in
        /// non-WHERE positions. When non-<c>null</c>,
        /// <see cref="BuildBooleanSubqueryRef"/> emits a full <c>CASE</c> using
        /// <see cref="CountColumnIndex"/> as the match count plus the status
        /// below; the probe expression is needed for the
        /// <c>probe IS NULL → NULL</c> arm. <c>null</c> on the EXISTS and
        /// NOT-NULL-operand fast paths, which use the plain
        /// <c>COALESCE(count, 0) &gt; 0</c> comparison.
        /// </summary>
        public ResolvedExpression? NullableProbe { get; init; }

        /// <summary>The group's <see cref="SubqueryStatus"/>. Nullable path only.</summary>
        public int StatusColumnIndex { get; init; }
    }

    // ---------- DDL ----------

    private CreateTablePlan ResolveCreateTable(CreateTableStatement stmt)
    {
        var cols = new List<SchemaColumn>(stmt.Columns.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in stmt.Columns)
        {
            if (!seen.Add(c.Name))
            {
                throw new ResolveException($"duplicate column '{c.Name}' in table '{stmt.TableName}'");
            }

            // A ROW column carries no runtime struct value: it flattens into one
            // dotted-name scalar leaf per nested field (docs/design-nested-types.md).
            // A STRUCT column is one value (SqlStructType).
            if (c.Type is { Name: "ROW", Fields: not null })
            {
                if (c.Lateness is not null)
                {
                    throw new ResolveException($"LATENESS is not supported on ROW column '{c.Name}'");
                }

                ExpandRowColumn(c.Name, c.Type, parentNullable: !c.NotNull, stmt.TableName, cols, seen);
                continue;
            }

            var type = TypeInference.FromSpec(c.Type, nullable: !c.NotNull);
            if (c.Lateness is { } bound)
            {
                if (!c.NotNull)
                {
                    throw new ResolveException($"LATENESS column '{c.Name}' must be NOT NULL");
                }

                if (bound < 0)
                {
                    throw new ResolveException($"LATENESS for column '{c.Name}' must be non-negative");
                }

                if (!IsLatenessOrderedType(type))
                {
                    throw new ResolveException(
                        $"LATENESS column '{c.Name}' must be an integer or temporal type");
                }
            }

            cols.Add(new SchemaColumn(c.Name, type, Qualifier: stmt.TableName, Lateness: c.Lateness));
        }

        var schema = new Schema(cols);
        var appendOnly = ResolveAppendOnly(stmt);
        _catalog.Register(stmt.TableName, schema, appendOnly);
        return new CreateTablePlan(stmt.TableName, schema, appendOnly);
    }

    /// <summary>
    /// Interpret the <c>WITH ('key' = 'value', …)</c> table properties. Only
    /// <c>append_only</c> is understood in v1 — the declaration that the table's
    /// rows are inserted and never deleted, so its Z-set weights stay non-negative.
    /// Unknown keys are an error rather than a silent no-op: a misspelled property
    /// that quietly does nothing is worse than a compile failure, and the property
    /// changes which optimizer rewrites are legal.
    /// </summary>
    private static bool ResolveAppendOnly(CreateTableStatement stmt)
    {
        var appendOnly = false;
        foreach (var p in stmt.Properties ?? Array.Empty<TableProperty>())
        {
            if (!string.Equals(p.Key, "append_only", StringComparison.OrdinalIgnoreCase))
            {
                throw new ResolveException(
                    $"unknown table property '{p.Key}' on table '{stmt.TableName}' " +
                    "(supported: 'append_only')");
            }

            appendOnly = p.Value.ToLowerInvariant() switch
            {
                "true" => true,
                "false" => false,
                _ => throw new ResolveException(
                    $"table property 'append_only' on '{stmt.TableName}' must be " +
                    $"'true' or 'false', got '{p.Value}'"),
            };
        }

        return appendOnly;
    }

    /// <summary>
    /// Flatten a <c>ROW(...)</c> column into one scalar <see cref="SchemaColumn"/>
    /// per leaf field, named by its dotted path (<c>Customer.Account.CA_B_ID</c>).
    /// Recurses through nested ROWs. A leaf is nullable if it is declared nullable
    /// or lies under any nullable ancestor struct — a NULL parent struct yields a
    /// NULL leaf, which for a leaf-access-only workload is indistinguishable from
    /// a per-field NULL. There is no runtime struct value; see
    /// <c>docs/design-nested-types.md</c> for the rationale and the first-class
    /// alternative deferred there.
    /// </summary>
    private static void ExpandRowColumn(
        string prefix,
        SqlTypeSpec rowSpec,
        bool parentNullable,
        string tableName,
        List<SchemaColumn> cols,
        HashSet<string> seen)
    {
        foreach (var field in rowSpec.Fields!)
        {
            var leafName = prefix + "." + field.Name;
            var leafNullable = parentNullable || field.Nullable;

            if (field.Type is { Name: "ROW", Fields: not null })
            {
                ExpandRowColumn(leafName, field.Type, leafNullable, tableName, cols, seen);
                continue;
            }

            if (!seen.Add(leafName))
            {
                throw new ResolveException($"duplicate column '{leafName}' in table '{tableName}'");
            }

            var type = TypeInference.FromSpec(field.Type, nullable: leafNullable);
            cols.Add(new SchemaColumn(leafName, type, Qualifier: tableName));
        }
    }

    // LATENESS requires a totally-ordered column whose values map to an Int64
    // frontier key: the integer and temporal types.
    private static bool IsLatenessOrderedType(SqlType type) =>
        type is SqlIntegerType or SqlBigintType or SqlTimestampType or SqlDateType or SqlTimeType;

    private CreateViewPlan ResolveCreateView(CreateViewStatement stmt)
    {
        var query = ResolveQuery(stmt.Query, EmptyCteScope);
        return new CreateViewPlan(stmt.ViewName, query);
    }

    // ---------- SELECT ----------

    private LogicalPlan ResolveSelect(
        SelectStatement stmt,
        IReadOnlyDictionary<string, CteRef> outerCteScope,
        OuterScope? outer = null)
    {
        // The local CTE scope: the outer scope and the WITH clause's CTEs (DeclareCtes).
        var scope = DeclareCtes(stmt.Ctes, outerCteScope, outer);

        // Partitioned TOP-K (ROW_NUMBER/RANK/DENSE_RANK in the `… OVER (…) <= k`
        // filter pattern) is recognised structurally before normal resolution,
        // because there is no general window-function plan node — only this
        // shape is supported.
        if (TryResolvePartitionedTopK(stmt, scope, outer) is { } partitioned)
        {
            return partitioned;
        }

        // Window aggregates (SUM/COUNT/AVG/MIN/MAX OVER (...) emitted as output
        // columns). Recognised before normal resolution: the pre-window relation
        // (FROM + WHERE) is resolved as a star query, this node widens each row
        // with the aggregate result(s), and a projection maps the select list.
        if (TryResolveWindowAggregate(stmt, scope, outer) is { } windowed)
        {
            return windowed;
        }

        var plan = ResolveFrom(stmt.From, scope, outer);

        // WHERE — pre-pass for scalar subqueries referenced in the predicate
        // (each adds a hidden column via ScalarSubqueryJoinPlan), plus
        // semi-join lifts for `x IN (subquery)` and `EXISTS (subquery)`
        // conjuncts.
        if (stmt.Where is not null)
        {
            // Split at top-level AND so IN-subquery and EXISTS terms can be
            // peeled off and lifted to SemiJoinPlan; the remaining scalar
            // predicates stay as a FilterPlan over the result.
            var conjuncts = SplitAndConjuncts(stmt.Where);
            var inSubqueries = new List<InSubqueryExpression>();
            var existsConjuncts = new List<(ExistsExpression Sq, bool IsNegated)>();
            var temporalBounds = new List<TemporalHalfBound>();
            var scalarConjuncts = new List<Expression>();

            // Temporal filters resolve their time-key against the FROM schema;
            // IN / EXISTS lifts below preserve that schema (semi-join / anti-
            // join keep the input's columns), so the resolved column indices
            // stay valid no matter the order the filters are stacked.
            var fromSchema = plan.Schema;
            foreach (var c in conjuncts)
            {
                if (MentionsNow(c))
                {
                    // A conjunct that mentions NOW() must be a sanctioned
                    // temporal-filter predicate; MatchTemporalConjunct throws a
                    // precise error otherwise (rather than letting the generic
                    // NowExpression guard fire later).
                    temporalBounds.Add(MatchTemporalConjunct(c, fromSchema, outer));
                }
                else if (c is InSubqueryExpression isq)
                {
                    // Both IN and NOT IN go through the same lift; the lift
                    // builds a SemiJoinPlan with IsAnti=isNegated, and
                    // (for NOT IN only) rejects nullable operands.
                    inSubqueries.Add(isq);
                }
                else if (c is ExistsExpression e)
                {
                    existsConjuncts.Add((e, false));
                }
                else if (c is UnaryExpression { Operator: UnaryOperator.Not, Operand: ExistsExpression eNeg })
                {
                    existsConjuncts.Add((eNeg, true));
                }
                else
                {
                    scalarConjuncts.Add(c);
                }
            }

            // Every subquery of the WHERE sees the columns of the FROM; the hidden ones laid on them have no name.
            var whereScope = new OuterScope(fromSchema, outer);
            if (SubqueriesIn(stmt.Where) is { Count: > 0 } subqueriesOfWhere)
            {
                var withOuterReads = subqueriesOfWhere.Exists(
                    s => ReadsTheDomain(s, scope, whereScope) || ReadsFurtherOut(s, scope, whereScope));
                plan = FilterFirst(plan, scalarConjuncts, temporalBounds, outer, withOuterReads);
            }

            plan = ReadTwice(
                plan, scope, whereScope,
                [.. inSubqueries.Select(isq => (isq.Subquery.Query, false)), .. existsConjuncts.Select(e => (e.Sq.Subquery.Query, false))]);
            var rows = plan;
            foreach (var isq in inSubqueries)
            {
                plan = LiftInSubqueryToSemiJoin(plan, rows, isq, scope, whereScope);
            }

            foreach (var (e, isNegated) in existsConjuncts)
            {
                plan = LiftExistsOrDesugar(plan, rows, e, isNegated, scope, whereScope, scalarConjuncts);
            }

            plan = ApplyTemporalFilters(plan, temporalBounds);

            if (scalarConjuncts.Count > 0)
            {
                var remaining = JoinAnd(scalarConjuncts);

                // An IN or a correlated EXISTS below the top-level AND (under OR, NOT, CASE …) is a
                // per-row boolean: lift it to a hidden match-count column, as in SELECT. An
                // uncorrelated EXISTS stays the scalar COUNT it is desugared to: one row, no key.
                var whereExists = new List<ExistsExpression>();
                var whereIns = new List<InSubqueryExpression>();
                CollectNonWhereBooleanSubqueries(remaining, whereExists, whereIns);
                var beforeLift = plan.Schema;
                var (withBooleans, whereExistsMap, whereInMap) = WrapWithNonWhereBooleanSubqueries(
                    plan, scope, whereScope, whereExists, whereIns, liftUncorrelatedExists: false);
                plan = withBooleans;
                var wherePreBound = BuildPreBoundFromBoolMaps(whereExistsMap, whereInMap);

                var whereInput = plan;
                var whereSubs = new List<SubqueryExpression>();
                CollectSubqueriesIntoExcludingBound(remaining, whereSubs, whereExistsMap, whereInMap);
                plan = WrapWithScalarSubqueries(plan, scope, whereScope, whereSubs, out var whereSubMap);
                var pred = ResolveScalarExpression(remaining, plan.Schema, whereSubMap, outer, wherePreBound);
                (plan, pred) = PushScalarPredicates(whereInput, plan, pred);
                EnsureBooleanCoercible(pred, "WHERE");
                plan = new FilterPlan(plan, pred);

                // The lift's match counts are the filter's own: drop them, so that nothing
                // above (SELECT *, DISTINCT, GROUP BY) sees them.
                if (wherePreBound is not null)
                {
                    var keep = new List<ProjectionItem>(beforeLift.Count);
                    for (var i = 0; i < beforeLift.Count; i++)
                    {
                        keep.Add(new ProjectionItem(new ResolvedColumn(i, beforeLift[i].Type), beforeLift[i].Name, beforeLift[i].Qualifier));
                    }

                    plan = new ProjectPlan(plan, keep, beforeLift);
                }
            }
        }

        // Aggregation?
        var hasGroupBy = stmt.GroupBy.Count > 0;
        var hasAggregates = HasAggregate(stmt.Items) || (stmt.Having is not null && HasAggregate(stmt.Having));

        if (!hasGroupBy && !hasAggregates)
        {
            if (stmt.Having is not null)
            {
                throw new ResolveException("HAVING without GROUP BY or aggregate");
            }

            // Non-aggregate SELECT: lift any non-WHERE boolean subqueries
            // (correlated/uncorrelated EXISTS, IN, NOT IN, NOT EXISTS in
            // SELECT items) to hidden match-count columns FIRST so that the
            // scalar-resolve below sees their bindings. Then collect any
            // remaining SubqueryExpressions (regular scalar subqueries) and
            // wrap as today.
            var selectExists = new List<ExistsExpression>();
            var selectInSubs = new List<InSubqueryExpression>();
            foreach (var item in stmt.Items)
            {
                if (item is ExpressionSelectItem esi)
                {
                    CollectNonWhereBooleanSubqueries(esi.Expression, selectExists, selectInSubs);
                }
            }

            // Lift ALL non-WHERE EXISTS/IN via the pre-pass for uniformity.
            // The path works for both correlated and uncorrelated forms;
            // uncorrelated subqueries produce a no-GroupBy aggregate layered
            // via ScalarSubqueryJoinPlan (same semantic shape as the
            // parser-time CountSubquery path).
            var selectScope = new OuterScope(plan.Schema, outer);
            var (planAfterBool, existsMap, inMap) = WrapWithNonWhereBooleanSubqueries(
                plan, scope, selectScope, selectExists, selectInSubs);
            plan = planAfterBool;

            var selectSubs = new List<SubqueryExpression>();
            foreach (var item in stmt.Items)
            {
                if (item is ExpressionSelectItem esi)
                {
                    CollectSubqueriesIntoExcludingBound(esi.Expression, selectSubs, existsMap, inMap);
                }
            }

            var selectInput = plan;
            plan = WrapWithScalarSubqueries(plan, scope, selectScope, selectSubs, out var selectSubMap);
            var selectJoined = plan;
            var preBound = BuildPreBoundFromBoolMaps(existsMap, inMap);
            (plan, preBound) = WrapWithSelectUnnest(plan, stmt.Items, preBound, selectSubMap, outer);
            var projections = ResolveProjections(stmt.Items, plan.Schema, outer, selectSubMap, preBound);
            if (ReferenceEquals(plan, selectJoined))
            {
                // Not over an unnested list, which may read the scalars too.
                (plan, projections) = PushScalarPredicates(selectInput, plan, projections);
            }

            LogicalPlan projected = new ProjectPlan(plan, projections, BuildProjectSchema(projections));
            return stmt.Distinct ? new DistinctPlan(projected) : projected;
        }

        if (stmt.Items.Any(i => i is ExpressionSelectItem esi && FindUnnests(esi.Expression).Count > 0))
        {
            throw new ResolveException("UNNEST in a SELECT that aggregates is not supported");
        }

        // Aggregation path. Resolve GROUP BY keys against the pre-aggregate
        // schema. A key may be any scalar expression (e.g. CAST(ts AS DATE),
        // a + b); a bare column keeps its name/qualifier so SELECT/HAVING can
        // still reference it by name and the output column reads naturally.
        // SELECT * names every column: expand it, so that each column must be a
        // key (PostgreSQL accepts the star when every column is grouped).
        stmt = stmt with { Items = ExpandStarsForGrouping(stmt.Items, plan.Schema) };

        // GROUP BY n names the n-th item of the select list, as in PostgreSQL and Calcite (so
        // Feldera); read as the constant n, it would put every row into one group.
        var perGroup = new List<Expression>();
        stmt = stmt with { GroupBy = GroupByPositions(stmt.GroupBy, stmt.Items, plan.Schema, scope, outer, perGroup) };

        // A subquery in a key or in an aggregate's argument is evaluated for each row, before the rows are
        // grouped: a hidden column of the aggregate's input. One elsewhere in SELECT and HAVING is evaluated for
        // each group, after it.
        (plan, var perRow) = LayerRowSubqueries(plan, scope, outer, stmt);

        var groupKeyExprs = new List<ResolvedExpression>();
        var groupKeyAstItems = new List<(Expression Ast, int OutputIndex)>();
        var groupCols = new List<SchemaColumn>();
        var seenKeys = new Dictionary<ResolvedExpression, int>();
        for (var i = 0; i < stmt.GroupBy.Count; i++)
        {
            var gb = stmt.GroupBy[i];
            if (HasAggregate(gb))
            {
                throw new ResolveException("aggregate functions are not allowed in a GROUP BY key");
            }

            ResolvedExpression resolved;
            SchemaColumn col;
            if (gb is ColumnReference cref && ResolveColumn(cref, plan.Schema, outer) is ResolvedColumn)
            {
                var idx = plan.Schema.Resolve(cref.Qualifier, cref.Name);
                var src = plan.Schema[idx];
                resolved = new ResolvedColumn(idx, src.Type);
                col = new SchemaColumn(src.Name, src.Type, src.Qualifier);
            }
            else
            {
                resolved = ResolveScalarExpression(gb, plan.Schema, perRow.Scalars, outer, perRow.Booleans);
                var (name, _) = DeriveProjectionName(gb, null);
                col = new SchemaColumn(name, resolved.Type);
            }

            // A repeated key (GROUP BY a, a, or a and t.a) groups nothing more:
            // it reads the first one's output column, as in PostgreSQL.
            if (seenKeys.TryGetValue(resolved, out var first))
            {
                groupKeyAstItems.Add((gb, first));
                perRow.Bind(gb, new ResolvedColumn(first, col.Type));
                continue;
            }

            seenKeys[resolved] = groupCols.Count;
            groupKeyAstItems.Add((gb, groupCols.Count));
            perRow.Bind(gb, new ResolvedColumn(groupCols.Count, col.Type));
            groupKeyExprs.Add(resolved);
            groupCols.Add(col);
        }

        // Collect aggregates by a light pre-walk of SELECT + HAVING. Final
        // ResolvedExpressions for these contexts are built later (once we
        // know the post-aggregate / post-subquery-join schema).
        var aggregates = new List<AggregateCall>();
        var aggIndex = new Dictionary<AggregateKey, int>();
        var aggStart = groupCols.Count;

        foreach (var item in stmt.Items)
        {
            if (item is StarSelectItem)
            {
                throw new ResolveException("SELECT * is not allowed with GROUP BY / aggregates");
            }

            var exprItem = (ExpressionSelectItem)item;
            CollectAggregatesInto(exprItem.Expression, plan.Schema, groupKeyAstItems, aggregates, aggIndex, aggStart, outer, perRow);
        }

        if (stmt.Having is not null)
        {
            CollectAggregatesInto(stmt.Having, plan.Schema, groupKeyAstItems, aggregates, aggIndex, aggStart, outer, perRow);
        }

        var resolvedItems = new List<(ResolvedExpression Expr, string Name, string? Qualifier)>();

        // Build aggregated-schema columns for aggregates.
        var aggCols = new List<SchemaColumn>(aggregates.Count);
        for (var i = 0; i < aggregates.Count; i++)
        {
            aggCols.Add(new SchemaColumn("$agg" + i, aggregates[i].ResultType));
        }

        var groupedSchema = new Schema([.. groupCols, .. aggCols]);

        // In place: the plan holds this list, which the passes below read by index.
        var marked = MarkDuckDbAverages(aggregates, grouped: groupKeyExprs.Count > 0, AsDuckDbPlansIt(plan, perGroup, aggregates, scope, perRow.Scope));
        for (var i = 0; i < aggregates.Count; i++)
        {
            aggregates[i] = marked[i];
        }

        LogicalPlan aggPlan = new AggregatePlan(plan, groupKeyExprs, aggregates, groupedSchema);

        // HAVING — non-WHERE boolean pre-pass (EXISTS / IN lift), then
        // scalar-subquery pre-pass, then resolve the filter predicate.
        LogicalPlan withHaving = aggPlan;
        var groupScope = new OuterScope(groupedSchema, outer, plan.Schema);
        if (stmt.Having is not null)
        {
            var havingExists = new List<ExistsExpression>();
            var havingIns = new List<InSubqueryExpression>();
            CollectNonWhereBooleanSubqueries(stmt.Having, havingExists, havingIns, perRow.Bound);
            var (planAfterBoolH, havingExistsMap, havingInMap) =
                WrapWithNonWhereBooleanSubqueries(withHaving, scope, groupScope, havingExists, havingIns);
            withHaving = planAfterBoolH;

            var havingScalarSubs = new List<SubqueryExpression>();
            CollectSubqueriesIntoExcludingBound(stmt.Having, havingScalarSubs, havingExistsMap, havingInMap, perRow.Bound);
            var havingInput = withHaving;
            withHaving = WrapWithScalarSubqueries(withHaving, scope, groupScope, havingScalarSubs, out var havingSubMap);

            var havingPreBound = BuildPreBoundFromBoolMaps(havingExistsMap, havingInMap, perRow.Bound);
            var havingPred = ResolvePostAggregateExpression(
                stmt.Having, plan.Schema, groupKeyAstItems, aggregates, aggIndex, aggStart,
                havingSubMap, withHaving.Schema, havingPreBound, outer);
            (withHaving, havingPred) = PushScalarPredicates(havingInput, withHaving, havingPred);
            EnsureBooleanCoercible(havingPred, "HAVING");
            withHaving = new FilterPlan(withHaving, havingPred);
        }

        // SELECT (aggregate path) — non-WHERE boolean pre-pass for the
        // projection list, then scalar-subquery pre-pass.
        var selectExistsAgg = new List<ExistsExpression>();
        var selectInsAgg = new List<InSubqueryExpression>();
        foreach (var item in stmt.Items)
        {
            if (item is ExpressionSelectItem esi)
            {
                CollectNonWhereBooleanSubqueries(esi.Expression, selectExistsAgg, selectInsAgg, perRow.Bound);
            }
        }

        var (withHavingPlusBool, existsMapAgg, inMapAgg) =
            WrapWithNonWhereBooleanSubqueries(withHaving, scope, groupScope, selectExistsAgg, selectInsAgg);
        withHaving = withHavingPlusBool;

        var selectSubsAgg = new List<SubqueryExpression>();
        foreach (var item in stmt.Items)
        {
            if (item is ExpressionSelectItem esi)
            {
                CollectSubqueriesIntoExcludingBound(esi.Expression, selectSubsAgg, existsMapAgg, inMapAgg, perRow.Bound);
            }
        }

        var selectAggInput = withHaving;
        withHaving = WrapWithScalarSubqueries(withHaving, scope, groupScope, selectSubsAgg, out var selectSubMapAgg);
        var selectPreBoundAgg = BuildPreBoundFromBoolMaps(existsMapAgg, inMapAgg, perRow.Bound);

        resolvedItems.Clear();
        foreach (var item in stmt.Items)
        {
            var exprItem = (ExpressionSelectItem)item;
            var resolved = ResolvePostAggregateExpression(
                exprItem.Expression, plan.Schema, groupKeyAstItems, aggregates, aggIndex, aggStart,
                selectSubMapAgg, withHaving.Schema, selectPreBoundAgg, outer);

            var (name, qualifier) = DeriveProjectionName(exprItem.Expression, exprItem.Alias);
            resolvedItems.Add((resolved, name, qualifier));
        }

        var projItems = new List<ProjectionItem>(resolvedItems.Count);
        foreach (var (e, n, q) in resolvedItems)
        {
            projItems.Add(new ProjectionItem(e, n, q));
        }

        (withHaving, projItems) = PushScalarPredicates(selectAggInput, withHaving, projItems);
        LogicalPlan aggProjected = new ProjectPlan(withHaving, projItems, BuildProjectSchema(projItems));
        return stmt.Distinct ? new DistinctPlan(aggProjected) : aggProjected;
    }

    // ---------- Recursive CTE ----------

    /// <summary>
    /// The scope of a <c>WITH</c> clause: <paramref name="outerScope"/> and the clause's CTEs, each
    /// resolved in the scope of those before it, or, in a <c>WITH MUTUALLY RECURSIVE</c> clause, all
    /// bindings at once (<see cref="DeclareMutuallyRecursive"/>). The list is that of several clauses where
    /// one follows another, <c>WITH a … (WITH b …)</c>; each is declared as what it is. A name the scope
    /// already holds, an enclosing CTE's included, is an error. A CTE sees what the query with the clause sees outside itself,
    /// <paramref name="outer"/>.
    /// </summary>
    private IReadOnlyDictionary<string, CteRef> DeclareCtes(
        IReadOnlyList<CteDefinition> ctes,
        IReadOnlyDictionary<string, CteRef> outerScope,
        OuterScope? outer)
    {
        if (ctes.Count == 0)
        {
            return outerScope;
        }

        var scope = new Dictionary<string, CteRef>(outerScope, StringComparer.Ordinal);
        for (var i = 0; i < ctes.Count; i++)
        {
            var cte = ctes[i];
            if (cte.Mutual is { } clause)
            {
                var bindings = ctes.Skip(i).TakeWhile(c => ReferenceEquals(c.Mutual, clause)).ToList();
                DeclareMutuallyRecursive(bindings, scope, outer);
                i += bindings.Count - 1;
                continue;
            }

            if (scope.ContainsKey(cte.Name))
            {
                throw new ResolveException($"duplicate CTE name '{cte.Name}'");
            }

            scope[cte.Name] = ResolveCte(cte, scope, outer);
        }

        return scope;
    }

    /// <summary>
    /// Declare the bindings of a <c>WITH MUTUALLY RECURSIVE</c> clause (Materialize's) in
    /// <paramref name="scope"/>: one <see cref="RecursiveLoop"/> whose relations are the bindings
    /// in their order, each with its declared columns (nullable) and its body as written, a
    /// multiset unless the body says otherwise. Every body is resolved in a scope that holds all the
    /// bindings, so a binding reads those before it, those after it and itself. A body's columns
    /// must have the declared types or types that widen to them implicitly (the rule of a
    /// <c>UNION</c>'s branches). The clause's option gives the loop's rounds
    /// (<c>RETURN AT RECURSION LIMIT n</c>: the values after n iterations) or its limit
    /// (<c>ERROR AT RECURSION LIMIT n</c>: the step fails when the n-th iteration still changes a
    /// binding).
    /// </summary>
    private void DeclareMutuallyRecursive(IReadOnlyList<CteDefinition> bindings, Dictionary<string, CteRef> scope, OuterScope? outer)
    {
        var schemas = new List<Schema>(bindings.Count);
        var relations = new List<RecursiveRelation>(bindings.Count);
        foreach (var binding in bindings)
        {
            if (scope.ContainsKey(binding.Name))
            {
                throw new ResolveException($"duplicate CTE name '{binding.Name}'");
            }

            var schema = DeclaredSchema(binding);

            // Until the bodies are resolved, the reference and the body are an empty relation of the
            // declared columns.
            var reference = new CteRef(binding.Name, new UnionAllPlan([], schema)) { Outer = outer };
            relations.Add(new RecursiveRelation(reference, reference.Plan));
            schemas.Add(schema);
            scope[binding.Name] = reference;
        }

        var limit = bindings[0].Mutual!.Limit;
        var loop = new RecursiveLoop(
            relations,
            rounds: limit is { Action: RecursionLimitAction.Return } ? limit.Limit : null,
            errorLimit: limit is { Action: RecursionLimitAction.Error } ? limit.Limit : null);
        for (var i = 0; i < relations.Count; i++)
        {
            relations[i].Ref.Plan = new RecursivePlan(loop, i, schemas[i]);
        }

        for (var i = 0; i < relations.Count; i++)
        {
            var body = ResolveQuery(bindings[i].Query, scope, outer);
            relations[i].Body = AlignToDeclared(body, schemas[i], bindings[i].Name);
        }
    }

    /// <summary>The declared columns of a <c>WITH MUTUALLY RECURSIVE</c> binding, every one nullable.</summary>
    private static Schema DeclaredSchema(CteDefinition binding)
    {
        var columns = new List<SchemaColumn>(binding.Columns!.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in binding.Columns)
        {
            if (!names.Add(column.Name))
            {
                throw new ResolveException(
                    $"WITH MUTUALLY RECURSIVE binding '{binding.Name}' declares column '{column.Name}' twice");
            }

            if (column.Type is { Name: "ROW", Fields: not null })
            {
                throw new ResolveException(
                    $"column '{column.Name}' of WITH MUTUALLY RECURSIVE binding '{binding.Name}': ROW columns are " +
                    "not supported");
            }

            columns.Add(new SchemaColumn(column.Name, TypeInference.FromSpec(column.Type, nullable: true), Qualifier: null));
        }

        return new Schema(columns);
    }

    /// <summary>
    /// A binding's body in its declared columns: as many columns as declared, each of the declared
    /// type or one that widens to it implicitly, cast where it differs.
    /// </summary>
    private static LogicalPlan AlignToDeclared(LogicalPlan body, Schema declared, string binding)
    {
        if (body.Schema.Count != declared.Count)
        {
            throw new ResolveException(
                $"WITH MUTUALLY RECURSIVE binding '{binding}' declares {declared.Count} column(s), its body gives " +
                $"{body.Schema.Count}");
        }

        for (var i = 0; i < declared.Count; i++)
        {
            var given = body.Schema[i].Type;
            if (!WidensTo(given, declared[i].Type))
            {
                throw new ResolveException(
                    $"WITH MUTUALLY RECURSIVE binding '{binding}': column '{declared[i].Name}' is declared " +
                    $"{declared[i].Type.Display}, its body gives {given.Display}; a CAST in the body converts it");
            }
        }

        return AlignBranchToUnion(body, declared);
    }

    /// <summary>Whether <paramref name="given"/> is <paramref name="declared"/> or widens to it implicitly.</summary>
    private static bool WidensTo(SqlType given, SqlType declared)
    {
        if (given is SqlNullType || SameTypeIgnoringNullable(given, declared))
        {
            return true;
        }

        try
        {
            return SameTypeIgnoringNullable(TypeInference.CommonComparableType(given, declared), declared);
        }
        catch (ResolveException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resolve one CTE of a <c>WITH</c> clause. Under <c>WITH RECURSIVE</c> a CTE that reads itself
    /// is recursive; one that does not is an ordinary CTE (the keyword marks the clause, not each
    /// CTE, as in standard SQL).
    /// </summary>
    private CteRef ResolveCte(CteDefinition cte, IReadOnlyDictionary<string, CteRef> scope, OuterScope? outer)
    {
        if (cte.Trampoline is not null)
        {
            return ResolveTrampoline(cte, scope, outer);
        }

        if (cte.IsRecursive && QueryReferencesName(cte.Query, cte.Name))
        {
            return ResolveRecursiveCte(cte, scope, outer);
        }

        // c(a, b) AS (q) is c AS (SELECT * FROM (q) c(a, b)).
        var query = cte.ColumnNames is null
            ? cte.Query
            : new SelectStatement(
                [new StarSelectItem(null)], new DerivedTableReference(cte.Query, cte.Name, ColumnNames: cte.ColumnNames), null, [], null, []);
        var reference = new CteRef(cte.Name, ResolveQuery(query, scope, outer)) { Outer = outer };
        _cteQueries[reference] = query;
        return reference;
    }

    /// <summary>
    /// Resolve a recursive CTE, <c>r AS (base UNION [ALL] step(r))</c>, as a
    /// <see cref="RecursiveLoop"/> of one relation whose body is
    /// <c>DISTINCT(base UNION ALL step(r))</c>: a recursive CTE is a set whether its branches are
    /// joined by <c>UNION</c> or <c>UNION ALL</c>, computed from the empty relation until it no
    /// longer changes. Branches are partitioned at the AST level by whether they read the CTE's
    /// name; the branches that do not (at least one) give the schema, and the others are resolved
    /// in a scope that holds the CTE with that schema. A column is nullable when a branch can give
    /// it NULL: when a step gives NULL in a column the base cases do not (a <c>LEFT JOIN</c>, a NULL
    /// literal), the column becomes nullable and the steps are resolved again, as what they give
    /// can depend on it (a step passing the column on), until no column changes; each pass makes
    /// at least one more column nullable.
    /// </summary>
    private CteRef ResolveRecursiveCte(CteDefinition cte, IReadOnlyDictionary<string, CteRef> outerScope, OuterScope? outer)
    {
        if (cte.Query is not SetOpQuery { Kind: SetOpKind.UnionAll or SetOpKind.Union } unionBody)
        {
            throw new ResolveException(
                $"recursive CTE '{cte.Name}' must be a UNION or UNION ALL of a base case and a recursive step");
        }

        // AST-level partition: which branches mention the CTE's name?
        var baseAst = new List<SqlQuery>();
        var recAst = new List<SqlQuery>();
        foreach (var branch in unionBody.Branches)
        {
            if (QueryReferencesName(branch, cte.Name))
            {
                recAst.Add(branch);
            }
            else
            {
                baseAst.Add(branch);
            }
        }

        if (baseAst.Count == 0)
        {
            throw new ResolveException(
                $"recursive CTE '{cte.Name}' needs at least one non-self-referencing branch (base case)");
        }

        // CTEs declared on the union itself are visible to every branch.
        var unionScope = DeclareCtes(unionBody.Ctes, outerScope, outer);

        // Resolve base branches without the CTE in scope and unify their schemas to derive the
        // CTE's shape.
        var baseResolved = new List<LogicalPlan>(baseAst.Count);
        foreach (var b in baseAst)
        {
            baseResolved.Add(ResolveQuery(b, unionScope, outer));
        }

        var unifiedSchema = UnifyBranchSchemas(baseResolved, $"recursive CTE '{cte.Name}' base case");
        unifiedSchema = new Schema([.. unifiedSchema.Columns.Zip(
            Named(unifiedSchema, cte.ColumnNames, $"recursive CTE '{cte.Name}'"), (column, name) => column with { Name = name })]);
        while (true)
        {
            // The relation and its reference exist before the step branches are resolved: they
            // read the reference, whose plan is the relation's value at the end of the loop.
            var selfRef = new CteRef(cte.Name, CombineBranches(baseResolved, unifiedSchema)) { Outer = outer };
            var relation = new RecursiveRelation(selfRef, selfRef.Plan);
            var loop = new RecursiveLoop([relation]);
            selfRef.Plan = new RecursivePlan(loop, 0, unifiedSchema);
            var extendedScope = new Dictionary<string, CteRef>(unionScope, StringComparer.Ordinal)
            {
                [cte.Name] = selfRef,
            };

            var recResolved = new List<LogicalPlan>(recAst.Count);
            foreach (var b in recAst)
            {
                var step = ResolveQuery(b, extendedScope, outer);
                if (step.Schema.Count != unifiedSchema.Count)
                {
                    throw new ResolveException(
                        $"recursive CTE '{cte.Name}' recursive step: branches must have the same column count as the base case (got {step.Schema.Count} vs {unifiedSchema.Count})");
                }

                recResolved.Add(step);
            }

            var widened = WithNullableFrom(unifiedSchema, recResolved);
            if (!ReferenceEquals(widened, unifiedSchema))
            {
                unifiedSchema = widened;
                continue;
            }

            relation.Body = new DistinctPlan(CombineBranches(Aligned(baseResolved, recResolved, unifiedSchema), unifiedSchema));
            return selfRef;
        }
    }

    /// <summary>
    /// <paramref name="schema"/> with every column made nullable that one of
    /// <paramref name="branches"/> (each as wide as <paramref name="schema"/>) gives as nullable; the same instance
    /// when there is none.
    /// </summary>
    private static Schema WithNullableFrom(Schema schema, IReadOnlyList<LogicalPlan> branches)
    {
        List<SchemaColumn>? columns = null;
        for (var c = 0; c < schema.Count; c++)
        {
            if (!schema[c].Type.Nullable && branches.Any(b => b.Schema[c].Type.Nullable))
            {
                columns ??= [.. schema.Columns];
                columns[c] = columns[c] with { Type = columns[c].Type.WithNullable(true) };
            }
        }

        return columns is null ? schema : new Schema(columns);
    }

    private static List<LogicalPlan> Aligned(List<LogicalPlan> baseResolved, List<LogicalPlan> recResolved, Schema unifiedSchema)
    {
        var aligned = new List<LogicalPlan>(baseResolved.Count + recResolved.Count);
        foreach (var b in baseResolved.Concat(recResolved))
        {
            aligned.Add(AlignBranchToUnion(b, unifiedSchema));
        }

        return aligned;
    }

    private static Schema UnifyBranchSchemas(IReadOnlyList<LogicalPlan> branches, string contextForErrors)
    {
        var arity = branches[0].Schema.Count;
        for (var i = 1; i < branches.Count; i++)
        {
            if (branches[i].Schema.Count != arity)
            {
                throw new ResolveException(
                    $"{contextForErrors}: branches must have the same column count");
            }
        }

        var cols = new List<SchemaColumn>(arity);
        for (var c = 0; c < arity; c++)
        {
            var t = branches[0].Schema[c].Type;
            for (var i = 1; i < branches.Count; i++)
            {
                t = TypeInference.CommonComparableType(t, branches[i].Schema[c].Type);
            }

            cols.Add(new SchemaColumn(branches[0].Schema[c].Name, t, Qualifier: null));
        }

        return new Schema(cols);
    }

    private static LogicalPlan CombineBranches(List<LogicalPlan> branches, Schema schema)
    {
        if (branches.Count == 1)
        {
            return branches[0];
        }

        return new UnionAllPlan(branches, schema);
    }

    /// <summary>
    /// AST-level check for whether a query mentions <paramref name="name"/> as a table reference
    /// anywhere: in FROM (joins, derived tables, window table functions), and in every expression
    /// (subqueries of WHERE, HAVING, the select list, join conditions, CASE, IN, EXISTS, window
    /// specifications, ORDER BY). Used to tell recursive CTEs and their recursive branches apart.
    /// Over-approximates when a same-named inner CTE shadows the outer one.
    /// </summary>
    private static bool QueryReferencesName(SqlQuery q, string name) => q switch
    {
        SelectStatement s =>
            FromReferencesName(s.From, name)
            || (s.Where is not null && ExpressionReferencesName(s.Where, name))
            || s.GroupBy.Any(g => ExpressionReferencesName(g, name))
            || (s.Having is not null && ExpressionReferencesName(s.Having, name))
            || s.Items.Any(i => SelectItemReferencesName(i, name))
            || s.Ctes.Any(c => c.Queries.Any(b => QueryReferencesName(b, name))),
        SetOpQuery u =>
            u.Branches.Any(b => QueryReferencesName(b, name))
            || u.Ctes.Any(c => c.Queries.Any(b => QueryReferencesName(b, name))),
        OrderLimitQuery o =>
            QueryReferencesName(o.Input, name)
            || o.OrderBy.Any(i => ExpressionReferencesName(i.Expression, name))
            || o.Ctes.Any(c => c.Queries.Any(b => QueryReferencesName(b, name))),
        _ => throw new InvalidOperationException($"unexpected query node {q.GetType().Name}"),
    };

    private static bool FromReferencesName(FromClause? from, string name) => from switch
    {
        null => false,
        TableReference tr => !tr.Frontier && string.Equals(tr.TableName, name, StringComparison.Ordinal),
        DerivedTableReference d => QueryReferencesName(d.Query, name),
        UnnestTableReference u => ExpressionReferencesName(u.List, name),
        ValuesTableReference v => v.Rows.Any(r => r.Any(e => ExpressionReferencesName(e, name))),
        NoFromClause => false,
        WindowTableFunction w =>
            FromReferencesName(w.Source, name) || w.SizeArgs.Any(a => ExpressionReferencesName(a, name)),
        JoinClause jc =>
            FromReferencesName(jc.Left, name)
            || FromReferencesName(jc.Right, name)
            || (jc.OnCondition is not null && ExpressionReferencesName(jc.OnCondition, name))
            || (jc.MatchCondition is not null && ExpressionReferencesName(jc.MatchCondition, name)),
        _ => throw new InvalidOperationException($"unexpected FROM node {from.GetType().Name}"),
    };

    private static bool SelectItemReferencesName(SelectItem item, string name) => item switch
    {
        ExpressionSelectItem e => ExpressionReferencesName(e.Expression, name),
        _ => false,
    };

    private static bool ExpressionReferencesName(Expression expr, string name) => expr switch
    {
        LiteralExpression or ColumnReference or NowExpression or LambdaParameterReference => false,
        LambdaExpression l => ExpressionReferencesName(l.Body, name),
        BinaryExpression b => ExpressionReferencesName(b.Left, name) || ExpressionReferencesName(b.Right, name),
        UnaryExpression u => ExpressionReferencesName(u.Operand, name),
        IsNullExpression isn => ExpressionReferencesName(isn.Operand, name),
        CastExpression c => ExpressionReferencesName(c.Operand, name),
        FunctionCallExpression fn => fn.Arguments.Any(a => ExpressionReferencesName(a, name)),
        WindowFunctionExpression w =>
            w.Arguments.Any(a => ExpressionReferencesName(a, name))
            || w.Over.PartitionBy.Any(a => ExpressionReferencesName(a, name))
            || w.Over.OrderBy.Any(i => ExpressionReferencesName(i.Expression, name)),
        SubqueryExpression sq => QueryReferencesName(sq.Query, name),
        InListExpression il => ExpressionReferencesName(il.Probe, name)
            || il.Values.Any(v => ExpressionReferencesName(v, name)),
        InSubqueryExpression ins => ExpressionReferencesName(ins.Probe, name)
            || ExpressionReferencesName(ins.Subquery, name),
        ExistsExpression ex => ExpressionReferencesName(ex.Subquery, name)
            || ExpressionReferencesName(ex.CountSubquery, name),
        CaseExpression ce => ce.Whens.Any(w => ExpressionReferencesName(w.Condition, name)
                                               || ExpressionReferencesName(w.Result, name))
            || (ce.ElseResult is not null && ExpressionReferencesName(ce.ElseResult, name)),
        _ => throw new InvalidOperationException($"unexpected expression node {expr.GetType().Name}"),
    };

    // ---------- Set operations (UNION [ALL] / INTERSECT / EXCEPT) ----------

    private LogicalPlan ResolveSetOp(
        SetOpQuery query,
        IReadOnlyDictionary<string, CteRef> outerCteScope,
        OuterScope? outer)
    {
        if (query.Branches.Count < 2)
        {
            throw new ResolveException($"{KindName(query.Kind)} requires at least two branches");
        }

        // Query-level CTEs visible to every branch.
        var scope = DeclareCtes(query.Ctes, outerCteScope, outer);

        // Resolve each branch and compute a shared unified schema (same rules
        // as UNION ALL — common comparable type per column, nullable if any
        // branch is nullable, names from the first branch).
        var branches = new List<LogicalPlan>(query.Branches.Count);
        foreach (var b in query.Branches)
        {
            branches.Add(ResolveQuery(b, scope, outer));
        }

        var arity = branches[0].Schema.Count;
        for (var i = 1; i < branches.Count; i++)
        {
            if (branches[i].Schema.Count != arity)
            {
                throw new ResolveException(
                    $"{KindName(query.Kind)} branches must have the same column count (got {arity} vs {branches[i].Schema.Count})");
            }
        }

        var unifiedCols = new List<SchemaColumn>(arity);
        var asDuckDbs = new bool[arity];
        for (var col = 0; col < arity; col++)
        {
            var common = branches[0].Schema[col].Type;
            for (var b = 1; b < branches.Count; b++)
            {
                common = TypeInference.CommonComparableType(common, branches[b].Schema[col].Type);
            }

            // DuckDB's common type of DECIMALs, which may cut the scale (DuckDbCommonType), where every branch's column
            // can be read as DuckDB types it (BranchValue).
            var items = branches.Select((plan, b) => BranchValue(plan, query.Branches[b], col)).ToList();
            if (items.All(i => i is not null) && DuckDbCommonType(items.Select(i => i!.Value), common) is { } duckDb)
            {
                common = duckDb;
                asDuckDbs[col] = true;
            }
            else
            {
                asDuckDbs[col] = common is not SqlDecimalType;
            }

            unifiedCols.Add(new SchemaColumn(branches[0].Schema[col].Name, common, Qualifier: null));
        }

        var unifiedSchema = new Schema(unifiedCols);
        var aligned = new List<LogicalPlan>(branches.Count);
        foreach (var b in branches)
        {
            aligned.Add(AlignBranchToUnion(b, unifiedSchema));
        }

        var result = query.Kind switch
        {
            SetOpKind.UnionAll => new UnionAllPlan(aligned, unifiedSchema),
            SetOpKind.Union => new DistinctPlan(new UnionAllPlan(aligned, unifiedSchema)),
            SetOpKind.Intersect => BuildIntersect(aligned, unifiedSchema),
            SetOpKind.Except => BuildExcept(aligned, unifiedSchema),
            _ => throw new ResolveException($"unsupported set-op kind {query.Kind}"),
        };
        _setOpColumnsAsDuckDbs[result] = asDuckDbs;
        return result;
    }

    /// <summary>
    /// A set operation's branch's column <paramref name="column"/>, resolved and as written, as
    /// <see cref="DuckDbCommonType"/> reads DuckDB's type from it (2026-12-21): a SELECT's item, under DISTINCT too; a
    /// column of its FROM, named by an item or by a <c>*</c>, through a derived table or an ordinary CTE into the query
    /// that makes it and from VALUES, whose columns take DuckDB's common type where it can be told (<see cref="FromColumn"/>);
    /// a nested set operation's column where its type is DuckDB's; an <c>ORDER BY … LIMIT</c>'s query's. Null where
    /// DuckDB's type cannot be told (a <c>*</c> beside other items or over a FROM of another shape, a sort column the
    /// query does not select): the set operation then keeps DbspNet's type, which holds every value's scale.
    /// </summary>
    private (ResolvedExpression, Expression)? BranchValue(LogicalPlan plan, SqlQuery query, int column)
    {
        switch (query)
        {
            case SetOpQuery:
                return _setOpColumnsAsDuckDbs.TryGetValue(plan, out var asDuckDbs) && asDuckDbs[column] ? AsTyped(plan.Schema[column].Type) : null;
            case SelectStatement select:
                if (select.Distinct && plan is DistinctPlan distinct)
                {
                    plan = distinct.Input;
                }

                if (plan is not ProjectPlan project || column >= project.Projections.Count)
                {
                    return null;
                }

                var resolved = project.Projections[column].Expression;
                if (select.Items.Count == project.Projections.Count && select.Items.All(i => i is ExpressionSelectItem))
                {
                    var item = ((ExpressionSelectItem)select.Items[column]).Expression;

                    // A column of a derived table, VALUES or a CTE (also a join's side), whose type may be DbspNet's
                    // wider one of a decimal literal inside it; any other column is taken at its type, as
                    // DuckDbDecimalOf takes one.
                    if (item is ColumnReference && resolved is ResolvedColumn named)
                    {
                        switch (select.From)
                        {
                            case DerivedTableReference or ValuesTableReference:
                            case TableReference when FromIsCte(project.Input):
                                return FromColumn(select.From, project.Input, named.Index);
                            case JoinClause:
                                return FromColumn(select.From, project.Input, named.Index) ?? (resolved, item);
                        }
                    }

                    return (resolved, item);
                }

                return select.Items is [StarSelectItem] && resolved is ResolvedColumn starred
                    ? FromColumn(select.From, project.Input, starred.Index)
                    : null;
            case OrderLimitQuery ordered:
                // ORDER BY … LIMIT: a TOP-K of the query's rows, under a projection that drops the hidden sort columns.
                if (plan is ProjectPlan cut && cut.Projections.Select((p, i) => p.Expression is ResolvedColumn c && c.Index == i).All(x => x))
                {
                    plan = cut.Input;
                }

                return BranchValue(plan is TopKPlan top ? top.Input : plan, ordered.Input, column);
            default:
                return null;
        }
    }

    /// <summary>Whether a SELECT's FROM, below its WHERE, is a CTE read through its query (<see cref="FromColumn"/>).</summary>
    private bool FromIsCte(LogicalPlan input) => Unfiltered(input) is CteScanPlan scan && _cteQueries.ContainsKey(scan.Cte);

    private static LogicalPlan Unfiltered(LogicalPlan input)
    {
        while (input is FilterPlan filter)
        {
            input = filter.Input;
        }

        return input;
    }

    /// <summary>
    /// The column <paramref name="index"/> of a SELECT's <paramref name="from"/>, whose plan below the WHERE is
    /// <paramref name="input"/>, as <see cref="BranchValue"/> reads it: through a derived table or an ordinary CTE, the
    /// column of the query that makes it; of VALUES, its rows' common type as DuckDB types them; of a table, a view or a
    /// recursive CTE, its type; of a join, the column of its side. Null where it cannot be told.
    /// </summary>
    private (ResolvedExpression, Expression)? FromColumn(FromClause from, LogicalPlan input, int index)
    {
        input = Unfiltered(input);
        if (index < 0 || index >= input.Schema.Count)
        {
            return null;
        }

        switch (from, input)
        {
            case (DerivedTableReference derived, ProjectPlan renamed)
                when renamed.Projections.Count == renamed.Input.Schema.Count && renamed.Projections[index].Expression is ResolvedColumn inner:
                return BranchValue(renamed.Input, derived.Query, inner.Index);
            case (ValuesTableReference values, ValuesPlan rows):
                var type = rows.Schema[index].Type;
                return type is not SqlDecimalType
                    || DuckDbCommonType(rows.Rows.Select((row, r) => (row[index], values.Rows[r][index])), type) is not null
                    ? AsTyped(type)
                    : null;
            case (TableReference, CteScanPlan scan) when _cteQueries.TryGetValue(scan.Cte, out var cte):
                return BranchValue(scan.Cte.Plan, cte, index);
            case (TableReference, ScanPlan or CteScanPlan):
                return AsTyped(input.Schema[index].Type);
            case (JoinClause join, JoinPlan joined) when joined.Left.Schema.Count + joined.Right.Schema.Count == joined.Schema.Count:
                return index < joined.Left.Schema.Count
                    ? FromColumn(join.Left, joined.Left, index)
                    : FromColumn(join.Right, joined.Right, index - joined.Left.Schema.Count);
            default:
                return null;
        }
    }

    /// <summary>A value whose type DuckDB gives it too: a column, as written without a decimal literal.</summary>
    private static (ResolvedExpression, Expression) AsTyped(SqlType type) =>
        (new ResolvedColumn(0, type), new ColumnReference(null, "column"));

    /// <summary>A classified <c>ORDER BY</c> term. Exactly one of
    /// <see cref="OutputExpr"/> (resolved against the inner query's output —
    /// an ordinal, alias, or expression over selected columns) or
    /// <see cref="HiddenPos"/> ≥ 0 (a reference to a non-selected column,
    /// carried as a hidden projection at that position) is set.</summary>
    private readonly record struct OrderTerm(
        ResolvedExpression? OutputExpr, int HiddenPos, bool Descending, bool NullsFirst);

    /// <summary>
    /// Lower an <c>ORDER BY … LIMIT/OFFSET</c> wrapper to a <see cref="TopKPlan"/>.
    /// Each sort key resolves against the inner query's <b>output</b> first (a
    /// 1-based ordinal into the select list, an alias, or an expression over
    /// selected columns). A term that references a column <em>not</em> in the
    /// select list is carried as a hidden projection: the inner <c>SELECT</c> is
    /// re-resolved with the ordering expression appended (so it resolves against
    /// the FROM scope, with the resolver's normal aggregate / non-grouped-column
    /// rules), TOP-K orders by the hidden column, and a final projection strips
    /// it. A bare <c>ORDER BY</c> (no bound) is validated then discarded — row
    /// order is unobservable in the output Z-set, so it cannot affect the result.
    /// </summary>
    private LogicalPlan ResolveOrderLimit(
        OrderLimitQuery query,
        IReadOnlyDictionary<string, CteRef> outerCteScope,
        OuterScope? outer)
    {
        // Query-level CTEs declared on this wrapper are visible to the inner query.
        var scope = DeclareCtes(query.Ctes, outerCteScope, outer);
        var inner = ResolveQuery(query.Input, scope, outer);
        var outputSchema = inner.Schema;

        if (query.ByAll is { } all)
        {
            query = query with
            {
                ByAll = null,
                OrderBy = [.. Enumerable.Range(1, outputSchema.Count)
                    .Select(i => all with { Expression = new LiteralExpression(LiteralKind.Integer, (long)i) })],
            };
        }

        // Classify each term against the output scope; collect the ASTs of the
        // ones that need a hidden column (resolved later against the FROM scope).
        var terms = new OrderTerm[query.OrderBy.Count];
        var hiddenAsts = new List<Parser.Ast.Expression>();
        for (var i = 0; i < query.OrderBy.Count; i++)
        {
            var item = query.OrderBy[i];
            var descending = item.Direction == SortDirection.Descending;
            var nullsFirst = item.Nulls switch
            {
                NullOrdering.NullsFirst => true,
                NullOrdering.NullsLast => false,
                // No explicit NULLS clause: default per the active null collation
                // (High/PostgreSQL by default; Low for Calcite/Feldera).
                _ => NullCollationMode.DefaultNullsFirst(descending),
            };

            if (item.Expression is LiteralExpression { Kind: LiteralKind.Integer, Value: long ordinal })
            {
                if (ordinal < 1 || ordinal > outputSchema.Count)
                {
                    throw new ResolveException(
                        $"ORDER BY position {ordinal} is out of range (1..{outputSchema.Count})");
                }

                var idx = (int)(ordinal - 1);
                terms[i] = new OrderTerm(
                    new ResolvedColumn(idx, outputSchema[idx].Type), -1, descending, nullsFirst);
                continue;
            }

            // Output scope first (alias / selected column / expression over them);
            // SQL resolves an ORDER BY name as an output alias ahead of a table
            // column. A term that fails here references a non-selected column.
            var outExpr = TryResolveAgainstOutput(item.Expression, outputSchema);
            if (outExpr is not null)
            {
                terms[i] = new OrderTerm(outExpr, -1, descending, nullsFirst);
            }
            else
            {
                terms[i] = new OrderTerm(null, hiddenAsts.Count, descending, nullsFirst);
                hiddenAsts.Add(item.Expression);
            }
        }

        // The plan TOP-K orders over: the inner plan, or — when some term needs a
        // non-selected column — the inner SELECT re-resolved with the ordering
        // expressions appended as hidden trailing columns.
        var basePlan = hiddenAsts.Count == 0
            ? inner
            : ResolveWithHiddenOrderColumns(query.Input, hiddenAsts, scope, outer, outputSchema);
        var baseSchema = basePlan.Schema;

        var sortKeys = new List<SortKey>(terms.Length);
        foreach (var term in terms)
        {
            var keyExpr = term.OutputExpr;
            if (keyExpr is null)
            {
                var hiddenIdx = outputSchema.Count + term.HiddenPos;
                keyExpr = new ResolvedColumn(hiddenIdx, baseSchema[hiddenIdx].Type);
            }

            sortKeys.Add(new SortKey(keyExpr, term.Descending, term.NullsFirst));
        }

        // Bare ORDER BY (no LIMIT/OFFSET): the result set is identical to the
        // inner query — return it directly (the hidden columns, if any, were
        // built only to validate the ordering expressions and are discarded).
        if (query.Limit is null && query.Offset is null)
        {
            return inner;
        }

        var topK = new TopKPlan(basePlan, sortKeys, query.Limit, query.Offset);
        if (hiddenAsts.Count == 0)
        {
            return topK;
        }

        // Strip the hidden ORDER BY columns back to the user's select list.
        var projections = new List<ProjectionItem>(outputSchema.Count);
        for (var j = 0; j < outputSchema.Count; j++)
        {
            var col = outputSchema[j];
            projections.Add(new ProjectionItem(new ResolvedColumn(j, col.Type), col.Name, col.Qualifier));
        }

        return new ProjectPlan(topK, projections, outputSchema);
    }

    /// <summary>A FROM relation that has already been resolved to a plan. Used
    /// internally by <see cref="TryResolvePartitionedTopK"/> to re-enter
    /// <see cref="ResolveSelect"/> for the enclosing query's remaining clauses
    /// (projection, residual WHERE, GROUP BY, …) without re-resolving the
    /// rewritten FROM.</summary>
    private sealed record PreResolvedRelation(LogicalPlan Plan) : FromClause;

    /// <summary>
    /// Recognise the incremental partitioned TOP-K pattern —
    /// <c>SELECT … FROM (SELECT …, {ROW_NUMBER|RANK|DENSE_RANK}() OVER
    /// (PARTITION BY … ORDER BY …) AS rn FROM …) WHERE rn &lt;= k</c> — and lower
    /// it to a <see cref="PartitionedTopKPlan"/>. Returns <c>null</c> when
    /// <paramref name="stmt"/> is not a window query at all (ordinary resolution
    /// proceeds); throws a <see cref="ResolveException"/> when a window function
    /// is present but used outside the supported pattern.
    /// </summary>
    /// <remarks>
    /// The derived table exposes the rank only where the enclosing query reads it
    /// beside the filter, by name or through a star (#106): a <see cref="PartitionedRankPlan"/>
    /// over the TOP-K's rows, or the constant 1 for <c>k = 1</c>. Otherwise it is never
    /// materialised. The <c>&lt;= k</c> filter is consumed, and the rest of the enclosing query is resolved normally over the
    /// TOP-K result via a <see cref="PreResolvedRelation"/>. Standard SQL forbids
    /// referencing a window alias in the same query's WHERE, so the derived-table
    /// spelling is the portable one; <c>QUALIFY</c> is deferred (see
    /// <c>docs/skipped.md</c>).
    /// </remarks>
    private LogicalPlan? TryResolvePartitionedTopK(
        SelectStatement stmt,
        IReadOnlyDictionary<string, CteRef> scope,
        OuterScope? outer)
    {
        // With a column list, t(a, b), the query's own aliases are not the names out here.
        if (stmt.From is not DerivedTableReference { Query: SelectStatement innerSel, ColumnNames: null } dt)
        {
            return null;
        }

        var windowItems = innerSel.Items
            .OfType<ExpressionSelectItem>()
            .Where(it => it.Expression is WindowFunctionExpression)
            .ToList();
        if (windowItems.Count == 0)
        {
            return null; // ordinary derived table.
        }

        if (windowItems.Count > 1)
        {
            throw new ResolveException("at most one window function per query is supported in v1");
        }

        var windowItem = windowItems[0];
        var win = (WindowFunctionExpression)windowItem.Expression;
        var rankAlias = windowItem.Alias ?? throw new ResolveException(
            "a window function must be aliased so the TOP-K filter can reference it " +
            "(e.g. ROW_NUMBER() OVER (...) AS rn)");

        var func = win.FunctionName switch
        {
            "row_number" => RankFunction.RowNumber,
            "rank" => RankFunction.Rank,
            "dense_rank" => RankFunction.DenseRank,
            _ => throw new ResolveException(
                $"unsupported window function '{win.FunctionName}'; only ROW_NUMBER, RANK, " +
                "and DENSE_RANK are supported (window aggregates, LAG/LEAD, etc. are deferred)"),
        };

        if (win.Over.OrderBy.Count == 0)
        {
            throw new ResolveException(
                $"{win.FunctionName.ToUpperInvariant()}() OVER (...) requires an ORDER BY");
        }

        // Build the inner SELECT without the window item; everything below treats
        // it as the derived table's real (rank-free) shape.
        var innerItems = innerSel.Items.Where(it => !ReferenceEquals(it, windowItem)).ToList();
        if (innerItems.Count == 0)
        {
            throw new ResolveException(
                "the windowed derived table must select at least one column besides the ranking function");
        }

        var innerNoWindow = innerSel with { Items = innerItems };
        if (innerSel.Distinct)
        {
            throw new ResolveException("a window function over SELECT DISTINCT is not supported in v1");
        }

        if (innerSel.GroupBy.Count > 0 || HasAggregate(innerNoWindow.Items)
            || (innerSel.Having is not null && HasAggregate(innerSel.Having)))
        {
            throw new ResolveException(
                "a window function over a grouped/aggregated query is not supported in v1");
        }

        // The enclosing query must filter the rank alias with `< k` / `<= k`
        // (or the reversed `k >= rn` / `k > rn`).
        if (stmt.Where is null)
        {
            throw new ResolveException(
                "a ranking window function requires a `" + rankAlias + " <= k` filter in the " +
                "enclosing query (the incremental TOP-K pattern)");
        }

        long? limit = null;
        var residual = new List<Expression>();
        foreach (var c in SplitAndConjuncts(stmt.Where))
        {
            if (limit is null && TryMatchRankFilter(c, rankAlias, dt.Alias, out var k))
            {
                limit = k;
            }
            else
            {
                residual.Add(c);
            }
        }

        if (limit is null)
        {
            throw new ResolveException(
                "a ranking window function requires a `" + rankAlias + " <= k` (or `< k`) filter in " +
                "the enclosing query; other comparisons on the rank are not the TOP-K pattern");
        }

        // Whether the enclosing query reads the rank beside the filter, by name or through a star (#106).
        var readsRank =
            residual.Any(c => ExprReferencesRank(c, rankAlias, dt.Alias))
            || stmt.Items.Any(it => it switch
            {
                StarSelectItem star => star.TableQualifier is null || star.TableQualifier == dt.Alias,
                ExpressionSelectItem esi => ExprReferencesRank(esi.Expression, rankAlias, dt.Alias),
                _ => false,
            })
            || stmt.GroupBy.Any(g => ExprReferencesRank(g, rankAlias, dt.Alias))
            || (stmt.Having is not null && ExprReferencesRank(stmt.Having, rankAlias, dt.Alias));

        // Resolve the rank-free inner query (the derived table's visible schema),
        // then re-resolve it with the PARTITION BY / ORDER BY expressions appended
        // as hidden trailing columns so they resolve against the inner FROM scope.
        var visiblePlan = ResolveQuery(innerNoWindow, scope, outer);
        var visibleSchema = visiblePlan.Schema;
        if (readsRank && visibleSchema.Columns.Any(c => c.Name == rankAlias))
        {
            throw new ResolveException($"column '{rankAlias}' is ambiguous");
        }

        var hiddenAsts = new List<Expression>(win.Over.PartitionBy.Count + win.Over.OrderBy.Count);
        hiddenAsts.AddRange(win.Over.PartitionBy);
        foreach (var s in win.Over.OrderBy)
        {
            hiddenAsts.Add(s.Expression);
        }

        var basePlan = ResolveWithHiddenOrderColumns(
            innerNoWindow, hiddenAsts, scope, outer, visibleSchema);
        basePlan = ReuseVisibleColumnsForHidden(basePlan, visibleSchema.Count, hiddenAsts.Count, out var hiddenAt);
        var baseSchema = basePlan.Schema;

        var partitionKeys = new List<ResolvedExpression>(win.Over.PartitionBy.Count);
        for (var j = 0; j < win.Over.PartitionBy.Count; j++)
        {
            var idx = hiddenAt[j];
            partitionKeys.Add(new ResolvedColumn(idx, baseSchema[idx].Type));
        }

        var sortKeys = new List<SortKey>(win.Over.OrderBy.Count);
        for (var j = 0; j < win.Over.OrderBy.Count; j++)
        {
            var item = win.Over.OrderBy[j];
            var idx = hiddenAt[win.Over.PartitionBy.Count + j];
            var descending = item.Direction == SortDirection.Descending;
            var nullsFirst = item.Nulls switch
            {
                NullOrdering.NullsFirst => true,
                NullOrdering.NullsLast => false,
                _ => NullCollationMode.DefaultNullsFirst(descending),
            };
            sortKeys.Add(new SortKey(new ResolvedColumn(idx, baseSchema[idx].Type), descending, nullsFirst));
        }

        LogicalPlan topk = new PartitionedTopKPlan(basePlan, partitionKeys, sortKeys, func, limit.Value);

        // The rank, where the enclosing query reads it: 1 under a limit of 1, otherwise a rank over the
        // kept rows, which rank as they did among all rows (docs/design-bounded-memory.md §5.51.1).
        ResolvedExpression? rank = null;
        var rankAt = -1;
        if (readsRank)
        {
            var rankType = new SqlBigintType(false);
            if (limit.Value == 1)
            {
                rank = new ResolvedLiteral(LiteralKind.Integer, 1L, rankType);
            }
            else
            {
                rank = new ResolvedColumn(baseSchema.Count, rankType);
                topk = new PartitionedRankPlan(
                    topk, partitionKeys, sortKeys, func,
                    new Schema([.. baseSchema.Columns, new SchemaColumn(rankAlias, rankType)]));
            }

            // Its place in the inner select list, past the columns of the items (stars included) before it.
            var before = innerSel.Items.TakeWhile(it => !ReferenceEquals(it, windowItem)).ToList();
            rankAt = before.Any(it => it is StarSelectItem)
                ? ResolveQuery(innerSel with { Items = before }, scope, outer).Schema.Count
                : before.Count;
        }

        // Strip the hidden columns back to the derived table's visible schema,
        // re-qualified with the derived alias (mirrors ResolveDerivedTable).
        var stripCols = new List<SchemaColumn>(visibleSchema.Count);
        var stripProj = new List<ProjectionItem>(visibleSchema.Count);
        for (var i = 0; i < visibleSchema.Count; i++)
        {
            var col = visibleSchema[i];
            stripCols.Add(new SchemaColumn(col.Name, col.Type, dt.Alias));
            stripProj.Add(new ProjectionItem(new ResolvedColumn(i, col.Type), col.Name, dt.Alias));
        }

        if (rank is not null)
        {
            stripCols.Insert(rankAt, new SchemaColumn(rankAlias, rank.Type, dt.Alias));
            stripProj.Insert(rankAt, new ProjectionItem(rank, rankAlias, dt.Alias));
        }

        var topkRelation = new ProjectPlan(topk, stripProj, new Schema(stripCols));

        // Re-enter ResolveSelect for the enclosing query's remaining clauses over
        // the TOP-K result. CTEs were already folded into `scope`, so clear them
        // and pass `scope` as the outer scope to avoid re-resolving them.
        var rewritten = stmt with
        {
            From = new PreResolvedRelation(topkRelation),
            Where = residual.Count == 0 ? null : JoinAnd(residual),
            Ctes = System.Array.Empty<CteDefinition>(),
        };

        return ResolveSelect(rewritten, scope, outer);
    }

    /// <summary>
    /// Drop hidden PARTITION BY / ORDER BY columns that merely copy a column already
    /// in the row (docs/design-state-representation.md §4A.1). <paramref name="plan"/>
    /// is the inner select re-resolved with <paramref name="hiddenCount"/> hidden
    /// trailing columns after <paramref name="visibleCount"/> visible ones. When it is
    /// a projection and a hidden item is a bare column reference identical to a visible
    /// item (or to an earlier kept hidden item), that hidden item is removed and its
    /// key refers to the existing column instead. Computed expressions are kept as
    /// they are. <paramref name="hiddenAt"/>[j] is where hidden key <c>j</c> now lives.
    /// The visible prefix is untouched, so the strip projection above the TOP-K and
    /// every visible result are unchanged; only the TOP-K row narrows.
    /// </summary>
    private static LogicalPlan ReuseVisibleColumnsForHidden(
        LogicalPlan plan, int visibleCount, int hiddenCount, out int[] hiddenAt)
    {
        hiddenAt = new int[hiddenCount];
        for (var j = 0; j < hiddenCount; j++)
        {
            hiddenAt[j] = visibleCount + j;
        }

        if (plan is not ProjectPlan project || project.Projections.Count != visibleCount + hiddenCount)
        {
            return plan;
        }

        var items = new List<ProjectionItem>(project.Projections.Count);
        var columns = new List<SchemaColumn>(project.Projections.Count);
        for (var i = 0; i < visibleCount; i++)
        {
            items.Add(project.Projections[i]);
            columns.Add(project.Schema[i]);
        }

        for (var j = 0; j < hiddenCount; j++)
        {
            var hidden = project.Projections[visibleCount + j];
            var reuse = -1;
            if (hidden.Expression is ResolvedColumn)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    if (items[i].Expression.Equals(hidden.Expression))
                    {
                        reuse = i;
                        break;
                    }
                }
            }

            if (reuse >= 0)
            {
                hiddenAt[j] = reuse;
                continue;
            }

            hiddenAt[j] = items.Count;
            items.Add(hidden);
            columns.Add(project.Schema[visibleCount + j]);
        }

        return items.Count == project.Projections.Count
            ? plan
            : new ProjectPlan(project.Input, items, new Schema(columns));
    }

    /// <summary>
    /// Match a rank-filter conjunct <c>rank &lt;= k</c> / <c>rank &lt; k</c> / <c>rank = 1</c>
    /// (or the reversed <c>k &gt;= rank</c> / <c>k &gt; rank</c> / <c>1 = rank</c>) where
    /// <c>rank</c> is a column reference to <paramref name="rankAlias"/> (optionally
    /// qualified by the derived alias) and <c>k</c> is an integer literal. Yields the
    /// TOP-K <paramref name="limit"/> (<c>&lt; k</c> ⇒ <c>k − 1</c>).
    ///
    /// Equality matches only at <c>k = 1</c>. Ranks start at 1, so <c>rank = 1</c> is
    /// exactly <c>rank &lt;= 1</c> (true for RANK/DENSE_RANK under ties as well). For
    /// <c>k &gt; 1</c> the two diverge — <c>rank = 3</c> selects the third rank alone,
    /// which TOP-K cannot express — so those fall through unmatched and are reported
    /// as an unsupported rank use.
    /// </summary>
    private static bool TryMatchRankFilter(Expression c, string rankAlias, string dtAlias, out long limit)
    {
        limit = 0;
        if (c is not BinaryExpression be)
        {
            return false;
        }

        var leftIsRank = IsRankRef(be.Left, rankAlias, dtAlias);
        var rightIsRank = IsRankRef(be.Right, rankAlias, dtAlias);
        if (leftIsRank == rightIsRank)
        {
            return false; // need exactly one side to be the rank column.
        }

        // Normalise to `rank <op> kExpr`.
        var op = leftIsRank ? be.Operator : FlipComparison(be.Operator);
        var kExpr = leftIsRank ? be.Right : be.Left;
        if (kExpr is not LiteralExpression { Kind: LiteralKind.Integer, Value: long k })
        {
            return false;
        }

        switch (op)
        {
            case BinaryOperator.LessEqual:
                limit = k;
                return true;
            case BinaryOperator.Less:
                limit = k - 1;
                return true;
            case BinaryOperator.Equal when k == 1:
                limit = 1;
                return true;
            default:
                return false;
        }
    }

    private static bool IsRankRef(Expression e, string rankAlias, string dtAlias) =>
        e is ColumnReference cr && cr.Name == rankAlias
        && (cr.Qualifier is null || cr.Qualifier == dtAlias);

    private static BinaryOperator FlipComparison(BinaryOperator op) => op switch
    {
        BinaryOperator.Less => BinaryOperator.Greater,
        BinaryOperator.LessEqual => BinaryOperator.GreaterEqual,
        BinaryOperator.Greater => BinaryOperator.Less,
        BinaryOperator.GreaterEqual => BinaryOperator.LessEqual,
        _ => op,
    };

    /// <summary>Whether <paramref name="e"/> reads the rank alias. Subqueries are not
    /// searched: a correlated reference to the rank from inside one resolves only where the
    /// query also reads the rank outside it, and is an unknown column otherwise.</summary>
    private static bool ExprReferencesRank(Expression e, string rankAlias, string dtAlias) => e switch
    {
        ColumnReference => IsRankRef(e, rankAlias, dtAlias),
        BinaryExpression be => ExprReferencesRank(be.Left, rankAlias, dtAlias) || ExprReferencesRank(be.Right, rankAlias, dtAlias),
        UnaryExpression u => ExprReferencesRank(u.Operand, rankAlias, dtAlias),
        IsNullExpression isn => ExprReferencesRank(isn.Operand, rankAlias, dtAlias),
        CastExpression cast => ExprReferencesRank(cast.Operand, rankAlias, dtAlias),
        FunctionCallExpression fn => fn.Arguments.Any(a => ExprReferencesRank(a, rankAlias, dtAlias)),
        LambdaExpression l => ExprReferencesRank(l.Body, rankAlias, dtAlias),
        InListExpression il => ExprReferencesRank(il.Probe, rankAlias, dtAlias) || il.Values.Any(v => ExprReferencesRank(v, rankAlias, dtAlias)),
        InSubqueryExpression isq => ExprReferencesRank(isq.Probe, rankAlias, dtAlias),
        WindowFunctionExpression w => w.Arguments.Any(a => ExprReferencesRank(a, rankAlias, dtAlias))
            || w.Over.PartitionBy.Any(p => ExprReferencesRank(p, rankAlias, dtAlias))
            || w.Over.OrderBy.Any(o => ExprReferencesRank(o.Expression, rankAlias, dtAlias)),
        CaseExpression ce => ce.Whens.Any(w => ExprReferencesRank(w.Condition, rankAlias, dtAlias) || ExprReferencesRank(w.Result, rankAlias, dtAlias))
            || (ce.ElseResult is not null && ExprReferencesRank(ce.ElseResult, rankAlias, dtAlias)),
        _ => false,
    };

    private static ResolvedExpression? TryResolveAgainstOutput(
        Parser.Ast.Expression expr, Schema outputSchema)
    {
        try
        {
            return ResolveScalarExpression(expr, outputSchema);
        }
        catch (ResolveException)
        {
            // Not resolvable against the output — caller pushes it as a hidden
            // column resolved against the inner query's FROM scope instead.
            return null;
        }
    }

    /// <summary>
    /// Re-resolve the inner <c>SELECT</c> with the <paramref name="hiddenAsts"/>
    /// ordering expressions appended as trailing <c>__orderby_k</c> columns, so
    /// they resolve against the FROM scope. Only a single (non-<c>DISTINCT</c>)
    /// <c>SELECT</c> can carry hidden columns: <c>DISTINCT</c> forbids ordering by
    /// a non-selected column (the value is ambiguous after dedup), and a set
    /// operation's <c>ORDER BY</c> may reference only output columns. Aggregate /
    /// non-grouped-column rules are enforced naturally by the re-resolution.
    /// </summary>
    private LogicalPlan ResolveWithHiddenOrderColumns(
        SqlQuery input,
        List<Parser.Ast.Expression> hiddenAsts,
        IReadOnlyDictionary<string, CteRef> scope,
        OuterScope? outer,
        Schema outputSchema)
    {
        if (input is not SelectStatement select)
        {
            throw new ResolveException(
                "ORDER BY of a set operation may reference only its output columns " +
                "(a selected column, alias, or ordinal)");
        }

        if (select.Distinct)
        {
            throw new ResolveException(
                "for SELECT DISTINCT, ORDER BY items must appear in the select list");
        }

        var items = new List<SelectItem>(select.Items.Count + hiddenAsts.Count);
        items.AddRange(select.Items);
        for (var k = 0; k < hiddenAsts.Count; k++)
        {
            items.Add(new ExpressionSelectItem(hiddenAsts[k], $"__orderby_{k}"));
        }

        var augmented = ResolveQuery(select with { Items = items }, scope, outer);

        // The hidden columns must land immediately after the original output so
        // the strip projection and hidden-index math hold.
        if (augmented.Schema.Count != outputSchema.Count + hiddenAsts.Count)
        {
            throw new ResolveException(
                "ORDER BY over non-selected columns is not supported for this query shape");
        }

        return augmented;
    }

    /// <summary>
    /// Recognise window aggregates — <c>SUM/COUNT/AVG/MIN/MAX(x) OVER
    /// (PARTITION BY p [ORDER BY o [RANGE …]])</c> appearing as top-level select
    /// items — and lower them to a <see cref="WindowAggregatePlan"/> followed by a
    /// projection that maps the user's select list. Returns <c>null</c> when the
    /// query has no window function at all (ordinary resolution proceeds); throws
    /// a <see cref="ResolveException"/> when a window function is present but used
    /// outside the supported shape.
    /// </summary>
    /// <remarks>
    /// The pre-window relation (<c>FROM</c> + <c>WHERE</c>) is resolved as a star
    /// query, so partition / order / argument expressions resolve against the full
    /// source schema and the operator can widen each row. Standard SQL evaluates
    /// window functions after <c>WHERE</c> and before <c>ORDER BY</c> / <c>LIMIT</c>
    /// (the latter ride the enclosing <c>OrderLimitQuery</c>, so they wrap this
    /// result naturally).
    /// </remarks>
    private LogicalPlan? TryResolveWindowAggregate(
        SelectStatement stmt,
        IReadOnlyDictionary<string, CteRef> scope,
        OuterScope? outer)
    {
        // A window function may appear as a top-level select item OR nested in an
        // enclosing expression (e.g. `CASE WHEN x = MAX(x) OVER (…) THEN …`, the
        // TPC-DI SCD2 `is_current` marker, or `COALESCE(LAG(x) OVER (…) − …, …)`).
        // Collect every window node from every select item; each is lifted to a
        // hidden computed column and the enclosing expression is rewritten to
        // reference it (via `preBound`, which substitutes by node identity at any
        // depth). Window functions in WHERE / GROUP BY / HAVING remain illegal.
        if ((stmt.Where is not null && MentionsWindowFunction(stmt.Where))
            || stmt.GroupBy.Any(MentionsWindowFunction)
            || (stmt.Having is not null && MentionsWindowFunction(stmt.Having)))
        {
            throw new ResolveException("window functions are not allowed in WHERE / GROUP BY / HAVING");
        }

        var windowNodes = new List<WindowFunctionExpression>();
        foreach (var it in stmt.Items)
        {
            if (it is ExpressionSelectItem esi)
            {
                CollectWindowFunctions(esi.Expression, windowNodes);
            }
        }

        if (windowNodes.Count == 0)
        {
            return null; // ordinary query — no window function anywhere.
        }

        // Each window node must be a supported family — a window aggregate
        // (SUM/COUNT/AVG/MIN/MAX) or an offset function (LAG/LEAD/FIRST_VALUE/
        // LAST_VALUE). Ranking functions ride the TOP-K pattern (including when
        // nested, e.g. `CASE WHEN ROW_NUMBER() OVER (…) = 1 THEN …`). The nodes are
        // grouped below by family and OVER spec; each distinct group becomes its
        // own operator, so a single query may carry several OVER specs and freely
        // mix aggregates with LAG / LEAD.
        //
        // Each node is wrapped in a synthetic `ExpressionSelectItem` (alias null —
        // the intermediate column name is irrelevant, references go through
        // `preBound`) so the grouping / `BuildWindowGroup` machinery is shared with
        // the top-level case. The wrapped `Expression` is the SAME node reference,
        // which `preBound` requires.
        var windowItems = new List<ExpressionSelectItem>(windowNodes.Count);
        foreach (var w in windowNodes)
        {
            if (!IsAggregateName(w.FunctionName, w.IsStar)
                && !IsOffsetFunctionName(w.FunctionName)
                && !IsRankFunctionName(w.FunctionName))
            {
                throw new ResolveException(
                    $"window function '{w.FunctionName}' is not supported as an output column; only the " +
                    "window aggregates SUM / COUNT / AVG / MIN / MAX, the offset functions LAG / LEAD / " +
                    "FIRST_VALUE / LAST_VALUE, and the ranking functions ROW_NUMBER / RANK / DENSE_RANK are");
            }

            windowItems.Add(new ExpressionSelectItem(w, Alias: null));
        }

        if (stmt.GroupBy.Count > 0 || stmt.Having is not null
            || stmt.Items.Any(it => it is ExpressionSelectItem esi
                && esi.Expression is not WindowFunctionExpression && HasAggregate(esi.Expression)))
        {
            throw new ResolveException(
                "a window function over a grouped / aggregated query is not supported in v1");
        }

        // `SELECT *` alongside a window function expands to the BASE columns only
        // (the pre-window relation), never the hidden window-result columns —
        // handled by capping the star at baseSchema.Count in ResolveProjections
        // below (dim_customer: `SELECT *, COUNT(col) OVER w, …`).

        // Resolve the pre-window relation (FROM + WHERE) as a star query so the
        // partition / order / argument expressions resolve against the full
        // source schema and the operator can compute them per row.
        var baseQuery = new SelectStatement(
            Items: new SelectItem[] { new StarSelectItem(null) { WithOwnKeys = true } },
            From: stmt.From,
            Where: stmt.Where,
            GroupBy: System.Array.Empty<Expression>(),
            Having: null,
            Ctes: System.Array.Empty<CteDefinition>(),
            Distinct: false);
        var basePlan = ResolveQuery(baseQuery, scope, outer);
        var baseSchema = basePlan.Schema;

        // Group window items by (family, OVER spec), preserving first-occurrence
        // order. Items in one group share a single operator (multiple result
        // columns); each distinct group is chained on top of the previous,
        // widening every row it receives.
        var groups = new List<List<ExpressionSelectItem>>();
        foreach (var wi in windowItems)
        {
            var w = (WindowFunctionExpression)wi.Expression;
            var fam = WindowFamily(w);
            var group = groups.FirstOrDefault(g =>
            {
                var head = (WindowFunctionExpression)g[0].Expression;
                if (WindowFamily(head) != fam || !SameWindowSpec(head.Over, w.Over))
                {
                    return false;
                }

                // A rank operator emits exactly one function's rank column, so
                // RANK vs DENSE_RANK vs ROW_NUMBER over the same OVER spec each get
                // their own group (aggregate / offset groups share by spec alone).
                return fam != WindowFamilyRank || head.FunctionName == w.FunctionName;
            });

            if (group is null)
            {
                group = new List<ExpressionSelectItem>();
                groups.Add(group);
            }

            group.Add(wi);
        }

        // Chain one window operator per group. `preBound` maps each window
        // expression to the (absolute) result column it lands in; `synth` keeps
        // synthetic column names unique across the chain.
        var preBound = new Dictionary<Expression, ResolvedExpression>(ReferenceEqualityComparer.Instance);
        var synth = 0;
        LogicalPlan windowPlan = basePlan;

        // A window function in a lambda's body belongs to the query (docs/design-lambdas.md): it is computed for each
        // row, where no lambda's parameter has a value.
        using (LambdaScope.Barrier(LambdaScope.WindowBarrier))
        {
            foreach (var group in groups)
            {
                windowPlan = BuildWindowGroup(group, windowPlan, baseSchema, outer, preBound, ref synth);
            }
        }

        // Map the user's select list over the widened rows: non-window items
        // resolve against the base columns (the schema prefix); window items
        // resolve to their result column via `preBound`.
        var projections = ResolveProjections(
            stmt.Items, windowPlan.Schema, outer, subqueryMap: null, preBound, starColumnLimit: baseSchema.Count);
        LogicalPlan projected = new ProjectPlan(windowPlan, projections, BuildProjectSchema(projections));
        return stmt.Distinct ? new DistinctPlan(projected) : projected;
    }

    /// <summary>
    /// Lower one group of window items — all sharing a family (aggregate vs
    /// offset) and OVER specification — into a single <see cref="WindowAggregatePlan"/>
    /// or <see cref="WindowOffsetPlan"/> chained on <paramref name="inputPlan"/>.
    /// Partition / order / argument expressions resolve against
    /// <paramref name="baseSchema"/> (the pre-window columns, which remain an
    /// unchanging prefix of every widened row), so chained groups all see the same
    /// base column indices. Each item's result column is recorded in
    /// <paramref name="preBound"/> at its absolute index in the widened schema, and
    /// <paramref name="synth"/> advances so synthetic column names stay unique.
    /// </summary>
    private LogicalPlan BuildWindowGroup(
        List<ExpressionSelectItem> group,
        LogicalPlan inputPlan,
        Schema baseSchema,
        OuterScope? outer,
        Dictionary<Expression, ResolvedExpression> preBound,
        ref int synth)
    {
        var firstWin = (WindowFunctionExpression)group[0].Expression;
        var isOffset = IsOffsetFunctionName(firstWin.FunctionName);

        // PARTITION BY.
        var partitionKeys = new List<ResolvedExpression>(firstWin.Over.PartitionBy.Count);
        foreach (var p in firstWin.Over.PartitionBy)
        {
            partitionKeys.Add(ResolveWithoutOuterReads(p, baseSchema, outer, "in a window function"));
        }

        // ORDER BY. The offset family (LAG / LEAD / FIRST_VALUE / LAST_VALUE) takes
        // any number of keys — it only ever *compares* rows. Window aggregates are
        // held to one key by the aggregate branch below, because a bounded RANGE
        // frame does arithmetic (`value - preceding`) on a single scalar.
        var orderKeys = new List<SortKey>(firstWin.Over.OrderBy.Count);
        foreach (var item in firstWin.Over.OrderBy)
        {
            var resolved = ResolveWithoutOuterReads(item.Expression, baseSchema, outer, "in a window function");
            var descending = item.Direction == SortDirection.Descending;
            var nullsFirst = item.Nulls switch
            {
                NullOrdering.NullsFirst => true,
                NullOrdering.NullsLast => false,
                _ => NullCollationMode.DefaultNullsFirst(descending),
            };
            orderKeys.Add(new SortKey(resolved, descending, nullsFirst));
        }

        var inputSchema = inputPlan.Schema;
        var resultCols = new List<SchemaColumn>(group.Count);

        if (IsRankFunctionName(firstWin.FunctionName))
        {
            // Ranking (ROW_NUMBER / RANK / DENSE_RANK) is positional — like the
            // offset family it only compares rows, so it accepts any number of
            // ORDER BY keys, but an ORDER BY is mandatory and it takes no frame.
            if (orderKeys.Count == 0)
            {
                throw new ResolveException(
                    $"{firstWin.FunctionName.ToUpperInvariant()}() OVER (...) requires an ORDER BY");
            }

            if (firstWin.Over.Frame is not null)
            {
                throw new ResolveException(
                    "ROW_NUMBER / RANK / DENSE_RANK does not take a frame clause");
            }

            var func = firstWin.FunctionName switch
            {
                "row_number" => RankFunction.RowNumber,
                "rank" => RankFunction.Rank,
                "dense_rank" => RankFunction.DenseRank,
                _ => throw new ResolveException($"unsupported ranking function '{firstWin.FunctionName}'"),
            };

            // The whole group (same function + OVER spec) shares a single BIGINT
            // rank column appended after the input columns; every item maps to it.
            var rankType = new SqlBigintType(false);
            var (rankName, _) = DeriveProjectionName(firstWin, group[0].Alias);
            var rankCol = new SchemaColumn(
                group[0].Alias ?? (rankName == "$col" ? $"$wrank{synth}" : rankName), rankType);
            var rankColumn = new ResolvedColumn(inputSchema.Count, rankType);
            foreach (var wi in group)
            {
                preBound[wi.Expression] = rankColumn;
            }

            synth++;
            var rankSchema = new Schema([.. inputSchema.Columns, rankCol]);
            return new PartitionedRankPlan(inputPlan, partitionKeys, orderKeys, func, rankSchema);
        }

        if (isOffset)
        {
            if (orderKeys.Count == 0)
            {
                throw new ResolveException("LAG / LEAD / FIRST_VALUE / LAST_VALUE requires an ORDER BY");
            }

            var functions = new List<OffsetFunctionCall>(group.Count);
            for (var k = 0; k < group.Count; k++)
            {
                var wi = group[k];
                var w = (WindowFunctionExpression)wi.Expression;
                if (w.IgnoreNulls && w.Over.Frame is null)
                    throw new ResolveException("IGNORE NULLS requires an explicit whole-partition frame");
                if (w.Over.Frame is { } frame &&
                    !(w.FunctionName is "first_value" or "last_value" &&
                      frame.Start.Kind == FrameBoundKind.UnboundedPreceding &&
                      frame.End.Kind == FrameBoundKind.UnboundedFollowing))
                    throw new ResolveException("Offset windows support only the whole-partition frame");
                var (fn, resultType) = ResolveOffsetFunction(w, baseSchema, outer);
                functions.Add(fn);

                var (name, _) = DeriveProjectionName(w, wi.Alias);
                resultCols.Add(new SchemaColumn(wi.Alias ?? (name == "$col" ? $"$woff{synth}" : name), resultType));
                preBound[wi.Expression] = new ResolvedColumn(inputSchema.Count + k, resultType);
                synth++;
            }

            var offsetSchema = new Schema([.. inputSchema.Columns, .. resultCols]);
            return new WindowOffsetPlan(inputPlan, partitionKeys, orderKeys, functions, offsetSchema);
        }
        else
        {
            WindowFrameBounds? frame = null;
            SortKey? orderKey = null;
            if (orderKeys.Count > 0)
            {
                if (orderKeys.Count > 1)
                {
                    throw new ResolveException(
                        "a window aggregate supports a single ORDER BY key in v1 (a bounded RANGE " +
                        "frame measures distance along one scalar key); LAG / LEAD / FIRST_VALUE / " +
                        "LAST_VALUE accept multiple keys");
                }

                orderKey = orderKeys[0];

                // A HUGEINT key (a SUM of integers under SqlDialect.DuckDb) orders by its value; the frame's RANGE
                // arithmetic runs in BIGINT, so a key value past BIGINT is a data error (MonotoneKey.WindowOrderValue).
                if (orderKey.Expression.Type is not (SqlIntegerType or SqlBigintType or SqlHugeintType
                    or SqlDateType or SqlTimeType or SqlTimestampType))
                {
                    throw new ResolveException(
                        "an ordered window aggregate requires an integer (INT/BIGINT/HUGEINT) or temporal " +
                        "(DATE/TIME/TIMESTAMP) ORDER BY key in v1");
                }

                frame = ResolveWindowFrame(firstWin.Over.Frame, orderKey.Expression.Type, baseSchema);
            }
            else if (firstWin.Over.Frame is not null)
            {
                throw new ResolveException("a window frame (RANGE) requires an ORDER BY");
            }

            var aggregates = new List<AggregateCall>(group.Count);
            for (var k = 0; k < group.Count; k++)
            {
                var wi = group[k];
                var w = (WindowFunctionExpression)wi.Expression;
                var asCall = new FunctionCallExpression(w.FunctionName, w.Arguments, w.IsStar);
                var kind = ToAggregateKind(asCall);
                if (kind is AggregateKind.ApproxPercentile or AggregateKind.ArgMin or AggregateKind.ArgMax or AggregateKind.StringAgg or AggregateKind.ListAgg)
                {
                    throw new ResolveException(
                        $"{w.FunctionName.ToUpperInvariant()} is not supported as a window function");
                }

                ResolvedExpression? arg = null;
                if (kind != AggregateKind.CountStar)
                {
                    if (w.Arguments.Count != 1)
                    {
                        throw new ResolveException(
                            $"{w.FunctionName.ToUpperInvariant()} OVER takes exactly one argument");
                    }

                    arg = MomentArgument(
                        kind, ResolveWithoutOuterReads(w.Arguments[0], baseSchema, outer, "in a window function"));
                }

                var resultType = ComputeAggregateResultType(kind, arg?.Type);
                aggregates.Add(new AggregateCall(kind, arg, resultType, Dialect: SqlDialectMode.Dialect));

                var (name, _) = DeriveProjectionName(w, wi.Alias);
                resultCols.Add(new SchemaColumn(wi.Alias ?? (name == "$col" ? $"$wagg{synth}" : name), resultType));
                preBound[wi.Expression] = new ResolvedColumn(inputSchema.Count + k, resultType);
                synth++;
            }

            var windowSchema = new Schema([.. inputSchema.Columns, .. resultCols]);
            return new WindowAggregatePlan(inputPlan, partitionKeys, orderKey, frame, aggregates, windowSchema);
        }
    }

    /// <summary>Resolve a parsed window <see cref="WindowFrame"/> into
    /// <see cref="WindowFrameBounds"/> (the lower bound in the ORDER BY key's
    /// native units; the upper bound is always <c>CURRENT ROW</c> in v1). A
    /// <c>null</c> frame defaults to <c>RANGE UNBOUNDED PRECEDING AND CURRENT
    /// ROW</c> (a running aggregate).</summary>
    private static WindowFrameBounds ResolveWindowFrame(WindowFrame? frame, SqlType orderType, Schema schema)
    {
        if (frame is null)
        {
            return new WindowFrameBounds(Preceding: null); // running (UNBOUNDED PRECEDING .. CURRENT ROW).
        }

        if (frame.Mode != WindowFrameMode.Range)
        {
            throw new ResolveException(
                $"{frame.Mode.ToString().ToUpperInvariant()} frames are not supported in v1; only RANGE is");
        }

        if (frame.End.Kind != FrameBoundKind.CurrentRow)
        {
            throw new ResolveException(
                "a window frame must end at CURRENT ROW in v1 (FOLLOWING / UNBOUNDED FOLLOWING bounds are deferred)");
        }

        return frame.Start.Kind switch
        {
            FrameBoundKind.UnboundedPreceding => new WindowFrameBounds(Preceding: null),
            FrameBoundKind.CurrentRow => new WindowFrameBounds(Preceding: 0),
            FrameBoundKind.Preceding => new WindowFrameBounds(
                ResolveRangeOffset(frame.Start.Offset!, orderType, schema)),
            _ => throw new ResolveException(
                "a window frame start must be UNBOUNDED PRECEDING, <n> PRECEDING, or CURRENT ROW in v1"),
        };
    }

    /// <summary>Evaluate a constant <c>PRECEDING</c> offset to a non-negative
    /// <c>long</c> in <paramref name="orderType"/>'s native units — an integer for
    /// <c>INT</c>/<c>BIGINT</c> keys, a day-time <c>INTERVAL</c> (µs, or whole days
    /// for a <c>DATE</c> key) for temporal keys.</summary>
    private static long ResolveRangeOffset(Expression offsetAst, SqlType orderType, Schema schema)
    {
        var resolved = ResolveScalarExpression(offsetAst, schema);
        if (resolved is not ResolvedLiteral lit)
        {
            throw new ResolveException("a RANGE frame offset must be a constant");
        }

        switch (orderType)
        {
            case SqlDateType:
                {
                    if (lit.Value is not Interval iv || iv.Months != 0)
                    {
                        throw new ResolveException(
                            "a RANGE frame over a DATE ORDER BY key requires a day-time INTERVAL offset " +
                            "(month/year intervals are not a constant size)");
                    }

                    if (iv.Micros % Interval.MicrosPerDay != 0)
                    {
                        throw new ResolveException(
                            "a RANGE frame offset over a DATE key must be a whole number of days");
                    }

                    return NonNegativeOffset(iv.Micros / Interval.MicrosPerDay);
                }

            case SqlTimestampType:
            case SqlTimeType:
                {
                    if (lit.Value is not Interval iv || iv.Months != 0)
                    {
                        throw new ResolveException(
                            "a RANGE frame over a TIMESTAMP/TIME ORDER BY key requires a day-time INTERVAL " +
                            "offset (DAY / HOUR / MINUTE / SECOND)");
                    }

                    return NonNegativeOffset(iv.Micros);
                }

            case SqlIntegerType:
            case SqlBigintType:
            case SqlHugeintType:
                return lit.Value switch
                {
                    long n => NonNegativeOffset(n),
                    int ni => NonNegativeOffset(ni),
                    _ => throw new ResolveException(
                        "a RANGE frame offset over an integer ORDER BY key must be an integer constant within BIGINT"),
                };

            default:
                throw new ResolveException(
                    "a bounded RANGE frame requires an integer (INT/BIGINT/HUGEINT) or temporal (DATE/TIME/TIMESTAMP) " +
                    "ORDER BY key");
        }
    }

    private static long NonNegativeOffset(long v) =>
        v >= 0 ? v : throw new ResolveException("a RANGE frame PRECEDING offset must be non-negative");

    private static bool IsOffsetFunctionName(string name) =>
        name is "lag" or "lead" or "first_value" or "last_value";

    private static bool IsRankFunctionName(string name) =>
        name is "row_number" or "rank" or "dense_rank";

    private const int WindowFamilyAggregate = 0;
    private const int WindowFamilyOffset = 1;
    private const int WindowFamilyRank = 2;

    /// <summary>Which window family (aggregate / offset / rank) a window node
    /// belongs to — the coarse grouping key that decides which operator it lowers
    /// to. Each family has its own <see cref="BuildWindowGroup"/> arm.</summary>
    private static int WindowFamily(WindowFunctionExpression w) =>
        IsOffsetFunctionName(w.FunctionName) ? WindowFamilyOffset
        : IsRankFunctionName(w.FunctionName) ? WindowFamilyRank
        : WindowFamilyAggregate;

    /// <summary>Fold a resolved constant — a literal or a unary negation of a
    /// numeric literal — to its value. Used for LAG/LEAD constant offsets and
    /// defaults (a bare <c>-1</c> resolves to <c>Negate(1)</c>, not a literal).</summary>
    private static bool TryFoldConstant(ResolvedExpression e, out object? value)
    {
        switch (e)
        {
            case ResolvedLiteral lit:
                value = lit.Value;
                return true;
            case ResolvedUnary { Operator: UnaryOperator.Negate, Operand: ResolvedLiteral lit }:
                value = lit.Value switch
                {
                    int i => -i,
                    long l => -l,
                    double d => -d,
                    _ => null,
                };
                return value is not null;
            default:
                value = null;
                return false;
        }
    }

    /// <summary>Resolve a <c>LAG</c> / <c>LEAD</c> call —
    /// <c>fn(value [, offset [, default]])</c> — against the pre-window schema.
    /// The offset is a non-negative integer constant (default 1); the default is a
    /// constant returned when the offset row falls outside the partition (default
    /// NULL). The result type is the value's type, made nullable.</summary>
    private static (OffsetFunctionCall Call, SqlType ResultType) ResolveOffsetFunction(
        WindowFunctionExpression w, Schema baseSchema, OuterScope? outer)
    {
        var fnUpper = w.FunctionName.ToUpperInvariant();
        var kind = w.FunctionName switch
        {
            "lag" => OffsetKind.Lag,
            "lead" => OffsetKind.Lead,
            "first_value" => w.IgnoreNulls ? OffsetKind.FirstNonNull : OffsetKind.FirstValue,
            "last_value" => w.IgnoreNulls ? OffsetKind.LastNonNull : OffsetKind.LastValue,
            _ => throw new ResolveException($"unsupported offset function '{w.FunctionName}'"),
        };

        long offset = 1;
        object? def = null;

        if (kind is OffsetKind.Lag or OffsetKind.Lead)
        {
            if (w.IsStar || w.Arguments.Count is < 1 or > 3)
            {
                throw new ResolveException(
                    $"{fnUpper} takes 1 to 3 arguments (value [, offset [, default]])");
            }

            if (w.Arguments.Count >= 2)
            {
                if (!TryFoldConstant(ResolveWithoutOuterReads(w.Arguments[1], baseSchema, outer, "in a window function"), out var ov)
                    || ov is not (int or long))
                {
                    throw new ResolveException($"the {fnUpper} offset must be a constant integer");
                }

                offset = ov is int oi ? oi : (long)ov;
                if (offset < 0)
                {
                    throw new ResolveException($"the {fnUpper} offset must be non-negative");
                }
            }

            if (w.Arguments.Count == 3)
            {
                var defaultExpr = ResolveWithoutOuterReads(w.Arguments[2], baseSchema, outer, "in a window function");
                if (!TryFoldConstant(defaultExpr, out def))
                {
                    throw new ResolveException($"the {fnUpper} default must be a constant");
                }

                // The default fills the value's column, so it takes the value's type (0.0 is a
                // DECIMAL literal, the value may be DOUBLE): cast as SQL would, once, here.
                var valueType = ResolveWithoutOuterReads(w.Arguments[0], baseSchema, outer, "in a window function").Type;
                if (def is not null && defaultExpr.Type is not SqlNullType
                    && defaultExpr.Type.WithNullable(true) != valueType.WithNullable(true))
                {
                    def = ExpressionCompiler.CompileScalar(new ResolvedCast(defaultExpr, valueType.WithNullable(true)))([]);
                }
            }
        }
        else
        {
            // FIRST_VALUE / LAST_VALUE — exactly one argument; the partition's
            // first / last row always exists, so there is no offset or default.
            if (w.IsStar || w.Arguments.Count != 1)
            {
                throw new ResolveException($"{fnUpper} takes exactly one argument");
            }
        }

        var value = ResolveWithoutOuterReads(w.Arguments[0], baseSchema, outer, "in a window function");
        var resultType = value.Type.WithNullable(true);
        return (new OffsetFunctionCall(value, offset, kind, def, resultType), resultType);
    }

    /// <summary>Whether <paramref name="select"/> gives one row for each row it reads, from that row alone: none of its
    /// items has an aggregate, a window function or an UNNEST, those in a subquery aside.</summary>
    internal static bool IsRowByRow(SelectStatement select) => !select.Items.OfType<ExpressionSelectItem>()
        .Any(i => HasAggregate(i.Expression) || MentionsWindowFunction(i.Expression) || FindUnnests(i.Expression).Count > 0);

    private static bool MentionsWindowFunction(Expression e) => e switch
    {
        WindowFunctionExpression => true,
        BinaryExpression b => MentionsWindowFunction(b.Left) || MentionsWindowFunction(b.Right),
        UnaryExpression u => MentionsWindowFunction(u.Operand),
        IsNullExpression isn => MentionsWindowFunction(isn.Operand),
        CastExpression c => MentionsWindowFunction(c.Operand),
        FunctionCallExpression f => f.Arguments.Any(MentionsWindowFunction),
        LambdaExpression l => MentionsWindowFunction(l.Body),
        InListExpression il => MentionsWindowFunction(il.Probe) || il.Values.Any(MentionsWindowFunction),
        CaseExpression ce =>
            ce.Whens.Any(w => MentionsWindowFunction(w.Condition) || MentionsWindowFunction(w.Result))
            || (ce.ElseResult is not null && MentionsWindowFunction(ce.ElseResult)),
        _ => false,
    };

    /// <summary>
    /// Collect every <see cref="WindowFunctionExpression"/> node in an expression
    /// tree, in left-to-right order, into <paramref name="into"/>. Mirrors
    /// <see cref="MentionsWindowFunction"/>'s node coverage. A window function is a
    /// leaf here — its own subtree is not descended (nested window functions are
    /// not legal SQL). Preserves node identity, which is what the <c>preBound</c>
    /// substitution keys on.
    /// </summary>
    private static void CollectWindowFunctions(Expression e, List<WindowFunctionExpression> into)
    {
        switch (e)
        {
            case WindowFunctionExpression w:
                into.Add(w);
                break;
            case BinaryExpression b:
                CollectWindowFunctions(b.Left, into);
                CollectWindowFunctions(b.Right, into);
                break;
            case UnaryExpression u:
                CollectWindowFunctions(u.Operand, into);
                break;
            case IsNullExpression isn:
                CollectWindowFunctions(isn.Operand, into);
                break;
            case CastExpression c:
                CollectWindowFunctions(c.Operand, into);
                break;
            case FunctionCallExpression f:
                foreach (var a in f.Arguments)
                {
                    CollectWindowFunctions(a, into);
                }

                break;
            case LambdaExpression l:
                CollectWindowFunctions(l.Body, into);
                break;
            case InListExpression il:
                CollectWindowFunctions(il.Probe, into);
                foreach (var v in il.Values)
                {
                    CollectWindowFunctions(v, into);
                }

                break;
            case CaseExpression ce:
                foreach (var w in ce.Whens)
                {
                    CollectWindowFunctions(w.Condition, into);
                    CollectWindowFunctions(w.Result, into);
                }

                if (ce.ElseResult is not null)
                {
                    CollectWindowFunctions(ce.ElseResult, into);
                }

                break;
            default:
                break;
        }
    }

    /// <summary>Structural equality of two <see cref="WindowSpec"/>s — used to
    /// require that all window aggregates in one query share a single OVER
    /// specification (v1 emits one operator per query).</summary>
    private static bool SameWindowSpec(WindowSpec a, WindowSpec b)
    {
        if (a.PartitionBy.Count != b.PartitionBy.Count || a.OrderBy.Count != b.OrderBy.Count)
        {
            return false;
        }

        for (var i = 0; i < a.PartitionBy.Count; i++)
        {
            if (!AstEqual(a.PartitionBy[i], b.PartitionBy[i]))
            {
                return false;
            }
        }

        for (var i = 0; i < a.OrderBy.Count; i++)
        {
            if (a.OrderBy[i].Direction != b.OrderBy[i].Direction
                || a.OrderBy[i].Nulls != b.OrderBy[i].Nulls
                || !AstEqual(a.OrderBy[i].Expression, b.OrderBy[i].Expression))
            {
                return false;
            }
        }

        return SameFrame(a.Frame, b.Frame);
    }

    private static bool SameFrame(WindowFrame? a, WindowFrame? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        return a.Mode == b.Mode
            && SameBound(a.Start, b.Start)
            && SameBound(a.End, b.End);
    }

    private static bool SameBound(FrameBound a, FrameBound b) =>
        a.Kind == b.Kind
        && ((a.Offset is null && b.Offset is null) || (a.Offset is not null && b.Offset is not null && AstEqual(a.Offset, b.Offset)));

    private static string KindName(SetOpKind k) => k switch
    {
        SetOpKind.UnionAll => "UNION ALL",
        SetOpKind.Union => "UNION",
        SetOpKind.Intersect => "INTERSECT",
        SetOpKind.Except => "EXCEPT",
        _ => k.ToString(),
    };

    /// <summary>
    /// Build <c>a INTERSECT b [INTERSECT c …]</c> via left-fold: each pair
    /// becomes an all-column equi-join of the two sides' Distinct
    /// projections, projecting back to a single copy of the shared schema.
    /// </summary>
    private static LogicalPlan BuildIntersect(List<LogicalPlan> aligned, Schema schema)
    {
        var result = new DistinctPlan(aligned[0]);
        for (var i = 1; i < aligned.Count; i++)
        {
            result = (DistinctPlan)WrapPairIntersect(result, new DistinctPlan(aligned[i]), schema);
        }

        return result;
    }

    // INTERSECT(leftDistinct, rightDistinct) =
    //   Project(Join(leftDistinct, rightDistinct, all-col-equi, allowNulls=true),
    //           first-half-cols)
    // The result is already distinct (each pair appears once), but wrap in
    // DistinctPlan anyway so the output is set-shape for chaining.
    private static LogicalPlan WrapPairIntersect(LogicalPlan left, LogicalPlan right, Schema schema)
    {
        var equiKeys = new List<JoinEquality>(schema.Count);
        for (var i = 0; i < schema.Count; i++)
        {
            equiKeys.Add(new JoinEquality(i, i, schema[i].Type));
        }

        var joinedSchema = schema.Concat(schema);
        var joined = new JoinPlan(
            left,
            right,
            DbspNet.Sql.Parser.Ast.JoinType.Inner,
            equiKeys,
            Residual: null,
            Schema: joinedSchema,
            AllowNullKeys: true);

        var projections = new List<ProjectionItem>(schema.Count);
        for (var i = 0; i < schema.Count; i++)
        {
            projections.Add(new ProjectionItem(
                new ResolvedColumn(i, schema[i].Type), schema[i].Name, Qualifier: null));
        }

        return new DistinctPlan(new ProjectPlan(joined, projections, schema));
    }

    /// <summary>
    /// Build <c>a EXCEPT b [EXCEPT c …]</c> via left-fold:
    /// <c>(a EXCEPT b) = Distinct(a) − Intersect(a, b)</c>. For chains,
    /// feed the previous result as the new "a" side.
    /// </summary>
    private static LogicalPlan BuildExcept(List<LogicalPlan> aligned, Schema schema)
    {
        var result = (LogicalPlan)new DistinctPlan(aligned[0]);
        for (var i = 1; i < aligned.Count; i++)
        {
            var rightDistinct = new DistinctPlan(aligned[i]);
            var intersection = WrapPairIntersect(result, rightDistinct, schema);
            result = new DifferencePlan(result, intersection);
        }

        return result;
    }

    private static LogicalPlan AlignBranchToUnion(LogicalPlan branch, Schema unified)
    {
        // Fast path: if the branch schema already matches by type, skip the
        // wrapping projection to avoid pointless MapRows at runtime.
        var identical = branch.Schema.Count == unified.Count;
        if (identical)
        {
            for (var i = 0; i < unified.Count; i++)
            {
                if (!SameTypeIgnoringNullable(branch.Schema[i].Type, unified[i].Type))
                {
                    identical = false;
                    break;
                }
            }
        }

        if (identical)
        {
            return branch;
        }

        var projections = new List<ProjectionItem>(unified.Count);
        for (var i = 0; i < unified.Count; i++)
        {
            ResolvedExpression expr = new ResolvedColumn(i, branch.Schema[i].Type);
            if (!SameTypeIgnoringNullable(expr.Type, unified[i].Type))
            {
                expr = new ResolvedCast(expr, unified[i].Type);
            }

            projections.Add(new ProjectionItem(expr, unified[i].Name));
        }

        return new ProjectPlan(branch, projections, unified);
    }

    // ---------- FROM ----------

    private LogicalPlan ResolveFrom(
        FromClause from,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope? outer = null) => from switch
    {
        // UNNEST alone: over one row of no column.
        _ when LateralUnnest(from) is { } alone => UnnestFrom(ValuesPlan.OneRow(), alone.List, alone.Alias, alone.Column, cteScope, outer),
        TableReference tr => ResolveTableReference(tr, cteScope),
        JoinClause jc => ResolveJoin(jc, cteScope, outer),
        DerivedTableReference dt => ResolveDerivedTable(dt, cteScope, outer),
        WindowTableFunction wtf => ResolveWindowTableFunction(wtf, cteScope, outer),
        PreResolvedRelation pr => pr.Plan,
        ValuesTableReference v => ResolveValues(v, outer),
        NoFromClause => ValuesPlan.OneRow(),
        _ => throw new ResolveException($"unsupported FROM clause: {from.GetType().Name}"),
    };

    /// <summary>
    /// <c>VALUES</c>: its rows, each column of the rows' common type (as the branches of a UNION), named
    /// <c>col0</c>, <c>col1</c>, … as DuckDB names them where the alias names no column. A row reads no column of
    /// its own query, only those of the queries it is nested in (<paramref name="outer"/>).
    /// </summary>
    private static ValuesPlan ResolveValues(ValuesTableReference values, OuterScope? outer)
    {
        var width = values.Rows[0].Count;
        if (values.Columns is { } named && named.Count > width)
        {
            throw new ResolveException($"VALUES has {width} column(s), but its alias names {named.Count}");
        }

        var rows = new List<ResolvedExpression[]>(values.Rows.Count);
        foreach (var row in values.Rows)
        {
            if (row.Count != width)
            {
                throw new ResolveException($"VALUES lists must all be the same length ({width} and {row.Count})");
            }

            var resolved = new ResolvedExpression[width];
            for (var c = 0; c < width; c++)
            {
                resolved[c] = ResolveScalarExpression(row[c], Schema.Empty, outer: outer);
            }

            rows.Add(resolved);
        }

        var columns = new List<SchemaColumn>(width);
        for (var c = 0; c < width; c++)
        {
            var type = rows[0][c].Type;
            for (var r = 1; r < rows.Count; r++)
            {
                type = TypeInference.CommonComparableType(type, rows[r][c].Type);
            }

            // DuckDB's common type of DECIMALs, which may cut the scale (DuckDbCommonType).
            var column = c;
            if (DuckDbCommonType(rows.Select((row, r) => (row[column], values.Rows[r][column])), type) is { } duckDb)
            {
                type = duckDb;
            }

            foreach (var row in rows)
            {
                if (!SameTypeIgnoringNullable(row[c].Type, type))
                {
                    row[c] = new ResolvedCast(row[c], type);
                }
            }

            var name = values.Columns is { } names && c < names.Count ? names[c] : $"col{c}";
            columns.Add(new SchemaColumn(name, type, values.Alias));
        }

        return new ValuesPlan(rows, new Schema(columns));
    }

    /// <summary>
    /// A FROM item that unnests a list over the items before it: <c>UNNEST(x) [AS] t[(c)]</c>, and DuckDB's
    /// <c>(SELECT unnest(x) [AS c]) [AS] t[(c)]</c> (a SELECT of one unnest and nothing else). Its list, the
    /// table alias and the element column's name; null for any other item.
    /// </summary>
    private static (Expression List, string? Alias, string Column)? LateralUnnest(FromClause from) => from switch
    {
        UnnestTableReference u => (u.List, u.Alias, u.Column ?? u.Alias ?? "unnest"),
        DerivedTableReference
        {
            Query: SelectStatement
            {
                From: NoFromClause, Where: null, Having: null, Distinct: false, GroupBy.Count: 0, Ctes.Count: 0,
                Items: [ExpressionSelectItem { Expression: FunctionCallExpression { FunctionName: "unnest", Arguments: [var list], IsStar: false } } item],
            },
            Alias: var alias,
            ColumnNames: var names,
        } => names is { Count: > 1 }
            ? throw new ResolveException($"'{alias}' names {names.Count} columns, its query has 1")
            : (list, alias, names is [var name] ? name : item is ExpressionSelectItem { Alias: { } column } ? column : "unnest"),
        _ => null,
    };

    /// <summary>
    /// A FROM item's <see cref="Unnest"/> over the items before it, <paramref name="input"/>: its list may read
    /// the columns a subquery sees outside itself (<paramref name="outer"/>) and hold scalar subqueries, evaluated
    /// for each row of <paramref name="input"/> (as hidden columns laid on it, and dropped after the unnest).
    /// </summary>
    private LogicalPlan UnnestFrom(
        LogicalPlan input,
        Expression list,
        string? alias,
        string column,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope? outer)
    {
        var subqueries = new List<SubqueryExpression>();
        CollectSubqueriesIntoExcludingBound(list, subqueries, new Dictionary<ExistsExpression, BooleanSubqueryBinding>(), new Dictionary<InSubqueryExpression, BooleanSubqueryBinding>());
        if (subqueries.Count == 0)
        {
            return Unnest(input, ResolveScalarExpression(list, input.Schema, outer: outer), alias, column);
        }

        var wrapped = WrapWithScalarSubqueries(input, cteScope, new OuterScope(input.Schema, outer), subqueries, out var subqueryMap);
        var unnested = Unnest(wrapped, ResolveScalarExpression(list, wrapped.Schema, subqueryMap, outer), alias, column);
        return ProjectColumns(unnested, [.. Enumerable.Range(0, input.Schema.Count), unnested.Schema.Count - 1]);
    }

    /// <summary>
    /// <paramref name="input"/> with a row per element of <paramref name="resolved"/> over it (an
    /// <see cref="UnnestPlan"/>), the element a column <paramref name="column"/> qualified by
    /// <paramref name="alias"/>.
    /// </summary>
    private static UnnestPlan Unnest(LogicalPlan input, ResolvedExpression resolved, string? alias, string column)
    {
        var element = resolved.Type switch
        {
            SqlListType l => l.Element.WithNullable(true),
            SqlNullType => SqlNullType.Instance,
            _ => throw new ResolveException($"UNNEST takes a list, not {resolved.Type.Display}"),
        };
        return new UnnestPlan(input, resolved, input.Schema.Concat(new Schema([new SchemaColumn(column, element, alias)])));
    }

    /// <summary>A join whose one side unnests a list (<see cref="LateralUnnest"/>): the other side, unnested,
    /// then the join's condition as a filter. The unnest reads the items before it; on the left it has none,
    /// so it is unnested over the right and its column moved to the front.</summary>
    private LogicalPlan ResolveUnnestJoin(JoinClause join, IReadOnlyDictionary<string, CteRef> cteScope, OuterScope? outer)
    {
        if (join.Type != JoinType.Inner || join.UsingColumns is not null)
        {
            throw new ResolveException("UNNEST joins only as CROSS JOIN, a comma, or JOIN … ON");
        }

        LogicalPlan plan;
        if (LateralUnnest(join.Right) is { } right)
        {
            plan = UnnestFrom(ResolveFrom(join.Left, cteScope, outer), right.List, right.Alias, right.Column, cteScope, outer);
        }
        else
        {
            var left = LateralUnnest(join.Left)!.Value;
            var other = ResolveFrom(join.Right, cteScope, outer);
            var list = ResolveScalarExpression(left.List, Schema.Empty, outer: outer); // nothing before it to read
            var unnested = Unnest(other, list, left.Alias, left.Column);
            var n = other.Schema.Count;
            var reordered = Enumerable.Range(0, n + 1).Select(i => i == 0 ? n : i - 1).ToList();
            var projections = reordered
                .Select(i => new ProjectionItem(new ResolvedColumn(i, unnested.Schema[i].Type), unnested.Schema[i].Name, unnested.Schema[i].Qualifier))
                .ToList();
            plan = new ProjectPlan(unnested, projections, new Schema([.. reordered.Select(i => unnested.Schema[i])]));
        }

        if (join.OnCondition is LiteralExpression { Kind: LiteralKind.Boolean, Value: true })
        {
            return plan;
        }

        var on = ResolveScalarExpression(join.OnCondition!, plan.Schema, outer: outer);
        EnsureBooleanCoercible(on, "JOIN ON");
        return new FilterPlan(plan, on);
    }

    /// <summary>
    /// Resolve a streaming windowing TVF (<c>TABLE(TUMBLE|HOP(…))</c>) to a window
    /// assignment over its source, exposing <c>window_start</c> / <c>window_end</c>
    /// columns. It is pure lowering onto existing plan nodes — no new operator:
    /// <list type="bullet">
    /// <item>TUMBLE: a single <see cref="ProjectPlan"/> appending
    /// <c>window_start = tumble_start(t, size)</c> and <c>window_end = window_start
    /// + size</c> (each row joins exactly one non-overlapping window).</item>
    /// <item>HOP: a <see cref="UnionAllPlan"/> of <c>size / slide</c> shifted
    /// projections — branch <c>k</c> assigns <c>window_start = tumble_start(t,
    /// slide) − k·slide</c> — so each row fans out to every overlapping window it
    /// belongs to.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// The window-start expression is monotone in the time column, but HOP's
    /// per-branch <c>− k·slide</c> shift is not currently followed by the
    /// monotonicity analyzer, so a HOP <c>GROUP BY window_start</c> is not GC'd
    /// (correct, but unbounded state under LATENESS). A sound HOP frontier transform
    /// (<c>v → v − size</c>, not the structural <c>bucket_floor − k·slide</c> which
    /// over-drops by up to a slide) is a deferred follow-on. TUMBLE's window start
    /// is plain <c>tumble_start</c>, which the analyzer GCs as usual.
    /// </remarks>
    private LogicalPlan ResolveWindowTableFunction(
        WindowTableFunction wtf,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope? outer)
    {
        var source = ResolveFrom(wtf.Source, cteScope, outer);

        var timeIdx = source.Schema.Resolve(null, wtf.TimeColumn);
        var timeType = source.Schema[timeIdx].Type;
        if (timeType is not (SqlTimestampType or SqlDateType))
        {
            throw new ResolveException(
                $"{wtf.Kind.ToUpperInvariant()} time column '{wtf.TimeColumn}' must be TIMESTAMP or DATE, " +
                $"got {timeType.Display}");
        }

        var sizeLit = ResolveWindowIntervalArg(wtf.SizeArgs[^1], source.Schema, wtf.Kind);
        var slideLit = wtf.Kind == "hop"
            ? ResolveWindowIntervalArg(wtf.SizeArgs[0], source.Schema, wtf.Kind)
            : sizeLit;

        var sizeMicros = ((Interval)sizeLit.Value!).Micros;
        var slideMicros = ((Interval)slideLit.Value!).Micros;
        if (sizeMicros % slideMicros != 0)
        {
            throw new ResolveException(
                $"{wtf.Kind.ToUpperInvariant()} window size must be a whole multiple of the slide");
        }

        var windows = (int)(sizeMicros / slideMicros); // 1 for TUMBLE
        var branches = new List<LogicalPlan>(windows);
        for (var k = 0; k < windows; k++)
        {
            branches.Add(BuildWindowBranch(
                source, wtf.Alias, timeIdx, timeType, slideLit, sizeLit, slideMicros, k));
        }

        return windows == 1 ? branches[0] : new UnionAllPlan(branches, branches[0].Schema);
    }

    private static ResolvedLiteral ResolveWindowIntervalArg(Expression expr, Schema schema, string kind)
    {
        var resolved = ResolveScalarExpression(expr, schema);
        if (resolved is not ResolvedLiteral { Value: Interval iv } lit || resolved.Type is not SqlIntervalType)
        {
            throw new ResolveException(
                $"{kind.ToUpperInvariant()} window arguments must be constant INTERVAL literals");
        }

        if (iv.Months != 0)
        {
            throw new ResolveException(
                $"{kind.ToUpperInvariant()} window arguments must be day-time INTERVALs (no month/year)");
        }

        if (iv.Micros <= 0)
        {
            throw new ResolveException(
                $"{kind.ToUpperInvariant()} window arguments must be positive INTERVALs");
        }

        return lit;
    }

    /// <summary>Build one window-assignment branch: the source rows re-qualified by
    /// the TVF alias, widened with <c>window_start</c> / <c>window_end</c>. Branch
    /// <paramref name="k"/> shifts the start back by <c>k·slide</c> (0 for TUMBLE /
    /// HOP's leading window).</summary>
    private static LogicalPlan BuildWindowBranch(
        LogicalPlan source, string? alias, int timeIdx, SqlType timeType,
        ResolvedLiteral slideLit, ResolvedLiteral sizeLit, long slideMicros, int k)
    {
        var startBase = ScalarFunctionRegistry.Resolve(
            "tumble_start",
            new ResolvedExpression[] { new ResolvedColumn(timeIdx, timeType), slideLit });

        ResolvedExpression windowStart = startBase;
        if (k > 0)
        {
            var kSlide = slideLit with { Value = new Interval(0, (long)k * slideMicros) };
            windowStart = new ResolvedBinary(BinaryOperator.Subtract, startBase, kSlide, timeType);
        }

        var windowEnd = new ResolvedBinary(BinaryOperator.Add, windowStart, sizeLit, timeType);

        var cols = new List<SchemaColumn>(source.Schema.Count + 2);
        var projections = new List<ProjectionItem>(source.Schema.Count + 2);
        for (var i = 0; i < source.Schema.Count; i++)
        {
            var c = source.Schema[i];
            var qualifier = alias ?? c.Qualifier;
            cols.Add(new SchemaColumn(c.Name, c.Type, qualifier));
            projections.Add(new ProjectionItem(new ResolvedColumn(i, c.Type), c.Name, qualifier));
        }

        cols.Add(new SchemaColumn("window_start", timeType, alias));
        cols.Add(new SchemaColumn("window_end", timeType, alias));
        projections.Add(new ProjectionItem(windowStart, "window_start", alias));
        projections.Add(new ProjectionItem(windowEnd, "window_end", alias));

        return new ProjectPlan(source, projections, new Schema(cols));
    }

    /// <summary>
    /// Resolve a subquery in <c>FROM</c> position: inline the subquery's
    /// plan, then wrap it in an identity projection whose schema re-qualifies
    /// every output column with the derived table's alias. The identity
    /// projection is recognized and skipped by the plan→circuit compiler, so
    /// runtime cost is nil.
    /// </summary>
    /// <remarks>
    /// When a derived table sits inside a correlated subquery, the
    /// enclosing scope's columns are visible — pass <paramref name="outer"/>
    /// through to the inner <see cref="ResolveQuery"/> so correlation refs
    /// resolve to <see cref="ResolvedCorrelationRef"/>. Top-level callers
    /// pass <c>null</c>; <see cref="ResolveLateralJoin"/> passes the FROM items
    /// before it.
    /// </remarks>
    private LogicalPlan ResolveDerivedTable(
        DerivedTableReference dt,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope? outer = null)
    {
        var inner = ResolveQuery(dt.Query, cteScope, outer);

        var names = Named(inner.Schema, dt.ColumnNames, $"'{dt.Alias}'");
        var cols = new List<SchemaColumn>(inner.Schema.Count);
        var projections = new List<ProjectionItem>(inner.Schema.Count);
        for (var i = 0; i < inner.Schema.Count; i++)
        {
            var type = inner.Schema[i].Type;
            cols.Add(new SchemaColumn(names[i], type, dt.Alias));
            projections.Add(new ProjectionItem(new ResolvedColumn(i, type), names[i], dt.Alias));
        }

        return new ProjectPlan(inner, projections, new Schema(cols));
    }

    /// <summary>The names of <paramref name="schema"/>'s columns, the first ones as a column list <c>t(a, b, …)</c>
    /// gives them; the others keep theirs.</summary>
    private static List<string> Named(Schema schema, IReadOnlyList<string>? list, string what)
    {
        if (list is not null && list.Count > schema.Count)
        {
            throw new ResolveException($"{what} names {list.Count} columns, its query has {schema.Count}");
        }

        var names = schema.Columns.Select((c, i) => list is not null && i < list.Count ? list[i] : c.Name).ToList();
        return list is null || names.Distinct(StringComparer.Ordinal).Count() == names.Count
            ? names
            : throw new ResolveException($"{what} has two columns of one name: {string.Join(", ", names)}");
    }

    private LogicalPlan ResolveTableReference(TableReference tr, IReadOnlyDictionary<string, CteRef> cteScope)
    {
        if (tr.Frontier)
        {
            // Not a branch of the trampoline: the table frontier.name, if there is one.
            if (!cteScope.ContainsKey(FrontierOf(tr.TableName)) && !_catalog.TryGet(FrontierOf(tr.TableName), out _))
            {
                throw new ResolveException(
                    $"{FrontierOf(tr.TableName)} can only be read in a branch of the trampoline '{tr.TableName}'");
            }

            return ResolveTableReference(new TableReference(FrontierOf(tr.TableName), tr.Alias ?? tr.TableName), cteScope);
        }

        if (cteScope.TryGetValue(tr.TableName, out var cteRef))
        {
            var qualifier = tr.Alias ?? tr.TableName;
            var cteCols = new List<SchemaColumn>(cteRef.Plan.Schema.Count);
            foreach (var c in cteRef.Plan.Schema.Columns)
            {
                cteCols.Add(new SchemaColumn(c.Name, c.Type, qualifier));
            }

            return new CteScanPlan(cteRef, new Schema(cteCols));
        }

        var baseSchema = _catalog.Get(tr.TableName);
        var tblQualifier = tr.Alias ?? tr.TableName;
        // Rewrite schema columns to carry the (alias-or-table) as qualifier, and
        // lift any declared LATENESS bounds into the scan's ColumnLateness map.
        var cols = new List<SchemaColumn>(baseSchema.Count);
        Dictionary<int, long>? lateness = null;
        for (var i = 0; i < baseSchema.Count; i++)
        {
            var c = baseSchema.Columns[i];
            cols.Add(new SchemaColumn(c.Name, c.Type, tblQualifier));
            if (c.Lateness is { } bound)
            {
                (lateness ??= new Dictionary<int, long>())[i] = bound;
            }
        }

        return new ScanPlan(
            tr.TableName, new Schema(cols), lateness, _catalog.IsAppendOnly(tr.TableName));
    }

    private LogicalPlan ResolveJoin(JoinClause join, IReadOnlyDictionary<string, CteRef> cteScope, OuterScope? outer)
    {
        if (join.Asof)
        {
            return ResolveAsofJoin(join, cteScope, outer);
        }

        if (LateralUnnest(join.Right) is not null)
        {
            return ResolveUnnestJoin(join, cteScope, outer);
        }

        if (join.Right is DerivedTableReference { Lateral: true } lateral)
        {
            return ResolveLateralJoin(join, lateral, cteScope, outer);
        }

        // An UNNEST on the left reads nothing before it: an inner join unnests it over the right (a flat-map,
        // no join state), which must not read it; any other join reads it as a constant relation.
        if (LateralUnnest(join.Left) is not null && join.Type == JoinType.Inner && join.UsingColumns is null)
        {
            return ResolveUnnestJoin(join, cteScope, outer);
        }

        var left = ResolveFrom(join.Left, cteScope, outer);
        var right = ResolveFrom(join.Right, cteScope, outer);
        CheckNoDuplicateQualifiers(left.Schema, right.Schema);

        var leftCount = left.Schema.Count;

        // JOIN ... USING (c1, …): equi-join on the shared columns plus a
        // projection that merges each shared column to a single unqualified
        // copy. Handled before the ON path since OnCondition is null here.
        if (join.UsingColumns is not null)
        {
            return ResolveUsingJoin(join, left, right, leftCount);
        }

        // Combined schema for ON-clause resolution uses each side's declared
        // nullability. The OUTPUT schema may widen right-side columns to
        // nullable (for LEFT OUTER) but the predicate sees non-null where
        // declared — a right-side row that exists and matches never presents
        // as NULL inside the ON clause.
        var combined = left.Schema.Concat(right.Schema);
        var onResolved = ResolveScalarExpression(join.OnCondition!, combined, null, outer);
        EnsureBooleanCoercible(onResolved, "JOIN ON");

        // A key is computed on the rows of one side, which have no outer value yet.
        return BuildJoin(
            left, right, join.Type, onResolved, static c => ExpressionRewriter.CollectCorrelationIndices(c).Count == 0);
    }

    /// <summary>
    /// The join of <paramref name="left"/> and <paramref name="right"/> on <paramref name="on"/>, an expression
    /// over their columns side by side: its equalities between the sides are the join's keys (an equality of
    /// expressions keys on them, projected onto each side and stripped above), the rest its residual.
    /// </summary>
    private static LogicalPlan BuildJoin(LogicalPlan left, LogicalPlan right, JoinType type, ResolvedExpression on) =>
        BuildJoin(left, right, type, on, static _ => true);

    /// <summary>
    /// The join of <paramref name="left"/> and <paramref name="right"/> under <paramref name="on"/>, which is resolved
    /// over their columns side by side: its equalities between the sides are the join's keys, those of expressions only
    /// where <paramref name="mayKey"/> takes the conjunct, and the rest is its residual.
    /// </summary>
    private static LogicalPlan BuildJoin(
        LogicalPlan left, LogicalPlan right, JoinType type, ResolvedExpression on, Func<ResolvedExpression, bool> mayKey)
    {
        var leftCount = left.Schema.Count;
        var equi = new List<JoinEquality>();
        var residuals = new List<ResolvedExpression>();
        var computed = new List<ComputedEquiKey>();
        foreach (var conjunct in SplitAnd(on))
        {
            if (TryExtractEquiKey(conjunct, leftCount, out var eq))
            {
                equi.Add(eq);
            }
            else if (TryExtractComputedEquiKey(conjunct, leftCount, out var ck) && mayKey(conjunct))
            {
                computed.Add(ck);
            }
            else
            {
                residuals.Add(conjunct);
            }
        }

        // Computed equi-keys (`ON CAST(a.x AS VARCHAR) = CAST(b.y AS VARCHAR)`,
        // `ON UPPER(a.x) = b.y`) are lowered to bare-column keys: the key
        // expressions are hoisted into synthetic columns projected onto each
        // input, the join keys on those, and a projection above strips them.
        // Nothing downstream sees an expression key, so the trace/GC/pruning/
        // typed paths are untouched. Without this a computed key is a residual,
        // which for INNER means a keyless unit-key cross product — correct but
        // quadratic — and for an outer join means no equi-key at all.
        var leftSynth = new List<ProjectionItem>();
        var rightSynth = new List<ProjectionItem>();
        foreach (var ck in computed)
        {
            var li = HoistKeySide(ck.LeftExpr, ck.KeyType, left.Schema, leftSynth, "__jkl");
            var ri = HoistKeySide(ck.RightExpr, ck.KeyType, right.Schema, rightSynth, "__jkr");
            equi.Add(new JoinEquality(li, ri, ck.KeyType));
        }

        ResolvedExpression? residual = null;
        foreach (var r in residuals)
        {
            residual = residual is null
                ? r
                : new ResolvedBinary(BinaryOperator.And, residual, r,
                    new SqlBooleanType(residual.Type.Nullable || r.Type.Nullable));
        }

        // An outer join may carry a residual, and may have no equi-key at all.
        // Neither is expressible in IncrementalLeftJoin/FullJoin, whose
        // match-presence is a per-key emptiness test; PlanToCircuit lowers both
        // to the anti-join rewrite (CompileOuterJoinWithResidual). The plan node
        // keeps its natural JoinPlan(LeftOuter, equi, residual) shape so
        // BatchPlanEvaluator can implement the semantics directly and serve as
        // an independent oracle.

        // Widen the inputs with any hoisted key columns. Bare-column equi-keys
        // are unaffected: JoinEquality holds per-side indices and the synthetic
        // columns are appended, so existing indices keep pointing at the same
        // columns.
        var joinLeft = WidenWithSynthKeys(left, leftSynth);
        var joinRight = WidenWithSynthKeys(right, rightSynth);

        // The residual is indexed against the ORIGINAL combined schema. Widening
        // the left input shifts every right-side column right by leftSynth.Count.
        if (residual is not null && leftSynth.Count > 0)
        {
            var remap = new int[leftCount + right.Schema.Count];
            for (var i = 0; i < remap.Length; i++)
            {
                remap[i] = i < leftCount ? i : i + leftSynth.Count;
            }

            residual = ExpressionRewriter.RemapColumnIndices(residual, remap);
        }

        var outputSchema = type switch
        {
            JoinType.Inner => joinLeft.Schema.Concat(joinRight.Schema),
            JoinType.LeftOuter => MakeSideNullable(joinLeft.Schema, joinRight.Schema, makeLeftNullable: false),
            JoinType.RightOuter => MakeSideNullable(joinLeft.Schema, joinRight.Schema, makeLeftNullable: true),
            JoinType.FullOuter => MakeBothNullable(joinLeft.Schema, joinRight.Schema),
            _ => throw new ResolveException($"unsupported join type {type}"),
        };

        var joinPlan = new JoinPlan(joinLeft, joinRight, type, equi, residual, outputSchema);
        if (leftSynth.Count == 0 && rightSynth.Count == 0)
        {
            return joinPlan;
        }

        // Strip the synthetic key columns, restoring the caller-visible
        // [left cols…, right cols…] shape (nullability taken from the join's
        // own output schema, not the inputs').
        var keep = new List<int>(leftCount + right.Schema.Count);
        for (var i = 0; i < leftCount; i++)
        {
            keep.Add(i);
        }

        var rightStart = leftCount + leftSynth.Count;
        for (var i = 0; i < right.Schema.Count; i++)
        {
            keep.Add(rightStart + i);
        }

        return ProjectColumns(joinPlan, keep);
    }

    /// <summary>
    /// The inner join of <paramref name="left"/> and <paramref name="right"/> under the <paramref name="conjuncts"/> of its
    /// ON and of a WHERE that read both sides: its equalities are the join's keys, as those of an ON are (<c>FROM a, b
    /// WHERE a.x = b.y</c>). Null when none can be one.
    /// </summary>
    /// <remarks>
    /// An equality of expressions is computed for every row of a side, also for one that no row of the other side is
    /// there for, or that a conjunct before it keeps from it. One that may raise an error is therefore a key only where
    /// the join had none without it, and no conjunct stands before it: then it raises for no row it did not, but where
    /// the other side is empty.
    /// </remarks>
    internal static LogicalPlan? JoinOfWhere(LogicalPlan left, LogicalPlan right, IReadOnlyList<ResolvedExpression> conjuncts)
    {
        var leftCount = left.Schema.Count;
        var on = conjuncts.Where(static c => c is not ResolvedLiteral { Value: true }).ToList(); // a comma is ON TRUE
        var safe = on.Where(c => TryExtractEquiKey(c, leftCount, out _)
            || (TryExtractComputedEquiKey(c, leftCount, out var key) && !key.MayRaise)).ToHashSet(ReferenceEqualityComparer.Instance);
        if (safe.Count == 0)
        {
            if (!TryExtractComputedEquiKey(on[0], leftCount, out _))
            {
                return null;
            }

            safe.Add(on[0]);
        }

        return BuildJoin(left, right, JoinType.Inner, ExpressionRewriter.AndAll(on), safe.Contains);
    }

    /// <summary>Side of a join a resolved expression reads from.</summary>
    private enum JoinSide
    {
        /// <summary>No column references — a constant.</summary>
        None,
        Left,
        Right,

        /// <summary>Reads both inputs; can never be a join key.</summary>
        Mixed,
    }

    private sealed record ComputedEquiKey(
        ResolvedExpression LeftExpr,
        ResolvedExpression RightExpr,
        SqlType KeyType)
    {
        /// <summary>Whether computing the key may raise an error, its casts to the common type included.</summary>
        public bool MayRaise =>
            !ScalarPredicatePushdown.CannotRaise(MaybeCast(LeftExpr, KeyType)) || !ScalarPredicatePushdown.CannotRaise(MaybeCast(RightExpr, KeyType));
    }

    private static JoinSide SideOf(ResolvedExpression e, int leftCount)
    {
        var indices = ExpressionRewriter.CollectColumnIndices(e);
        if (indices.Count == 0)
        {
            return JoinSide.None;
        }

        var anyLeft = false;
        var anyRight = false;
        foreach (var i in indices)
        {
            if (i < leftCount)
            {
                anyLeft = true;
            }
            else
            {
                anyRight = true;
            }
        }

        return anyLeft && anyRight ? JoinSide.Mixed
            : anyLeft ? JoinSide.Left
            : JoinSide.Right;
    }

    /// <summary>
    /// Match an equality whose operands are each side-pure but not both bare
    /// columns — <c>CAST(a.x AS VARCHAR) = CAST(b.y AS VARCHAR)</c>,
    /// <c>UPPER(a.x) = b.y</c>. The returned expressions are in per-side index
    /// space (the right operand shifted down by <paramref name="leftCount"/>),
    /// ready to project onto their input.
    ///
    /// A constant operand (<c>a.x = 5</c>) is <see cref="JoinSide.None"/> and
    /// stays a residual — it filters, it does not join.
    /// </summary>
    private static bool TryExtractComputedEquiKey(
        ResolvedExpression e, int leftCount, out ComputedEquiKey key)
    {
        key = default!;
        if (e is not ResolvedBinary { Operator: BinaryOperator.Equal } bin)
        {
            return false;
        }

        var ls = SideOf(bin.Left, leftCount);
        var rs = SideOf(bin.Right, leftCount);

        ResolvedExpression leftExpr, rightExpr;
        if (ls == JoinSide.Left && rs == JoinSide.Right)
        {
            leftExpr = bin.Left;
            rightExpr = ExpressionRewriter.ShiftColumnIndices(bin.Right, -leftCount);
        }
        else if (ls == JoinSide.Right && rs == JoinSide.Left)
        {
            leftExpr = bin.Right;
            rightExpr = ExpressionRewriter.ShiftColumnIndices(bin.Left, -leftCount);
        }
        else
        {
            return false;
        }

        key = new ComputedEquiKey(
            leftExpr, rightExpr, TypeInference.CommonComparableType(leftExpr.Type, rightExpr.Type));
        return true;
    }

    /// <summary>
    /// Resolve one side of a computed equi-key to a column index on its input,
    /// appending a synthetic projection when the key is not already a bare
    /// column. Returns the per-side index.
    /// </summary>
    private static int HoistKeySide(
        ResolvedExpression keyExpr, SqlType keyType, Schema inputSchema, List<ProjectionItem> synth, string prefix)
    {
        // Cast the key expression to the common key type so both sides of the join share one
        // representation (a BIGINT side and a VARCHAR side must both become the coerced type,
        // or their key rows never hash-equal). A bare column already of the key type stays
        // bare — no synthetic projection needed.
        var keyed = MaybeCast(keyExpr, keyType);
        if (keyed is ResolvedColumn c)
        {
            return c.Index;
        }

        var index = inputSchema.Count + synth.Count;
        synth.Add(new ProjectionItem(keyed, prefix + synth.Count));
        return index;
    }

    /// <summary>Append synthetic key columns to an input, or pass it through.</summary>
    private static LogicalPlan WidenWithSynthKeys(LogicalPlan input, List<ProjectionItem> synth)
    {
        if (synth.Count == 0)
        {
            return input;
        }

        var items = new List<ProjectionItem>(input.Schema.Count + synth.Count);
        var cols = new List<SchemaColumn>(input.Schema.Count + synth.Count);
        for (var i = 0; i < input.Schema.Count; i++)
        {
            var sc = input.Schema[i];
            items.Add(new ProjectionItem(new ResolvedColumn(i, sc.Type), sc.Name, sc.Qualifier));
            cols.Add(sc);
        }

        foreach (var s in synth)
        {
            items.Add(s);
            cols.Add(new SchemaColumn(s.Name, s.Expression.Type));
        }

        return new ProjectPlan(input, items, new Schema(cols));
    }

    /// <summary>Positional projection of a plan down to a subset of its columns.</summary>
    private static LogicalPlan ProjectColumns(LogicalPlan input, IReadOnlyList<int> keep)
    {
        var items = new List<ProjectionItem>(keep.Count);
        var cols = new List<SchemaColumn>(keep.Count);
        foreach (var i in keep)
        {
            var sc = input.Schema[i];
            items.Add(new ProjectionItem(new ResolvedColumn(i, sc.Type), sc.Name, sc.Qualifier));
            cols.Add(sc);
        }

        return new ProjectPlan(input, items, new Schema(cols));
    }

    /// <summary>
    /// Resolve a <c>JOIN ... USING (c1, …)</c>. Each named column must exist
    /// on both sides; it becomes an equi-key and is merged in the output to a
    /// single unqualified copy (taken from the preserved side for outer
    /// joins). Output order follows the SQL standard: the merged USING columns
    /// first (in USING order), then the remaining left columns, then the
    /// remaining right columns. Under <see cref="SqlDialect.DuckDb"/> it is DuckDB's
    /// (2026-12-21): the left side's columns in their order, each USING column
    /// merged where the left side has it, then the right side's other columns.
    /// A side the merged column is no copy of has its own column of the key beside
    /// the merged ones, if the statement reads it (<see cref="ColumnQualifier"/>).
    /// </summary>
    private LogicalPlan ResolveUsingJoin(JoinClause join, LogicalPlan left, LogicalPlan right, int leftCount)
    {
        var equi = new List<JoinEquality>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var leftCasts = new Dictionary<int, SqlType>();
        var rightCasts = new Dictionary<int, SqlType>();

        foreach (var col in join.UsingColumns!)
        {
            if (!seen.Add(col))
            {
                throw new ResolveException($"duplicate column '{col}' in JOIN USING");
            }

            var li = left.Schema.Resolve(null, col);
            var ri = right.Schema.Resolve(null, col);
            var lt = left.Schema[li].Type;
            var rt = right.Schema[ri].Type;
            var keyType = TypeInference.CommonComparableType(lt, rt);

            // A USING key whose two sides differ in type (e.g. BIGINT vs VARCHAR under
            // numeric<->string coercion — ivm-bench's dim_account USING(broker_id)) must be
            // cast to the common type on each side, or the two sides' key rows carry different
            // representations and never hash-equal, silently dropping every match. The merged
            // output column already declares keyType, so casting only aligns the runtime value.
            if (!SameTypeIgnoringNullable(lt, keyType))
            {
                leftCasts[li] = keyType;
            }

            if (!SameTypeIgnoringNullable(rt, keyType))
            {
                rightCasts[ri] = keyType;
            }

            equi.Add(new JoinEquality(li, ri, keyType));
        }

        var (merged, ownKeys) = NameUsing(
            left.Schema, right.Schema, [.. equi.Select(static e => (e.LeftIndex, e.RightIndex))],
            (isLeft, k) => join.Type is not JoinType.FullOuter && join.Type != (isLeft ? JoinType.RightOuter : JoinType.LeftOuter)
                && !(isLeft ? leftCasts.ContainsKey(equi[k].LeftIndex) : rightCasts.ContainsKey(equi[k].RightIndex)));

        // Cast mismatched key columns to the common type in place (schema shape/indices
        // preserved), with the values from before the cast that are read after them. No-op when
        // every key already shares a type.
        var leftOwn = ownKeys.Where(k => k.Left && leftCasts.ContainsKey(k.Index)).Select(static k => k.Index).ToList();
        var rightOwn = ownKeys.Where(k => !k.Left && rightCasts.ContainsKey(k.Index)).Select(static k => k.Index).ToList();
        var (leftColumns, rightColumns) = (leftCount, right.Schema.Count);
        left = CoerceKeyColumns(left, leftCasts, leftOwn);
        right = CoerceKeyColumns(right, rightCasts, rightOwn);
        leftCount = left.Schema.Count;

        var joinOutputSchema = join.Type switch
        {
            JoinType.Inner => left.Schema.Concat(right.Schema),
            JoinType.LeftOuter => MakeSideNullable(left.Schema, right.Schema, makeLeftNullable: false),
            JoinType.RightOuter => MakeSideNullable(left.Schema, right.Schema, makeLeftNullable: true),
            JoinType.FullOuter => MakeBothNullable(left.Schema, right.Schema),
            _ => throw new ResolveException($"unsupported join type {join.Type}"),
        };

        var joinPlan = new JoinPlan(left, right, join.Type, equi, Residual: null, joinOutputSchema);
        var own = ownKeys.Select(o =>
        {
            var before = (o.Left ? leftOwn : rightOwn).IndexOf(o.Index);
            var index = before < 0 ? o.Index : (o.Left ? leftColumns : rightColumns) + before;
            return ((o.Left ? 0 : leftCount) + index, o.Name, o.Tables);
        });
        return ProjectUsing(
            join.Type, joinPlan, join.UsingColumns!, [.. equi.Select(static e => e.LeftIndex)], [.. equi.Select(e => leftCount + e.RightIndex)],
            [.. equi.Select(static e => e.KeyType)], merged, [.. own], leftColumns, leftCount, rightColumns);
    }

    /// <summary>
    /// The names that the merged column of each key of a USING is found under, and the columns of its own that a side has
    /// (<see cref="ColumnQualifier"/>). The merged column is a copy of a side's key where <paramref name="isCopy"/>, given the
    /// side (left?) and the key, says so: the side's name finds it. Another side has a column of its own, which is
    /// carried if the statement reads it.
    /// </summary>
    private (List<ColumnQualifier> Merged, List<(bool Left, int Index, string Name, ColumnQualifier Tables)> OwnKeys) NameUsing(
        Schema left, Schema right, IReadOnlyList<(int Left, int Right)> keys, Func<bool, int, bool> isCopy)
    {
        var merged = new List<ColumnQualifier>(keys.Count);
        var ownKeys = new List<(bool Left, int Index, string Name, ColumnQualifier Tables)>();
        for (var k = 0; k < keys.Count; k++)
        {
            var copyOf = new List<(string Table, int Place)>();
            var uncarried = new List<string>();
            foreach (var isLeft in new[] { true, false })
            {
                var index = isLeft ? keys[k].Left : keys[k].Right;
                var side = isLeft ? left : right;
                var key = side[index];
                var tables = (key.Qualifier?.Tables ?? []).Select(t => (Table: t, Place: ColumnsOf(side, side.Count, t).IndexOf(index))).ToList();
                if (isCopy(isLeft, k))
                {
                    copyOf.AddRange(tables);
                }
                else if (tables.Any(t => _ownKeysRead.Contains((t.Table, key.Name))))
                {
                    ownKeys.Add((isLeft, index, key.Name, ColumnQualifier.OwnKey(tables)));
                }
                else
                {
                    uncarried.AddRange(tables.Select(static t => t.Table));
                }

                uncarried.AddRange(key.Qualifier?.Uncarried ?? []);
            }

            merged.Add(ColumnQualifier.Merged(left[keys[k].Left].Qualifier, right[keys[k].Right].Qualifier, copyOf, uncarried));
        }

        return (merged, ownKeys);
    }

    /// <summary>
    /// The output of a <c>JOIN … USING (c1, …)</c> over <paramref name="joinPlan"/>, whose columns are the
    /// <paramref name="leftColumns"/> of its left side and, from <paramref name="rightStart"/>, the
    /// <paramref name="rightColumns"/> of its right one: each USING column merged to one copy, in DuckDB's place or the
    /// standard's (below). <paramref name="mergedTypes"/> are the merged columns' types, read for FULL's COALESCE,
    /// <paramref name="merged"/> the names they are found under, and <paramref name="ownKeys"/> the columns a side keeps of
    /// its own (<see cref="NameUsing"/>), which no <c>*</c> shows.
    /// </summary>
    private static ProjectPlan ProjectUsing(
        JoinType type,
        LogicalPlan joinPlan,
        IReadOnlyList<string> usingColumns,
        List<int> usingLeftIdx,
        List<int> usingRightCombinedIdx,
        IReadOnlyList<SqlType> mergedTypes,
        IReadOnlyList<ColumnQualifier> merged,
        IReadOnlyList<(int Index, string Name, ColumnQualifier Tables)> ownKeys,
        int leftColumns,
        int rightStart,
        int rightColumns)
    {
        var joinOutputSchema = joinPlan.Schema;

        // INNER and LEFT keep the left copy of each shared column; RIGHT keeps
        // the right copy. In FULL either side may be the padded one, so each
        // shared column merges via COALESCE(left, right). It is NULL for a
        // preserved row whose own key is NULL, so it is nullable when either
        // side's column is, as its type here is.
        var takeLeftForMerged = type != JoinType.RightOuter;
        var mergedItems = new List<ProjectionItem>();
        for (var i = 0; i < usingColumns.Count; i++)
        {
            // `t1.*` includes the USING key, as in PostgreSQL: the merged column, or t1's own.
            if (type == JoinType.FullOuter)
            {
                var leftCol = joinOutputSchema[usingLeftIdx[i]];
                var rightCol = joinOutputSchema[usingRightCombinedIdx[i]];
                var coalesce = new ResolvedFunctionCall(
                    "coalesce",
                    new ResolvedExpression[]
                    {
                        new ResolvedColumn(usingLeftIdx[i], leftCol.Type),
                        new ResolvedColumn(usingRightCombinedIdx[i], rightCol.Type),
                    },
                    mergedTypes[i]);
                mergedItems.Add(new ProjectionItem(coalesce, usingColumns[i], merged[i]));
                continue;
            }

            var idx = takeLeftForMerged ? usingLeftIdx[i] : usingRightCombinedIdx[i];
            mergedItems.Add(new ProjectionItem(new ResolvedColumn(idx, joinOutputSchema[idx].Type), usingColumns[i], merged[i]));
        }

        // DuckDB keeps the left side's order, a merged column where the left side has it; the standard puts the merged
        // columns first.
        var duckDbOrder = SqlDialectMode.IsDuckDb;
        var projections = duckDbOrder ? new List<ProjectionItem>() : [.. mergedItems];
        projections.AddRange(ownKeys.Select(k => new ProjectionItem(new ResolvedColumn(k.Index, joinOutputSchema[k.Index].Type), k.Name, k.Tables)));
        for (var i = 0; i < leftColumns; i++)
        {
            if (usingLeftIdx.IndexOf(i) is >= 0 and var key)
            {
                if (duckDbOrder)
                {
                    projections.Add(mergedItems[key]);
                }

                continue;
            }

            var c = joinOutputSchema[i];
            projections.Add(new ProjectionItem(new ResolvedColumn(i, c.Type), c.Name, c.Qualifier));
        }

        for (var i = rightStart; i < rightStart + rightColumns; i++)
        {
            if (!usingRightCombinedIdx.Contains(i))
            {
                var c = joinOutputSchema[i];
                projections.Add(new ProjectionItem(new ResolvedColumn(i, c.Type), c.Name, c.Qualifier));
            }
        }

        return new ProjectPlan(joinPlan, projections, BuildProjectSchema(projections));
    }

    /// <summary>Return <paramref name="input"/> with the given columns cast to a new type
    /// in place (same column names/qualifiers/indices), or unchanged if no casts. The columns
    /// <paramref name="uncast"/> come once more after all others, as they were.</summary>
    private static LogicalPlan CoerceKeyColumns(LogicalPlan input, Dictionary<int, SqlType> casts, List<int> uncast)
    {
        if (casts.Count == 0)
        {
            return input;
        }

        var projections = new List<ProjectionItem>(input.Schema.Count);
        for (var i = 0; i < input.Schema.Count; i++)
        {
            var c = input.Schema[i];
            var expr = casts.TryGetValue(i, out var target)
                ? MaybeCast(new ResolvedColumn(i, c.Type), target)
                : new ResolvedColumn(i, c.Type);
            projections.Add(new ProjectionItem(expr, c.Name, c.Qualifier));
        }

        foreach (var i in uncast)
        {
            projections.Add(new ProjectionItem(new ResolvedColumn(i, input.Schema[i].Type), input.Schema[i].Name));
        }

        return new ProjectPlan(input, projections, BuildProjectSchema(projections));
    }

    private static string JoinTypeName(JoinType t) => t switch
    {
        JoinType.Inner => "INNER JOIN",
        JoinType.LeftOuter => "LEFT JOIN",
        JoinType.RightOuter => "RIGHT JOIN",
        JoinType.FullOuter => "FULL JOIN",
        _ => t.ToString(),
    };

    private static Schema MakeSideNullable(Schema left, Schema right, bool makeLeftNullable)
    {
        var cols = new List<SchemaColumn>(left.Count + right.Count);
        foreach (var c in left.Columns)
        {
            cols.Add(makeLeftNullable
                ? new SchemaColumn(c.Name, c.Type.WithNullable(true), c.Qualifier)
                : c);
        }

        foreach (var c in right.Columns)
        {
            cols.Add(makeLeftNullable
                ? c
                : new SchemaColumn(c.Name, c.Type.WithNullable(true), c.Qualifier));
        }

        return new Schema(cols);
    }

    private static Schema MakeBothNullable(Schema left, Schema right)
    {
        var cols = new List<SchemaColumn>(left.Count + right.Count);
        foreach (var c in left.Columns)
        {
            cols.Add(new SchemaColumn(c.Name, c.Type.WithNullable(true), c.Qualifier));
        }

        foreach (var c in right.Columns)
        {
            cols.Add(new SchemaColumn(c.Name, c.Type.WithNullable(true), c.Qualifier));
        }

        return new Schema(cols);
    }

    private static void CheckNoDuplicateQualifiers(Schema left, Schema right)
    {
        static IEnumerable<string> Tables(Schema side) =>
            side.Columns.SelectMany(static c => c.Qualifier is { } q ? q.Tables.Concat(q.Uncarried) : []);

        var leftTables = Tables(left).ToHashSet(StringComparer.Ordinal);
        if (Tables(right).FirstOrDefault(leftTables.Contains) is { } twice)
        {
            throw new ResolveException($"duplicate table alias '{twice}' in FROM clause");
        }
    }

    private static IEnumerable<ResolvedExpression> SplitAnd(ResolvedExpression e)
    {
        if (e is ResolvedBinary { Operator: BinaryOperator.And } b)
        {
            foreach (var l in SplitAnd(b.Left))
            {
                yield return l;
            }

            foreach (var r in SplitAnd(b.Right))
            {
                yield return r;
            }
        }
        else
        {
            yield return e;
        }
    }

    private static bool TryExtractEquiKey(ResolvedExpression e, int leftCount, out JoinEquality equality)
    {
        equality = default!;
        if (e is not ResolvedBinary { Operator: BinaryOperator.Equal } bin)
        {
            return false;
        }

        if (bin.Left is not ResolvedColumn lc || bin.Right is not ResolvedColumn rc)
        {
            return false;
        }

        // A bare-column equi-key requires both sides to already share a type. Mismatched
        // types (e.g. BIGINT vs VARCHAR under numeric<->string coercion) must NOT become a
        // bare key: the two sides' key rows would carry different representations and never
        // hash-equal, so the join silently drops every match. Defer to the computed-key path,
        // which hoists a CAST to the common comparable type on each side.
        if (!SameTypeIgnoringNullable(lc.Type, rc.Type))
        {
            return false;
        }

        int leftIdx, rightIdx;
        SqlType keyType;
        if (lc.Index < leftCount && rc.Index >= leftCount)
        {
            leftIdx = lc.Index;
            rightIdx = rc.Index - leftCount;
            keyType = TypeInference.CommonComparableType(lc.Type, rc.Type);
        }
        else if (rc.Index < leftCount && lc.Index >= leftCount)
        {
            leftIdx = rc.Index;
            rightIdx = lc.Index - leftCount;
            keyType = TypeInference.CommonComparableType(rc.Type, lc.Type);
        }
        else
        {
            return false;
        }

        equality = new JoinEquality(leftIdx, rightIdx, keyType);
        return true;
    }

    // ---------- Projections ----------

    private List<ProjectionItem> ResolveProjections(
        IReadOnlyList<SelectItem> items,
        Schema schema,
        OuterScope? outer,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null,
        int? starColumnLimit = null)
    {
        // `SELECT *` expands to columns [0, starLimit). Capped to the base-column
        // prefix on the window path so the hidden window-result columns (appended
        // after) are not starred; unbounded (full schema) everywhere else.
        var starLimit = starColumnLimit ?? schema.Count;
        var result = new List<ProjectionItem>();
        foreach (var item in items)
        {
            switch (item)
            {
                case StarSelectItem s when s.TableQualifier is null:
                    for (var i = 0; i < starLimit; i++)
                    {
                        var c = schema[i];
                        // Don't expand the hidden subquery-join columns.
                        if (IsHiddenSubqueryColumn(c) || (c.Qualifier is { QualifiedOnly: true } && !s.WithOwnKeys))
                        {
                            continue;
                        }

                        result.Add(new ProjectionItem(new ResolvedColumn(i, c.Type), c.Name, c.Qualifier));
                    }

                    break;
                case StarSelectItem { TableQualifier: { } table }:
                    foreach (var i in StarOf(schema, starLimit, table))
                    {
                        result.Add(new ProjectionItem(new ResolvedColumn(i, schema[i].Type), schema[i].Name, table));
                    }

                    break;
                case ExpressionSelectItem e:
                    var resolved = ResolveScalarExpression(e.Expression, schema, subqueryMap, outer, preBound);
                    var (name, qualifier) = DeriveProjectionName(e.Expression, e.Alias);
                    result.Add(new ProjectionItem(resolved, name, qualifier));
                    break;
                default:
                    throw new ResolveException($"unsupported SELECT item: {item.GetType().Name}");
            }
        }

        return result;
    }

    /// <summary>The columns of <c>table.*</c> among the first <paramref name="limit"/>, in the table's order.</summary>
    private static List<int> StarOf(Schema schema, int limit, string table)
    {
        if (schema.Columns.Take(limit).FirstOrDefault(c => c.Qualifier?.Lacks(table) == true) is { } key)
        {
            throw new UncarriedKeyException(table, key.Name);
        }

        return ColumnsOf(schema, limit, table) is { Count: > 0 } columns
            ? columns
            : throw UnknownStarTable(table);
    }

    /// <summary>The columns of <paramref name="table"/>, in the table's order: a join puts its USING keys in front, and here each is
    /// back at its place.</summary>
    private static List<int> ColumnsOf(Schema schema, int limit, string table)
    {
        var columns = new List<int>();
        var keys = new List<(int Place, int Index)>();
        for (var i = 0; i < limit; i++)
        {
            if (schema[i].Qualifier is { } q && q.Finds(table))
            {
                if (q.PlaceIn(table) is { } place)
                {
                    keys.Add((place, i));
                }
                else
                {
                    columns.Add(i);
                }
            }
        }

        foreach (var (place, i) in keys.Order())
        {
            columns.Insert(Math.Min(place, columns.Count), i);
        }

        return columns;
    }

    private static (string Name, string? Qualifier) DeriveProjectionName(Expression expr, string? alias)
    {
        if (alias is not null)
        {
            return (alias, null);
        }

        if (expr is ColumnReference cr)
        {
            return (cr.Name, cr.Qualifier);
        }

        return ("$col", null);
    }

    private static Schema BuildProjectSchema(IReadOnlyList<ProjectionItem> items)
    {
        var cols = new List<SchemaColumn>(items.Count);
        foreach (var p in items)
        {
            cols.Add(new SchemaColumn(p.Name, p.Expression.Type, p.Qualifier));
        }

        return new Schema(cols);
    }

    // ---------- Scalar subquery rewriting ----------

    /// <summary>
    /// Collect the scalar subqueries of an expression, in order, an
    /// <see cref="ExistsExpression"/> as its cached CountSubquery. Skips
    /// <see cref="ExistsExpression"/> / <see cref="InSubqueryExpression"/>
    /// nodes that have already been bound to hidden match-count columns by
    /// the boolean pre-pass. Does not recurse into the subqueries, which have
    /// scopes of their own.
    /// </summary>
    private static void CollectSubqueriesIntoExcludingBound(
        Expression expr,
        List<SubqueryExpression> acc,
        IReadOnlyDictionary<ExistsExpression, BooleanSubqueryBinding> boundExists,
        IReadOnlyDictionary<InSubqueryExpression, BooleanSubqueryBinding> boundIn,
        IReadOnlyDictionary<Expression, ResolvedExpression>? bound = null)
    {
        if (bound?.ContainsKey(expr) == true)
        {
            return;
        }

        switch (expr)
        {
            case SubqueryExpression sq:
                acc.Add(sq);
                break;
            case BinaryExpression b:
                CollectSubqueriesIntoExcludingBound(b.Left, acc, boundExists, boundIn, bound);
                CollectSubqueriesIntoExcludingBound(b.Right, acc, boundExists, boundIn, bound);
                break;
            case UnaryExpression u:
                CollectSubqueriesIntoExcludingBound(u.Operand, acc, boundExists, boundIn, bound);
                break;
            case IsNullExpression isn:
                CollectSubqueriesIntoExcludingBound(isn.Operand, acc, boundExists, boundIn, bound);
                break;
            case CastExpression cast:
                CollectSubqueriesIntoExcludingBound(cast.Operand, acc, boundExists, boundIn, bound);
                break;
            case FunctionCallExpression fn:
                foreach (var a in fn.Arguments)
                {
                    CollectSubqueriesIntoExcludingBound(a, acc, boundExists, boundIn, bound);
                }

                break;
            case InListExpression il:
                CollectSubqueriesIntoExcludingBound(il.Probe, acc, boundExists, boundIn, bound);
                foreach (var v in il.Values)
                {
                    CollectSubqueriesIntoExcludingBound(v, acc, boundExists, boundIn, bound);
                }

                break;
            case InSubqueryExpression isq when boundIn.ContainsKey(isq):
                break;
            case InSubqueryExpression:
                // Fall through to today's reject behaviour at scalar resolve.
                break;
            case ExistsExpression existsE when boundExists.ContainsKey(existsE):
                break;
            case ExistsExpression existsE:
                acc.Add(existsE.CountSubquery);
                break;
            case CaseExpression ce:
                foreach (var w in ce.Whens)
                {
                    CollectSubqueriesIntoExcludingBound(w.Condition, acc, boundExists, boundIn, bound);
                    CollectSubqueriesIntoExcludingBound(w.Result, acc, boundExists, boundIn, bound);
                }

                if (ce.ElseResult is not null)
                {
                    CollectSubqueriesIntoExcludingBound(ce.ElseResult, acc, boundExists, boundIn, bound);
                }

                break;
        }
    }

    /// <summary>
    /// Walk a boolean expression and return its top-level AND conjuncts.
    /// Non-AND expressions return as a single-element list. Used by the
    /// WHERE pre-pass to peel <c>IN (subquery)</c> terms off into a
    /// <see cref="SemiJoinPlan"/> while keeping scalar predicates in a
    /// <see cref="FilterPlan"/>.
    /// </summary>
    private static List<Expression> SplitAndConjuncts(Expression expr)
    {
        var result = new List<Expression>();
        Walk(expr, result);
        return result;

        static void Walk(Expression e, List<Expression> acc)
        {
            if (e is BinaryExpression { Operator: BinaryOperator.And } b)
            {
                Walk(b.Left, acc);
                Walk(b.Right, acc);
            }
            else
            {
                acc.Add(e);
            }
        }
    }

    /// <summary>Re-AND a non-empty conjunct list into a left-leaning chain.</summary>
    private static Expression JoinAnd(IReadOnlyList<Expression> conjuncts)
    {
        var acc = conjuncts[0];
        for (var i = 1; i < conjuncts.Count; i++)
        {
            acc = new BinaryExpression(BinaryOperator.And, acc, conjuncts[i]);
        }

        return acc;
    }

    // ---------- Temporal filters (NOW() / CURRENT_TIMESTAMP) ----------

    private enum TemporalBoundKind
    {
        /// <summary>A lower bound on NOW(): the row appears (becomes valid)
        /// when the clock reaches <c>TimeKey + OffsetMicros</c>.</summary>
        Appear,

        /// <summary>An upper bound on NOW(): the row disappears (is retracted)
        /// once the clock passes <c>TimeKey + OffsetMicros</c>.</summary>
        Disappear,
    }

    /// <summary>One side of a temporal-filter window, recognised from a single
    /// <c>key OP clock±d</c> conjunct. <see cref="Offset"/> and the
    /// <see cref="TimeKey"/> are in the unit fixed by <see cref="Clock"/>
    /// (microseconds for <see cref="TemporalClock.Timestamp"/>, whole days for
    /// <see cref="TemporalClock.Date"/>).</summary>
    private sealed record TemporalHalfBound(
        ResolvedExpression TimeKey,
        TemporalBoundKind Kind,
        long Offset,
        bool Inclusive,
        TemporalClock Clock);

    private static string NowDisplay(NowExpression now) => now.Function switch
    {
        NowFunction.CurrentTimestamp => "CURRENT_TIMESTAMP",
        NowFunction.CurrentDate => "CURRENT_DATE",
        NowFunction.CurrentTime => "CURRENT_TIME",
        _ => "NOW()",
    };

    /// <summary>The single advancing-clock niladic inside <paramref name="e"/>
    /// (there is exactly one on the now-side of a recognised conjunct).</summary>
    private static NowExpression FindNow(Expression e) => e switch
    {
        NowExpression n => n,
        BinaryExpression b => MentionsNow(b.Left) ? FindNow(b.Left) : FindNow(b.Right),
        UnaryExpression u => FindNow(u.Operand),
        IsNullExpression isn => FindNow(isn.Operand),
        CastExpression c => FindNow(c.Operand),
        _ => throw new ResolveException("expected an advancing-clock expression (NOW())."),
    };

    /// <summary>
    /// Does this expression reference <c>NOW()</c> / <c>CURRENT_TIMESTAMP</c>
    /// at this query level? A NOW() inside a subquery opens a new scope and is
    /// that subquery's own concern (rejected there), so subquery-bearing nodes
    /// report false.
    /// </summary>
    private static bool MentionsNow(Expression e) => e switch
    {
        NowExpression => true,
        BinaryExpression b => MentionsNow(b.Left) || MentionsNow(b.Right),
        UnaryExpression u => MentionsNow(u.Operand),
        IsNullExpression isn => MentionsNow(isn.Operand),
        CastExpression c => MentionsNow(c.Operand),
        FunctionCallExpression f => f.Arguments.Any(MentionsNow),
        InListExpression il => MentionsNow(il.Probe) || il.Values.Any(MentionsNow),
        CaseExpression ce =>
            ce.Whens.Any(w => MentionsNow(w.Condition) || MentionsNow(w.Result))
            || (ce.ElseResult is not null && MentionsNow(ce.ElseResult)),
        _ => false,
    };

    /// <summary>
    /// Recognise a single sanctioned temporal-filter conjunct
    /// (<c>key {&lt;|&lt;=|&gt;|&gt;=} NOW()±d</c>) and reduce it to a
    /// <see cref="TemporalHalfBound"/>. Throws a precise
    /// <see cref="ResolveException"/> for any other shape that mentions NOW().
    /// </summary>
    private static TemporalHalfBound MatchTemporalConjunct(Expression conjunct, Schema schema, OuterScope? outer)
    {
        if (conjunct is not BinaryExpression bin
            || bin.Operator is not (BinaryOperator.Less or BinaryOperator.LessEqual
                or BinaryOperator.Greater or BinaryOperator.GreaterEqual))
        {
            throw new ResolveException(
                "the advancing clock (NOW() / CURRENT_TIMESTAMP / CURRENT_DATE) is only allowed " +
                "in a temporal-filter comparison (<, <=, >, >=) of a TIMESTAMP (or, for " +
                "CURRENT_DATE, a DATE) expression against it, e.g. WHERE ts > NOW() - INTERVAL '1' HOUR.");
        }

        var leftNow = MentionsNow(bin.Left);
        var rightNow = MentionsNow(bin.Right);
        if (leftNow && rightNow)
        {
            throw new ResolveException(
                "the advancing clock may appear on only one side of a temporal-filter comparison.");
        }

        var nowSide = leftNow ? bin.Left : bin.Right;
        var keySide = leftNow ? bin.Right : bin.Left;

        // The clock spelling fixes the value space (TIMESTAMP µs vs DATE days)
        // and is rejected outright if cyclic (CURRENT_TIME).
        var clock = ClockOf(FindNow(nowSide));

        // Offset (in clock units) added to the clock on the now-side: clock -> 0,
        // clock + INTERVAL d -> +d, clock - INTERVAL d -> -d.
        var nowPlusK = ParseNowOffset(nowSide, schema, clock);

        var timeKey = ResolveWithoutOuterReads(keySide, schema, outer, "beside NOW()");
        var keyOk = clock == TemporalClock.Date
            ? timeKey.Type is SqlDateType
            : timeKey.Type is SqlTimestampType;
        if (!keyOk)
        {
            var expected = clock == TemporalClock.Date ? "DATE" : "TIMESTAMP";
            throw new ResolveException(
                $"the non-clock side of a CURRENT_DATE/NOW() temporal filter must be a {expected} " +
                $"expression; got {timeKey.Type.Display}.");
        }

        // Normalise to `timeKey OP clock+k`; flip OP if the clock was on the left.
        // Solving for the clock puts the threshold at key - k, so the offset from
        // the key is -k.
        var op = leftNow ? FlipComparison(bin.Operator) : bin.Operator;
        var offset = checked(-nowPlusK);
        return op switch
        {
            BinaryOperator.Less =>
                new TemporalHalfBound(timeKey, TemporalBoundKind.Appear, offset, Inclusive: false, clock),
            BinaryOperator.LessEqual =>
                new TemporalHalfBound(timeKey, TemporalBoundKind.Appear, offset, Inclusive: true, clock),
            BinaryOperator.Greater =>
                new TemporalHalfBound(timeKey, TemporalBoundKind.Disappear, offset, Inclusive: false, clock),
            _ => // GreaterEqual
                new TemporalHalfBound(timeKey, TemporalBoundKind.Disappear, offset, Inclusive: true, clock),
        };
    }

    /// <summary>The temporal-filter value space of an advancing-clock niladic.
    /// <c>CURRENT_TIME</c> is cyclic (<c>now mod day</c>), so it is not monotone
    /// and has no sound advancing semantics — rejected here.</summary>
    private static TemporalClock ClockOf(NowExpression now) => now.Function switch
    {
        NowFunction.CurrentDate => TemporalClock.Date,
        NowFunction.CurrentTime => throw new ResolveException(
            "CURRENT_TIME is cyclic (it wraps every midnight) and so is not monotone; it has no " +
            "sound advancing-clock semantics and cannot be used in a temporal filter. Use " +
            "CURRENT_TIMESTAMP for an absolute-time window."),
        _ => TemporalClock.Timestamp,
    };

    private static long ParseNowOffset(Expression nowSide, Schema schema, TemporalClock clock)
    {
        switch (nowSide)
        {
            case NowExpression:
                return 0;
            case BinaryExpression { Operator: BinaryOperator.Add } add:
                if (add.Left is NowExpression && !MentionsNow(add.Right))
                {
                    return IntervalOffset(add.Right, schema, clock);
                }

                if (add.Right is NowExpression && !MentionsNow(add.Left))
                {
                    return IntervalOffset(add.Left, schema, clock);
                }

                break;
            case BinaryExpression { Operator: BinaryOperator.Subtract } sub:
                // clock - INTERVAL d only; `interval - clock` is type-invalid.
                if (sub.Left is NowExpression && !MentionsNow(sub.Right))
                {
                    return checked(-IntervalOffset(sub.Right, schema, clock));
                }

                break;
        }

        throw new ResolveException(
            "unsupported advancing-clock expression in a temporal filter; only the bare clock, " +
            "clock + INTERVAL <d>, and clock - INTERVAL <d> (a constant day-time interval) are allowed.");
    }

    // (FlipComparison is shared with the partitioned TOP-K recogniser above.)

    /// <summary>The constant INTERVAL offset, in the clock's unit (microseconds
    /// for a TIMESTAMP clock, whole days for a DATE clock). A DATE offset must be
    /// a whole number of days — a sub-day interval shifts the day-truncated clock
    /// off a day boundary, which the day-space comparison cannot represent.</summary>
    private static long IntervalOffset(Expression intervalExpr, Schema schema, TemporalClock clock)
    {
        var resolved = ResolveScalarExpression(intervalExpr, schema);
        if (resolved.Type is not SqlIntervalType || resolved is not ResolvedLiteral { Value: Interval interval })
        {
            throw new ResolveException(
                "an advancing-clock offset in a temporal filter must be a constant INTERVAL literal.");
        }

        if (interval.Months != 0)
        {
            throw new ResolveException(
                "temporal-filter clock offsets must be day-time intervals (DAY / HOUR / MINUTE / " +
                "SECOND); month/year intervals are not a constant number of microseconds.");
        }

        if (clock == TemporalClock.Date)
        {
            if (interval.Micros % Interval.MicrosPerDay != 0)
            {
                throw new ResolveException(
                    "a CURRENT_DATE temporal-filter offset must be a whole number of days " +
                    "(INTERVAL '<n>' DAY); a sub-day interval has no meaning against a DATE clock.");
            }

            return interval.Micros / Interval.MicrosPerDay;
        }

        return interval.Micros;
    }

    /// <summary>
    /// Fold the recognised temporal half-bounds into <see cref="TemporalFilterPlan"/>
    /// nodes stacked on <paramref name="plan"/>. Half-bounds sharing a time key
    /// merge into a single node (one appear + one disappear); any extra
    /// same-direction bound on the same key is stacked as its own node — still
    /// a sound conjunction, since stacked filters intersect.
    /// </summary>
    private static LogicalPlan ApplyTemporalFilters(LogicalPlan plan, IReadOnlyList<TemporalHalfBound> bounds)
    {
        if (bounds.Count == 0)
        {
            return plan;
        }

        var byKey = new Dictionary<ResolvedExpression, List<TemporalHalfBound>>();
        var order = new List<ResolvedExpression>();
        foreach (var b in bounds)
        {
            if (!byKey.TryGetValue(b.TimeKey, out var list))
            {
                list = new List<TemporalHalfBound>();
                byKey[b.TimeKey] = list;
                order.Add(b.TimeKey);
            }

            list.Add(b);
        }

        foreach (var key in order)
        {
            long? appearOffset = null;
            var appearIncl = false;
            long? disappearOffset = null;
            var disappearIncl = false;
            var extras = new List<TemporalHalfBound>();

            // Every bound on a given key shares the same clock unit (the key's
            // type fixes it), so the first bound's clock is the node's clock.
            var clock = byKey[key][0].Clock;
            foreach (var b in byKey[key])
            {
                if (b.Kind == TemporalBoundKind.Appear && appearOffset is null)
                {
                    appearOffset = b.Offset;
                    appearIncl = b.Inclusive;
                }
                else if (b.Kind == TemporalBoundKind.Disappear && disappearOffset is null)
                {
                    disappearOffset = b.Offset;
                    disappearIncl = b.Inclusive;
                }
                else
                {
                    extras.Add(b);
                }
            }

            plan = new TemporalFilterPlan(plan, key, appearOffset, appearIncl, disappearOffset, disappearIncl, clock);
            foreach (var ex in extras)
            {
                plan = ex.Kind == TemporalBoundKind.Appear
                    ? new TemporalFilterPlan(plan, key, ex.Offset, ex.Inclusive, null, false, clock)
                    : new TemporalFilterPlan(plan, key, null, false, ex.Offset, ex.Inclusive, clock);
            }
        }

        return plan;
    }

    /// <summary>
    /// Build the COALESCE-desugar for <c>EXISTS (sq)</c>:
    /// <c>COALESCE(countSubquery, 0) &gt; 0</c>. The
    /// <paramref name="countSubquery"/> is the parser-cached
    /// <c>(SELECT SIGN(COUNT(*)) FROM (sq) AS __exists_inner)</c> — reusing the
    /// same instance everywhere keeps reference-equality dedup in
    /// <see cref="WrapWithScalarSubqueries"/> working across the WHERE
    /// pre-pass's uncorrelated arm and the scalar-resolve path.
    /// </summary>
    private static Expression BuildExistsCoalesceDesugar(SubqueryExpression countSubquery)
    {
        var zero = new LiteralExpression(LiteralKind.Integer, 0L);
        var coalesced = new FunctionCallExpression(
            "coalesce", new Expression[] { countSubquery, zero }, IsStar: false);
        return new BinaryExpression(BinaryOperator.Greater, coalesced, zero);
    }

    /// <summary>
    /// Lift a top-level <c>WHERE EXISTS (subquery)</c> or
    /// <c>WHERE NOT EXISTS (subquery)</c> conjunct.
    /// Uncorrelated cases re-synthesise the COALESCE-desugar and append it
    /// to <paramref name="scalarConjunctsForLater"/> for normal scalar
    /// resolution. Correlated cases, decorrelated for the rows
    /// <paramref name="outerRows"/>, lift to a <see cref="SemiJoinPlan"/>
    /// with the correlation columns as equi-keys (no IN-probe key, unlike
    /// <see cref="LiftInSubqueryToSemiJoin"/>). Correlated NOT EXISTS lifts to
    /// the same <see cref="SemiJoinPlan"/> with <c>IsAnti: true</c>, which the
    /// compiler emits as <c>outer − SemiJoin(outer, sq)</c>.
    /// </summary>
    private LogicalPlan LiftExistsOrDesugar(
        LogicalPlan plan,
        LogicalPlan outerRows,
        ExistsExpression e,
        bool isNegated,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope scope,
        List<Expression> scalarConjunctsForLater)
    {
        if (ResolveAhead(e.Subquery.Query, cteScope, scope).Count == 0)
        {
            // Uncorrelated EXISTS: route through the existing scalar-subquery
            // path by appending the COALESCE-desugar to the pending scalar
            // conjuncts. Wrap with the unary-NOT if this was NOT EXISTS.
            Expression desugared = BuildExistsCoalesceDesugar(e.CountSubquery);
            if (isNegated)
            {
                desugared = new UnaryExpression(UnaryOperator.Not, desugared);
            }

            scalarConjunctsForLater.Add(desugared);
            return plan;
        }

        var subPlan = ResolveQuery(e.Subquery.Query, cteScope, scope);
        var (decorrelated, correlationKeys) = DecorrelateSubqueryPlan(subPlan, outerRows, scope);
        return new SemiJoinPlan(plan, decorrelated, correlationKeys, IsAnti: isNegated)
        {
            DuckDbDelim = DuckDbDelimOf(plan, subPlan, scope, negated: isNegated),
        };
    }

    /// <summary>
    /// Lift a single <c>probe IN (subquery)</c> conjunct into a
    /// <see cref="SemiJoinPlan"/> over <paramref name="plan"/>. The subquery
    /// is resolved with the outer plan's schema available; any
    /// <see cref="ResolvedCorrelationRef"/> the inner produces is then
    /// decorrelated into additional equi-keys against the corresponding
    /// outer columns (see <see cref="DecorrelateSubqueryPlan"/>).
    /// </summary>
    private LogicalPlan LiftInSubqueryToSemiJoin(
        LogicalPlan plan,
        LogicalPlan outerRows,
        InSubqueryExpression isq,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope scope)
    {
        var before = plan.Schema;
        var probe = ResolveProbe(isq, plan.Schema, scope);
        var subPlan = ResolveQuery(isq.Subquery.Query, cteScope, scope);
        if (subPlan.Schema.Count != 1)
        {
            throw new ResolveException(
                $"IN-subquery must return exactly 1 column; got {subPlan.Schema.Count}");
        }

        // Detect correlations introduced via ResolvedCorrelationRef and
        // decorrelate: returns the rewritten subquery plan with the
        // correlation columns appended to its schema, plus the per-outer-index
        // equi-key list. The original SELECT column moves to the LAST inner
        // column (after the projected correlation columns); the probe pairs
        // with that index.
        var (decorrelated, correlationKeys) = DecorrelateSubqueryPlan(subPlan, outerRows, scope);
        var delim = correlationKeys.Count == 0 ? DuckDbDelim.None : DuckDbDelimOf(plan, subPlan, scope, negated: isq.IsNegated, isIn: true);

        var probeInnerIndex = decorrelated.Schema.Count - 1;
        var probeInnerType = decorrelated.Schema[probeInnerIndex].Type;
        var common = TypeInference.CommonComparableType(probe.Type, probeInnerType);
        probe = MaybeCast(probe, common);
        if (!SameTypeIgnoringNullable(probeInnerType, common))
        {
            // Cast the last column (the original SELECT) to the common type
            // via a narrowing ProjectPlan that preserves the correlation
            // columns ahead of it.
            var projItems = new List<ProjectionItem>(decorrelated.Schema.Count);
            var newCols = new List<SchemaColumn>(decorrelated.Schema.Count);
            for (var i = 0; i < decorrelated.Schema.Count - 1; i++)
            {
                projItems.Add(new ProjectionItem(
                    new ResolvedColumn(i, decorrelated.Schema[i].Type),
                    decorrelated.Schema[i].Name,
                    decorrelated.Schema[i].Qualifier));
                newCols.Add(decorrelated.Schema[i]);
            }

            var probeCol = decorrelated.Schema[probeInnerIndex];
            var castedProbe = new ResolvedCast(
                new ResolvedColumn(probeInnerIndex, probeInnerType), common);
            projItems.Add(new ProjectionItem(castedProbe, probeCol.Name, probeCol.Qualifier));
            newCols.Add(new SchemaColumn(probeCol.Name, common, probeCol.Qualifier));
            decorrelated = new ProjectPlan(decorrelated, projItems, new Schema(newCols));
        }

        // For NOT IN with nullable probe or nullable subquery column, SQL
        // 3VL says the row drops when probe is NULL OR (no match found AND
        // any value in the subquery is NULL). The anti-semi-join handles
        // "no match found"; LayerStatusAndFilter layers the rest.
        if (isq.IsNegated
            && (probe.Type.Nullable || decorrelated.Schema[probeInnerIndex].Type.Nullable))
        {
            plan = LayerStatusAndFilter(plan, decorrelated, correlationKeys, probe);
        }

        var equiKeys = new List<SemiJoinEqui>(correlationKeys.Count + 1)
        {
            new SemiJoinEqui(probe, probeInnerIndex, common),
        };
        equiKeys.AddRange(correlationKeys);

        var semi = new SemiJoinPlan(plan, decorrelated, equiKeys, IsAnti: isq.IsNegated) { DuckDbDelim = delim };

        // NOT IN's status is the filter's own: drop it, so that nothing above (SELECT *) sees it.
        return semi.Schema.Count == before.Count ? semi : ProjectColumns(semi, [.. Enumerable.Range(0, before.Count)]);
    }

    /// <summary>
    /// What a nullable <c>IN</c> / <c>NOT IN</c> needs to know of the subquery's rows (of the correlation
    /// group, or all of them) beside whether one matches: the values of the hidden column
    /// <see cref="LayerSubqueryStatus"/> layers. A group with no rows reads NULL there, which means
    /// <see cref="Empty"/>.
    /// </summary>
    private static class SubqueryStatus
    {
        /// <summary>No rows (the row count is 0).</summary>
        public const long Empty = 0;

        /// <summary>Rows, and a NULL count of 0.</summary>
        public const long NoNulls = 1;

        /// <summary>Rows, and a positive NULL count.</summary>
        public const long HasNulls = 2;

        /// <summary>Rows, and a negative NULL count: signed inputs only. The WHERE form asks whether the
        /// NULL count is 0 and the CASE of the other positions whether it is positive, so neither
        /// <see cref="NoNulls"/> nor <see cref="HasNulls"/> would do for both.</summary>
        public const long NegativeNulls = 3;
    }

    /// <summary>
    /// For nullable-operand <c>NOT IN (subquery)</c> in WHERE: layer the subquery's
    /// <see cref="SubqueryStatus"/> onto <paramref name="plan"/>, then add a
    /// <see cref="FilterPlan"/> that enforces SQL three-valued semantics on what the anti-join
    /// keeps (a row with no match): over an empty subquery <c>NOT IN</c> is TRUE whatever the probe,
    /// so the row stays; otherwise it drops when the probe is NULL or the subquery holds a NULL.
    /// </summary>
    private static LogicalPlan LayerStatusAndFilter(
        LogicalPlan plan,
        LogicalPlan decorrelated,
        IReadOnlyList<SemiJoinEqui> correlationKeys,
        ResolvedExpression probe)
    {
        plan = LayerSubqueryStatus(plan, decorrelated, correlationKeys, out var status);

        // status IS NULL OR status = Empty OR (probe IS NOT NULL AND status = NoNulls)
        var boolNonNull = new SqlBooleanType(false);
        var boolNullable = new SqlBooleanType(true);
        ResolvedExpression filter = new ResolvedBinary(
            BinaryOperator.Or,
            new ResolvedBinary(
                BinaryOperator.Or,
                new ResolvedIsNull(status, Negated: false, boolNonNull),
                StatusIs(SubqueryStatus.Empty),
                boolNullable),
            new ResolvedBinary(
                BinaryOperator.And,
                new ResolvedIsNull(probe, Negated: true, boolNonNull),
                StatusIs(SubqueryStatus.NoNulls),
                boolNullable),
            boolNullable);
        return new FilterPlan(plan, filter);

        ResolvedExpression StatusIs(long value) =>
            new ResolvedBinary(BinaryOperator.Equal, status, BigintLiteral(value), boolNullable);
    }

    private static ResolvedLiteral BigintLiteral(long value) =>
        new(LiteralKind.Integer, value, new SqlBigintType(false));

    /// <summary>
    /// Layer the <see cref="SubqueryStatus"/> of <paramref name="decorrelated"/>, whose last column is the
    /// subquery's value, as a hidden nullable BIGINT column at the end of <paramref name="plan"/>'s schema:
    /// per correlation group, or one global value when <paramref name="correlationKeys"/> is empty.
    /// <paramref name="column"/> refers to it.
    /// </summary>
    /// <remarks>
    /// One aggregate computes <c>COUNT(*)</c> and <c>COUNT(value)</c>, whose difference is the NULL count,
    /// also under signed inputs. One column rather than two, because each layered join keeps its own copy
    /// of the outer rows (issue #164). The status rather than the counts, for the reason in
    /// <see cref="SignOfCount"/>.
    /// </remarks>
    private static LogicalPlan LayerSubqueryStatus(
        LogicalPlan plan,
        LogicalPlan decorrelated,
        IReadOnlyList<SemiJoinEqui> correlationKeys,
        out ResolvedColumn column)
    {
        var countType = new SqlBigintType(false);
        var keyCount = correlationKeys.Count;
        var groupKeys = new List<ResolvedExpression>(keyCount);
        var keyColumns = new List<SchemaColumn>(keyCount);
        var items = new List<ProjectionItem>(keyCount + 1);
        var inputs = new List<ProjectionItem>(keyCount + 1);
        for (var i = 0; i < keyCount; i++)
        {
            var k = correlationKeys[i];
            var key = new SchemaColumn("__status_corr_" + i, k.Type);
            inputs.Add(new ProjectionItem(new ResolvedColumn(k.InnerColumnIndex, decorrelated.Schema[k.InnerColumnIndex].Type), key.Name, null));
            groupKeys.Add(new ResolvedColumn(i, k.Type));
            keyColumns.Add(key);
            items.Add(new ProjectionItem(new ResolvedColumn(i, k.Type), key.Name, null));
        }

        // The value as TRUE or NULL, all that COUNT needs of it. The aggregate keeps its input and rescans a
        // group it touches: with the value itself, a tick cost as much as the group has distinct values.
        var valueIndex = decorrelated.Schema.Count - 1;
        var value = new ResolvedColumn(valueIndex, decorrelated.Schema[valueIndex].Type);
        var presentType = new SqlBooleanType(true);
        var present = new ResolvedCaseWhen(
            [new ResolvedCaseClause(
                new ResolvedIsNull(value, Negated: true, new SqlBooleanType(false)),
                new ResolvedLiteral(LiteralKind.Boolean, true, new SqlBooleanType(false)))],
            new ResolvedLiteral(LiteralKind.Null, null, presentType),
            presentType);
        inputs.Add(new ProjectionItem(present, "__present", null));
        var counts = new AggregatePlan(
            new ProjectPlan(decorrelated, inputs, new Schema([.. keyColumns, new SchemaColumn("__present", presentType)])),
            groupKeys,
            [
                new AggregateCall(AggregateKind.CountStar, Argument: null, countType),
                new AggregateCall(AggregateKind.Count, new ResolvedColumn(keyCount, presentType), countType),
            ],
            new Schema([.. keyColumns, new SchemaColumn("__rows", countType), new SchemaColumn("__values", countType)]));

        var rows = new ResolvedColumn(keyCount, countType);
        var values = new ResolvedColumn(keyCount + 1, countType);
        var boolean = new SqlBooleanType(false);

        // Never NULL here, but declared so: the typed LEFT JOIN cannot pad a NOT NULL column.
        var statusType = countType.WithNullable(true);
        var status = new ResolvedCaseWhen(
            [
                new ResolvedCaseClause(new ResolvedBinary(BinaryOperator.Equal, rows, BigintLiteral(0), boolean), BigintLiteral(SubqueryStatus.Empty)),
                new ResolvedCaseClause(new ResolvedBinary(BinaryOperator.Equal, rows, values, boolean), BigintLiteral(SubqueryStatus.NoNulls)),
                new ResolvedCaseClause(new ResolvedBinary(BinaryOperator.Greater, rows, values, boolean), BigintLiteral(SubqueryStatus.HasNulls)),
            ],
            BigintLiteral(SubqueryStatus.NegativeNulls),
            statusType);
        items.Add(new ProjectionItem(status, "__status", null));
        var statusPlan = new ProjectPlan(counts, items, new Schema([.. keyColumns, new SchemaColumn("__status", statusType)]));

        // The uncorrelated ScalarSubqueryJoinPlan takes a single-column subquery (no group keys); the
        // correlated one reads the last column of [__status_corr_0..N, __status].
        column = new ResolvedColumn(plan.Schema.Count, statusType);
        var augmentedSchema = plan.Schema.Concat(
            new Schema([new SchemaColumn($"$status{plan.Schema.Count}", statusType)]));
        return keyCount > 0
            ? new CorrelatedScalarSubqueryJoinPlan(plan, statusPlan, correlationKeys, keyCount, augmentedSchema)
            : new ScalarSubqueryJoinPlan(plan, new List<LogicalPlan> { statusPlan }, augmentedSchema);
    }

    /// <summary>
    /// <paramref name="counts"/> with its last column, a hidden count, replaced by the count's sign. The
    /// value is joined to outer rows and read only by comparing it with 0, so what matters is whether it
    /// is zero. Joining the count itself retracted and re-inserted every outer row it is joined to on each
    /// tick that moved it, and nearly all of that cancelled below the output. The sign, not 0 / 1: under
    /// signed inputs a count can be negative, and the readers test both <c>= 0</c> and <c>&gt; 0</c>.
    /// </summary>
    private static ProjectPlan SignOfCount(AggregatePlan counts)
    {
        var last = counts.Schema.Count - 1;
        var items = new List<ProjectionItem>(counts.Schema.Count);
        for (var i = 0; i <= last; i++)
        {
            var c = counts.Schema[i];
            var column = new ResolvedColumn(i, c.Type);
            // Of the count's type also under DuckDB's dialect, whose SIGN gives an INTEGER.
            items.Add(new ProjectionItem(
                i == last ? MaybeCast(BuiltinScalarFunctions.ResolveSign([column]), c.Type) : column, c.Name, c.Qualifier));
        }

        return new ProjectPlan(counts, items, counts.Schema);
    }

    /// <summary>
    /// Decorrelate an <c>IN</c> or <c>EXISTS</c> subquery whose every outer column is equated with one of its own in
    /// its WHERE: <c>ResolvedCorrelationRef(i) = ResolvedColumn(j)</c>, in either order. That conjunct is removed from
    /// the WHERE and lifted into an equi-key against the outer column, and column <c>j</c> is projected into the
    /// subquery's schema as a new prepended column. Null for any other subquery (see <see cref="Domain"/>).
    /// </summary>
    private static (LogicalPlan Plan, IReadOnlyList<SemiJoinEqui> CorrelationKeys)? TryDecorrelateOnEqualities(
        LogicalPlan subPlan, OuterScope scope)
    {
        var (filter, rebuild) = LocateOuterFilter(subPlan);
        if (SplitCorrelation(subPlan, filter, scope) is not var (matchedOuterIndices, remainingConjuncts))
        {
            return null;
        }

        // Rebuild the FilterPlan with the correlation conjuncts removed. If
        // nothing's left, drop the filter entirely.
        LogicalPlan filterInput = filter!.Input;
        LogicalPlan filtered = remainingConjuncts.Count == 0
            ? filterInput
            : new FilterPlan(filterInput, ExpressionRewriter.AndAll(remainingConjuncts));

        // We replace the outer Project (if any) entirely: the new subquery
        // schema is [corr_col_1, ..., corr_col_N, original_select_outputs...].
        // The original outer-Project's projections referenced the filter's
        // schema (Scan-relative indices); they still do, since the filter's
        // schema is unchanged. We just compose them with the correlation
        // projections.
        var (outerProjections, _) = GetOuterProjections(rebuild);
        var orderedOuter = matchedOuterIndices.Keys.ToList();
        orderedOuter.Sort();
        var projCols = new List<ProjectionItem>(orderedOuter.Count + outerProjections.Count);
        var newSchemaCols = new List<SchemaColumn>(orderedOuter.Count + outerProjections.Count);
        var keys = new List<SemiJoinEqui>(orderedOuter.Count);
        for (var i = 0; i < orderedOuter.Count; i++)
        {
            var outerIdx = orderedOuter[i];
            var projected = matchedOuterIndices[outerIdx];
            var innerType = projected.Type;
            var common = TypeInference.CommonComparableType(scope.Columns[outerIdx].Type, innerType);
            if (!SameTypeIgnoringNullable(innerType, common))
            {
                projected = new ResolvedCast(projected, common);
            }

            projCols.Add(new ProjectionItem(projected, "__corr_" + i, null));
            newSchemaCols.Add(new SchemaColumn("__corr_" + i, common, null));
            // The inner side is cast to the common type above; the outer key must be
            // too, or (say) a DATE key tuple never equals a TIMESTAMP one.
            keys.Add(new SemiJoinEqui(
                MaybeCast(scope.Value(outerIdx), common),
                InnerColumnIndex: i,
                Type: common));
        }

        // Append the original outer-Project's projections (which targeted the
        // filter's schema). If there was no outer Project (subPlan is just a
        // FilterPlan), default to passing every column of the filtered plan
        // through.
        if (outerProjections.Count == 0)
        {
            for (var i = 0; i < filtered.Schema.Count; i++)
            {
                projCols.Add(new ProjectionItem(
                    new ResolvedColumn(i, filtered.Schema[i].Type),
                    filtered.Schema[i].Name,
                    filtered.Schema[i].Qualifier));
                newSchemaCols.Add(filtered.Schema[i]);
            }
        }
        else
        {
            foreach (var pi in outerProjections)
            {
                projCols.Add(pi);
                newSchemaCols.Add(new SchemaColumn(pi.Name, pi.Expression.Type, pi.Qualifier));
            }
        }

        return (new ProjectPlan(filtered, projCols, new Schema(newSchemaCols)), keys);
    }

    /// <summary>
    /// Inspect the rebuild callback returned by <see cref="LocateOuterFilter"/>
    /// to extract the outer ProjectPlan's projections (if any). The callback
    /// either returns its argument unchanged (FilterPlan was the root — no
    /// outer Project) or wraps it in a captured ProjectPlan. We probe by
    /// invoking with a sentinel input and reading off any ProjectPlan
    /// the rebuild wraps around it.
    /// </summary>
    private static (IReadOnlyList<ProjectionItem> Projections, Schema? Schema) GetOuterProjections(
        Func<LogicalPlan, LogicalPlan> rebuild)
    {
        var sentinel = SentinelPlan.Instance;
        var probed = rebuild(sentinel);
        if (probed is ProjectPlan p && ReferenceEquals(p.Input, sentinel))
        {
            return (p.Projections, p.Schema);
        }

        return (Array.Empty<ProjectionItem>(), null);
    }

    /// <summary>Probe sentinel plan used only by <see cref="GetOuterProjections"/>.</summary>
    private sealed record SentinelPlan() : LogicalPlan(Schema.Empty)
    {
        public static readonly SentinelPlan Instance = new();
    }

    /// <summary>
    /// Try to match <c>expr</c> as a correlated equi-predicate of the form
    /// <c>ResolvedCorrelationRef(i) = ResolvedColumn(j)</c> (in either order).
    /// </summary>
    private static bool TryMatchEquiCorrelation(
        ResolvedExpression expr, out int outerIdx, [NotNullWhen(true)] out ResolvedExpression? innerKey)
    {
        outerIdx = -1;
        innerKey = null;
        if (expr is not ResolvedBinary { Operator: BinaryOperator.Equal } bin)
        {
            return false;
        }

        if (TryUnwrapCast(bin.Left) is ResolvedCorrelationRef cl
            && InnerKey(bin.Right) is { } kr
            && KeepsTheComparisonType(bin, cl.Type, kr.Type))
        {
            outerIdx = cl.OuterIndex;
            innerKey = kr;
            return true;
        }

        if (TryUnwrapCast(bin.Right) is ResolvedCorrelationRef cl2
            && InnerKey(bin.Left) is { } kl
            && KeepsTheComparisonType(bin, cl2.Type, kl.Type))
        {
            outerIdx = cl2.OuterIndex;
            innerKey = kl;
            return true;
        }

        return false;
    }

    // The inner side of an equi-correlation, as its key: a bare inner column (a non-raising widening
    // stripped), or a chain of casts over one that can't raise but may change the value, such as
    // CAST(ts AS DATE). That one is not stripped: the decorrelated subquery projects it as the key
    // column, so the key is compared as the predicate compared it. Anything else: null (refused).
    private static ResolvedExpression? InnerKey(ResolvedExpression side)
    {
        var key = TryUnwrapCast(side);
        return IsNonRaisingCastOfColumn(key) ? key : null;
    }

    private static bool IsNonRaisingCastOfColumn(ResolvedExpression e) => e switch
    {
        ResolvedColumn => true,
        ResolvedCast { Safe: false, NarrowIntegerBits: 0, NestedNarrowing: null } c =>
            (IsNonRaisingWidening(c.Operand.Type, c.Type) || (c.Operand.Type is SqlTimestampType && c.Type is SqlDateType))
            && IsNonRaisingCastOfColumn(c.Operand),
        _ => false,
    };

    // The key is compared at the bare columns' common type (TryDecorrelateOnEqualities); the predicate
    // compared at its operands' (the cast targets'). They must be the same: CAST(outer.k AS DOUBLE) =
    // inner.r over BIGINT and REAL compares at DOUBLE, its bare key would round the BIGINT to REAL.
    private static bool KeepsTheComparisonType(ResolvedBinary predicate, SqlType outerType, SqlType innerType)
    {
        var original = TypeInference.CommonComparableType(predicate.Left.Type, predicate.Right.Type);
        var key = TypeInference.CommonComparableType(outerType, innerType);
        return original.WithNullable(false).Equals(key.WithNullable(false));
    }

    // Only a cast that can't raise and doesn't change the value compared: nullability alone, a numeric
    // widening or DATE to TIMESTAMP (the implicit casts of a mixed-type comparison). Any other cast can
    // fail (text to a number, a narrowing, SMALLINT / TINYINT: a bad row would be silently skipped
    // instead of raising, docs/design-data-errors.md) or changes the value (TIMESTAMP to DATE
    // truncates): stripped, the key compared the unconverted value. One that can't raise is kept and
    // projected as the key (InnerKey); one that can isn't an equi-correlation for the fast path: the
    // domain of the outer values decorrelates it, computing the cast for each row. Only one cast is
    // stripped, and it is exact: a comparison casts both operands to its comparison type
    // (ResolveBinary), so the outermost cast targets that type, and the key is cast back to it. A user's
    // cast under it stays: in CAST(b AS REAL) = d (a DOUBLE) the REAL cast is the inner key, or leaves
    // an outer one to the domain path (#63 review).
    private static ResolvedExpression TryUnwrapCast(ResolvedExpression e) =>
        e is ResolvedCast { Safe: false, NarrowIntegerBits: 0, NestedNarrowing: null } c && IsNonRaisingWidening(c.Operand.Type, c.Type)
            ? c.Operand
            : e;

    private static bool IsNonRaisingWidening(SqlType from, SqlType to)
    {
        var target = to.WithNullable(false);
        return from.WithNullable(false).Equals(target)
            || (from is SqlDateType && to is SqlTimestampType)
            || (TypeInference.IsNumeric(from) && TypeInference.IsNumeric(to)
                && TypeInference.CommonNumericType(from, to).WithNullable(false).Equals(target)
                && (to is not SqlDecimalType d || IntegerDigits(from) is { } digits && d.Precision - d.Scale >= digits));
    }

    // The integer digits a value of an exact numeric type can have. The common numeric type takes an
    // integer beside a DECIMAL(p,s) as DECIMAL(38,s), and stops two DECIMALs at 38 digits with the
    // larger scale, so it alone calls BIGINT to DECIMAL(38,37) or DECIMAL(30,0) to DECIMAL(38,15) a
    // widening: both overflow on a valid value.
    private static int? IntegerDigits(SqlType t) => t switch
    {
        SqlIntegerType => 10, // 2,147,483,647
        SqlBigintType => 19, // 9,223,372,036,854,775,807
        SqlHugeintType => 39, // 170,141,183,460,469,231,731,687,303,715,884,105,727
        SqlDecimalType d => d.Precision - d.Scale,
        _ => null,
    };

    /// <summary>
    /// Decorrelate a scalar subquery that aggregates and equates every outer column it reads with one
    /// of its own in its WHERE. Expected shape (post-resolve) is
    /// <c>Project(Aggregate(GroupKeys=[…], Aggregates=[scalar],
    /// Filter(p, Scan(...))))</c> — the user wrote
    /// <c>SELECT MAX(y) FROM t WHERE t.k = outer.k</c>. The decorrelator
    /// strips the equi-correlation predicate from the inner filter,
    /// prepends the correlation columns to the aggregate's GROUP BY, and
    /// rebuilds the outer Project to expose [corr_0, …, corr_N, scalar].
    /// Returns the rewritten plan plus the equi-key list and the index of
    /// the scalar column in the new schema. A scalar that may raise is not
    /// projected: the plan is the aggregate, and the join computes the scalar
    /// over its columns (<see cref="CorrelatedScalarSubqueryJoinPlan.Value"/>).
    /// Null for any other subquery, also for one with a GROUP BY of a column that is
    /// not equated: it must have at most one group for the values the outer rows have, not for every one of its own.
    /// </summary>
    private static (LogicalPlan Plan, IReadOnlyList<SemiJoinEqui> CorrelationKeys, int ScalarColumnIndex, ResolvedExpression? EmptyValue,
        ResolvedExpression? Value)?
        TryDecorrelateScalarOnEqualities(LogicalPlan subPlan, OuterScope scope)
    {
        // Project(Aggregate(Filter(...))): the select list, the aggregate and the WHERE that holds the
        // correlation.
        if (subPlan is not ProjectPlan { Input: AggregatePlan aggregate } outerProject
            || OwnWhere(aggregate.Input) is not { } filter
            || SplitCorrelation(subPlan, filter, scope) is not var (matched, residual))
        {
            return null;
        }

        // Rebuild the filter without correlation conjuncts.
        LogicalPlan filteredInput = residual.Count == 0
            ? filter.Input
            : new FilterPlan(filter.Input, ExpressionRewriter.AndAll(residual));

        // Group the aggregate by the correlation columns. They come first, as the
        // CorrelatedScalarSubqueryJoinPlan expects:
        // [__corr_0, ..., __corr_N, ..., scalar]; the
        // outer Project re-references them by their new positions. A GROUP BY key that is one of them makes no
        // further groups; of one that was cast for the comparison, two values can be one.
        var orderedOuter = matched.Keys.ToList();
        orderedOuter.Sort();

        var newGroupKeys = new List<ResolvedExpression>(orderedOuter.Count + aggregate.GroupKeys.Count);
        var correlationInnerSchemaCols = new List<SchemaColumn>(orderedOuter.Count);
        var equiKeys = new List<SemiJoinEqui>(orderedOuter.Count);
        for (var i = 0; i < orderedOuter.Count; i++)
        {
            var outerIdx = orderedOuter[i];
            var projected = matched[outerIdx];
            var innerType = projected.Type;
            var common = TypeInference.CommonComparableType(scope.Columns[outerIdx].Type, innerType);
            if (!SameTypeIgnoringNullable(innerType, common))
            {
                projected = new ResolvedCast(projected, common);
            }

            newGroupKeys.Add(projected);
            correlationInnerSchemaCols.Add(new SchemaColumn($"__corr_{i}", common));
            equiKeys.Add(new SemiJoinEqui(
                MaybeCast(scope.Value(outerIdx), common),
                InnerColumnIndex: i,
                Type: common));
        }

        if (!aggregate.GroupKeys.All(newGroupKeys.Contains))
        {
            return null;
        }

        newGroupKeys.AddRange(aggregate.GroupKeys);

        // Build the aggregate's new schema:
        // [__corr_0..N, user GroupKey cols..., aggregate-result cols...].
        var aggOutCols = new List<SchemaColumn>(aggregate.Schema.Count + orderedOuter.Count);
        aggOutCols.AddRange(correlationInnerSchemaCols);
        for (var i = 0; i < aggregate.Schema.Count; i++)
        {
            aggOutCols.Add(aggregate.Schema[i]);
        }

        // Grouped by the correlation now, as DuckDB plans the subquery before it optimizes (MarkDuckDbAverages).
        var newAggregate = new AggregatePlan(
            filteredInput, newGroupKeys, MarkDuckDbAverages(aggregate.Aggregates, grouped: true, filteredInput), new Schema(aggOutCols));

        // The aggregate has a group for every key of the subquery's table, the outer rows ask only for theirs. A
        // subquery with a GROUP BY of its own has no value without a group: it stays a projection.
        var scalar = outerProject.Projections[^1].Expression;
        if (aggregate.GroupKeys.Count == 0 && !ScalarPredicatePushdown.CannotRaise(scalar))
        {
            return (newAggregate, equiKeys, orderedOuter.Count, EmptyScalar(aggregate, scalar),
                ExpressionRewriter.ShiftColumnIndices(scalar, delta: orderedOuter.Count));
        }

        // Rebuild the outer Project: prepend correlation column refs
        // (now at indices [0, N) of the aggregate's schema), then re-emit
        // the user's original projections shifted by N.
        var newProjs = new List<ProjectionItem>(orderedOuter.Count + outerProject.Projections.Count);
        var newProjCols = new List<SchemaColumn>(orderedOuter.Count + outerProject.Projections.Count);
        for (var i = 0; i < orderedOuter.Count; i++)
        {
            var col = correlationInnerSchemaCols[i];
            newProjs.Add(new ProjectionItem(
                new ResolvedColumn(i, col.Type), col.Name, col.Qualifier));
            newProjCols.Add(col);
        }

        // The user's projections referenced the OLD aggregate schema. The
        // new one shifts its GroupKey and aggregate-result
        // columns by N (the correlation columns added in front).
        for (var i = 0; i < outerProject.Projections.Count; i++)
        {
            var p = outerProject.Projections[i];
            var shifted = ExpressionRewriter.ShiftColumnIndices(p.Expression, delta: orderedOuter.Count);
            newProjs.Add(new ProjectionItem(shifted, p.Name, p.Qualifier));
            newProjCols.Add(new SchemaColumn(p.Name, shifted.Type, p.Qualifier));
        }

        var newProject = new ProjectPlan(newAggregate, newProjs, new Schema(newProjCols));
        var scalarIdx = newProject.Schema.Count - 1;
        return (newProject, equiKeys, scalarIdx, aggregate.GroupKeys.Count > 0 ? null : EmptyScalar(aggregate, scalar), null);
    }

    /// <summary>
    /// The scalar of a correlated subquery without GROUP BY for an outer row no inner row matches. It then
    /// aggregates no rows and has one, the aggregate's empty-set row (<see cref="EmptyGroup"/>), and the scalar is
    /// <paramref name="scalar"/> over that row, returned
    /// as a closed expression (each aggregate column replaced by its empty value) so it is evaluated,
    /// and fails, only where a row is padded, as the projection does over a real group.
    /// </summary>
    private static ResolvedExpression EmptyScalar(AggregatePlan aggregate, ResolvedExpression scalar) =>
        ExpressionRewriter.SubstituteViaProjection(scalar, EmptyGroup(aggregate));

    /// <summary>The columns of an aggregate over no rows, its keys aside: COUNT 0, the rest NULL.</summary>
    private static List<ProjectionItem> EmptyGroup(AggregatePlan aggregate)
    {
        var values = PlanToCircuit.EmptySetRow(aggregate);
        var literals = new List<ProjectionItem>(values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var type = aggregate.Aggregates[i].ResultType;
            var literal = values[i] is null
                ? new ResolvedLiteral(LiteralKind.Null, null, type.WithNullable(true))
                : new ResolvedLiteral(LiteralKind.Integer, values[i], type);
            literals.Add(new ProjectionItem(literal, aggregate.Schema[aggregate.GroupKeys.Count + i].Name, Qualifier: null));
        }

        return literals;
    }

    /// <summary>
    /// The outer columns that a query resolved in <paramref name="scope"/> reads, as its correlation references index
    /// them: anywhere in <paramref name="plan"/>, and in the CTEs it reads. A CTE declared further out may read outer
    /// columns too, but those are none of this query's (<see cref="CteRef.Outer"/>).
    /// </summary>
    private static HashSet<int> FindAllCorrelations(LogicalPlan plan, OuterScope scope)
    {
        var result = new HashSet<int>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        void Walk(LogicalPlan p) => WalkResolvedExpressions(p, expr => result.UnionWith(ExpressionRewriter.CollectCorrelationIndices(expr)), ByName);
        void ByName(LogicalPlan relation)
        {
            if (relation is CteScanPlan { Cte: var cte } && IsDeclaredWithin(cte.Outer) && seen.Add(cte))
            {
                Walk(cte.Plan);
            }
            else if (relation is RecursivePlan { Loop: var loop } && seen.Add(loop))
            {
                foreach (var body in loop.Relations)
                {
                    Walk(body.Body);
                }
            }
        }

        // By this query, or by a subquery of it: that one is decorrelated, so what its CTEs still read is read here. A plan
        // resolved ahead was under another scope of the same columns (AheadPlan).
        bool IsDeclaredWithin(OuterScope? outer)
        {
            for (; outer is not null; outer = outer.Parent)
            {
                if (outer.HasColumnsOf(scope))
                {
                    return true;
                }
            }

            return false;
        }

        Walk(plan);
        return result;
    }

    /// <summary>
    /// Walk every <see cref="ResolvedExpression"/> contained in
    /// <paramref name="plan"/>'s tree (predicates, projections, equi-keys,
    /// aggregate args, etc.) and invoke <paramref name="action"/> on each. A relation read by name, a table, a CTE or a
    /// relation of a loop, is handed to <paramref name="relation"/> instead. A node the plan reaches twice is walked once:
    /// <see cref="SingleRowGuard"/> shares the subquery it guards, so nested scalar subqueries have exponentially many
    /// paths to their innermost plan.
    /// </summary>
    private static void WalkResolvedExpressions(LogicalPlan plan, Action<ResolvedExpression> action, Action<LogicalPlan> relation) =>
        WalkResolvedExpressions(plan, action, relation, new HashSet<LogicalPlan>(ReferenceEqualityComparer.Instance));

    private static void WalkResolvedExpressions(
        LogicalPlan plan, Action<ResolvedExpression> action, Action<LogicalPlan> relation, HashSet<LogicalPlan> seen)
    {
        if (seen.Add(plan))
        {
            VisitNode(plan, action, child => WalkResolvedExpressions(child, action, relation, seen), relation);
        }
    }

    /// <summary>Calls <paramref name="expression"/> for each expression of the node <paramref name="plan"/>,
    /// <paramref name="child"/> for each plan it reads, and <paramref name="relation"/> for the node if it reads a
    /// relation by name: a table, a CTE, or a relation of a loop.</summary>
    private static void VisitNode(
        LogicalPlan plan, Action<ResolvedExpression> expression, Action<LogicalPlan> child, Action<LogicalPlan> relation)
    {
        switch (plan)
        {
            case FilterPlan f:
                expression(f.Predicate);
                child(f.Input);
                break;
            case ProjectPlan p:
                foreach (var it in p.Projections) expression(it.Expression);
                child(p.Input);
                break;
            case JoinPlan j:
                if (j.Residual is { } res) expression(res);
                child(j.Left);
                child(j.Right);
                break;
            case AsofJoinPlan aj:
                if (aj.LeftGate is { } gate) expression(gate);
                if (aj.Residual is { } asofResidual) expression(asofResidual);
                child(aj.Left);
                child(aj.Right);
                break;
            case AggregatePlan a:
                foreach (var k in a.GroupKeys) expression(k);
                foreach (var c in a.Aggregates)
                {
                    foreach (var arg in c.Expressions()) expression(arg);
                }

                child(a.Input);
                break;
            case DistinctPlan d:
                child(d.Input);
                break;
            case UnionAllPlan union:
                foreach (var b in union.Branches) child(b);
                break;
            case DifferencePlan diff:
                child(diff.Left);
                child(diff.Right);
                break;
            case ScalarSubqueryJoinPlan ss:
                child(ss.Input);
                foreach (var sq in ss.Subqueries) child(sq);
                break;
            case SemiJoinPlan sj:
                foreach (var k in sj.EquiKeys) expression(k.OuterKey);
                child(sj.Input);
                child(sj.Subquery);
                break;
            case CorrelatedScalarSubqueryJoinPlan cs:
                foreach (var k in cs.CorrelationKeys) expression(k.OuterKey);
                if (cs.EmptyValue is { } empty) expression(empty);
                if (cs.Value is { } value) expression(value);
                child(cs.Input);
                child(cs.Subquery);
                break;
            case UnnestPlan u:
                expression(u.List);
                child(u.Input);
                break;
            case ValuesPlan v:
                foreach (var e in v.Rows.SelectMany(static row => row)) expression(e);
                break;
            case TemporalFilterPlan tf:
                expression(tf.TimeKey);
                child(tf.Input);
                break;
            case TopKPlan tk:
                foreach (var k in tk.SortKeys) expression(k.Expression);
                child(tk.Input);
                break;
            case PartitionedTopKPlan pt:
                foreach (var k in pt.PartitionKeys) expression(k);
                foreach (var k in pt.SortKeys) expression(k.Expression);
                child(pt.Input);
                break;
            case PartitionedRankPlan pr:
                foreach (var k in pr.PartitionKeys) expression(k);
                foreach (var k in pr.SortKeys) expression(k.Expression);
                child(pr.Input);
                break;
            case WindowAggregatePlan wa:
                foreach (var k in wa.PartitionKeys) expression(k);
                if (wa.OrderKey is { } order) expression(order.Expression);
                foreach (var c in wa.Aggregates)
                {
                    foreach (var arg in c.Expressions()) expression(arg);
                }

                child(wa.Input);
                break;
            case WindowOffsetPlan wo:
                foreach (var k in wo.PartitionKeys) expression(k);
                foreach (var k in wo.OrderKeys) expression(k.Expression);
                foreach (var fn in wo.Functions) expression(fn.Value);

                child(wo.Input);
                break;
            case ScanPlan or CteScanPlan or RecursivePlan:
                relation(plan);
                break;
            default:
                // A node missing here hides a correlation from the decorrelator, and the reference
                // fails in the compiler instead (LIMIT did, before TopKPlan was listed).
                throw new InvalidOperationException($"internal: no expression walk for {plan.GetType().Name}");
        }
    }

    /// <summary><paramref name="e"/>, which must not read a column of an enclosing query: refused here, where the clause
    /// is known.</summary>
    private static ResolvedExpression WithoutOuterReads(ResolvedExpression e, OuterScope? outer, string where) =>
        ExpressionRewriter.CollectCorrelationIndices(e) is { Count: > 0 } reads
            ? throw OuterReadRefused(outer!, reads.Min(), where)
            : e;

    private static ResolveException OuterReadRefused(OuterScope outer, int index, string where) =>
        new($"a correlated subquery reads the outer column '{NameOf(outer, index)}' {where}, which is not supported");

    private static string NameOf(OuterScope outer, int index)
    {
        var column = outer.Columns[index];
        return ColumnQualifier.Show(column.Qualifier?.Reference, column.Name);
    }

    private static ResolvedExpression ResolveWithoutOuterReads(
        Expression e, Schema schema, OuterScope? outer, string where) =>
        WithoutOuterReads(ResolveScalarExpression(e, schema, null, outer), outer, where);

    /// <summary>The left of an IN whose subquery sees <paramref name="scope"/>. Over a query's groups, a name only its
    /// columns before them bind is an error here too and is not looked up further out.</summary>
    private static ResolvedExpression ResolveProbe(InSubqueryExpression isq, Schema schema, OuterScope scope) =>
        ResolveScalarExpression(
            isq.Probe, schema, null,
            scope.Ungrouped is null ? scope.Parent : new OuterScope(NoColumns, scope.Parent, scope.Ungrouped));

    /// <summary>
    /// Split a correlated subquery's WHERE, <paramref name="filter"/>, into the equalities that correlate it (outer
    /// column to the inner key it equals) and the conjuncts of its own. Null when <paramref name="subPlan"/> reads an
    /// outer column of <paramref name="scope"/> anywhere else, a CTE or a loop it reads included, or equates one twice.
    /// </summary>
    private static (Dictionary<int, ResolvedExpression> Keys, List<ResolvedExpression> Own)? SplitCorrelation(
        LogicalPlan subPlan, FilterPlan? filter, OuterScope scope)
    {
        var elsewhere = false;
        WalkResolvedExpressions(
            subPlan,
            e => elsewhere |= !ReferenceEquals(e, filter?.Predicate) && ExpressionRewriter.CollectCorrelationIndices(e).Count > 0,
            relation => elsewhere |= FindAllCorrelations(relation, scope).Count > 0);
        if (filter is null || elsewhere)
        {
            return null;
        }

        var keys = new Dictionary<int, ResolvedExpression>();
        var rest = new List<ResolvedExpression>();
        foreach (var c in ExpressionRewriter.SplitAnd(filter.Predicate))
        {
            if (ExpressionRewriter.CollectCorrelationIndices(c).Count == 0)
            {
                rest.Add(c);
            }
            else if (!TryMatchEquiCorrelation(c, out var outerIdx, out var innerKey) || !keys.TryAdd(outerIdx, innerKey))
            {
                return null;
            }
        }

        return (keys, rest);
    }

    /// <summary>
    /// The filter of a query's own WHERE at the top of <paramref name="plan"/>, or null. Hidden columns the WHERE
    /// needed are dropped by a projection above it (<see cref="ResolveSelect"/>), which keeps a prefix of the
    /// filter's columns: what reads the projection reads the filter as well.
    /// </summary>
    private static FilterPlan? OwnWhere(LogicalPlan plan) => plan switch
    {
        FilterPlan f => f,
        ProjectPlan { Input: FilterPlan f } drop when IsPrefix(drop) => f,
        _ => null,
    };

    private static bool IsPrefix(ProjectPlan p)
    {
        for (var i = 0; i < p.Projections.Count; i++)
        {
            if (p.Projections[i].Expression is not ResolvedColumn c || c.Index != i)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Locate the outermost <see cref="FilterPlan"/> in a sub-plan tree
    /// shaped like <c>Project(Filter(Input))</c> (the standard SELECT...
    /// WHERE shape after resolution). Returns the filter plus a callback that
    /// rebuilds the surrounding tree with a replacement child.
    /// </summary>
    private static (FilterPlan? Filter, Func<LogicalPlan, LogicalPlan> Rebuild) LocateOuterFilter(LogicalPlan plan)
    {
        switch (plan)
        {
            case FilterPlan f:
                return (f, replacement => replacement);
            case ProjectPlan p when OwnWhere(p.Input) is { } f2:
                return (f2, replacement => p with { Input = replacement });
            default:
                return (null, x => x);
        }
    }

    /// <summary>
    /// Walk an expression for <see cref="ExistsExpression"/> and
    /// <see cref="InSubqueryExpression"/> nodes — anywhere they appear in
    /// non-WHERE positions (SELECT / HAVING / nested boolean). Used by the
    /// non-WHERE subquery boolean pre-pass to lift each to a hidden
    /// match-count column on the running plan. (WHERE-conjunct uses are
    /// peeled off in the WHERE pre-pass before this walker runs and don't
    /// reach here.)
    /// </summary>
    private static void CollectNonWhereBooleanSubqueries(
        Expression expr,
        List<ExistsExpression> existsAcc,
        List<InSubqueryExpression> inAcc,
        IReadOnlyDictionary<Expression, ResolvedExpression>? bound = null)
    {
        if (bound?.ContainsKey(expr) == true)
        {
            return;
        }

        switch (expr)
        {
            case ExistsExpression e:
                existsAcc.Add(e);
                // Don't recurse into the subquery; it has its own scope and
                // is handled when the boolean is lifted.
                break;
            case InSubqueryExpression isq:
                inAcc.Add(isq);
                break;
            case BinaryExpression b:
                CollectNonWhereBooleanSubqueries(b.Left, existsAcc, inAcc, bound);
                CollectNonWhereBooleanSubqueries(b.Right, existsAcc, inAcc, bound);
                break;
            case UnaryExpression u:
                CollectNonWhereBooleanSubqueries(u.Operand, existsAcc, inAcc, bound);
                break;
            case IsNullExpression isn:
                CollectNonWhereBooleanSubqueries(isn.Operand, existsAcc, inAcc, bound);
                break;
            case CastExpression c:
                CollectNonWhereBooleanSubqueries(c.Operand, existsAcc, inAcc, bound);
                break;
            case FunctionCallExpression fn:
                foreach (var a in fn.Arguments)
                {
                    CollectNonWhereBooleanSubqueries(a, existsAcc, inAcc, bound);
                }

                break;
            case InListExpression il:
                CollectNonWhereBooleanSubqueries(il.Probe, existsAcc, inAcc, bound);
                foreach (var v in il.Values)
                {
                    CollectNonWhereBooleanSubqueries(v, existsAcc, inAcc, bound);
                }

                break;
            case CaseExpression ce:
                foreach (var w in ce.Whens)
                {
                    CollectNonWhereBooleanSubqueries(w.Condition, existsAcc, inAcc, bound);
                    CollectNonWhereBooleanSubqueries(w.Result, existsAcc, inAcc, bound);
                }

                if (ce.ElseResult is not null)
                {
                    CollectNonWhereBooleanSubqueries(ce.ElseResult, existsAcc, inAcc, bound);
                }

                break;
        }
    }

    /// <summary>
    /// Lift each <see cref="ExistsExpression"/> and
    /// <see cref="InSubqueryExpression"/> in non-WHERE positions to a
    /// hidden match-count column on <paramref name="plan"/>. Returns the
    /// augmented plan plus a binding map keyed by reference identity.
    /// </summary>
    /// <remarks>
    /// For each subquery: resolve in <paramref name="scope"/>, whose nearest level has the first columns of
    /// <paramref name="plan"/> (all but the hidden ones laid on them), decorrelate via
    /// <see cref="DecorrelateSubqueryPlan"/> (correlation cols projected at
    /// the front of the inner schema), apply an optional <c>probe = value</c>
    /// filter (for IN/NOT IN), and aggregate <c>COUNT(*)</c> grouped by the
    /// correlation columns. The resulting per-correlation-group count is
    /// layered via <see cref="CorrelatedScalarSubqueryJoinPlan"/> (when
    /// correlated) or <see cref="ScalarSubqueryJoinPlan"/> (uncorrelated).
    /// The bound expression is read as <c>COALESCE(count, 0) &gt; 0</c>;
    /// <c>NOT IN</c> /<c>NOT EXISTS</c> inverts via the binding's
    /// <c>IsNegated</c> flag at scalar-resolve time.
    /// </remarks>
    private (LogicalPlan Plan,
        IReadOnlyDictionary<ExistsExpression, BooleanSubqueryBinding> ExistsMap,
        IReadOnlyDictionary<InSubqueryExpression, BooleanSubqueryBinding> InMap)
        WrapWithNonWhereBooleanSubqueries(
            LogicalPlan plan,
            IReadOnlyDictionary<string, CteRef> cteScope,
            OuterScope scope,
            IReadOnlyList<ExistsExpression> existsExprs,
            IReadOnlyList<InSubqueryExpression> inExprs,
            bool liftUncorrelatedExists = true)
    {
        // Each subquery's domain is over the plan as it comes in: the counts layered on it add columns, no rows.
        var domainSource = plan;
        var existsMap = new Dictionary<ExistsExpression, BooleanSubqueryBinding>();
        var inMap = new Dictionary<InSubqueryExpression, BooleanSubqueryBinding>();
        if (existsExprs.Count == 0 && inExprs.Count == 0)
        {
            return (plan, existsMap, inMap);
        }

        plan = ReadTwice(
            plan, cteScope, scope,
            [.. existsExprs.Select(e => (e.Subquery.Query, false)), .. inExprs.Select(isq => (isq.Subquery.Query, false))]);
        var rows = plan;

        // Process EXISTS first, then IN.
        foreach (var e in existsExprs)
        {
            if (existsMap.ContainsKey(e)) { continue; }
            if (!liftUncorrelatedExists && ResolveAhead(e.Subquery.Query, cteScope, scope).Count == 0) { continue; }
            var subPlan = ResolveQuery(e.Subquery.Query, cteScope, scope);
            var (decorrelated, correlationKeys) = DecorrelateSubqueryPlan(subPlan, rows, scope);
            var delim = correlationKeys.Count == 0 ? DuckDbDelim.None : DuckDbDelimOf(plan, subPlan, scope, negated: false, markInProjection: true);
            plan = LayerBooleanSubqueryCount(plan, decorrelated, correlationKeys, probe: null, delim, out var bindingIdx);
            existsMap[e] = new BooleanSubqueryBinding(bindingIdx, IsNegated: false);
        }

        foreach (var isq in inExprs)
        {
            if (inMap.ContainsKey(isq)) { continue; }
            var probe = ResolveProbe(isq, plan.Schema, scope);

            // Decide the path by operand nullability. When neither the probe
            // nor the subquery column can be NULL, IN/NOT IN are two-valued and
            // the plain match-count comparison suffices (fast path). Otherwise
            // SQL three-valued logic can produce NULL, which a count comparison
            // can't express — layer the subquery's status and emit a CASE.
            var probeSub = ResolveQuery(isq.Subquery.Query, cteScope, scope);
            if (probeSub.Schema.Count != 1)
            {
                throw new ResolveException(
                    $"IN (subquery) requires exactly 1 subquery column; got {probeSub.Schema.Count}");
            }

            var nullable = probe.Type.Nullable || probeSub.Schema[0].Type.Nullable;
            var (decorrelated, correlationKeys) = DecorrelateSubqueryPlan(probeSub, rows, scope);
            var delim = correlationKeys.Count == 0
                ? DuckDbDelim.None
                : DuckDbDelimOf(plan, probeSub, scope, negated: false, markInProjection: true, isIn: true);
            plan = LayerBooleanSubqueryCount(plan, decorrelated, correlationKeys, probe, delim, out var matchIdx);
            if (!nullable)
            {
                inMap[isq] = new BooleanSubqueryBinding(matchIdx, isq.IsNegated);
                continue;
            }

            // Both read the one plan: the compiler builds its operators once.
            plan = LayerSubqueryStatus(plan, decorrelated, correlationKeys, out var status);
            inMap[isq] = new BooleanSubqueryBinding(matchIdx, isq.IsNegated)
            {
                NullableProbe = probe,
                StatusColumnIndex = status.Index,
            };
        }

        return (plan, existsMap, inMap);
    }

    /// <summary>
    /// Layer a per-correlation-group <c>COUNT(*)</c> of a decorrelated subquery as a hidden column on
    /// <paramref name="plan"/>. If <paramref name="probe"/> is non-null,
    /// the count only includes rows matching <c>value_col = probe</c>
    /// (i.e. IN-membership). Otherwise it counts all rows in the correlation
    /// group (i.e. EXISTS).
    /// </summary>
    private static LogicalPlan LayerBooleanSubqueryCount(
        LogicalPlan plan,
        LogicalPlan decorrelated,
        IReadOnlyList<SemiJoinEqui> correlationKeys,
        ResolvedExpression? probe,
        DuckDbDelim delim,
        out int countColIndex)
    {
        // Nullable operands are handled by the caller layering a status
        // column and emitting a full 3VL CASE; this method just
        // produces the per-(correlation,value)-group match count. NULL probe
        // keys and NULL subquery values never equi-join, so the match count
        // correctly excludes them (the CASE then resolves their 3VL outcome).

        // The correlation columns are at the front of the subquery, its value column (if any) at the back.
        // Build Aggregate(GroupBy=correlation_cols [+ value_col when IN],
        // CountStar). For IN, the probe joins to the value column on the
        // outer side via an additional equi-key — so the value column becomes
        // a synthetic "correlation" column from the join layer's perspective.
        var groupKeys = new List<ResolvedExpression>(correlationKeys.Count + 1);
        var groupKeyCols = new List<SchemaColumn>(correlationKeys.Count + 1);
        for (var i = 0; i < correlationKeys.Count; i++)
        {
            var k = correlationKeys[i];
            groupKeys.Add(new ResolvedColumn(k.InnerColumnIndex, k.Type));
            groupKeyCols.Add(new SchemaColumn("__b_corr_" + i, k.Type));
        }

        // For IN, append the value column as an extra group key.
        SqlType? probeCommonType = null;
        int valueGroupKeyIndex = -1;
        if (probe is not null)
        {
            var probeInnerIndex = decorrelated.Schema.Count - 1;
            var probeInnerType = decorrelated.Schema[probeInnerIndex].Type;
            probeCommonType = TypeInference.CommonComparableType(probe.Type, probeInnerType);
            ResolvedExpression valueGroupExpr = new ResolvedColumn(probeInnerIndex, probeInnerType);
            if (!SameTypeIgnoringNullable(probeInnerType, probeCommonType))
            {
                valueGroupExpr = new ResolvedCast(valueGroupExpr, probeCommonType);
            }

            valueGroupKeyIndex = groupKeys.Count;
            groupKeys.Add(valueGroupExpr);
            groupKeyCols.Add(new SchemaColumn("__b_val", probeCommonType));
        }

        var countType = new SqlBigintType(false);
        var aggregates = new List<AggregateCall>
        {
            new AggregateCall(AggregateKind.CountStar, Argument: null, countType),
        };

        var aggCols = new List<SchemaColumn>(groupKeyCols.Count + 1);
        aggCols.AddRange(groupKeyCols);
        aggCols.Add(new SchemaColumn("__b_count", countType));
        var countPlan = SignOfCount(new AggregatePlan(decorrelated, groupKeys, aggregates, new Schema(aggCols)));

        // Layer as a hidden column on plan.
        var hiddenColType = countType.WithNullable(true);
        var hiddenColName = $"$bcount{plan.Schema.Count}";
        var augmentedSchema = plan.Schema.Concat(
            new Schema([new SchemaColumn(hiddenColName, hiddenColType)]));
        countColIndex = plan.Schema.Count;

        // For IN: augment correlationKeys with the probe→value-column key.
        // For uncorrelated IN this means we still use CorrelatedScalarSubqueryJoinPlan
        // (with a single equi-key) — the outer probe drives the per-row lookup.
        if (probe is not null)
        {
            var augmentedKeys = new List<SemiJoinEqui>(correlationKeys.Count + 1);
            augmentedKeys.AddRange(correlationKeys);

            // Cast like the value above: keys of two types never match.
            augmentedKeys.Add(new SemiJoinEqui(MaybeCast(probe, probeCommonType!), valueGroupKeyIndex, probeCommonType!));

            var scalarIdx = countPlan.Schema.Count - 1;
            return new CorrelatedScalarSubqueryJoinPlan(
                plan, countPlan, augmentedKeys, scalarIdx, augmentedSchema)
            {
                DuckDbDelim = delim,
            };
        }

        // EXISTS path: only correlation keys (if any) drive the lookup.
        if (correlationKeys.Count > 0)
        {
            var scalarIdx = countPlan.Schema.Count - 1;
            return new CorrelatedScalarSubqueryJoinPlan(
                plan, countPlan, correlationKeys, scalarIdx, augmentedSchema)
            {
                DuckDbDelim = delim,
            };
        }

        return new ScalarSubqueryJoinPlan(
            plan, new List<LogicalPlan> { countPlan }, augmentedSchema);
    }

    /// <summary>
    /// <c>unnest(x)</c> in a select list (DuckDB): the relation unnested by it (an <see cref="UnnestPlan"/>),
    /// the call read as the element column wherever it stands. One unnest per SELECT.
    /// </summary>
    private static (LogicalPlan Plan, IReadOnlyDictionary<Expression, ResolvedExpression>? PreBound) WrapWithSelectUnnest(
        LogicalPlan plan,
        IReadOnlyList<SelectItem> items,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding> subqueryMap,
        OuterScope? outer)
    {
        var calls = items.OfType<ExpressionSelectItem>().SelectMany(i => FindUnnests(i.Expression)).Distinct().ToList();
        if (calls.Count == 0)
        {
            return (plan, preBound);
        }

        if (calls.Count > 1)
        {
            throw new ResolveException("one UNNEST per SELECT is supported");
        }

        if (calls[0].Arguments.Count != 1)
        {
            throw new ResolveException("UNNEST takes one list");
        }

        var list = ResolveScalarExpression(calls[0].Arguments[0], plan.Schema, subqueryMap, outer, preBound);
        var unnested = Unnest(plan, list, alias: null, "unnest");
        var bound = preBound is null ? new Dictionary<Expression, ResolvedExpression>() : new Dictionary<Expression, ResolvedExpression>(preBound);
        bound[calls[0]] = new ResolvedColumn(plan.Schema.Count, unnested.Schema[plan.Schema.Count].Type);
        return (unnested, bound);
    }

    /// <summary>The <c>unnest(…)</c> calls in an expression (not inside a subquery).</summary>
    private static List<FunctionCallExpression> FindUnnests(Expression expr)
    {
        var found = new List<FunctionCallExpression>();
        Visit(expr);
        return found;

        void Visit(Expression e)
        {
            switch (e)
            {
                case FunctionCallExpression { FunctionName: "unnest" } call:
                    found.Add(call);
                    break;
                case FunctionCallExpression fn:
                    foreach (var a in fn.Arguments)
                    {
                        Visit(a);
                    }

                    break;
                case BinaryExpression b:
                    Visit(b.Left);
                    Visit(b.Right);
                    break;
                case UnaryExpression u:
                    Visit(u.Operand);
                    break;
                case CastExpression c:
                    Visit(c.Operand);
                    break;
                case IsNullExpression n:
                    Visit(n.Operand);
                    break;
                case CaseExpression ce:
                    foreach (var w in ce.Whens)
                    {
                        Visit(w.Condition);
                        Visit(w.Result);
                    }

                    if (ce.ElseResult is not null)
                    {
                        Visit(ce.ElseResult);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Build a single AST-keyed substitution dictionary from the per-AST
    /// EXISTS / IN binding maps. <see cref="ResolveScalarExpression"/>
    /// consults this dictionary at the top of its dispatch to short-circuit
    /// bound nodes into their lifted column reference.
    /// </summary>
    private static IReadOnlyDictionary<Expression, ResolvedExpression>? BuildPreBoundFromBoolMaps(
        IReadOnlyDictionary<ExistsExpression, BooleanSubqueryBinding> existsMap,
        IReadOnlyDictionary<InSubqueryExpression, BooleanSubqueryBinding> inMap,
        IReadOnlyDictionary<Expression, ResolvedExpression>? bound = null)
    {
        if (existsMap.Count == 0 && inMap.Count == 0 && bound is not { Count: > 0 })
        {
            return null;
        }

        var d = new Dictionary<Expression, ResolvedExpression>();
        foreach (var (e, column) in bound ?? d)
        {
            d[e] = column;
        }

        foreach (var (e, bind) in existsMap)
        {
            d[e] = BuildBooleanSubqueryRef(bind);
        }

        foreach (var (isq, bind) in inMap)
        {
            d[isq] = BuildBooleanSubqueryRef(bind);
        }

        return d;
    }

    /// <summary>
    /// Build the resolved boolean that a bound non-WHERE EXISTS / IN node
    /// reads as. The two-valued fast path (EXISTS, NOT-NULL-operand IN) is
    /// <c>COALESCE(match, 0) &gt; 0</c> (or <c>= 0</c> when negated). The
    /// nullable-operand IN path emits the full SQL three-valued
    /// <c>CASE</c> — see <see cref="BuildNullableInSubqueryRef"/>.
    /// </summary>
    private static ResolvedExpression BuildBooleanSubqueryRef(BooleanSubqueryBinding bind)
    {
        if (bind.NullableProbe is not null)
        {
            return BuildNullableInSubqueryRef(bind);
        }

        var countNullable = new SqlBigintType(true);
        var countNotNull = new SqlBigintType(false);
        var boolNullable = new SqlBooleanType(true);
        var countCol = new ResolvedColumn(bind.CountColumnIndex, countNullable);
        var zero = new ResolvedLiteral(LiteralKind.Integer, 0L, countNotNull);
        var coalesced = new ResolvedFunctionCall(
            "coalesce",
            new List<ResolvedExpression> { countCol, zero },
            countNotNull);
        return new ResolvedBinary(
            bind.IsNegated ? BinaryOperator.Equal : BinaryOperator.Greater,
            coalesced, zero, boolNullable);
    }

    /// <summary>
    /// Build the full SQL three-valued <c>IN</c> result for a nullable-operand
    /// subquery in a non-WHERE position, as a <c>CASE</c> over the hidden
    /// match count and <see cref="SubqueryStatus"/> columns, then negate for
    /// <c>NOT IN</c>:
    /// <code>
    ///   CASE WHEN COALESCE(match, 0) > 0 THEN TRUE   -- a value equals the probe
    ///        WHEN COALESCE(status, 0) = 0 THEN FALSE -- empty subquery group
    ///        WHEN probe IS NULL          THEN NULL   -- NULL probe vs non-empty
    ///        WHEN COALESCE(status, 0) = 2 THEN NULL  -- no match, but a NULL value
    ///        ELSE FALSE END                          -- no match, no NULLs
    /// </code>
    /// <c>NOT IN</c> wraps this in <c>NOT(...)</c>; three-valued NOT maps
    /// TRUE→FALSE, FALSE→TRUE, NULL→NULL, which is exactly the SQL
    /// <c>NOT IN</c> truth table.
    /// </summary>
    private static ResolvedExpression BuildNullableInSubqueryRef(BooleanSubqueryBinding bind)
    {
        var boolNonNull = new SqlBooleanType(false);
        var boolNullable = new SqlBooleanType(true);

        ResolvedExpression trueLit = new ResolvedLiteral(LiteralKind.Boolean, true, boolNonNull);
        ResolvedExpression falseLit = new ResolvedLiteral(LiteralKind.Boolean, false, boolNonNull);
        ResolvedExpression nullLit = new ResolvedLiteral(LiteralKind.Null, null, boolNullable);

        var clauses = new List<ResolvedCaseClause>
        {
            new ResolvedCaseClause(Compare(bind.CountColumnIndex, BinaryOperator.Greater, 0), trueLit),
            new ResolvedCaseClause(Compare(bind.StatusColumnIndex, BinaryOperator.Equal, SubqueryStatus.Empty), falseLit),
            new ResolvedCaseClause(
                new ResolvedIsNull(bind.NullableProbe!, Negated: false, boolNonNull), nullLit),
            new ResolvedCaseClause(Compare(bind.StatusColumnIndex, BinaryOperator.Equal, SubqueryStatus.HasNulls), nullLit),
        };

        ResolvedExpression positive = new ResolvedCaseWhen(clauses, falseLit, boolNullable);
        return bind.IsNegated
            ? new ResolvedUnary(UnaryOperator.Not, positive, boolNullable)
            : positive;

        // COALESCE(column, 0) <op> value — a definite boolean over a nullable hidden column.
        static ResolvedExpression Compare(int columnIndex, BinaryOperator op, long value)
        {
            var column = new ResolvedColumn(columnIndex, new SqlBigintType(true));
            var coalesced = new ResolvedFunctionCall(
                "coalesce", new List<ResolvedExpression> { column, BigintLiteral(0) }, new SqlBigintType(false));
            return new ResolvedBinary(op, coalesced, BigintLiteral(value), new SqlBooleanType(false));
        }
    }

    /// <summary>
    /// Resolve each (distinct-by-AST) scalar subquery in <paramref name="subqueries"/>
    /// and append a hidden column per subquery to <paramref name="plan"/>'s
    /// schema via a <see cref="ScalarSubqueryJoinPlan"/>. Returns the wrapped
    /// plan and populates <paramref name="subqueryMap"/> so expression
    /// resolution can rewrite each <see cref="SubqueryExpression"/> to a
    /// <see cref="ResolvedColumn"/> pointing at the new hidden column.
    /// <paramref name="scope"/> is what the subqueries see, as in <see cref="WrapWithNonWhereBooleanSubqueries"/>.
    /// </summary>
    private LogicalPlan WrapWithScalarSubqueries(
        LogicalPlan plan,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope scope,
        IReadOnlyList<SubqueryExpression> subqueries,
        out IReadOnlyDictionary<SubqueryExpression, SubqueryBinding> subqueryMap)
    {
        var map = new Dictionary<SubqueryExpression, SubqueryBinding>();
        subqueryMap = map;
        if (subqueries.Count == 0)
        {
            return plan;
        }

        // Each correlated subquery's domain is over the plan as it comes in: the subqueries layered on it one by one
        // add columns, no rows, so a later one's domain does not hold the earlier ones' joins (it did, and the
        // optimizer's copies of the plan grew exponentially with the subqueries of one select list).
        plan = ReadTwice(plan, cteScope, scope, [.. subqueries.Select(sq => (sq.Query, true))]);
        var rows = plan;

        // Uncorrelated subqueries stay batched in a single
        // ScalarSubqueryJoinPlan (one hidden column per subquery, unit-key
        // LEFT JOIN — the existing path). Correlated subqueries each get
        // their own layered CorrelatedScalarSubqueryJoinPlan on top of the
        // running plan because every one has its own equi-key tuple.
        var uncorrelatedSubPlans = new List<LogicalPlan>();
        var uncorrelatedSubqueries = new List<SubqueryExpression>();

        foreach (var sq in subqueries)
        {
            // Dedup by structural AST equality. In practice two separate
            // parses of the same subquery text produce ASTs that compare
            // UNEQUAL because C# records embed their list-valued fields by
            // reference, so this only helps when the same SubqueryExpression
            // instance is referenced twice inside one expression tree.
            // Callers who need guaranteed sharing should use a CTE.
            // The uncorrelated ones enter the map only once all are known.
            if (map.ContainsKey(sq) || uncorrelatedSubqueries.Contains(sq))
            {
                continue;
            }

            var subPlan = ResolveQuery(sq.Query, cteScope, scope);
            if (subPlan.Schema.Count != 1)
            {
                throw new ResolveException(
                    $"scalar subquery must return exactly 1 column; got {subPlan.Schema.Count}");
            }

            if (DecorrelateScalarSubqueryPlan(subPlan, rows, scope) is not var (decorrelated, correlationKeys, scalarIdx, emptyValue, value))
            {
                uncorrelatedSubPlans.Add(SingleRowGuard.Wrap(new OuterReads(scope).Of(subPlan), []));
                uncorrelatedSubqueries.Add(sq);
                continue;
            }

            // Correlated scalar subquery, decorrelated to a multi-column
            // LEFT JOIN. Layer one CorrelatedScalarSubqueryJoinPlan per
            // correlated subquery on top of the running plan; the binding
            // points at the appended scalar column on this new layer.
            var scalarType = (value?.Type ?? decorrelated.Schema[scalarIdx].Type).WithNullable(true);
            var hiddenColIdx = plan.Schema.Count;
            var hiddenColName = $"$sub{hiddenColIdx}";
            var newSchema = plan.Schema.Concat(
                new Schema([new SchemaColumn(hiddenColName, scalarType)]));
            plan = new CorrelatedScalarSubqueryJoinPlan(
                plan, decorrelated, correlationKeys, scalarIdx, newSchema, emptyValue, value)
            {
                DuckDbDelim = DuckDbDelimOf(
                    plan, subPlan, scope, negated: false, countValued: emptyValue is not (null or ResolvedLiteral { Kind: LiteralKind.Null })),
            };
            map[sq] = new SubqueryBinding(hiddenColIdx, scalarType);
        }

        if (uncorrelatedSubPlans.Count > 0)
        {
            var newCols = new List<SchemaColumn>(plan.Schema.Columns);
            for (var i = 0; i < uncorrelatedSubPlans.Count; i++)
            {
                var sq = uncorrelatedSubqueries[i];
                var subPlan = uncorrelatedSubPlans[i];
                var resultType = subPlan.Schema[0].Type.WithNullable(true);
                var colIdx = plan.Schema.Count + i;
                map[sq] = new SubqueryBinding(colIdx, resultType);
                newCols.Add(new SchemaColumn($"$sub{colIdx}", resultType));
            }

            plan = new ScalarSubqueryJoinPlan(plan, uncorrelatedSubPlans, new Schema(newCols));
        }

        return plan;
    }

    /// <summary><see cref="ScalarPredicatePushdown"/> for a filter: <paramref name="joined"/> is
    /// <paramref name="input"/> after <see cref="WrapWithScalarSubqueries"/>.</summary>
    private static (LogicalPlan Joined, ResolvedExpression Predicate) PushScalarPredicates(
        LogicalPlan input, LogicalPlan joined, ResolvedExpression predicate)
    {
        var (plan, readers) = ScalarPredicatePushdown.Apply(input, joined, [predicate]);
        return (plan, readers[0]);
    }

    /// <summary>The same for a select list.</summary>
    private static (LogicalPlan Joined, List<ProjectionItem> Items) PushScalarPredicates(
        LogicalPlan input, LogicalPlan joined, List<ProjectionItem> items)
    {
        var (plan, readers) = ScalarPredicatePushdown.Apply(input, joined, items.Select(i => i.Expression).ToList());
        return (plan, items.Select((item, i) => item with { Expression = readers[i] }).ToList());
    }

    // ---------- Aggregate collection (pre-walk) ----------

    private static void CollectAggregatesInto(
        Expression expr,
        Schema preSchema,
        IReadOnlyList<(Expression Ast, int OutputIndex)> groupKeys,
        List<AggregateCall> aggregates,
        Dictionary<AggregateKey, int> aggIndex,
        int aggStart,
        OuterScope? outer,
        RowSubqueries perRow)
    {
        // Match against GROUP BY keys first so `foo(g)` where g is grouped
        // doesn't recurse looking for aggregates inside a group-key column.
        for (var i = 0; i < groupKeys.Count; i++)
        {
            if (AstEqual(groupKeys[i].Ast, expr))
            {
                return;
            }
        }

        switch (expr)
        {
            case FunctionCallExpression call when IsAggregateName(call.FunctionName, call.IsStar):
                {
                    var resolved = ResolveAggregateCall(call, preSchema, outer, perRow);
                    var key = new AggregateKey(resolved);
                    if (!aggIndex.TryGetValue(key, out var index))
                    {
                        aggIndex[key] = index = aggregates.Count;
                        aggregates.Add(resolved);
                    }

                    perRow.Bind(call, new ResolvedColumn(aggStart + index, resolved.ResultType));
                }

                break;
            case FunctionCallExpression fn:
                foreach (var a in fn.Arguments)
                {
                    CollectAggregatesInto(a, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                }

                break;
            case LambdaExpression l:
                // An aggregate in a lambda's body is the query's (its arguments read no parameter: LambdaScope).
                CollectAggregatesInto(l.Body, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                break;
            case BinaryExpression b:
                CollectAggregatesInto(b.Left, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                CollectAggregatesInto(b.Right, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                break;
            case UnaryExpression u:
                CollectAggregatesInto(u.Operand, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                break;
            case IsNullExpression isn:
                CollectAggregatesInto(isn.Operand, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                break;
            case CastExpression c:
                CollectAggregatesInto(c.Operand, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                break;
            case InListExpression il:
                CollectAggregatesInto(il.Probe, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                foreach (var v in il.Values)
                {
                    CollectAggregatesInto(v, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                }

                break;
            case CaseExpression ce:
                foreach (var w in ce.Whens)
                {
                    CollectAggregatesInto(w.Condition, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                    CollectAggregatesInto(w.Result, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                }

                if (ce.ElseResult is not null)
                {
                    CollectAggregatesInto(ce.ElseResult, preSchema, groupKeys, aggregates, aggIndex, aggStart, outer, perRow);
                }

                break;
            case ExistsExpression:
                // EXISTS's inner subquery lives in its own scope; its
                // aggregates don't roll up to the outer SELECT.
                break;
            // Literals, column refs, subqueries contribute no aggregates here.
        }
    }

    // ---------- Scalar expression resolution ----------

    private static ResolvedExpression ResolveScalarExpression(
        Expression expr,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap = null,
        OuterScope? outer = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null)
    {
        if (preBound is not null && preBound.TryGetValue(expr, out var pre))
        {
            return pre;
        }

        return expr switch
        {
            LiteralExpression lit => ResolveLiteral(lit),
            ColumnReference cr => ResolveColumn(cr, schema, outer),
            LambdaParameterReference p => LambdaScope.Resolve(p.Name),
            LambdaExpression => throw new ResolveException(InvalidLambda),
            UnaryExpression un => ResolveUnary(un, schema, subqueryMap, outer, preBound),
            BinaryExpression bin => ResolveBinary(bin, schema, subqueryMap, outer, preBound),
            IsNullExpression isn => ResolveIsNull(isn, schema, subqueryMap, outer, preBound),
            CastExpression cast => ResolveCast(cast, schema, subqueryMap, outer, preBound),
            FunctionCallExpression fn when !IsAggregateName(fn.FunctionName, fn.IsStar) => ResolveScalarFunction(fn, schema, subqueryMap, outer, preBound),
            FunctionCallExpression fn => throw new ResolveException(
                $"aggregate function '{fn.FunctionName}' is not allowed here"),
            SubqueryExpression sq => ResolveSubqueryReference(sq, subqueryMap),
            InListExpression il => ResolveInList(il, schema, subqueryMap, outer, preBound),
            CaseExpression ce => ResolveCaseWhen(ce, schema, subqueryMap, outer, preBound),
            InSubqueryExpression => throw new ResolveException("IN (subquery) " + SubqueryNotHere),
            ExistsExpression e => ResolveExistsAsScalar(e, schema, subqueryMap),
            NowExpression { Function: NowFunction.CurrentTime } => throw new ResolveException(
                "CURRENT_TIME is cyclic (it wraps every midnight) and so is not monotone; it has no " +
                "sound advancing-clock semantics and is not supported. Use CURRENT_TIMESTAMP for an " +
                "absolute-time value."),
            NowExpression now => throw new ResolveException(
                $"{NowDisplay(now)} is only allowed inside a temporal-filter predicate in WHERE " +
                "(a comparison of a TIMESTAMP — or, for CURRENT_DATE, a DATE — expression against it, " +
                "optionally shifted by a constant day-time INTERVAL, e.g. WHERE ts > NOW() - " +
                "INTERVAL '1' HOUR). It is not a general scalar function."),
            _ => throw new ResolveException($"unsupported expression: {expr.GetType().Name}"),
        };
    }

    /// <summary>
    /// An uncorrelated <see cref="ExistsExpression"/> below the top-level AND of a WHERE, read as
    /// <c>COALESCE((SELECT SIGN(COUNT(*)) FROM (sq)), 0) &gt; 0</c>: the count is one row that
    /// <see cref="WrapWithScalarSubqueries"/> laid. A correlated one, and any outside WHERE, is bound
    /// to its match count before this is reached (<see cref="WrapWithNonWhereBooleanSubqueries"/>).
    /// </summary>
    private static ResolvedExpression ResolveExistsAsScalar(
        ExistsExpression e,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap)
    {
        var desugared = BuildExistsCoalesceDesugar(e.CountSubquery);
        return ResolveScalarExpression(desugared, schema, subqueryMap, outer: null);
    }

    private static ResolvedExpression ResolveInList(
        InListExpression il,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap,
        OuterScope? outer = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null) =>
        ResolveInList(il, e => ResolveScalarExpression(e, schema, subqueryMap, outer, preBound));

    /// <summary>An IN list whose probe and values resolve with <paramref name="resolve"/>: over a row, or
    /// over a group's keys and aggregates (<c>COUNT(*) IN (1, 2)</c>).</summary>
    private static ResolvedExpression ResolveInList(InListExpression il, Func<Expression, ResolvedExpression> resolve)
    {
        if (il.Values.Count == 0)
        {
            throw new ResolveException("IN (...) requires at least one value");
        }

        var probe = resolve(il.Probe);
        var values = new List<ResolvedExpression>(il.Values.Count);
        foreach (var v in il.Values)
        {
            values.Add(resolve(v));
        }

        // Fold a common comparable type across probe and every value, then
        // cast each side to it — same shape as a chain of binary equalities
        // (under DuckDB's dialect text beside a number takes the number's type,
        // as DuckDB folds an IN list's with its equality rule, TryBindComparison).
        // Mismatched types fall out of CommonComparableType with a clear error.
        var common = probe.Type;
        foreach (var v in values)
        {
            common = TypeInference.EqualityComparableType(common, v.Type);
        }

        probe = MaybeCast(probe, common);
        for (var i = 0; i < values.Count; i++)
        {
            values[i] = MaybeCast(values[i], common);
        }

        // Result is BOOLEAN; nullable iff probe or any value is nullable
        // (NULL probe → NULL result; non-match with NULL among values → NULL).
        var nullable = probe.Type.Nullable;
        foreach (var v in values)
        {
            nullable |= v.Type.Nullable;
        }

        return new ResolvedInList(probe, values, il.IsNegated, new SqlBooleanType(nullable));
    }

    private static ResolvedExpression ResolveCaseWhen(
        CaseExpression ce,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap,
        OuterScope? outer = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null) =>
        ResolveCaseWhen(ce, e => ResolveScalarExpression(e, schema, subqueryMap, outer, preBound));

    /// <summary>A CASE whose conditions and results resolve with <paramref name="resolve"/>: over a row, or
    /// over a group's keys and aggregates (<c>CASE WHEN COUNT(*) &gt; 1 THEN MAX(x) END</c>).</summary>
    private static ResolvedExpression ResolveCaseWhen(CaseExpression ce, Func<Expression, ResolvedExpression> resolve)
    {
        if (ce.Whens.Count == 0)
        {
            throw new ResolveException("CASE requires at least one WHEN branch");
        }

        // Resolve every condition (must be BOOLEAN) and every result. Fold a
        // common result type across all THEN branches and the ELSE — same
        // unification used for UNION branches and COALESCE.
        var conditions = new List<ResolvedExpression>(ce.Whens.Count);
        var results = new List<ResolvedExpression>(ce.Whens.Count);
        foreach (var clause in ce.Whens)
        {
            var cond = resolve(clause.Condition);
            if (cond.Type is not SqlBooleanType)
            {
                throw new ResolveException(
                    $"CASE WHEN condition must be BOOLEAN, got {cond.Type.Display}");
            }

            conditions.Add(cond);
            results.Add(resolve(clause.Result));
        }

        ResolvedExpression? elseResult = ce.ElseResult is null ? null : resolve(ce.ElseResult);

        // A common type takes its first value's STRUCT field names. DuckDB's binder folds a CASE's from the ELSE, then
        // each WHEN in order, so under its dialect the ELSE's names win (the first WHEN's without one, or with an
        // untyped NULL there); the other dialects fold from the first WHEN.
        IReadOnlyList<ResolvedExpression> folded = elseResult is null ? results
            : SqlDialectMode.IsDuckDb ? [elseResult, .. results]
            : [.. results, elseResult];
        var common = folded[0].Type;
        for (var i = 1; i < folded.Count; i++)
        {
            common = TypeInference.CommonComparableType(common, folded[i].Type);
        }

        // DuckDB's common type of DECIMALs, which may cut the scale (DuckDbCommonType).
        var values = results.Zip(ce.Whens.Select(w => w.Result));
        if (DuckDbCommonType(elseResult is null ? values : values.Append((elseResult, ce.ElseResult!)), common) is { } duckDb)
        {
            common = duckDb;
        }

        // Result is nullable if any branch is nullable (CommonComparableType
        // already ORs that in) OR if there's no ELSE (unmatched → NULL).
        common = common.WithNullable(common.Nullable || elseResult is null);

        var clauses = new List<ResolvedCaseClause>(ce.Whens.Count);
        for (var i = 0; i < conditions.Count; i++)
        {
            clauses.Add(new ResolvedCaseClause(conditions[i], MaybeCast(results[i], common)));
        }

        var resolvedElse = elseResult is null ? null : MaybeCast(elseResult, common);
        return new ResolvedCaseWhen(clauses, resolvedElse, common);
    }

    private const string SubqueryNotHere =
        "is not supported here; it may stand in WHERE, SELECT, HAVING, a GROUP BY key and an aggregate's argument, "
        + "of a query without a window function";

    private static ResolvedExpression ResolveSubqueryReference(
        SubqueryExpression sq,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap)
    {
        if (subqueryMap is null || !subqueryMap.TryGetValue(sq, out var binding))
        {
            throw new ResolveException("a scalar subquery " + SubqueryNotHere);
        }

        return new ResolvedColumn(binding.ColumnIndex, binding.Type);
    }

    private static ResolvedExpression ResolveLiteral(LiteralExpression lit) => lit.Kind switch
    {
        // Integer literals narrow to the smallest numeric SQL type that fits.
        // The lexer gives us long (or decimal for out-of-range); the compiler
        // unboxes by CLR type at runtime, so the stored value's CLR type must
        // match the resolved SQL type.
        LiteralKind.Integer => NarrowIntegerLiteral((long)lit.Value!),
        LiteralKind.Decimal when lit.IntegerText => IntegerPastBigint((Decimal128)lit.Value!),
        LiteralKind.Decimal => new ResolvedLiteral(lit.Kind, lit.Value,
            new SqlDecimalType(38, lit.DecimalScale, false)),
        LiteralKind.Float => new ResolvedLiteral(lit.Kind, lit.Value, new SqlDoubleType(false)),
        LiteralKind.String => new ResolvedLiteral(lit.Kind,
            Utf8String.Of((string)lit.Value!),
            new SqlVarcharType(null, false)),
        LiteralKind.Boolean => new ResolvedLiteral(lit.Kind, lit.Value, new SqlBooleanType(false)),
        // Bare NULL is untyped ("unknown") — it adopts a context type at the
        // first unification / CAST, and only defaults if it never gets one.
        LiteralKind.Null => new ResolvedLiteral(lit.Kind, null, SqlNullType.Instance),
        _ => throw new ResolveException($"unknown literal kind {lit.Kind}"),
    };

    /// <summary>
    /// An integer literal past BIGINT: a HUGEINT under <see cref="SqlDialect.DuckDb"/>, as in DuckDB 2.0.1 (decided
    /// with the user on 2026-12-19); in the other dialects a DECIMAL(38, 0), as before, which holds 38 digits.
    /// </summary>
    private static ResolvedLiteral IntegerPastBigint(Decimal128 value)
    {
        if (SqlDialectMode.IsDuckDb)
        {
            return new ResolvedLiteral(LiteralKind.Integer, value.Mantissa, new SqlHugeintType(false));
        }

        if (!IngestValidation.FitsPrecision(value.Mantissa, 38))
        {
            throw new ResolveException($"integer literal {value.Mantissa} does not fit DECIMAL(38, 0) (it is a HUGEINT under the DuckDB dialect)");
        }

        return new ResolvedLiteral(LiteralKind.Decimal, value, new SqlDecimalType(38, 0, false));
    }

    /// <summary>
    /// Minus signs before an integer literal, as DuckDB reads them: part of the literal, in any number and with
    /// parentheses between them, the literal typed by its signed value. Only values past the INTEGER range change
    /// type that way, and only under <see cref="SqlDialect.DuckDb"/>, where a literal past BIGINT is a HUGEINT:
    /// <c>-9223372036854775808</c> is a BIGINT, <c>-(-9223372036854775808)</c> and
    /// <c>-9223372036854775809</c> HUGEINTs. A plus sign between them stops the folding, as in DuckDB
    /// (<see cref="LiteralExpression.AfterPlus"/>). Null when <paramref name="ast"/> negated is not such a literal
    /// of a type that changes: the negation stays a negation.
    /// </summary>
    private static ResolvedExpression? NegatedLiteral(Expression ast, ResolvedExpression operand)
    {
        if (ast is not (LiteralExpression { AfterPlus: false } or UnaryExpression { Operator: UnaryOperator.Negate }))
        {
            return null;
        }

        Int128 value;
        switch (operand)
        {
            case ResolvedLiteral { Type: SqlHugeintType, Value: Int128 h }:
                value = h;
                break;
            case ResolvedLiteral { Type: SqlBigintType, Value: long.MinValue }:
                value = long.MinValue;
                break;
            default:
                return null;
        }

        var negated = -value;
        return negated >= long.MinValue && negated <= long.MaxValue
            ? new ResolvedLiteral(LiteralKind.Integer, (long)negated, new SqlBigintType(false))
            : new ResolvedLiteral(LiteralKind.Integer, negated, new SqlHugeintType(false));
    }

    private static ResolvedLiteral NarrowIntegerLiteral(long v)
    {
        if (v >= int.MinValue && v <= int.MaxValue)
        {
            return new ResolvedLiteral(LiteralKind.Integer, (int)v, new SqlIntegerType(false));
        }

        return new ResolvedLiteral(LiteralKind.Integer, v, new SqlBigintType(false));
    }

    private static ResolvedExpression ResolveColumn(
        ColumnReference cr, Schema schema, OuterScope? outer = null)
    {
        // The query's own columns, then each level out, the nearest first: at each level a column, then a
        // field of a STRUCT column (a nearer name hides a farther one, as in SQL).
        var idx = schema.TryResolve(cr.Qualifier, cr.Name);
        if (idx >= 0)
        {
            return new ResolvedColumn(idx, schema[idx].Type);
        }

        // A field of a STRUCT column: `s.a` (the qualifier is the column) or `t.s.a`.
        if (TryStructField(cr, schema, i => new ResolvedColumn(i, schema[i].Type)) is { } field)
        {
            return field;
        }

        // In a lambda's body, a field of the STRUCT parameter the qualifier names: after the query's own columns and
        // before an enclosing query's, as DuckDB reads it (docs/design-lambdas.md). A column of the query's own named as
        // the qualifier still wins, and fails below if it has no such field.
        if (!NamesAColumn(cr, schema) && LambdaScope.TryField(cr) is { } parameterField)
        {
            return parameterField;
        }

        if (ResolveOuterColumn(cr, outer) is { } outerColumn)
        {
            return outerColumn;
        }

        // A parameter that is no STRUCT, named by a dotted name nothing else answers to: DuckDB's error.
        if (!NamesAColumn(cr, schema))
        {
            _ = LambdaScope.TryField(cr, strict: true);
        }

        // `FROM l asof JOIN r` is an ASOF join, where `asof` named l before ASOF joins came: say how to name it.
        if (cr.Qualifier == "asof" && schema.TryResolve(cr.Qualifier, cr.Name) < 0)
        {
            throw new ResolveException(
                $"unknown column 'asof.{cr.Name}': ASOF before JOIN starts an ASOF join; to name a table asof, write AS asof");
        }

        // Re-call the throwing form on the local schema so the error message
        // matches what callers see today (column-not-found pointing at the
        // local scope, not the outer scope).
        schema.Resolve(cr.Qualifier, cr.Name);
        throw new InvalidOperationException("unreachable");
    }

    /// <summary>
    /// Whether <paramref name="cr"/> names a column of <paramref name="schema"/>: as written, as a STRUCT column and
    /// its fields, or by its qualifier alone (a column named as a lambda's parameter hides the parameter's fields, as in
    /// DuckDB). An ambiguous name names one.
    /// </summary>
    private static bool NamesAColumn(ColumnReference cr, Schema schema)
    {
        try
        {
            return schema.TryResolve(cr.Qualifier, cr.Name) >= 0
                || TryStructField(cr, schema, i => new ResolvedColumn(i, schema[i].Type)) is not null
                || (cr.Qualifier is not null && schema.TryResolve(null, cr.Qualifier) >= 0);
        }
        catch (ResolveException)
        {
            return true;
        }
    }

    /// <summary>
    /// A dotted name that names no column, read as a STRUCT column and a path of fields, as DuckDB
    /// reads it: <c>s.a.b</c> (the parser's qualifier <c>s</c>, name <c>a.b</c>) is the field <c>b</c> of
    /// the field <c>a</c> of the column <c>s</c>; failing that, <c>t.s.a</c> is the column <c>s</c> of
    /// <c>t</c> and its field <c>a</c>. Null when neither names a STRUCT column of <paramref name="schema"/>;
    /// <paramref name="column"/> reads the column at an index of it.
    /// </summary>
    private static ResolvedExpression? TryStructField(ColumnReference cr, Schema schema, Func<int, ResolvedExpression> column)
    {
        if (cr.Qualifier is null)
        {
            return null;
        }

        var path = cr.Name.Split('.');
        var start = schema.TryResolve(null, cr.Qualifier) is var bare and >= 0 && schema[bare].Type is SqlStructType
            ? (Index: bare, Path: path)
            : path.Length > 1 && schema.TryResolve(cr.Qualifier, path[0]) is var qualified and >= 0 && schema[qualified].Type is SqlStructType
                ? (Index: qualified, Path: path[1..])
                : (Index: -1, Path: path);
        if (start.Index < 0)
        {
            return null;
        }

        var value = column(start.Index);
        foreach (var name in start.Path)
        {
            value = DbspNet.Sql.Expressions.StructValues.Access(value, name);
        }

        return value;
    }

    /// <summary>
    /// The column of an enclosing query a name means that the query itself does not bind, or null. Level by
    /// level, the nearest first: a nearer name hides a farther one, as in SQL. At each level a column, then a field of a
    /// STRUCT column.
    /// </summary>
    private static ResolvedExpression? ResolveOuterColumn(ColumnReference cr, OuterScope? outer)
    {
        foreach (var (start, level) in outer?.Levels() ?? [])
        {
            var index = level.Local.TryResolve(cr.Qualifier, cr.Name);
            if (index >= 0)
            {
                return new ResolvedCorrelationRef(start + index, level.Local[index].Type);
            }

            if (TryStructField(cr, level.Local, i => new ResolvedCorrelationRef(start + i, level.Local[i].Type)) is { } field)
            {
                return field;
            }

            // A column of an aggregating query that is neither a group key nor an aggregate: still that
            // query's name, so it hides any farther out, and an error.
            if (level.Ungrouped is { } ungrouped
                && (ungrouped.TryResolve(cr.Qualifier, cr.Name) >= 0
                    || TryStructField(cr, ungrouped, i => new ResolvedColumn(i, ungrouped[i].Type)) is not null))
            {
                throw new ResolveException(
                    $"column '{ColumnQualifier.Show(cr.Qualifier, cr.Name)}' must appear in GROUP BY or in an aggregate");
            }
        }

        return null;
    }

    private static ResolvedExpression ResolveUnary(
        UnaryExpression un,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap,
        OuterScope? outer = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null)
    {
        var operand = ResolveScalarExpression(un.Operand, schema, subqueryMap, outer, preBound);
        if (un.Operator == UnaryOperator.Not)
        {
            if (!TypeInference.IsBoolean(operand.Type))
            {
                throw new ResolveException("NOT requires a BOOLEAN operand");
            }

            return new ResolvedUnary(un.Operator, operand, operand.Type);
        }

        // Negate
        operand = AsDuckDbBigint(operand);
        if (!TypeInference.IsNumeric(operand.Type))
        {
            throw new ResolveException("unary - requires a numeric operand");
        }

        return NegatedLiteral(un.Operand, operand) ?? new ResolvedUnary(un.Operator, operand, operand.Type);
    }

    private static ResolvedExpression ResolveBinary(
        BinaryExpression bin,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap,
        OuterScope? outer = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null)
    {
        var left = ResolveScalarExpression(bin.Left, schema, subqueryMap, outer, preBound);
        var right = ResolveScalarExpression(bin.Right, schema, subqueryMap, outer, preBound);
        switch (bin.Operator)
        {
            case BinaryOperator.Add:
            case BinaryOperator.Subtract:
            case BinaryOperator.Multiply:
            case BinaryOperator.Divide:
            case BinaryOperator.IntegerDivide:
            case BinaryOperator.Modulo:
                return ResolveArithmetic(bin.Operator, left, right, bin);
            case BinaryOperator.Equal:
            case BinaryOperator.NotEqual:
            case BinaryOperator.Less:
            case BinaryOperator.LessEqual:
            case BinaryOperator.Greater:
            case BinaryOperator.GreaterEqual:
                var commonType = ComparisonType(bin.Operator, left, right);
                left = Coerce(left, commonType);
                right = Coerce(right, commonType);
                return new ResolvedBinary(bin.Operator, left, right,
                    new SqlBooleanType(left.Type.Nullable || right.Type.Nullable)) { DuckDbBetween = bin.Between };
            case BinaryOperator.And:
            case BinaryOperator.Or:
                (left, right) = (AsDuckDbBoolean(left), AsDuckDbBoolean(right));
                if (!TypeInference.IsBoolean(left.Type) || !TypeInference.IsBoolean(right.Type))
                {
                    throw new ResolveException($"{bin.Operator} requires BOOLEAN operands");
                }

                return new ResolvedBinary(bin.Operator, left, right,
                    new SqlBooleanType(left.Type.Nullable || right.Type.Nullable));
            default:
                throw new ResolveException($"unknown binary operator {bin.Operator}");
        }
    }

    /// <summary>
    /// The type a comparison compares in. Two untyped NULLs (NULL &lt;&gt; NULL, or NULL BETWEEN NULL AND x)
    /// give it none, and the comparison is NULL whatever it is: PostgreSQL resolves unknown against
    /// unknown as text, and so do we, so that the comparison has a compile path. Over a row and over a
    /// group's aggregates alike. Under <see cref="SqlDialect.DuckDb"/> text beside a number compares as the
    /// number where DuckDB 2.0.1 casts it (2026-12-22): in an equality (<see cref="TypeInference.EqualityComparableType"/>),
    /// and in an order where the text is a string literal (<see cref="TypeInference.TextLiteralAsNumber"/>).
    /// </summary>
    private static SqlType ComparisonType(BinaryOperator op, ResolvedExpression left, ResolvedExpression right)
    {
        var common = op is BinaryOperator.Equal or BinaryOperator.NotEqual
            ? TypeInference.EqualityComparableType(left.Type, right.Type)
            : TypeInference.TextLiteralAsNumber(left.Type, IsTextLiteral(left), right.Type, IsTextLiteral(right))
                ?? TypeInference.CommonComparableType(left.Type, right.Type);
        return common is SqlNullType ? new SqlVarcharType(null, true) : common;
    }

    /// <summary>A string literal as written, which DuckDB binds as its STRING_LITERAL.</summary>
    private static bool IsTextLiteral(ResolvedExpression e) => e is ResolvedLiteral { Kind: LiteralKind.String };

    private static ResolvedExpression MaybeCast(ResolvedExpression e, SqlType target)
    {
        // An untyped/typed null literal becomes a typed null of the target — a
        // ResolvedCast over SqlNullType would have no valid compile path.
        if (e is ResolvedLiteral { Kind: LiteralKind.Null })
        {
            return new ResolvedLiteral(LiteralKind.Null, null, target.WithNullable(true));
        }

        if (SameTypeIgnoringNullable(e.Type, target))
        {
            return e;
        }

        return new ResolvedCast(e, target);
    }

    /// <summary>An untyped NULL as a NULL BIGINT under <see cref="SqlDialect.DuckDb"/>, as DuckDB binds one in <c>SUM</c>,
    /// <c>AVG</c>, <c>ABS</c> and a unary minus (a HUGEINT, a DOUBLE, a BIGINT and a BIGINT NULL, 2026-12-21); anything
    /// else as it is.</summary>
    private static ResolvedExpression AsDuckDbBigint(ResolvedExpression e) =>
        SqlDialectMode.IsDuckDb && e.Type is SqlNullType ? new ResolvedLiteral(LiteralKind.Null, null, new SqlBigintType(true)) : e;

    /// <summary>
    /// Under <see cref="SqlDialect.DuckDb"/>, an untyped NULL among <paramref name="args"/> of a call of <paramref name="name"/>
    /// taken as DuckDB binds it, so the call gives NULL as DuckDB's does (2026-12-21): of <c>left</c> and <c>right</c> a
    /// VARCHAR and a BIGINT, of <c>instr</c>, <c>strpos</c> and <c>position</c> two VARCHARs (each typed in
    /// <paramref name="args"/>); <c>ROUND</c>'s value a BIGINT, and a NULL precision the NULL ROUND gives, which is the
    /// returned value: of the value's type, of no type for a DECIMAL, whose ROUND DuckDB folds when it binds
    /// (<c>ROUND(2.5, NULL)</c>'s type is DuckDB's <c>"NULL"</c>). Null where the call is resolved as written.
    /// </summary>
    private static ResolvedExpression? DuckDbUntypedNullArguments(string name, List<ResolvedExpression> args)
    {
        static ResolvedExpression Typed(ResolvedExpression e, SqlType type) =>
            e.Type is SqlNullType ? new ResolvedLiteral(LiteralKind.Null, null, type) : e;

        switch (name)
        {
            case "left" or "right" when args.Count == 2:
                args[0] = Typed(args[0], new SqlVarcharType(null, true));
                args[1] = Typed(args[1], new SqlBigintType(true));
                return null;
            case "instr" or "strpos" or "position" when args.Count == 2:
                args[0] = Typed(args[0], new SqlVarcharType(null, true));
                args[1] = Typed(args[1], new SqlVarcharType(null, true));
                return null;
            case "round" when args.Count is 1 or 2:
                args[0] = AsDuckDbBigint(args[0]);
                if (args is not [var value, { Type: SqlNullType }])
                {
                    return null;
                }

                BuiltinScalarFunctions.RequireNumeric(name, value);
                return new ResolvedLiteral(LiteralKind.Null, null, value.Type is SqlDecimalType ? SqlNullType.Instance : value.Type.WithNullable(true));
            default:
                return null;
        }
    }

    /// <summary>An untyped NULL as a NULL BOOLEAN under <see cref="SqlDialect.DuckDb"/>, as DuckDB binds one in AND and
    /// OR (<c>x &gt; 0 OR NULL</c>, 2026-12-21); anything else as it is.</summary>
    private static ResolvedExpression AsDuckDbBoolean(ResolvedExpression e) =>
        SqlDialectMode.IsDuckDb && e.Type is SqlNullType ? new ResolvedLiteral(LiteralKind.Null, null, new SqlBooleanType(true)) : e;

    /// <summary><see cref="MaybeCast"/> of a comparison's operand to the comparison's type, a cast it adds marked
    /// <see cref="ResolvedCast.Coercion"/>.</summary>
    private static ResolvedExpression Coerce(ResolvedExpression e, SqlType target)
    {
        var cast = MaybeCast(e, target);
        return cast is ResolvedCast added && !ReferenceEquals(cast, e) ? added with { Coercion = true } : cast;
    }

    /// <summary>
    /// Resolve a numeric arithmetic binary op (+, −, *, /, %). When at least
    /// one operand is DECIMAL — including via INT/BIGINT promotion — the
    /// result type follows operator-specific SQL Server / Substrait
    /// promotion rules via <see cref="TypeInference.DecimalArithmeticType"/>;
    /// operands stay at their natural types because the decimal kernels
    /// rescale internally. For non-decimal numeric mixes (INT + INT,
    /// DOUBLE + REAL, etc.) the result is the simple <c>CommonNumericType</c>
    /// promotion and operands are coerced to the common type.
    /// <para>Under <see cref="SqlDialect.DuckDb"/>, <c>/</c>, <c>//</c> and <c>%</c> are DuckDB 2.0.1's
    /// (<see cref="ResolveDuckDbDivision"/>), and an INTERVAL's <c>/</c> raises DuckDB's error by zero;
    /// <paramref name="source"/> is the operator as written, which that error prints. Without it (<c>DIV_NULL</c>,
    /// Feldera's function) the division is the other dialects' in every dialect. <c>//</c> is DuckDB's alone.</para>
    /// </summary>
    private static ResolvedExpression ResolveArithmetic(
        BinaryOperator op, ResolvedExpression left, ResolvedExpression right, BinaryExpression? source = null)
    {
        var duckDb = SqlDialectMode.IsDuckDb && source is not null;
        if (op == BinaryOperator.IntegerDivide && !duckDb)
        {
            throw new ResolveException("// (DuckDB's integer division) needs SqlDialect.DuckDb; in this dialect / of integers is their quotient");
        }

        // Temporal / interval arithmetic (date ± interval, ts − ts,
        // interval ± interval, interval * n, …) is resolved separately —
        // it doesn't follow the numeric-promotion lattice.
        if (TypeInference.IsTemporal(left.Type) || TypeInference.IsTemporal(right.Type)
            || left.Type is SqlIntervalType || right.Type is SqlIntervalType)
        {
            var temporal = ResolveTemporalArithmetic(op, left, right);
            return duckDb && op == BinaryOperator.Divide && temporal is ResolvedBinary { Left.Type: SqlIntervalType } interval
                ? interval with { DuckDbDivision = DuckDbDivisionText(source!, left, null, right, new SqlDoubleType(true)) }
                : temporal;
        }

        if (duckDb && op is BinaryOperator.Divide or BinaryOperator.IntegerDivide or BinaryOperator.Modulo)
        {
            return ResolveDuckDbDivision(op, left, right, source!);
        }

        // DuckDB folds a DECIMAL's +, - and * with an untyped NULL to a NULL of no type (its DECIMAL operators have no
        // return type before their operands have one), as it does its remainder (ResolveDuckDbDivision).
        if (duckDb && (left.Type, right.Type) is (SqlNullType, SqlDecimalType) or (SqlDecimalType, SqlNullType))
        {
            return new ResolvedLiteral(LiteralKind.Null, null, SqlNullType.Instance);
        }

        if (HugeintWithDecimal(op, left.Type, right.Type) is { } typed)
        {
            // A DOUBLE takes both operands as DOUBLEs; the exact remainder takes them as they are, as a HUGEINT past
            // 38 digits would not cast to its DECIMAL(38, 0).
            return typed is SqlDoubleType
                ? new ResolvedBinary(op, MaybeCast(left, typed), MaybeCast(right, typed), typed)
                : new ResolvedBinary(op, left, right, typed);
        }

        // If neither side is decimal, and both are numeric, the existing
        // common-type promotion lattice produces an INT/BIGINT/REAL/DOUBLE
        // result that the compiler handles directly.
        if (left.Type is not SqlDecimalType && right.Type is not SqlDecimalType)
        {
            var numType = TypeInference.CommonNumericType(left.Type, right.Type);
            // CommonNumericType may still pick DECIMAL when both sides are
            // small integers — but that path is unreachable here (rank ≤ 2
            // can't combine to rank 3).
            if (numType is SqlDecimalType decFromInts)
            {
                // Defensive: rank promotion produced DECIMAL despite both
                // operands being non-decimal. Use per-op rules.
                _ = decFromInts;
                return BuildDecimalArithmetic(op, left, right);
            }

            return new ResolvedBinary(op,
                MaybeCast(left, numType),
                MaybeCast(right, numType),
                numType);
        }

        // At least one side is DECIMAL. If the other side is REAL/DOUBLE,
        // the common type is float — fall back to lattice promotion.
        if ((left.Type is SqlRealType or SqlDoubleType)
            || (right.Type is SqlRealType or SqlDoubleType))
        {
            var numType = TypeInference.CommonNumericType(left.Type, right.Type);
            return new ResolvedBinary(op,
                MaybeCast(left, numType),
                MaybeCast(right, numType),
                numType);
        }

        var decimalArithmetic = BuildDecimalArithmetic(op, left, right);

        // Under DuckDB's dialect +, - and * of DECIMALs are typed from the operands as DuckDB types them (a decimal
        // literal by its digits, not DbspNet's DECIMAL(38, s)), so that the type, and where a value does not fit it the
        // error, are DuckDB's.
        if (duckDb && decimalArithmetic is ResolvedBinary { Type: SqlDecimalType decimalType } binary
            && DuckDbDecimalOf(left, source!.Left) is { DuckDbs: true } l && DuckDbDecimalOf(right, source.Right) is { DuckDbs: true } r)
        {
            var (width, scale) = TypeInference.DuckDbDecimalArithmetic(op, (l.Width, l.Scale), (r.Width, r.Scale));
            return binary with { Type = new SqlDecimalType(width, scale, decimalType.Nullable) };
        }

        return decimalArithmetic;
    }

    /// <summary>
    /// The type of <c>/</c> and <c>%</c> of a HUGEINT and a DECIMAL, as DuckDB 2.0.1 types them (docs/design-hugeint.md):
    /// a quotient is a DOUBLE; a remainder a DECIMAL(38, 0) when the decimal's scale is 0, else a DOUBLE, since
    /// DuckDB's remainder of a DECIMAL(38, 0) and a DECIMAL(p, s) would need 38 + s digits. Null for any other
    /// operator or pair: <c>+</c>, <c>-</c> and <c>*</c> take the decimal rules, which give DuckDB's DECIMAL(38, s).
    /// </summary>
    private static SqlType? HugeintWithDecimal(BinaryOperator op, SqlType left, SqlType right)
    {
        if (op is not (BinaryOperator.Divide or BinaryOperator.Modulo)
            || (left, right) is not ((SqlHugeintType, SqlDecimalType) or (SqlDecimalType, SqlHugeintType)))
        {
            return null;
        }

        var nullable = left.Nullable || right.Nullable;
        var scale = left is SqlDecimalType l ? l.Scale : ((SqlDecimalType)right).Scale;
        return op == BinaryOperator.Modulo && scale == 0
            ? new SqlDecimalType(38, 0, nullable)
            : new SqlDoubleType(nullable);
    }

    /// <summary>
    /// Build a decimal-typed <see cref="ResolvedBinary"/> with the per-op
    /// SQL Server / Substrait result type and natural-typed operands. The
    /// expression compiler's <c>ToDecimalOperand</c> handles INT/BIGINT
    /// promotion and the kernels rescale to the result type.
    /// </summary>
    private static ResolvedExpression BuildDecimalArithmetic(
        BinaryOperator op, ResolvedExpression left, ResolvedExpression right)
    {
        var resultType = TypeInference.DecimalArithmeticType(op, left.Type, right.Type);
        return new ResolvedBinary(op, left, right, resultType);
    }

    /// <summary>
    /// Resolve arithmetic involving a temporal (DATE/TIME/TIMESTAMP) and/or
    /// INTERVAL operand. The supported forms (operands kept at their natural
    /// types; the expression compilers dispatch on the operand + result types):
    /// <list type="bullet">
    ///   <item>temporal ± interval → same temporal type</item>
    ///   <item>interval + temporal → that temporal type</item>
    ///   <item>temporal − temporal (same kind) → interval</item>
    ///   <item>interval ± interval (same class) → interval</item>
    ///   <item>interval × numeric / interval ÷ numeric → interval</item>
    /// </list>
    /// Anything else (e.g. DATE + DATE, temporal × numeric, modulo) is a
    /// resolve error. DATE arithmetic is day-granular: a day-time interval
    /// shifts a DATE by whole days, dropping any sub-day part.
    /// </summary>
    private static ResolvedExpression ResolveTemporalArithmetic(
        BinaryOperator op, ResolvedExpression left, ResolvedExpression right)
    {
        var nullable = left.Type.Nullable || right.Type.Nullable;
        var lt = left.Type;
        var rt = right.Type;
        var lTemporal = TypeInference.IsTemporal(lt);
        var rTemporal = TypeInference.IsTemporal(rt);
        var lInterval = lt is SqlIntervalType;
        var rInterval = rt is SqlIntervalType;

        ResolvedExpression Result(SqlType type) => new ResolvedBinary(op, left, right, type);

        switch (op)
        {
            case BinaryOperator.Add:
                // temporal + interval  (and the commuted interval + temporal); under DuckDB's dialect a DATE's is a
                // TIMESTAMP, which keeps the interval's hours, as DuckDB's
                if (lTemporal && rInterval)
                {
                    RejectMonthsOnTime(lt, rt);
                    return Result(DuckDbDateShift(lt).WithNullable(nullable));
                }

                if (lInterval && rTemporal)
                {
                    RejectMonthsOnTime(rt, lt);
                    return Result(DuckDbDateShift(rt).WithNullable(nullable));
                }

                // DATE + INTEGER, either way round: the date that many days on, under DuckDB's dialect
                if (SqlDialectMode.IsDuckDb && (lt, rt) is (SqlDateType, SqlIntegerType) or (SqlIntegerType, SqlDateType))
                {
                    return Result(new SqlDateType(nullable));
                }

                if (lInterval && rInterval)
                {
                    return Result(CombineIntervalTypes(op, (SqlIntervalType)lt, (SqlIntervalType)rt, nullable));
                }

                break;

            case BinaryOperator.Subtract:
                if (lTemporal && rInterval)
                {
                    RejectMonthsOnTime(lt, rt);
                    return Result(DuckDbDateShift(lt).WithNullable(nullable));
                }

                if (SqlDialectMode.IsDuckDb && (lt, rt) is (SqlDateType, SqlIntegerType))
                {
                    return Result(new SqlDateType(nullable));
                }

                // TIMESTAMP - DATE and DATE - TIMESTAMP under DuckDB's dialect: DuckDB casts the DATE to a TIMESTAMP
                // (midnight) and subtracts the two, an INTERVAL (2026-12-21; (d + INTERVAL '1' DAY) - e is one).
                if (SqlDialectMode.IsDuckDb && (lt, rt) is (SqlTimestampType, SqlDateType) or (SqlDateType, SqlTimestampType))
                {
                    return new ResolvedBinary(
                        op,
                        TemporalFunctionSupport.DateAsTimestamp(left),
                        TemporalFunctionSupport.DateAsTimestamp(right),
                        new SqlIntervalType(IntervalQualifier.DayToSecond, nullable));
                }

                if (lTemporal && rTemporal)
                {
                    if (!SameTemporalKind(lt, rt))
                    {
                        throw new ResolveException(
                            $"cannot subtract {rt.Display} from {lt.Display}");
                    }

                    // DATE − DATE → INTERVAL DAY (under DuckDB's dialect the BIGINT number of days, as DuckDB's);
                    // TIME/TIMESTAMP − same → INTERVAL DAY TO SECOND (a microsecond span).
                    if (SqlDialectMode.IsDuckDb && lt is SqlDateType)
                    {
                        return Result(new SqlBigintType(nullable));
                    }

                    var q = lt is SqlDateType ? IntervalQualifier.Day : IntervalQualifier.DayToSecond;
                    return Result(new SqlIntervalType(q, nullable));
                }

                if (lInterval && rInterval)
                {
                    return Result(CombineIntervalTypes(op, (SqlIntervalType)lt, (SqlIntervalType)rt, nullable));
                }

                break;

            case BinaryOperator.Multiply:
                // interval × numeric (either order)
                if (lInterval && IsScalableNumeric(rt))
                {
                    return Result(((SqlIntervalType)lt) with { Nullable = nullable });
                }

                if (rInterval && IsScalableNumeric(lt))
                {
                    return Result(((SqlIntervalType)rt) with { Nullable = nullable });
                }

                break;

            case BinaryOperator.Divide:
                if (lInterval && IsScalableNumeric(rt))
                {
                    return Result(((SqlIntervalType)lt) with { Nullable = nullable });
                }

                break;
        }

        throw new ResolveException(
            $"operator {op} is not defined for operands {lt.Display} and {rt.Display}");
    }

    /// <summary>INT/BIGINT/HUGEINT/REAL/DOUBLE may scale an interval (DECIMAL not yet), as DuckDB lets a HUGEINT (a SUM
    /// of integers under its dialect) scale one.</summary>
    private static bool IsScalableNumeric(SqlType t) =>
        t is SqlIntegerType or SqlBigintType or SqlHugeintType or SqlRealType or SqlDoubleType;

    /// <summary>The type of a temporal shifted by an interval: its own, but a DATE's under DuckDB's dialect, which is a
    /// TIMESTAMP (DuckDB's <c>DATE + INTERVAL</c>; DbspNet's own DATE drops the interval's part below a day).</summary>
    private static SqlType DuckDbDateShift(SqlType temporal) =>
        SqlDialectMode.IsDuckDb && temporal is SqlDateType ? new SqlTimestampType(temporal.Nullable) : temporal;

    private static bool SameTemporalKind(SqlType a, SqlType b) =>
        (a is SqlDateType && b is SqlDateType)
        || (a is SqlTimeType && b is SqlTimeType)
        || (a is SqlTimestampType && b is SqlTimestampType);

    private static void RejectMonthsOnTime(SqlType temporal, SqlType interval)
    {
        if (temporal is SqlTimeType && interval is SqlIntervalType { IsYearMonth: true })
        {
            throw new ResolveException("cannot add a YEAR/MONTH interval to a TIME value");
        }
    }

    private static SqlIntervalType CombineIntervalTypes(
        BinaryOperator op, SqlIntervalType a, SqlIntervalType b, bool nullable)
    {
        if (a.IsYearMonth != b.IsYearMonth)
        {
            throw new ResolveException(
                $"cannot {op} a year-month interval and a day-time interval");
        }

        return new SqlIntervalType(a.Qualifier, nullable);
    }

    private static bool SameTypeIgnoringNullable(SqlType a, SqlType b) =>
        a.WithNullable(false).Equals(b.WithNullable(false));

    private static ResolvedExpression ResolveIsNull(
        IsNullExpression isn,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap,
        OuterScope? outer = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null)
    {
        var operand = ResolveScalarExpression(isn.Operand, schema, subqueryMap, outer, preBound);
        return new ResolvedIsNull(operand, isn.Negated, new SqlBooleanType(false));
    }

    private static ResolvedExpression ResolveCast(
        CastExpression cast,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap,
        OuterScope? outer = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null)
    {
        var operand = ResolveScalarExpression(cast.Operand, schema, subqueryMap, outer, preBound);
        return CastOf(cast, operand);
    }

    /// <summary>
    /// The cast <paramref name="cast"/> of its resolved <paramref name="operand"/>, with every check of a cast, wherever
    /// it stands: in a row's expression (<see cref="ResolveCast"/>) or over a group's keys and aggregates
    /// (<see cref="BuildCastPost"/>, which skipped them before 2026-12-21, so <c>CAST(list(s) AS VARCHAR)</c> outside
    /// DuckDB's dialect and <c>CAST(max(k) AS INTEGER[])</c> got past the resolver).
    /// </summary>
    private static ResolvedExpression CastOf(CastExpression cast, ResolvedExpression operand)
    {
        var target = TypeInference.FromSpec(cast.TargetType, nullable: cast.Safe || operand.Type.Nullable);

        // A STRUCT (or a LIST of one) cast to its own type but for the case of a field's name: DuckDB's types are equal
        // (it compares names without regard to case), so it casts nothing and the value keeps its names, which its
        // text shows ({'abc': 1}::STRUCT(ABC INTEGER) is {'abc': 1}). Not where a SMALLINT or TINYINT inside makes the
        // types differ in DuckDB, which DbspNet holds as INTEGERs ({'a': 1}::STRUCT(A SMALLINT) is {'A': 1}).
        if (SqlDialectMode.IsDuckDb && target is SqlStructType or SqlListType
            && TypeInference.NestedNarrowing(cast.TargetType) is null
            && operand.Type.WithNullable(true).Equals(target.WithNullable(true)))
        {
            target = operand.Type.WithNullable(target.Nullable);
        }

        if (NestedCastError(operand.Type, target) is { } reason)
        {
            throw new ResolveException($"cannot cast {operand.Type.Display} to {target.Display}{reason}");
        }

        // A temporal value or an interval casts to no BOOLEAN: DuckDB's error, here rather than when compiled, and
        // under TRY_CAST a NULL, as DuckDB gives it.
        if (target is SqlBooleanType && !TypeInference.CastsToBoolean(operand.Type))
        {
            return cast.Safe
                ? new ResolvedLiteral(LiteralKind.Null, null, target.WithNullable(true))
                : throw new ResolveException(TypeInference.NoCastToBoolean(operand.Type));
        }

        // Constant-fold strict CAST('<literal>' AS INTERVAL q) — the shape the parser
        // emits for an INTERVAL literal — into a typed interval value so it is
        // parsed once at compile time rather than per row.
        if (!cast.Safe && target is SqlIntervalType intervalType
            && operand is ResolvedLiteral { Kind: LiteralKind.String, Value: Utf8String text })
        {
            var value = Interval.Parse(text.ToStringDecoded(), intervalType.Qualifier);
            return new ResolvedLiteral(LiteralKind.String, value, intervalType.WithNullable(false));
        }

        // CAST(NULL AS T) is a typed null of T — no cast op (so no numeric→T
        // cast path is needed, e.g. CAST(NULL AS DATE)). Handles the untyped
        // bare null and, by the same shape, an already-typed null literal.
        if (operand is ResolvedLiteral { Kind: LiteralKind.Null })
        {
            return new ResolvedLiteral(LiteralKind.Null, null, target.WithNullable(true));
        }

        // A cast DuckDB has no function for (an INTEGER to a DATE, a DATE to an INTEGER, a number to a TIMESTAMP, which
        // DbspNet builds in the other dialects), or one DbspNet cannot build: refused here, over a row or a group's
        // aggregates alike, rather than when compiled (2026-12-21), with DuckDB's message under its dialect, where its
        // TRY_CAST gives NULL. DuckDB raises its error only for a value that is not NULL (a NULL, or no row, gives NULL);
        // DbspNet refuses the query, as it does a cast to BOOLEAN above.
        if (UnbuiltCast(operand.Type, target, TypeInference.NarrowIntegerBits(cast.TargetType)) is { } refusal)
        {
            return cast.Safe && SqlDialectMode.IsDuckDb
                ? new ResolvedLiteral(LiteralKind.Null, null, target.WithNullable(true))
                : throw new ResolveException(refusal);
        }

        return new ResolvedCast(operand, target, cast.Safe)
        {
            NarrowIntegerBits = TypeInference.NarrowIntegerBits(cast.TargetType),
            NestedNarrowing = TypeInference.NestedNarrowing(cast.TargetType),
        };
    }

    /// <summary>Why a scalar cast of <paramref name="from"/> to <paramref name="to"/> is refused (<see cref="CastOf"/>):
    /// DuckDB's message where DuckDB has no such cast, under its dialect (<see cref="TypeInference.DuckDbCasts"/>); else
    /// <c>cannot cast X to Y</c> where DbspNet cannot build it; null where it builds. A LIST, a STRUCT and an untyped NULL
    /// are decided elsewhere.</summary>
    private static string? UnbuiltCast(SqlType from, SqlType to, int narrowBits)
    {
        if (from is SqlNullType or SqlListType or SqlStructType || to is SqlListType or SqlStructType)
        {
            return null;
        }

        if (SqlDialectMode.IsDuckDb && !TypeInference.DuckDbCasts(from, to))
        {
            return TypeInference.NoCast(from, to, narrowBits);
        }

        return ExpressionCompiler.CastBuilds(from, to) ? null : $"cannot cast {from.Display} to {to.Display}";
    }

    /// <summary>
    /// Why <paramref name="from"/> cannot be cast to <paramref name="to"/> for their nested parts (empty, or
    /// <c>": reason"</c>), or null when it can: a STRUCT casts to a STRUCT whose fields it maps
    /// (<see cref="SqlStructType.CastMapping"/>) and whose field types it casts to, a LIST to a LIST of an
    /// element type its element casts to, a VARCHAR to either (its text read as one); nothing else casts to or
    /// from one. The other casts are checked when they are compiled.
    /// </summary>
    private static string? NestedCastError(SqlType from, SqlType to)
    {
        if (from is SqlNullType || (from is SqlVarcharType && to is SqlStructType or SqlListType))
        {
            return null;
        }

        // A LIST or a STRUCT to VARCHAR: DuckDB's text of it, under its dialect (NestedToText, 2026-12-21).
        if (to is SqlVarcharType && from is SqlStructType or SqlListType && SqlDialectMode.IsDuckDb)
        {
            return null;
        }

        if (from is SqlStructType fs && to is SqlStructType ts)
        {
            if (fs.CastMapping(ts, out var error) is not { } sources)
            {
                return ": " + error;
            }

            for (var i = 0; i < sources.Length; i++)
            {
                if (sources[i] >= 0 && NestedCastError(fs.Fields[sources[i]].Type, ts.Fields[i].Type) is { } inner)
                {
                    return inner;
                }
            }

            return null;
        }

        if (from is SqlListType fl && to is SqlListType tl)
        {
            return NestedCastError(fl.Element, tl.Element);
        }

        return from is SqlStructType or SqlListType || to is SqlStructType or SqlListType ? "" : null;
    }

    private static ResolvedExpression ResolveScalarFunction(
        FunctionCallExpression fn,
        Schema schema,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap,
        OuterScope? outer = null,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null)
    {
        if (ScalarFunctionRegistry.Lambda(fn.FunctionName) is { } lambdaFunction)
        {
            return ResolveLambdaCall(fn, lambdaFunction, e => ResolveScalarExpression(e, schema, subqueryMap, outer, preBound));
        }

        if (!ScalarFunctionRegistry.IsKnown(fn.FunctionName) && fn.FunctionName != DivNullName)
        {
            throw new ResolveException($"unknown function '{fn.FunctionName}'");
        }

        var args = new List<ResolvedExpression>(fn.Arguments.Count);
        foreach (var a in fn.Arguments)
        {
            args.Add(ResolveScalarExpression(a, schema, subqueryMap, outer, preBound));
        }

        return ResolveScalarCall(fn, args);
    }

    /// <summary>DuckDB's message for a lambda that is no argument of a function that takes one.</summary>
    private const string InvalidLambda = "invalid lambda expression";

    /// <summary>
    /// A call of a function that takes a lambda (docs/design-lambdas.md), in any context: its other arguments resolved
    /// with <paramref name="resolve"/>, then each lambda bound by the function, which gives its parameters their types
    /// (<see cref="LambdaArguments"/>). A lambda's body is resolved with <paramref name="resolve"/> too, its parameters
    /// in scope (<see cref="LambdaScope"/>), so it reads what the call reads: the row's columns and an enclosing
    /// query's, or after GROUP BY the group's keys and aggregates.
    /// </summary>
    private static ResolvedExpression ResolveLambdaCall(
        FunctionCallExpression fn, ILambdaFunction function, Func<Expression, ResolvedExpression> resolve)
    {
        if (fn.IsStar || fn.Distinct || fn.All || fn.OrderBy is not null)
        {
            throw new ResolveException($"{fn.FunctionName.ToUpperInvariant()} takes no *, DISTINCT, ALL or ORDER BY");
        }

        var values = new ResolvedExpression?[fn.Arguments.Count];
        var parameterCounts = new int[fn.Arguments.Count];
        for (var i = 0; i < fn.Arguments.Count; i++)
        {
            if (fn.Arguments[i] is LambdaExpression lambda)
            {
                parameterCounts[i] = lambda.Parameters.Count;
            }
            else
            {
                parameterCounts[i] = -1;
                values[i] = resolve(fn.Arguments[i]);
            }
        }

        return function.Resolve(new LambdaArguments(
            fn.FunctionName,
            values,
            parameterCounts,
            (i, types) => BindLambda((LambdaExpression)fn.Arguments[i], types, resolve)));
    }

    /// <summary><paramref name="lambda"/> with its parameters typed <paramref name="types"/>, its body resolved
    /// with <paramref name="resolve"/> and them in scope.</summary>
    private static ResolvedLambda BindLambda(LambdaExpression lambda, IReadOnlyList<SqlType> types, Func<Expression, ResolvedExpression> resolve)
    {
        if (types.Count != lambda.Parameters.Count)
        {
            throw new InvalidOperationException("internal: a lambda's parameters and the types bound to them differ in number");
        }

        using (LambdaScope.Enter(lambda.Parameters, types))
        {
            var body = resolve(lambda.Body);
            return new ResolvedLambda(types, body, body.Type);
        }
    }

    /// <summary>A scalar function call over its resolved arguments, in any context (a row, or a group's
    /// keys and aggregates).</summary>
    private static ResolvedExpression ResolveScalarCall(FunctionCallExpression fn, List<ResolvedExpression> args)
    {
        if (fn.OrderBy is not null)
        {
            throw new ResolveException(
                $"ORDER BY inside the arguments is for an ordered aggregate, not {fn.FunctionName.ToUpperInvariant()}");
        }

        if (fn.All)
        {
            throw new ResolveException($"ALL applies only to an aggregate, not {fn.FunctionName.ToUpperInvariant()}");
        }

        if (fn.FunctionName == DivNullName)
        {
            return ResolveDivNull(args);
        }

        if (fn.FunctionName == "abs" && args is [var absolute])
        {
            args[0] = AsDuckDbBigint(absolute);
        }

        if (SqlDialectMode.IsDuckDb && DuckDbUntypedNullArguments(fn.FunctionName, args) is { } atNull)
        {
            return atNull;
        }

        var call = ScalarFunctionRegistry.Resolve(fn.FunctionName, args);
        if (fn.TruthTest && call is ResolvedFunctionCall truthTest)
        {
            return truthTest with { DuckDbTruthTest = true };
        }

        if (call is not ResolvedFunctionCall { FunctionName: "coalesce" or "greatest" or "least" or "list_value" } resolved
            || fn.Arguments.Count != args.Count)
        {
            return call;
        }

        // DuckDB's common type of the values, where it cuts the scale or is narrower (DuckDbCommonType).
        var element = resolved.Type is SqlListType list ? list.Element : resolved.Type;
        if (DuckDbCommonType(args.Zip(fn.Arguments), element) is not { } duckDb || duckDb.Equals(element))
        {
            return call;
        }

        return resolved.Type is SqlListType listType
            ? resolved with { Arguments = [.. args.Select(a => ListValues.Coerce(a, duckDb))], Type = listType with { Element = duckDb } }
            : resolved with { Arguments = [.. args.Select(a => MaybeCast(a, duckDb))], Type = duckDb };
    }

    private const string DivNullName = "div_null";

    /// <summary>
    /// <c>DIV_NULL(a, b)</c>, as Feldera has it: <c>a / b</c>, typed as the division is, but NULL
    /// where the division raises an arithmetic error (a zero divisor or an overflow). It is the
    /// division node itself with <see cref="ResolvedBinary.NullOnArithmeticError"/> set, so both
    /// compilers build it with the division's own code.
    /// </summary>
    private static ResolvedExpression ResolveDivNull(List<ResolvedExpression> args)
    {
        if (args.Count != 2)
        {
            throw new ResolveException("DIV_NULL takes two arguments");
        }

        // An untyped NULL takes the other operand's type, as in a / b; one side must be numeric.
        static bool NumericOrNull(SqlType t) => TypeInference.IsNumeric(t) || t is SqlNullType;
        if (!NumericOrNull(args[0].Type) || !NumericOrNull(args[1].Type)
            || (args[0].Type is SqlNullType && args[1].Type is SqlNullType))
        {
            throw new ResolveException("DIV_NULL requires numeric arguments");
        }

        if (ResolveArithmetic(BinaryOperator.Divide, args[0], args[1]) is not ResolvedBinary division)
        {
            throw new ResolveException("DIV_NULL requires numeric arguments");
        }

        return division with { NullOnArithmeticError = true, Type = division.Type.WithNullable(true) };
    }

    private static void EnsureBooleanCoercible(ResolvedExpression e, string context)
    {
        if (!TypeInference.IsBoolean(e.Type))
        {
            throw new ResolveException($"{context} predicate must be BOOLEAN, got {e.Type.Display}");
        }
    }

    // ---------- Aggregates ----------

    private static bool IsAggregateName(string name, bool isStar)
    {
        if (isStar)
        {
            return string.Equals(name, "count", StringComparison.Ordinal);
        }

        return name switch
        {
            "count" or "sum" or "min" or "max" or "any_value" or "avg" or "approx_count_distinct"
                or "approx_percentile" or "median" or "percentile_cont" or "percentile_disc"
                or "stddev" or "stddev_samp" or "stddev_pop"
                or "variance" or "var_samp" or "var_pop"
                or "arg_min" or "argmin" or "min_by" or "arg_max" or "argmax" or "max_by"
                or "string_agg" or "group_concat" or "listagg" or "list" or "array_agg" => true,
            _ => false,
        };
    }

    private static bool HasAggregate(IReadOnlyList<SelectItem> items)
    {
        foreach (var item in items)
        {
            if (item is ExpressionSelectItem esi && HasAggregate(esi.Expression))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAggregate(Expression expr) => expr switch
    {
        FunctionCallExpression fn when IsAggregateName(fn.FunctionName, fn.IsStar) => true,
        FunctionCallExpression fn => AnyHasAggregate(fn.Arguments),
        LambdaExpression l => HasAggregate(l.Body),
        BinaryExpression bin => HasAggregate(bin.Left) || HasAggregate(bin.Right),
        UnaryExpression un => HasAggregate(un.Operand),
        IsNullExpression isn => HasAggregate(isn.Operand),
        CastExpression cast => HasAggregate(cast.Operand),
        InListExpression il => HasAggregate(il.Probe) || AnyHasAggregate(il.Values),
        CaseExpression ce => ce.Whens.Any(w => HasAggregate(w.Condition) || HasAggregate(w.Result))
            || (ce.ElseResult is not null && HasAggregate(ce.ElseResult)),
        // ExistsExpression / InSubqueryExpression / SubqueryExpression:
        // the inner subquery is a separate scope and its aggregates don't
        // count as outer aggregates.
        _ => false,
    };

    private static bool AnyHasAggregate(IReadOnlyList<Expression> args)
    {
        foreach (var a in args)
        {
            if (HasAggregate(a))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Dedup key for <see cref="AggregateCall"/>s. The argument is compared
    /// <b>structurally</b> (<see cref="ResolvedExprEqual"/>), not by record
    /// equality: a collection-bearing arg (e.g. <c>SUM(CASE …)</c>,
    /// <c>COUNT(DISTINCT CASE …)</c>) re-resolved at a second collection site
    /// would otherwise compare unequal (its <c>Whens</c>/<c>Arguments</c> list
    /// is reference-compared) and the aggregate would be collected twice — a
    /// duplicate the typed compiler can't lay out, forcing a structural/
    /// single-only fallback. The hash is coarse (kind + arg type + fraction +
    /// discrete) so structurally-equal args share a bucket; <see cref="Equals"/>
    /// settles collisions.
    /// </summary>
    private readonly struct AggregateKey(AggregateCall call) : IEquatable<AggregateKey>
    {
        public AggregateCall Call { get; } = call;

        public bool Equals(AggregateKey other)
        {
            var a = Call;
            var b = other.Call;
            if (a.Kind != b.Kind
                || !Nullable.Equals(a.Fraction, b.Fraction)
                || a.Discrete != b.Discrete
                || a.Distinct != b.Distinct
                || !string.Equals(a.Separator, b.Separator, StringComparison.Ordinal)
                || a.TopN != b.TopN
                || a.Filtered != b.Filtered
                || !ResolvedExprEqual(a.Argument, b.Argument)
                || !ResolvedExprEqual(a.Argument2, b.Argument2)
                || (a.OrderBy?.Count ?? 0) != (b.OrderBy?.Count ?? 0))
            {
                return false;
            }

            for (var i = 0; i < (a.OrderBy?.Count ?? 0); i++)
            {
                var x = a.OrderBy![i];
                var y = b.OrderBy![i];
                if (x.Descending != y.Descending || x.NullsFirst != y.NullsFirst || !ResolvedExprEqual(x.Expression, y.Expression))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is AggregateKey k && Equals(k);

        public override int GetHashCode() => HashCode.Combine(Call.Kind, Call.Argument?.Type, Call.Fraction, Call.Discrete);
    }

    /// <summary>
    /// Resolve an aggregate call over the pre-aggregate <paramref name="schema"/>: its kind, its
    /// arguments and result type, and for the ordered and two-argument aggregates their order,
    /// <c>DISTINCT</c>, second argument and separator.
    /// </summary>
    private static AggregateCall ResolveAggregateCall(
        FunctionCallExpression call, Schema schema, OuterScope? outer, RowSubqueries? perRow = null)
    {
        // An aggregate in a lambda's body belongs to the query: its arguments are read for each row, where no lambda's
        // parameter has a value (DuckDB refuses one there).
        using (LambdaScope.Barrier(LambdaScope.AggregateBarrier))
        {
            return RefuseAnOuterAggregate(call, ResolveAggregateCallOverRows(call, schema, outer, perRow), schema, outer, perRow);
        }
    }

    private static AggregateCall ResolveAggregateCallOverRows(
        FunctionCallExpression call,
        Schema schema,
        OuterScope? outer,
        RowSubqueries? perRow)
    {
        var kind = ToAggregateKind(call);
        var name = call.FunctionName.ToUpperInvariant();
        if (call.OrderBy is not null && kind is not (AggregateKind.StringAgg or AggregateKind.ListAgg))
        {
            throw new ResolveException($"ORDER BY inside the arguments is not supported for {name}");
        }

        switch (kind)
        {
            case AggregateKind.ArgMin:
            case AggregateKind.ArgMax:
                {
                    if (call.Arguments.Count is not (2 or 3))
                    {
                        throw new ResolveException($"{name} takes a value, the argument it is chosen by, and an optional count");
                    }

                    var arg = ResolveAggregateArgument(call.Arguments[0], schema, outer, perRow);
                    var by = ResolveAggregateArgument(call.Arguments[1], schema, outer, perRow);
                    if (call.Arguments.Count == 2)
                    {
                        return new AggregateCall(kind, arg, ComputeAggregateResultType(kind, arg.Type), Argument2: by);
                    }

                    // ARG_MIN(a, v, n): the list of the a of the n first rows by v.
                    var topN = call.Arguments[2] is LiteralExpression { Kind: LiteralKind.Integer, Value: long n } && n is > 0 and <= int.MaxValue
                        ? (int)n
                        : throw new ResolveException($"{name}'s count must be a positive integer constant");
                    return new AggregateCall(kind, arg, new SqlListType(arg.Type.WithNullable(true), Nullable: true), Argument2: by, TopN: topN);
                }

            case AggregateKind.ListAgg:
                {
                    if (call.Arguments.Count != 1)
                    {
                        throw new ResolveException($"{name} takes one value");
                    }

                    var arg = ResolveAggregateArgument(call.Arguments[0], schema, outer, perRow);
                    return new AggregateCall(
                        kind, arg, ComputeAggregateResultType(kind, arg.Type),
                        OrderBy: ResolveAggregateOrder(call, schema, name, outer, perRow), Distinct: call.Distinct);
                }

            case AggregateKind.StringAgg:
                {
                    if (call.Arguments.Count is not (1 or 2))
                    {
                        throw new ResolveException($"{name} takes a value and an optional separator");
                    }

                    // The value as text, as DuckDB casts it.
                    var arg = ResolveAggregateArgument(call.Arguments[0], schema, outer, perRow);
                    if (arg.Type is not SqlVarcharType)
                    {
                        arg = new ResolvedCast(arg, new SqlVarcharType(null, arg.Type.Nullable));
                    }

                    var separator = ",";
                    if (call.Arguments.Count == 2)
                    {
                        separator = call.Arguments[1] is LiteralExpression { Kind: LiteralKind.String, Value: string s }
                            ? s
                            : throw new ResolveException($"{name}'s separator must be a constant string");
                    }

                    return new AggregateCall(
                        kind, arg, ComputeAggregateResultType(kind, arg.Type),
                        OrderBy: ResolveAggregateOrder(call, schema, name, outer, perRow), Distinct: call.Distinct, Separator: separator);
                }

            default:
                {
                    var (arg, fraction, discrete) = ResolveAggregateArgs(call, kind, schema, outer, perRow);
                    if (kind is AggregateKind.Sum or AggregateKind.Avg && arg is not null)
                    {
                        arg = AsDuckDbBigint(arg);
                    }

                    return new AggregateCall(
                        kind, arg, ComputeAggregateResultType(kind, arg?.Type), fraction, discrete,
                        Filtered: call.Filtered, Dialect: SqlDialectMode.Dialect);
                }
        }
    }

    /// <summary>An ordered aggregate's ORDER BY over the pre-aggregate schema; under DISTINCT it may only name
    /// the aggregated value (DuckDB's rule).</summary>
    private static List<SortKey>? ResolveAggregateOrder(
        FunctionCallExpression call,
        Schema schema,
        string name,
        OuterScope? outer,
        RowSubqueries? perRow)
    {
        if (call.OrderBy is null)
        {
            return null;
        }

        var orderBy = new List<SortKey>(call.OrderBy.Count);
        foreach (var item in call.OrderBy)
        {
            if (call.Distinct && !AstEqual(item.Expression, call.Arguments[0]))
            {
                throw new ResolveException($"in {name}(DISTINCT …) the ORDER BY may only name the aggregated value");
            }

            var descending = item.Direction == SortDirection.Descending;
            var nullsFirst = item.Nulls switch
            {
                NullOrdering.NullsFirst => true,
                NullOrdering.NullsLast => false,
                _ => NullCollationMode.DefaultNullsFirst(descending),
            };
            orderBy.Add(new SortKey(ResolveAggregateArgument(item.Expression, schema, outer, perRow), descending, nullsFirst));
        }

        return orderBy;
    }

    /// <summary>
    /// Resolve an aggregate call's value argument and — for the quantile family
    /// (<see cref="AggregateKind.ApproxPercentile"/>) — its constant fraction and
    /// whether it is the discrete (<c>PERCENTILE_DISC</c>) spelling.
    /// <c>COUNT(*)</c> has neither argument nor fraction; every other aggregate
    /// takes a single value argument, no fraction, and is not discrete.
    /// </summary>
    private static (ResolvedExpression? Argument, double? Fraction, bool Discrete) ResolveAggregateArgs(
        FunctionCallExpression call, AggregateKind kind, Schema schema, OuterScope? outer = null, RowSubqueries? perRow = null)
    {
        if (kind == AggregateKind.CountStar)
        {
            return (null, null, false);
        }

        if (kind == AggregateKind.ApproxPercentile)
        {
            var (arg, fraction) = ResolvePercentileArgs(call, schema, outer, perRow);
            return (arg, fraction, call.FunctionName == "percentile_disc");
        }

        if (call.Arguments.Count != 1)
        {
            throw new ResolveException(
                $"{call.FunctionName.ToUpperInvariant()} takes exactly 1 argument");
        }

        var value = ResolveAggregateArgument(call.Arguments[0], schema, outer, perRow);

        return (MomentArgument(kind, value), null, false);
    }

    /// <summary>
    /// Resolve the value expression and constant fraction of an approximate
    /// quantile call. <c>MEDIAN(x)</c> fixes the fraction at 0.5;
    /// <c>APPROX_PERCENTILE(x, f)</c> / <c>PERCENTILE_CONT(f) WITHIN GROUP
    /// (ORDER BY x)</c> (already lowered to <c>(x, f)</c> by the parser) carry an
    /// explicit literal fraction in [0, 1].
    /// </summary>
    private static (ResolvedExpression? Argument, double? Fraction) ResolvePercentileArgs(
        FunctionCallExpression call, Schema schema, OuterScope? outer, RowSubqueries? perRow)
    {
        Expression valueExpr;
        double fraction;
        if (call.FunctionName == "median")
        {
            if (call.Arguments.Count != 1)
            {
                throw new ResolveException("MEDIAN takes exactly 1 argument");
            }

            valueExpr = call.Arguments[0];
            fraction = 0.5;
        }
        else
        {
            if (call.Arguments.Count != 2)
            {
                throw new ResolveException(
                    $"{call.FunctionName.ToUpperInvariant()} takes a value and a fraction argument");
            }

            valueExpr = call.Arguments[0];
            fraction = ReadFractionLiteral(call.Arguments[1], call.FunctionName);
        }

        return (ResolveAggregateArgument(valueExpr, schema, outer, perRow), fraction);
    }

    /// <summary>The argument of an aggregate, or a key of its ORDER BY.</summary>
    private static ResolvedExpression ResolveAggregateArgument(
        Expression e, Schema schema, OuterScope? outer, RowSubqueries? perRow) =>
        ResolveScalarExpression(e, schema, perRow?.Scalars, outer, perRow?.Booleans);

    /// <summary>
    /// <paramref name="resolved"/>, unless it reads outer columns and none of its own query: then it would be an aggregate of
    /// the query it reads, in SQL (<c>SELECT (SELECT SUM(a.x) FROM b) FROM a</c> sums over <c>a</c>). Refused. What a
    /// subquery in an argument reads counts, the subquery's own result does not.
    /// </summary>
    private static AggregateCall RefuseAnOuterAggregate(
        FunctionCallExpression call, AggregateCall resolved, Schema schema, OuterScope? outer, RowSubqueries? perRow)
    {
        var own = perRow?.Scope.Local.Count ?? schema.Count;
        var reads = resolved.Expressions().SelectMany(ExpressionRewriter.CollectColumnIndices).Where(i => i < own)
            .Concat(resolved.Expressions().SelectMany(ExpressionRewriter.CollectCorrelationIndices).Select(i => own + i))
            .Concat(call.Arguments.Concat(call.OrderBy?.Select(static o => o.Expression) ?? [])
                .SelectMany(e => perRow?.Reads.GetValueOrDefault(e) ?? [])).ToList();
        return reads.Count > 0 && reads.Min() >= own
            ? throw OuterReadRefused(outer!, reads.Min() - own, "in the argument of an aggregate that reads no column of its own query")
            : resolved;
    }

    /// <summary>
    /// Read a percentile's fraction: a numeric constant literal in [0, 1]. The
    /// fraction is fixed at plan time (it selects which quantile the DDSketch
    /// reports), so a non-constant fraction is rejected here.
    /// </summary>
    private static double ReadFractionLiteral(Expression expr, string functionName)
    {
        var name = functionName.ToUpperInvariant();
        var fraction = expr switch
        {
            LiteralExpression lit => ReadNumericLiteral(lit, name),
            // The parser lowers `WITHIN GROUP (ORDER BY x DESC)` to `1 - f`; fold
            // that (and any constant `literal - literal`) so the fraction is
            // measured from the bottom like the ascending case.
            BinaryExpression { Operator: BinaryOperator.Subtract, Left: LiteralExpression l, Right: LiteralExpression r }
                => ReadNumericLiteral(l, name) - ReadNumericLiteral(r, name),
            _ => throw new ResolveException($"{name} fraction must be a numeric constant in [0, 1]"),
        };

        if (fraction is < 0.0 or > 1.0)
        {
            throw new ResolveException($"{name} fraction must be in [0, 1]");
        }

        return fraction;
    }

    private static double ReadNumericLiteral(LiteralExpression lit, string functionName)
    {
        if (lit.Value is null)
        {
            throw new ResolveException($"{functionName} fraction must be a numeric constant in [0, 1]");
        }

        return lit.Kind switch
        {
            LiteralKind.Integer or LiteralKind.Float => Convert.ToDouble(lit.Value, System.Globalization.CultureInfo.InvariantCulture),
            LiteralKind.Decimal => DecimalRuntime.ToDouble((Decimal128)lit.Value, lit.DecimalScale),
            _ => throw new ResolveException($"{functionName} fraction must be a numeric constant in [0, 1]"),
        };
    }

    /// <summary>
    /// Resolve an expression in the post-aggregate context. Every sub-tree
    /// is checked against the GROUP BY keys (matched by <c>(qualifier, name)</c>);
    /// aggregate calls are collected into <paramref name="aggregates"/> and
    /// their argument is resolved against the pre-aggregate schema; a bare
    /// column reference that is not a GROUP BY key is an error. Scalar
    /// subqueries, if any were pre-registered into <paramref name="subqueryMap"/>,
    /// resolve to hidden columns on the post-wrap schema.
    /// </summary>
    private static ResolvedExpression ResolvePostAggregateExpression(
        Expression expr,
        Schema preSchema,
        IReadOnlyList<(Expression Ast, int OutputIndex)> groupKeys,
        List<AggregateCall> aggregates,
        Dictionary<AggregateKey, int> aggIndex,
        int aggStartColumn,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subqueryMap,
        Schema postSchema,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null,
        OuterScope? outer = null)
    {
        // Non-WHERE boolean pre-pass substitution: bound EXISTS / IN nodes
        // resolve to the lifted hidden-column expression.
        if (preBound is not null && preBound.TryGetValue(expr, out var sub))
        {
            return sub;
        }

        // Match against GROUP BY keys first — a whole SELECT/HAVING sub-tree that
        // equals a group key (a bare column or an expression like CAST(ts AS DATE))
        // reads straight from that key's output column, which the wraps above the
        // aggregate leave where it is.
        for (var i = 0; i < groupKeys.Count; i++)
        {
            if (AstEqual(expr, groupKeys[i].Ast) || SameColumn(expr, groupKeys[i].Ast, preSchema))
            {
                return new ResolvedColumn(groupKeys[i].OutputIndex, postSchema[groupKeys[i].OutputIndex].Type);
            }
        }

        // Scalar subquery reference: look up by AST identity. After the keys: `GROUP BY 1` over a subquery item
        // makes the item itself the key, evaluated for each row before the aggregation.
        if (expr is SubqueryExpression sq)
        {
            return ResolveSubqueryReference(sq, subqueryMap);
        }

        // Aggregate call?
        if (expr is FunctionCallExpression call && IsAggregateName(call.FunctionName, call.IsStar))
        {
            var resolved = ResolveAggregateCall(call, preSchema, outer);
            var key = new AggregateKey(resolved);
            if (!aggIndex.TryGetValue(key, out var idx))
            {
                idx = aggregates.Count;
                aggregates.Add(resolved);
                aggIndex[key] = idx;
            }

            return new ResolvedColumn(aggStartColumn + idx, resolved.ResultType);
        }

        return expr switch
        {
            LiteralExpression lit => ResolveLiteral(lit),
            UnaryExpression un => BuildUnaryPost(un, preSchema, groupKeys, aggregates, aggIndex, aggStartColumn, subqueryMap, postSchema, preBound, outer),
            BinaryExpression bin => BuildBinaryPost(bin, preSchema, groupKeys, aggregates, aggIndex, aggStartColumn, subqueryMap, postSchema, preBound, outer),
            IsNullExpression isn => BuildIsNullPost(isn, preSchema, groupKeys, aggregates, aggIndex, aggStartColumn, subqueryMap, postSchema, preBound, outer),
            CastExpression cast => BuildCastPost(cast, preSchema, groupKeys, aggregates, aggIndex, aggStartColumn, subqueryMap, postSchema, preBound, outer),
            FunctionCallExpression fn when (ScalarFunctionRegistry.IsKnown(fn.FunctionName) || fn.FunctionName == DivNullName) && !IsAggregateName(fn.FunctionName, fn.IsStar)
                => BuildBuiltinCallPost(fn, preSchema, groupKeys, aggregates, aggIndex, aggStartColumn, subqueryMap, postSchema, preBound, outer),
            CaseExpression ce => ResolveCaseWhen(ce, e => ResolvePostAggregateExpression(
                e, preSchema, groupKeys, aggregates, aggIndex, aggStartColumn, subqueryMap, postSchema, preBound, outer)),
            InListExpression il => ResolveInList(il, e => ResolvePostAggregateExpression(
                e, preSchema, groupKeys, aggregates, aggIndex, aggStartColumn, subqueryMap, postSchema, preBound, outer)),
            // A lambda's parameter: in a lambda's body, one value for each element (docs/design-lambdas.md).
            LambdaParameterReference p => LambdaScope.Resolve(p.Name),
            LambdaExpression => throw new ResolveException(InvalidLambda),

            // A column of an enclosing query is one value for the whole group, like a constant.
            ColumnReference cr when outer is not null && ResolveColumn(cr, preSchema, outer) is var value
                && ExpressionRewriter.CollectColumnIndices(value).Count == 0 => value,

            // A lambda parameter's field, where no column answers to the dotted name.
            ColumnReference cr when !NamesAColumn(cr, preSchema) && LambdaScope.TryField(cr) is { } field => field,
            ColumnReference cr => throw new ResolveException(
                $"column '{ColumnQualifier.Show(cr.Qualifier, cr.Name)}' must appear in GROUP BY or in an aggregate"),
            _ => throw new ResolveException($"unsupported expression in aggregate query: {expr.GetType().Name}"),
        };
    }

    private static ResolvedExpression BuildUnaryPost(
        UnaryExpression un, Schema pre,
        IReadOnlyList<(Expression, int)> gk, List<AggregateCall> aggs,
        Dictionary<AggregateKey, int> idx, int start,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subMap,
        Schema postSchema,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null,
        OuterScope? outer = null)
    {
        var op = ResolvePostAggregateExpression(un.Operand, pre, gk, aggs, idx, start, subMap, postSchema, preBound, outer);
        if (un.Operator == UnaryOperator.Not)
        {
            if (!TypeInference.IsBoolean(op.Type))
            {
                throw new ResolveException("NOT requires a BOOLEAN operand");
            }

            return new ResolvedUnary(un.Operator, op, op.Type);
        }

        op = AsDuckDbBigint(op);
        if (!TypeInference.IsNumeric(op.Type))
        {
            throw new ResolveException("unary - requires a numeric operand");
        }

        return NegatedLiteral(un.Operand, op) ?? new ResolvedUnary(un.Operator, op, op.Type);
    }

    private static ResolvedExpression BuildBinaryPost(
        BinaryExpression bin, Schema pre,
        IReadOnlyList<(Expression, int)> gk, List<AggregateCall> aggs,
        Dictionary<AggregateKey, int> idx, int start,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subMap,
        Schema postSchema,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null,
        OuterScope? outer = null)
    {
        var l = ResolvePostAggregateExpression(bin.Left, pre, gk, aggs, idx, start, subMap, postSchema, preBound, outer);
        var r = ResolvePostAggregateExpression(bin.Right, pre, gk, aggs, idx, start, subMap, postSchema, preBound, outer);
        switch (bin.Operator)
        {
            case BinaryOperator.Add:
            case BinaryOperator.Subtract:
            case BinaryOperator.Multiply:
            case BinaryOperator.Divide:
            case BinaryOperator.IntegerDivide:
            case BinaryOperator.Modulo:
                return ResolveArithmetic(bin.Operator, l, r, bin);
            case BinaryOperator.Equal:
            case BinaryOperator.NotEqual:
            case BinaryOperator.Less:
            case BinaryOperator.LessEqual:
            case BinaryOperator.Greater:
            case BinaryOperator.GreaterEqual:
                var common = ComparisonType(bin.Operator, l, r);
                return new ResolvedBinary(bin.Operator, Coerce(l, common), Coerce(r, common),
                    new SqlBooleanType(l.Type.Nullable || r.Type.Nullable)) { DuckDbBetween = bin.Between };
            case BinaryOperator.And:
            case BinaryOperator.Or:
                (l, r) = (AsDuckDbBoolean(l), AsDuckDbBoolean(r));
                if (!TypeInference.IsBoolean(l.Type) || !TypeInference.IsBoolean(r.Type))
                {
                    throw new ResolveException($"{bin.Operator} requires BOOLEAN operands");
                }

                return new ResolvedBinary(bin.Operator, l, r,
                    new SqlBooleanType(l.Type.Nullable || r.Type.Nullable));
            default:
                throw new ResolveException($"unknown binary operator {bin.Operator}");
        }
    }

    private static ResolvedExpression BuildIsNullPost(
        IsNullExpression isn, Schema pre,
        IReadOnlyList<(Expression, int)> gk, List<AggregateCall> aggs,
        Dictionary<AggregateKey, int> idx, int start,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subMap,
        Schema postSchema,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null,
        OuterScope? outer = null)
    {
        var op = ResolvePostAggregateExpression(isn.Operand, pre, gk, aggs, idx, start, subMap, postSchema, preBound, outer);
        return new ResolvedIsNull(op, isn.Negated, new SqlBooleanType(false));
    }

    private static ResolvedExpression BuildCastPost(
        CastExpression cast, Schema pre,
        IReadOnlyList<(Expression, int)> gk, List<AggregateCall> aggs,
        Dictionary<AggregateKey, int> idx, int start,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subMap,
        Schema postSchema,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null,
        OuterScope? outer = null)
    {
        var op = ResolvePostAggregateExpression(cast.Operand, pre, gk, aggs, idx, start, subMap, postSchema, preBound, outer);
        return CastOf(cast, op);
    }

    private static ResolvedExpression BuildBuiltinCallPost(
        FunctionCallExpression fn, Schema pre,
        IReadOnlyList<(Expression, int)> gk, List<AggregateCall> aggs,
        Dictionary<AggregateKey, int> idx, int start,
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding>? subMap,
        Schema postSchema,
        IReadOnlyDictionary<Expression, ResolvedExpression>? preBound = null,
        OuterScope? outer = null)
    {
        if (ScalarFunctionRegistry.Lambda(fn.FunctionName) is { } lambdaFunction)
        {
            return ResolveLambdaCall(fn, lambdaFunction, e => ResolvePostAggregateExpression(
                e, pre, gk, aggs, idx, start, subMap, postSchema, preBound, outer));
        }

        var args = new List<ResolvedExpression>(fn.Arguments.Count);
        foreach (var a in fn.Arguments)
        {
            args.Add(ResolvePostAggregateExpression(a, pre, gk, aggs, idx, start, subMap, postSchema, preBound, outer));
        }

        return ResolveScalarCall(fn, args);
    }

    private static AggregateKind ToAggregateKind(FunctionCallExpression call)
    {
        if (call.IsStar)
        {
            return AggregateKind.CountStar;
        }

        if (call.Distinct)
        {
            // DISTINCT is wired for COUNT. MIN and MAX of the distinct values are
            // MIN and MAX of all of them. Every other aggregate would silently
            // ignore it, so reject rather than mislead.
            return call.FunctionName switch
            {
                "count" => AggregateKind.CountDistinct,
                "any_value" or "min" => AggregateKind.Min,
                "max" => AggregateKind.Max,
                "string_agg" or "group_concat" or "listagg" => AggregateKind.StringAgg,
                "list" or "array_agg" => AggregateKind.ListAgg,
                _ => throw new ResolveException(
                    $"DISTINCT is not supported for {call.FunctionName.ToUpperInvariant()}"),
            };
        }

        return call.FunctionName switch
        {
            "count" => AggregateKind.Count,
            "sum" => AggregateKind.Sum,
            "min" => AggregateKind.Min,
            // ANY_VALUE: some non-NULL value of the group (DuckDB's first in scan order). Here the
            // smallest, so it is a function of the group, the same after any sequence of changes.
            "any_value" => AggregateKind.Min,
            "max" => AggregateKind.Max,
            "avg" => AggregateKind.Avg,
            "approx_count_distinct" => AggregateKind.ApproxCountDistinct,
            "approx_percentile" or "median" or "percentile_cont" or "percentile_disc"
                => AggregateKind.ApproxPercentile,
            // Bare STDDEV / VARIANCE are the SAMPLE forms (n−1), matching
            // PostgreSQL, Spark, and DuckDB — the ivm-bench participants.
            "stddev" or "stddev_samp" => AggregateKind.StddevSamp,
            "stddev_pop" => AggregateKind.StddevPop,
            "variance" or "var_samp" => AggregateKind.VarSamp,
            "var_pop" => AggregateKind.VarPop,
            "arg_min" or "argmin" or "min_by" => AggregateKind.ArgMin,
            "arg_max" or "argmax" or "max_by" => AggregateKind.ArgMax,
            "string_agg" or "group_concat" or "listagg" => AggregateKind.StringAgg,
            "list" or "array_agg" => AggregateKind.ListAgg,
            _ => throw new ResolveException($"unknown aggregate '{call.FunctionName}'"),
        };
    }

    /// <summary>A variance or standard deviation sums DOUBLEs (<c>SqlStddevAggregator</c>): a DECIMAL argument is cast to
    /// one, as POWER's and LN's are, and as DuckDB casts it.</summary>
    private static ResolvedExpression MomentArgument(AggregateKind kind, ResolvedExpression arg) =>
        kind is AggregateKind.VarSamp or AggregateKind.VarPop or AggregateKind.StddevSamp or AggregateKind.StddevPop
            ? BuiltinScalarFunctions.DecimalAsDouble(arg)
            : arg;

    /// <summary>The type of an aggregate of <paramref name="kind"/> over values of <paramref name="argType"/>; the
    /// list aggregates (<c>list_sum</c>, <c>list_avg</c>, …) type theirs with it too.</summary>
    internal static SqlType ComputeAggregateResultType(AggregateKind kind, SqlType? argType)
    {
        switch (kind)
        {
            case AggregateKind.ArgMin:
            case AggregateKind.ArgMax:
                // The chosen row's first argument; NULL for a group with no row to choose.
                return argType!.WithNullable(true);
            case AggregateKind.ListAgg:
                return new SqlListType(argType!.WithNullable(true), Nullable: true);
            case AggregateKind.StringAgg:
                return new SqlVarcharType(null, true);
            case AggregateKind.CountStar:
                return new SqlBigintType(false);
            case AggregateKind.Count:
                return new SqlBigintType(false);
            case AggregateKind.CountDistinct:
                if (argType is null)
                {
                    throw new ResolveException("COUNT(DISTINCT) requires an argument");
                }

                return new SqlBigintType(false);
            case AggregateKind.ApproxCountDistinct:
                if (argType is null)
                {
                    throw new ResolveException("APPROX_COUNT_DISTINCT requires an argument");
                }

                return new SqlBigintType(false);
            case AggregateKind.ApproxPercentile:
                if (argType is null)
                {
                    throw new ResolveException("APPROX_PERCENTILE requires an argument");
                }

                // Numeric → nullable DOUBLE (DDSketch). DATE/TIMESTAMP (exact) and
                // INTERVAL (DDSketch) return their own type. The quantile of an
                // empty / all-NULL group is NULL, like MIN/MAX, so always nullable.
                if (TypeInference.IsNumeric(argType))
                {
                    return new SqlDoubleType(true);
                }

                if (argType is SqlDateType or SqlTimestampType or SqlIntervalType)
                {
                    return argType.WithNullable(true);
                }

                throw new ResolveException(
                    "APPROX_PERCENTILE requires a numeric, DATE, TIMESTAMP, or INTERVAL argument");
            case AggregateKind.Sum:
                if (argType is null || !TypeInference.IsNumeric(argType))
                {
                    throw new ResolveException("SUM requires a numeric argument");
                }

                return PromoteSumType(argType);
            case AggregateKind.Min:
            case AggregateKind.Max:
                if (argType is null)
                {
                    throw new ResolveException($"{kind} requires an argument");
                }

                return argType.WithNullable(true);
            case AggregateKind.Avg:
                if (argType is null || !TypeInference.IsNumeric(argType))
                {
                    throw new ResolveException("AVG requires a numeric argument");
                }

                // AVG of an integer is DOUBLE by default (as in DuckDB). SqlDialect.Feldera
                // types it as the argument, as Calcite does: the mean of the group's integers,
                // truncated toward zero (SqlAvgAggregator's integer form). AVG of a DECIMAL is the
                // argument's type, except under SqlDialect.DuckDb, where it is a DOUBLE, as in DuckDB
                // 2.0.1 (decided with the user on 2026-12-20).
                return argType switch
                {
                    SqlDecimalType when SqlDialectMode.IsDuckDb => new SqlDoubleType(true),
                    SqlDecimalType => argType.WithNullable(true),
                    SqlIntegerType or SqlBigintType when SqlDialectMode.IsFeldera => argType.WithNullable(true),
                    _ => new SqlDoubleType(true),
                };
            case AggregateKind.VarSamp:
            case AggregateKind.VarPop:
            case AggregateKind.StddevSamp:
            case AggregateKind.StddevPop:
                if (argType is null || !TypeInference.IsNumeric(argType))
                {
                    throw new ResolveException($"{kind} requires a numeric argument");
                }

                // Always DOUBLE (even for DECIMAL input) and always nullable —
                // an empty group is NULL, and the sample forms are NULL for n<2.
                return new SqlDoubleType(true);
            default:
                throw new ResolveException($"unsupported aggregate {kind}");
        }
    }

    private static SqlType PromoteSumType(SqlType t)
    {
        // SQL semantics: SUM promotes small integers to a wider result. Keep
        // it conservative — INT→BIGINT, BIGINT→BIGINT, DECIMAL→DECIMAL,
        // REAL→DOUBLE, DOUBLE→DOUBLE. SUM of empty set is NULL, so result is
        // always nullable. Under SqlDialect.DuckDb an INTEGER or BIGINT sums into a
        // HUGEINT, as in DuckDB 2.0.1 (decided with the user on 2026-12-19); a HUGEINT
        // sums into a HUGEINT in every dialect. Under SqlDialect.DuckDb a DECIMAL(p, s)
        // sums into a DECIMAL(38, s), as in DuckDB 2.0.1 (decided with the user on
        // 2026-12-20); the other dialects keep the argument's type, as Feldera does.
        return t switch
        {
            SqlIntegerType or SqlBigintType when SqlDialectMode.IsDuckDb => new SqlHugeintType(true),
            SqlIntegerType => new SqlBigintType(true),
            SqlBigintType => new SqlBigintType(true),
            SqlHugeintType => new SqlHugeintType(true),
            SqlDecimalType d when SqlDialectMode.IsDuckDb => new SqlDecimalType(38, d.Scale, true),
            SqlDecimalType d => new SqlDecimalType(d.Precision, d.Scale, true),
            SqlRealType => new SqlDoubleType(true),
            SqlDoubleType => new SqlDoubleType(true),
            _ => throw new ResolveException($"SUM not supported on {t.Display}"),
        };
    }

    /// <summary>
    /// <paramref name="aggregates"/> with each <c>AVG</c> of a DECIMAL typed DOUBLE (<see cref="SqlDialect.DuckDb"/>)
    /// marked <see cref="AggregateCall.SumOverCount"/> where DuckDB 2.0.1's optimizer rewrites it to
    /// <c>SUM(x) / COUNT(x)</c> (<c>AvgRewriteRule</c>, <c>aggregate_function_rewriter.cpp</c>), whose DOUBLE has other
    /// digits than its <c>avg</c> function gives: always without GROUP BY (<paramref name="grouped"/> false); with
    /// GROUP BY where <c>SUM(x)</c> or <c>COUNT(x)</c> of the same argument is beside it, or, where <c>x</c> is
    /// provably not NULL (<see cref="ProvablyNotNull"/> over <paramref name="input"/>), a <c>COUNT(*)</c>, or a
    /// <c>COUNT(y)</c> or <c>AVG(y)</c> whose <c>y</c> is. A call written with <c>FILTER</c> is neither rewritten nor
    /// counted, as DuckDB's matcher takes none. Called where an aggregate takes its final grouping: as resolved, and
    /// again where a correlated subquery's aggregate is grouped by the outer values, as DuckDB plans it before it
    /// optimizes.
    /// </summary>
    internal static IReadOnlyList<AggregateCall> MarkDuckDbAverages(
        IReadOnlyList<AggregateCall> aggregates, bool grouped, LogicalPlan input)
    {
        List<AggregateCall>? marked = null;
        for (var i = 0; i < aggregates.Count; i++)
        {
            var call = aggregates[i];
            if (call is not { Kind: AggregateKind.Avg, ResultType: SqlDoubleType, Argument.Type: SqlDecimalType })
            {
                continue;
            }

            var sumOverCount = !call.Filtered && (!grouped || SharesSumOrCount(aggregates, i, input));
            if (sumOverCount != call.SumOverCount)
            {
                marked ??= [.. aggregates];
                marked[i] = call with { SumOverCount = sumOverCount };
            }
        }

        return marked ?? aggregates;
    }

    /// <summary>Whether a grouped <c>AVG</c> at <paramref name="index"/> shares its sum or count with another
    /// aggregate of the list, as <c>AvgRewriteRule.ShouldRewrite</c> decides.</summary>
    private static bool SharesSumOrCount(IReadOnlyList<AggregateCall> aggregates, int index, LogicalPlan input)
    {
        var avg = aggregates[index];
        var notNull = ProvablyNotNull(input, avg.Argument!);
        for (var j = 0; j < aggregates.Count; j++)
        {
            // A sibling written with FILTER never counts, as in DuckDB: its argument is a CASE, which is neither the
            // AVG's argument nor provably not NULL.
            var other = aggregates[j];
            if (j == index)
            {
                continue;
            }

            if (other.Kind is AggregateKind.Sum or AggregateKind.Count && ResolvedExprEqual(other.Argument, avg.Argument))
            {
                return true;
            }

            if (notNull && (other.Kind == AggregateKind.CountStar
                || (other.Kind is AggregateKind.Count or AggregateKind.Avg && ProvablyNotNull(input, other.Argument!))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="e"/>, over the rows of <paramref name="plan"/>, is NULL in no row, as DuckDB 2.0.1's
    /// <c>NotNullExpressionAnalyzer</c> proves it on the plan its <c>AvgRewriteRule</c> sees (bound, its expressions
    /// rewritten and its CTEs inlined, filters not pushed down yet):
    /// <list type="bullet">
    /// <item><description>an expression of no column with a value, as DuckDB folds it first (<c>-0.1</c>, <c>1 + 1</c>,
    /// <c>CAST(0.1 AS DECIMAL(10, 2))</c>); one that is NULL or raises is not;</description></item>
    /// <item><description>a value that a filter rejects NULL in (<see cref="RejectsNull"/>), also an expression it compares
    /// as it is;</description></item>
    /// <item><description>a column that a projection passes, that a table declares NOT NULL, that comes through a view or a
    /// CTE (not a recursive one), or from a side a join keeps where the join is one of DuckDB's comparison joins
    /// (<see cref="IsComparisonJoin"/>; an inner join's condition on one side a filter of that side), an uncorrelated
    /// IN's semi or anti join, or a correlated subquery's join whose delim join DuckDB's planner removes
    /// (<see cref="DuckDbDelim.Eliminated"/>, <see cref="DuckDbDelimOf"/>).</description></item>
    /// </list>
    /// Anything else is not proved: an expression no filter compares, a column of an aggregate, a union, DISTINCT, a
    /// window, VALUES, a cross join (an uncorrelated scalar or EXISTS subquery's too, though the WHERE's other conjuncts,
    /// which DuckDB keeps in a filter above it, prove), a join on other conditions, and anything below a delim join DuckDB
    /// keeps as a CTE (<see cref="DuckDbDelim.Kept"/>), a NOT NULL column included. DuckDB also counts a column its
    /// table's statistics show no NULL in, which depends on the data and which this does not.
    /// </summary>
    internal static bool ProvablyNotNull(LogicalPlan plan, ResolvedExpression e)
    {
        try
        {
            return IsClosed(e)
                ? TryEvaluateClosed(e, out var constant) && constant is not null
                : ColumnProvablyNotNull(plan, e, new HashSet<object>(ReferenceEqualityComparer.Instance));
        }
        catch (Exception ex) when (ex is ResolveException or InvalidOperationException or InvalidCastException
            or NotSupportedException or ArgumentException)
        {
            // The analysis never fails a query (2026-12-21): what it cannot read, it does not prove, as DuckDB's analyzer.
            return false;
        }
    }

    private static bool ColumnProvablyNotNull(LogicalPlan plan, ResolvedExpression e, HashSet<object> seen)
    {
        // A filter proves any expression it compares; every other node only a column. Where DuckDB pushes the filter's
        // conjuncts of the outer columns into a delim join they select for, the join is kept and only the rest prove.
        if (plan is FilterPlan filter)
        {
            if (PushedIntoKeptDelim(filter) is { } remaining)
            {
                return remaining.Any(c => RejectsNull(c, e));
            }

            return RejectsNull(filter.Predicate, e) || ColumnProvablyNotNull(filter.Input, e, seen);
        }

        if (e is not ResolvedColumn column)
        {
            return false;
        }

        switch (plan)
        {
            case ProjectPlan project:
                return ColumnProvablyNotNull(project.Input, project.Projections[column.Index].Expression, seen);
            case JoinPlan join when IsComparisonJoin(join):
                var left = join.Left.Schema.Count;
                var onLeft = column.Index < left;

                // DuckDB plans the conjuncts of an inner join's condition on one side as a filter of that side.
                if (join.JoinType == JoinType.Inner && join.Residual is { } residual
                    && Conjuncts(residual).Any(c => OnOneSide(c, left, onLeft) && RejectsNull(c, column)))
                {
                    return true;
                }

                return onLeft
                    ? join.JoinType is JoinType.Inner or JoinType.LeftOuter && ColumnProvablyNotNull(join.Left, column, seen)
                    : join.JoinType is JoinType.Inner or JoinType.RightOuter
                        && ColumnProvablyNotNull(join.Right, new ResolvedColumn(column.Index - left, column.Type), seen);
            case SemiJoinPlan semi when semi.DuckDbDelim is DuckDbDelim.Eliminated or DuckDbDelim.KeptIfSelected
                || (semi.DuckDbDelim == DuckDbDelim.None && semi.EquiKeys.Count > 0 && semi.EquiKeys.All(static k => k is not NullSafeSemiJoinEqui)):
                // An IN: DuckDB's MARK join; a correlated EXISTS or IN whose delim join DuckDB removes: its comparison join.
                // One DuckDB keeps as a CTE (DuckDbDelim.Kept) proves nothing, not even a NOT NULL column.
                return ColumnProvablyNotNull(semi.IsAnti ? WithoutNotInStatus(semi.Input) : semi.Input, column, seen);
            case CorrelatedScalarSubqueryJoinPlan scalar
                when column.Index < scalar.Input.Schema.Count
                    && (scalar.DuckDbDelim is DuckDbDelim.Eliminated or DuckDbDelim.KeptIfSelected
                        || (scalar.DuckDbDelim == DuckDbDelim.None && scalar.CorrelationKeys.Count > 0
                            && scalar.CorrelationKeys.All(static k => k is not NullSafeSemiJoinEqui)
                            && scalar.EmptyValue is null or ResolvedLiteral { Kind: LiteralKind.Null })):
                // A scalar subquery whose delim join DuckDB removes (its SINGLE join), or a join of DbspNet's own counted by
                // equalities; not one DuckDB keeps as a CTE.
                return ColumnProvablyNotNull(scalar.Input, column, seen);
            case ScalarSubqueryJoinPlan scalar when column.Index < scalar.Input.Schema.Count && scalar.Input is FilterPlan where:
                // An uncorrelated subquery: DuckDB's cross product, which its analyzer reads nothing through; but the
                // WHERE's other conjuncts, which DbspNet filters first, stand in DuckDB's filter above it.
                return RejectsNull(where.Predicate, column);
            case CteScanPlan cte:
                // Each CTE once on a path: a recursive one reads itself, which DuckDB proves nothing through.
                return seen.Add(cte.Cte) && ColumnProvablyNotNull(cte.Cte.Plan, column, seen);
            case ScanPlan scan when _resolving?.TryGetView(scan.TableName, out var view) == true:
                return seen.Add(view!) && ColumnProvablyNotNull(view!, column, seen);
            case ScanPlan scan:
                return !scan.Schema[column.Index].Type.Nullable;
            default:
                return false;
        }
    }

    /// <summary>The input of a <c>NOT IN</c>'s anti join without the status of its subquery and the filter on it
    /// (<see cref="LayerStatusAndFilter"/>), which DuckDB's MARK join does not have: the status of an uncorrelated one would
    /// be a scalar subquery, which proves nothing.</summary>
    private static LogicalPlan WithoutNotInStatus(LogicalPlan input) =>
        input is FilterPlan { Input: ScalarSubqueryJoinPlan or CorrelatedScalarSubqueryJoinPlan } filter && IsHiddenStatus(filter.Input.Schema[^1])
            ? filter.Input is ScalarSubqueryJoinPlan status ? status.Input : filter.Input
            : input;

    /// <summary>
    /// How DuckDB 2.0.1 plans the join of a correlated subquery <paramref name="subquery"/> (resolved, its correlation
    /// references in place) over <paramref name="outer"/>, as its <c>AvgRewriteRule</c> sees it (<see cref="DuckDbDelim"/>).
    /// DuckDB decorrelates it with a delim join, which its planner's <c>DelimJoinCTERewriter</c> rewrites before it
    /// optimizes: the WHERE's conjuncts of the outer columns alone are pushed into the outer side
    /// (<c>PushEligibleFiltersIntoDelimJoinInputs</c>, as DbspNet filters before it lifts), then the join to the
    /// duplicate-eliminated outer values is removed (<c>GeneratedDedupRefEliminator::RemoveJoin</c>) unless the outer
    /// side has a selection (<see cref="DuckDbDomainSelection"/>) and the join is under an aggregate of the subquery or on
    /// the evidence side of a negated mark (<c>Remove</c>, <c>RewriteSubtree</c>: a <c>NOT EXISTS</c> or <c>NOT IN</c>,
    /// <paramref name="negated"/>; an <c>EXISTS</c> in a select list, <paramref name="markInProjection"/>, correlated by one
    /// equality), and the outer side holds no other subquery join unless that one is correlated by other columns and this
    /// one by one equality. A subquery correlated other than by equalities of columns, or whose value over no row is a
    /// count (<paramref name="countValued"/>), keeps it. Kept, the values become a materialized CTE, which DuckDB's
    /// analyzer does not look through.
    /// </summary>
    private DuckDbDelim DuckDbDelimOf(
        LogicalPlan outer, LogicalPlan subquery, OuterScope scope, bool negated, bool markInProjection = false, bool isIn = false,
        bool countValued = false)
    {
        if (!SqlDialectMode.IsDuckDb)
        {
            return DuckDbDelim.None;
        }

        var correlated = FindAllCorrelations(subquery, scope);
        if (countValued || !CorrelatedByColumnEqualities(subquery, scope))
        {
            return DuckDbDelim.Kept;
        }

        // The delim join's conditions are the correlated columns, and an IN's comparison besides.
        var singleEquality = !isIn && correlated.Count == 1;
        var evidence = negated || (markInProjection && singleEquality);
        var keptIfSelected = evidence
            && (!HoldsSubqueryJoin(outer) || (singleEquality && NestedCorrelationOtherThan(outer, correlated)));
        if (CorrelatedUnderAggregate(subquery, scope))
        {
            keptIfSelected = true;
        }

        if (!keptIfSelected)
        {
            return DuckDbDelim.Eliminated;
        }

        // A filter above, of the outer columns alone, that DuckDB pushes in later selects too (KeptIfSelected). What the
        // subquery reads from further out is numbered after the outer columns and is none of them.
        return DuckDbDomainSelection(outer, correlated.Where(i => i < outer.Schema.Count).ToList(), new HashSet<object>(ReferenceEqualityComparer.Instance))
            ? DuckDbDelim.Kept
            : DuckDbDelim.KeptIfSelected;
    }

    /// <summary>
    /// The conjuncts of <paramref name="filter"/> that stay above a delim join below it, where DuckDB's
    /// <c>PushEligibleFiltersIntoDelimJoinInputs</c> pushes the others, those of the join's outer columns alone (through
    /// projections of columns), into its outer side and they select (not only equalities of two columns), which keeps a
    /// join that is <see cref="DuckDbDelim.KeptIfSelected"/>: <c>SELECT … FROM (SELECT t.*, (SELECT MAX(z) FROM u WHERE
    /// u.k = t.k) FROM t) s WHERE x &gt; 0</c>, a select list's subquery under a WHERE (not a WHERE's EXISTS under another
    /// WHERE: DuckDB's filter on its mark stands between). Null where nothing is pushed so.
    /// </summary>
    private static List<ResolvedExpression>? PushedIntoKeptDelim(FilterPlan filter)
    {
        // Each column the filter reads, as a column of the plan below the projections, or -1 where a projection computes it.
        var plan = filter.Input;
        Func<int, int> map = i => i;
        while (plan is ProjectPlan project)
        {
            var outerMap = map;
            map = i => outerMap(i) is var j && j >= 0 && project.Projections[j].Expression is ResolvedColumn c ? c.Index : -1;
            plan = project.Input;
        }

        // Only a scalar subquery's (a select list's) join: an EXISTS's or IN's in a WHERE has DuckDB's filter on its mark
        // between, which nothing is pushed through. DuckDB pushes the filter before it decides whether to keep the delim
        // join, so it is pushed into one kept anyway too (DuckDbDelim.Kept), where it proves nothing (2026-12-21).
        var (outerColumns, kept) = plan is CorrelatedScalarSubqueryJoinPlan { DuckDbDelim: DuckDbDelim.KeptIfSelected or DuckDbDelim.Kept } scalar
            ? (scalar.Input.Schema.Count, scalar.DuckDbDelim == DuckDbDelim.Kept)
            : (-1, false);
        if (outerColumns < 0)
        {
            return null;
        }

        var remaining = new List<ResolvedExpression>();
        var selects = false;
        foreach (var conjunct in Conjuncts(filter.Predicate))
        {
            var columns = ExpressionRewriter.CollectColumnIndices(conjunct);
            var pushed = columns.Count > 0 && ExpressionRewriter.CollectCorrelationIndices(conjunct).Count == 0
                && columns.All(i => map(i) is var j && j >= 0 && j < outerColumns);
            if (!pushed)
            {
                remaining.Add(conjunct);
            }
            else if (conjunct is not ResolvedBinary { Operator: BinaryOperator.Equal, Left: ResolvedColumn, Right: ResolvedColumn })
            {
                selects = true;
            }
        }

        return selects || kept ? remaining : null;
    }

    /// <summary>Whether every correlation reference of <paramref name="subquery"/> is one side of an equality conjunct
    /// whose other side is a column (<c>u.k = t.k</c>), with no cast on either: the delim join DuckDB can remove.</summary>
    private static bool CorrelatedByColumnEqualities(LogicalPlan subquery, OuterScope scope)
    {
        var ok = true;
        // DuckDB keeps the outer values for a CTE that reads them.
        void ByName(LogicalPlan relation) => ok &= FindAllCorrelations(relation, scope).Count == 0;
        WalkResolvedExpressions(subquery, e =>
        {
            foreach (var conjunct in Conjuncts(e))
            {
                var isEquality = conjunct is ResolvedBinary { Operator: BinaryOperator.Equal } eq
                    && ((eq.Left, eq.Right) is (ResolvedCorrelationRef, ResolvedColumn) or (ResolvedColumn, ResolvedCorrelationRef));
                if (!isEquality && ExpressionRewriter.CollectCorrelationIndices(conjunct).Count > 0)
                {
                    ok = false;
                }
            }
        }, ByName);
        return ok;
    }

    /// <summary>Whether an aggregate of <paramref name="plan"/> reads a correlated input: DuckDB's join to the outer
    /// values is then under it, as in <c>(SELECT MAX(z) FROM u WHERE u.k = t.k)</c>.</summary>
    private static bool CorrelatedUnderAggregate(LogicalPlan plan, OuterScope scope) =>
        plan is AggregatePlan a && FindAllCorrelations(a.Input, scope).Count > 0
        || PlanColumnLiveness.Children(plan).Any(p => CorrelatedUnderAggregate(p, scope));

    /// <summary>
    /// Whether the outer side <paramref name="plan"/> of a delim join has a selection, as DuckDB's
    /// <c>HasDelimiterDomainSelection</c> finds one on its plan before it optimizes: a filter with a conjunct other than
    /// an equality of two columns (a WHERE's, a HAVING's, a view's, an inner join's condition on one side, which
    /// DuckDB plans as a filter of that side), anywhere below but in a subquery's side of a semi, anti or mark join, in
    /// the inner side of an outer join the correlated columns do not read, and in a CTE (DuckDB reads one by reference
    /// there; it inlines it later). <paramref name="correlated"/>: the correlated columns of <paramref name="plan"/>, or
    /// null where they could not be traced (then no side is skipped).
    /// </summary>
    private static bool DuckDbDomainSelection(LogicalPlan plan, IReadOnlyCollection<int>? correlated, HashSet<object> seen)
    {
        switch (plan)
        {
            case FilterPlan filter:
                return !Conjuncts(filter.Predicate).All(c =>
                        c is ResolvedBinary { Operator: BinaryOperator.Equal, Left: ResolvedColumn, Right: ResolvedColumn })
                    || DuckDbDomainSelection(filter.Input, correlated, seen);
            case TemporalFilterPlan:
                return true;
            case ProjectPlan project:
                return DuckDbDomainSelection(project.Input, Trace(correlated, i => project.Projections[i].Expression), seen);
            case AggregatePlan aggregate:
                return DuckDbDomainSelection(aggregate.Input, Trace(correlated, i => i < aggregate.GroupKeys.Count ? aggregate.GroupKeys[i] : null), seen);
            case JoinPlan join:
                var left = join.Left.Schema.Count;
                if (join.JoinType == JoinType.Inner && join.Residual is { } residual
                    && Conjuncts(residual).Any(c => JoinSideOf(c, left) is 1 or 2))
                {
                    return true;
                }

                var onLeft = correlated?.Where(i => i < left).ToList();
                var onRight = correlated?.Where(i => i >= left).Select(i => i - left).ToList();

                // The inner side of an outer join is skipped where the correlated columns are all of the other side.
                var skipRight = join.JoinType == JoinType.LeftOuter && onRight is { Count: 0 } && onLeft is { Count: > 0 };
                var skipLeft = join.JoinType == JoinType.RightOuter && onLeft is { Count: 0 } && onRight is { Count: > 0 };
                return (!skipLeft && DuckDbDomainSelection(join.Left, onLeft, seen))
                    || (!skipRight && DuckDbDomainSelection(join.Right, onRight, seen));
            case SemiJoinPlan semi:
                return DuckDbDomainSelection(semi.IsAnti ? WithoutNotInStatus(semi.Input) : semi.Input, correlated, seen);
            case CorrelatedScalarSubqueryJoinPlan scalar:
                return DuckDbDomainSelection(scalar.Input, correlated?.Where(i => i < scalar.Input.Schema.Count).ToList(), seen);
            case ScalarSubqueryJoinPlan scalar:
                return DuckDbDomainSelection(scalar.Input, correlated?.Where(i => i < scalar.Input.Schema.Count).ToList(), seen);
            case CteScanPlan or ValuesPlan:
                return false;
            case ScanPlan scan when _resolving?.TryGetView(scan.TableName, out var view) == true:
                return seen.Add(view!) && DuckDbDomainSelection(view!, correlated, seen);
            case ScanPlan:
                return false;
            default:
                return PlanColumnLiveness.Children(plan).Any(c => DuckDbDomainSelection(c, null, seen));
        }

        static List<int>? Trace(IReadOnlyCollection<int>? columns, Func<int, ResolvedExpression?> expression)
        {
            if (columns is null)
            {
                return null;
            }

            var traced = new List<int>();
            foreach (var i in columns)
            {
                if (expression(i) is not { } e)
                {
                    return null;
                }

                traced.AddRange(ExpressionRewriter.CollectColumnIndices(e));
            }

            return traced;
        }
    }

    /// <summary>Whether <paramref name="plan"/> holds a subquery's join (DuckDB's <c>ContainsSubqueryJoin</c>: a mark,
    /// semi, anti or single join): an IN's, an EXISTS's or a correlated scalar subquery's.</summary>
    private static bool HoldsSubqueryJoin(LogicalPlan plan) =>
        plan is SemiJoinPlan or CorrelatedScalarSubqueryJoinPlan
        || (plan is not CteScanPlan && PlanColumnLiveness.Children(plan).Any(HoldsSubqueryJoin));

    /// <summary>Whether a correlated subquery's join in <paramref name="plan"/> reads an outer column other than
    /// <paramref name="correlated"/> (DuckDB's <c>NestedDelimJoinUsesAdditionalCorrelation</c>).</summary>
    private static bool NestedCorrelationOtherThan(LogicalPlan plan, IReadOnlySet<int> correlated)
    {
        var keys = plan switch
        {
            SemiJoinPlan { DuckDbDelim: not DuckDbDelim.None } semi => semi.EquiKeys,
            CorrelatedScalarSubqueryJoinPlan { DuckDbDelim: not DuckDbDelim.None } scalar => scalar.CorrelationKeys,
            _ => null,
        };
        if (keys is not null && keys.Any(k => ExpressionRewriter.CollectColumnIndices(k.OuterKey).Any(i => !correlated.Contains(i))))
        {
            return true;
        }

        return plan is not CteScanPlan && PlanColumnLiveness.Children(plan).Any(c => NestedCorrelationOtherThan(c, correlated));
    }

    /// <summary>
    /// Whether DuckDB plans <paramref name="join"/> as a comparison join (<c>LogicalComparisonJoin::CreateJoin</c>), which
    /// its analyzer looks through: a join whose condition has a comparison (<c>=</c>, <c>&lt;&gt;</c>, <c>&lt;</c>,
    /// <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>) of an expression of one side with one of the other. A cross join (a comma in
    /// FROM, its WHERE a filter above it) and a join on other conditions only (<c>ON a.k + b.k &gt; 0</c>, an OR, a
    /// condition of one side) are not.
    /// </summary>
    private static bool IsComparisonJoin(JoinPlan join)
    {
        if (join.EquiKeys.Count > 0)
        {
            return true;
        }

        var left = join.Left.Schema.Count;
        return join.Residual is { } residual && Conjuncts(residual).Any(c =>
            c is ResolvedBinary comparison && IsDuckDbComparison(comparison)
            && JoinSideOf(comparison, left) == 3
            && JoinSideOf(comparison.Left, left) != 3 && JoinSideOf(comparison.Right, left) != 3
            && JoinSideOf(comparison.Left, left) != JoinSideOf(comparison.Right, left));
    }

    /// <summary>The sides of a join <paramref name="e"/> reads, as bits: 1 the left (columns below
    /// <paramref name="left"/>), 2 the right, 0 neither.</summary>
    private static int JoinSideOf(ResolvedExpression e, int left) =>
        ExpressionRewriter.CollectColumnIndices(e).Aggregate(0, (side, i) => side | (i < left ? 1 : 2));

    private static bool OnOneSide(ResolvedExpression conjunct, int left, bool onLeft) =>
        JoinSideOf(conjunct, left) == (onLeft ? 1 : 2);

    private static IEnumerable<ResolvedExpression> Conjuncts(ResolvedExpression e) =>
        e is ResolvedBinary { Operator: BinaryOperator.And } and_ ? Conjuncts(and_.Left).Concat(Conjuncts(and_.Right)) : [e];

    /// <summary>
    /// Whether <paramref name="predicate"/> holds in no row where <paramref name="e"/> is NULL, as DuckDB's
    /// <c>FilterRejectsNull</c> reads it after its expression rewriter: a comparison with <paramref name="e"/> as one
    /// side (<see cref="ComparisonRejectsNull"/>), <c>IS NOT NULL</c> of it (<c>e IS DISTINCT FROM NULL</c> of a column
    /// too, which the parser writes so), an AND with such a conjunct, an OR of such disjuncts, a NOT of a comparison or
    /// of NOT (DuckDB negates the comparison) and of an AND or OR that cannot raise (De Morgan's dual). DuckDB's rewriter
    /// folds constants first (<c>ConjunctionSimplificationRule</c>: TRUE leaves an AND, FALSE an OR, so do NULL of an OR
    /// at the filter's root, <paramref name="atRoot"/>; FALSE makes an AND FALSE, TRUE an OR TRUE;
    /// <c>CaseSimplificationRule</c>: a CASE whose WHENs fold is its THEN or ELSE), and at the root reads
    /// <c>cmp IS TRUE</c> and <c>cmp IS FALSE</c> as <c>cmp</c> and its negation (<c>ComparisonSimplificationRule</c>; the
    /// parser writes them <c>COALESCE(cmp, false)</c> and <c>NOT COALESCE(cmp, true)</c>, marked
    /// <see cref="ResolvedFunctionCall.DuckDbTruthTest"/>; a COALESCE written proves nothing). Not a BETWEEN (DuckDB keeps it whole), <c>NOT (x IS NULL)</c>, <c>IS DISTINCT FROM</c>
    /// otherwise, <c>IN</c>, another CASE or function.
    /// </summary>
    private static bool RejectsNull(ResolvedExpression predicate, ResolvedExpression e, bool atRoot = true) => predicate switch
    {
        ResolvedBinary { Operator: BinaryOperator.And } and_ =>
            ConstantBoolean(and_.Left) is not false && ConstantBoolean(and_.Right) is not false
            && (RejectsNull(and_.Left, e, atRoot) || RejectsNull(and_.Right, e, atRoot)),
        ResolvedBinary { Operator: BinaryOperator.Or } or_ => DisjunctionRejectsNull(or_, e, atRoot),
        ResolvedUnary { Operator: UnaryOperator.Not, Operand: ResolvedFunctionCall { DuckDbTruthTest: true, Arguments: [ResolvedBinary negated, ResolvedLiteral { Value: true }] } }
            when atRoot && IsDuckDbComparison(negated) => ComparisonRejectsNull(negated, e),
        ResolvedUnary { Operator: UnaryOperator.Not } not => NegationRejectsNull(not.Operand, e, atRoot),
        ResolvedIsNull { Negated: true } isNotNull => ResolvedExprEqual(isNotNull.Operand, e),
        ResolvedBinary comparison when IsDuckDbComparison(comparison) => ComparisonRejectsNull(comparison, e),
        ResolvedFunctionCall { DuckDbTruthTest: true, Arguments: [ResolvedBinary comparison, ResolvedLiteral { Value: false }] }
            when atRoot && IsDuckDbComparison(comparison) => ComparisonRejectsNull(comparison, e),
        ResolvedCaseWhen caseWhen when FoldedCase(caseWhen) is { } chosen => RejectsNull(chosen, e, atRoot),
        _ => false,
    };

    /// <summary>An OR after DuckDB drops its FALSE disjuncts (and its NULL ones at the filter's root,
    /// <paramref name="atRoot"/>): every disjunct left rejects NULL; one that folds to TRUE makes it TRUE, which rejects
    /// nothing.</summary>
    private static bool DisjunctionRejectsNull(ResolvedBinary or, ResolvedExpression e, bool atRoot)
    {
        static IEnumerable<ResolvedExpression> Disjuncts(ResolvedExpression d) =>
            d is ResolvedBinary { Operator: BinaryOperator.Or } o ? Disjuncts(o.Left).Concat(Disjuncts(o.Right)) : [d];

        var left = new List<ResolvedExpression>();
        foreach (var disjunct in Disjuncts(or))
        {
            if (IsClosed(disjunct) && TryEvaluateClosed(disjunct, out var value))
            {
                if (value is true)
                {
                    return false;
                }

                if (value is false || atRoot)
                {
                    continue;
                }
            }

            left.Add(disjunct);
        }

        return left.Count > 0 && left.All(d => RejectsNull(d, e, atRoot: false));
    }

    /// <summary>The value of a boolean expression of no column, as DuckDB folds it; null where it is not one.</summary>
    private static bool? ConstantBoolean(ResolvedExpression e) =>
        IsClosed(e) && TryEvaluateClosed(e, out var value) && value is bool b ? b : null;

    /// <summary>A CASE as DuckDB's <c>CaseSimplificationRule</c> folds it where its WHENs are constants: the THEN of the
    /// first that holds after only ones that do not (FALSE or NULL), or the ELSE (NULL where none) after only such; null
    /// where a WHEN before is not a constant.</summary>
    private static ResolvedExpression? FoldedCase(ResolvedCaseWhen caseWhen)
    {
        foreach (var when in caseWhen.Whens)
        {
            if (!IsClosed(when.Condition) || !TryEvaluateClosed(when.Condition, out var holds))
            {
                return null;
            }

            if (holds is true)
            {
                return when.Result;
            }
        }

        return caseWhen.ElseResult ?? new ResolvedLiteral(LiteralKind.Null, null, caseWhen.Type.WithNullable(true));
    }

    /// <summary>Whether NOT <paramref name="negated"/> rejects NULL in <paramref name="e"/>, after DuckDB's
    /// <c>NotComparisonSimplificationRule</c> and <c>NotConjunctionSimplificationRule</c>.</summary>
    private static bool NegationRejectsNull(ResolvedExpression negated, ResolvedExpression e, bool atRoot = false) => negated switch
    {
        ResolvedBinary comparison when IsDuckDbComparison(comparison) => ComparisonRejectsNull(comparison, e),
        ResolvedBinary { Operator: BinaryOperator.And } and_ when !CanRaise(and_) && (IsClosed(and_.Left) || IsClosed(and_.Right)) =>
            NegatedConjunctionWithConstantRejectsNull(and_, e, atRoot),
        ResolvedBinary { Operator: BinaryOperator.And } and_ when !CanRaise(and_) =>
            NegationRejectsNull(and_.Left, e) && NegationRejectsNull(and_.Right, e),
        ResolvedBinary { Operator: BinaryOperator.Or } or_ when !CanRaise(or_) =>
            NegationRejectsNull(or_.Left, e) || NegationRejectsNull(or_.Right, e),
        ResolvedUnary { Operator: UnaryOperator.Not, Operand: ResolvedBinary inner }
            when IsDuckDbComparison(inner) || inner.Operator is BinaryOperator.And or BinaryOperator.Or => RejectsNull(inner, e),
        _ => false,
    };

    /// <summary>NOT of an AND with a constant side, which DuckDB writes as the OR of the negations and folds: a side TRUE
    /// (its negation FALSE) or, at the filter's root, NULL drops out of the OR (<c>NOT (x &lt;= 0 AND NULL)</c> is
    /// <c>x &gt; 0</c>); a side FALSE makes it TRUE, which rejects nothing.</summary>
    private static bool NegatedConjunctionWithConstantRejectsNull(ResolvedBinary and, ResolvedExpression e, bool atRoot)
    {
        var (constant, rest) = IsClosed(and.Right) ? (and.Right, and.Left) : (and.Left, and.Right);
        if (!TryEvaluateClosed(constant, out var value))
        {
            return NegationRejectsNull(and.Left, e) && NegationRejectsNull(and.Right, e);
        }

        return value is true || (value is null && atRoot) ? NegationRejectsNull(rest, e) : false;
    }

    /// <summary>A comparison DuckDB binds as one (<c>BoundComparisonExpression</c>): not one the parser made of a
    /// BETWEEN.</summary>
    private static bool IsDuckDbComparison(ResolvedBinary b) =>
        b.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.Less or BinaryOperator.LessEqual
            or BinaryOperator.Greater or BinaryOperator.GreaterEqual
        && !b.DuckDbBetween;

    /// <summary>
    /// Whether a comparison rejects NULL in <paramref name="e"/>: one of its sides is <paramref name="e"/> after DuckDB's
    /// binder and rewriter (<see cref="SideIs"/>). A comparison with a NULL constant is a NULL constant, which rejects every
    /// row; one of a comparison with a boolean constant (<c>(x &gt; 0) = true</c>) is that comparison.
    /// </summary>
    private static bool ComparisonRejectsNull(ResolvedBinary comparison, ResolvedExpression e)
    {
        var leftConstant = IsClosed(comparison.Left) && TryEvaluateClosed(comparison.Left, out var l) ? new Constant(l) : null;
        var rightConstant = IsClosed(comparison.Right) && TryEvaluateClosed(comparison.Right, out var r) ? new Constant(r) : null;
        if (leftConstant is { Value: null } || rightConstant is { Value: null })
        {
            return true;
        }

        // cmp = true is cmp, cmp = false is its negation (ComparisonSimplificationRule), either way round.
        if (comparison.Operator == BinaryOperator.Equal
            && (comparison.Left, rightConstant?.Value) is (ResolvedBinary inner, bool) && IsDuckDbComparison(inner))
        {
            return ComparisonRejectsNull(inner, e);
        }

        if (comparison.Operator == BinaryOperator.Equal
            && (comparison.Right, leftConstant?.Value) is (ResolvedBinary innerRight, bool) && IsDuckDbComparison(innerRight))
        {
            return ComparisonRejectsNull(innerRight, e);
        }

        return SideIs(comparison.Left, comparison.Right, rightConstant, e)
            || SideIs(comparison.Right, comparison.Left, leftConstant, e);
    }

    /// <summary>
    /// Whether DuckDB's side <paramref name="side"/> of a comparison is <paramref name="e"/> itself, as its
    /// <c>FilterRejectsNull</c> requires. Where DbspNet leaves <paramref name="e"/> as it is, DuckDB's binder does too,
    /// unless its common type of two values is wider than <paramref name="e"/>'s (<see cref="DuckDbKeepsSide"/>; a
    /// constant it can cast back, below). Where a cast covers <paramref name="e"/> (one DbspNet put to the common type,
    /// or one written), DuckDB's <c>ComparisonSimplificationRule</c> moves it onto the other side where that is a
    /// constant, the cast is invertible (a widening DECIMAL or integer, an INTEGER to DOUBLE) and the constant has the
    /// same value in <paramref name="e"/>'s type (<c>x &gt; 0.5</c> of a <c>DECIMAL(5, 2)</c> does; <c>x &gt; 0.001</c>,
    /// <c>x &lt; 1000</c>, <c>x &gt; 0.5e0</c> and <c>CAST(x AS INTEGER) &gt; 0</c> do not). A cast that is
    /// <paramref name="e"/> itself moves too, so the filter then compares its operand, not <paramref name="e"/>.
    /// </summary>
    private static bool SideIs(ResolvedExpression side, ResolvedExpression other, Constant? constant, ResolvedExpression e)
    {
        side = WithoutRepeatedArgument(side);
        if (constant is null)
        {
            return ResolvedExprEqual(side, e) && DuckDbKeepsSide(e.Type, OperandTypeBeforeCast(other));
        }

        // Against a constant DuckDB's rewriter moves every cast it can off the side onto the constant
        // (ComparisonSimplificationRule, to a fixpoint), the resolver's casts to the common type and the ones written
        // alike: CAST(x AS VARCHAR) > '0' proves nothing, CAST(x AS DECIMAL(38,2)) > 1.00 proves x, not the cast. A
        // negation of an exact number moves too (MoveUnaryMinusRule: -x < 0 is x > 0), where the negated constant keeps
        // its value in the negation's type. The side left at the end is the one the filter compares.
        var value = constant.Value;
        while (true)
        {
            switch (side)
            {
                case ResolvedCast { Safe: false } cast when CastMovesToConstant(cast.Operand.Type, cast.Type, value, other.Type):
                    side = WithoutRepeatedArgument(cast.Operand);
                    continue;
                case ResolvedUnary { Operator: UnaryOperator.Negate, Type: SqlDecimalType or SqlIntegerType or SqlBigintType or SqlHugeintType } negation
                    when Negated(value) is { } negated && SameValueIn(negated, other.Type, negation.Type):
                    value = negated;
                    side = WithoutRepeatedArgument(negation.Operand);
                    continue;
            }

            // Each cast moved and each negation checked its constant: the side left is the filter's.
            return ResolvedExprEqual(side, e);
        }
    }

    /// <summary><paramref name="e"/> without a <c>GREATEST</c> or <c>LEAST</c> of one argument twice, which DuckDB's
    /// <c>LeastGreatestSimplificationRule</c> reads as that argument.</summary>
    private static ResolvedExpression WithoutRepeatedArgument(ResolvedExpression e) =>
        e is ResolvedFunctionCall { FunctionName: "greatest" or "least", Arguments: [var a, var b] } && ResolvedExprEqual(a, b)
            && SameTypeIgnoringNullable(a.Type, e.Type) && !IsVolatile(a)
            ? WithoutRepeatedArgument(a)
            : e;

    private static bool IsVolatile(ResolvedExpression e) =>
        e is ResolvedFunctionCall { FunctionName: "random" or "rand" or "uuid" or "gen_random_uuid" or "nextval" }
        || ExpressionChildren(e).Any(IsVolatile);

    private static IEnumerable<ResolvedExpression> ExpressionChildren(ResolvedExpression e) => e switch
    {
        ResolvedBinary b => [b.Left, b.Right],
        ResolvedUnary u => [u.Operand],
        ResolvedIsNull n => [n.Operand],
        ResolvedCast c => [c.Operand],
        ResolvedFunctionCall f => f.Arguments,
        ResolvedInList i => [i.Probe, .. i.Values],
        ResolvedCaseWhen w => [.. w.Whens.SelectMany(c => new[] { c.Condition, c.Result }), .. (w.ElseResult is null ? [] : new[] { w.ElseResult })],
        ResolvedLambda l => [l.Body],
        _ => [],
    };

    /// <summary>A constant's negation as an exact number; null for a floating-point one, which DuckDB guards against NaN.</summary>
    private static object? Negated(object? value) => value switch
    {
        Decimal128 d => new Decimal128(-d.Mantissa),
        int i => -(long)i,
        long l => -(Int128)l,
        Int128 h => -h,
        _ => null,
    };

    /// <summary>A constant's value, NULL included (<see cref="TryEvaluateClosed"/>).</summary>
    private sealed record Constant(object? Value);

    /// <summary>A comparison's other operand's type before the resolver cast it to the comparison's common type
    /// (<see cref="ResolvedCast.Coercion"/>); a cast that was written is DuckDB's operand as it is
    /// (<c>x &gt; CAST(i AS DECIMAL(5,2))</c> compares two <c>DECIMAL(5,2)</c>s).</summary>
    private static SqlType OperandTypeBeforeCast(ResolvedExpression other) =>
        other is ResolvedCast { Safe: false, Coercion: true } cast ? cast.Operand.Type : other.Type;

    /// <summary>
    /// Whether DuckDB's binder leaves a value of type <paramref name="type"/> uncast where it is compared with one of
    /// type <paramref name="other"/>: their common type (<see cref="DuckDbCommonNumber"/>) is <paramref name="type"/>; a
    /// DOUBLE takes anything numeric, a REAL anything but a DOUBLE. Other types are DbspNet's common type, which leaves
    /// the value uncast here.
    /// </summary>
    private static bool DuckDbKeepsSide(SqlType type, SqlType other) =>
        DuckDbCommonNumber(type, other) is { } common
            ? SameTypeIgnoringNullable(common, type)
            : (type, other) switch
            {
                (SqlDecimalType or SqlIntegerType or SqlBigintType or SqlHugeintType, SqlRealType or SqlDoubleType) => false,
                (SqlRealType, SqlDoubleType) => false,
                _ => true,
            };

    /// <summary>
    /// DuckDB's common type of two DECIMALs or integers, to which its binder casts both sides of a comparison
    /// (<c>BoundComparisonExpression::TryBindComparison</c>): two DECIMALs have the most digits before the point and the
    /// largest scale, past 38 digits a width of 38 and the scale kept (a comparison does not cut it, as a COALESCE does:
    /// a <c>DECIMAL(38,2)</c> beside a <c>DECIMAL(38,0)</c> stays as it is, 2026-12-21); an integer (10 digits, a BIGINT
    /// 19, a HUGEINT 38) widens a DECIMAL before the point only (<c>DecimalSizeCheck</c>); two integers are the wider.
    /// Null for any other pair.
    /// </summary>
    private static SqlType? DuckDbCommonNumber(SqlType a, SqlType b)
    {
        static int? Digits(SqlType t) => t switch
        {
            SqlIntegerType => 10,
            SqlBigintType => 19,
            SqlHugeintType => 38,
            _ => null,
        };

        switch (a, b)
        {
            case (SqlDecimalType x, SqlDecimalType y):
                var digits = Math.Max(x.Precision - x.Scale, y.Precision - y.Scale);
                var scale = Math.Max(x.Scale, y.Scale);
                return new SqlDecimalType(Math.Min(digits + scale, 38), scale, true);
            case (SqlDecimalType x, _) when Digits(b) is { } integerDigits:
                return integerDigits > x.Precision - x.Scale ? new SqlDecimalType(Math.Min(integerDigits + x.Scale, 38), x.Scale, true) : x;
            case (_, SqlDecimalType) when Digits(a) is not null:
                return DuckDbCommonNumber(b, a);
            default:
                return Digits(a) is { } da && Digits(b) is { } db ? (da >= db ? a : b) : null;
        }
    }

    /// <summary>
    /// Whether DuckDB's <c>ComparisonSimplificationRule</c> moves a cast from <paramref name="source"/> to
    /// <paramref name="target"/> off a column onto a constant <paramref name="value"/> (of type
    /// <paramref name="valueType"/>): the cast is invertible (<c>BoundCastExpression::CastIsInvertible</c>: a DECIMAL or
    /// integer to a DECIMAL that keeps its scale and its digits before the point, an integer to an integer no narrower,
    /// or an INTEGER to a DOUBLE), and the constant casts back to <paramref name="source"/> keeping its value
    /// (<c>ConstantCastIsInvertible</c>; an integer cast to a DECIMAL never does). The resolver's cast to the comparison's
    /// type is DuckDB's (<see cref="DuckDbCommonNumber"/>), so at 38 digits it narrows the digits before the point as
    /// DuckDB's does, and does not move either (<c>z &gt; 1.000</c> of a <c>DECIMAL(38,2)</c>, 2026-12-21).
    /// </summary>
    private static bool CastMovesToConstant(SqlType source, SqlType target, object? value, SqlType valueType) => (source, target) switch
    {
        (SqlDecimalType s, SqlDecimalType t) =>
            t.Scale >= s.Scale && t.Precision - t.Scale >= s.Precision - s.Scale && SameValueIn(value, valueType, source),
        (SqlIntegerType or SqlBigintType or SqlHugeintType, SqlIntegerType or SqlBigintType or SqlHugeintType) =>
            IntegerBits(target) >= IntegerBits(source) && SameValueIn(value, valueType, source),
        (SqlIntegerType, SqlDoubleType) => SameValueIn(value, valueType, source),
        _ => false,
    };

    private static int IntegerBits(SqlType t) => t switch
    {
        SqlIntegerType => 32,
        SqlBigintType => 64,
        _ => 128,
    };

    /// <summary>
    /// Whether a constant <paramref name="value"/> of type <paramref name="valueType"/> keeps its value in
    /// <paramref name="type"/> (DuckDB's strict cast and its round trip): a number in a DECIMAL that holds its digits
    /// before the point and after it, an integer value in an integer type's range; any number in a DOUBLE or REAL, which
    /// DuckDB compares in; anything else in its own type.
    /// </summary>
    private static bool SameValueIn(object? value, SqlType valueType, SqlType type)
    {
        if (value is null)
        {
            return true;
        }

        (Int128 Mantissa, int Scale)? exact = value switch
        {
            Decimal128 d when valueType is SqlDecimalType dt => (d.Mantissa, dt.Scale),
            int i => (i, 0),
            long l => (l, 0),
            Int128 h => (h, 0),
            _ => null,
        };
        switch (type)
        {
            case SqlRealType or SqlDoubleType:
                return exact is not null || value is double or float;
            case SqlDecimalType d:
                if (exact is not { } dec)
                {
                    return false;
                }

                var (mantissa, scale) = dec;
                for (; scale > d.Scale; scale--)
                {
                    if (mantissa % 10 != 0)
                    {
                        return false;
                    }

                    mantissa /= 10;
                }

                return Int128.Abs(mantissa) < Int128Pow10(d.Precision - d.Scale + scale);
            case SqlIntegerType or SqlBigintType or SqlHugeintType:
                if (exact is not { } whole || (whole.Scale > 0 && whole.Mantissa % Int128Pow10(whole.Scale) != 0))
                {
                    return false;
                }

                var integer = whole.Mantissa / Int128Pow10(whole.Scale);
                return type switch
                {
                    SqlIntegerType => integer >= int.MinValue && integer <= int.MaxValue,
                    SqlBigintType => integer >= long.MinValue && integer <= long.MaxValue,
                    _ => true,
                };
            default:
                return exact is null;
        }
    }

    /// <summary>Whether DuckDB's <c>Expression::CanThrow</c> may hold for <paramref name="e"/>, which keeps its
    /// <c>NotConjunctionSimplificationRule</c> off: arithmetic, a function, a cast that can fail (to a DECIMAL that
    /// does not hold every value of its operand, from text, from a floating-point number, a narrowing).</summary>
    private static bool CanRaise(ResolvedExpression e) => e switch
    {
        ResolvedColumn or ResolvedLiteral or ResolvedCorrelationRef => false,
        // A constant DuckDB folds (a literal's cast to the comparison's type) raises nothing.
        _ when IsClosed(e) && TryEvaluateClosed(e, out _) => false,
        ResolvedIsNull n => CanRaise(n.Operand),
        ResolvedUnary { Operator: UnaryOperator.Not } u => CanRaise(u.Operand),
        ResolvedBinary b when b.Operator is BinaryOperator.And or BinaryOperator.Or || IsDuckDbComparison(b) || b.DuckDbBetween =>
            CanRaise(b.Left) || CanRaise(b.Right),
        ResolvedCast { Safe: false } c =>
            c.NarrowIntegerBits != 0 || c.NestedNarrowing is not null || CastCanRaise(c.Operand.Type, c.Type) || CanRaise(c.Operand),
        _ => true,
    };

    private static bool CastCanRaise(SqlType source, SqlType target) => (source, target) switch
    {
        _ when SameTypeIgnoringNullable(source, target) => false,
        (_, SqlVarcharType) => false,
        (SqlDecimalType s, SqlDecimalType t) => t.Scale < s.Scale || t.Precision - t.Scale < s.Precision - s.Scale,
        (SqlIntegerType or SqlBigintType or SqlHugeintType, SqlDecimalType t) =>
            source is SqlHugeintType || t.Precision - t.Scale < (source is SqlIntegerType ? 10 : 19),
        (SqlIntegerType or SqlBigintType or SqlHugeintType, SqlIntegerType or SqlBigintType or SqlHugeintType) =>
            IntegerBits(target) < IntegerBits(source),
        (SqlIntegerType or SqlBigintType or SqlHugeintType or SqlDecimalType, SqlDoubleType) => false,
        _ => true,
    };

    private static bool IsClosed(ResolvedExpression e) =>
        ExpressionRewriter.CollectColumnIndices(e).Count == 0 && ExpressionRewriter.CollectCorrelationIndices(e).Count == 0;

    /// <summary>The value of an expression of no column, as DuckDB's expression rewriter folds such an expression into a
    /// constant before it optimizes aggregates; false where it raises, which DuckDB leaves unfolded.</summary>
    private static bool TryEvaluateClosed(ResolvedExpression e, out object? value)
    {
        try
        {
            value = ExpressionCompiler.CompileScalar(e)([]);
            return true;
        }
        catch (Exception ex) when (ex is ArithmeticException or FormatException or ArgumentException
            or InvalidOperationException or InvalidCastException or NotSupportedException)
        {
            value = null;
            return false;
        }
    }

    // Structural equality on *resolved* scalar expressions — used to dedup
    // AggregateCalls (see AggregateKey). Like AstEqual below, record auto-equality
    // is unusable for the collection-bearing resolved nodes
    // (ResolvedCaseWhen.Whens, ResolvedFunctionCall.Arguments,
    // ResolvedInList.Values), which compare their lists by reference. Hence an
    // explicit recursive walk; leaf nodes (Column/Literal/CorrelationRef) and any
    // unlisted node fall back to record equality, which is correct for them and a
    // safe — merely non-deduping — default for anything else. Types are compared
    // with their STRUCT field names as written (SqlType.EqualsExactly): a value's
    // text shows them, so string_agg(CAST({Abc: i} AS VARCHAR)) is not
    // string_agg(CAST({abc: i} AS VARCHAR)) (2026-12-21).
    private static bool ResolvedExprEqual(ResolvedExpression? a, ResolvedExpression? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || !a.Type.EqualsExactly(b.Type))
        {
            return false;
        }

        switch (a, b)
        {
            case (ResolvedBinary x, ResolvedBinary y):
                // DIV_NULL(a, b) is a / b that is NULL where the division raises; DuckDB's // and % raise naming
                // their text, which a shared node must keep.
                return x.Operator == y.Operator
                    && x.NullOnArithmeticError == y.NullOnArithmeticError
                    && string.Equals(x.DuckDbDivision, y.DuckDbDivision, StringComparison.Ordinal)
                    && ResolvedExprEqual(x.Left, y.Left)
                    && ResolvedExprEqual(x.Right, y.Right);
            case (ResolvedUnary x, ResolvedUnary y):
                return x.Operator == y.Operator && ResolvedExprEqual(x.Operand, y.Operand);
            case (ResolvedIsNull x, ResolvedIsNull y):
                return x.Negated == y.Negated && ResolvedExprEqual(x.Operand, y.Operand);
            case (ResolvedCast x, ResolvedCast y):
                // A SMALLINT / TINYINT cast is typed INTEGER but checks its range, and a strict
                // integer parse raises where a rounding one doesn't (docs/design-data-errors.md).
                return x.Safe == y.Safe
                    && x.NarrowIntegerBits == y.NarrowIntegerBits
                    && x.NestedNarrowing == y.NestedNarrowing
                    && x.StrictIntegerText == y.StrictIntegerText
                    && x.DuckDbText == y.DuckDbText
                    && ResolvedExprEqual(x.Operand, y.Operand);
            case (ResolvedFunctionCall x, ResolvedFunctionCall y):
                return string.Equals(x.FunctionName, y.FunctionName, StringComparison.Ordinal)
                    && x.Dialect == y.Dialect
                    && ResolvedListEqual(x.Arguments, y.Arguments);
            case (ResolvedInList x, ResolvedInList y):
                return x.IsNegated == y.IsNegated
                    && ResolvedExprEqual(x.Probe, y.Probe)
                    && ResolvedListEqual(x.Values, y.Values);
            case (ResolvedLambda x, ResolvedLambda y):
                return x.Parameters.Count == y.Parameters.Count
                    && x.Parameters.Zip(y.Parameters).All(p => p.First.EqualsExactly(p.Second))
                    && ResolvedExprEqual(x.Body, y.Body);
            case (ResolvedCaseWhen x, ResolvedCaseWhen y):
                if (x.Whens.Count != y.Whens.Count)
                {
                    return false;
                }

                for (var i = 0; i < x.Whens.Count; i++)
                {
                    if (!ResolvedExprEqual(x.Whens[i].Condition, y.Whens[i].Condition)
                        || !ResolvedExprEqual(x.Whens[i].Result, y.Whens[i].Result))
                    {
                        return false;
                    }
                }

                return ResolvedExprEqual(x.ElseResult, y.ElseResult);
            default:
                return a.Equals(b);
        }
    }

    private static bool ResolvedListEqual(
        IReadOnlyList<ResolvedExpression> a, IReadOnlyList<ResolvedExpression> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!ResolvedExprEqual(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    // Syntactic equality on AST expressions — used to match SELECT/HAVING/ORDER BY
    // sub-trees against GROUP BY items. Record auto-equality is unusable here:
    // nodes with collection members (FunctionCallExpression.Arguments,
    // InListExpression.Values, CaseExpression.Whens) compare those lists by
    // reference, so two separately-parsed `LENGTH(name)` would compare unequal.
    // Hence an explicit structural walk that compares list members element-wise.
    /// <summary>
    /// Two column references that name one input column (<c>col1</c> and <c>cor0.col1</c>): the same
    /// GROUP BY key, as in PostgreSQL. An ambiguous or unknown name matches nothing here; it fails where
    /// it is resolved.
    /// </summary>
    private static bool SameColumn(Expression a, Expression b, Schema schema)
    {
        if (a is not ColumnReference x || b is not ColumnReference y)
        {
            return false;
        }

        try
        {
            var i = schema.TryResolve(x.Qualifier, x.Name);
            return i >= 0 && i == schema.TryResolve(y.Qualifier, y.Name);
        }
        catch (ResolveException)
        {
            return false;
        }
    }

    /// <summary>The keys of a GROUP BY with each integer literal replaced by the expression of the select
    /// item it numbers, counted from 1 after the stars are expanded. An integer literal is a position
    /// as in ORDER BY; any other expression, a negative number or <c>1 + 0</c> too, stays a key.</summary>
    /// <remarks>A position that names an item with a subquery (and no aggregate, which is refused as a key)
    /// stays the constant n where that groups the rows as the item would: when the item reads no column but
    /// the column keys, a subquery's correlations included, its value is the same for every row of a group,
    /// for every row of the query when it reads no column at all (<c>SELECT (SELECT MAX(k) FROM t), COUNT(*)
    /// FROM t GROUP BY 1</c>). The subquery is then evaluated for each group, and a change of its value moves
    /// the groups, not the rows. An item that reads another column is a key, evaluated for each row
    /// (<see cref="IsSameForEveryRowOfAGroup"/>, <see cref="LayerRowSubqueries"/>). <paramref name="perGroup"/> receives
    /// the items whose key stays the constant.</remarks>
    private IReadOnlyList<Expression> GroupByPositions(
        IReadOnlyList<Expression> keys,
        IReadOnlyList<SelectItem> items,
        Schema schema,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope? outer,
        List<Expression> perGroup)
    {
        static long? Position(Expression key) => key switch
        {
            LiteralExpression { Kind: LiteralKind.Integer, Value: long n } => n,
            // For DuckDB a negative number is a position too, out of range, not a constant key.
            UnaryExpression { Operator: UnaryOperator.Negate, Operand: LiteralExpression { Kind: LiteralKind.Integer, Value: long n } }
                when SqlDialectMode.IsDuckDb => -n,
            _ => null,
        };

        if (!keys.Any(k => Position(k) is not null))
        {
            return keys;
        }

        var result = new List<Expression>(keys.Count);
        List<(int Key, Expression Item)>? withSubqueries = null;
        foreach (var key in keys)
        {
            if (Position(key) is not { } position)
            {
                result.Add(key);
                continue;
            }

            if (position < 1 || position > items.Count)
            {
                throw new ResolveException($"GROUP BY position {position} is out of range (1..{items.Count})");
            }

            var item = ((ExpressionSelectItem)items[(int)(position - 1)]).Expression;
            if (HasSubquery(item) && !HasAggregate(item))
            {
                (withSubqueries ??= []).Add((result.Count, item));
                result.Add(key);
                continue;
            }

            result.Add(item);
        }

        if (withSubqueries is not null)
        {
            var kept = result.ToList();
            foreach (var (key, item) in withSubqueries)
            {
                if (!IsSameForEveryRowOfAGroup(item, kept, schema, cteScope, outer))
                {
                    result[key] = item;
                }
                else
                {
                    perGroup.Add(item);
                }
            }
        }

        return result;
    }

    /// <summary>Whether <paramref name="item"/>, a select item with a subquery that a position names, has one value for
    /// all rows of a group of the other <paramref name="keys"/>: it reads no column of <paramref name="schema"/> (the
    /// FROM, where the keys are resolved) but column keys, outside its subqueries, in a part that is no key, or as a
    /// correlation of a subquery. An item that cannot be resolved is not: as a key, it is refused for what is wrong
    /// with it.</summary>
    private bool IsSameForEveryRowOfAGroup(
        Expression item,
        IReadOnlyList<Expression> keys,
        Schema schema,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope? outer)
    {
        var keyColumns = keys.OfType<ColumnReference>()
            .Select(c => schema.TryResolve(c.Qualifier, c.Name))
            .Where(i => i >= 0)
            .Distinct()
            .ToList();
        var rows = new OuterScope(schema, outer);
        if (TryCollectReads(item, keys, cteScope, rows) is { } reads)
        {
            return reads.All(i => i >= schema.Count || keyColumns.Contains(i)) && !HoldsADuckDbAverage(item);
        }

        // A name that is ambiguous in the FROM may name one key only, and the select list reads the keys.
        var groups = new OuterScope(schema.SubsetByIndex(keyColumns), outer, ungrouped: schema);
        return TryCollectReads(item, keys, cteScope, groups) is not null && !HoldsADuckDbAverage(item);
    }

    // Whether a correlated subquery of the item computes an average whose digits, in DuckDB, hang on what the outer query's
    // plan says of NULLs (MarkDuckDbAverages): that is another for a group than for its rows.
    // The item's subqueries have been resolved ahead, those in a part that is a key aside.
    private bool HoldsADuckDbAverage(Expression item) =>
        SqlDialectMode.IsDuckDb
        && SubqueriesIn(item).Exists(s =>
            _resolvedAhead.TryGetValue(s.Query, out var ahead) && ahead.ReadsOuter && HasDecimalAverage(ahead.Plan));

    private static bool HasDecimalAverage(LogicalPlan plan)
    {
        var seen = new HashSet<LogicalPlan>(ReferenceEqualityComparer.Instance);
        return Has(plan);

        bool Has(LogicalPlan p)
        {
            if (!seen.Add(p))
            {
                return false;
            }

            var has = p is AggregatePlan a
                && a.Aggregates.Any(c => c is { Kind: AggregateKind.Avg, ResultType: SqlDoubleType, Argument.Type: SqlDecimalType });
            if (p is CteScanPlan scan)
            {
                return Has(scan.Cte.Plan);
            }

            PlanToCircuit.ForEachChild(p, child => has = has || Has(child));
            return has;
        }
    }

    /// <summary>The columns of <paramref name="scope"/> an item reads, or null if it cannot be resolved there.</summary>
    private HashSet<int>? TryCollectReads(
        Expression item, IReadOnlyList<Expression> keys, IReadOnlyDictionary<string, CteRef> cteScope, OuterScope scope)
    {
        var reads = new HashSet<int>();
        try
        {
            CollectReads(item, keys, cteScope, scope, reads);
            return reads;
        }
        catch (ResolveException)
        {
            return null;
        }
    }

    /// <summary>Adds to <paramref name="reads"/> the columns of <paramref name="scope"/> an expression reads: those it
    /// names outside its subqueries, and those its subqueries are correlated with. A part that is a key reads the key,
    /// as in the select list, and adds nothing; nor does a window function, which is refused over a grouped
    /// query.</summary>
    private void CollectReads(
        Expression expr,
        IReadOnlyList<Expression> keys,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope scope,
        HashSet<int> reads)
    {
        if (keys.Any(k => AstEqual(expr, k)))
        {
            return;
        }

        switch (expr)
        {
            case ColumnReference c:
                reads.UnionWith(ExpressionRewriter.CollectCorrelationIndices(ResolveColumn(c, NoColumns, scope)));
                break;
            case SubqueryExpression sq:
                reads.UnionWith(ResolveAhead(sq.Query, cteScope, scope));
                break;
            case ExistsExpression e:
                reads.UnionWith(ResolveAhead(e.Subquery.Query, cteScope, scope));
                break;
            case InSubqueryExpression isq:
                CollectReads(isq.Probe, keys, cteScope, scope, reads);
                reads.UnionWith(ResolveAhead(isq.Subquery.Query, cteScope, scope));
                break;
            default:
                foreach (var operand in Operands(expr) ?? [])
                {
                    CollectReads(operand, keys, cteScope, scope, reads);
                }

                break;
        }
    }

    /// <summary>
    /// The subqueries a grouped query evaluates for each row, before it groups: those in its keys and in the arguments
    /// of its aggregates. <paramref name="Scalars"/> and <paramref name="Booleans"/> bind them to hidden columns of the
    /// rows; <see cref="Bound"/> binds each key and each aggregate call that holds one to its column of the groups, so
    /// that SELECT and HAVING read it there and do not evaluate the subquery again. <paramref name="Reads"/> has, for each
    /// aggregate's argument that holds a subquery, the columns those read, the left of an IN included, by their index in
    /// <paramref name="Scope"/>.
    /// </summary>
    private sealed record RowSubqueries(
        IReadOnlyDictionary<SubqueryExpression, SubqueryBinding> Scalars,
        IReadOnlyDictionary<Expression, ResolvedExpression>? Booleans,
        OuterScope Scope,
        IReadOnlyDictionary<Expression, HashSet<int>> Reads)
    {
        private readonly Dictionary<Expression, ResolvedExpression> _bound = new(ReferenceEqualityComparer.Instance);

        public IReadOnlyDictionary<Expression, ResolvedExpression> Bound => _bound;

        public void Bind(Expression keyOrCall, ResolvedColumn column)
        {
            if (HasSubquery(keyOrCall))
            {
                _bound[keyOrCall] = column;
            }
        }
    }

    private (LogicalPlan Plan, RowSubqueries PerRow) LayerRowSubqueries(
        LogicalPlan plan, IReadOnlyDictionary<string, CteRef> cteScope, OuterScope? outer, SelectStatement stmt)
    {
        var arguments = new List<Expression>();
        foreach (var item in stmt.Items.OfType<ExpressionSelectItem>())
        {
            AddAggregateArguments(item.Expression, arguments);
        }

        if (stmt.Having is not null)
        {
            AddAggregateArguments(stmt.Having, arguments);
        }

        List<Expression> perRow = [.. stmt.GroupBy, .. arguments];
        var exists = new List<ExistsExpression>();
        var ins = new List<InSubqueryExpression>();
        foreach (var e in perRow)
        {
            CollectNonWhereBooleanSubqueries(e, exists, ins);
        }

        var scope = new OuterScope(plan.Schema, outer);
        var reads = new Dictionary<Expression, HashSet<int>>(ReferenceEqualityComparer.Instance);
        foreach (var argument in arguments.Where(a => outer is not null && HasSubquery(a)))
        {
            reads[argument] = ReadsOfSubqueries(argument, cteScope, scope);
        }

        (plan, var existsMap, var inMap) = WrapWithNonWhereBooleanSubqueries(plan, cteScope, scope, exists, ins);
        var scalars = new List<SubqueryExpression>();
        foreach (var e in perRow)
        {
            CollectSubqueriesIntoExcludingBound(e, scalars, existsMap, inMap);
        }

        plan = WrapWithScalarSubqueries(plan, cteScope, scope, scalars, out var scalarMap);
        return (plan, new RowSubqueries(scalarMap, BuildPreBoundFromBoolMaps(existsMap, inMap), scope, reads));
    }

    /// <summary>The columns of <paramref name="scope"/> that the subqueries in <paramref name="expr"/> read, and the left
    /// sides of its INs.</summary>
    private HashSet<int> ReadsOfSubqueries(Expression expr, IReadOnlyDictionary<string, CteRef> cteScope, OuterScope scope)
    {
        var reads = new HashSet<int>();
        foreach (var (query, _) in SubqueriesIn(expr))
        {
            reads.UnionWith(ResolveAhead(query, cteScope, scope));
        }

        var ins = new List<InSubqueryExpression>();
        CollectNonWhereBooleanSubqueries(expr, [], ins);
        foreach (var isq in ins)
        {
            var probe = ResolveProbe(isq, scope.Local, scope);
            reads.UnionWith(ExpressionRewriter.CollectColumnIndices(probe));
            reads.UnionWith(ExpressionRewriter.CollectCorrelationIndices(probe).Select(i => scope.Local.Count + i));
        }

        return reads;
    }

    /// <summary>Adds the arguments of the aggregate calls in <paramref name="expr"/>, the keys of an ORDER BY in one
    /// included, those in a subquery aside.</summary>
    private static void AddAggregateArguments(Expression expr, List<Expression> acc)
    {
        if (expr is FunctionCallExpression call && IsAggregateName(call.FunctionName, call.IsStar))
        {
            acc.AddRange(call.Arguments);
            acc.AddRange(call.OrderBy?.Select(static o => o.Expression) ?? []);
            return;
        }

        foreach (var operand in expr is LambdaExpression lambda ? [lambda.Body] : Operands(expr) ?? [])
        {
            AddAggregateArguments(operand, acc);
        }
    }

    /// <summary>
    /// The plan DuckDB has below a grouped query's aggregates, which <see cref="MarkDuckDbAverages"/> reads:
    /// <paramref name="plan"/> with the subqueries of the keys that <see cref="GroupByPositions"/> leaves above it, since
    /// DuckDB computes them for each row. The aggregates' arguments keep their columns.
    /// </summary>
    private LogicalPlan AsDuckDbPlansIt(
        LogicalPlan plan,
        IReadOnlyList<Expression> perGroup,
        IReadOnlyList<AggregateCall> aggregates,
        IReadOnlyDictionary<string, CteRef> cteScope,
        OuterScope scope)
    {
        if (perGroup.Count == 0 || !SqlDialectMode.IsDuckDb || !aggregates.Any(a => a.Kind == AggregateKind.Avg))
        {
            return plan;
        }

        var exists = new List<ExistsExpression>();
        var ins = new List<InSubqueryExpression>();
        foreach (var key in perGroup)
        {
            CollectNonWhereBooleanSubqueries(key, exists, ins);
        }

        var (withBooleans, existsMap, inMap) = WrapWithNonWhereBooleanSubqueries(plan, cteScope, scope, exists, ins);
        var scalars = new List<SubqueryExpression>();
        foreach (var key in perGroup)
        {
            CollectSubqueriesIntoExcludingBound(key, scalars, existsMap, inMap);
        }

        return WrapWithScalarSubqueries(withBooleans, cteScope, scope, scalars, out _);
    }

    /// <summary>Whether an expression holds a subquery (scalar, <c>EXISTS</c> or <c>IN</c>) of this query.</summary>
    private static bool HasSubquery(Expression e) =>
        e is SubqueryExpression or ExistsExpression or InSubqueryExpression || (Operands(e)?.Any(HasSubquery) ?? false);

    /// <summary>The expressions directly inside one, or null for a kind that is not a plain function of them (a window
    /// function, a lambda).</summary>
    private static IEnumerable<Expression>? Operands(Expression e) => e switch
    {
        BinaryExpression b => [b.Left, b.Right],
        UnaryExpression u => [u.Operand],
        IsNullExpression isn => [isn.Operand],
        CastExpression cast => [cast.Operand],
        FunctionCallExpression fn => fn.Arguments,
        InListExpression il => il.Values.Prepend(il.Probe),
        CaseExpression ce => ce.Whens.SelectMany(w => new[] { w.Condition, w.Result }).Concat(ce.ElseResult is { } other ? [other] : []),
        _ => null,
    };

    /// <summary>
    /// A column a subquery layers onto the FROM plan for the expressions that read it, never for
    /// <c>SELECT *</c>: a scalar subquery's value (<c>$sub</c>), the match count of an <c>IN</c> or <c>EXISTS</c> in
    /// the select list (<c>$bcount</c>), and the status of a nullable <c>IN</c> there (<c>$status</c>,
    /// <see cref="LayerSubqueryStatus"/>). Unqualified, unlike every column a FROM item gives. What a WHERE layers
    /// (the status of a nullable <c>NOT IN</c>, <see cref="LayerStatusAndFilter"/>; an <c>IN</c>'s below its
    /// top-level AND) is its filter's own and is dropped where it is layered, so no star meets it.
    /// </summary>
    private static bool IsHiddenSubqueryColumn(SchemaColumn c) =>
        c.Qualifier is null
        && (c.Name.StartsWith("$sub", StringComparison.Ordinal)
            || c.Name.StartsWith("$bcount", StringComparison.Ordinal)
            || IsHiddenStatus(c));

    /// <summary>The column of <see cref="LayerSubqueryStatus"/>.</summary>
    private static bool IsHiddenStatus(SchemaColumn c) =>
        c.Qualifier is null && c.Name.StartsWith("$status", StringComparison.Ordinal);

    /// <summary><c>q.*</c> where no FROM item is named q; <c>FROM l asof JOIN r</c> is an ASOF join, where <c>asof</c>
    /// named l before ASOF joins came.</summary>
    private static ResolveException UnknownStarTable(string qualifier) =>
        new($"unknown table '{qualifier}' in SELECT {qualifier}.*" + (qualifier == "asof"
            ? ": ASOF before JOIN starts an ASOF join; to name a table asof, write AS asof"
            : ""));

    /// <summary>A grouped SELECT's items with each star replaced by a reference to every column it names
    /// (the hidden subquery-join columns excepted, as <c>ResolveProjections</c> does).</summary>
    private static IReadOnlyList<SelectItem> ExpandStarsForGrouping(IReadOnlyList<SelectItem> items, Schema schema)
    {
        if (!items.Any(i => i is StarSelectItem))
        {
            return items;
        }

        var result = new List<SelectItem>();
        foreach (var item in items)
        {
            if (item is not StarSelectItem star)
            {
                result.Add(item);
                continue;
            }

            if (star.TableQualifier is { } table)
            {
                result.AddRange(StarOf(schema, schema.Count, table)
                    .Select(i => new ExpressionSelectItem(new ColumnReference(table, schema[i].Name), null)));
                continue;
            }

            foreach (var c in schema.Columns)
            {
                if (!IsHiddenSubqueryColumn(c) && c.Qualifier is not { QualifiedOnly: true })
                {
                    result.Add(new ExpressionSelectItem(new ColumnReference(c.Qualifier?.Reference, c.Name), null));
                }
            }
        }

        return result;
    }

    private static bool AstEqual(Expression a, Expression b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        return (a, b) switch
        {
            (ColumnReference x, ColumnReference y) =>
                x.Qualifier == y.Qualifier && string.Equals(x.Name, y.Name, StringComparison.Ordinal),
            (LiteralExpression x, LiteralExpression y) => x.Equals(y),
            (NowExpression x, NowExpression y) => x.Function == y.Function,
            (UnaryExpression x, UnaryExpression y) =>
                x.Operator == y.Operator && AstEqual(x.Operand, y.Operand),
            (BinaryExpression x, BinaryExpression y) =>
                x.Operator == y.Operator && AstEqual(x.Left, y.Left) && AstEqual(x.Right, y.Right),
            (IsNullExpression x, IsNullExpression y) =>
                x.Negated == y.Negated && AstEqual(x.Operand, y.Operand),
            (CastExpression x, CastExpression y) =>
                x.Safe == y.Safe && Equals(x.TargetType, y.TargetType) && AstEqual(x.Operand, y.Operand),
            (FunctionCallExpression x, FunctionCallExpression y) =>
                string.Equals(x.FunctionName, y.FunctionName, StringComparison.Ordinal)
                && x.IsStar == y.IsStar && x.Distinct == y.Distinct && x.Filtered == y.Filtered
                && AstListEqual(x.Arguments, y.Arguments),

            // Lambdas by their parameters' names, as DuckDB matches a GROUP BY key (lambda x: x + 1 is not lambda y: y + 1).
            (LambdaExpression x, LambdaExpression y) =>
                x.Parameters.SequenceEqual(y.Parameters, StringComparer.OrdinalIgnoreCase) && AstEqual(x.Body, y.Body),
            (LambdaParameterReference x, LambdaParameterReference y) => string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase),
            (InListExpression x, InListExpression y) =>
                x.IsNegated == y.IsNegated && AstEqual(x.Probe, y.Probe) && AstListEqual(x.Values, y.Values),
            (CaseExpression x, CaseExpression y) =>
                (x.ElseResult is null) == (y.ElseResult is null)
                && (x.ElseResult is null || AstEqual(x.ElseResult, y.ElseResult!))
                && x.Whens.Count == y.Whens.Count
                && WhenClausesEqual(x.Whens, y.Whens),
            // Window functions can't be GROUP BY keys, and a key with a subquery is the item its position
            // names, the same instance; fall back to record identity (only reached for like-typed pairs).
            _ => a.Equals(b),
        };
    }

    private static bool AstListEqual(IReadOnlyList<Expression> a, IReadOnlyList<Expression> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!AstEqual(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool WhenClausesEqual(IReadOnlyList<CaseWhenClause> a, IReadOnlyList<CaseWhenClause> b)
    {
        for (var i = 0; i < a.Count; i++)
        {
            if (!AstEqual(a[i].Condition, b[i].Condition) || !AstEqual(a[i].Result, b[i].Result))
            {
                return false;
            }
        }

        return true;
    }
}
