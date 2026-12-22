// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System;
using System.Collections.Generic;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// Default NULL placement under a bare <c>ORDER BY</c> (no explicit NULLS clause),
/// switchable via <see cref="NullCollation"/>. This drove the ivm-bench
/// <c>broker_performance</c> rank divergence: Feldera (Calcite) sorts NULLs
/// <see cref="NullCollation.Low"/> (last under DESC), so an all-NULL group ranks
/// last; DbspNet's High default put it first and shifted every rank below it.
/// </summary>
public class NullCollationTests
{
    private static CompiledProgram RankProgram(NullCollation collation) =>
        SqlProgram.Compile(
            [
                "CREATE TABLE t (id INT NOT NULL, v DOUBLE PRECISION)",
                "CREATE VIEW r AS SELECT id, DENSE_RANK() OVER (ORDER BY v DESC) AS rnk FROM t",
            ],
            new HashSet<string>(StringComparer.Ordinal) { "r" },
            nullCollation: collation);

    private static Dictionary<int, long> RunRanks(NullCollation collation)
    {
        var prog = RankProgram(collation);
        prog.Table("t").Insert(1, 100.0);
        prog.Table("t").Insert(2, 90.0);
        prog.Table("t").Insert(3, (object?)null);
        prog.Step();

        var ranks = new Dictionary<int, long>();
        foreach (var (row, w) in prog.Outputs["r"].CurrentView)
        {
            if (w.Value != 0)
            {
                ranks[(int)row[0]!] = (long)row[1]!;
            }
        }

        return ranks;
    }

    [Fact]
    public void Low_DescPlacesNullLast_FelderaDefault()
    {
        var ranks = RunRanks(NullCollation.Low);
        // v: 100, 90, NULL under DESC with nulls low → NULL sorts last.
        Assert.Equal(1, ranks[1]);   // 100
        Assert.Equal(2, ranks[2]);   // 90
        Assert.Equal(3, ranks[3]);   // NULL last
    }

    [Fact]
    public void High_DescPlacesNullFirst_PostgresDefault()
    {
        var ranks = RunRanks(NullCollation.High);
        // Nulls high → NULL is the "largest", sorts first under DESC.
        Assert.Equal(1, ranks[3]);   // NULL first
        Assert.Equal(2, ranks[1]);   // 100
        Assert.Equal(3, ranks[2]);   // 90
    }

    [Fact]
    public void High_IsTheDefaultWhenUnspecified()
    {
        // Omitting nullCollation must preserve the long-standing behaviour (High).
        var prog = SqlProgram.Compile(
            [
                "CREATE TABLE t (id INT NOT NULL, v DOUBLE PRECISION)",
                "CREATE VIEW r AS SELECT id, DENSE_RANK() OVER (ORDER BY v DESC) AS rnk FROM t",
            ],
            new HashSet<string>(StringComparer.Ordinal) { "r" });

        prog.Table("t").Insert(1, 100.0);
        prog.Table("t").Insert(2, (object?)null);
        prog.Step();

        long nullRank = 0;
        foreach (var (row, w) in prog.Outputs["r"].CurrentView)
        {
            if (w.Value != 0 && (int)row[0]! == 2)
            {
                nullRank = (long)row[1]!;
            }
        }

        Assert.Equal(1, nullRank);   // High default → NULL first under DESC
    }

    /// <summary>
    /// Under <see cref="SqlDialect.DuckDb"/> a collation left out is DuckDB 2.0.1's NULLS LAST in both directions
    /// (2026-12-22; it was High, which put a NULL first under DESC): a window's DESC rank, an ORDER BY … LIMIT in
    /// either direction, and an ordered aggregate. <c>EndToEnd/DuckDbTypesDuckDbTests</c> compares more with DuckDB.
    /// </summary>
    [Fact]
    public void DuckDb_DefaultsToNullsLast_InEveryDirection()
    {
        var prog = SqlProgram.Compile(
            [
                "CREATE TABLE t (id INT NOT NULL, v DOUBLE PRECISION)",
                "CREATE VIEW r AS SELECT id, DENSE_RANK() OVER (ORDER BY v DESC) AS rnk FROM t",
                "CREATE VIEW top_desc AS SELECT id FROM t ORDER BY v DESC LIMIT 2",
                "CREATE VIEW top_asc AS SELECT id FROM t ORDER BY v LIMIT 2",
                "CREATE VIEW agg AS SELECT LIST(id ORDER BY v DESC) AS ids FROM t",
            ],
            new HashSet<string>(StringComparer.Ordinal) { "r", "top_desc", "top_asc", "agg" },
            dialect: SqlDialect.DuckDb);
        prog.Table("t").Insert(1, 100.0);
        prog.Table("t").Insert(2, 90.0);
        prog.Table("t").Insert(3, (object?)null);
        prog.Step();

        Assert.Equal(3, Ranks(prog)[3]);   // NULL last under DESC
        Assert.Equal([1, 2], Ids(prog, "top_desc"));
        Assert.Equal([1, 2], Ids(prog, "top_asc"));
        var ids = Assert.IsType<StructuralRow>(Assert.Single(Rows(prog, "agg"))[0]);
        Assert.Equal([1, 2, 3], ids.Select(id => (int)id!));
    }

    /// <summary>A collation the caller passes wins over the dialect's.</summary>
    [Theory]
    [InlineData(NullCollation.High, 1)]
    [InlineData(NullCollation.Low, 3)]
    [InlineData(NullCollation.First, 1)]
    [InlineData(NullCollation.Last, 3)]
    public void DuckDb_AnExplicitCollationWins(NullCollation collation, long nullRank)
    {
        var prog = SqlProgram.Compile(
            [
                "CREATE TABLE t (id INT NOT NULL, v DOUBLE PRECISION)",
                "CREATE VIEW r AS SELECT id, DENSE_RANK() OVER (ORDER BY v DESC) AS rnk FROM t",
            ],
            new HashSet<string>(StringComparer.Ordinal) { "r" },
            nullCollation: collation,
            dialect: SqlDialect.DuckDb);
        prog.Table("t").Insert(1, 100.0);
        prog.Table("t").Insert(2, 90.0);
        prog.Table("t").Insert(3, (object?)null);
        prog.Step();

        Assert.Equal(nullRank, Ranks(prog)[3]);
    }

    /// <summary>The other dialects keep High when no collation is passed (Feldera's callers pass Low).</summary>
    [Theory]
    [InlineData(SqlDialect.Default)]
    [InlineData(SqlDialect.Feldera)]
    public void OtherDialects_DefaultToHigh(SqlDialect dialect)
    {
        var prog = SqlProgram.Compile(
            [
                "CREATE TABLE t (id INT NOT NULL, v DOUBLE PRECISION)",
                "CREATE VIEW r AS SELECT id, DENSE_RANK() OVER (ORDER BY v DESC) AS rnk FROM t",
            ],
            new HashSet<string>(StringComparer.Ordinal) { "r" },
            dialect: dialect);
        prog.Table("t").Insert(1, 100.0);
        prog.Table("t").Insert(3, (object?)null);
        prog.Step();

        Assert.Equal(1, Ranks(prog)[3]);   // NULL first under DESC
    }

    private static Dictionary<int, long> Ranks(CompiledProgram prog) =>
        Rows(prog, "r").ToDictionary(row => (int)row[0]!, row => (long)row[1]!);

    private static List<int> Ids(CompiledProgram prog, string view) =>
        [.. Rows(prog, view).Select(row => (int)row[0]!).Order()];

    private static List<object?[]> Rows(CompiledProgram prog, string view)
    {
        var rows = new List<object?[]>();
        foreach (var (row, w) in prog.Outputs[view].CurrentView)
        {
            for (var i = 0; i < w.Value; i++)
            {
                rows.Add([.. Enumerable.Range(0, row.Count).Select(c => row[c])]);
            }
        }

        return rows;
    }
}
