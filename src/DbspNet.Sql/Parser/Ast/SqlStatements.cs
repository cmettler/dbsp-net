// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Generic;
using System.Linq;

namespace DbspNet.Sql.Parser.Ast;

/// <summary>
/// Base of every AST node produced by <see cref="Parser"/>. Nodes are
/// immutable records; equality is structural (by-value), which is useful in
/// golden-AST tests.
/// </summary>
public abstract record SqlNode;

public abstract record SqlStatement : SqlNode;

/// <param name="Properties">
/// Table-level properties from a trailing <c>WITH ('key' = 'value', …)</c> clause,
/// in source order; null when the clause is absent. The parser stays dumb about
/// which keys are meaningful — the resolver validates them (see
/// <c>Resolver.ResolveCreateTable</c>). Spelled to match Feldera's table-property
/// surface.
/// </param>
public sealed record CreateTableStatement(
    string TableName,
    IReadOnlyList<ColumnDefinition> Columns,
    IReadOnlyList<TableProperty>? Properties = null) : SqlStatement;

/// <summary>One <c>'key' = 'value'</c> pair from a <c>CREATE TABLE … WITH (…)</c> clause.</summary>
public sealed record TableProperty(string Key, string Value);

public sealed record ColumnDefinition(
    string Name,
    SqlTypeSpec Type,
    bool NotNull,
    bool PrimaryKey,
    long? Lateness = null);

/// <summary>
/// The unresolved, parser-level spelling of a type. The resolver converts
/// this into a concrete <see cref="DbspNet.Sql.TypeSystem.SqlType"/>. Keeping
/// the AST type "string-ish" lets the parser stay dumb about the type system.
/// </summary>
/// <param name="Fields">
/// For a <c>ROW(...)</c> struct spec (<see cref="Name"/> == "ROW"), the ordered
/// nested fields; null for every scalar type. The resolver flattens a ROW column
/// into dotted-name scalar leaf columns at CREATE TABLE — there is no runtime
/// struct value. See <c>docs/design-nested-types.md</c>.
/// </param>
public sealed record SqlTypeSpec(
    string Name,
    int? Parameter1 = null,
    int? Parameter2 = null,
    DbspNet.Sql.TypeSystem.IntervalQualifier? IntervalQualifier = null,
    IReadOnlyList<RowFieldSpec>? Fields = null);

/// <summary>One named field of a <c>ROW(...)</c> or <c>STRUCT(...)</c> type spec.</summary>
public sealed record RowFieldSpec(string Name, SqlTypeSpec Type, bool Nullable)
{
    /// <summary>The name a ROW field takes where the ROW is a STRUCT (a cast, a field of a STRUCT), when it differs
    /// from <see cref="Name"/>, the folded name its leaf column takes in a table: as written under
    /// <see cref="DbspNet.Sql.TypeSystem.SqlDialect.DuckDb"/> (the parser's <c>ExpectStructFieldName</c>).</summary>
    public string? Spelling { get; init; }
}

public sealed record CreateViewStatement(
    string ViewName,
    SqlQuery Query) : SqlStatement;

/// <summary>
/// A "query expression": anything that yields a relation. Includes a
/// single <see cref="SelectStatement"/> as well as <see cref="SetOpQuery"/>
/// concatenations. Holds an optional <c>WITH</c>-clause CTE list that
/// applies to the query as a whole (including every set-op branch).
/// </summary>
public abstract record SqlQuery(IReadOnlyList<CteDefinition> Ctes) : SqlStatement;

public sealed record SelectStatement(
    IReadOnlyList<SelectItem> Items,
    FromClause From,
    Expression? Where,
    IReadOnlyList<Expression> GroupBy,
    Expression? Having,
    IReadOnlyList<CteDefinition> Ctes,
    bool Distinct = false) : SqlQuery(Ctes);

/// <summary>Sort direction for one <see cref="SortItem"/>.</summary>
public enum SortDirection
{
    Ascending,
    Descending,
}

/// <summary>
/// Where NULLs sort relative to non-NULL values for one <see cref="SortItem"/>.
/// <see cref="Default"/> means "unspecified" — the resolver applies the
/// PostgreSQL convention (<c>ASC</c> ⇒ NULLS LAST, <c>DESC</c> ⇒ NULLS FIRST).
/// </summary>
public enum NullOrdering
{
    Default,
    NullsFirst,
    NullsLast,
}

/// <summary>One <c>ORDER BY</c> term: an expression plus its sort direction
/// and NULL ordering.</summary>
public sealed record SortItem(Expression Expression, SortDirection Direction, NullOrdering Nulls);

/// <summary>
/// A query expression with a trailing <c>ORDER BY</c> and/or
/// <c>LIMIT</c>/<c>OFFSET</c>/<c>FETCH FIRST</c>. Wraps any inner
/// <see cref="SqlQuery"/> (a <see cref="SelectStatement"/> or
/// <see cref="SetOpQuery"/>) — these clauses bind to the whole query
/// expression per the SQL grammar. <see cref="Limit"/>/<see cref="Offset"/>
/// are null when absent (<c>LIMIT ALL</c> also yields a null limit).
/// <c>ORDER BY ALL</c> is <see cref="ByAll"/>, with no <see cref="OrderBy"/>.
/// </summary>
/// <remarks>
/// In an incremental Z-set engine row order is unobservable in the output, so
/// a bare <c>ORDER BY</c> (both <see cref="Limit"/> and <see cref="Offset"/>
/// null) is a no-op the resolver discards; <c>ORDER BY … LIMIT/OFFSET</c>
/// lowers to a <c>TopKPlan</c>.
/// </remarks>
public sealed record OrderLimitQuery(
    SqlQuery Input,
    IReadOnlyList<SortItem> OrderBy,
    long? Limit,
    long? Offset,
    IReadOnlyList<CteDefinition> Ctes) : SqlQuery(Ctes)
{
    /// <summary><c>ORDER BY ALL [ASC | DESC] [NULLS FIRST | LAST]</c>: by every column of the result, from left to
    /// right. Its expression says nothing.</summary>
    public SortItem? ByAll { get; init; }
}

public enum SetOpKind
{
    /// <summary>Bag semantics: weights add (duplicates preserved).</summary>
    UnionAll,

    /// <summary>Set semantics: bag union followed by dedup.</summary>
    Union,

    /// <summary>Set semantics: rows present in every branch (dedup'd).</summary>
    Intersect,

    /// <summary>Set semantics: rows in the first branch not in any subsequent branch (dedup'd).</summary>
    Except,
}

/// <summary>
/// A set-operation query: <c>q₁ OP q₂ [OP q₃ …]</c> where OP is
/// <c>UNION [ALL]</c>, <c>INTERSECT</c>, or <c>EXCEPT</c>. Branches are
/// flat (same-kind chains collapse to a single N-branch node). Every
/// branch must have the same arity; per-column types are unified at
/// resolution. UNION-ALL uses bag semantics; the other kinds use set
/// semantics (dedup applied).
/// </summary>
public sealed record SetOpQuery(
    SetOpKind Kind,
    IReadOnlyList<SqlQuery> Branches,
    IReadOnlyList<CteDefinition> Ctes) : SqlQuery(Ctes);

/// <summary>
/// A single CTE. When <see cref="IsRecursive"/> is true, the CTE body may
/// reference itself by <see cref="Name"/>; the resolver partitions the
/// query's UNION [ALL] branches into base cases (non-self-referencing) and
/// recursive cases and produces a recursive loop (<c>RecursivePlan</c>). A
/// <c>WITH RECURSIVE</c> clause sets this flag on every CTE in the clause; a
/// CTE that does not reference itself resolves as an ordinary CTE.
/// </summary>
/// <param name="Name">The CTE's name.</param>
/// <param name="Query">Its body.</param>
/// <param name="IsRecursive">Declared in a <c>WITH RECURSIVE</c> clause.</param>
/// <param name="Columns">
/// The declared columns of a <c>WITH MUTUALLY RECURSIVE</c> binding, with their types; null for
/// every other CTE.
/// </param>
/// <param name="Mutual">
/// The <c>WITH MUTUALLY RECURSIVE</c> clause the binding belongs to, the same for every binding of
/// the clause; null for every other CTE.
/// </param>
/// <param name="Trampoline">
/// The rest of a trampoline (<c>WITH TRAMPOLINE</c>), whose initial query is <paramref name="Query"/>; null for
/// every other CTE.
/// </param>
public sealed record CteDefinition(
    string Name,
    SqlQuery Query,
    bool IsRecursive = false,
    IReadOnlyList<CteColumn>? Columns = null,
    MutuallyRecursiveClause? Mutual = null,
    TrampolineClause? Trampoline = null)
{
    /// <summary>The names <c>name(a, b, …) AS (…)</c> gives its first columns; null without a list.</summary>
    public IReadOnlyList<string>? ColumnNames { get; init; }

    /// <summary>Every query of the definition: its body, and a trampoline's branches.</summary>
    public IEnumerable<SqlQuery> Queries => Trampoline is null ? [Query] : [Query, .. Trampoline.Branches.Select(b => b.Query)];
}

/// <summary>
/// The columns, the branch column and the branches of <c>name(b, …) BRANCH(b) AS (q0 BRANCH 1: q1 …)</c>
/// (Lambrecht, Birler, Grust, Neumann, CIDR 2025): each row of the working table goes to the branch its branch
/// column names, and a row that names branch 0 is a result.
/// </summary>
/// <param name="Columns">The columns, each with a type or, where none is given, the type the queries give it.</param>
/// <param name="BranchColumn">The column that names the branch.</param>
/// <param name="Branches">The branches, in the order written.</param>
/// <param name="Limit">The recursion limit option, as a <c>WITH MUTUALLY RECURSIVE</c> clause has it, counting
/// rounds of the branches.</param>
/// <param name="EmitDistinct">Whether equal results are given once (<c>EMIT DISTINCT</c>).</param>
/// <param name="NamesProducer">Whether the branch column of a result names the branch that gave it, as the paper has
/// it; otherwise it is 0, as in DuckDB's <c>WITH RECURSIVE name(…) USING TRAMPOLINE (b) AS (…)</c>.</param>
public sealed record TrampolineClause(
    IReadOnlyList<TrampolineColumn> Columns,
    string BranchColumn,
    IReadOnlyList<TrampolineBranch> Branches,
    RecursionLimitOption? Limit = null,
    bool EmitDistinct = false,
    bool NamesProducer = false);

/// <summary>A column of a trampoline: a name and, optionally, a type.</summary>
public sealed record TrampolineColumn(string Name, SqlTypeSpec? Type);

/// <summary>A branch of a trampoline: <c>BRANCH label [DISTINCT | MERGE] [TEE]: query</c>.</summary>
/// <param name="Label">What the branch column of a row for the branch holds.</param>
/// <param name="Query">The query over the rows that arrive.</param>
/// <param name="Arrival">Which rows it sees at once.</param>
/// <param name="Tee">Whether a row that arrives is a result too.</param>
public sealed record TrampolineBranch(
    long Label, SqlQuery Query, TrampolineArrival Arrival = TrampolineArrival.Wave, bool Tee = false);

/// <summary>Which rows a branch of a trampoline sees at once.</summary>
public enum TrampolineArrival
{
    /// <summary>A wave: the rows that one run of a branch sends it.</summary>
    Wave,

    /// <summary><c>MERGE</c>: all that a round sends it.</summary>
    Merge,

    /// <summary><c>DISTINCT</c>: all that a round sends it, each once, without those it was sent before.</summary>
    Distinct,
}

/// <summary>One declared column of a <c>WITH MUTUALLY RECURSIVE</c> binding: a name and a type.</summary>
public sealed record CteColumn(string Name, SqlTypeSpec Type);

/// <summary>
/// A <c>WITH MUTUALLY RECURSIVE</c> clause (Materialize's syntax): its bindings may read one
/// another, before or after them, and themselves. <see cref="Limit"/> is the clause's option, if
/// any.
/// </summary>
public sealed record MutuallyRecursiveClause(RecursionLimitOption? Limit);

/// <summary>What a <c>WITH MUTUALLY RECURSIVE</c> clause does at its recursion limit.</summary>
public enum RecursionLimitAction
{
    /// <summary><c>ERROR AT RECURSION LIMIT n</c>, or <c>RECURSION LIMIT n</c>: the step fails when the
    /// n-th iteration still changes a binding.</summary>
    Error,

    /// <summary><c>RETURN AT RECURSION LIMIT n</c>: the bindings' values after n iterations are the
    /// result.</summary>
    Return,
}

/// <summary>The recursion limit option of a <c>WITH MUTUALLY RECURSIVE</c> clause.</summary>
public sealed record RecursionLimitOption(RecursionLimitAction Action, int Limit);

public abstract record SelectItem;

public record ExpressionSelectItem(Expression Expression, string? Alias) : SelectItem;

/// <summary>
/// <c>*</c> (unqualified) when <see cref="TableQualifier"/> is null, or
/// <c>t.*</c> when set.
/// </summary>
public sealed record StarSelectItem(string? TableQualifier) : SelectItem
{
    /// <summary>Also the columns a bare <c>*</c> leaves out, each side's own column of a <c>USING</c> key: for a star the
    /// resolver makes, over which the query's names are looked up.</summary>
    internal bool WithOwnKeys { get; init; }
}

public abstract record FromClause;

/// <param name="TableName">The table's or CTE's name.</param>
/// <param name="Alias">Its alias.</param>
/// <param name="Frontier">Whether it is <c>frontier.name</c>: every row in flight in the round of a branch of the
/// trampoline <c>name</c>.</param>
public sealed record TableReference(string TableName, string? Alias, bool Frontier = false) : FromClause;

/// <summary>
/// <c>UNNEST(list) [AS] alias [(column)]</c> in FROM: a row per element of the list, read over the FROM items
/// before it (lateral). The element column is <see cref="Column"/>, else the alias, else <c>unnest</c>.
/// </summary>
public sealed record UnnestTableReference(Expression List, string? Alias, string? Column) : FromClause;

/// <summary>A SELECT without FROM: it reads one row of no column.</summary>
public sealed record NoFromClause : FromClause
{
    public static readonly NoFromClause Instance = new();
}

/// <summary>
/// A subquery appearing in <c>FROM</c>: <c>FROM (SELECT …) AS t</c>. The
/// alias is required (SQL standard — without it the inner columns have no
/// referenceable qualifier). Inside the query body every column of the
/// subquery is exposed qualified by <see cref="Alias"/>.
/// </summary>
/// <param name="Query">The subquery.</param>
/// <param name="Alias">Its alias.</param>
/// <param name="Lateral">Whether it is <c>LATERAL</c>: it may read the FROM items before it.</param>
/// <param name="ColumnNames">The names <c>t(a, b, …)</c> gives its first columns; null without a list.</param>
public sealed record DerivedTableReference(
    SqlQuery Query, string Alias, bool Lateral = false, IReadOnlyList<string>? ColumnNames = null) : FromClause;

/// <summary>
/// Constant rows: <c>(VALUES (…), …) [AS] alias [(column, …)]</c> in FROM, and the FROM of a <c>VALUES</c>
/// query. A column the alias does not name is DuckDB's <c>col0</c>, <c>col1</c>, ….
/// </summary>
public sealed record ValuesTableReference(
    IReadOnlyList<IReadOnlyList<Expression>> Rows,
    string? Alias,
    IReadOnlyList<string>? Columns) : FromClause;

/// <summary>
/// A windowing table-valued function in <c>FROM</c> position —
/// <c>TABLE(TUMBLE(TABLE src, DESCRIPTOR(timecol), size))</c> or
/// <c>TABLE(HOP(TABLE src, DESCRIPTOR(timecol), slide, size))</c> (Feldera /
/// Flink streaming-windowing TVF syntax). The resolver lowers it to a window
/// assignment over <see cref="Source"/> that exposes two extra columns,
/// <c>window_start</c> and <c>window_end</c>: TUMBLE adds them with a single
/// projection (each row joins one non-overlapping window); HOP fans each row out
/// to <c>size / slide</c> overlapping windows via a <c>UNION ALL</c> of shifted
/// projections. <see cref="SizeArgs"/> is <c>[size]</c> for TUMBLE and
/// <c>[slide, size]</c> for HOP (each a constant day-time <c>INTERVAL</c>).
/// </summary>
public sealed record WindowTableFunction(
    string Kind,
    FromClause Source,
    string TimeColumn,
    IReadOnlyList<Expression> SizeArgs,
    string? Alias) : FromClause;

/// <summary>
/// A join. Exactly one of <see cref="OnCondition"/> (an <c>ON</c> predicate)
/// or <see cref="UsingColumns"/> (a <c>USING (c1, …)</c> column list) is set;
/// the parser never produces both. <c>USING</c> is resolved into an equi-join
/// on the named columns plus an output projection that merges each shared
/// column to a single unqualified copy (SQL standard).
/// </summary>
public sealed record JoinClause(
    FromClause Left,
    FromClause Right,
    JoinType Type,
    Expression? OnCondition,
    IReadOnlyList<string>? UsingColumns = null) : FromClause
{
    /// <summary>An ASOF join (docs/design-asof-join.md): DuckDB's <c>ASOF [LEFT] JOIN</c> or Feldera's
    /// <c>LEFT ASOF JOIN</c>.</summary>
    public bool Asof { get; init; }

    /// <summary>Feldera's <c>MATCH_CONDITION(l.t &gt;= r.t)</c> of an ASOF join, read as one more conjunct of its
    /// ON; null otherwise.</summary>
    public Expression? MatchCondition { get; init; }
}

public enum JoinType
{
    Inner,
    LeftOuter,
    RightOuter,
    FullOuter,
}
