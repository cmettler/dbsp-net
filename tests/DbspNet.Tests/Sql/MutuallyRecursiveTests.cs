// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Parser.Ast;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// <c>WITH MUTUALLY RECURSIVE</c>, Materialize's syntax and meaning: the bindings start empty and
/// each iteration updates them in order, a binding reading the new values of those before it and
/// the current values of itself and those after it; a binding is a multiset unless its body says
/// otherwise; <c>RETURN AT RECURSION LIMIT n</c> gives the values after n iterations, and
/// <c>ERROR AT RECURSION LIMIT n</c> fails the step when the n-th iteration still changes a binding.
/// Expectations are worked out by hand; the incremental circuit, on both compile paths, and the
/// oracle (<see cref="BatchPlanEvaluator"/>) must give them.
/// </summary>
public class MutuallyRecursiveTests
{
    private static readonly string[] Tables =
    [
        "CREATE TABLE t (x INT NOT NULL)",
        "CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)",
    ];

    private static LogicalPlan Resolve(string query, params string[] more)
    {
        var resolver = new Resolver(new Catalog());
        foreach (var s in Tables.Concat(more))
        {
            resolver.Resolve(Parser.ParseStatement(s));
        }

        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(query))).Query;
    }

    private static CompiledQuery Compile(LogicalPlan plan, bool structural, int? recursionLimit = null) =>
        PlanToCircuit.Compile(plan, options: new CompileOptions
        {
            ShareArrangements = structural,
            RecursionLimit = recursionLimit,
        });

    private static ZSet<StructuralRow, Z64> Oracle(LogicalPlan plan, int[] t, (int, int)[] edges) =>
        BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(
            new Dictionary<string, ZSet<StructuralRow, Z64>>(StringComparer.Ordinal)
            {
                ["t"] = ZSet.FromEntries(t.Select(x => (new StructuralRow(x), Z64.One))),
                ["edges"] = ZSet.FromEntries(edges.Select(e => (new StructuralRow(e.Item1, e.Item2), Z64.One))),
            },
            []));

    /// <summary>Loads the tables in one step; the step's output (from empty) and the oracle's.</summary>
    private static (ZSet<StructuralRow, Z64> Circuit, ZSet<StructuralRow, Z64> Oracle) Run(
        string query, bool structural, int[] t, (int, int)[] edges, int? recursionLimit = null)
    {
        var plan = Resolve(query);
        var q = Compile(plan, structural, recursionLimit);
        foreach (var x in t)
        {
            q.Table("t").Insert(x);
        }

        foreach (var (src, dst) in edges)
        {
            q.Table("edges").Insert(src, dst);
        }

        q.Step();
        return (q.Current, Oracle(plan, t, edges));
    }

    private static long WeightOf(ZSet<StructuralRow, Z64> z, params object?[] row) =>
        z.WeightOf(new StructuralRow(SqlTestHelpers.EncodeStrings(row))).Value;

    private static readonly (int, int)[] Path5 = [(1, 2), (2, 3), (3, 4), (4, 5)];

    private static readonly (int, int)[] Chain6 = [(1, 2), (2, 3), (3, 4), (4, 5), (5, 6)];

    // ---- Parser ----

    [Fact]
    public void Parser_TheBindings_TheirColumns_AndTheOption()
    {
        var stmt = (SelectStatement)Parser.ParseStatement(
            "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 3) " +
            "a (x INT, y TEXT) AS (SELECT x, 'a' FROM t), b (x BIGINT) AS (SELECT x FROM a) SELECT x FROM b");

        Assert.Equal(["a", "b"], stmt.Ctes.Select(c => c.Name));
        Assert.Equal(["x", "y"], stmt.Ctes[0].Columns!.Select(c => c.Name));
        Assert.Equal("BIGINT", stmt.Ctes[1].Columns![0].Type.Name, ignoreCase: true);
        Assert.Same(stmt.Ctes[0].Mutual, stmt.Ctes[1].Mutual);
        Assert.Equal(new RecursionLimitOption(RecursionLimitAction.Return, 3), stmt.Ctes[0].Mutual!.Limit);
        Assert.All(stmt.Ctes, c => Assert.False(c.IsRecursive));
    }

    [Theory]
    [InlineData("", null, 0)]
    [InlineData("(RETURN AT RECURSION LIMIT 5)", RecursionLimitAction.Return, 5)]
    [InlineData("(ERROR AT RECURSION LIMIT 5)", RecursionLimitAction.Error, 5)]
    [InlineData("(RECURSION LIMIT 5)", RecursionLimitAction.Error, 5)]
    public void Parser_TheOptions(string option, RecursionLimitAction? action, int limit)
    {
        var stmt = (SelectStatement)Parser.ParseStatement(
            $"WITH MUTUALLY RECURSIVE {option} a (x INT) AS (SELECT x FROM t) SELECT x FROM a");
        var expected = action is { } a ? new RecursionLimitOption(a, limit) : null;
        Assert.Equal(expected, stmt.Ctes[0].Mutual!.Limit);
    }

    [Theory]
    [InlineData("(RETURN AT RECURSION LIMIT 3, ERROR AT RECURSION LIMIT 4) a (x INT) AS (SELECT x FROM t)",
        "more than one recursion limit")]
    [InlineData("(RECURSION LIMIT 0) a (x INT) AS (SELECT x FROM t)", "between 1 and")]
    [InlineData("(RECURSION LIMIT 3000000000) a (x INT) AS (SELECT x FROM t)", "between 1 and")]
    [InlineData("(RETURN RECURSION LIMIT 3) a (x INT) AS (SELECT x FROM t)", "expected AT")]
    [InlineData("a AS (SELECT x FROM t)", "must declare its columns and their types")]
    [InlineData("a (x INT NOT NULL) AS (SELECT x FROM t)", "NOT NULL is not supported")]
    [InlineData("a (x INT PRIMARY KEY) AS (SELECT x FROM t)", "keys are not supported")]
    public void Parser_Rejects(string clause, string message)
    {
        var e = Assert.Throws<ParseException>(() =>
            Parser.ParseStatement($"WITH MUTUALLY RECURSIVE {clause} SELECT x FROM a"));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parser_ACteNamedMutually_IsAnOrdinaryCte()
    {
        var stmt = (SelectStatement)Parser.ParseStatement("WITH mutually AS (SELECT x FROM t) SELECT x FROM mutually");
        Assert.Equal("mutually", stmt.Ctes[0].Name);
        Assert.Null(stmt.Ctes[0].Mutual);
    }

    // ---- Resolver ----

    [Theory]
    [InlineData("WITH MUTUALLY RECURSIVE n (x INT) AS (SELECT CAST(x AS BIGINT) FROM t) SELECT x FROM n",
        "column 'x' is declared")]
    [InlineData("WITH MUTUALLY RECURSIVE n (x INT) AS (SELECT 'a' FROM t) SELECT x FROM n", "column 'x' is declared")]
    [InlineData("WITH MUTUALLY RECURSIVE n (x INT, y INT) AS (SELECT x FROM t) SELECT x FROM n",
        "declares 2 column(s), its body gives 1")]
    [InlineData("WITH MUTUALLY RECURSIVE n (x INT) AS (SELECT x FROM t), n (x INT) AS (SELECT x FROM t) SELECT x FROM n",
        "duplicate CTE name 'n'")]
    [InlineData("WITH MUTUALLY RECURSIVE n (x INT, x INT) AS (SELECT x, x FROM t) SELECT x FROM n",
        "declares column 'x' twice")]
    [InlineData("WITH n AS (SELECT x FROM t) SELECT s.x FROM " +
                "(WITH MUTUALLY RECURSIVE n (x INT) AS (SELECT x FROM t) SELECT x FROM n) s",
        "duplicate CTE name 'n'")]
    [InlineData("WITH MUTUALLY RECURSIVE n (x BIGINT) AS " +
                "(SELECT x FROM t UNION SELECT SUM(x) OVER (PARTITION BY x) FROM n) SELECT x FROM n",
        "is not supported where it reads the recursion")]
    [InlineData("WITH MUTUALLY RECURSIVE n (x INT) AS (SELECT x FROM t UNION SELECT s.y FROM " +
                "(WITH MUTUALLY RECURSIVE m (y INT) AS (SELECT x FROM n UNION SELECT y FROM m) SELECT y FROM m) s) " +
                "SELECT x FROM n",
        "a recursive query inside a recursive body that reads the outer recursion is not supported")]
    public void Resolver_Rejects(string query, string message)
    {
        var e = Assert.ThrowsAny<Exception>(() => Compile(Resolve(query), structural: true));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheBodyWidensToTheDeclaredTypes_AndTheColumnsAreNullable(bool structural)
    {
        // INT into BIGINT and into DOUBLE, an untyped NULL into TEXT.
        const string Query =
            "WITH MUTUALLY RECURSIVE n (x BIGINT, y DOUBLE, z TEXT) AS (SELECT x, x, NULL FROM t) SELECT x, y, z FROM n";
        var plan = Resolve(Query);
        Assert.All(plan.Schema.Columns, c => Assert.True(c.Type.Nullable));

        var (circuit, oracle) = Run(Query, structural, [4], []);
        Assert.Equal(oracle, circuit);
        Assert.Equal(1, WeightOf(circuit, 4L, 4.0, null));
    }

    [Theory]
    [InlineData("", null, null)]
    [InlineData("(RETURN AT RECURSION LIMIT 3)", 3, null)]
    [InlineData("(ERROR AT RECURSION LIMIT 4)", null, 4)]
    [InlineData("(RECURSION LIMIT 5)", null, 5)]
    public void TheOption_GivesTheLoopsRoundsOrLimit(string option, int? rounds, int? errorLimit)
    {
        var plan = Resolve(
            $"WITH MUTUALLY RECURSIVE {option} a (x INT) AS (SELECT x FROM t), b (x INT) AS (SELECT x FROM a) " +
            "SELECT x FROM b");
        var scan = Assert.IsType<CteScanPlan>(plan is ProjectPlan p ? p.Input : plan);
        var recursive = Assert.IsType<RecursivePlan>(scan.Cte.Plan);
        Assert.Equal(1, recursive.Index);
        Assert.Equal(["a", "b"], recursive.Loop.Relations.Select(r => r.Ref.Name));
        Assert.Equal(rounds, recursive.Loop.Rounds);
        Assert.Equal(errorLimit, recursive.Loop.ErrorLimit);
    }

    // ---- Meaning ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EvenAndOddPaths_ReadEachOther_IncrementallyAsTheOracle(bool structural)
    {
        // odd is a set; even, the edges joined with odd, the multiset of its derivations.
        var plan = Resolve(
            "WITH MUTUALLY RECURSIVE " +
            "odd (src INT, dst INT) AS (SELECT src, dst FROM edges UNION SELECT e.src, v.dst FROM edges e JOIN even v ON e.dst = v.src), " +
            "even (src INT, dst INT) AS (SELECT e.src, o.dst FROM edges e JOIN odd o ON e.dst = o.src) " +
            "SELECT src, dst, 1 AS parity FROM odd UNION ALL SELECT src, dst, 0 AS parity FROM even");
        var q = Compile(plan, structural);
        foreach (var (src, dst) in Path5)
        {
            q.Table("edges").Insert(src, dst);
        }

        q.Step();
        var accumulated = q.Current;

        // 1 → 2 → 3 → 4 → 5: the paths of length 1 and 3 are odd, those of length 2 and 4 even.
        Assert.Equal(10, accumulated.Count);
        foreach (var (src, dst) in new[] { (1, 2), (2, 3), (3, 4), (4, 5), (1, 4), (2, 5) })
        {
            Assert.Equal(1, WeightOf(accumulated, src, dst, 1));
        }

        foreach (var (src, dst) in new[] { (1, 3), (2, 4), (3, 5), (1, 5) })
        {
            Assert.Equal(1, WeightOf(accumulated, src, dst, 0));
        }

        Assert.Equal(Oracle(plan, [], Path5), accumulated);

        // Without 2 → 3: 1 → 2 and 3 → 4 → 5.
        q.Table("edges").Delete(2, 3);
        q.Step();
        accumulated += q.Current;
        Assert.Equal(4, accumulated.Count);
        Assert.Equal(1, WeightOf(accumulated, 3, 5, 0));
        Assert.Equal(Oracle(plan, [], [(1, 2), (3, 4), (4, 5)]), accumulated);

        // A second way from 1 to 3: even holds (1, 3) twice.
        q.Table("edges").Insert(2, 3);
        q.Table("edges").Insert(1, 6);
        q.Table("edges").Insert(6, 3);
        q.Step();
        accumulated += q.Current;
        Assert.Equal(2, WeightOf(accumulated, 1, 3, 0));
        Assert.Equal(Oracle(plan, [], [.. Path5, (1, 6), (6, 3)]), accumulated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABindingReadsTheNewValuesOfThoseBeforeIt_AndTheCurrentOnesOfThoseAfter(bool structural)
    {
        // After one iteration: a = {1}; b reads a's new value, {1}; c = a EXCEPT b is empty (as in
        // Materialize's design); d reads e before e is updated, so it is still empty; e = {1}.
        const string Bindings =
            "a (x INT) AS (SELECT x FROM t), " +
            "b (x INT) AS (SELECT x FROM a), " +
            "c (x INT) AS (SELECT x FROM a EXCEPT SELECT x FROM b), " +
            "d (x INT) AS (SELECT x FROM e), " +
            "e (x INT) AS (SELECT x FROM t) " +
            "SELECT 1 AS k, x FROM b UNION ALL SELECT 2 AS k, x FROM c " +
            "UNION ALL SELECT 3 AS k, x FROM d UNION ALL SELECT 4 AS k, x FROM e";

        var (one, oneOracle) = Run("WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 1) " + Bindings, structural, [1], []);
        Assert.Equal(oneOracle, one);
        Assert.Equal(2, one.Count);
        Assert.Equal(1, WeightOf(one, 1, 1));
        Assert.Equal(1, WeightOf(one, 4, 1));

        // At the fixpoint d has caught up; c stays empty.
        var (all, allOracle) = Run("WITH MUTUALLY RECURSIVE " + Bindings, structural, [1], []);
        Assert.Equal(allOracle, all);
        Assert.Equal(3, all.Count);
        Assert.Equal(1, WeightOf(all, 3, 1));
        Assert.Equal(0, WeightOf(all, 2, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABindingIsAMultiset_UnlessItsBodySaysOtherwise(bool structural)
    {
        // UNION ALL: each iteration adds t once more.
        var (bag, bagOracle) = Run(
            "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 3) n (x INT) AS (SELECT x FROM t UNION ALL SELECT x FROM n) " +
            "SELECT x FROM n",
            structural, [7], []);
        Assert.Equal(bagOracle, bag);
        Assert.Equal(3, WeightOf(bag, 7));

        // UNION: a set, and a fixpoint without a limit.
        var (set, setOracle) = Run(
            "WITH MUTUALLY RECURSIVE n (x INT) AS (SELECT x FROM t UNION SELECT x FROM n) SELECT x FROM n",
            structural, [7], []);
        Assert.Equal(setOracle, set);
        Assert.Equal(1, WeightOf(set, 7));

        // The multiset never converges: the limit fails the step.
        var e = Assert.Throws<InvalidOperationException>(() => Run(
            "WITH MUTUALLY RECURSIVE n (x INT) AS (SELECT x FROM t UNION ALL SELECT x FROM n) SELECT x FROM n",
            structural, [7], [], recursionLimit: 50));
        Assert.Contains("recursive query 'n' did not converge after 50 iterations", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheLimitsMessage_NamesTheBindings(bool structural)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Run(
            "WITH MUTUALLY RECURSIVE a (x INT) AS (SELECT x FROM t UNION ALL SELECT x FROM b), " +
            "b (x INT) AS (SELECT x FROM a) SELECT x FROM b",
            structural, [1], [], recursionLimit: 20));
        Assert.Contains("recursive query 'a, b' did not converge after 20 iterations", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, "(RETURN AT RECURSION LIMIT 1)", 5)]
    [InlineData(false, "(RETURN AT RECURSION LIMIT 2)", 9)]
    [InlineData(false, "(RETURN AT RECURSION LIMIT 5)", 15)]
    [InlineData(false, "(RETURN AT RECURSION LIMIT 100)", 15)]
    [InlineData(false, "(ERROR AT RECURSION LIMIT 6)", 15)]
    [InlineData(false, "(RECURSION LIMIT 6)", 15)]
    [InlineData(false, "(ERROR AT RECURSION LIMIT 5)", -1)]
    [InlineData(false, "(RECURSION LIMIT 5)", -1)]
    [InlineData(true, "(RETURN AT RECURSION LIMIT 2)", 9)]
    [InlineData(true, "(ERROR AT RECURSION LIMIT 6)", 15)]
    [InlineData(true, "(ERROR AT RECURSION LIMIT 5)", -1)]
    public void TheRecursionLimit_CountsIterations(bool structural, string option, int pairs)
    {
        // The closure of 1 → … → 6: the n-th iteration adds the paths of length n, five of them
        // change it, and the sixth is the one that changes nothing.
        var query = $"WITH MUTUALLY RECURSIVE {option} reach (src INT, dst INT) AS (SELECT src, dst FROM edges " +
                    "UNION SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) SELECT src, dst FROM reach";
        if (pairs < 0)
        {
            var e = Assert.Throws<InvalidOperationException>(() => Run(query, structural, [], Chain6));
            Assert.Contains("recursive query 'reach' did not converge after 5 iterations", e.Message, StringComparison.Ordinal);
            var plan = Resolve(query);
            Assert.Throws<InvalidOperationException>(() => Oracle(plan, [], Chain6));
            return;
        }

        var (circuit, oracle) = Run(query, structural, [], Chain6);
        Assert.Equal(oracle, circuit);
        Assert.Equal(pairs, circuit.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutAnOption_TheGlobalLimitApplies_WhichTheOptionsReplace(bool structural)
    {
        const string Closure =
            "reach (src INT, dst INT) AS (SELECT src, dst FROM edges " +
            "UNION SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) SELECT src, dst FROM reach";
        Assert.Throws<InvalidOperationException>(() =>
            Run("WITH MUTUALLY RECURSIVE " + Closure, structural, [], Chain6, recursionLimit: 5));

        // ERROR AT replaces the global limit, above it too.
        var (errorAt, _) = Run("WITH MUTUALLY RECURSIVE (ERROR AT RECURSION LIMIT 6) " + Closure, structural, [], Chain6,
            recursionLimit: 5);
        Assert.Equal(15, errorAt.Count);

        // RETURN AT is a meaning: sixty rounds run under a global limit of fifty.
        var (counter, _) = Run(
            "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 60) n (x INT) AS " +
            "(SELECT x FROM t UNION ALL SELECT x + 1 FROM n) SELECT x FROM n",
            structural, [0], [], recursionLimit: 50);
        Assert.Equal(60, counter.Count);
    }

    // ---- Where the clause stands, and what its bindings read ----

    [Theory]
    [InlineData("SELECT s.x FROM (WITH MUTUALLY RECURSIVE n (x INT) AS " +
                "(SELECT x FROM t UNION SELECT x + 1 FROM n WHERE x < 3) SELECT x FROM n) s")]
    [InlineData("WITH MUTUALLY RECURSIVE n (x INT) AS " +
                "(WITH s AS (SELECT x FROM t) SELECT x FROM s UNION SELECT x + 1 FROM n WHERE x < 3) SELECT x FROM n")]
    [InlineData("WITH base AS (SELECT x FROM t) SELECT s.x FROM (WITH MUTUALLY RECURSIVE n (x INT) AS " +
                "(SELECT x FROM base UNION SELECT x + 1 FROM n WHERE x < 3) SELECT x FROM n) s")]
    public void InADerivedTable_WithAPlainWithInside_AndReadingAnEnclosingCte(string query)
    {
        // In a view: RecursiveCtePbtTests' program shape mutual-in-a-view.
        var plan = Resolve(query);
        var q = Compile(plan, structural: false);
        q.Table("t").Insert(1);
        q.Step();
        Assert.Equal(3, q.Current.Count);
        Assert.Equal(1, WeightOf(q.Current, 3));
        Assert.Equal(Oracle(plan, [1], []), q.Current);
    }

    /// <summary>One WITH right behind another, <c>WITH a … (WITH b …)</c>, is two clauses: each of its own kind, with its
    /// own limit, the second reading the first.</summary>
    [Theory]
    [InlineData("WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 2) a (x INT) AS (SELECT x FROM t) " +
                "(WITH MUTUALLY RECURSIVE b (y INT) AS (SELECT x FROM a UNION SELECT y + 1 FROM b WHERE y < 6) SELECT y FROM b)", 6)]
    [InlineData("WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 2) a (x INT) AS (SELECT x FROM t UNION SELECT x + 1 FROM a WHERE x < 6) " +
                "(WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 3) b (y INT) AS (SELECT x FROM a UNION SELECT y + 1 FROM b WHERE y < 9) SELECT y FROM b)", 4)]
    [InlineData("WITH MUTUALLY RECURSIVE a (x INT) AS (SELECT x FROM t UNION SELECT x + 1 FROM a WHERE x < 3) " +
                "(WITH b AS (SELECT x + 1 AS y FROM a) SELECT y FROM b)", 3)]
    [InlineData("WITH a AS (SELECT x FROM t) " +
                "(WITH MUTUALLY RECURSIVE b (y INT) AS (SELECT x FROM a UNION SELECT y + 1 FROM b WHERE y < 2) SELECT y FROM b)", 2)]
    [InlineData("WITH a AS (SELECT x FROM t) (WITH MUTUALLY RECURSIVE b (y INT) AS (SELECT x FROM a UNION SELECT y + 1 FROM b WHERE y < 2) " +
                "(WITH c AS (SELECT y FROM b UNION ALL SELECT x + 10 FROM a) SELECT y FROM c))", 3)]
    public void RightBehindAnotherWith_IsAClauseOfItsOwn(string query, int rows)
    {
        var plan = Resolve(query);
        foreach (var structural in new[] { false, true })
        {
            var q = Compile(plan, structural);
            q.Table("t").Insert(1);
            q.Step();
            Assert.Equal(rows, q.Current.Count);
            Assert.Equal(Oracle(plan, [1], []), q.Current);
        }
    }

    // ---- Why a program does not compile in parallel ----

    // The blockers walk went through a binding's scan back into its loop, round and round, until the
    // stack overflowed (and took the process with it). Each loop is named once; a CTE read twice is
    // looked at once (RecursiveCteTests.ParallelBlockers_WalkACteReadTwiceOnce).
    [Theory]
    [InlineData("WITH MUTUALLY RECURSIVE n (x INT) AS (SELECT x FROM t UNION SELECT x + 1 FROM n WHERE x < 3) SELECT x FROM n")]
    [InlineData("WITH MUTUALLY RECURSIVE a (x INT) AS (SELECT x FROM t UNION SELECT x FROM b), " +
                "b (x INT) AS (SELECT x + 1 FROM a WHERE x < 3) SELECT x FROM a UNION ALL SELECT x FROM b")]
    [InlineData("WITH RECURSIVE n AS (SELECT x FROM t UNION SELECT x + 1 FROM n WHERE x < 3) SELECT x FROM n")]
    public void ParallelBlockers_NameEachLoopOnce(string query)
    {
        string[] sql = [.. Tables, "CREATE VIEW v AS " + query];
        var outputs = new HashSet<string>(StringComparer.Ordinal) { "v" };
        var blockers = SqlProgram.ParallelBlockers(sql, outputs);
        var view = Assert.Single(blockers);
        Assert.Equal("v", view.View);
        Assert.Equal(1, view.Blockers.Count(b => b == "recursive CTE"));
        Assert.False(SqlProgram.TryCompileParallel(sql, outputs, 2, out _));
    }
}
