// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text.RegularExpressions;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Trampolines that read a row of the query around them: every program of <see cref="TrampolinePbtTests"/> and its
/// siblings, with what it reads filtered by the values of an outer row. For each outer row it is what the program gives
/// with the row's values written in their place, whatever the other outer rows are.
/// </summary>
internal static partial class TrampolineCorrelated
{
    /// <summary>The programs, and which of their tables are filtered; those without an ASOF join, below which a subquery
    /// reads no outer column.</summary>
    /// <param name="programs">Rows with a program's name and, in column <paramref name="query"/>, the program.</param>
    /// <param name="query">Its column.</param>
    public static TheoryData<string, string, string> Programs(IEnumerable<object[]> programs, int query = 1)
    {
        var rows = new TheoryData<string, string, string>();
        foreach (var program in programs)
        {
            var text = (string)program[query];
            if (text.Contains("ASOF", StringComparison.Ordinal))
            {
                // Refused by name: AsofJoinTests.ACorrelatedSubqueryBelowAnAsofJoin_IsRefused_AndAboveItResolves.
                continue;
            }

            foreach (var filtered in Tables().Count(text) > 1 ? new[] { "all", "first", "last" } : ["all"])
            {
                rows.Add((string)program[0], text, filtered);
            }
        }

        return rows;
    }

    public static void Check(string name, string query, string filtered, bool linear, bool runs = false)
    {
        var last = Tables().Count(query) - 1;
        string With(string k, string v)
        {
            var at = -1;
            return Tables().Replace(query, m =>
            {
                at++;
                if ((filtered == "first" && at > 0) || (filtered == "last" && at < last))
                {
                    return m.Value;
                }

                var (table, alias) = (m.Groups["table"].Value, m.Groups["alias"].Value);
                var condition = table switch
                {
                    "t" => $"id <> COALESCE({k}, 3)",
                    "e" => $"dst <> COALESCE({v}, 4) OR src = {k}",
                    _ => $"COALESCE({table}.v, 2) >= COALESCE({k}, 2)",
                };
                return $"{m.Groups["before"].Value} (SELECT * FROM {table} WHERE {condition}) {(alias.Length > 0 ? alias : table)}";
            });
        }

        TrampolinePbtTests.Check(
            name,
            $"SELECT o.k AS ok, o.v AS ov, q.* FROM f o, LATERAL ({With("o.k", "o.v")}) q",
            linear,
            asRecursion: !TrampolineRoundsPbtTests.HasWindows(name),
            runs,
            tables =>
            {
                var result = ZSet<StructuralRow, Z64>.Empty;
                foreach (var (row, weight) in tables.GetValueOrDefault("f", ZSet<StructuralRow, Z64>.Empty))
                {
                    if (TrampolineHarness.ByDefinition(With(Literal(row[0]), Literal(row[1])), tables, maxRounds: 30) is not { } own)
                    {
                        return null;
                    }

                    result += ZSet.FromEntries(own.Select(r => KeyValuePair.Create(
                        new StructuralRow([row[0], row[1], .. TrampolineHarness.Values(r.Key)]), new Z64(r.Value.Value * weight.Value))));
                }

                return result;
            },
            iterations: 12);
    }

    private static string Literal(object? value) =>
        value is null ? "CAST(NULL AS INT)" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    [GeneratedRegex(@"\b(?<before>FROM|JOIN) (?<table>[tef])\b(?: (?<alias>(?!ON\b|WHERE\b|GROUP\b|BRANCH\b|UNION\b|JOIN\b|LEFT\b|RIGHT\b|FULL\b|EXCEPT\b|INTERSECT\b|ORDER\b|CROSS\b)\w+))?")]
    private static partial Regex Tables();
}

/// <summary><see cref="TrampolineCorrelated"/> for the programs of the linear mode.</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineCorrelatedPbtTests
{
    public static TheoryData<string, string, string> Programs => TrampolineCorrelated.Programs(TrampolinePbtTests.Linear);

    [Theory]
    [MemberData(nameof(Programs))]
    public void EveryOuterRow_HasTheProgramWithItsValues(string name, string query, string filtered) =>
        TrampolineCorrelated.Check(name, query, filtered, linear: true);
}

/// <summary><see cref="TrampolineCorrelated"/> for programs that run round by round.</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineCorrelatedRoundsPbtTests
{
    public static TheoryData<string, string, string> Programs => TrampolineCorrelated.Programs(TrampolineRoundsPbtTests.InRounds);

    [Theory]
    [MemberData(nameof(Programs))]
    public void EveryOuterRow_HasTheProgramWithItsValues(string name, string query, string filtered) =>
        TrampolineCorrelated.Check(name, query, filtered, linear: false);

    /// <summary>An outer row's NULL is a value like any other to what the program joins for that row.</summary>
    [Theory]
    [InlineData("LEFT", 1)]
    [InlineData("LEFT", 3)]
    [InlineData("RIGHT", 1)]
    [InlineData("RIGHT", 3)]
    [InlineData("FULL", 1)]
    [InlineData("FULL", 3)]
    public void AnOuterJoin_FindsWhatIsForTheNullOfTheOuterRow(string join, int workers)
    {
        var plan = TrampolineHarness.Resolve(
            $"""
            SELECT o.v, q.* FROM f o, LATERAL (
              WITH TRAMPOLINE w(b, x, y) BRANCH(b) AS (
                SELECT 1, x, y FROM t WHERE x <> COALESCE(o.v, 4)
                BRANCH 1: SELECT 0, w.x, d.dst FROM w {join} JOIN (SELECT * FROM e WHERE dst <> COALESCE(o.v, 4)) d ON w.x = d.src)
              SELECT x, y FROM w) q
            """,
            rounds: true);
        Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled));
        using var q = compiled!;
        q.Table("f").Push([([1, null], 1), ([1, 5], 1)]);
        q.Table("t").Push([([1, 1, 7], 1)]);
        q.Table("e").Push([([1, 2], 1)]);
        q.Step();
        Assert.Equal("(5,1,2)*1 (NULL,1,2)*1", TrampolineHarness.Show(q.Current));
    }
}

/// <summary><see cref="TrampolineCorrelated"/> for programs that keep waves apart.</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineCorrelatedWavesPbtTests
{
    public static TheoryData<string, string, string> Programs => TrampolineCorrelated.Programs(TrampolineWavesPbtTests.InWaves);

    [Theory]
    [MemberData(nameof(Programs))]
    public void EveryOuterRow_HasTheProgramWithItsValues(string name, string query, string filtered) =>
        TrampolineCorrelated.Check(name, query, filtered, linear: false);
}

/// <summary><see cref="TrampolineCorrelated"/> for programs that run as runs.</summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineCorrelatedRunsPbtTests
{
    public static TheoryData<string, string, string> Programs => TrampolineCorrelated.Programs(TrampolineRunsPbtTests.Programs, query: 2);

    [Theory]
    [MemberData(nameof(Programs))]
    public void EveryOuterRow_HasTheProgramWithItsValues(string name, string query, string filtered) =>
        TrampolineCorrelated.Check(
            name, query, filtered, linear: !query.Contains("LIMIT", StringComparison.Ordinal), runs: true);
}
