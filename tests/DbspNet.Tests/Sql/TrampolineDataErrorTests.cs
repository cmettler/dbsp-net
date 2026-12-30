// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.Sql;

/// <summary>
/// The errors of a trampoline's data (docs/design-trampoline.md, Errors): a step in which a row leaves and an entry comes does not
/// fail for the two together, which are there neither before the step nor after it; one that brings both does.
/// </summary>
public class TrampolineDataErrorTests
{
    private const string Found = "FROM w JOIN f ON f.k = w.n";

    /// <summary>What a branch does with the rows <c>w(b, n, y)</c> and <c>f(k, v)</c>. It raises for a row with n = 0 and an entry
    /// with k = 0, wherever that is computed.</summary>
    public static TheoryData<string, string> Branches => new()
    {
        { "projection", $"SELECT 0, n, 6 / f.k {Found}" },
        { "projection-over-projection", $"SELECT 0, n, q + 1 FROM (SELECT w.n, 6 / f.k AS q {Found}) AS s" },
        { "filter", $"SELECT 0, n, f.v {Found} WHERE 6 / (f.k + w.n) > 1" },
        { "selector", $"SELECT CASE WHEN f.k = 0 THEN 7 ELSE 0 END, n, f.v {Found}" },
        { "residual", "SELECT 0, n, f.v FROM w JOIN f ON f.k = w.n AND 6 / f.k > 1" },
        { "residual-alone", "SELECT 0, n, f.v FROM w JOIN f ON 6 / (f.k + w.n) > 1" },
        { "residual-left", "SELECT 0, n, f.v FROM w LEFT JOIN f ON f.k = w.n AND 6 / f.k > 1" },
        { "residual-right", "SELECT 0, n, f.v FROM w RIGHT JOIN f ON f.k = w.n AND 6 / f.k > 1" },
        { "residual-full", "SELECT 0, n, f.v FROM w FULL JOIN f ON f.k = w.n AND 6 / f.k > 1" },
        { "group-key", $"SELECT 0, 6 / f.k, COUNT(*) {Found} GROUP BY 6 / f.k" },
        { "argument", $"SELECT 0, n, SUM(6 / f.k) {Found} GROUP BY n" },
        { "argument-to-order-by", $"SELECT 0, n, LENGTH(STRING_AGG(CAST(f.v AS VARCHAR), ',' ORDER BY 6 / f.k)) {Found} GROUP BY n" },
        { "distinct", $"SELECT DISTINCT 0, n, 6 / f.k {Found}" },
        { "in", $"SELECT 0, n, f.v {Found} WHERE 6 / f.k IN (SELECT dst FROM e)" },
        { "not-in", $"SELECT 0, n, f.v {Found} WHERE 6 / f.k NOT IN (SELECT dst FROM e)" },
        { "in-beside", $"SELECT 0, n, CASE WHEN 6 / f.k IN (SELECT dst FROM e) THEN 1 ELSE 2 END {Found}" },
        { "not-in-beside", $"SELECT 0, n, CASE WHEN 6 / f.k NOT IN (SELECT dst FROM e) THEN 1 ELSE 2 END {Found}" },
        { "key-of-a-scalar", $"SELECT 0, n, (SELECT MAX(dst) FROM e WHERE e.src = 6 / f.k) {Found}" },
        { "scalar", "SELECT 0, n, (SELECT 6 / SUM(f.k) FROM f WHERE f.k = w.n) FROM w" },
        { "scalar-by-inequality", "SELECT 0, n, (SELECT 6 / SUM(f.k) FROM f WHERE f.k <= w.n) FROM w" },
        { "filter-by-a-scalar", "SELECT 0, n, n FROM w WHERE 6 / (SELECT SUM(f.k) FROM f WHERE f.k = w.n) > 0" },
        { "projection-behind-a-scalar", "SELECT 0, n, 6 / n FROM w WHERE (SELECT MAX(f.v) FROM f WHERE f.k = w.n) > 0" },
        { "more-than-one-row", "SELECT 0, n, (SELECT g.v FROM f g WHERE g.k = f.k OR f.k = 0) FROM w JOIN f ON f.k = w.n" },
        { "asof-gate", $"SELECT 0, n, e.dst FROM (SELECT w.n, f.k, f.v {Found}) AS x ASOF LEFT JOIN e ON e.src = x.n AND e.dst <= x.v AND 6 / x.k > 1" },
        { "asof-key", $"SELECT 0, n, e.dst FROM (SELECT w.n, f.k, f.v {Found}) AS x ASOF LEFT JOIN e ON e.src = 6 / x.k AND e.dst <= x.v" },
        { "asof-time", $"SELECT 0, n, e.dst FROM (SELECT w.n, f.k {Found}) AS x ASOF LEFT JOIN e ON e.src = x.n AND e.dst <= 6 / x.k" },
        { "window-partition", $"SELECT 0, n, SUM(f.v) OVER (PARTITION BY 6 / f.k) {Found}" },
        { "window-argument", $"SELECT 0, n, SUM(6 / f.k) OVER (PARTITION BY n) {Found}" },
        { "window-order", $"SELECT 0, n, SUM(f.v) OVER (PARTITION BY n ORDER BY 6 / f.k) {Found}" },
        { "rank", $"SELECT 0, n, RANK() OVER (PARTITION BY n ORDER BY 6 / f.k) {Found}" },
        { "lag", $"SELECT 0, n, LAG(6 / f.k) OVER (PARTITION BY n ORDER BY f.v) {Found}" },
        { "best-of-each", $"SELECT 0, n, v FROM (SELECT w.n, f.v, ROW_NUMBER() OVER (PARTITION BY n ORDER BY 6 / f.k) AS r {Found}) AS s WHERE r = 1" },
        { "best-of-each-in-a-join", $"SELECT 0, x.n, x.v FROM (SELECT w.n, f.v, RANK() OVER (PARTITION BY n ORDER BY 6 / f.k) AS r {Found}) AS x JOIN e ON e.src = x.n WHERE x.r = 1" },
        { "best", $"SELECT 0, n, v FROM (SELECT w.n, f.v {Found} ORDER BY 6 / f.k LIMIT 2) AS s" },
        { "unnest", $"SELECT 0, n, unnest([6 / f.k, 1]) {Found}" },
        { "union", $"SELECT 0, n, 6 / f.k {Found} UNION ALL SELECT 0, n, 12 / f.k {Found}" },
        { "a-table-between", "SELECT 0, n, 6 / g.k FROM w JOIN e ON e.src = w.n JOIN f g ON g.k = e.src" },
        { "several-left-joins", "SELECT 0, n, 6 / (f.k + w.n) FROM w LEFT JOIN f ON f.k = w.n LEFT JOIN e ON e.src = w.n" },
        { "residuals-of-several", "SELECT 0, n, f.v FROM w LEFT JOIN f ON f.k = w.n AND 6 / f.k > 1 LEFT JOIN e ON e.src = w.n AND e.dst > 0" },
        { "later", $"SELECT 2, n, f.k {Found} BRANCH 2: SELECT 0, n, 6 / y FROM w" },
        { "two-branches", $"SELECT 2, n, 6 / f.k {Found} BRANCH 2: SELECT 0, n, y + 12 / f.k {Found}" },
        { "two-groups", $"SELECT 2, n, SUM(6 / f.k) {Found} GROUP BY n BRANCH 2: SELECT 0, n, SUM(12 / f.k) {Found} GROUP BY n" },
    };

    private static string Query(string branch) =>
        $"WITH TRAMPOLINE w(b INT, n INT, y BIGINT) BRANCH(b) AS (SELECT 1, x, 0 FROM t BRANCH 1: {branch}) SELECT * FROM w";

    // Changes of t (its x) and of f, in one step each.
    private sealed record Change(int[] Comes, int[] Leaves, int[] FoundComes, int[] FoundLeaves);

    private static readonly Change Start = new([1, 2, 2], [], [1, 2, 3], []);

    private static string Run(string query, bool rounds, int workers, params Change[] steps) => Run(query, rounds, workers, null, steps);

    private static string Run(string query, bool rounds, int workers, CompileOptions? options, params Change[] steps)
    {
        var plan = TrampolineHarness.Resolve(query, rounds);
        Assert.True(PlanToCircuit.TryCompileParallel(plan, workers, out var compiled, options: options));
        using var q = compiled!;
        for (var i = 1; i <= 6 && q.Inputs.ContainsKey("e"); i++)
        {
            q.Table("e").Insert(i % 3, i % 4);
        }

        var view = ZSet<StructuralRow, Z64>.Empty;
        foreach (var change in steps.Prepend(Start))
        {
            Array.ForEach(change.Comes, x => q.Table("t").Insert(x, x, null));
            Array.ForEach(change.Leaves, x => q.Table("t").Delete(x, x, null));
            Array.ForEach(change.FoundComes, k => q.Table("f").Insert(k, k + 10));
            Array.ForEach(change.FoundLeaves, k => q.Table("f").Delete(k, k + 10));
            q.Step();
            view += q.Current;
        }

        return TrampolineHarness.Show(view);
    }

    private static readonly bool[] Modes = [false, true];

    // A join of the spine family leaves its residual to a filter behind it.
    private static readonly (bool Rounds, CompileOptions Traces, int Workers)[] Ways =
    [
        .. from rounds in Modes
           from family in new[] { TraceFamily.Flat, TraceFamily.Spine }
           from workers in family == TraceFamily.Flat ? new[] { 1, 2, 3 } : [1, 3]
           select (rounds, new CompileOptions { TraceFamily = family }, workers),
    ];

    /// <summary>The row leaves in the step that brings the entry.</summary>
    [Theory]
    [MemberData(nameof(Branches))]
    public void ARowThatLeavesAsAnEntryComes_IsNoError(string name, string branch)
    {
        Assert.NotEmpty(name);
        var query = Query(branch);
        foreach (var (rounds, traces, workers) in Ways)
        {
            var expected = Run(query, rounds, 1, new Change([], [], [0], []));
            var actual = Run(query, rounds, workers, traces, new Change([0, 0], [], [], []), new Change([], [0, 0], [0], []));
            Assert.Equal((rounds, traces.TraceFamily, workers, expected), (rounds, traces.TraceFamily, workers, actual));
        }
    }

    /// <summary>The entry leaves in the step that brings the row.</summary>
    [Theory]
    [MemberData(nameof(Branches))]
    public void AnEntryThatLeavesAsARowComes_IsNoError(string name, string branch)
    {
        Assert.NotEmpty(name);
        var query = Query(branch);
        foreach (var (rounds, traces, workers) in Ways)
        {
            var expected = Run(query, rounds, 1, new Change([0], [], [], []));
            var actual = Run(query, rounds, workers, traces, new Change([], [], [0], []), new Change([0], [], [], [0]));
            Assert.Equal((rounds, traces.TraceFamily, workers, expected), (rounds, traces.TraceFamily, workers, actual));
        }
    }

    /// <summary>What is there at the end fails the step, whether the row or the entry was there before, also if another copy of the row
    /// leaves in the same step.</summary>
    [Theory]
    [MemberData(nameof(Branches))]
    public void ARowAndAnEntryThatAreThere_FailTheStep(string name, string branch)
    {
        Assert.NotEmpty(name);
        var query = Query(branch);
        Change[][] ways =
        [
            [new([0], [], [0], [])],
            [new([0], [], [], []), new([], [], [0], [])],
            [new([], [], [0], []), new([0], [], [], [])],
            [new([0, 0, 0], [], [], []), new([], [0, 0], [0], [])],
        ];
        foreach (var (rounds, traces, workers) in Ways)
        {
            foreach (var steps in ways)
            {
                var error = Record.Exception(() => Run(query, rounds, workers, traces, steps));
                Assert.True(
                    error is DivideByZeroException or InputContractException, $"{rounds} {traces.TraceFamily} {workers} {error?.ToString() ?? "no error"}");
            }
        }
    }

    /// <summary>A scalar subquery's value is computed for every row, also where a CASE does not read it, as outside a trampoline
    /// (<see cref="ScalarSubqueryErrorTests"/>).</summary>
    [Fact]
    public void AScalarThatACaseDoesNotRead_FailsTheStep()
    {
        var query = Query("SELECT 0, n, CASE WHEN n = 0 THEN 0 ELSE (SELECT 6 / SUM(f.k) FROM f WHERE f.k = w.n) END FROM w");
        foreach (var rounds in Modes)
        {
            foreach (var workers in new[] { 1, 3 })
            {
                Assert.IsType<DivideByZeroException>(Record.Exception(() => Run(query, rounds, workers, new Change([0], [], [0], []))));
                Assert.Null(Record.Exception(() => Run(query, rounds, workers, new Change([0], [], [], []))));
            }
        }
    }

    /// <summary>Left joins with small tables are one operator, but not if they compute something that may raise.</summary>
    [Theory]
    [InlineData("SELECT 0, n, 6 / (f.k + w.n) FROM w LEFT JOIN f ON f.k = w.n LEFT JOIN e ON e.src = w.n", false)]
    [InlineData("SELECT 0, n, f.v FROM w LEFT JOIN f ON f.k = w.n AND 6 / f.k > 1 LEFT JOIN e ON e.src = w.n", false)]
    [InlineData("SELECT 0, n, f.v + COUNT(*) FROM w LEFT JOIN f ON f.k = w.n LEFT JOIN e ON e.src = w.n GROUP BY n, f.v", true)]
    public void LeftJoinsInOneOperator_ComputeNothingThatMayRaise(string branch, bool isStar)
    {
        var small = new CompileOptions { BroadcastSmallDimensionJoins = true };
        foreach (var workers in new[] { 1, 2 })
        {
            var built = StarJoinMode.Built;
            var expected = Run(Query(branch), true, workers, small, new Change([], [], [0], []));
            Assert.Equal(expected, Run(Query(branch), true, workers, small, new Change([0, 0], [], [], []), new Change([], [0, 0], [0], [])));
            if (isStar)
            {
                Assert.True(StarJoinMode.Built > built, "no star");
            }
            else
            {
                Assert.IsType<DivideByZeroException>(Record.Exception(() => Run(Query(branch), true, workers, small, new Change([0], [], [0], []))));
            }
        }
    }

    /// <summary>A value that rows are compared with is one that cannot be used between two ticks only: the entries come in the first,
    /// the row that puts it right in the second.</summary>
    [Theory]
    [InlineData("6 / ((SELECT SUM(f.k) FROM w AS o JOIN f ON f.k = o.n) - 8) > -100")]
    [InlineData("6 / ((SELECT SUM(f.k) FROM w AS o JOIN f ON f.k = o.n WHERE o.y = w.y) - 8) > -100")]
    public void AValueThatIsBadBetweenTwoTicks_IsNoError(string condition)
    {
        var query = Query("SELECT 0, n, y FROM w WHERE " + condition);
        foreach (var workers in new[] { 1, 2, 3 })
        {
            Assert.Equal("(1,1,0)*2 (1,2,0)*2", Run(query, true, workers, new Change([1], [], [1, 1, 1], [])));
            Assert.Equal("(1,1,0)*1 (1,2,0)*2", Run(query, true, workers, new Change([1], [], [1, 1, 1], []), new Change([1], [1, 1], [1], [])));
            Assert.IsType<DivideByZeroException>(Record.Exception(() => Run(query, true, workers, new Change([], [], [1, 1, 1], []))));
        }
    }

    /// <summary>A program that never ends says what is wrong with its rows.</summary>
    [Fact]
    public void AnErrorThatIsThere_ComesBeforeTheLimit()
    {
        const string Endless = "WITH TRAMPOLINE (ERROR AT RECURSION LIMIT 5) w(b INT, n INT, y BIGINT) BRANCH(b) AS "
            + "(SELECT 1, x, 0 FROM t BRANCH 1: SELECT CASE WHEN n < 3 THEN 0 ELSE 1 END, n, 6 / f.k FROM w JOIN f ON f.k = w.n) SELECT * FROM w";
        foreach (var workers in new[] { 1, 3 })
        {
            Assert.IsType<DivideByZeroException>(Record.Exception(() => Run(Endless, true, workers, new Change([0, 3], [], [0], []))));
            var limit = Assert.IsType<InvalidOperationException>(Record.Exception(() => Run(Endless, true, workers, new Change([3], [], [], []))));
            Assert.Contains("after 5 rounds", limit.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>A node that evaluates an expression has to hold its errors, or a filter before it has to
    /// (<c>PlanToCircuit.EvaluatedBefore</c>). A new one is in neither, and here until it is.</summary>
    [Fact]
    public void EveryNodeWithAnExpression_IsKnown()
    {
        Assert.Equal(
            [
                nameof(AggregatePlan), nameof(AsofJoinPlan), nameof(CorrelatedScalarSubqueryJoinPlan), nameof(FilterPlan),
                nameof(JoinPlan), nameof(PartitionedRankPlan), nameof(PartitionedTopKPlan), nameof(ProjectPlan), nameof(SemiJoinPlan),
                nameof(TemporalFilterPlan), nameof(TopKPlan), nameof(UnnestPlan), nameof(ValuesPlan),
                nameof(WindowAggregatePlan), nameof(WindowOffsetPlan),
            ],
            typeof(LogicalPlan).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(LogicalPlan)) && HasExpression(t)).Select(t => t.Name)
                .Order(StringComparer.Ordinal));

        static bool HasExpression(Type type) => type.GetProperties().Select(p => p.PropertyType).Any(IsOrHasExpression);

        static bool IsOrHasExpression(Type type) =>
            type.IsAssignableTo(typeof(ResolvedExpression))
            || type.GetGenericArguments().Any(IsOrHasExpression)
            || (type.Namespace == typeof(LogicalPlan).Namespace && !type.IsAssignableTo(typeof(LogicalPlan)) && (type.IsSealed || type == typeof(SemiJoinEqui)) && !type.IsEnum
                && type != typeof(Schema) && type != typeof(CteRef) && type != typeof(RecursiveLoop) && HasExpression(type));
    }
}
