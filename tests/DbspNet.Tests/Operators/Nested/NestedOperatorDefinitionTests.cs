// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Nested;
using DbspNet.Core.Operators.Stateful.Aggregators;

namespace DbspNet.Tests.Operators.Nested;

/// <summary>
/// Each stateful operator of a nested scope against its definition, the way Feldera tests its
/// nested operators (<c>operator/dynamic/distinct.rs:1790-1940</c>): random values <c>v(t, i)</c>
/// over a few outer steps and iterations are fed as their changes in both dimensions; at every
/// <c>(t, i)</c> the operator's change must equal the two-dimensional difference of the operator
/// applied to the values, <c>op(v(t, i)) − op(v(t, i − 1)) − op(v(t − 1, i)) + op(v(t − 1, i − 1))</c>.
/// </summary>
public class NestedOperatorDefinitionTests
{
    private const int Steps = 5;
    private const int Iterations = 6;

    private static readonly Gen<int> Seeds = Gen.Int;

    [Fact]
    public void Distinct_EqualsItsDefinition() =>
        Check1<int, int>(
            (scope, input) => scope.Distinct(input),
            v => v.Where(kv => kv.Value > 0).ToDictionary(kv => kv.Key, _ => 1L),
            rng => rng.Next(4));

    [Fact]
    public void Join_EqualsItsDefinition() =>
        Check2<(int K, int V), (int K, int V), (int, int, int)>(
            (scope, a, b) => scope.Join(a, b, l => l.K, r => r.K, (l, r) => (l.K, l.V, r.V)),
            (va, vb) =>
            {
                var result = new Dictionary<(int, int, int), long>();
                foreach (var (l, wl) in va)
                {
                    foreach (var (r, wr) in vb)
                    {
                        if (l.K == r.K)
                        {
                            Add(result, (l.K, l.V, r.V), wl * wr);
                        }
                    }
                }

                return result;
            },
            rng => (rng.Next(2), rng.Next(3)));

    /// <summary>The same where a row may have no key, and where most pairs give a row that another gave (<see cref="RowCells"/>),
    /// a cell of which may be NULL.</summary>
    [Fact]
    public void Join_OfRowsWithoutAKey_IntoRowsMadeOnce_EqualsItsDefinition()
    {
        static object? Cell(int l, int r) => l + r == 0 ? null : (l + r) % 2;
        static string? Key(int k) => k == 2 ? null : k.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Check2<(int K, int V), (int K, int V), StructuralRow>(
            (scope, a, b) =>
            {
                var cells = new object?[2];
                return scope.Join<string, (int K, int V), (int K, int V), StructuralRow>(a, b, l => Key(l.K), r => Key(r.K), (l, r, wl, wr, changes) =>
                {
                    (cells[0], cells[1]) = (Cell(l.V, r.V), 7);
                    changes.AddProduct(cells, wl, wr);
                });
            },
            (va, vb) =>
            {
                var result = new Dictionary<StructuralRow, long>();
                foreach (var (l, wl) in va)
                {
                    foreach (var (r, wr) in vb)
                    {
                        if (l.K == r.K && l.K != 2)
                        {
                            Add(result, new StructuralRow(Cell(l.V, r.V), 7), wl * wr);
                        }
                    }
                }

                return result;
            },
            rng => (rng.Next(3), rng.Next(3)));
    }

    [Fact]
    public void AggregateMin_EqualsItsDefinition() =>
        Check1<(int K, int V), (int, int)>(
            (scope, input) => scope.Aggregate(input, r => r.K, r => r.V, MinMaxAggregator<int>.Min(), (k, m) => (k, m)),
            v => Grouped(v, values => values.Min()),
            rng => (rng.Next(2), rng.Next(4)));

    [Fact]
    public void AggregateSum_EqualsItsDefinition() =>
        Check1<(int K, int V), (int, int)>(
            (scope, input) => scope.Aggregate(input, r => r.K, r => r.V, new SumAggregator<int>(), (k, s) => (k, s)),
            v => Grouped(v, values => values.Sum()),
            rng => (rng.Next(2), rng.Next(4)));

    [Fact]
    public void AntiJoin_EqualsItsDefinition() =>
        Check2<(int K, int V), (int K, int V), (int K, int V)>(
            (scope, a, b) => scope.AntiJoin(a, b, l => l.K, r => r.K),
            (va, vb) =>
            {
                var present = vb.GroupBy(kv => kv.Key.K).Where(g => g.Sum(kv => kv.Value) > 0).Select(g => g.Key).ToHashSet();
                return va.Where(kv => !present.Contains(kv.Key.K)).ToDictionary(kv => kv.Key, kv => kv.Value);
            },
            rng => (rng.Next(3), rng.Next(2)));

    /// <summary>
    /// Two changes of the left at iterations 0 and 1 of one step each meet a right row of an
    /// earlier step at iteration 3: both pairs land on iteration 3, and both must come out there
    /// (computed ahead, they add up; Feldera's commit 7c164303d fixed their replacing each other).
    /// </summary>
    [Fact]
    public void Join_PairsComputedAheadForOneIteration_AddUp()
    {
        NestedSource<(int K, int V)>? a = null, b = null;
        var seen = new Dictionary<int, ZSet<(int, int, int), Z64>>();
        var circuit = RootCircuit.Build(builder => builder.Nested(scope =>
        {
            a = scope.Source<(int K, int V)>();
            b = scope.Source<(int K, int V)>();
            var joined = scope.Join(a.Stream, b.Stream, l => l.K, r => r.K, (l, r) => (l.K, l.V, r.V));
            scope.Inspect(joined, (i, z) => seen[i] = z);
            return 0;
        }));

        // Step 0: the right row (0, 9) appears at iteration 3.
        b!.Schedule(new Dictionary<int, ZSet<(int K, int V), Z64>> { [3] = ZSet.Singleton((0, 9), Z64.One) });
        a!.Schedule(new Dictionary<int, ZSet<(int K, int V), Z64>>());
        circuit.Step();

        // Step 1: left rows (0, 1) at iteration 0 and (0, 2) at iteration 1.
        seen.Clear();
        a.Schedule(new Dictionary<int, ZSet<(int K, int V), Z64>>
        {
            [0] = ZSet.Singleton((0, 1), Z64.One),
            [1] = ZSet.Singleton((0, 2), Z64.One),
        });
        b.Schedule(new Dictionary<int, ZSet<(int K, int V), Z64>>());
        circuit.Step();

        Assert.True(seen.TryGetValue(3, out var at3));
        Assert.Equal(Z64.One, at3.WeightOf((0, 1, 9)));
        Assert.Equal(Z64.One, at3.WeightOf((0, 2, 9)));
        Assert.Equal(2, at3.Count);
        Assert.All(seen.Where(kv => kv.Key != 3), kv => Assert.True(kv.Value.IsEmpty));
    }

    private static Dictionary<(int, int), long> Grouped(Dictionary<(int K, int V), long> v, Func<IEnumerable<int>, int> aggregate)
    {
        var result = new Dictionary<(int, int), long>();
        foreach (var group in v.Where(kv => kv.Value != 0).GroupBy(kv => kv.Key.K))
        {
            var values = group.SelectMany(kv => Enumerable.Repeat(kv.Key.V, (int)kv.Value)).ToList();
            if (values.Count > 0)
            {
                Add(result, (group.Key, aggregate(values)), 1);
            }
        }

        return result;
    }

    private static void Check1<TIn, TOut>(
        Func<NestedScope, NestedStream<TIn>, NestedStream<TOut>> wire,
        Func<Dictionary<TIn, long>, Dictionary<TOut, long>> op,
        Func<Random, TIn> row)
        where TIn : notnull
        where TOut : notnull =>
        Seeds.Sample(seed =>
        {
            var rng = new Random(seed);
            var values = Grid(rng, row);
            NestedSource<TIn>? source = null;
            var run = Run<TOut>(scope =>
            {
                source = scope.Source<TIn>();
                return wire(scope, source.Stream);
            }, t => source!.Schedule(Changes(values, t)));
            return Matches(run, (t, i) => op(values[t][i]));
        }, iter: 2000);

    private static void Check2<TA, TB, TOut>(
        Func<NestedScope, NestedStream<TA>, NestedStream<TB>, NestedStream<TOut>> wire,
        Func<Dictionary<TA, long>, Dictionary<TB, long>, Dictionary<TOut, long>> op,
        Func<Random, (int, int)> row)
        where TA : notnull
        where TB : notnull
        where TOut : notnull =>
        Seeds.Sample(seed =>
        {
            var rng = new Random(seed);
            var va = Grid(rng, r => Cast<TA>(row(r)));
            var vb = Grid(rng, r => Cast<TB>(row(r)));
            NestedSource<TA>? a = null;
            NestedSource<TB>? b = null;
            var run = Run<TOut>(scope =>
            {
                a = scope.Source<TA>();
                b = scope.Source<TB>();
                return wire(scope, a.Stream, b.Stream);
            }, t =>
            {
                a!.Schedule(Changes(va, t));
                b!.Schedule(Changes(vb, t));
            });
            return Matches(run, (t, i) => op(va[t][i], vb[t][i]));
        }, iter: 2000);

    private static T Cast<T>((int, int) row) => (T)(object)row;

    /// <summary>Run the scope over the outer steps; its output's change per (step, iteration).</summary>
    private static Dictionary<(int, int), ZSet<TOut, Z64>> Run<TOut>(
        Func<NestedScope, NestedStream<TOut>> wire,
        Action<int> schedule)
        where TOut : notnull
    {
        var seen = new Dictionary<(int, int), ZSet<TOut, Z64>>();
        var step = 0;
        var circuit = RootCircuit.Build(builder => builder.Nested(scope =>
        {
            scope.Inspect(wire(scope), (i, z) => seen[(step, i)] = z);
            return 0;
        }));

        for (step = 0; step < Steps; step++)
        {
            schedule(step);
            circuit.Step();
        }

        return seen;
    }

    private static bool Matches<TOut>(
        Dictionary<(int, int), ZSet<TOut, Z64>> seen,
        Func<int, int, Dictionary<TOut, long>> opAt)
        where TOut : notnull
    {
        if (seen.Any(kv => kv.Key.Item2 >= Iterations && !kv.Value.IsEmpty))
        {
            return false;
        }

        for (var t = 0; t < Steps; t++)
        {
            for (var i = 0; i < Iterations; i++)
            {
                var expected = Difference(opAt, t, i);
                var actual = seen.TryGetValue((t, i), out var z) ? z : ZSet<TOut, Z64>.Empty;
                if (actual.Count != expected.Count || expected.Any(kv => actual.WeightOf(kv.Key).Value != kv.Value))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>The change of <c>f</c> at (t, i) in both dimensions; values outside the grid are empty.</summary>
    private static Dictionary<T, long> Difference<T>(Func<int, int, Dictionary<T, long>> f, int t, int i)
        where T : notnull
    {
        var result = new Dictionary<T, long>();
        AddAll(result, f(t, i), 1);
        if (i > 0)
        {
            AddAll(result, f(t, i - 1), -1);
        }

        if (t > 0)
        {
            AddAll(result, f(t - 1, i), -1);
        }

        if (t > 0 && i > 0)
        {
            AddAll(result, f(t - 1, i - 1), 1);
        }

        return result;
    }

    /// <summary>The changes at outer step <paramref name="t"/>, by iteration.</summary>
    private static Dictionary<int, ZSet<T, Z64>> Changes<T>(List<Dictionary<T, long>>[] values, int t)
        where T : notnull
    {
        var result = new Dictionary<int, ZSet<T, Z64>>();
        for (var i = 0; i < Iterations; i++)
        {
            var change = Difference((s, j) => values[s][j], t, i);
            result[i] = ZSet.FromEntries(change.Select(kv => (kv.Key, new Z64(kv.Value))));
        }

        return result;
    }

    /// <summary>
    /// Random values <c>v(t, i)</c> with non-negative weights: each is its predecessor in the
    /// iteration or the previous step's value at the same iteration, often unchanged, else edited,
    /// so the changes are sparse in both dimensions.
    /// </summary>
    private static List<Dictionary<T, long>>[] Grid<T>(Random rng, Func<Random, T> row)
        where T : notnull
    {
        var grid = new List<Dictionary<T, long>>[Steps];
        for (var t = 0; t < Steps; t++)
        {
            grid[t] = [];
            for (var i = 0; i < Iterations; i++)
            {
                var from = t > 0 && rng.Next(2) == 0 ? grid[t - 1][i]
                    : i > 0 ? grid[t][i - 1]
                    : [];
                var v = new Dictionary<T, long>(from);
                var edits = rng.Next(3) == 0 ? 0 : rng.Next(1, 3);
                for (var e = 0; e < edits; e++)
                {
                    var r = row(rng);
                    var w = Math.Max(0, v.GetValueOrDefault(r) + rng.Next(-1, 3));
                    if (w == 0)
                    {
                        v.Remove(r);
                    }
                    else
                    {
                        v[r] = w;
                    }
                }

                grid[t].Add(v);
            }
        }

        return grid;
    }

    private static void AddAll<T>(Dictionary<T, long> into, Dictionary<T, long> from, long sign)
        where T : notnull
    {
        foreach (var (k, w) in from)
        {
            Add(into, k, sign * w);
        }
    }

    private static void Add<T>(Dictionary<T, long> into, T key, long weight)
        where T : notnull
    {
        var w = into.GetValueOrDefault(key) + weight;
        if (w == 0)
        {
            into.Remove(key);
        }
        else
        {
            into[key] = w;
        }
    }
}
