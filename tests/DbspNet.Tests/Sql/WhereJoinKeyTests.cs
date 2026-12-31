// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Operators.Nested;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DbspNet.Tests.EndToEnd;

namespace DbspNet.Tests.Sql;

/// <summary>
/// Which equality of a WHERE becomes the key of a join (docs/skipped.md, comma joins), in a query and in the body of a
/// recursion, and which rows an expression is computed for then. That the rows are right is <see cref="WhereJoinKeysDuckDbTests"/>.
/// </summary>
public class WhereJoinKeyTests
{
    private static readonly string[] Tables =
    [
        "CREATE TABLE a (g INT, v INT, s VARCHAR)",
        "CREATE TABLE b (g INT, v INT, s VARCHAR)",
        "CREATE TABLE c (g INT, v INT, s VARCHAR)",
        "CREATE TABLE n (g INT NOT NULL, v INT NOT NULL, s VARCHAR NOT NULL)",
        "CREATE TABLE m (g INT NOT NULL, v INT NOT NULL, s VARCHAR NOT NULL)",
    ];

    /// <summary>A query and its joins from the top: the number of keys, and whether a residual is left.</summary>
    public static TheoryData<string, string> Plans => new()
    {
        { "SELECT a.v FROM a, b WHERE a.g = b.g", "1" },
        { "SELECT a.v FROM a, b WHERE b.g = a.g AND a.v = b.v", "2" },
        { "SELECT a.v FROM a, b WHERE a.g = b.g AND a.v < b.v", "1+" },
        { "SELECT a.v FROM a, b WHERE a.v < b.v AND a.g = b.g", "1+" },
        { "SELECT a.v FROM a, b WHERE a.v < b.v", "0+" },
        { "SELECT a.v FROM a, b WHERE a.g = b.g OR a.v = b.v", "0+" },
        { "SELECT a.v FROM a, b WHERE a.g + b.g = 2", "0+" },
        { "SELECT a.v FROM a, b WHERE a.g = 1 AND b.g = 1", "0+" },
        { "SELECT a.v FROM a, b", "0+" },
        { "SELECT a.v FROM a CROSS JOIN b WHERE a.g = b.g", "1" },
        { "SELECT a.v FROM a JOIN b ON a.v < b.v WHERE a.g = b.g", "1+" },

        // A join that has a key keeps it, and with it its state: the other equality is looked at row by row.
        { "SELECT a.v FROM a JOIN b ON a.v = b.v WHERE a.g = b.g", "1+" },

        // NULL-safe equality is none of ON's keys either.
        { "SELECT a.v FROM a, b WHERE a.g IS NOT DISTINCT FROM b.g", "0+" },

        // Expressions: what cannot raise is a key; what may is one only where nothing else is and nothing stands before it.
        { "SELECT a.v FROM a, b WHERE COALESCE(a.g, 0) = COALESCE(b.g, 0)", "1" },
        { "SELECT a.v FROM a, b WHERE a.v < b.v AND COALESCE(a.g, 0) = b.g", "1+" },
        { "SELECT a.v FROM a, b WHERE CAST(a.s AS INT) = b.g", "1" },
        { "SELECT a.v FROM a, b WHERE CAST(a.s AS INT) = b.g AND a.v < b.v", "1+" },
        { "SELECT a.v FROM a, b WHERE CAST(a.s AS INT) = b.g AND a.v = b.v", "1+" },
        { "SELECT a.v FROM a, b WHERE a.v = b.v AND CAST(a.s AS INT) = b.g", "1+" },
        { "SELECT a.v FROM a, b WHERE a.v < b.v AND CAST(a.s AS INT) = b.g", "0+" },
        { "SELECT a.v FROM a JOIN b ON a.v < b.v WHERE CAST(a.s AS INT) = b.g", "0+" },
        { "SELECT a.v FROM a, b WHERE CAST(a.s AS INT) = b.g AND CAST(b.s AS INT) = a.g", "1+" },
        { "SELECT a.v FROM a, b WHERE a.g + 1 = b.g", "1" },

        // Each join of a list takes what links it to the tables before it.
        { "SELECT a.v FROM a, b, c WHERE a.g = b.g AND b.v = c.v", "1 1" },
        { "SELECT a.v FROM a, b, c WHERE a.g = b.g AND a.v = c.v AND b.v = c.g", "2 1" },
        { "SELECT a.v FROM a, b, c WHERE a.g = c.g AND b.v = c.v", "2 0+" },

        // Below an outer join where the WHERE goes there; an outer join itself never takes one.
        { "SELECT a.v FROM a CROSS JOIN b LEFT JOIN c ON c.g = b.v WHERE a.g = b.g", "1 1" },
        { "SELECT a.v FROM a LEFT JOIN b ON a.v < b.v WHERE a.g = b.g", "0+" },
        { "SELECT a.v FROM a FULL JOIN b ON a.v < b.v WHERE a.g = b.g", "0+" },

        // The body of a CTE that is read twice, and of a subquery, where a join with keys only is a semi-join.
        { "WITH j AS (SELECT a.g, b.v FROM a, b WHERE a.g = b.g) SELECT p.v FROM j p, j q WHERE p.v = q.g", "1 1" },
        { "SELECT a.v FROM a WHERE EXISTS (SELECT 1 FROM b, c WHERE b.g = c.g AND b.v < c.v AND b.v = a.v)", "1+" },
        { "SELECT a.v FROM a WHERE EXISTS (SELECT 1 FROM b, c WHERE b.g = c.g AND b.v = a.v)", "" },

        // The step of a recursion, and its base.
        { "WITH RECURSIVE r AS (SELECT g, v FROM a UNION ALL SELECT r.g, b.v FROM r, b WHERE r.v = b.g) SELECT v FROM r", "1" },
        { "WITH RECURSIVE r AS (SELECT a.g, b.v FROM a, b WHERE a.g = b.g UNION ALL SELECT r.g, b.v FROM r, b, c WHERE r.v = b.g AND b.v = c.g) SELECT v FROM r", "1 1 1" },
    };

    [Theory]
    [MemberData(nameof(Plans))]
    public void AnEqualityOfTheSides_IsAKeyOfAJoinWithoutOne(string sql, string joins) =>
        Assert.Equal(joins, Joins(PlanOptimizer.Optimize(Resolve(sql))));

    /// <summary>What a join without a key is, stays as it was, and with it the fingerprint of a program that has saved
    /// state: the constant of the comma stands before the conjuncts.</summary>
    [Fact]
    public void AJoinThatGetsNoKey_KeepsItsResidual()
    {
        var join = Found(PlanOptimizer.Optimize(Resolve("SELECT a.v FROM a, b WHERE a.v < b.v"))).Single();
        Assert.Equal(2, ExpressionRewriter.SplitAnd(join.Residual!).Count);
        Assert.IsType<ResolvedLiteral>(ExpressionRewriter.SplitAnd(join.Residual!)[0]);
    }

    /// <summary>The spelling of a join does not show in its plan.</summary>
    [Theory]
    [InlineData("SELECT a.v, b.v FROM a, b WHERE a.g = b.g", "SELECT a.v, b.v FROM a JOIN b ON a.g = b.g")]
    [InlineData("SELECT a.v, b.v FROM a, b WHERE a.g = b.g AND a.v < b.v", "SELECT a.v, b.v FROM a JOIN b ON a.g = b.g AND a.v < b.v")]
    [InlineData("SELECT a.v FROM a, b WHERE a.g + 1 = b.g", "SELECT a.v FROM a JOIN b ON a.g + 1 = b.g")]
    [InlineData(
        "WITH RECURSIVE r(x, y) AS (SELECT g, v FROM a UNION SELECT r.x, b.v FROM r, b WHERE r.y = b.g) SELECT x, y FROM r",
        "WITH RECURSIVE r(x, y) AS (SELECT g, v FROM a UNION SELECT r.x, b.v FROM r JOIN b ON r.y = b.g) SELECT x, y FROM r")]
    [InlineData(
        "WITH RECURSIVE r(b, x, y) USING TRAMPOLINE (b) AS (SELECT 1, g, v FROM a BRANCH 1: SELECT 0, r.x, b.v FROM r, b WHERE r.y = b.g) SELECT x, y FROM r",
        "WITH RECURSIVE r(b, x, y) USING TRAMPOLINE (b) AS (SELECT 1, g, v FROM a BRANCH 1: SELECT 0, r.x, b.v FROM r JOIN b ON r.y = b.g) SELECT x, y FROM r")]
    [InlineData(
        "WITH RECURSIVE r AS (SELECT g, v FROM a UNION ALL SELECT r.g, b.v FROM r, b WHERE r.v = b.g) SELECT g, v FROM r",
        "WITH RECURSIVE r AS (SELECT g, v FROM a UNION ALL SELECT r.g, b.v FROM r JOIN b ON r.v = b.g) SELECT g, v FROM r")]
    public void WithAComma_AndWithOn_AreOnePlan(string comma, string on)
    {
        Assert.Equal(
            PlanFingerprint.OfQuery(PlanOptimizer.Optimize(Resolve(on))),
            PlanFingerprint.OfQuery(PlanOptimizer.Optimize(Resolve(comma))));
    }

    /// <summary>In a loop too the join holds rows by key: as many operators and rows as with ON.</summary>
    [Theory]
    [InlineData("SELECT r.x, b.v FROM r, b WHERE r.y = b.g", "SELECT r.x, b.v FROM r JOIN b ON r.y = b.g")]
    [InlineData("SELECT r.x, c.v FROM r, b, c WHERE r.y = b.g AND b.v = c.g", "SELECT r.x, c.v FROM r JOIN b ON r.y = b.g JOIN c ON b.v = c.g")]
    [InlineData("SELECT p.x, q.y FROM r p, r q WHERE p.y = q.x", "SELECT p.x, q.y FROM r p JOIN r q ON p.y = q.x")]
    [InlineData(
        "SELECT z.x, z.v FROM (WITH k AS (SELECT r.x, b.v FROM r, b WHERE r.y = b.g) SELECT p.x, q.v FROM k p JOIN k q ON p.v = q.x) z",
        "SELECT z.x, z.v FROM (WITH k AS (SELECT r.x, b.v FROM r JOIN b ON r.y = b.g) SELECT p.x, q.v FROM k p JOIN k q ON p.v = q.x) z")]
    public void InARecursion_ItRunsAsWithOn(string comma, string on)
    {
        (int Operators, long Rows, int Result) Run(string step)
        {
            var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(Resolve(
                $"WITH MUTUALLY RECURSIVE r(x INT, y INT) AS (SELECT g, v FROM a UNION {step}) SELECT x, y FROM r")));
            foreach (var table in q.Inputs.Keys)
            {
                for (var i = 0; i < 12; i++)
                {
                    q.Table(table).Insert(i, i + 1, "x");
                }
            }

            q.Step();
            var nested = q.Circuit.Operators.OfType<NestedCircuitOperator>().Single();
            return (nested.OperatorCount, nested.RetainedRows, q.Current.Count);
        }

        var (withOn, withComma) = (Run(on), Run(comma));
        Assert.Equal(withOn, withComma);
        Assert.True(withOn.Result > 12);
    }

    /// <summary>What may fail is computed in a loop only for pairs with one key, in the body and in a CTE that the body reads.</summary>
    [Theory]
    [InlineData("SELECT r.x, b.v FROM r, b WHERE 100 / (r.y - b.g + 1) > 0 AND r.y = b.g")]
    [InlineData("SELECT z.x, z.v FROM (WITH k AS (SELECT r.x, b.v FROM r, b WHERE 100 / (r.y - b.g + 1) > 0 AND r.y = b.g) SELECT p.x, p.v FROM k p JOIN k q ON p.v = q.v) z")]
    public void InARecursion_WhatMayFail_IsComputedForPairsWithOneKey(string step)
    {
        var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(Resolve(
            $"WITH MUTUALLY RECURSIVE r(x INT, y INT) AS (SELECT g, v FROM a UNION {step}) SELECT x, y FROM r")));
        for (var i = 0; i < 12; i++)
        {
            q.Table("a").Insert(i, i + 1, "x");
            q.Table("b").Insert(i, i + 1, "x");
        }

        q.Step();
        Assert.Equal(12 * 13 / 2, q.Current.Count);
    }

    /// <summary>A cast that may fail is computed only for the rows it was: those that another key, or a conjunct before it,
    /// lets through. Without NULLs, where AND stops at the first that is false.</summary>
    [Theory]
    [InlineData("a.g = b.g AND CAST(a.s AS INT) = b.v")]
    [InlineData("CAST(a.s AS INT) = b.v AND a.g = b.g")]
    [InlineData("a.g + 0 < b.g + 1 AND a.g >= b.g AND CAST(a.s AS INT) = b.v")]
    [InlineData("a.g < 5 AND CAST(a.s AS INT) = b.v")]
    public void ACastThatMayFail_IsNotComputed_ForARowThatHasNoPartner(string where)
    {
        var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(Resolve($"SELECT a.g FROM n AS a, m AS b WHERE {where}")));
        q.Table("n").Insert(1, 1, "7");
        q.Table("n").Insert(9, 9, "seven"); // 9 is not below 5, and no b has it
        q.Table("m").Insert(1, 7, "");
        q.Table("m").Insert(12, 7, "");
        q.Step();
        Assert.Equal("1", string.Join(' ', q.Current.Select(r => r.Key[0])));
    }

    /// <summary>The same in a CTE that is read twice, on the typed path and off it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACastThatMayFail_InACte_IsNotComputed_ForARowThatHasNoPartner(bool structural)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE a (g INT NOT NULL, s VARCHAR NOT NULL)"));
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE b (g INT NOT NULL, v INT NOT NULL)"));
        var plan = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(
            "WITH j AS (SELECT a.g, b.v FROM a, b WHERE CAST(a.s AS INT) = b.v AND a.g = b.g) SELECT p.g, q.v FROM j p JOIN j q ON p.g = q.g"))).Query;
        var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(plan), snapshotCodecs: null, new CompileOptions { ShareArrangements = structural });
        q.Table("a").Insert(1, "7");
        q.Table("a").Insert(9, "seven");
        q.Table("b").Insert(1, 7);
        q.Step();
        Assert.Equal(1, q.WeightOf(1, 7).Value);
    }

    /// <summary>The only equality is a key though it may fail: it was computed for every row anyway that has any row on the
    /// other side.</summary>
    [Fact]
    public void ACastThatMayFail_AsTheOnlyEquality_FailsAsItDid()
    {
        var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(Resolve("SELECT a.g FROM a, b WHERE CAST(a.s AS INT) = b.v")));
        q.Table("a").Insert(9, 9, "seven");
        q.Table("b").Insert(1, 7, "");
        Assert.ThrowsAny<Exception>(q.Step);
    }

    /// <summary>A join that an optimized body of a loop reads twice, as one node, compiles once in front of the loop: neither
    /// reader's projection is folded into it (the option keeps the query off the typed path, which folds none).</summary>
    [Theory]
    [InlineData("a LEFT JOIN b ON a.g = b.g")]
    [InlineData("a, b WHERE a.g = b.g AND a.s < b.s")]
    public void AJoinThatALoopReadsTwice_CompilesOnce(string join)
    {
        var q = PlanToCircuit.Compile(PlanOptimizer.Optimize(Resolve(
            $"""
            WITH MUTUALLY RECURSIVE r(x INT, y INT) AS (
              SELECT g, v FROM c
              UNION SELECT r.x, j.p FROM r JOIN (SELECT a.v + b.v AS p FROM {join}) j ON r.y = j.p
              UNION SELECT j.p, r.y FROM r JOIN (SELECT a.v - b.v AS p FROM {join}) j ON r.x = j.p)
            SELECT x, y FROM r
            """)), snapshotCodecs: null, new CompileOptions { ShareArrangements = true });
        Assert.Single(q.CollectStats(), o => o.Name.Contains("Join", StringComparison.Ordinal));
    }

    private static LogicalPlan Resolve(string sql)
    {
        var resolver = new Resolver(new Catalog());
        foreach (var table in Tables)
        {
            resolver.Resolve(Parser.ParseStatement(table));
        }

        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query;
    }

    private static string Joins(LogicalPlan plan) =>
        string.Join(' ', Found(plan).Select(j => $"{j.EquiKeys.Count}{(j.Residual is null ? "" : "+")}"));

    // Each once, a CTE as the compiler builds it.
    private static List<JoinPlan> Found(LogicalPlan plan)
    {
        var found = new List<JoinPlan>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        void Walk(LogicalPlan p)
        {
            if (!seen.Add(p))
            {
                return;
            }

            if (p is JoinPlan join)
            {
                found.Add(join);
            }

            if (p is CteScanPlan scan && seen.Add(scan.Cte))
            {
                Walk(PlanToCircuit.OptimizedBody(scan.Cte));
            }

            if (p is RecursivePlan recursion)
            {
                foreach (var relation in recursion.Loop.Relations.Where(seen.Add))
                {
                    Walk(PlanOptimizer.OptimizeLoopBody(relation));
                }

                return;
            }

            PlanToCircuit.ForEachChild(p, Walk);
        }

        Walk(plan);
        return found;
    }
}
