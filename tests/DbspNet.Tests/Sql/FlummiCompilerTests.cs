// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Flummi;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

/// <summary>The compiler of Flummi by itself: what it refuses and where, names and types, and the form of its queries.
/// What programs give is <see cref="EndToEnd.FlummiDuckDbTests"/>.</summary>
public class FlummiCompilerTests
{
    private static string Compile(string program, FlummiTarget target = FlummiTarget.Trampoline) =>
        FlummiCompiler.Compile(program, TrampolineHarness.Catalog(), target);

    [Theory]
    [InlineData("{ EMIT }", 1, 8, "expected a variable, got '}'")]
    [InlineData("{ LET a = §1§\n  EMIT a }", 2, 3, "expected '}', got 'EMIT'")]
    [InlineData("{ LET a = §1§; EMIT a; }", 1, 24, "expected a statement, got '}'")]
    [InlineData("LET a = §1§ x", 1, 13, "expected the end of the program, got 'x'")]
    [InlineData("LET a = §1", 1, 9, "expected a closing §, got '§'")]
    [InlineData("LET a = 1", 1, 9, "expected §SQL§, got '1'")]
    [InlineData("LET a = § §", 1, 9, "empty SQL")]
    [InlineData("LET loop = §1§", 1, 5, "expected a variable, got 'loop'")]
    [InlineData("{ LET a = §1§;\n  BREAK }", 2, 3, "BREAK outside a loop")]
    [InlineData("LET a = §1§, a = §2§", 1, 14, "variable 'a' is assigned twice at once")]
    [InlineData("LET a = §{1} + 1§[b]", 1, 10, "{1} names no variable of the list after the SQL, §…§[v, …]")]
    [InlineData("{ DECLARE a, a : §INT§; LET a = §1§; EMIT a }", 1, 14, "variable 'a' is declared twice")]
    [InlineData("{ DECLARE a : §{b}§; LET a = §1§; EMIT a }", 1, 15, "a type reads no variables")]
    [InlineData("LET a = §1§", 1, 1, "the program emits nothing")]
    [InlineData("{ LET a = §1§; STOP; EMIT a }", 1, 3, "the program emits nothing")]
    [InlineData("{ LET a = §{b}§; EMIT a }", 1, 13, "variable 'b' is read before it is written")]
    // Written on one way only, and in a loop that may not have come round.
    [InlineData("{ IF §1 = 1§ THEN LET a = §1§; EMIT a }", 1, 37, "variable 'a' is read before it is written")]
    [InlineData("{ LET n = §0§; LOOP { IF §{n} > 2§ THEN BREAK; LET n = §{n} + 1§, a = §1§ }; EMIT a }", 1, 83, "variable 'a' is read before it is written")]
    [InlineData("{ LET a = §1§; EMIT a; EMIT a, a }", 1, 24, "EMIT gives 2 values, the first one 1")]
    [InlineData("{ LET a = §1§, b = §'x'§; EMIT a; EMIT b }", 1, 40, "EMIT gives 'b', of type VARCHAR, where the first one gives 'a', of type INTEGER: DECLARE one of them")]
    [InlineData("{ LET a = §NULL§; EMIT a }", 1, 7, "variable 'a' gets its type from its first value, which is NULL: DECLARE a : §type§")]
    [InlineData("{ FORK a, b = §SELECT id FROM t§; EMIT a }", 1, 15, "§SELECT id FROM t§ gives 1 columns for 2 variables")]
    [InlineData("{ LET a = §1§;\n  LET a = §{a} + nothing§; EMIT a }", 2, 11, "unknown column 'nothing'")]
    [InlineData("{ LET a = §1 +§; EMIT a }", 1, 11, "§1 +§: ")]
    public void WhatIsWrong_IsSaidWithItsPlace(string program, int line, int column, string message)
    {
        foreach (var target in Enum.GetValues<FlummiTarget>())
        {
            var e = Assert.Throws<FlummiException>(() => Compile(program, target));
            Assert.Contains(message, e.Message, StringComparison.Ordinal);
            Assert.Equal((line, column), (e.Position.Line, e.Position.Column));
        }
    }

    /// <summary>The columns are the variables of the first EMIT, each name once; a variable's type is the declared one, or
    /// that of the first value in the text.</summary>
    [Theory]
    [InlineData("{ FORK a, b = §SELECT id, x FROM t§; EMIT a, a, b; LET c = b; EMIT c, a, a }", "a INTEGER, a_1 INTEGER, b INTEGER")]
    [InlineData("{ LET a = §1§, a_1 = §2§; EMIT a, a_1, a }", "a INTEGER, a_1 INTEGER, a_2 INTEGER")]
    [InlineData("{ DECLARE a : §BIGINT§; LET a = §1§; EMIT a }", "a BIGINT")]
    [InlineData("{ DECLARE a : §VARCHAR§; LET a = §NULL§; EMIT a }", "a VARCHAR")]
    [InlineData("{ LET a = §CAST(1 AS DECIMAL(5, 2))§; LET a = §{a} * 2§; EMIT a }", "a DECIMAL(5,2)")]
    [InlineData("{ LET a = §1§; LOOP { LET a = §{a} + 1.5§; IF §{a} > 5§ THEN BREAK }; EMIT a }", "a INTEGER")]
    public void Columns_AreTheFirstEmits(string program, string columns)
    {
        foreach (var target in new[] { FlummiTarget.Trampoline, FlummiTarget.MutuallyRecursive })
        {
            var schema = TrampolineHarness.Resolve(Compile(program, target)).Schema;
            Assert.Equal(columns, string.Join(", ", schema.Columns.Select(c => $"{c.Name} {c.Type.Name}")));
        }
    }

    /// <summary>A piece of the program is a branch: siblings that do not notice one another take the ways of their own.</summary>
    [Theory]
    [InlineData("{ LET a = §1§; EMIT a }")]
    // A loop that never comes round is none.
    [InlineData("{ LET a = §1§; LOOP { EMIT a; BREAK } }")]
    [InlineData("{ FORK a = §SELECT id FROM t§; LOOP { IF §{a} > 5§ THEN BREAK; LET a = §{a} + 1§ }; EMIT a }", 2)]
    // The outer loop, and the inner one with what follows it.
    [InlineData("{ LET a = §1§; LOOP { LET b = §0§; LOOP { IF §{b} > {a}§ THEN BREAK; LET b = §{b} + 1§ }; LET a = §{a} + 1§; IF §{a} > 3§ THEN BREAK }; EMIT a }", 2, 3)]
    // The loop, and what follows it, for those that pass by it get there too.
    [InlineData("{ FORK a = §SELECT id FROM t§; IF §{a} > 2§ THEN LOOP { IF §{a} > 9§ THEN BREAK; LET a = §{a} * 2§ }; LET a = §{a} + 1§; EMIT a }", 3, 7)]
    public void Pieces_AreBranches(string program, params int[] labels)
    {
        var loops = TrampolineHarness.Loops(TrampolineHarness.Resolve(Compile(program)));
        if (labels.Length == 0)
        {
            Assert.Empty(loops);
            return;
        }

        var sql = Compile(program);
        Assert.Equal(labels, System.Text.RegularExpressions.Regex.Matches(sql, @"BRANCH (\d+): ").Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.False(Assert.Single(loops).Trampoline!.Staged);
    }

    /// <summary>With GATHER or SYNC a round is a pass over the whole program, in one branch for all siblings.</summary>
    [Theory]
    [InlineData("GATHER c = §count(*)§ BY a")]
    [InlineData("SYNC BY a")]
    public void SiblingsThatNoticeOneAnother_GoTogether(string statement)
    {
        var sql = Compile($"{{ FORK a = §SELECT id FROM t§; LOOP {{ IF §{{a}} > 5§ THEN BREAK; LET a = §{{a}} + 1§; {statement} }}; EMIT a }}");
        Assert.Contains("BRANCH 1 MERGE: ", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("BRANCH 2", sql, StringComparison.Ordinal);
        Assert.True(Assert.Single(TrampolineHarness.Loops(TrampolineHarness.Resolve(sql))).Trampoline!.Staged);
    }

    /// <summary>NULL is a group of its own to SYNC BY as it is to GROUP BY, where the authors' compiler lets siblings with a
    /// NULL pass each by itself.</summary>
    [Fact]
    public void Null_IsAKeyToMeetBy()
    {
        // Sibling i arrives after i rounds; those with the same x go on together.
        const string Program =
            """
            { FORK i, x = §SELECT id, x FROM t§; LET n = §0§;
              LOOP { IF §{n} >= {i}§ THEN BREAK; LET n = §{n} + 1§ };
              SYNC BY x; GATHER c = §count(*)§ BY x; EMIT x, c }
            """;
        foreach (var target in new[] { FlummiTarget.Trampoline, FlummiTarget.MutuallyRecursive })
        {
            var q = PlanToCircuit.Compile(TrampolineHarness.Resolve(Compile(Program, target)));
            foreach (var (id, x) in new (int, int?)[] { (0, null), (3, null), (1, 7), (2, 7), (5, 7) })
            {
                q.Table("t").Insert(id, x, 0);
            }

            q.Step();
            Assert.Equal(TrampolineHarness.Show(ZSet.FromEntries([Row(null, 2L), Row(7, 3L)])), TrampolineHarness.Show(q.Current));
        }

        static KeyValuePair<StructuralRow, Core.Algebra.Z64> Row(params object?[] values) => new(new StructuralRow(values), Core.Algebra.Z64.One);
    }

    /// <summary>Braces that name nothing are SQL, comments end with their box, and names of the program's are quoted.</summary>
    [Fact]
    public void EmbeddedSql_IsTakenAsItIs()
    {
        const string Program =
            """
            { FORK select = §SELECT id FROM t§; LET Select = §2 -- two§;
              LET s = §{'a': {select}, 'b': {0}}['b'] + {select}§[Select];
              EMIT select, s }
            """;
        var sql = FlummiCompiler.Compile(Program, TrampolineHarness.Catalog(), dialect: SqlDialect.DuckDb);
        Assert.Contains("{'a': \"@\".\"select\", 'b': \"@\".\"Select\"}['b']", sql, StringComparison.Ordinal);
        var program = SqlProgram.Compile([.. TrampolineHarness.Tables, $"CREATE VIEW v AS {sql}"], new HashSet<string> { "v" }, dialect: SqlDialect.DuckDb);
        program.Table("t").Insert(5, null, null);
        program.Step();
        Assert.Equal("(5,7)*1", TrampolineHarness.Show(program.Outputs["v"].CurrentView));
    }

    /// <summary>The dialect is that of the embedded SQL: DuckDB's <c>/</c> gives a DOUBLE.</summary>
    [Fact]
    public void Types_AreTheDialects()
    {
        const string Program = "{ FORK a = §SELECT id FROM t§; LET h = §{a} / 2§; EMIT h }";
        foreach (var (dialect, type) in new[] { (SqlDialect.Default, "INTEGER"), (SqlDialect.DuckDb, "DOUBLE") })
        {
            var sql = FlummiCompiler.Compile(Program, TrampolineHarness.Catalog(), dialect: dialect);
            var program = SqlProgram.Compile([.. TrampolineHarness.Tables, $"CREATE VIEW v AS {sql}"], new HashSet<string> { "v" }, dialect: dialect);
            Assert.StartsWith(type, program.Outputs["v"].Schema[0].Type.Name, StringComparison.Ordinal);
        }
    }

    private static readonly FlummiTarget[] Targets = [FlummiTarget.Trampoline, FlummiTarget.MutuallyRecursive];

    private static string Run(string program, FlummiTarget target, params int[] ids)
    {
        var q = PlanToCircuit.Compile(TrampolineHarness.Resolve(Compile(program, target)), options: new CompileOptions { RecursionLimit = 100 });
        foreach (var id in ids)
        {
            q.Table("t").Insert(id, null, null);
        }

        q.Step();
        return TrampolineHarness.Show(q.Current);
    }

    /// <summary>All siblings are rows of one query: an aggregate in a box would see them all, an UNNEST would make more of
    /// them. In a subquery it is about the one.</summary>
    [Theory]
    [InlineData("LET s = §SUM({x})§; EMIT s")]
    [InlineData("LET s = §1 + MAX({x}) OVER ()§; EMIT s")]
    [InlineData("LET s = §ROW_NUMBER() OVER (ORDER BY {x})§; EMIT s")]
    [InlineData("LET s = §unnest([{x}, 1])§; EMIT s")]
    [InlineData("IF §COUNT(*) > 1§ THEN EMIT x")]
    public void ABoxForOneSibling_SeesNoOther(string rest)
    {
        foreach (var target in Targets)
        {
            var e = Assert.Throws<FlummiException>(() => Compile($"{{ FORK x = §SELECT id FROM t§; {rest} }}", target));
            Assert.Contains("is a value of one sibling", e.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnAggregateInASubquery_IsAValueOfASibling()
    {
        foreach (var target in Targets)
        {
            Assert.Equal("(1,1)*1 (4,2)*1", Run("{ FORK x = §SELECT id FROM t§; LET n = §(SELECT COUNT(*) FROM t WHERE t.id <= {x})§; EMIT x, n }", target, 1, 4));
        }
    }

    /// <summary>A program that begins with a loop comes back to its first statement.</summary>
    [Fact]
    public void ALoopAtTheStart_Loops()
    {
        foreach (var target in Targets)
        {
            // Each round adds a sibling for each row of t; the ones with 5 leave.
            var program = "LOOP { FORK x = §SELECT id FROM t§; EMIT x; IF §{x} > 3§ THEN BREAK }";
            Assert.Equal("(5)*1", Run(program, target, 5));
            Assert.Contains("100", Assert.Throws<InvalidOperationException>(() => Run(program, target, 1, 5)).Message, StringComparison.Ordinal);
        }
    }

    /// <summary>Values of every type of a row: a tuple, a struct with names that need quotes, a list of them.</summary>
    [Theory]
    [InlineData("LET p = §ROW({x}, 2)§; LET s = §{p}[1] + 1§", "(4)*1")]
    [InlineData("LET p = §{'order key': {x}, 'b': [1, 2]}§; LET s = §{p}['order key'] + {p}['b'][2]§", "(5)*1")]
    [InlineData("LET p = §[ROW({x}, {'a \"b\"': 5})]§; LET s = §{p}[1][2]['a \"b\"']§", "(5)*1")]
    public void NestedTypes_GoRound(string lets, string expected)
    {
        foreach (var target in Targets)
        {
            // The value is kept over the loop's rounds.
            var program = $"{{ FORK x = §SELECT id FROM t§; {lets}; LET n = §2§; LOOP {{ IF §{{n}} = 0§ THEN BREAK; LET n = §{{n}} - 1§; {lets} }}; EMIT s }}";
            Assert.Equal(expected, Run(program, target, 3));
        }
    }

    [Fact]
    public void AForkOverAnUnnest_IsASiblingForEachElement() =>
        Assert.All(Targets, target => Assert.Equal("(1)*1 (2)*1", Run("{ FORK x = §SELECT unnest([1, 2])§; EMIT x }", target)));

    /// <summary>A first value whose type a NULL or an empty list leaves open.</summary>
    [Theory]
    [InlineData("NULL")]
    [InlineData("[]")]
    [InlineData("ROW(1, NULL)")]
    public void AnOpenType_AsksForADeclaration(string value)
    {
        var e = Assert.Throws<FlummiException>(() => Compile($"{{ LET p = §{value}§; EMIT p }}"));
        Assert.Contains("DECLARE p : §type§", e.Message, StringComparison.Ordinal);
    }
}
