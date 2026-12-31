// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Linear;
using DbspNet.Core.Operators.Nested;
using DbspNet.Core.Operators.Stateful.Aggregators;

namespace DbspNet.Tests.Operators.Nested;

/// <summary>
/// Recursive programs on the nested circuit, against their meaning computed from scratch: after
/// every outer step of a random sequence of inserts and deletes into two relations, the outputs
/// accumulated so far must equal the naive iteration of the program over the relations as they
/// stand, written in plain C# (<c>x ← f(x)</c> from the empty set, until it repeats or for the
/// program's rounds). The programs cover non-linear and mutual recursion, MIN and SUM inside the
/// loop, an aggregate read back by the recursion, negation of an input and of the recursion itself,
/// multisets, and bounded rounds.
/// </summary>
public class NestedCircuitTests
{
    private delegate Stream<ZSet<T, Z64>> Program<T>(
        CircuitBuilder builder, Stream<ZSet<(int, int), Z64>> first, Stream<ZSet<(int, int), Z64>> second)
        where T : notnull;

    private delegate Dictionary<T, long> Oracle<T>(HashSet<(int, int)> first, HashSet<(int, int)> second)
        where T : notnull;

    private static (int, int) Compose((int Src, int Dst) l, (int Src, int Dst) r) => (l.Src, r.Dst);

    // ---- transitive closure, linear and non-linear ----

    [Fact]
    public void LinearClosure_EqualsFromScratchEachStep() =>
        Check<(int, int)>(
            (b, e, _) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var r = s.Variable<(int, int)>();
                r.Define(s.Distinct(s.Plus(edges, s.Join(r.Stream, edges, p => p.Item2, x => x.Item1, Compose))));
                return s.Export(r.Stream);
            }),
            (e, _) => Naive(Set(), x => Set(e.Concat(Joined(x, e)))));

    [Fact]
    public void NonLinearClosure_EqualsFromScratchEachStep() =>
        Check<(int, int)>(
            (b, e, _) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var r = s.Variable<(int, int)>();
                var definition = s.Distinct(s.Plus(edges, s.Join(r.Stream, r.Stream, p => p.Item2, q => q.Item1, Compose)));
                r.Define(definition);
                return s.Export(definition);
            }),
            (e, _) => Naive(Set(), x => Set(e.Concat(Joined(x, x)))));

    // ---- mutual recursion: walks of odd and of even length ----

    [Fact]
    public void MutualRecursion_EqualsFromScratchEachStep() =>
        Check<(int, int, int)>(
            (b, e, _) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var odd = s.Variable<(int, int)>();
                var even = s.Variable<(int, int)>();
                odd.Define(s.Distinct(s.Plus(edges, s.Join(even.Stream, edges, p => p.Item2, x => x.Item1, Compose))));
                even.Define(s.Distinct(s.Join(odd.Stream, edges, p => p.Item2, x => x.Item1, Compose)));
                var tagged = s.Plus(s.Map(odd.Stream, p => (1, p.Item1, p.Item2)), s.Map(even.Stream, p => (0, p.Item1, p.Item2)));
                return s.Export(tagged);
            }),
            (e, _) =>
            {
                var (odd, even) = NaivePair(Set(), Set(), (o, v) => (Set(e.Concat(Joined(v, e))), Set(Joined(o, e))));
                return Bag(Keys(odd).Select(p => (1, p.Item1, p.Item2)).Concat(Keys(even).Select(p => (0, p.Item1, p.Item2))));
            });

    // ---- MIN inside the loop: shortest distances on a graph with cycles ----

    private static int Length((int Src, int Dst) edge) => ((edge.Src + edge.Dst) % 3) + 1;

    [Fact]
    public void ShortestPathsWithMin_EqualsFromScratchEachStep() =>
        Check<(int, int)>(
            (b, e, sources) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var start = s.Map(s.Import(sources), p => (p.Item1, 0));
                var dist = s.Variable<(int Node, int D)>();
                var step = s.Join(dist.Stream, edges, d => d.Node, x => x.Item1, (d, x) => (x.Item2, d.D + Length(x)));
                dist.Define(s.Aggregate(
                    s.Plus(start, step), r => r.Item1, r => r.Item2, MinMaxAggregator<int>.Min(), (n, m) => (n, m)));
                return s.Export(dist.Stream);
            }),
            (e, sources) => Naive(Bag(), x =>
            {
                var candidates = sources.Select(p => (p.Item1, 0))
                    .Concat(from d in Keys(x) from y in e where y.Item1 == d.Item1 select (y.Item2, d.Item2 + Length(y)));
                return Bag(candidates.GroupBy(c => c.Item1).Select(g => (g.Key, g.Min(c => c.Item2))));
            }));

    // ---- an aggregate read back by the recursion: total cost of a part over a DAG of parts ----

    [Fact]
    public void TotalsReadBackByTheRecursion_EqualsFromScratchEachStep() =>
        Check<(int, int)>(
            (b, e, costs) => b.Nested(s =>
            {
                var uses = s.Filter(s.Import(e), u => u.Item1 < u.Item2);
                var cost = s.Import(costs);
                var total = s.Variable<(int Part, int Sum)>();
                var fromParts = s.Join(uses, total.Stream, u => u.Item2, t => t.Part, (u, t) => (u.Item1, t.Sum));
                total.Define(s.Aggregate(
                    s.Plus(cost, fromParts), r => r.Item1, r => r.Item2, new SumAggregator<int>(), (p, sum) => (p, sum)));
                return s.Export(total.Stream);
            }),
            (e, costs) => Naive(Bag(), x =>
            {
                var rows = costs.Select(c => (c.Item1, c.Item2))
                    .Concat(from u in e where u.Item1 < u.Item2 from t in Keys(x) where t.Item1 == u.Item2 select (u.Item1, t.Item2));
                return Bag(rows.GroupBy(r => r.Item1).Select(g => (g.Key, g.Sum(r => r.Item2))));
            }));

    // ---- negation of an input: reachability that avoids blocked nodes ----

    [Fact]
    public void ReachabilityAvoidingBlockedNodes_EqualsFromScratchEachStep() =>
        Check<int>(
            (b, e, startsAndBlocks) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var second = s.Import(startsAndBlocks);
                var starts = s.Map(second, p => p.Item1);
                var blocked = s.Map(second, p => p.Item2);
                var reach = s.Variable<int>();
                var next = s.Join(reach.Stream, edges, n => n, x => x.Item1, (_, x) => x.Item2);
                reach.Define(s.Distinct(s.Plus(starts, s.AntiJoin(next, blocked, n => n, n => n))));
                return s.Export(reach.Stream);
            }),
            (e, startsAndBlocks) =>
            {
                var blocked = startsAndBlocks.Select(p => p.Item2).ToHashSet();
                return Naive(Empty<int>(), x => Bag(startsAndBlocks.Select(p => p.Item1)
                    .Concat(from n in Keys(x) from y in e where y.Item1 == n && !blocked.Contains(y.Item2) select y.Item2)
                    .Distinct()));
            });

    // ---- negation of the recursion itself, bounded by rounds: win-move ----

    [Fact]
    public void WinMoveForFourRounds_EqualsFromScratchEachStep() =>
        Check<int>(
            (b, e, _) => b.Nested(
                s =>
                {
                    var moves = s.Import(e);
                    var win = s.Variable<int>();
                    var definition = s.Distinct(s.Map(s.AntiJoin(moves, win.Stream, m => m.Item2, w => w), m => m.Item1));
                    win.Define(definition);
                    return s.Export(definition);
                },
                new NestedLoopOptions { Rounds = 4 }),
            (e, _) => Rounds(Empty<int>(), 4, x => Bag(e.Where(m => !x.ContainsKey(m.Item2)).Select(m => m.Item1).Distinct())));

    // ---- multisets: the number of walks between two nodes of a DAG ----

    [Fact]
    public void WalkCountsOverADag_EqualsFromScratchEachStep() =>
        Check<(int, int)>(
            (b, e, _) => b.Nested(s =>
            {
                var edges = s.Filter(s.Import(e), x => x.Item1 < x.Item2);
                var walks = s.Variable<(int, int)>();
                walks.Define(s.Plus(edges, s.Join(walks.Stream, edges, p => p.Item2, x => x.Item1, Compose)));
                return s.Export(walks.Stream);
            }),
            (e, _) =>
            {
                var dag = e.Where(x => x.Item1 < x.Item2).ToList();
                return Naive(Bag(), x =>
                {
                    var next = Bag(dag);
                    foreach (var (p, w) in x)
                    {
                        foreach (var y in dag.Where(y => y.Item1 == p.Item2))
                        {
                            Add(next, (p.Item1, y.Item2), w);
                        }
                    }

                    return next;
                });
            });

    // ---- bounded rounds of a numeric iteration on a graph with cycles (never converges) ----

    [Fact]
    public void FiveRoundsOfSums_EqualsFromScratchEachStep() =>
        Check<(int, long)>(
            (b, e, seeds) => b.Nested(
                s =>
                {
                    var edges = s.Import(e);
                    var seed = s.Map(s.Import(seeds), p => (p.Item1, 1L));
                    var score = s.Variable<(int Node, long V)>();
                    var spread = s.Join(score.Stream, edges, v => v.Node, x => x.Item1, (v, x) => (x.Item2, v.V));
                    var definition = s.Aggregate(
                        s.Plus(seed, spread), r => r.Item1, r => r.Item2, new SumAggregator<long>(), (n, sum) => (n, sum));
                    score.Define(definition);
                    return s.Export(definition);
                },
                new NestedLoopOptions { Rounds = 5 }),
            (e, seeds) => Rounds(Empty<(int, long)>(), 5, x =>
            {
                var rows = seeds.Select(p => (p.Item1, 1L)).ToList();
                foreach (var (v, w) in x)
                {
                    for (var k = 0; k < w; k++)
                    {
                        rows.AddRange(e.Where(y => y.Item1 == v.Item1).Select(y => (y.Item2, v.Item2)));
                    }
                }

                return Bag(rows.GroupBy(r => r.Item1).Select(g => (g.Key, g.Sum(r => r.Item2))));
            }));

    // ---- bounded rounds of a counter: x = distinct(seeds ∪ x + 1) for six rounds ----

    [Fact]
    public void CounterForSixRounds_EqualsFromScratchEachStep() =>
        Check<int>(
            (b, _, seeds) => b.Nested(
                s =>
                {
                    var seed = s.Map(s.Import(seeds), p => p.Item1 * 10);
                    var x = s.Variable<int>();
                    var definition = s.Distinct(s.Plus(seed, s.Map(x.Stream, n => n + 1)));
                    x.Define(definition);
                    return s.Export(definition);
                },
                new NestedLoopOptions { Rounds = 6 }),
            (_, seeds) => Rounds(Empty<int>(), 6, x => Bag(seeds.Select(p => p.Item1 * 10).Concat(Keys(x).Select(n => n + 1)).Distinct())));

    // ---- a running maximum read through a join with itself: one row replaced in every round ----

    /// <summary>
    /// Logica's counter, <c>C() Max= C() + 1 :- C() &lt; 12; C() Max= C()</c> over seeds, for six
    /// rounds: the join of the variable with itself meets a row that is retracted and replaced in
    /// every iteration, and a change of the seeds retracts rows of every iteration of the step before.
    /// </summary>
    [Fact]
    public void ARunningMaximumReadThroughAJoinWithItself_EqualsFromScratchEachStep() =>
        Check<int>(
            (b, seeds, _) => b.Nested(
                s =>
                {
                    var x = s.Variable<int>();
                    var below = s.Filter(s.Join(x.Stream, x.Stream, static _ => 0, static _ => 0, static (v, _) => v), static v => v < 12);
                    var candidates = s.Plus(
                        s.Plus(s.Map(s.Import(seeds), static p => p.Item1 + p.Item2), s.Map(below, static v => v + 1)), x.Stream);
                    var max = s.Aggregate(candidates, static _ => 0, static v => v, MinMaxAggregator<int>.Max(), static (_, m) => m);
                    x.Define(max);
                    return s.Export(max);
                },
                new NestedLoopOptions { Rounds = 6 }),
            (seeds, _) => Rounds(Empty<int>(), 6, x =>
            {
                var values = seeds.Select(p => p.Item1 + p.Item2)
                    .Concat(Keys(x).Where(v => v < 12).Select(v => v + 1))
                    .Concat(Keys(x))
                    .ToList();
                return values.Count == 0 ? Empty<int>() : Set([values.Max()]);
            }));

    // ---- a pair of a join's sides whose own changes cancel: x = distinct(seeds ∪ (x ⋈ x) + 1) ----

    /// <summary>
    /// The non-linear counter, its variable read on both sides of one join, for five rounds: each side
    /// meets the other's updates of earlier steps at later iterations, from rows that come and go.
    /// </summary>
    [Fact]
    public void ANonLinearCounter_EqualsFromScratchEachStep() =>
        Check<int>(
            (b, seeds, _) => b.Nested(
                s =>
                {
                    var x = s.Variable<int>();
                    var pairs = s.Join(x.Stream, x.Stream, static v => v % 3, static v => (v + 1) % 3, static (l, r) => l + r);
                    var definition = s.Distinct(s.Plus(
                        s.Map(s.Import(seeds), static p => p.Item1 - p.Item2),
                        s.Filter(s.Map(pairs, static v => v + 1), static v => v is > -20 and < 20)));
                    x.Define(definition);
                    return s.Export(definition);
                },
                new NestedLoopOptions { Rounds = 5 }),
            (seeds, _) => Rounds(Empty<int>(), 5, x =>
            {
                var keys = Keys(x).ToList();
                var joined = from l in keys from r in keys where l % 3 == (r + 1) % 3 select l + r + 1;
                return Set(seeds.Select(p => p.Item1 - p.Item2).Concat(joined.Where(v => v is > -20 and < 20)));
            }));

    // ---- the cost of an aggregate in the loop ----

    /// <summary>A COUNT that counts the rows it is given, through Compute and Update alike.</summary>
    private sealed class CountingCount : IAggregator<int, long>
    {
        public long RowsFolded;

        public Optional<long> Compute(IMultiset<int, Z64> multiset)
        {
            long n = 0;
            foreach (var (_, w) in multiset)
            {
                RowsFolded++;
                n += w.Value;
            }

            return n == 0 ? Optional<long>.None : Optional<long>.Some(n);
        }

        public Optional<long> Update(ref object? state, Optional<long> oldValue, ZSet<int, Z64> delta, IMultiset<int, Z64> afterMultiset)
        {
            var n = state as long? ?? 0;
            foreach (var (_, w) in delta)
            {
                RowsFolded++;
                n += w.Value;
            }

            state = n;
            return n == 0 ? Optional<long>.None : Optional<long>.Some(n);
        }
    }

    /// <summary>
    /// Reachability from 0 along a chain of n edges, counted in one group whose count changes at each
    /// of the n iterations. Deleting the middle edge removes the second half: the group is folded
    /// once in the step and then by its changes, about n rows, not anew at each iteration it is
    /// evaluated (about n²/2 rows, which made a step quadratic in the depth).
    /// </summary>
    [Fact]
    public void AnAggregateInTheLoop_FoldsAGroupOncePerStep_ThenItsChanges()
    {
        const int n = 400;
        var count = new CountingCount();
        InputHandle<ZSet<int, Z64>>? seeds = null;
        InputHandle<ZSet<(int, int), Z64>>? edges = null;
        OutputHandle<ZSet<long, Z64>>? output = null;
        var circuit = RootCircuit.Build(b =>
        {
            var (seedHandle, seedStream) = b.ZSetInput<int, Z64>();
            var (edgeHandle, edgeStream) = b.ZSetInput<(int, int), Z64>();
            seeds = seedHandle;
            edges = edgeHandle;
            output = b.Output(b.Nested(s =>
            {
                var reach = s.Variable<int>();
                var next = s.Distinct(s.Plus(
                    s.Import(seedStream),
                    s.Join(reach.Stream, s.Import(edgeStream), r => r, e => e.Item1, (_, e) => e.Item2)));
                reach.Define(next);
                return s.Export(s.Aggregate(next, _ => 0, r => r, count, (_, c) => c));
            }));
        });

        seeds!.Push(ZSet.Singleton(0, Z64.One));
        edges!.Push(ZSet.FromEntries(Enumerable.Range(0, n).Select(i => ((i, i + 1), Z64.One))));
        circuit.Step();
        Assert.Equal(new Dictionary<long, long> { [n + 1] = 1 }, output!.Current.ToDictionary(kv => kv.Key, kv => kv.Value.Value));

        count.RowsFolded = 0;
        edges.Push(ZSet.Singleton((n / 2, (n / 2) + 1), new Z64(-1)));
        circuit.Step();
        Assert.Equal(
            new Dictionary<long, long> { [n + 1] = -1, [(n / 2) + 1] = 1 },
            output.Current.ToDictionary(kv => kv.Key, kv => kv.Value.Value));
        Assert.InRange(count.RowsFolded, 1, 3 * n);
    }

    // ---- the cost of a join in the loop ----

    /// <summary>
    /// Logica's counter to n, <c>C() Max= C() + 1 :- C() &lt; n; C() Max= C()</c>: its state is one row,
    /// retracted and replaced in every iteration, and joined with itself. A change meets the other
    /// side as it stands, a row or two, not every update the step made before it: about 4n pairs
    /// over n iterations, where reading every update was quadratic (4n², 640,000 pairs for n = 400).
    /// Moving the seed changes every iteration's row; each change then meets the earlier step's
    /// updates once in all, not once per iteration before them.
    /// </summary>
    [Fact]
    public void AJoinInTheLoop_MeetsTheOtherSideAsItStands_NotEveryUpdateOfTheStep()
    {
        const int n = 400;
        long pairs = 0;
        InputHandle<ZSet<int, Z64>>? seeds = null;
        OutputHandle<ZSet<int, Z64>>? output = null;
        var circuit = RootCircuit.Build(b =>
        {
            var (handle, stream) = b.ZSetInput<int, Z64>();
            seeds = handle;
            output = b.Output(b.Nested(s =>
            {
                var x = s.Variable<int>();
                var below = s.Filter(s.Join(x.Stream, x.Stream, static _ => 0, static _ => 0, (v, _) => { pairs++; return v; }), static v => v < n);
                var candidates = s.Plus(s.Plus(s.Import(stream), s.Map(below, static v => v + 1)), x.Stream);
                var counter = s.Aggregate(candidates, static _ => 0, static v => v, MinMaxAggregator<int>.Max(), static (_, m) => m);
                x.Define(counter);
                return s.Export(counter);
            }));
        });

        seeds!.Push(ZSet.Singleton(0, Z64.One));
        circuit.Step();
        Assert.Equal(new Dictionary<int, long> { [n] = 1 }, output!.Current.ToDictionary(kv => kv.Key, kv => kv.Value.Value));
        Assert.InRange(pairs, 1, 5 * n);

        pairs = 0;
        seeds.Push(ZSet.FromEntries([(0, new Z64(-1)), (1, Z64.One)]));
        circuit.Step();
        Assert.Empty(output.Current);
        Assert.InRange(pairs, 1, 40 * n);

        pairs = 0;
        seeds.Push(ZSet.FromEntries([(1, new Z64(-1)), (n + 5, Z64.One)]));
        circuit.Step();
        Assert.Equal(new Dictionary<int, long> { [n] = -1, [n + 5] = 1 }, output.Current.ToDictionary(kv => kv.Key, kv => kv.Value.Value));
        Assert.InRange(pairs, 1, 40 * n);
    }

    // ---- termination, rounds and the limit ----

    private static (RootCircuit Circuit, InputHandle<ZSet<int, Z64>> Input, OutputHandle<ZSet<int, Z64>> Output,
        NestedCircuitOperator Loop) Counter(NestedLoopOptions options)
    {
        InputHandle<ZSet<int, Z64>>? input = null;
        OutputHandle<ZSet<int, Z64>>? output = null;
        NestedCircuitOperator? loop = null;
        var circuit = RootCircuit.Build(b =>
        {
            var (handle, seeds) = b.ZSetInput<int, Z64>();
            input = handle;
            var exported = b.Nested(
                s =>
                {
                    var x = s.Variable<int>();
                    var definition = s.Distinct(s.Plus(s.Import(seeds), s.Map(x.Stream, n => n + 1)));
                    x.Define(definition);
                    return s.Export(definition);
                },
                options);
            loop = (NestedCircuitOperator)b.OperatorAt(b.OperatorCount - 1);
            output = b.Output(exported);
        });

        return (circuit, input!, output!, loop!);
    }

    [Fact]
    public void ADivergentLoop_FailsTheStepAtMaxIterations()
    {
        var (circuit, input, _, _) = Counter(new NestedLoopOptions { MaxIterations = 50 });
        input.Push(ZSet.Singleton(0, Z64.One));
        var error = Assert.Throws<InvalidOperationException>(() => circuit.Step());
        Assert.Contains("did not converge after 50 iterations", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RoundsUpToMaxIterations_NeverFail_AndGiveTheBoundedIteration()
    {
        var (circuit, input, output, loop) = Counter(new NestedLoopOptions { Rounds = 50, MaxIterations = 50 });
        input.Push(ZSet.Singleton(0, Z64.One));
        circuit.Step();
        Assert.Equal(Enumerable.Range(0, 50).ToHashSet(), output.Current.Select(kv => kv.Key).ToHashSet());
        Assert.Equal(50, loop.LastIterations);

        // A later seed extends the bounded iteration incrementally: 7 … 56, of which 50 … 56 are new.
        input.Push(ZSet.Singleton(7, Z64.One));
        circuit.Step();
        Assert.Equal(Enumerable.Range(50, 7).ToHashSet(), output.Current.Select(kv => kv.Key).ToHashSet());

        // Retracting the first seed leaves 7 … 56: 0 … 6 go.
        input.Push(ZSet.Singleton(0, new Z64(-1)));
        circuit.Step();
        Assert.Equal(Enumerable.Range(0, 7).ToDictionary(n => n, _ => -1L), output.Current.ToDictionary(kv => kv.Key, kv => kv.Value.Value));
    }

    [Fact]
    public void AStepWithoutChange_ComputesNoIteration()
    {
        var (circuit, input, output, loop) = Counter(new NestedLoopOptions { Rounds = 10 });
        input.Push(ZSet.Singleton(0, Z64.One));
        circuit.Step();
        Assert.Equal(10, loop.LastIterations);

        circuit.Step();
        Assert.Equal(0, loop.LastIterations);
        Assert.True(output.Current.IsEmpty);
    }

    // ---- building ----

    [Fact]
    public void AVariableNeverDefined_FailsTheBuild() =>
        Assert.Throws<InvalidOperationException>(() => RootCircuit.Build(b => b.Nested(s => s.Variable<int>())));

    [Fact]
    public void AVariableDefinedTwice_Fails() =>
        Assert.Throws<InvalidOperationException>(() => RootCircuit.Build(b => b.Nested(s =>
        {
            var x = s.Variable<int>();
            x.Define(x.Stream);
            x.Define(x.Stream);
            return 0;
        })));

    [Fact]
    public void AStreamOfAnotherScope_IsRefused() =>
        Assert.Throws<ArgumentException>(() => RootCircuit.Build(b =>
        {
            var other = b.Nested(s =>
            {
                var x = s.Variable<int>();
                x.Define(x.Stream);
                return x.Stream;
            });
            b.Nested(s => s.Distinct(other));
        }));

    [Fact]
    public void AClosedScope_RefusesNewOperators()
    {
        NestedScope? kept = null;
        RootCircuit.Build(b => b.Nested(s => kept = s));
        Assert.Throws<InvalidOperationException>(() => kept!.Variable<int>());
    }

    // ---- the harness ----

    /// <summary>To the hang watch a worker is further on with every operator of a loop, in every iteration, at the step's end and
    /// with everything the loop hands out: else an iteration that takes long would be a hang.</summary>
    [Fact]
    public void EveryOperator_IsProgress()
    {
        InputHandle<ZSet<(int, int), Z64>>? input = null;
        var seen = new List<(char Operator, int Version)>();
        WorkerProgress? progress = null;
        Func<(int, int), (int, int)> Seen(char op) => p =>
        {
            seen.Add((op, progress!.Version));
            return p;
        };

        var circuit = RootCircuit.Build(b =>
        {
            var (h, edges) = b.ZSetInput<(int, int), Z64>();
            input = h;
            b.Output(b.Nested(s =>
            {
                var e = s.Import(edges);
                var r = s.Variable<(int, int)>();
                r.Define(s.Distinct(s.Plus(e, s.Join(r.Stream, e, p => p.Item2, x => x.Item1, Compose))));
                return s.Export(s.Map(s.Map(r.Stream, Seen('a')), Seen('b')));
            }));
        });
        progress = new WorkerProgress(circuit, new WorkerIdentity(0, 0));
        input!.Push(ZSet.FromEntries(new[] { ((1, 2), Z64.One), ((2, 3), Z64.One), ((3, 4), Z64.One) }));
        WorkerProgress.Current = progress;
        try
        {
            circuit.Step();
        }
        finally
        {
            WorkerProgress.Current = null;
        }

        var versions = seen.Select(x => x.Version).ToList();
        Assert.Equal(versions.Order(), versions);
        Assert.True(seen.DistinctBy(x => x.Version).Count() > 4, "more than one iteration");
        Assert.All(seen.GroupBy(x => x.Version), g => Assert.Single(g.Select(x => x.Operator).Distinct()));

        // Behind the last operator's last step: the five operators' ends and what the loop hands out.
        Assert.Equal(2 * (5 + 1), progress.Version - versions[^1]);
    }

    private static void Check<T>(Program<T> program, Oracle<T> oracle)
        where T : notnull
    {
        var genOp = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 4], Gen.Int[0, 4], Gen.Int[0, 4].Select(n => n < 3));
        var genPlan = genOp.Array[0, 6].Array[1, 12];
        genPlan.Sample(plan =>
        {
            InputHandle<ZSet<(int, int), Z64>>? firstInput = null, secondInput = null;
            OutputHandle<ZSet<T, Z64>>? output = null;
            var circuit = RootCircuit.Build(b =>
            {
                var (h1, first) = b.ZSetInput<(int, int), Z64>();
                var (h2, second) = b.ZSetInput<(int, int), Z64>();
                firstInput = h1;
                secondInput = h2;
                output = b.Output(program(b, first, second));
            });

            var relations = new[] { new HashSet<(int, int)>(), new HashSet<(int, int)>() };
            var accumulated = new Dictionary<T, long>();
            foreach (var step in plan)
            {
                var deltas = new[] { new List<((int, int), Z64)>(), new List<((int, int), Z64)>() };
                foreach (var (relation, a, c, insert) in step)
                {
                    if (insert ? relations[relation].Add((a, c)) : relations[relation].Remove((a, c)))
                    {
                        deltas[relation].Add(((a, c), insert ? Z64.One : new Z64(-1)));
                    }
                }

                firstInput!.Push(ZSet.FromEntries(deltas[0]));
                secondInput!.Push(ZSet.FromEntries(deltas[1]));
                circuit.Step();
                foreach (var (row, w) in output!.Current)
                {
                    Add(accumulated, row, w.Value);
                }

                var expected = oracle(relations[0], relations[1]);
                if (accumulated.Count != expected.Count || expected.Any(kv => accumulated.GetValueOrDefault(kv.Key) != kv.Value))
                {
                    return false;
                }
            }

            return true;
        }, iter: 1000);
    }

    /// <summary>Iterate <paramref name="f"/> from <paramref name="start"/> until it repeats.</summary>
    private static Dictionary<T, long> Naive<T>(Dictionary<T, long> start, Func<Dictionary<T, long>, Dictionary<T, long>> f)
        where T : notnull
    {
        var x = start;
        for (var i = 0; i < 1_000; i++)
        {
            var next = f(x);
            if (Same(next, x))
            {
                return x;
            }

            x = next;
        }

        throw new InvalidOperationException("the oracle did not converge");
    }

    private static (Dictionary<T, long>, Dictionary<T, long>) NaivePair<T>(
        Dictionary<T, long> a,
        Dictionary<T, long> b,
        Func<Dictionary<T, long>, Dictionary<T, long>, (Dictionary<T, long>, Dictionary<T, long>)> f)
        where T : notnull
    {
        for (var i = 0; i < 1_000; i++)
        {
            var (na, nb) = f(a, b);
            if (Same(na, a) && Same(nb, b))
            {
                return (a, b);
            }

            (a, b) = (na, nb);
        }

        throw new InvalidOperationException("the oracle did not converge");
    }

    /// <summary><paramref name="f"/> applied <paramref name="rounds"/> times to <paramref name="start"/>.</summary>
    private static Dictionary<T, long> Rounds<T>(Dictionary<T, long> start, int rounds, Func<Dictionary<T, long>, Dictionary<T, long>> f)
        where T : notnull
    {
        var x = start;
        for (var i = 0; i < rounds; i++)
        {
            x = f(x);
        }

        return x;
    }

    private static bool Same<T>(Dictionary<T, long> a, Dictionary<T, long> b)
        where T : notnull =>
        a.Count == b.Count && a.All(kv => b.GetValueOrDefault(kv.Key) == kv.Value);

    private static Dictionary<T, long> Set<T>(IEnumerable<T> rows)
        where T : notnull =>
        rows.Distinct().ToDictionary(r => r, _ => 1L);

    private static Dictionary<(int, int), long> Set() => [];

    private static Dictionary<T, long> Bag<T>(IEnumerable<T> rows)
        where T : notnull
    {
        var result = new Dictionary<T, long>();
        foreach (var r in rows)
        {
            Add(result, r, 1);
        }

        return result;
    }

    private static Dictionary<(int, int), long> Bag() => [];

    private static Dictionary<T, long> Empty<T>()
        where T : notnull => [];

    private static IEnumerable<T> Keys<T>(Dictionary<T, long> x)
        where T : notnull =>
        x.Where(kv => kv.Value > 0).Select(kv => kv.Key);

    private static IEnumerable<(int, int)> Joined(Dictionary<(int, int), long> left, IEnumerable<(int, int)> right) =>
        from l in Keys(left) from r in right where l.Item2 == r.Item1 select (l.Item1, r.Item2);

    private static IEnumerable<(int, int)> Joined(Dictionary<(int, int), long> left, Dictionary<(int, int), long> right) =>
        Joined(left, Keys(right));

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
