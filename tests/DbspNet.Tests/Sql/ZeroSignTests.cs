// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>
/// -0.0 and 0.0 are one value to a row, so no function may tell them apart: a trace holds whichever it met first, and the
/// row taken away later may have the other.
/// </summary>
public class ZeroSignTests
{
    public static TheoryData<string> Functions => new()
    {
        "printf('%.1f', x)",
        "printf('%+e|%g|%a', x, x, x)",
        "atan2(x, -1.0)",
        "atan2(1.0 * x, x)",
        "cot(x)",
        "power(x, -1)",
        "pow(x, -3)",
        "1 / x",
        "sign(x)",
        "hash(x)",
        "CAST(x AS VARCHAR)",
    };

    private static CompiledProgram Compile(string view, bool typed = false) => SqlProgram.Compile(
        ["CREATE TABLE e (a INT, x DOUBLE)", "CREATE TABLE g (a INT)", "CREATE VIEW o AS " + view],
        new HashSet<string>(["o"], StringComparer.Ordinal), ArrowSqlSnapshotCodecs.Instance,
        new CompileOptions { TypeEligibleProgramViews = typed }, dialect: SqlDialect.DuckDb);

    [Theory]
    [MemberData(nameof(Functions))]
    public void AFunction_HasOneValueForBoth(string function)
    {
        foreach (var typed in new[] { false, true })
        {
            var q = Compile($"SELECT {function} AS f FROM e", typed);
            q.Table("e").Insert(1, 0.0);
            q.Step();
            q.Table("e").Delete(1, 0.0);
            q.Table("e").Insert(1, -0.0);
            q.Step();
            q.Table("e").Delete(1, 0.0);
            q.Step();
            Assert.Empty(q.Outputs["o"].CurrentView);

            q.Table("e").Insert(1, 0.0);
            q.Table("e").Insert(2, -0.0);
            q.Step();
            Assert.Equal(2, Assert.Single(q.Outputs["o"].CurrentView).Value.Value);
        }
    }

    /// <summary>The deleted 0.0 and its deletion are still held, in runs of their own, when the -0.0 comes and is read.</summary>
    [Theory]
    [MemberData(nameof(Functions))]
    public void WhatATraceHeldBefore_ShowsNowhere(string function)
    {
        _ = ArrowSqlSnapshotCodecs.Instance;
        using var loops = TraceBlocksMode.UseLoops(0);
        var f = $"CAST({function.Replace("x", "e.x", StringComparison.Ordinal)} AS VARCHAR)";
        foreach (var view in new[]
        {
            $"SELECT e.a, {f} AS f FROM g JOIN e ON g.a = e.a",
            $"WITH RECURSIVE r (a, f) AS (SELECT a, 'none' FROM g UNION SELECT e.a, {f} FROM r JOIN e ON r.a = e.a) SELECT a, f FROM r",
        })
        {
            var q = Compile(view);
            q.Table("e").Push(Enumerable.Range(10, 40).Select(i => (new object?[] { i, 1.0 + i }, 1L)));
            q.Table("e").Insert(1, 0.0);
            q.Step();
            q.Table("e").Delete(1, 0.0);
            q.Step();
            q.Table("e").Insert(1, -0.0);
            q.Step();
            q.Table("g").Insert(1);
            q.Step();
            Assert.NotEmpty(q.Outputs["o"].CurrentView);
            q.Table("e").Delete(1, -0.0);
            q.Step();
            q.Table("g").Delete(1);
            q.Step();
            Assert.Empty(q.Outputs["o"].CurrentView);
        }
    }
}
