// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.Persistence;

/// <summary>What a trampoline holds is of its program: another one, be it by a constant, does not take it
/// (docs/design-trampoline.md, Checkpoints).</summary>
public class TrampolineProgramSnapshotTests
{
    private const string TwoKeys = """
        WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
          SELECT 1, id, x, y FROM t
          BRANCH 1: SELECT 0, w.n, w.x, f.v FROM w JOIN f ON w.x = f.k
                    UNION ALL SELECT 0, w.n, w.x + 100, f.v FROM w JOIN f ON w.y = f.k)
        SELECT * FROM w
        """;

    private const string TwoBranches = """
        WITH TRAMPOLINE w(b, n, x, y) BRANCH(b) AS (
          SELECT 1 + id % 2, id, x, y FROM t
          BRANCH 1: SELECT 0, w.n, w.x, f.v FROM w JOIN f ON w.x = f.k
          BRANCH 2: SELECT 0, w.n, w.y, f.v FROM w JOIN f ON w.x = f.k)
        SELECT * FROM w
        """;

    /// <summary>A program that looks nothing up: its rows run through (<c>TrampolineRunOp</c>).</summary>
    private const string Runs = """
        WITH TRAMPOLINE w(b, x) BRANCH(b) AS (SELECT 1, x FROM t BRANCH 1: SELECT 0, x + 1 FROM w)
        SELECT x, COUNT(*) AS n FROM w GROUP BY x
        """;

    private const string Limited = """
        WITH TRAMPOLINE (RETURN AT RECURSION LIMIT 2) w(b, n, x) BRANCH(b) AS (
          SELECT 1, id, x FROM t
          BRANCH 1: SELECT 0, w.n, f.v FROM w JOIN f ON w.x = f.k UNION ALL SELECT 1, w.n, f.v FROM w JOIN f ON w.x = f.k)
        SELECT * FROM w
        """;

    /// <summary>A program, what is replaced in it, and by what; each pair of the latter one after the other.</summary>
    public static TheoryData<string, string[]> Changes => new()
    {
        { TwoKeys, ["SELECT 0, w.n, w.x, f.v", "SELECT 0, w.y, w.x, f.v"] },
        { TwoKeys, ["f.v FROM w JOIN f ON w.x = f.k", "f.v FROM w JOIN f ON w.? = f.k", "w.y = f.k)", "w.x = f.k)", "w.?", "w.y"] },
        { TwoBranches, ["id % 2", "id % 3", "w.x = f.k)", "w.x = f.k\nBRANCH 3: SELECT 0, w.n, w.y, f.v FROM w JOIN f ON w.x = f.k)"] },
        { TwoBranches, ["SELECT 0, w.n, w.y", "SELECT 0, w.n + 7, w.y"] },
        { TwoBranches, ["BRANCH 2:", "BRANCH 3:"] },
        { TwoBranches, ["FROM t", "FROM t WHERE x <> 5"] },
        { TwoBranches, ["FROM t", "FROM t WHERE CAST(x AS VARCHAR) <> '5'", "'5'", "'6'"] },
        { Runs, ["x + 1", "x + 2"] },
        { Limited, ["LIMIT 2", "LIMIT 3"] },
        { Limited, ["RETURN AT", "ERROR AT", "LIMIT 2", "LIMIT 20"] },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task OfAnotherProgram_IsRefused(string before, string[] changes)
    {
        var after = before;
        for (var i = 0; i < changes.Length; i += 2)
        {
            Assert.Contains(changes[i], after, StringComparison.Ordinal);
            after = after.Replace(changes[i], changes[i + 1], StringComparison.Ordinal);
        }

        foreach (var shares in new[] { false, true })
        {
            var files = await SavedAsync(before, shares);
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() => Snapshot.ReadAsync(Compile(after, shares).Circuit, files).AsTask());
            Assert.Contains("fingerprint", refused.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>What stands in front of the trampoline is of the program too: a view it reads, and one beside it.</summary>
    [Theory]
    [InlineData("x + 0 AS x", "x + 1 AS x")]
    [InlineData("WHERE y > 0", "WHERE y > 1")]
    [InlineData("CREATE VIEW o AS SELECT k FROM f", "CREATE VIEW o AS SELECT v AS k FROM f")]
    public async Task OfAnotherView_IsRefused(string before, string after)
    {
        string[] views = ["CREATE VIEW u AS SELECT id, x + 0 AS x, y FROM t WHERE y > 0", "CREATE VIEW o AS SELECT k FROM f", TwoBranches.Replace("FROM t", "FROM u", StringComparison.Ordinal)];
        string[] changed = [.. views.Select(v => v.Replace(before, after, StringComparison.Ordinal))];
        Assert.NotEqual(views, changed);
        var files = await SavedAsync(views[2], shares: true, views[..2]);
        await Snapshot.ReadAsync(Compile(views[2], shares: true, views[..2]).Circuit, files);
        var refused = await Assert.ThrowsAsync<InvalidDataException>(
            () => Snapshot.ReadAsync(Compile(changed[2], shares: true, changed[..2]).Circuit, files).AsTask());
        Assert.Contains("fingerprint", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>The same program is the same if its tables have other names in it, and goes on from what it held.</summary>
    [Fact]
    public async Task ByOtherNames_IsTaken()
    {
        var renamed = TwoBranches.Replace("JOIN f ON w.x = f.k", "JOIN f AS g ON w.x = g.k", StringComparison.Ordinal)
            .Replace("f.v", "g.v", StringComparison.Ordinal).Replace("w.", "v.", StringComparison.Ordinal)
            .Replace("w(", "v(", StringComparison.Ordinal).Replace("FROM w", "FROM v", StringComparison.Ordinal);
        foreach (var shares in new[] { false, true })
        {
            var program = Compile(renamed, shares);
            await Snapshot.ReadAsync(program.Circuit, await SavedAsync(TwoBranches, shares));
            program.Table("f").Delete([1, 10]);
            program.Table("f").Insert([1, 11]);
            program.Step();
            Assert.Equal("(1,0,1,11)*1 (1,2,1,11)*1 (2,1,2,11)*1", TrampolineHarness.Show(program.Outputs["v"].CurrentView));
        }
    }

    private static CompiledProgram Compile(string query, bool shares, params string[] views) => SqlProgram.Compile(
        [.. TrampolineHarness.Tables, .. views, "CREATE VIEW v AS " + query],
        new HashSet<string>(views.Length == 0 ? ["v"] : ["v", "o"]),
        ArrowSqlSnapshotCodecs.Instance,
        new CompileOptions { TrampolineSharesLookups = shares });

    private static async Task<InMemoryTableFileSystem> SavedAsync(string query, bool shares, params string[] views)
    {
        var program = Compile(query, shares, views);
        if (program.Inputs.ContainsKey("f"))
        {
            program.Table("f").Insert([1, 10]);
        }

        foreach (var id in Enumerable.Range(0, 3))
        {
            program.Table("t").Insert([id, 1, 2]);
        }

        program.Step();
        var files = new InMemoryTableFileSystem();
        await Snapshot.WriteAsync(program.Circuit, files);
        return files;
    }
}
