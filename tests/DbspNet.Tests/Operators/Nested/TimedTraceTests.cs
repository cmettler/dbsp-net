// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Operators.Nested;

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
                        var held = trace.Get(key) ?? [];
                        longest = Math.Max(longest, held.Count);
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
                        var held = either.Get(key);
                        Assert.Equal(sums.Any(s => s.Key.Key == key && s.Value != 0), held is not null);
                        Assert.DoesNotContain(held ?? [], e => e.Current);
                        Assert.Equal((held ?? []).Select(e => e.Iteration).Order(), (held ?? []).Select(e => e.Iteration));
                    }
                }
            },
            iter: 300,
            threads: 1);
        Assert.True(updates < 60 || longest > 2 * TimedTrace<int, int>.Short);
    }
}
