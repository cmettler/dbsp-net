// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>What a trampoline refuses, when it is read and while it runs, and its limits.</summary>
public class TrampolineErrorTests
{
    private const string Count = "SELECT 1, id FROM t BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1 FROM w";

    public static TheoryData<string, string> Refused => new()
    {
        { $"WITH TRAMPOLINE w BRANCH(b) AS ({Count}) SELECT * FROM w", "trampoline 'w' must name its columns: w(b, ...) BRANCH(b) AS (...)" },
        { $"WITH TRAMPOLINE w(b, n) BRANCH(c) AS ({Count}) SELECT * FROM w", "trampoline 'w' has no column 'c' to branch on" },
        { $"WITH TRAMPOLINE w(b, b) BRANCH(b) AS ({Count}) SELECT * FROM w", "trampoline 'w' names a column twice" },
        { $"WITH TRAMPOLINE w(b, n, m) BRANCH(b) AS ({Count}) SELECT * FROM w", "trampoline 'w' has 3 column(s), the initial query gives 2" },
        { "WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: SELECT 0 FROM w) SELECT * FROM w", "trampoline 'w' has 2 column(s), branch 1 gives 1" },
        { "WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 1, id FROM t) SELECT * FROM w", "trampoline 'w' has no branch" },
        { $"WITH TRAMPOLINE w(b, n) BRANCH(b) AS ({Count} BRANCH 1: SELECT 0, n FROM w) SELECT * FROM w", "trampoline 'w' has two branches 1" },
        { "WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 1, n FROM w BRANCH 1: SELECT 0, n FROM w) SELECT * FROM w", "trampoline 'w': the initial query reads 'w', which only the branches can" },
        { "WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 'x', id FROM t BRANCH 1: SELECT 'y', n FROM w) SELECT * FROM w", "the branch column 'b' has to be an INTEGER or BIGINT" },
        { "WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 5000000000: SELECT 0, n FROM w) SELECT * FROM w", "the branch column 'b' is an INTEGER, which cannot name branch 5000000000" },
        { "WITH TRAMPOLINE w(b, n INTEGER) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: SELECT 0, n * 1.5 FROM w) SELECT * FROM w", "column 'n' is declared INTEGER, a query gives" },
        { "WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 1, NULL FROM t BRANCH 1: SELECT 0, [n] FROM w) SELECT * FROM w", "the types of its columns do not settle" },
        { $"WITH TRAMPOLINE w(b, n) BRANCH(b) AS ({Count}) SELECT * FROM w, frontier.w f", "frontier.w can only be read in a branch of the trampoline 'w'" },
        { $"WITH TRAMPOLINE (RETURN AT RECURSION LIMIT 3, ERROR AT RECURSION LIMIT 4) w(b, n) BRANCH(b) AS ({Count}) SELECT * FROM w", "more than one recursion limit" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void Refused_WithAReason(string query, string message)
    {
        var error = Record.Exception(() => PlanToCircuit.Compile(TrampolineHarness.Resolve(query)));
        Assert.True(error is ParseException or ResolveException, error?.ToString() ?? "accepted");
        Assert.Contains(message, error!.Message, StringComparison.Ordinal);
    }

    /// <summary>The nested circuit has no loops in loops; the trampoline's own way has.</summary>
    [Theory]
    [InlineData("WITH RECURSIVE r AS (SELECT n FROM w UNION SELECT n - 1 AS n FROM r WHERE n > 0) SELECT 0, n FROM r")]
    [InlineData("WITH TRAMPOLINE v(c, m) BRANCH(c) AS (SELECT 1, n FROM w BRANCH 1: SELECT 0, m FROM v) SELECT * FROM v")]
    public void ALoopInABranch_IsRefusedByTheNestedCircuit(string branch)
    {
        var plan = TrampolineHarness.Resolve($"WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: {branch}) SELECT * FROM w");
        PlanToCircuit.Compile(plan);
        var error = Assert.Throws<InvalidOperationException>(() => PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolinesAsRecursion = true }));
        Assert.Contains("a recursive query inside a recursive body", error.Message, StringComparison.Ordinal);
    }

    // The rows of t are 1..8, so that on several workers one alone meets the error.
    private static Exception? Step(string query, int workers, CompileOptions options, int ids = 8)
    {
        var plan = TrampolineHarness.Resolve(query);
        Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled, options: options));
        using var q = compiled!;
        for (var id = 1; id <= ids; id++)
        {
            q.Table("t").Insert(id, null, null);
        }

        return Record.Exception(q.Step);
    }

    // Rows that look nothing up run many rounds at a time, interpreted or compiled, or go round one by one; with so few
    // of them one thread runs the ticks of all workers, or does not.
    private static readonly CompileOptions[] Ways =
    [
        new(),
        new() { TrampolineRuns = null },
        new() { TrampolineRuns = null, TrampolineTogether = null },
        new() { TrampolineRuns = new(3, 0) },
        new() { TrampolineRuns = new(BurstsBeforeFaster: 0) },
    ];

    private static IEnumerable<(int Workers, CompileOptions Options)> Everywhere() =>
        Ways.SelectMany(w => new[] { 1, 2, 5 }, (options, workers) => (workers, options));

    /// <summary>A selector that names no branch fails the step, on whichever worker it turns up.</summary>
    [Theory]
    [InlineData("CASE WHEN n = 5 THEN 7 ELSE 0 END", "Invalid TRAMPOLINE branch selector value 7 (expected 0 to 2)")]
    [InlineData("CASE WHEN n = 5 THEN -1 ELSE 0 END", "Invalid TRAMPOLINE branch selector value -1 (expected 0 to 2)")]
    [InlineData("CASE WHEN n = 5 THEN NULL ELSE 0 END", "TRAMPOLINE branch selector value may not be NULL (expected 0 to 2)")]
    public void ASelectorThatNamesNoBranch_FailsTheStep(string selector, string message)
    {
        foreach (var (workers, options) in Everywhere())
        {
            var error = Step(
                $"WITH TRAMPOLINE w(b, n) BRANCH(b) AS (SELECT 1, id FROM t BRANCH 1: SELECT 2, n FROM w BRANCH 2: SELECT {selector}, n FROM w) SELECT * FROM w",
                workers,
                options);
            Assert.IsType<InputContractException>(error);
            Assert.Contains(message, error!.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>A row makes n + 1 rounds; the limit counts them in both modes, on whichever worker the longest way is.</summary>
    [Theory]
    [InlineData("n", 9, false)]
    [InlineData("n", 8, true)]
    [InlineData("MAX(n)", 9, false)]
    [InlineData("MAX(n)", 8, true)]
    public void ErrorAtRecursionLimit_FailsTheStepPastIt(string n, int limit, bool fails)
    {
        var query = $"WITH TRAMPOLINE (ERROR AT RECURSION LIMIT {limit}) w(b, n, id) BRANCH(b) AS (SELECT 1, id, id FROM t "
            + $"BRANCH 1: SELECT CASE WHEN {n} > 0 THEN 1 ELSE 0 END, {n} - 1, id FROM w{(n == "n" ? "" : " GROUP BY id")}) SELECT * FROM w";
        foreach (var (workers, options) in Everywhere())
        {
            var error = Step(query, workers, options);
            if (fails)
            {
                Assert.Contains($"trampoline 'w' still has rows in flight after {limit} rounds", error?.Message, StringComparison.Ordinal);
            }
            else
            {
                Assert.Null(error);
            }
        }
    }

    /// <summary>RETURN AT RECURSION LIMIT keeps what has come out by then, and forgets the rows still in flight.</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(5, 4)]
    [InlineData(20, 8)]
    public void ReturnAtRecursionLimit_KeepsWhatCameOut(int limit, int results)
    {
        var plan = TrampolineHarness.Resolve(
            $"WITH TRAMPOLINE (RETURN AT RECURSION LIMIT {limit}) w(b, n, id) BRANCH(b) AS (SELECT 1, id, id FROM t "
            + "BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 1, id FROM w) SELECT id FROM w");
        foreach (var (workers, options) in Everywhere())
        {
            Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled, options: options));
            using var q = compiled!;
            for (var id = 1; id <= 8; id++)
            {
                q.Table("t").Insert(id, null, null);
            }

            q.Step();
            Assert.Equal(results, q.Current.Count);
            q.Table("t").Delete(1, null, null);
            q.Step();
            Assert.Equal(results > 0 ? 1 : 0, q.Current.Count);
        }
    }

    /// <summary>A trampoline that keeps nothing (its branches look nothing up) has nothing to save or move.</summary>
    [Fact]
    public async Task WithoutState_ACheckpointMovesToOtherWorkers()
    {
        string[] sql =
        [
            "CREATE TABLE t (id INT NOT NULL)",
            "CREATE VIEW v AS WITH TRAMPOLINE w(b, n, id) BRANCH(b) AS (SELECT 1, id, id FROM t "
                + "BRANCH 1: SELECT CASE WHEN n > 0 THEN 1 ELSE 0 END, n - 2, id FROM w) SELECT id, n FROM w",
        ];
        var outputs = new HashSet<string>(["v"], StringComparer.Ordinal);
        ParallelCompiledProgram Compile(int workers)
        {
            Assert.True(SqlProgram.TryCompileParallel(sql, outputs, workers, out var p, DbspNet.Persistence.ArrowSqlSnapshotCodecs.Instance));
            return p!;
        }

        var fs = new DbspNet.Persistence.IO.InMemoryTableFileSystem();
        using (var first = Compile(3))
        {
            first.Table("t").Insert(4);
            first.Table("t").Insert(5);
            first.Step();
            await DbspNet.Persistence.ParallelSnapshot.WriteAsync(first.Circuit, fs);
        }

        using var second = Compile(2);
        Assert.Equal(3, await DbspNet.Persistence.ParallelReshard.RewriteAsync(fs, second));
        await DbspNet.Persistence.ParallelSnapshot.ReadAsync(second.Circuit, fs);
        second.Table("t").Delete(4);
        second.Step();
        Assert.Equal("(5,-3)*1", TrampolineHarness.Show(second.Outputs["v"].CurrentView));
    }
}
