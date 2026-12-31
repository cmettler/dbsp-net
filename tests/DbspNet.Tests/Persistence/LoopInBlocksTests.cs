// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Nested;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.Persistence;

/// <summary>
/// A recursion whose traces move to blocks once they are large (docs/design-nested-circuit-optimizations.md): from which size, and
/// that its checkpoints are one format, whichever way a trace was held when it was saved and is held when it is read.
/// </summary>
public class LoopInBlocksTests
{
    private const int Never = int.MaxValue;

    private static readonly HashSet<string> Views = new(["v"], StringComparer.Ordinal);

    private static CompiledProgram Compile(string program, int from, bool blocks = true)
    {
        using var loops = TraceBlocksMode.UseLoops(from);
        using var mode = blocks ? null : TraceBlocksMode.Use(join: false);
        return SqlProgram.Compile(
            [.. RecursionOnSeveralWorkersTests.Tables, .. RecursionOnSeveralWorkersTests.Programs[program]], Views, ArrowSqlSnapshotCodecs.Instance);
    }

    private static Core.Circuit.MemoryEstimate Memory(CompiledProgram p) =>
        p.Circuit.Operators.OfType<NestedCircuitOperator>().Aggregate(default(Core.Circuit.MemoryEstimate), (sum, loop) => sum + loop.Memory);

    private static string Rows(CompiledProgram p) => string.Join("\n", p.Outputs["v"].CurrentView
        .Where(e => e.Value.Value != 0)
        .Select(e => string.Join("|", Enumerable.Range(0, e.Key.Count).Select(i => FormattableString.Invariant($"{e.Key[i] ?? "NULL"}"))) + "#" + e.Value.Value)
        .Order(StringComparer.Ordinal));

    public static TheoryData<string> Programs => [.. RecursionOnSeveralWorkersTests.Programs.Keys];

    /// <summary>A chain of checkpoints in one directory, each read by a program that holds its traces another way: in blocks from the
    /// first row on, from a few, or not at all. Every step gives the rows of a program that ran through in its dictionaries.</summary>
    [Theory]
    [MemberData(nameof(Programs))]
    public async Task ACheckpoint_IsReadWhicheverWayTheTracesAreHeld(string program)
    {
        var (intoBlocks, outOfBlocks, stayed) = (0, 0, 0);
        for (var seed = 0; seed < 6; seed++)
        {
            var random = new Random(seed);
            var fs = new InMemoryTableFileSystem();
            var twin = Compile(program, Never);
            var p = Compile(program, From());
            var edges = new List<object?[]>();
            for (var step = 0; step < 16; step++)
            {
                var changes = new List<(string Table, object?[] Row, long Weight)> { ("n", [step % 8, "g" + (step % 3)], step < 9 ? 1 : -1) };
                for (var i = 0; i < 4; i++)
                {
                    if (edges.Count < 5 || random.Next(3) > 0)
                    {
                        edges.Add([random.Next(8), random.Next(8), random.Next(5)]);
                        changes.Add(("e", edges[^1], 1));
                    }
                    else
                    {
                        var at = random.Next(edges.Count);
                        changes.Add(("e", edges[at], -1));
                        edges.RemoveAt(at);
                    }
                }

                foreach (var (table, row, weight) in changes)
                {
                    twin.Table(table).Push([(row, weight)]);
                    p.Table(table).Push([(row, weight)]);
                }

                twin.Step();
                p.Step();
                Assert.Equal(Rows(twin), Rows(p));

                if (step % 2 == 1)
                {
                    // The checkpoint adds to the one before; every second one is continued from.
                    await Snapshot.WriteAsync(p.Circuit, fs, retainCount: 1);
                    if (step % 4 == 3)
                    {
                        var held = Memory(p).BlockEntries > 0;
                        p = Compile(program, From(), blocks: random.Next(4) > 0);
                        await Snapshot.ReadAsync(p.Circuit, fs);
                        Assert.Equal(Rows(twin), Rows(p));
                        var now = Memory(p).BlockEntries > 0;
                        (intoBlocks, outOfBlocks, stayed) = (intoBlocks + (!held && now ? 1 : 0), outOfBlocks + (held && !now ? 1 : 0), stayed + (held && now ? 1 : 0));
                    }
                }
            }

            int From() => random.Next(4) switch { 0 => Never, 1 => random.Next(1, 20), _ => 0 };
        }

        Assert.True(intoBlocks > 0 && outOfBlocks > 0 && stayed > 0, $"{intoBlocks} into blocks, {outOfBlocks} out of them, {stayed} stayed");
    }

    /// <summary>Each trace on its own, at the end of the step in which it grows past the limit.</summary>
    [Fact]
    public void OnlyALargeTrace_IsInBlocks()
    {
        // A path of 30 nodes: 435 pairs in the distinct and the join's left side, 29 edges in its right side.
        var p = Compile("reach", from: 100);
        for (var i = 0; i < 13; i++)
        {
            p.Table("e").Insert(i, i + 1, 1);
        }

        p.Step();
        Assert.Equal((13 + (2 * 91), 0), (Memory(p).ManagedEntries, Memory(p).BlockEntries));

        for (var i = 13; i < 29; i++)
        {
            p.Table("e").Insert(i, i + 1, 1);
        }

        p.Step();
        Assert.Equal((29, 2 * 435), (Memory(p).ManagedEntries, Memory(p).BlockEntries));
        Assert.Equal(435, p.Outputs["v"].CurrentView.Count);

        // By default a loop of this size stays in its dictionaries.
        Assert.Equal(1 << 17, TraceBlocksMode.LoopEntries);
    }

    /// <summary>In blocks an update and the one that cancels it are both held until their runs merge. That is a part of the loop, however
    /// often its data changes: it does not grow with the steps.</summary>
    [Fact]
    public void AfterManyChanges_ALoopHoldsLittleMoreThanAFreshOne()
    {
        var random = new Random(7996);
        var churned = Compile("reach", from: 0);
        var edges = new HashSet<(int, int)>();
        for (var step = 1; step <= 600; step++)
        {
            for (var i = 0; i < 4; i++)
            {
                var edge = edges.Count == 16 ? edges.First() : (random.Next(12), random.Next(12));
                if (edges.Remove(edge))
                {
                    churned.Table("e").Delete(edge.Item1, edge.Item2, 1);
                }
                else
                {
                    edges.Add(edge);
                    churned.Table("e").Insert(edge.Item1, edge.Item2, 1);
                }
            }

            churned.Step();
            if (step % 50 == 0)
            {
                var fresh = Compile("reach", from: Never);
                foreach (var (src, dst) in edges)
                {
                    fresh.Table("e").Insert(src, dst, 1);
                }

                fresh.Step();
                Assert.Equal(Rows(fresh), Rows(churned));
                Assert.InRange(Memory(churned).BlockEntries, Memory(fresh).ManagedEntries, 2 * Memory(fresh).ManagedEntries);
            }
        }

        foreach (var (src, dst) in edges)
        {
            churned.Table("e").Delete(src, dst, 1);
        }

        churned.Step();
        Assert.Equal(0, Memory(churned).BlockEntries);
    }

    /// <summary>A checkpoint of a loop in blocks writes the runs that are new since the last one, not the loop.</summary>
    [Fact]
    public async Task ACheckpointOfASmallChange_WritesTheChange()
    {
        var fs = new InMemoryTableFileSystem();
        var p = Compile("reach", from: 100);
        for (var i = 0; i < 100; i++)
        {
            p.Table("e").Insert(i, i + 1, 1);
        }

        p.Step();
        await Snapshot.WriteAsync(p.Circuit, fs);
        var before = await FilesAsync();

        p.Table("e").Insert(200, 201, 1);
        p.Step();
        await Snapshot.WriteAsync(p.Circuit, fs);
        var after = await FilesAsync();
        var (whole, added) = (before.Values.Sum(), after.Where(f => !before.ContainsKey(f.Key)).Sum(f => f.Value));
        Assert.True(added * 3 < whole, $"{added} bytes after {whole}");

        async Task<Dictionary<string, long>> FilesAsync()
        {
            await CheckpointCleanup.WaitAsync(fs); // it removes files after the write has returned
            var files = new Dictionary<string, long>(StringComparer.Ordinal);
            await foreach (var f in fs.ListAsync(string.Empty))
            {
                files[f.Path] = (await fs.ReadAllBytesAsync(f.Path)).Length;
            }

            return files;
        }
    }

    /// <summary>A loop that a checkpoint is read into holds what the checkpoint holds, and nothing it held before.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(Never)]
    public async Task ALoopReadTwice_HoldsItOnce(int from)
    {
        var fs = new InMemoryTableFileSystem();
        var p = Compile("reach", from);
        p.Table("e").Insert(1, 2, 1);
        p.Table("e").Insert(2, 3, 1);
        p.Step();
        await Snapshot.WriteAsync(p.Circuit, fs);

        var read = Compile("reach", from);
        var loop = Assert.Single(read.Circuit.Operators.OfType<NestedCircuitOperator>());
        await Snapshot.ReadAsync(read.Circuit, fs);
        var held = loop.Memory;
        await Snapshot.ReadAsync(read.Circuit, fs);
        Assert.Equal(Memory(p).Entries, held.Entries);
        Assert.Equal(held, loop.Memory);
    }

    /// <summary>With blocks switched off, or spines outside the loop, no trace is in blocks.</summary>
    [Fact]
    public void WithoutBlocks_NoTraceIsInBlocks()
    {
        using var loops = TraceBlocksMode.UseLoops(0);
        var spines = SqlProgram.Compile(
            [.. RecursionOnSeveralWorkersTests.Tables, .. RecursionOnSeveralWorkersTests.Programs["reach"]], Views,
            options: new CompileOptions { TraceFamily = TraceFamily.Spine });
        foreach (var (p, inBlocks) in new[] { (Compile("reach", 0, blocks: false), false), (spines, false), (Compile("reach", 0), true) })
        {
            p.Table("e").Insert(1, 2, 1);
            p.Table("e").Insert(2, 3, 1);
            p.Step();
            Assert.Equal(inBlocks, Memory(p).BlockEntries > 0);
            Assert.Equal(3, p.Outputs["v"].CurrentView.Count);
        }
    }
}
