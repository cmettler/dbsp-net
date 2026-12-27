// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Nested;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Sql;

public class RecursiveCteTests
{
    private static CompiledQuery Compile(string[] ddl, string query, CompileOptions? options = null) =>
        PlanToCircuit.Compile(Plan(ddl, query), options: options);

    private static LogicalPlan Plan(string[] ddl, string query)
    {
        var catalog = new Catalog();
        var resolver = new Resolver(catalog);
        foreach (var s in ddl)
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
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

    /// <summary>
    /// A step with more columns than the base case was accepted and its extra columns dropped; one
    /// with fewer failed with an <see cref="ArgumentOutOfRangeException"/>. Both are refused as base
    /// cases of different widths are (#128).
    /// </summary>
    [Theory]
    [InlineData("SELECT n + 1, NULL, NULL FROM r WHERE n < 3", 3)]
    [InlineData("SELECT n + 1 FROM r WHERE n < 3", 1)]
    [InlineData("SELECT n + 1, d FROM r WHERE n < 3 UNION ALL SELECT n + 2 FROM r WHERE n < 3", 1)]
    public void Resolver_RecursiveStepOfAnotherWidth_Throws(string step, int width)
    {
        var cat = new Catalog();
        var r = new Resolver(cat);
        r.Resolve(Parser.ParseStatement("CREATE TABLE t (x INT NOT NULL)"));

        var e = Assert.Throws<ResolveException>(() => r.Resolve(Parser.ParseStatement(
            $"WITH RECURSIVE r AS (SELECT x AS n, x AS d FROM t UNION ALL {step}) SELECT n, d FROM r")));
        Assert.Contains("recursive CTE 'r' recursive step", e.Message, StringComparison.Ordinal);
        Assert.Contains($"(got {width} vs 2)", e.Message, StringComparison.Ordinal);
    }

    // ---- Why a program does not compile in parallel ----

    // The blockers walk went from the step's read of the CTE back into the recursive CTE, round and
    // round, until the stack overflowed and took the process with it (the server asks for the
    // blockers when a program with more than one worker falls back to serial). The recursion is
    // named once, also when it is read twice.
    [Theory]
    [InlineData("WITH RECURSIVE n AS (SELECT x FROM t UNION ALL SELECT x + 1 FROM n WHERE x < 3) SELECT x FROM n")]
    [InlineData("WITH RECURSIVE n AS (SELECT x FROM t UNION ALL SELECT x + 1 FROM n WHERE x < 3) " +
                "SELECT a.x FROM n AS a JOIN n AS b ON a.x = b.x")]
    [InlineData("WITH RECURSIVE r AS (SELECT s, d FROM e UNION ALL SELECT r.s, e.d FROM r JOIN e ON r.d = e.s) " +
                "SELECT s, d FROM r")]
    public void ParallelBlockers_NameTheRecursionOnce(string query)
    {
        string[] sql =
        [
            "CREATE TABLE t (x INT NOT NULL)",
            "CREATE TABLE e (s INT NOT NULL, d INT NOT NULL)",
            "CREATE VIEW v AS " + query,
        ];
        var outputs = new HashSet<string>(StringComparer.Ordinal) { "v" };
        var view = Assert.Single(SqlProgram.ParallelBlockers(sql, outputs));
        Assert.Equal("v", view.View);
        Assert.Equal(1, view.Blockers.Count(b => b == "recursive CTE"));
        Assert.False(SqlProgram.TryCompileParallel(sql, outputs, 2, out _));
    }

    // A CTE read twice is one construct: its blockers are named once.
    [Fact]
    public void ParallelBlockers_WalkACteReadTwiceOnce()
    {
        string[] sql =
        [
            "CREATE TABLE t (x INT NOT NULL)",
            "CREATE VIEW v AS WITH RECURSIVE c AS (SELECT x FROM t UNION ALL SELECT x + 1 FROM c WHERE x < 5) " +
                "SELECT a.x FROM c AS a JOIN c AS b ON a.x = b.x",
        ];
        var view = Assert.Single(SqlProgram.ParallelBlockers(sql, new HashSet<string>(StringComparer.Ordinal) { "v" }));
        Assert.Equal(["recursive CTE"], view.Blockers);
    }

    // ...also one that is no loop (which is walked once by itself).
    [Fact]
    public void ParallelBlockers_WalkAnOrdinaryCteReadTwiceOnce()
    {
        var schema = new Schema([new SchemaColumn("x", new TypeWithoutAHash())]);
        var c = new CteScanPlan(new CteRef("c", new DistinctPlan(new ScanPlan("t", schema))), schema);
        var blocker = Assert.Single(PlanToCircuit.ParallelBlockers(new UnionAllPlan([c, c with { }], schema)));
        Assert.StartsWith("DISTINCT over a non-hashable column type", blocker, StringComparison.Ordinal);
    }

    // No type of the engine is one: a new one is, until it has a hash.
    private sealed record TypeWithoutAHash() : SqlType(true)
    {
        public override Type ClrType => typeof(object);

        public override string Name => "NEW";

        public override SqlType WithNullable(bool nullable) => this;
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
    public void InOnTheRecursion()
    {
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE r AS (SELECT src AS n FROM edges UNION ALL " +
            "SELECT dst AS n FROM edges WHERE src IN (SELECT n FROM r)) SELECT n FROM r");
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(5, 6);
        q.Step();
        Assert.Equal(5, q.Current.Count); // 1, 2, 5 and 2, 3, 6

        q.Table("edges").Delete(5, 6);
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 5));
        Assert.Equal(-1, WeightOf(q.Current, 6));
        Assert.Equal(2, q.Current.Count);
    }

    // ---- What a body may do where it reads the recursion ----

    private static readonly string[] Graph =
    [
        "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
        "CREATE TABLE starts (n INT NOT NULL)",
        "CREATE TABLE blocked (n INT NOT NULL)",
        "CREATE TABLE links (src INT NOT NULL, dst INT NOT NULL)",
    ];

    [Fact]
    public void NotExistsOnAnInput_InTheStep()
    {
        var q = Compile(
            Graph,
            "WITH RECURSIVE r AS (SELECT n FROM starts UNION " +
            "SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src " +
            "WHERE NOT EXISTS (SELECT 1 FROM blocked b WHERE b.n = e.dst)) SELECT n FROM r");
        q.Table("starts").Insert(1);
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(1, 4);
        q.Table("edges").Insert(4, 5);
        q.Table("blocked").Insert(4);
        q.Step();
        Assert.Equal(3, q.Current.Count); // 1, 2, 3: 4 is blocked, so 5 is out of reach

        q.Table("blocked").Delete(4);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 4));
        Assert.Equal(1, WeightOf(q.Current, 5));
        Assert.Equal(2, q.Current.Count);
    }

    [Fact]
    public void ExceptInTheStep()
    {
        var q = Compile(
            Graph,
            "WITH RECURSIVE r AS (SELECT n FROM starts UNION " +
            "SELECT n FROM (SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src EXCEPT SELECT n FROM blocked) AS x) " +
            "SELECT n FROM r");
        q.Table("starts").Insert(1);
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(1, 4);
        q.Table("edges").Insert(4, 5);
        q.Table("blocked").Insert(4);
        q.Step();
        Assert.Equal(2, q.Current.Count); // 1, 2

        q.Table("blocked").Delete(4);
        q.Step();
        Assert.Equal(2, q.Current.Count); // 4, 5
    }

    [Fact]
    public void LeftJoinOnTheRecursion()
    {
        // Follow links from 0; a row with no further link is padded, and -1 marks the end.
        var q = Compile(
            Graph,
            "WITH RECURSIVE r AS (SELECT n, 0 AS d FROM starts UNION " +
            "SELECT r.n, COALESCE(l.dst, -1) AS d FROM r LEFT JOIN links l ON r.d = l.src WHERE r.d >= 0) " +
            "SELECT n, d FROM r");
        q.Table("starts").Insert(1);
        q.Table("links").Insert(0, 1);
        q.Table("links").Insert(1, 2);
        q.Step();
        Assert.Equal(4, q.Current.Count); // (1,0) (1,1) (1,2) (1,-1)
        Assert.Equal(1, WeightOf(q.Current, 1, -1));

        // 2 now links on: (1,3) is new, and the end (1,-1) is derived from it instead.
        q.Table("links").Insert(2, 3);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 3));
        Assert.Equal(1, q.Current.Count);
    }

    /// <summary>
    /// The base case gives <c>d</c> and <c>e</c> NOT NULL; the step's <c>LEFT JOIN</c> gives NULL in
    /// <c>d</c> where the links end, and <c>e</c> takes the previous <c>d</c>, so it can be NULL once
    /// <c>d</c> can. Both columns are nullable: a column of the recursion is nullable when a branch
    /// can give it NULL, found by resolving the step again until no column changes (the typed path
    /// lifted the loop's rows into a NOT NULL field and failed on the first NULL).
    /// </summary>
    private const string FollowLinks =
        "WITH RECURSIVE r AS (SELECT src AS n, dst AS d, dst AS e FROM edges UNION " +
        "SELECT r.n, l.dst, r.d FROM r LEFT JOIN links l ON r.d = l.src) SELECT n, d, e FROM r";

    [Fact]
    public void AStepThatPads_MakesTheColumnNullable_AndWhatItFeeds()
    {
        var resolver = new Resolver(new Catalog());
        foreach (var ddl in Graph)
        {
            resolver.Resolve(Parser.ParseStatement(ddl));
        }

        var columns = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(FollowLinks))).Query.Schema.Columns;
        Assert.False(columns[0].Type.Nullable);
        Assert.True(columns[1].Type.Nullable);
        Assert.True(columns[2].Type.Nullable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStepThatPads_RunsOnBothPaths(bool structural)
    {
        var q = Compile(Graph, FollowLinks, new CompileOptions { ShareArrangements = structural });
        q.Table("edges").Insert(1, 2);
        q.Table("links").Insert(2, 3);
        q.Step();

        // (1,2,2), then (1,3,2) through the link, (1,NULL,3) where it ends, (1,NULL,NULL) after.
        Assert.Equal(1, WeightOf(q.Current, 1, 2, 2));
        Assert.Equal(1, WeightOf(q.Current, 1, 3, 2));
        Assert.Equal(1, WeightOf(q.Current, 1, null, 3));
        Assert.Equal(1, WeightOf(q.Current, 1, null, null));
        Assert.Equal(4, q.Current.Count);

        // 3 links on to 4: the end moves from 3 to 4.
        q.Table("links").Insert(3, 4);
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 1, null, 3));
        Assert.Equal(1, WeightOf(q.Current, 1, 4, 3));
        Assert.Equal(1, WeightOf(q.Current, 1, null, 4));
        Assert.Equal(3, q.Current.Count);

        q.Table("links").Delete(2, 3);
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 1, 3, 2));
        Assert.Equal(-1, WeightOf(q.Current, 1, 4, 3));
        Assert.Equal(-1, WeightOf(q.Current, 1, null, 4));
        Assert.Equal(1, WeightOf(q.Current, 1, null, 2));
        Assert.Equal(4, q.Current.Count);
    }

    /// <summary>
    /// The typed path compiles the loop, then cannot type the <c>ROW_NUMBER</c> beside it and falls
    /// back to the structural path, which reuses that loop instead of compiling a second one (an
    /// orphaned copy that ran every step, held the same state and went into every snapshot).
    /// </summary>
    private const string ReachBesideARanking =
        "WITH RECURSIVE reach AS (SELECT src, dst FROM edges UNION SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
        "SELECT a.src, b.rn FROM reach a JOIN (SELECT src, ROW_NUMBER() OVER (PARTITION BY src ORDER BY dst) AS rn FROM edges) b " +
        "ON a.dst = b.src";

    [Fact]
    public void ATypedCompileThatFallsBack_KeepsOneLoop()
    {
        var q = Compile(Graph, ReachBesideARanking);
        Assert.Single(q.Circuit.Operators.OfType<NestedCircuitOperator>());

        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(2, 4);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 1L)); // (1,2) meets 2's first edge (ROW_NUMBER is a BIGINT)
        Assert.Equal(1, WeightOf(q.Current, 1, 2L)); // and its second
        Assert.Equal(2, q.Current.Count);
    }

    [Fact]
    public void ATypedViewThatFallsBack_KeepsOneLoop()
    {
        var program = SqlProgram.Compile(
            [.. Graph, "CREATE VIEW v AS " + ReachBesideARanking],
            new HashSet<string>(["v"], StringComparer.Ordinal),
            options: new CompileOptions { TypeEligibleProgramViews = true });
        Assert.Single(program.Circuit.Operators.OfType<NestedCircuitOperator>());
    }

    /// <summary>
    /// A subplan the resolver shares compiles once in the loop: <c>EXCEPT</c> reads its left side
    /// twice (the distinct rows and the intersection taken from them), so a chain of them doubled
    /// the loop's operators, and their state, with each <c>EXCEPT</c> (18 for one, 2304 for eight).
    /// </summary>
    [Fact]
    public void ASharedSubplan_CompilesOnceInTheLoop()
    {
        int OperatorsInTheLoop(int excepts)
        {
            var chain = string.Join(" ", Enumerable.Range(0, excepts).Select(i => $"EXCEPT SELECT n + {i} FROM blocked"));
            var q = Compile(
                Graph,
                "WITH RECURSIVE r AS (SELECT n FROM starts UNION " +
                $"SELECT x.n FROM (SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src {chain}) AS x) SELECT n FROM r");
            return q.Circuit.Operators.OfType<NestedCircuitOperator>().Single().OperatorCount;
        }

        var one = OperatorsInTheLoop(1);
        var each = OperatorsInTheLoop(2) - one;
        Assert.Equal(one + (7 * each), OperatorsInTheLoop(8));
    }

    /// <summary>
    /// The filters and projections behind a join of the loop are evaluated in it: an operator fewer for each, with one row for each
    /// row that they make. A join that two places read stays one, with its rows once.
    /// </summary>
    [Theory]
    [InlineData("SELECT r.n FROM r JOIN edges e ON r.n = e.src", 3)]
    [InlineData("SELECT e.dst + 1 AS n FROM r JOIN edges e ON r.n = e.src AND r.n < e.dst WHERE e.dst < 9", 3)]
    [InlineData("SELECT k.n + 1 AS n FROM (WITH k AS (SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src) SELECT n FROM k WHERE n < 9) AS k", 3)]
    [InlineData("SELECT x.n FROM (WITH k AS (SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src) SELECT p.n FROM k p JOIN k q ON p.n = q.n + 1) AS x", 5)]
    [InlineData("SELECT x.n FROM (WITH k AS (SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src) SELECT p.n FROM (SELECT n FROM k WHERE n > 0) p JOIN (SELECT n + 1 AS n FROM k) q ON p.n = q.n) AS x", 6)]
    [InlineData("SELECT 9 / e.dst AS n FROM r JOIN edges e ON r.n = e.src WHERE e.dst < 9", 3)]
    [InlineData("SELECT r.n + 1 AS n FROM r WHERE r.n < 9", 3)]
    public void WhatStandsBehindAJoin_IsPartOfIt(string step, int operators)
    {
        var q = Compile(Graph, $"WITH RECURSIVE r AS (SELECT n FROM starts UNION {step}) SELECT n FROM r");
        Assert.Equal(operators, q.Circuit.Operators.OfType<NestedCircuitOperator>().Single().OperatorCount);
    }

    /// <summary>Two projections behind a join, which the optimizer leaves apart as the inner one's column is a large expression
    /// that is read again and again: the row is the last one's.</summary>
    [Fact]
    public void ProjectionsBehindAJoin_GiveTheLastOnesRow()
    {
        var doubled = Enumerable.Range(0, 11).Aggregate(
            "SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src", (inner, i) => $"SELECT n + n AS n FROM ({inner}) AS x{i}");
        var q = Compile(
            Graph, $"WITH RECURSIVE r AS (SELECT n FROM starts UNION SELECT n / 2048 AS n FROM ({doubled}) AS x WHERE n > 0) SELECT n FROM r");
        q.Table("starts").Insert(1);
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 5);
        q.Step();
        Assert.Equal([1, 2, 5], q.Current.Select(r => (int)r.Key[0]!).Order());
    }

    /// <summary>A NULL in the key of a loop's join matches nothing, not a NULL either.</summary>
    [Fact]
    public void ANullInAKey_OfALoopsJoin_MatchesNothing()
    {
        var q = Compile(
            ["CREATE TABLE e (a INT, b INT)"],
            "WITH RECURSIVE r(a, b) AS (SELECT a, b FROM e UNION SELECT r.a, e.b FROM r JOIN e ON r.b = e.a) SELECT a, b FROM r");
        q.Table("e").Insert(1, null);
        q.Table("e").Insert(null, 2);
        q.Table("e").Insert(2, 3);
        q.Step();
        Assert.Equal(["(1, )", "(2, 3)", "(, 2)", "(, 3)"], q.Current.Select(r => $"({r.Key[0]}, {r.Key[1]})").Order(StringComparer.Ordinal).OrderBy(s => s[1] == ','));
    }

    /// <summary>
    /// A step deletes a row and inserts one that it would have joined: the two never stood side by side, so an expression that
    /// cannot be evaluated for the pair does not fail the step, wherever it stands.
    /// </summary>
    [Theory]
    [InlineData("SELECT r.a, 12 / w.v FROM r JOIN w ON r.b = w.k")]
    [InlineData("SELECT r.a, w.v FROM r JOIN w ON r.b = w.k WHERE (11 + r.a) / w.v > 1")]
    [InlineData("SELECT r.a, w.v FROM r JOIN w ON r.b = w.k AND 12 / w.v > 1")]
    [InlineData("SELECT x.a, 12 / x.v FROM (SELECT r.a, w.v + 0 AS v FROM r JOIN w ON r.b = w.k) AS x")]
    [InlineData("SELECT r.a, COALESCE(w.v, 100) FROM r LEFT JOIN w ON r.b = w.k AND 12 / w.v > 1")]
    public void AnExpressionThatMayRaise_IsNotEvaluatedForAPairThatNeverStood(string step)
    {
        var q = Compile(
            ["CREATE TABLE e (a INT NOT NULL, b INT NOT NULL)", "CREATE TABLE w (k INT NOT NULL, v INT NOT NULL)"],
            $"WITH RECURSIVE r(a, b) AS (SELECT a, b FROM e UNION {step}) SELECT a, b FROM r");
        q.Table("e").Insert(1, 5);
        q.Table("e").Insert(2, 6);
        q.Table("w").Insert(6, 4);
        q.Step();
        Assert.True(q.Current.Count >= 3);

        q.Table("e").Delete(1, 5);
        q.Table("w").Insert(5, 0);
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 1, 5));

        // Side by side, they fail it.
        q.Table("e").Insert(1, 5);
        Assert.ThrowsAny<Exception>(q.Step);
    }

    [Fact]
    public void MinOnTheRecursion_ShortestDistances()
    {
        var q = Compile(
            Graph,
            "WITH RECURSIVE d AS (SELECT n, 0 AS dist FROM starts UNION " +
            "SELECT e.dst AS n, MIN(d.dist + 1) AS dist FROM d JOIN edges e ON d.n = e.src GROUP BY e.dst) " +
            "SELECT n, MIN(dist) AS dist FROM d GROUP BY n");
        q.Table("starts").Insert(1);
        q.Table("edges").Insert(1, 2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(1, 3);
        q.Table("edges").Insert(3, 1);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 0));
        Assert.Equal(1, WeightOf(q.Current, 2, 1));
        Assert.Equal(1, WeightOf(q.Current, 3, 1));
        Assert.Equal(3, q.Current.Count);

        q.Table("edges").Delete(1, 3);
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 3, 1));
        Assert.Equal(1, WeightOf(q.Current, 3, 2));
        Assert.Equal(2, q.Current.Count);
    }

    [Fact]
    public void AGlobalAggregateOfTheRecursion_InAScalarSubquery()
    {
        // The step keeps the successors above the smallest node reached; MIN over the empty
        // relation is NULL, which keeps nothing.
        var q = Compile(
            Graph,
            "WITH RECURSIVE r AS (SELECT n FROM starts UNION " +
            "SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src WHERE e.dst > (SELECT MIN(n) FROM r)) " +
            "SELECT n FROM r");
        q.Table("starts").Insert(2);
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(3, 1);
        q.Table("edges").Insert(1, 4);
        q.Step();
        Assert.Equal(2, q.Current.Count); // 2, 3; 1 is not above 2

        q.Table("starts").Insert(0);
        q.Step();
        Assert.Equal(3, q.Current.Count); // 0, then 1 (above 0) and 4
        Assert.Equal(1, WeightOf(q.Current, 4));
    }

    [Fact]
    public void AGlobalCountOfTheEmptyRecursion_IsZero()
    {
        // COUNT(*) over no rows is one row, 0: at iteration 0 the step follows the edge from 0, and
        // r settles on {8} (the edge from |r| = 1). Without the empty-set row it would stay empty.
        var q = Compile(
            Graph,
            "WITH RECURSIVE r AS (SELECT n FROM starts UNION " +
            "SELECT e.dst AS n FROM edges e WHERE e.src = (SELECT COUNT(*) FROM r)) SELECT n FROM r");
        q.Table("edges").Insert(0, 7);
        q.Table("edges").Insert(1, 8);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 8));
        Assert.Equal(1, q.Current.Count);
    }

    [Theory]
    [InlineData("SELECT SUM(n) OVER (PARTITION BY n ORDER BY n) AS n FROM r WHERE n < 3", "a window function")]
    [InlineData(
        "SELECT n FROM (SELECT n + 1 AS n FROM r WHERE n < 3 ORDER BY n LIMIT 1) AS x",
        "ORDER BY … LIMIT or a ranking (ROW_NUMBER, RANK, DENSE_RANK)")]
    [InlineData(
        "SELECT n + 1 AS n FROM (SELECT n, ROW_NUMBER() OVER (PARTITION BY n ORDER BY n) AS k FROM r) AS w " +
        "WHERE k <= 1 AND n < 3",
        "ORDER BY … LIMIT or a ranking (ROW_NUMBER, RANK, DENSE_RANK)")]
    public void WhatTheRecursivePathCannotHold_IsNamed(string step, string what)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Compile(
            Graph, "WITH RECURSIVE r AS (SELECT n FROM starts UNION " + step + ") SELECT n FROM r"));
        Assert.Contains(what + " is not supported where it reads the recursion", e.Message, StringComparison.Ordinal);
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

    // ---- Incremental steps ----

    [Fact]
    public void TransitiveClosure_ManySequentialInsertTicks_MatchesBatch()
    {
        // Stress the incremental extension across steps: build a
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
        // Exercise the retraction path: after an incremental extension,
        // retract an edge, then extend again.
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            "WITH RECURSIVE reach AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
            "SELECT src, dst FROM reach");

        // Ticks 1 and 2: build 1→2→3 incrementally (the second edge in a step of its own).
        q.Table("edges").Insert(1, 2);
        q.Step();
        q.Table("edges").Insert(2, 3);
        q.Step();

        // Tick 3: retract the bridge → R drops to {(1,2)}.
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

    // ---- What other engines got wrong (docs/design-nested-circuit-optimizations.md, N2 and N3) ----

    private const string LinearClosure =
        "WITH RECURSIVE reach AS (SELECT src, dst FROM edges {0} SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
        "SELECT src, dst FROM reach";

    private const string NonLinearClosure =
        "WITH RECURSIVE reach AS (SELECT src, dst FROM edges {0} SELECT a.src, b.dst FROM reach a JOIN reach b ON a.dst = b.src) " +
        "SELECT src, dst FROM reach";

    [Theory]
    [InlineData(LinearClosure, "UNION")]
    [InlineData(LinearClosure, "UNION ALL")]
    [InlineData(NonLinearClosure, "UNION")]
    [InlineData(NonLinearClosure, "UNION ALL")]
    public void AStepWhoseFirstIterationChangesNothingDerived_GoesOn(string closure, string union)
    {
        // Yang, Chajed, Reps, "Fixing the Fixpoint": 1 -> 2 -> 3 -> 4 replaced by the edges below. Both graphs derive
        // (1, 3) and (2, 4) first; that (1, 4) is gone shows an iteration after one that changed nothing.
        var q = Compile(
            ["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"],
            string.Format(System.Globalization.CultureInfo.InvariantCulture, closure, union));
        (int, int)[] path = [(1, 2), (2, 3), (3, 4)];
        (int, int)[] detour = [(1, 5), (2, 6), (5, 3), (6, 4)];
        foreach (var (src, dst) in path)
        {
            q.Table("edges").Insert(src, dst);
        }

        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 4));

        foreach (var (src, dst) in path)
        {
            q.Table("edges").Delete(src, dst);
        }

        foreach (var (src, dst) in detour)
        {
            q.Table("edges").Insert(src, dst);
        }

        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 1, 4));
        Assert.Equal(0, WeightOf(q.Current, 1, 3));
        Assert.Equal(0, WeightOf(q.Current, 2, 4));
        Assert.Equal(3 + 1 + 4, q.Current.Count); // the edges and (1, 4)
    }

    [Theory]
    [InlineData(LinearClosure)]
    [InlineData(NonLinearClosure)]
    public void WhatALoopHolds_DependsOnTheData_NotOnWhatHappenedToIt(string closure)
    {
        // Updates of one row at different iterations and steps have to meet, or the loop's traces grow with every
        // change (feldera#7996). Folded, they are the changes over the iterations of the present data: what a loop
        // that has seen nothing else holds.
        var query = string.Format(System.Globalization.CultureInfo.InvariantCulture, closure, "UNION");
        CompiledQuery New() => Compile(["CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"], query);
        static long Held(CompiledQuery q) =>
            q.Circuit.Operators.OfType<NestedCircuitOperator>().Sum(o => o.RetainedRows);

        var random = new Random(7996);
        var churned = New();
        var edges = new HashSet<(int, int)>();
        for (var step = 0; step < 60; step++)
        {
            for (var i = 0; i < 4; i++)
            {
                var edge = (random.Next(12), random.Next(12));
                if (edges.Remove(edge))
                {
                    churned.Table("edges").Delete(edge.Item1, edge.Item2);
                }
                else if (edges.Count < 16)
                {
                    edges.Add(edge);
                    churned.Table("edges").Insert(edge.Item1, edge.Item2);
                }
            }

            churned.Step();
            if (step % 10 == 9)
            {
                var fresh = New();
                foreach (var (src, dst) in edges)
                {
                    fresh.Table("edges").Insert(src, dst);
                }

                fresh.Step();
                Assert.Equal(Held(fresh), Held(churned));
            }
        }

        foreach (var (src, dst) in edges)
        {
            churned.Table("edges").Delete(src, dst);
        }

        churned.Step();
        Assert.Equal(0, Held(churned));
    }

    // ---- Nullability of the recursion's columns ----

    /// <summary>
    /// The base case gives <c>d</c> and <c>e</c> NOT NULL; the step gives NULL in <c>d</c>, and
    /// <c>e</c> takes the previous <c>d</c>, so it can be NULL once <c>d</c> can. Both columns are
    /// nullable: a column of the recursion is nullable when a branch can give it NULL, found by
    /// resolving the step again until no column changes. The typed path lifted the loop's rows into a
    /// NOT NULL field and failed with a NullReferenceException on the first NULL.
    /// </summary>
    private const string NullStep =
        "WITH RECURSIVE r AS (SELECT x AS n, x AS d, x AS e FROM t UNION ALL " +
        "SELECT n + 1, NULL, d FROM r WHERE n < 3) SELECT n, d, e FROM r";

    [Fact]
    public void AStepThatGivesNull_MakesTheColumnNullable_AndWhatItFeeds()
    {
        var columns = Plan(["CREATE TABLE t (x INT NOT NULL)"], NullStep).Schema.Columns;
        Assert.False(columns[0].Type.Nullable);
        Assert.True(columns[1].Type.Nullable);
        Assert.True(columns[2].Type.Nullable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStepThatGivesNull_RunsOnBothPaths(bool structural)
    {
        var q = Compile(["CREATE TABLE t (x INT NOT NULL)"], NullStep, new CompileOptions { ShareArrangements = structural });
        q.Table("t").Insert(1);
        q.Step();

        // (1,1,1), then (2,NULL,1), then (3,NULL,NULL).
        Assert.Equal(1, WeightOf(q.Current, 1, 1, 1));
        Assert.Equal(1, WeightOf(q.Current, 2, null, 1));
        Assert.Equal(1, WeightOf(q.Current, 3, null, null));
        Assert.Equal(3, q.Current.Count);

        q.Table("t").Insert(2);
        q.Table("t").Delete(1);
        q.Step();
        Assert.Equal(-1, WeightOf(q.Current, 1, 1, 1));
        Assert.Equal(-1, WeightOf(q.Current, 2, null, 1));
        Assert.Equal(-1, WeightOf(q.Current, 3, null, null));
        Assert.Equal(1, WeightOf(q.Current, 2, 2, 2));
        Assert.Equal(1, WeightOf(q.Current, 3, null, 2));
        Assert.Equal(5, q.Current.Count);
    }

    /// <summary>The step reads a nullable column of a table where the base reads a NOT NULL one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStepThatReadsANullableColumn_MakesTheColumnNullable(bool structural)
    {
        string[] ddl =
        [
            "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
            "CREATE TABLE links (src INT NOT NULL, dst INT)",
        ];
        const string Query =
            "WITH RECURSIVE r AS (SELECT src AS n, dst AS d FROM edges UNION ALL " +
            "SELECT r.n, l.dst FROM r JOIN links l ON r.d = l.src) SELECT n, d FROM r";
        Assert.True(Plan(ddl, Query).Schema[1].Type.Nullable);

        var q = Compile(ddl, Query, new CompileOptions { ShareArrangements = structural });
        q.Table("edges").Insert(1, 2);
        q.Table("links").Insert(2, 3);
        q.Table("links").Insert(3, null);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 2));
        Assert.Equal(1, WeightOf(q.Current, 1, 3));
        Assert.Equal(1, WeightOf(q.Current, 1, null));
        Assert.Equal(3, q.Current.Count);
    }

    private const string NullStepCte =
        "WITH RECURSIVE r AS (SELECT x AS n, x AS d FROM t UNION ALL " +
        "SELECT n + 1, NULL FROM r WHERE n < 3) ";

    /// <summary>
    /// <c>x + 5 NOT IN (SELECT d FROM r)</c> with t = {1}: <c>d</c> holds 1 and NULL, so the test is
    /// unknown and no row comes out. With <c>d</c> declared NOT NULL, the NULL was not looked for and the
    /// row came out on both paths. Over <c>n</c>, which holds no NULL, the row comes out.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NotIn_OverANullableColumnOfTheRecursion_SeesItsNull(bool structural)
    {
        string[] ddl = ["CREATE TABLE t (x INT NOT NULL)"];
        var options = new CompileOptions { ShareArrangements = structural };

        var overD = Compile(ddl, NullStepCte + "SELECT x FROM t WHERE x + 5 NOT IN (SELECT d FROM r)", options);
        overD.Table("t").Insert(1);
        overD.Step();
        Assert.Equal(0, overD.Current.Count);

        var overN = Compile(ddl, NullStepCte + "SELECT x FROM t WHERE x + 5 NOT IN (SELECT n FROM r)", options);
        overN.Table("t").Insert(1);
        overN.Step();
        Assert.Equal(1, WeightOf(overN.Current, 1));
        Assert.Equal(1, overN.Current.Count);
    }

    /// <summary>
    /// A self-join of the recursion on <c>d</c> with t = {1}: only the row whose <c>d</c> is 1 meets
    /// itself. With <c>d</c> declared NOT NULL, the structural path matched NULL with NULL and gave four
    /// more rows.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASelfJoinOnANullableColumnOfTheRecursion_MatchesNoNull(bool structural)
    {
        var q = Compile(
            ["CREATE TABLE t (x INT NOT NULL)"],
            NullStepCte + "SELECT a.n, b.n FROM r a JOIN r b ON a.d = b.d",
            new CompileOptions { ShareArrangements = structural });
        q.Table("t").Insert(1);
        q.Step();
        Assert.Equal(1, WeightOf(q.Current, 1, 1));
        Assert.Equal(1, q.Current.Count);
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
