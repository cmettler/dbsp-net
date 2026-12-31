// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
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

    /// <summary>A value whose hash code few others have to itself.</summary>
    private readonly record struct Shared(int Number, int Codes)
    {
        public override int GetHashCode() => Number % Codes;
    }

    /// <summary>A long history takes in each step's updates where they belong: some add to an earlier one, some take one out, some are
    /// new, one or many of them, at one iteration or over all of them, and values with one hash code stay apart.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, true)]
    [InlineData(40, false)]
    [InlineData(1_000_000, true)]
    public void ALongHistory_TakesInWhatAStepBrings(int codes, bool ordered)
    {
        int put = 0, takenOut = 0, changed = 0, both = 0;
        Gen.Int.Sample(
            seed =>
            {
                var random = new Random(seed);
                var trace = new TimedTrace<int, Shared>(ordered);
                var sums = new Dictionary<(int Iteration, int Number), long>();
                var (iterations, numbers) = (random.Next(1, 12), random.Next(5, 90));
                for (var step = 0; step < 12; step++)
                {
                    var before = sums.Where(s => s.Value != 0).ToDictionary();
                    var updates = random.Next(3) == 0 ? random.Next(1, 200) : random.Next(1, 4);
                    foreach (var iteration in Enumerable.Range(0, updates).Select(_ => random.Next(iterations)).Order())
                    {
                        // Half of them undo an update that is there.
                        var there = sums.Where(s => s.Value != 0 && s.Key.Iteration == iteration).ToList();
                        var (number, weight) = there.Count > 0 && random.Next(2) == 0
                            ? there[random.Next(there.Count)] is var one ? (one.Key.Number, -one.Value) : default
                            : (random.Next(numbers), random.Next(-1, 3));
                        trace.Add(7, new Shared(number, codes), iteration, new Z64(weight));
                        sums[(iteration, number)] = sums.GetValueOrDefault((iteration, number)) + weight;
                    }

                    trace.Fold();
                    var held = trace.Get(7).ToArray();
                    var expected = sums.Where(s => s.Value != 0).ToDictionary();
                    Assert.Equal(
                        expected.Select(s => (s.Key.Iteration, s.Key.Number, s.Value)).Order(),
                        held.Select(e => (e.Iteration, e.Value.Number, e.Weight.Value)).Order());
                    Assert.Equal(expected.Count, trace.Count);
                    Assert.DoesNotContain(held, e => e.Current);
                    if (ordered || held.Length > TimedTrace<int, Shared>.Short)
                    {
                        Assert.Equal(held.Select(e => e.Iteration).Order(), held.Select(e => e.Iteration));
                    }

                    if (before.Count > TimedTrace<int, Shared>.Short)
                    {
                        var (news, gone) = (expected.Keys.Except(before.Keys).Count(), before.Keys.Except(expected.Keys).Count());
                        put += news > 0 ? 1 : 0;
                        takenOut += gone > 0 ? 1 : 0;
                        both += news > 0 && gone > 0 ? 1 : 0;
                        changed += before.Any(b => expected.TryGetValue(b.Key, out var w) && w != b.Value) ? 1 : 0;
                    }
                }
            },
            iter: 300,
            threads: 1);
        Assert.True(Math.Min(Math.Min(put, takenOut), Math.Min(changed, both)) > 100, $"{put} {takenOut} {changed} {both}");
    }

    /// <summary>What a step does not change keeps its order, new updates come behind those of their iteration.</summary>
    [Fact]
    public void ALongHistory_KeepsTheOrderItsUpdatesCameIn()
    {
        var trace = new TimedTrace<int, string>(ordered: true);
        for (var i = 0; i < 60; i++)
        {
            trace.Add(1, "v" + i, i / 20, new Z64(1));
        }

        trace.Fold();
        Assert.Equal(Enumerable.Range(0, 60).Select(i => "v" + i), Values());

        trace.Add(1, "v3", 0, new Z64(-1));
        trace.Add(1, "v9", 0, new Z64(1));
        trace.Add(1, "first", 1, new Z64(1));
        trace.Add(1, "second", 1, new Z64(1));
        trace.Add(1, "v45", 2, new Z64(-1));
        trace.Fold();
        string[] expected = [.. Enumerable.Range(0, 40).Where(i => i != 3).Select(i => "v" + i), "first", "second", .. Enumerable.Range(40, 20).Where(i => i != 45).Select(i => "v" + i)];
        Assert.Equal(expected, Values());
        Assert.Equal(2, trace.Get(1)[8].Weight.Value);

        IEnumerable<string> Values() => trace.Get(1).ToArray().Select(e => e.Value);
    }

    /// <summary>Few updates are put into the history and many are added up with all of it: either way what was there stays in its order,
    /// and new ones come behind those of their iteration in the order they were made. So does a trace restored from a saved one, which
    /// goes on with the same steps.</summary>
    [Theory]
    [InlineData(0, 30, true)]
    [InlineData(5, 30, true)]
    [InlineData(8, 30, false)]
    [InlineData(5, 3_000, true)]
    [InlineData(300, 32, false)]
    [InlineData(300, 33, true)]
    [InlineData(20_000, 78, true)]
    [InlineData(20_000, 79, false)]
    [InlineData(20_000, 20_000, true)]
    public void AStepOfAnySize_KeepsTheOrder(int before, int updates, bool ordered)
    {
        // The earlier ones lie at later iterations too, so that the new ones go between them.
        const int Iterations = 7;
        var random = new Random(before + updates);
        var (trace, restored) = (new TimedTrace<int, Shared>(ordered), new TimedTrace<int, Shared>(ordered));
        var model = new List<(int Iteration, int Number, long Weight)>();
        var next = 0;
        Step(before, trace);
        for (var step = 0; step < 4; step++)
        {
            restored.Restore(trace.Entries());
            Assert.Equal(Held(trace), Held(restored));
            Step(updates, trace, restored);
            Assert.Equal(model, Held(trace));
            Assert.Equal(model, Held(restored));
        }

        void Step(int count, params TimedTrace<int, Shared>[] traces)
        {
            // A third takes out one that is there or adds to it, the others are new; none is met twice.
            var there = model.Count == 0 ? [] : Enumerable.Range(0, count / 3).Select(_ => random.Next(model.Count)).Distinct().ToList();
            var step = there.Select(at => (model[at].Iteration, model[at].Number, Weight: random.Next(2) == 0 ? -model[at].Weight : 2L))
                .Concat(Enumerable.Range(0, count - there.Count).Select(_ => (Iteration: random.Next(Iterations), Number: next++, Weight: 1L)))
                .OrderBy(u => u.Iteration)
                .ToList();
            foreach (var (iteration, number, weight) in step)
            {
                foreach (var one in traces)
                {
                    one.Add(1, new Shared(number, 1_000_000), iteration, new Z64(weight));
                }
            }

            foreach (var one in traces)
            {
                one.Fold();
            }

            var added = step.ToDictionary(u => u.Number, u => u.Weight);
            model = [.. model.Select(e => e with { Weight = e.Weight + (added.Remove(e.Number, out var w) ? w : 0) }).Where(e => e.Weight != 0)
                .Concat(step.Where(u => added.ContainsKey(u.Number)))];
            if (ordered || model.Count > TimedTrace<int, Shared>.Short)
            {
                model = [.. model.OrderBy(e => e.Iteration)];
            }
        }

        static List<(int Iteration, int Number, long Weight)> Held(TimedTrace<int, Shared> trace) =>
            [.. trace.Get(1).ToArray().Select(e => (e.Iteration, e.Value.Number, e.Weight.Value))];
    }

    /// <summary>One update more does not add up a long history again: that would take memory for all of it.</summary>
    [Fact]
    public void ASmallStep_IsPutIntoALongHistory()
    {
        var trace = new TimedTrace<int, Shared>(ordered: true);
        for (var i = 0; i < 20_000; i++)
        {
            trace.Add(1, new Shared(i, 1_000_000), 3, new Z64(1));
        }

        trace.Fold();
        trace.Add(1, new Shared(5, 1_000_000), 3, new Z64(-1));
        var before = GC.GetAllocatedBytesForCurrentThread();
        trace.Fold();
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 10_000);
        Assert.Equal(19_999, trace.Get(1).Length);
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

    /// <summary>In blocks a key's earlier updates are read when the step asks for them, once, and not for a key that only gets
    /// updates: those of a large key would cost each step its whole history.</summary>
    [Fact]
    public void InBlocks_AKeyIsReadWhenItIsAskedFor()
    {
        using var small = TraceBlocksMode.UseLoops(0);
        var blocks = new Held();
        var trace = new TimedTrace<int, object>(ordered: true, blocks);
        trace.Add(1, "a", 3, new Z64(1));
        trace.Fold();
        Assert.True(trace.InBlocks);

        trace.Add(1, "b", 2, new Z64(1));
        trace.Add(1, "c", 4, new Z64(1));
        Assert.Empty(blocks.Asked);
        Assert.Equal(["a", "b", "c"], trace.Get(1).ToArray().Select(e => (string)e.Value));
        trace.Add(1, "d", 5, new Z64(1));
        Assert.Equal(["a", "b", "c", "d"], trace.Get(1).ToArray().Select(e => (string)e.Value));
        Assert.Equal([1], blocks.Asked);
        trace.Fold();
        Assert.Equal(["a", "b", "c", "d"], blocks.Entries.Select(e => (string)e.Value));

        // The next step reads it again.
        Assert.Equal(["b", "a", "c", "d"], trace.Get(1).ToArray().Select(e => (string)e.Value));
        Assert.Equal([1, 1], blocks.Asked);
        trace.Add(1, "e", 1, new Z64(1));
        trace.Fold();
        Assert.Equal(["a", "b", "c", "d", "e"], blocks.Entries.Select(e => (string)e.Value));
    }

    /// <summary>What a step read of the blocks is gone at its end, whatever it was.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(5_000)]
    public void InBlocks_WhatAStepRead_IsNotKept(int updates)
    {
        using var small = TraceBlocksMode.UseLoops(0);
        var blocks = new Held { Fresh = true };
        var trace = new TimedTrace<int, object>(ordered: true, blocks);
        for (var i = 0; i < updates; i++)
        {
            trace.Add(1, i, i % 7, new Z64(1));
        }

        trace.Fold();
        var read = Read(trace, updates);
        trace.Fold();
        GC.Collect();
        Assert.False(read.IsAlive);

        // Nor is the list it was read into, if it was large: it would be as large from then on.
        Assert.Equal(updates, trace.Get(1).Length);
        Assert.InRange(blocks.Room, 0, 1_000);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference Read(TimedTrace<int, object> trace, int updates)
        {
            var held = trace.Get(1);
            Assert.Equal(updates, held.Length);
            return new WeakReference(held[updates / 2].Value);
        }
    }

    /// <summary>A sum is exact: it fails if it fits no weight, not if a part of it does not, in whatever order the parts came.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 20)]
    [InlineData(true, 20)]
    [InlineData(false, 20, 100)]
    public void ASumPastALong_FailsOnlyIfItIsAskedFor(bool inBlocks, int others, int more = 0)
    {
        using var small = TraceBlocksMode.UseLoops(inBlocks ? 0 : int.MaxValue);
        var trace = new TimedTrace<int, object>(ordered: true, new Held());
        for (var i = 0; i < others; i++)
        {
            trace.Add(1, "other " + i, 0, new Z64(1));
        }

        trace.Add(1, "a", 0, new Z64(long.MaxValue));
        trace.Add(1, "a", 0, new Z64(1));
        trace.Add(1, "a", 0, new Z64(-1));
        trace.Fold();
        Assert.Equal(inBlocks, trace.InBlocks);
        Assert.Equal(long.MaxValue, Weight());
        trace.Fold();

        trace.Add(1, "a", 0, new Z64(1));
        for (var i = 0; i < more; i++)
        {
            trace.Add(1, "one more " + i, 0, new Z64(1));
        }

        if (!inBlocks)
        {
            Assert.Throws<OverflowException>(trace.Fold);
            return;
        }

        // Nothing has asked for the sum, and it fits again before something does.
        trace.Fold();
        Assert.Throws<OverflowException>(() => trace.Get(1).Length);
        trace = new TimedTrace<int, object>(ordered: true, new Held());
        trace.Add(1, "a", 0, new Z64(long.MaxValue));
        trace.Fold();
        trace.Add(1, "a", 0, new Z64(5));
        trace.Fold();
        trace.Add(1, "a", 0, new Z64(-7));
        trace.Fold();
        Assert.Equal(long.MaxValue - 2, Weight());

        long Weight() => trace.Get(1).ToArray().Single(e => e.Value is "a").Weight.Value;
    }

    /// <summary>So does the sum of updates that are new to a long history, whether they are put into it or added up with it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void ANewSumPastALong_Fails(int more)
    {
        Assert.Equal(long.MaxValue, Folded(long.MaxValue, 1, -1));
        Assert.Throws<OverflowException>(() => Folded(long.MaxValue, 1));

        long Folded(params long[] weights)
        {
            var trace = new TimedTrace<int, string>(ordered: true);
            for (var i = 0; i < 20; i++)
            {
                trace.Add(1, "there " + i, 0, new Z64(1));
            }

            trace.Fold();
            foreach (var weight in weights)
            {
                trace.Add(1, "new", 0, new Z64(weight));
            }

            for (var i = 0; i < more; i++)
            {
                trace.Add(1, "one more " + i, 0, new Z64(1));
            }

            trace.Fold();
            return trace.Get(1).ToArray().Single(e => e.Value == "new").Weight.Value;
        }
    }

    /// <summary>Blocks that hold what is written to them in a list.</summary>
    private sealed class Held : ITimedBlocks<int, object>
    {
        /// <summary>Each read gives objects of its own, as decoding does.</summary>
        public bool Fresh { get; init; }

        public List<int> Asked { get; } = [];

        /// <summary>The room of the list the last read was given.</summary>
        public int Room { get; private set; }

        public List<NestedTimedEntry<int, object>> Entries { get; } = [];

        long ITimedBlocks<int, object>.Entries => Entries.Count;

        public MemoryEstimate Memory => default;

        public void Read(int key, List<TimedEntry<object>> into)
        {
            Asked.Add(key);
            Room = into.Capacity;
            into.AddRange(Entries.Where(e => e.Key == key).Select(e => new TimedEntry<object>(Fresh ? (object)(e.Value + "!") : e.Value, e.Iteration, current: false, e.Weight)));
        }

        public void Write(IReadOnlyList<NestedTimedEntry<int, object>> entries) => Entries.AddRange(entries);

        public List<NestedTimedEntry<int, object>> All() => Entries;

        public void Clear() => Entries.Clear();

        public ValueTask SaveAsync(IBlockedTraceCodec codec, ISnapshotWriter writer, string fileName, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask LoadAsync(IBlockedTraceCodec codec, ISnapshotReader reader, string fileName, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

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
                expected.ToArray().Select(Text).Order(StringComparer.Ordinal), held.Select(Text).Order(StringComparer.Ordinal));

            static string Text(TimedEntry<TValue> e) => $"{e.Value} {e.Iteration} {e.Current} {e.Weight}";
        }
    }
}
