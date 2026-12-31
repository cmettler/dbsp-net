// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Trampoline;

namespace DbspNet.Tests.Operators;

/// <summary>One pass over a stream for several readers (docs/design-trampoline.md, One lookup for all branches).</summary>
public class DispatchOpTests
{
    /// <summary>Each reader gets what a filter by its numbers and a step of its own would give it, in every tick.</summary>
    [Fact]
    public void EachReader_HasItsRows()
    {
        // A row's number is its tenth, but for 9, which is none. A step gives the last digit, and nothing for some.
        static string? Step(int reader, long number, int row) => (row + reader) % 7 == 0 ? null : $"{number}:{row % 10 / 2}";
        var arms = Gen.Int[0, 5].HashSet[0, 4].Array[1, 4];
        var ticks = Gen.Select(Gen.Int[0, 99], Gen.Int[-2, 2]).Array[0, 40].Array[1, 4];
        Gen.Select(arms, ticks).Sample((readers, all) =>
        {
            var input = new Stream<ZSet<int, Z64>>(ZSet<int, Z64>.Empty);
            var looked = 0;
            var op = new DispatchOp<int, string>(input, row =>
            {
                looked++;
                return row / 10 == 9 ? null : row / 10;
            });
            var outputs = readers.Select((numbers, r) => op.Read(numbers.Select(n => ((long)n, (Func<int, string?>)(row => Step(r, n, row)))))).ToArray();
            foreach (var tick in all)
            {
                var rows = Sum(tick.Select(e => (e.Item1, (long)e.Item2)));
                input.SetCurrent(rows);
                looked = 0;
                op.Step();
                Assert.Equal(rows.Count, looked);
                foreach (var (r, numbers) in readers.Index())
                {
                    Assert.Equal(
                        Sum(rows.Where(e => numbers.Contains(e.Key / 10) && Step(r, e.Key / 10, e.Key) is not null).Select(e => (Step(r, e.Key / 10, e.Key)!, e.Value.Value))),
                        outputs[r].Current);
                }
            }
        });
    }

    /// <summary>Ways for all rows and for those with a number, in the order in which they were added.</summary>
    [Fact]
    public void Ways_AreThoseOfTheNumber_AndOfAll()
    {
        var ways = new RowWays();
        Assert.Empty(ways.Of(1));
        ways.Add(0, 1);
        ways.Add(1, null);
        ways.Add(2, 2);
        ways.Add(3, 1);
        ways.Add(4, null);
        Assert.Equal([0, 1, 3, 4], ways.Of(1));
        Assert.Equal([1, 2, 4], ways.Of(2));
        Assert.Equal([1, 4], ways.Of(3));
        Assert.Equal([1, 4], ways.Of(null));
    }

    private static ZSet<T, Z64> Sum<T>(IEnumerable<(T Value, long Weight)> of)
        where T : notnull
    {
        var builder = new ZSetBuilder<T, Z64>();
        foreach (var (value, weight) in of)
        {
            builder.Add(value, new Z64(weight));
        }

        return builder.Build();
    }
}
