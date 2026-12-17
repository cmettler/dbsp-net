// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

public class RecursiveCteTests
{
    private static CompiledQuery Compile(string[] ddl, string query, CompileOptions? options = null)
    {
        var catalog = new Catalog();
        var resolver = new Resolver(catalog);
        foreach (var s in ddl)
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        var plan = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
        return PlanToCircuit.Compile(plan, options: options);
    }

    private static long WeightOf(ZSet<StructuralRow, Z64> z, params object?[] row) =>
        z.WeightOf(new StructuralRow(SqlTestHelpers.EncodeStrings(row))).Value;

    // ---- Parser ----

    [Fact]
    public void Parser_WithRecursive_SetsFlag()
    {
        var stmt = (SelectStatement)Parser.ParseStatement(
            "WITH RECURSIVE r AS (SELECT 1 AS x FROM t UNION ALL SELECT x FROM r) SELECT x FROM r");
        Assert.Single(stmt.Ctes);
        Assert.True(stmt.Ctes[0].IsRecursive);
    }

    [Fact]
    public void Parser_WithoutRecursive_FlagIsFalse()
    {
        var stmt = (SelectStatement)Parser.ParseStatement(
            "WITH c AS (SELECT a FROM t) SELECT a FROM c");
        Assert.False(stmt.Ctes[0].IsRecursive);
    }

    [Fact]
    public void Parser_RecursiveFlagPropagatesToAllCtesInClause()
    {
        var stmt = (SelectStatement)Parser.ParseStatement(
            "WITH RECURSIVE a AS (SELECT 1 AS x FROM t UNION ALL SELECT x FROM a), b AS (SELECT x FROM a) SELECT x FROM b");
        Assert.Equal(2, stmt.Ctes.Count);
        Assert.True(stmt.Ctes[0].IsRecursive);
        Assert.True(stmt.Ctes[1].IsRecursive);
    }

    // ---- Resolver errors ----

    [Fact]
    public void Resolver_RecursiveCteMustBeAUnion()
    {
        var cat = new Catalog();
        var r = new Resolver(cat);
        r.Resolve(Parser.ParseStatement("CREATE TABLE t (a INT NOT NULL)"));

        var e = Assert.Throws<ResolveException>(() => r.Resolve(Parser.ParseStatement(
            "WITH RECURSIVE r AS (SELECT a FROM r) SELECT a FROM r")));
        Assert.Contains("must be a UNION or UNION ALL", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithRecursive_ACteThatDoesNotReadItself_IsAnOrdinaryCte()
    {
        // RECURSIVE marks the clause, not each CTE (standard SQL): a CTE that never reads itself is
        // an ordinary CTE, a multiset like any query.
        var q = Compile(
            ["CREATE TABLE t (a INT NOT NULL)"],
            "WITH RECURSIVE r AS (SELECT a FROM t UNION ALL SELECT a FROM t) SELECT a FROM r");
        q.Table("t").Insert(1);
        q.Step();
        Assert.Equal(2, WeightOf(q.Current, 1));
    }

    [Fact]
    public void Resolver_RecursiveCteAllBranchesSelfReferencing_Throws()
    {
        var cat = new Catalog();
        var r = new Resolver(cat);
        r.Resolve(Parser.ParseStatement("CREATE TABLE t (a INT NOT NULL)"));

        // No base case: every branch references the CTE.
        Assert.Throws<ResolveException>(() => r.Resolve(Parser.ParseStatement(
            "WITH RECURSIVE r AS (SELECT a FROM r UNION ALL SELECT a FROM r) SELECT a FROM r")));
    }

    // ---- Transitive closure ----

    [Fact]
    public void TransitiveClosure_FindsAllReachablePairs()
    {
        // Graph: 1 -> 2 -> 3 -> 4, plus 2 -> 5.
        // Reachable pairs: (1,2),(2,3),(3,4),(2,5) base + transitive closure.
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, dst FROM reach");

        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(3, 4);
        q.Table("edges").Insert(2, 5);
        q.Step();

        // Direct edges.
        Assert.Equal(1, WeightOf(q.Current, 1, 2));
        Assert.Equal(1, WeightOf(q.Current, 2, 3));
        Assert.Equal(1, WeightOf(q.Current, 3, 4));
        Assert.Equal(1, WeightOf(q.Current, 2, 5));
        // Transitive reachability.
        Assert.Equal(1, WeightOf(q.Current, 1, 3));
        Assert.Equal(1, WeightOf(q.Current, 1, 4));
        Assert.Equal(1, WeightOf(q.Current, 1, 5));
        Assert.Equal(1, WeightOf(q.Current, 2, 4));
        Assert.Equal(8, q.Current.Count);
    }

    [Fact]
    public void TransitiveClosure_IsIncrementalAcrossTicks()
    {
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, dst FROM reach");

        // Tick 1: chain 1 -> 2 -> 3.
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Step();
        // Expected reach: (1,2),(2,3),(1,3) — three pairs.
        Assert.Equal(3, q.Current.Count);

        // Tick 2: add edge 3 -> 4. Delta contains NEW pairs only.
        q.Table("edges").Insert(3, 4);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 3, 4));  // direct edge
        Assert.Equal(1, WeightOf(q.Current, 2, 4));  // 2 via 3
        Assert.Equal(1, WeightOf(q.Current, 1, 4));  // 1 via 2 via 3
        // The three previously-emitted pairs should NOT re-emit.
        Assert.Equal(0, WeightOf(q.Current, 1, 2));
        Assert.Equal(0, WeightOf(q.Current, 2, 3));
        Assert.Equal(0, WeightOf(q.Current, 1, 3));
    }

    [Fact]
    public void TransitiveClosure_RetractionRemovesAffectedPairs()
    {
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, dst FROM reach");

        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Step();
        // Reach: (1,2),(2,3),(1,3).

        // Remove the bridging edge.
        q.Table("edges").Delete(2, 3);
        q.Step();
        // Pairs that should be retracted: (2,3) and (1,3).
        Assert.Equal(-1, WeightOf(q.Current, 2, 3));
        Assert.Equal(-1, WeightOf(q.Current, 1, 3));
        Assert.Equal(0, WeightOf(q.Current, 1, 2));  // still reachable
    }

    // ---- Cycles in the graph ----

    [Fact]
    public void CyclicGraph_Terminates_UnderSetSemantics()
    {
        // 1 -> 2 -> 1 (cycle). Set semantics ensures we don't diverge.
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, dst FROM reach");

        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 1);
        q.Step();

        // Reachable pairs: (1,2),(2,1),(1,1),(2,2).
        Assert.Equal(1, WeightOf(q.Current, 1, 2));
        Assert.Equal(1, WeightOf(q.Current, 2, 1));
        Assert.Equal(1, WeightOf(q.Current, 1, 1));
        Assert.Equal(1, WeightOf(q.Current, 2, 2));
        Assert.Equal(4, q.Current.Count);
    }

    // ---- Filtering ----

    [Fact]
    public void RecursiveCte_CanBeFilteredByOuterQuery()
    {
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT dst FROM reach WHERE src = 1");

        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(3, 4);
        q.Table("edges").Insert(5, 6);   // disconnected
        q.Step();

        // Reachable from 1: {2, 3, 4}.
        Assert.Equal(1, WeightOf(q.Current, 2));
        Assert.Equal(1, WeightOf(q.Current, 3));
        Assert.Equal(1, WeightOf(q.Current, 4));
        Assert.Equal(3, q.Current.Count);
    }

    // ---- Iteration limit ----
    //
    // CompileOptions.RecursionLimit (DBSPNET_RECURSION_LIMIT, default 10,000)
    // bounds the iterations of one step's loop. A recursion that produces fresh
    // rows forever reaches it, and so does a finite one whose derivations are
    // longer than the limit; NoRecursionLimit lifts it.

    private const string Counter =
        "WITH RECURSIVE r AS (SELECT x FROM t UNION ALL SELECT x + 1 AS x FROM r) SELECT x FROM r";

    private const string Reach =
        "WITH RECURSIVE reach AS ( " +
        "    SELECT src, dst FROM edges " +
        "    UNION ALL " +
        "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
        "SELECT src, dst FROM reach";

    // Both compile paths build the loop: the typed one, which a query takes when it
    // can, and the structural one (ShareArrangements is structural-only, so it forces
    // that path).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecursionLimit_ADivergentRecursion_FailsTheStepAtTheLimit(bool structural)
    {
        var q = Compile(
            ["CREATE TABLE t (x INT NOT NULL)"], Counter, new CompileOptions { RecursionLimit = 50, ShareArrangements = structural });
        q.Table("t").Insert(0);
        var e = Assert.Throws<InvalidOperationException>(() => q.Step());
        Assert.Contains("did not converge after 50 iterations", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecursionLimit_BoundsALongDerivation_AndNoRecursionLimitLiftsIt(bool structural)
    {
        // A chain of 30 edges in one step: its closure takes about 30 iterations.
        CompiledQuery Chain(int? limit)
        {
            var q = Compile(
                ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
                Reach,
                new CompileOptions { RecursionLimit = limit, ShareArrangements = structural });
            for (var i = 0; i < 30; i++)
            {
                q.Table("edges").Insert(i, i + 1);
            }

            q.Step();
            return q;
        }

        Assert.Throws<InvalidOperationException>(() => Chain(10));
        Assert.Equal(30 * 31 / 2, Chain(CompileOptions.NoRecursionLimit).Current.Count);
        Assert.Equal(30 * 31 / 2, Chain(null).Current.Count); // DBSPNET_RECURSION_LIMIT's default, 10,000
    }

    // ---- A loop's rounds and limit, set in the plan (what Logicanet's lowering does) ----

    /// <summary>The plan of <paramref name="query"/>, its recursive loop given these rounds and limit.</summary>
    private static LogicalPlan WithLoop(string[] ddl, string query, int? rounds, int? errorLimit)
    {
        var resolver = new Resolver(new Catalog());
        foreach (var s in ddl)
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        var plan = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
        var scan = plan switch
        {
            CteScanPlan c => c,
            ProjectPlan { Input: CteScanPlan c } => c,
            _ => throw new InvalidOperationException("expected SELECT … FROM the recursive CTE"),
        };
        var old = (RecursivePlan)scan.Cte.Plan;
        scan.Cte.Plan = new RecursivePlan(new RecursiveLoop(old.Loop.Relations, rounds, errorLimit), old.Index, old.Schema);
        return plan;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rounds_GiveTheBoundedIteration_IncrementallyAndInTheOracle(bool structural)
    {
        var plan = WithLoop(["CREATE TABLE t (x INT NOT NULL)"], Counter, rounds: 5, errorLimit: null);
        var q = PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = structural });
        var accumulated = ZSet<StructuralRow, Z64>.Empty;

        q.Table("t").Insert(0);
        q.Step();
        accumulated += q.Current;
        Assert.Equal(5, q.Current.Count); // 0 … 4: five applications of the body to the empty set

        q.Table("t").Insert(10);
        q.Step();
        accumulated += q.Current;
        Assert.Equal(5, q.Current.Count); // 10 … 14
        Assert.Equal(1, WeightOf(q.Current, 14));

        var oracle = BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
            new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal)
            {
                ["t"] = ZSet.FromEntries([(new StructuralRow(0), Z64.One), (new StructuralRow(10), Z64.One)]),
            },
            []));
        Assert.Equal(oracle, accumulated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoopsOwnLimit_FailsTheStep_AndRoundsAboveTheGlobalLimitDoNot(bool structural)
    {
        var limited = PlanToCircuit.Compile(
            WithLoop(["CREATE TABLE t (x INT NOT NULL)"], Counter, rounds: null, errorLimit: 7),
            options: new CompileOptions { ShareArrangements = structural });
        limited.Table("t").Insert(0);
        var e = Assert.Throws<InvalidOperationException>(() => limited.Step());
        Assert.Contains("did not converge after 7 iterations", e.Message, StringComparison.Ordinal);

        // Rounds are a meaning, not a divergence: 60 of them under a global limit of 50 run.
        var bounded = PlanToCircuit.Compile(
            WithLoop(["CREATE TABLE t (x INT NOT NULL)"], Counter, rounds: 60, errorLimit: null),
            options: new CompileOptions { RecursionLimit = 50, ShareArrangements = structural });
        bounded.Table("t").Insert(0);
        bounded.Step();
        Assert.Equal(60, bounded.Current.Count);
    }

    // ---- WITH RECURSIVE: ordinary CTEs beside, UNION, self-references in subqueries, hoisting ----

    [Fact]
    public void OrdinaryCtesBesideARecursiveOne_AndUnion_Work()
    {
        // An ordinary CTE in the same WITH RECURSIVE clause, read by the recursive one; the
        // recursive CTE joined by UNION rather than UNION ALL (a set either way).
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE e AS (SELECT src, dst FROM edges WHERE src <> dst), " +
            "reach AS (SELECT src, dst FROM e UNION SELECT r.src, x.dst FROM reach r JOIN e x ON r.dst = x.src) " +
            "SELECT src, dst FROM reach");
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(3, 3);
        q.Step();
        Assert.Equal(3, q.Current.Count);
        Assert.Equal(1, WeightOf(q.Current, 1, 3));
        Assert.Equal(0, WeightOf(q.Current, 3, 3));
    }

    [Fact]
    public void ASelfReferenceInADerivedTable_IsRecursive()
    {
        // Before, only FROM's table references and expression subqueries counted: this branch was
        // taken for a base case and failed to resolve.
        var q = Compile(
            ["CREATE TABLE t (x INT NOT NULL)"],
            "WITH RECURSIVE r AS (SELECT x FROM t UNION ALL " +
            "SELECT x FROM (SELECT x + 1 AS x FROM r WHERE x < 5) AS d) SELECT x FROM r");
        q.Table("t").Insert(0);
        q.Step();
        Assert.Equal(6, q.Current.Count);
        Assert.Equal(1, WeightOf(q.Current, 5));
    }

    [Fact]
    public void ASelfReferenceInAnInSubquery_IsRecursive()
    {
        // Recognised as a recursive branch; IN on the recursion does not compile yet, and says so.
        var e = Assert.Throws<InvalidOperationException>(() => Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE r AS (SELECT src AS n FROM edges UNION ALL " +
            "SELECT dst AS n FROM edges WHERE src IN (SELECT n FROM r)) SELECT n FROM r"));
        Assert.Contains("IN / EXISTS is not supported where it reads the recursion", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatTheBodyReadsBesideTheRecursion_IsFullSql()
    {
        // The aggregate reads no recursion: it compiles in front of the loop, which imports it.
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE far AS (SELECT src, dst FROM edges UNION " +
            "SELECT f.src, m.dst FROM far f JOIN (SELECT src, MAX(dst) AS dst FROM edges GROUP BY src) m " +
            "ON f.dst = m.src) SELECT src, dst FROM far");
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(2, 4);
        q.Step();

        // Edges, then each farthest next hop: (1,4) through MAX(2 -> 3, 2 -> 4).
        Assert.Equal(4, q.Current.Count);
        Assert.Equal(1, WeightOf(q.Current, 1, 4));
        Assert.Equal(0, WeightOf(q.Current, 1, 3));

        q.Table("edges").Insert(2, 1);
        q.Step();

        // The edge, and through 1's farthest hop 1 -> 2 the pair (2, 2).
        Assert.Equal(1, WeightOf(q.Current, 2, 1));
        Assert.Equal(1, WeightOf(q.Current, 2, 2));
        Assert.Equal(2, q.Current.Count);
    }

    // ---- Semi-naïve incremental path ----

    [Fact]
    public void TransitiveClosure_ManySequentialInsertTicks_MatchesBatch()
    {
        // Stress the semi-naïve incremental extension path: build a
        // 10-node path graph one edge at a time across 9 separate ticks,
        // and confirm the final accumulated output matches what a single
        // batch tick would produce.
        var incremental = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, dst FROM reach");

        var accumulated = ZSet<StructuralRow, Z64>.Empty;
        for (var i = 1; i < 10; i++)
        {
            incremental.Table("edges").Insert(i, i + 1);
            incremental.Step();
            accumulated = accumulated + incremental.Current;
        }

        // Oracle: same graph, single tick.
        var batch = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, dst FROM reach");
        for (var i = 1; i < 10; i++)
        {
            batch.Table("edges").Insert(i, i + 1);
        }

        batch.Step();

        Assert.Equal(batch.Current, accumulated);
    }

    [Fact]
    public void TransitiveClosure_InsertThenRetractThenInsert_StaysCorrect()
    {
        // Exercise the retraction path: after semi-naïve extension, retract an
        // edge (incremental delete-and-re-derive), then extend again.
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, dst FROM reach");

        // Tick 1: build 1→2→3 incrementally (second edge via semi-naïve).
        q.Table("edges").Insert(1, 2);
        q.Step();
        q.Table("edges").Insert(2, 3);
        q.Step();

        // Tick 3: retract the bridge → R drops to {(1,2)} via DRED.
        q.Table("edges").Delete(2, 3);
        q.Step();
        Assert.Equal(-1, q.Current.WeightOf(new StructuralRow(2, 3)).Value);
        Assert.Equal(-1, q.Current.WeightOf(new StructuralRow(1, 3)).Value);

        // Tick 4: add 2→3 back, plus 3→4. Semi-naïve from R={(1,2)}:
        // should re-derive (2,3),(1,3) and also derive the new rows through 3→4.
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(3, 4);
        q.Step();
        Assert.Equal(1, q.Current.WeightOf(new StructuralRow(2, 3)).Value);
        Assert.Equal(1, q.Current.WeightOf(new StructuralRow(1, 3)).Value);
        Assert.Equal(1, q.Current.WeightOf(new StructuralRow(3, 4)).Value);
        Assert.Equal(1, q.Current.WeightOf(new StructuralRow(2, 4)).Value);
        Assert.Equal(1, q.Current.WeightOf(new StructuralRow(1, 4)).Value);
    }

    // ---- Non-recursive CTE still works ----

    [Fact]
    public void NonRecursiveCte_StillWorksWithoutRecursiveKeyword()
    {
        var q = Compile(
            ["CREATE TABLE t (x INT NOT NULL)"],
            "WITH c AS (SELECT x FROM t WHERE x > 0) SELECT x FROM c");

        q.Table("t").Insert(-1);
        q.Table("t").Insert(5);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 5));
        Assert.Equal(1, q.Current.Count);
    }
}
