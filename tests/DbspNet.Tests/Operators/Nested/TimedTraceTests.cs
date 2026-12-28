// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Nested;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Persistence;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Operators.Nested;

/// <summary>A key's history (<see cref="TimedTrace{TKey,TValue}"/>) over random steps against the updates added up in a dictionary:
/// histories of one update, of a few and of more than <see cref="TimedTrace{TKey,TValue}.Short"/>.</summary>
public class TimedTraceTests
{
    [Theory]
    [InlineData(1, 6)]
    [InlineData(3, 12)]
    [InlineData(6, 60)]
    public void Folded_ItIsTheSumOfTheUpdates_InOrder(int values, int updates)
    {
        var longest = 0;
        Gen.Int.Sample(
            seed =>
            {
                var random = new Random(seed);
                var trace = new TimedTrace<int, int>(ordered: true);
                var sums = new Dictionary<(int Key, int Value, int Iteration), long>();
                for (var step = 0; step < 6; step++)
                {
                    var iterations = Enumerable.Range(0, random.Next(updates)).Select(_ => random.Next(8)).Order().ToList();
                    foreach (var iteration in iterations)
                    {
                        var at = (Key: random.Next(3), Value: random.Next(values), Iteration: iteration);
                        var weight = random.Next(-1, 3);
                        trace.Add(at.Key, at.Value, at.Iteration, new Z64(weight));
                        sums[at] = sums.GetValueOrDefault(at) + weight;
                    }

                    for (var key = 0; key < 3; key++)
                    {
                        // The current step's updates come last, in the order they were made.
                        var held = trace.Get(key).ToArray();
                        longest = Math.Max(longest, held.Length);
                        Assert.Equal(held.OrderBy(e => e.Current).ThenBy(e => e.Iteration).Select(e => (e.Current, e.Iteration)), held.Select(e => (e.Current, e.Iteration)));
                    }

                    trace.Fold();
                    var expected = sums.Where(s => s.Value != 0).Select(s => (s.Key.Key, s.Key.Value, s.Key.Iteration, s.Value)).Order();
                    Assert.Equal(expected, trace.Entries().Select(e => (e.Key, e.Value, e.Iteration, e.Weight.Value)).Order());
                    Assert.Equal(sums.Count(s => s.Value != 0), trace.Count);

                    // Restored from its entries, in whatever order, it is the same.
                    var restored = new TimedTrace<int, int>(ordered: true);
                    restored.Restore(trace.Entries().OrderBy(_ => random.Next()).ToList());
                    Assert.Equal(expected, restored.Entries().Select(e => (e.Key, e.Value, e.Iteration, e.Weight.Value)).Order());
                    foreach (var (key, either) in Enumerable.Range(0, 3).SelectMany(key => new[] { (key, trace), (key, restored) }))
                    {
                        var held = either.Get(key).ToArray();
                        Assert.Equal(sums.Any(s => s.Key.Key == key && s.Value != 0), held.Length > 0);
                        Assert.DoesNotContain(held, e => e.Current);
                        Assert.Equal(held.Select(e => e.Iteration).Order(), held.Select(e => e.Iteration));
                    }
                }
            },
            iter: 300,
            threads: 1);
        Assert.True(updates < 60 || longest > 2 * TimedTrace<int, int>.Short);
    }

    private static readonly Schema KeySchema = new([new SchemaColumn("k", new SqlIntegerType(Nullable: true))]);

    private static readonly Schema ValueSchema = new([new SchemaColumn("v", new SqlVarcharType(null, Nullable: true)), new SchemaColumn("n", new SqlBigintType(Nullable: false))]);

    /// <summary>A trace that moves to blocks reads as one that stays in its dictionary, within a step and after it: rows under a key
    /// in blocks.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public void InBlocks_RowsUnderAKey_AreTheSame(int freezeEntries) =>
        SameInBlocks(
            () => NestedSqlCodecs.RowBlocks(KeySchema, ValueSchema)!,
            (_, random) => random.Next(3) == 0 ? new StructuralRow(null, 1L) : new StructuralRow(Utf8String.Of("v" + random.Next(3)), (long)random.Next(2)),
            freezeEntries);

    [Fact]
    public void InBlocks_KeysAlone_AreTheSame() =>
        SameInBlocks(() => NestedSqlCodecs.KeyBlocks(KeySchema)!, (_, _) => default(NoValue), freezeEntries: 1);

    [Fact]
    public void InBlocks_KeysThatAreTheirOwnValues_AreTheSame() =>
        SameInBlocks(() => NestedSqlCodecs.OwnKeyBlocks(KeySchema)!, (key, _) => key, freezeEntries: 1);

    private static void SameInBlocks<TValue>(Func<ITimedBlocks<StructuralRow, TValue>> blocks, Func<StructuralRow, Random, TValue> value, int freezeEntries)
        where TValue : notnull
    {
        _ = ArrowSqlSnapshotCodecs.Instance; // blocks need what it lies in
        var (moved, stayed, writes) = (0, 0, 0);
        Gen.Int.Sample(
            seed =>
            {
                var random = new Random(seed);
                var limit = random.Next(12);
                using var small = TraceBlocksMode.UseLoops(limit);
                using var mode = TraceBlocksMode.Use(join: true, freezeEntries: freezeEntries, blockEntries: 4);
                var managed = new TimedTrace<StructuralRow, TValue>(ordered: true);
                var blocked = new TimedTrace<StructuralRow, TValue>(ordered: true, blocks());
                for (var step = 0; step < 8; step++)
                {
                    // Up to 800 updates in a step: a small write and a large one take different ways into the blocks.
                    var updates = random.Next(16) == 0 ? 800 : random.Next(10);
                    writes += blocked.InBlocks && updates >= 800 ? 1 : 0;
                    foreach (var iteration in Enumerable.Range(0, updates).Select(_ => random.Next(6) * 300).Order().ToList())
                    {
                        var key = new StructuralRow(random.Next(6) is 0 ? null : random.Next(updates > 10 ? 200 : 5));
                        if (random.Next(3) == 0)
                        {
                            Same(managed.Get(key), blocked.Get(key));
                        }

                        var (v, weight) = (value(key, random), new Z64(random.Next(-1, 3)));
                        managed.Add(key, v, iteration, weight);
                        blocked.Add(key, v, iteration, weight);
                        if (updates < 10 || random.Next(20) == 0)
                        {
                            Same(managed.Get(key), blocked.Get(key));
                        }
                    }

                    var before = blocked.InBlocks;
                    managed.Fold();
                    blocked.Fold();
                    Assert.Equal(before || managed.Count > limit, blocked.InBlocks);
                    Assert.True(blocked.Count >= managed.Count);
                    Assert.Equal(blocked.Count, blocked.Memory.Entries);
                    Assert.True(freezeEntries > 1 || blocked.Memory.ManagedEntries == (blocked.InBlocks ? 0 : blocked.Count));
                    Assert.Equal(Entries(managed), Entries(blocked));
                    for (var k = -1; k < 6; k++)
                    {
                        var key = new StructuralRow(k < 0 ? null : k);
                        Same(managed.Get(key), blocked.Get(key));
                    }

                    if (random.Next(4) == 0)
                    {
                        // Entries given back, in any order, are held in the dictionary until the next step ends.
                        blocked.Fold();
                        blocked.Restore(blocked.Entries().OrderBy(_ => random.Next()).ToList());
                        Assert.False(blocked.InBlocks);
                        Assert.Equal(Entries(managed), Entries(blocked));
                    }
                }

                _ = blocked.InBlocks ? Interlocked.Increment(ref moved) : Interlocked.Increment(ref stayed);
            },
            iter: 150,
            threads: 1);
        Assert.True(moved > 0 && stayed > 0 && writes > 0, $"{moved} in blocks, {stayed} not, {writes} large writes");

        static List<string> Entries(TimedTrace<StructuralRow, TValue> trace) =>
            [.. trace.Entries().Select(e => $"{e.Key} {e.Value} {e.Iteration} {e.Weight}").Order(StringComparer.Ordinal)];

        static void Same(ReadOnlySpan<TimedEntry<TValue>> expected, ReadOnlySpan<TimedEntry<TValue>> actual)
        {
            var held = actual.ToArray();
            Assert.Equal(held.OrderBy(e => e.Current).ThenBy(e => e.Iteration).Select(e => (e.Current, e.Iteration)), held.Select(e => (e.Current, e.Iteration)));
            Assert.Equal(
                expected.ToArray().Select(e => e.ToString()).Order(StringComparer.Ordinal), held.Select(e => e.ToString()).Order(StringComparer.Ordinal));
        }
    }
}
