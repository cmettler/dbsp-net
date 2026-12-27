// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Linear;
using DbspNet.Core.Operators.Stateful;

namespace DbspNet.Tests.Operators.Stateful;

/// <summary>
/// <see cref="AsofJoinOp{TKey,TLeft,TRight,TOut}"/> (docs/design-asof-join.md): hand cases for ties, deletes of
/// the winner, backfills, strictness at equal times, duplicates, NULL times and the residual, then every
/// comparison, join type and residual against a recomputation after every tick of random histories.
/// </summary>
public class AsofJoinOpTests
{
    private sealed record L(int K, long? T, int Id);

    private sealed record R(int K, long? T, int V);

    // The left row and the matched right row's (time, value), or NULLs when padded.
    private sealed record Out(int Id, long? Lt, long? Rt, int? V);

    // The right rows' order for ties: (K, T, V), NULL first.
    private sealed class ROrder : IComparer<R>
    {
        public static readonly ROrder Instance = new();

        public int Compare(R? x, R? y)
        {
            var c = x!.K.CompareTo(y!.K);
            if (c != 0)
            {
                return c;
            }

            c = Nullable.Compare(x.T, y.T);
            return c != 0 ? c : x.V.CompareTo(y.V);
        }
    }

    private sealed class LOrder : IComparer<L>
    {
        public static readonly LOrder Instance = new();

        public int Compare(L? x, L? y)
        {
            var c = x!.K.CompareTo(y!.K);
            if (c != 0)
            {
                return c;
            }

            c = Nullable.Compare(x.T, y.T);
            return c != 0 ? c : x.Id.CompareTo(y.Id);
        }
    }

    private sealed class Harness
    {
        public required RootCircuit Circuit { get; init; }

        public required InputHandle<ZSet<L, Z64>> Left { get; init; }

        public required InputHandle<ZSet<R, Z64>> Right { get; init; }

        public required OutputHandle<ZSet<Out, Z64>> Output { get; init; }

        public ZSet<Out, Z64> Step(IEnumerable<(L Row, long W)>? left = null, IEnumerable<(R Row, long W)>? right = null)
        {
            if (left is not null)
            {
                Left.Push(ZSetOf(left));
            }

            if (right is not null)
            {
                Right.Push(ZSetOf(right));
            }

            Circuit.Step();
            return Output.Current;
        }
    }

    private static ZSet<T, Z64> ZSetOf<T>(IEnumerable<(T Row, long W)> rows)
        where T : notnull
    {
        var b = new ZSetBuilder<T, Z64>();
        foreach (var (row, w) in rows)
        {
            b.Add(row, new Z64(w));
        }

        return b.Build();
    }

    private static Harness Build(
        AsofComparison cmp, bool left, Func<L, R, bool>? residual = null, IComparer<object>? timeOrder = null)
    {
        InputHandle<ZSet<L, Z64>>? li = null;
        InputHandle<ZSet<R, Z64>>? ri = null;
        OutputHandle<ZSet<Out, Z64>>? oh = null;
        var c = RootCircuit.Build(b =>
        {
            var (lh, ls) = b.ZSetInput<L, Z64>();
            var (rh, rs) = b.ZSetInput<R, Z64>();
            li = lh;
            ri = rh;
            var joined = b.AsofJoin(
                b.IndexBy(ls, l => l.K),
                b.IndexBy(rs, r => r.K),
                cmp,
                l => l.T,
                r => r.T,
                LOrder.Instance,
                ROrder.Instance,
                (_, l, r) => new Out(l.Id, l.T, r.T, r.V),
                left ? (_, l) => new Out(l.Id, l.T, null, null) : null,
                residual is null ? null : (_, l, r) => residual(l, r),
                timeOrder);
            oh = b.Output(joined);
        });
        return new Harness { Circuit = c, Left = li!, Right = ri!, Output = oh! };
    }

    [Fact]
    public void Ties_GoToTheGreatestRightRow_AndADeletedWinnerToTheNext()
    {
        var h = Build(AsofComparison.GreaterEqual, left: true);
        var o = h.Step(left: [(new L(1, 5, 1), 1)], right: [(new R(1, 5, 10), 1), (new R(1, 5, 30), 1), (new R(1, 5, 20), 1)]);
        Assert.Equal(new Z64(1), o.WeightOf(new Out(1, 5, 5, 30)));
        Assert.Equal(1, o.Count);

        o = h.Step(right: [(new R(1, 5, 30), -1)]);
        Assert.Equal(new Z64(-1), o.WeightOf(new Out(1, 5, 5, 30)));
        Assert.Equal(new Z64(1), o.WeightOf(new Out(1, 5, 5, 20)));
        Assert.Equal(2, o.Count);

        // A tie-mate below the winner changes nothing.
        o = h.Step(right: [(new R(1, 5, 10), -1)]);
        Assert.True(o.IsEmpty);
    }

    [Fact]
    public void ABackfill_RematchesOnlyTheRowsBeforeTheNextRightTime()
    {
        var h = Build(AsofComparison.GreaterEqual, left: true);
        h.Step(left: [(new L(1, 1, 1), 1), (new L(1, 3, 2), 1), (new L(1, 6, 3), 1), (new L(1, 9, 4), 1)], right: [(new R(1, 5, 50), 1)]);
        var o = h.Step(right: [(new R(1, 2, 20), 1)]);

        // Only the row at 3 is in [2, 5): it was padded and now matches 2.
        Assert.Equal(new Z64(-1), o.WeightOf(new Out(2, 3, null, null)));
        Assert.Equal(new Z64(1), o.WeightOf(new Out(2, 3, 2, 20)));
        Assert.Equal(2, o.Count);
    }

    [Theory]
    [InlineData(AsofComparison.GreaterEqual, 5L)]
    [InlineData(AsofComparison.Greater, 4L)]
    [InlineData(AsofComparison.LessEqual, 5L)]
    [InlineData(AsofComparison.Less, 6L)]
    public void EachComparison_PicksItsBestTime(AsofComparison cmp, long expected)
    {
        var h = Build(cmp, left: false);
        var o = h.Step(left: [(new L(1, 5, 1), 1)], right: [(new R(1, 4, 0), 1), (new R(1, 5, 0), 1), (new R(1, 6, 0), 1)]);
        Assert.Equal(new Z64(1), o.WeightOf(new Out(1, 5, expected, 0)));
        Assert.Equal(1, o.Count);
    }

    [Fact]
    public void ADuplicatedRightRow_CountsOnce_AndALeftRowKeepsItsWeight()
    {
        var h = Build(AsofComparison.GreaterEqual, left: true);
        var o = h.Step(left: [(new L(1, 5, 1), 3)], right: [(new R(1, 4, 7), 2)]);
        Assert.Equal(new Z64(3), o.WeightOf(new Out(1, 5, 4, 7)));

        // 2 → 1: still present, nothing changes; 1 → 0: the left row is padded.
        Assert.True(h.Step(right: [(new R(1, 4, 7), -1)]).IsEmpty);
        o = h.Step(right: [(new R(1, 4, 7), -1)]);
        Assert.Equal(new Z64(-3), o.WeightOf(new Out(1, 5, 4, 7)));
        Assert.Equal(new Z64(3), o.WeightOf(new Out(1, 5, null, null)));

        // A weight change of the left row is one row.
        o = h.Step(left: [(new L(1, 5, 1), -1)]);
        Assert.Equal(new Z64(-1), o.WeightOf(new Out(1, 5, null, null)));
        Assert.Equal(1, o.Count);
    }

    [Fact]
    public void ANullTime_NeverMatches()
    {
        var h = Build(AsofComparison.GreaterEqual, left: true);
        var o = h.Step(left: [(new L(1, null, 1), 1), (new L(1, 5, 2), 1)], right: [(new R(1, null, 9), 1)]);
        Assert.Equal(new Z64(1), o.WeightOf(new Out(1, null, null, null)));
        Assert.Equal(new Z64(1), o.WeightOf(new Out(2, 5, null, null)));
        o = h.Step(left: [(new L(1, null, 1), -1)]);
        Assert.Equal(new Z64(-1), o.WeightOf(new Out(1, null, null, null)));
    }

    [Fact]
    public void AResidual_FiltersTheCandidates_BeforeTheBestIsChosen()
    {
        var h = Build(AsofComparison.GreaterEqual, left: true, residual: (_, r) => r.V != 4);
        var o = h.Step(left: [(new L(1, 5, 1), 1)], right: [(new R(1, 2, 2), 1), (new R(1, 4, 4), 1)]);
        Assert.Equal(new Z64(1), o.WeightOf(new Out(1, 5, 2, 2)));
        Assert.Equal(1, o.Count);
    }

    [Fact]
    public void BothSidesOfAKeyChangingInOneTick_SettleOnTheNewState()
    {
        var h = Build(AsofComparison.Greater, left: true);
        h.Step(left: [(new L(1, 5, 1), 1), (new L(1, 8, 2), 1)], right: [(new R(1, 4, 4), 1)]);
        var o = h.Step(left: [(new L(1, 5, 1), -1), (new L(1, 6, 3), 1)], right: [(new R(1, 4, 4), -1), (new R(1, 5, 5), 1)]);
        Assert.Equal(new Z64(-1), o.WeightOf(new Out(1, 5, 4, 4)));
        Assert.Equal(new Z64(-1), o.WeightOf(new Out(2, 8, 4, 4)));
        Assert.Equal(new Z64(1), o.WeightOf(new Out(2, 8, 5, 5)));
        Assert.Equal(new Z64(1), o.WeightOf(new Out(3, 6, 5, 5)));
        Assert.Equal(4, o.Count);
    }

    [Fact]
    public void ManyRowsOfOneKey_SpanChunks()
    {
        var h = Build(AsofComparison.LessEqual, left: true);
        var rights = Enumerable.Range(0, 1500).Select(i => (new R(1, (long)(i * 2), i), 1L)).ToList();
        var lefts = Enumerable.Range(0, 1500).Select(i => (new L(1, (long)((i * 2) - 1), i), 1L)).ToList();
        h.Step(left: lefts, right: rights);

        // Delete every third right row, then check every left row against the recomputation.
        var deleted = rights.Where((_, i) => i % 3 == 0).Select(r => (r.Item1, -1L)).ToList();
        var integrated = new Dictionary<Out, long>();
        Accumulate(integrated, h.Output.Current);
        Accumulate(integrated, h.Step(right: deleted));
        var right = rights.Where((_, i) => i % 3 != 0).ToDictionary(r => r.Item1, r => r.Item2);
        var left = lefts.ToDictionary(l => l.Item1, l => l.Item2);
        Assert.Equal(Expected(left, right, AsofComparison.LessEqual, true, null), integrated);
    }

    [Theory]
    [InlineData(AsofComparison.GreaterEqual, false)]
    [InlineData(AsofComparison.Greater, false)]
    [InlineData(AsofComparison.LessEqual, false)]
    [InlineData(AsofComparison.Less, false)]
    [InlineData(AsofComparison.GreaterEqual, true)]
    [InlineData(AsofComparison.Greater, true)]
    [InlineData(AsofComparison.LessEqual, true)]
    [InlineData(AsofComparison.Less, true)]
    public void BlocksOfRightRows_DeletedAndInsertedInOneTick_EqualTheRecomputation(AsofComparison cmp, bool withResidual)
    {
        // Nested ranges (a block deleted), adjacent ones (a block inserted), and both in one tick, in a scrambled order.
        Func<L, R, bool>? residual = withResidual ? (l, r) => (l.Id + r.V) % 4 != 0 : null;
        var h = Build(cmp, left: true, residual);
        var left = new Dictionary<L, long>();
        var right = new Dictionary<R, long>();
        var integrated = new Dictionary<Out, long>();
        var lefts = Enumerable.Range(0, 60).Select(i => (new L(1, (long)((i * 3) + 1), i), 1L)).ToList();
        var rights = Enumerable.Range(0, 60).Where(i => i % 5 != 4).Select(i => (new R(1, (long)(i * 3), i), 1L)).ToList();
        lefts.ForEach(x => Add(left, x.Item1, 1));
        rights.ForEach(x => Add(right, x.Item1, 1));
        Accumulate(integrated, h.Step(lefts, rights));
        Assert.Equal(Expected(left, right, cmp, true, residual), integrated);

        var random = new Random(3);
        List<List<(R, long)>> ticks =
        [
            [.. rights.Where(x => x.Item1.T is >= 30 and < 120).Select(x => (x.Item1, -1L))],
            [.. rights.Where(x => x.Item1.T is >= 30 and < 120).Select(x => (x.Item1, 1L))],
            [
                .. rights.Where(x => x.Item1.T is >= 60 and < 150).Select(x => (x.Item1, -1L)),
                .. Enumerable.Range(0, 60).Where(i => i % 5 == 4).Select(i => (new R(1, (long)(i * 3), i), 1L)),
                .. Enumerable.Range(0, 20).Select(i => (new R(1, (long)((i * 9) + 2), 100 + i), 1L)),
            ],
        ];
        foreach (var tick in ticks)
        {
            var scrambled = tick.OrderBy(_ => random.Next()).ToList();
            scrambled.ForEach(x => Add(right, x.Item1, x.Item2));
            Accumulate(integrated, h.Step(right: scrambled));
            Assert.Equal(Expected(left, right, cmp, true, residual), integrated);
        }
    }

    [Fact]
    public void ABlockOfRightRowsDeleted_PassesEachLeftRowOnce()
    {
        // 200 consecutive right rows deleted in one tick: their ranges nest, all ending at the next present time.
        // Walking each one from its own start compared some 26,000 times; one sweep some 6,000.
        var comparisons = new CountingTimeOrder();
        var h = Build(AsofComparison.GreaterEqual, left: true, timeOrder: comparisons);
        var rights = Enumerable.Range(0, 400).Select(i => (new R(1, (long)(i * 2), i), 1L)).ToList();
        h.Step(left: Enumerable.Range(0, 400).Select(i => (new L(1, (long)((i * 2) + 1), i), 1L)).ToList(), right: rights);
        comparisons.Count = 0;
        var o = h.Step(right: rights.GetRange(100, 200).Select(x => (x.Item1, -1L)).ToList());
        Assert.Equal(400, o.Count);
        Assert.InRange(comparisons.Count, 1, 12_000);
    }

    [Fact]
    public void AResidual_TestsOnlyTheRowsThatChanged()
    {
        // A residual nothing passes: every left row is padded. One right row inserted in the middle is a new candidate
        // of the left rows after it, tested once each; matching each of them again scanned the right rows below it.
        var tests = 0;
        var h = Build(AsofComparison.GreaterEqual, left: true, residual: (l, _) =>
        {
            tests++;
            return l.Id < 0;
        });
        h.Step(
            left: Enumerable.Range(0, 200).Select(i => (new L(1, (long)((i * 3) + 1), i), 1L)).ToList(),
            right: Enumerable.Range(0, 200).Select(i => (new R(1, (long)(i * 3), i), 1L)).ToList());
        tests = 0;
        Assert.True(h.Step(right: [(new R(1, 302, 999), 1)]).IsEmpty);
        Assert.InRange(tests, 1, 200);

        // A residual that passes: deleting a right row rescans only the left rows it was the match of.
        h = Build(AsofComparison.GreaterEqual, left: true, residual: (l, r) =>
        {
            tests++;
            return (l.Id + r.V) % 2 == 0;
        });
        h.Step(
            left: Enumerable.Range(0, 200).Select(i => (new L(1, (long)((i * 3) + 1), i), 1L)).ToList(),
            right: Enumerable.Range(0, 200).Select(i => (new R(1, (long)(i * 3), i), 1L)).ToList());
        tests = 0;
        var o = h.Step(right: [(new R(1, 300, 100), -1)]);
        Assert.Equal(new Z64(-1), o.WeightOf(new Out(100, 301, 300, 100)));
        Assert.Equal(new Z64(1), o.WeightOf(new Out(100, 301, 294, 98)));
        Assert.Equal(2, o.Count);
        Assert.InRange(tests, 1, 10);
    }

    private sealed class CountingTimeOrder : IComparer<object>
    {
        public int Count { get; set; }

        public int Compare(object? x, object? y)
        {
            Count++;
            return ((long)x!).CompareTo((long)y!);
        }
    }

    [Theory]
    [InlineData(AsofComparison.GreaterEqual, true, false)]
    [InlineData(AsofComparison.Greater, false, false)]
    [InlineData(AsofComparison.LessEqual, true, false)]
    [InlineData(AsofComparison.Less, false, false)]
    [InlineData(AsofComparison.GreaterEqual, false, true)]
    [InlineData(AsofComparison.Greater, true, true)]
    [InlineData(AsofComparison.LessEqual, false, true)]
    [InlineData(AsofComparison.Less, true, true)]
    public void RandomHistories_EqualTheRecomputationAfterEveryTick(AsofComparison cmp, bool leftJoin, bool withResidual)
    {
        Func<L, R, bool>? residual = withResidual ? (l, r) => (l.Id + r.V) % 3 != 0 : null;

        // A change: which side, key 0-1, time NULL or 0-5, id or value 0-3, and a weight.
        var genChange = Gen.Select(Gen.Bool, Gen.Int[0, 1], Gen.Int[-1, 5], Gen.Int[0, 3], Gen.OneOfConst(1, 1, 1, -1, 2));
        genChange.Array[0, 6].Array[1, 8].Sample(ticks =>
        {
            var h = Build(cmp, leftJoin, residual);
            var left = new Dictionary<L, long>();
            var right = new Dictionary<R, long>();
            var integrated = new Dictionary<Out, long>();
            foreach (var tick in ticks)
            {
                var dl = new List<(L, long)>();
                var dr = new List<(R, long)>();
                foreach (var (isLeft, k, t, x, w) in tick)
                {
                    long? time = t < 0 ? null : t;
                    if (isLeft)
                    {
                        var row = new L(k, time, x);
                        dl.Add((row, w));
                        Add(left, row, w);
                    }
                    else
                    {
                        var row = new R(k, time, x);
                        dr.Add((row, w));
                        Add(right, row, w);
                    }
                }

                Accumulate(integrated, h.Step(dl, dr));
                Assert.Equal(Expected(left, right, cmp, leftJoin, residual), integrated);
            }
        }, iter: 300);
    }

    private static void Add<T>(Dictionary<T, long> bag, T row, long w)
        where T : notnull
    {
        var n = bag.GetValueOrDefault(row) + w;
        if (n == 0)
        {
            bag.Remove(row);
        }
        else
        {
            bag[row] = n;
        }
    }

    private static void Accumulate(Dictionary<Out, long> into, ZSet<Out, Z64> delta)
    {
        foreach (var (row, w) in delta)
        {
            Add(into, row, w.Value);
        }
    }

    // The ASOF join recomputed: each left row with its best candidate, ties to the greatest right row.
    private static Dictionary<Out, long> Expected(
        Dictionary<L, long> left, Dictionary<R, long> right, AsofComparison cmp, bool leftJoin, Func<L, R, bool>? residual)
    {
        var result = new Dictionary<Out, long>();
        foreach (var (l, w) in left)
        {
            R? best = null;
            if (l.T is { } lt)
            {
                foreach (var (r, rw) in right)
                {
                    if (rw <= 0 || r.K != l.K || r.T is not { } rt || !Admits(cmp, lt, rt) || (residual is not null && !residual(l, r)))
                    {
                        continue;
                    }

                    if (best is null || Better(cmp, rt, best.T!.Value) || (rt == best.T && ROrder.Instance.Compare(r, best) > 0))
                    {
                        best = r;
                    }
                }
            }

            if (best is not null)
            {
                Add(result, new Out(l.Id, l.T, best.T, best.V), w);
            }
            else if (leftJoin)
            {
                Add(result, new Out(l.Id, l.T, null, null), w);
            }
        }

        return result;
    }

    private static bool Admits(AsofComparison cmp, long lt, long rt) => cmp switch
    {
        AsofComparison.GreaterEqual => lt >= rt,
        AsofComparison.Greater => lt > rt,
        AsofComparison.LessEqual => lt <= rt,
        _ => lt < rt,
    };

    private static bool Better(AsofComparison cmp, long candidate, long best) =>
        cmp is AsofComparison.GreaterEqual or AsofComparison.Greater ? candidate > best : candidate < best;
}

/// <summary><see cref="OrderedRun{T}"/> against a sorted list: random inserts and removals across chunk splits.</summary>
public class OrderedRunTests
{
    private readonly struct At(int value) : IRunProbe<int>
    {
        public int Compare(int item) => item.CompareTo(value);
    }

    [Fact]
    public void RandomChanges_KeepTheOrder_AndTheBoundsAgreeWithASortedList()
    {
        var random = new Random(7);
        var run = new OrderedRun<int>();
        var list = new List<int>();
        for (var i = 0; i < 6000; i++)
        {
            var v = random.Next(3000);
            if (random.Next(3) == 0 && list.Count > 0)
            {
                var victim = list[random.Next(list.Count)];
                list.Remove(victim);
                run.RemoveAt(run.LowerBound(new At(victim)));
            }
            else
            {
                var p = run.UpperBound(new At(v));
                run.InsertAt(p, v);
                var at = list.BinarySearch(v);
                at = at < 0 ? ~at : at;
                while (at < list.Count && list[at] == v)
                {
                    at++;
                }

                list.Insert(at, v);
            }

            if (i % 500 == 0)
            {
                Check(run, list, random.Next(3000));
            }
        }

        Assert.True(list.Count > OrderedRun<int>.MaxChunk);
        Check(run, list, 1500);
    }

    private static void Check(OrderedRun<int> run, List<int> list, int probe)
    {
        Assert.Equal(list, run.Items().ToList());
        Assert.Equal(list.Count, run.Count);

        // The lower bound and the item before it, walked back from the upper bound.
        var lower = run.LowerBound(new At(probe));
        var expectedLower = list.FindIndex(x => x >= probe);
        Assert.Equal(expectedLower < 0, run.IsEnd(lower));
        if (expectedLower >= 0)
        {
            Assert.Equal(list[expectedLower], run.At(lower));
        }

        var upper = run.UpperBound(new At(probe));
        var expectedFloor = list.FindLastIndex(x => x <= probe);
        Assert.Equal(expectedFloor >= 0, run.TryPrevious(ref upper));
        if (expectedFloor >= 0)
        {
            Assert.Equal(list[expectedFloor], run.At(upper));
        }

        // A forward walk from the start visits every item.
        var p = run.Start;
        var n = 0;
        for (; !run.IsEnd(p); run.Next(ref p))
        {
            Assert.Equal(list[n++], run.At(p));
        }

        Assert.Equal(list.Count, n);
    }
}
