// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Sql.TypeSystem;

/// <summary>
/// How NULL sorts under <c>ORDER BY</c> / windowed <c>RANK</c> when the query does
/// <b>not</b> spell out <c>NULLS FIRST</c>/<c>NULLS LAST</c>. Mirrors Apache Calcite's
/// <c>NullCollation</c> (the enum Feldera configures), so DbspNet can match a target
/// engine's default null placement.
/// </summary>
public enum NullCollation
{
    /// <summary>
    /// NULL is the largest value: sorts <b>last under ASC, first under DESC</b>.
    /// PostgreSQL's default — DbspNet's default too, but under <see cref="SqlDialect.DuckDb"/>.
    /// (DuckDB's was this one before 0.8; 2.0.1's is <see cref="Last"/>.)
    /// </summary>
    High,

    /// <summary>
    /// NULL is the smallest value: sorts <b>first under ASC, last under DESC</b>.
    /// This is <c>NullCollation.LOW</c> — the default Feldera (Calcite) uses.
    /// </summary>
    Low,

    /// <summary>NULL always sorts first, regardless of ASC/DESC.</summary>
    First,

    /// <summary>
    /// NULL always sorts last, regardless of ASC/DESC: DuckDB 2.0.1's default
    /// (<c>default_null_order</c> is <c>NULLS_LAST</c>), so <see cref="SqlDialect.DuckDb"/>'s.
    /// </summary>
    Last,
}

/// <summary>
/// Selects the <see cref="NullCollation"/> applied while resolving a program — the
/// default NULL placement for an <c>ORDER BY</c> key with no explicit <c>NULLS</c>
/// clause.
/// </summary>
/// <remarks>
/// <para><b>Defaults to <see cref="NullCollation.High"/></b> (PostgreSQL-faithful, the
/// long-standing DbspNet behaviour), and to <see cref="NullCollation.Last"/> under
/// <see cref="SqlDialect.DuckDb"/> (<see cref="DefaultFor"/>; an explicit collation passed to
/// <c>SqlProgram</c> wins). Engines split on this: PostgreSQL sorts nulls high, Calcite
/// (Feldera), SQL Server, and MySQL sort them low, and DuckDB 2.0.1 sorts them last in both
/// directions — so a bare <c>ORDER BY x DESC</c> puts NULL at opposite ends. The ivm-bench
/// models are written against Feldera, whose ranking windows (<c>DENSE_RANK() OVER (ORDER BY
/// total_commission DESC)</c>) place an all-NULL group last; under the High default DbspNet
/// placed it first, shifting every rank below it.</para>
/// <para>Every sort a query writes reads it where its key has no <c>NULLS</c> clause: an
/// <c>ORDER BY</c> (with <c>LIMIT</c>/<c>OFFSET</c> a TOP-K), a window's <c>ORDER BY</c> (its
/// ranks, offsets and frames, and a <c>ROW_NUMBER</c> filter made a TOP-K), and an ordered
/// aggregate's (<c>LIST(x ORDER BY y)</c>, <c>STRING_AGG</c>). <c>list_sort</c> and its kin take
/// DuckDB's NULLS LAST in every dialect; <c>MIN</c>, <c>MAX</c>, <c>ARG_MIN</c>, <c>ARG_MAX</c>
/// and the quantiles skip NULLs.</para>
/// <para>Set it (before resolving) to match the target engine; read at resolve time via
/// <see cref="DefaultNullsFirst"/>. <see cref="System.ThreadStaticAttribute"/> so concurrent
/// resolves cannot observe each other's value.</para>
/// </remarks>
internal static class NullCollationMode
{
    [ThreadStatic]
    private static NullCollation _collation;

    /// <summary>
    /// The active null collation. Default <see cref="NullCollation.High"/>
    /// (the enum's zero value, so an unset thread is PostgreSQL-faithful). Thread-static.
    /// </summary>
    internal static NullCollation Collation
    {
        get => _collation;
        set => _collation = value;
    }

    /// <summary>
    /// The collation a program resolves under when its caller names none: DuckDB 2.0.1's
    /// <see cref="NullCollation.Last"/> under <see cref="SqlDialect.DuckDb"/>, else
    /// <see cref="NullCollation.High"/> (the <see cref="SqlDialect.Feldera"/> callers pass
    /// <see cref="NullCollation.Low"/> themselves).
    /// </summary>
    internal static NullCollation DefaultFor(SqlDialect dialect) =>
        dialect == SqlDialect.DuckDb ? NullCollation.Last : NullCollation.High;

    /// <summary>
    /// The default <c>NULLS FIRST?</c> flag for an <c>ORDER BY</c> key with the given
    /// direction and no explicit <c>NULLS</c> clause, under the active collation.
    /// </summary>
    internal static bool DefaultNullsFirst(bool descending) => _collation switch
    {
        // Nulls largest: last under ASC (!descending → false), first under DESC.
        NullCollation.High => descending,
        // Nulls smallest: first under ASC, last under DESC.
        NullCollation.Low => !descending,
        NullCollation.First => true,
        NullCollation.Last => false,
        _ => descending,
    };
}
