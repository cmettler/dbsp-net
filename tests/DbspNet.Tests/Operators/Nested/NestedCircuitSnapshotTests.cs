// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Text;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Linear;
using DbspNet.Core.Operators.Nested;
using DbspNet.Core.Operators.Stateful.Aggregators;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;

namespace DbspNet.Tests.Operators.Nested;

/// <summary>
/// Snapshots of the nested circuit: save, restore into a freshly built circuit, step on, and the
/// outputs must equal the same steps run without interruption — by value, at every step after
/// the restore, through two restores in a row. The programs cover every operator that keeps state
/// across outer steps (join, distinct, aggregate, and the antijoin built of them), mutual
/// recursion, bounded rounds and a body that keeps nothing; one pair runs over SQL rows through the
/// Arrow codecs, the iteration as a column of its own.
/// </summary>
public class NestedCircuitSnapshotTests
{
    private delegate Stream<ZSet<T, Z64>> Program<TIn, T>(
        CircuitBuilder builder, Stream<ZSet<TIn, Z64>> first, Stream<ZSet<TIn, Z64>> second)
        where TIn : notnull
        where T : notnull;

    private static (int, int) Compose((int Src, int Dst) l, (int Src, int Dst) r) => (l.Src, r.Dst);

    private static int Length((int Src, int Dst) edge) => ((edge.Src + edge.Dst) % 3) + 1;

    // ---- programs over tuples, saved through a plain binary codec ----

    [Fact]
    public void LinearClosure_RestoredThenStepped_EqualsUninterrupted() =>
        Check<(int, int), (int, int)>(
            (b, e, _) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var r = s.Variable<(int, int)>();
                var step = s.Join(r.Stream, edges, p => p.Item2, x => x.Item1, Compose, IntToPair, IntToPair);
                r.Define(s.Distinct(s.Plus(edges, step), PairKeys));
                return s.Export(r.Stream);
            }),
            Tuple);

    [Fact]
    public void MutualRecursion_RestoredThenStepped_EqualsUninterrupted() =>
        Check<(int, int), (int, int, int)>(
            (b, e, _) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var odd = s.Variable<(int, int)>();
                var even = s.Variable<(int, int)>();
                odd.Define(s.Distinct(
                    s.Plus(edges, s.Join(even.Stream, edges, p => p.Item2, x => x.Item1, Compose, IntToPair, IntToPair)), PairKeys));
                even.Define(s.Distinct(s.Join(odd.Stream, edges, p => p.Item2, x => x.Item1, Compose, IntToPair, IntToPair), PairKeys));
                return s.Export(s.Plus(
                    s.Map(odd.Stream, p => (1, p.Item1, p.Item2)), s.Map(even.Stream, p => (0, p.Item1, p.Item2))));
            }),
            Tuple);

    [Fact]
    public void ShortestPathsWithMin_RestoredThenStepped_EqualsUninterrupted() =>
        Check<(int, int), (int, int)>(
            (b, e, sources) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var start = s.Map(s.Import(sources), p => (p.Item1, 0));
                var dist = s.Variable<(int, int)>();
                var step = s.Join(dist.Stream, edges, d => d.Item1, x => x.Item1, (d, x) => (x.Item2, d.Item2 + Length(x)), IntToPair, IntToPair);
                dist.Define(s.Aggregate(
                    s.Plus(start, step), r => r.Item1, r => r.Item2, MinMaxAggregator<int>.Min(), (n, m) => (n, m),
                    IntToInt, IntToPair));
                return s.Export(dist.Stream);
            }),
            Tuple);

    [Fact]
    public void ReachabilityAvoidingBlockedNodes_RestoredThenStepped_EqualsUninterrupted() =>
        Check<(int, int), int>(
            (b, e, startsAndBlocks) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var second = s.Import(startsAndBlocks);
                var reach = s.Variable<int>();
                var next = s.Join(reach.Stream, edges, n => n, x => x.Item1, (_, x) => x.Item2, IntToInt, IntToPair);
                var allowed = s.AntiJoin(next, s.Map(second, p => p.Item2), n => n, n => n, IntToInt, IntKeys);
                reach.Define(s.Distinct(s.Plus(s.Map(second, p => p.Item1), allowed), IntKeys));
                return s.Export(reach.Stream);
            }),
            Tuple);

    [Fact]
    public void WinMoveForFourRounds_RestoredThenStepped_EqualsUninterrupted() =>
        Check<(int, int), int>(
            (b, e, _) => b.Nested(
                s =>
                {
                    var moves = s.Import(e);
                    var win = s.Variable<int>();
                    var definition = s.Distinct(
                        s.Map(s.AntiJoin(moves, win.Stream, m => m.Item2, w => w, IntToPair, IntKeys), m => m.Item1), IntKeys);
                    win.Define(definition);
                    return s.Export(definition);
                },
                new NestedLoopOptions { Rounds = 4 }),
            Tuple);

    [Fact]
    public void FiveRoundsOfSums_RestoredThenStepped_EqualsUninterrupted() =>
        Check<(int, int), (int, long)>(
            (b, e, seeds) => b.Nested(
                s =>
                {
                    var edges = s.Import(e);
                    var seed = s.Map(s.Import(seeds), p => (p.Item1, 1L));
                    var score = s.Variable<(int, long)>();
                    var spread = s.Join(score.Stream, edges, v => v.Item1, x => x.Item1, (v, x) => (x.Item2, v.Item2), IntToIntLong, IntToPair);
                    var definition = s.Aggregate(
                        s.Plus(seed, spread), r => r.Item1, r => r.Item2, new SumAggregator<long>(), (n, sum) => (n, sum),
                        IntToLong, IntToIntLong);
                    score.Define(definition);
                    return s.Export(definition);
                },
                new NestedLoopOptions { Rounds = 5 }),
            Tuple);

    [Fact]
    public void ABodyThatKeepsNothing_RestoredThenStepped_EqualsUninterrupted() =>
        Check<(int, int), int>(
            (b, _, seeds) => b.Nested(
                s =>
                {
                    var x = s.Variable<int>();
                    var definition = s.Plus(s.Map(s.Import(seeds), p => p.Item1 * 10), s.Map(x.Stream, n => n + 1));
                    x.Define(definition);
                    return s.Export(definition);
                },
                new NestedLoopOptions { Rounds = 3 }),
            Tuple);

    // ---- programs over SQL rows, saved through the Arrow codecs ----

    private static readonly Schema EdgeSchema = Columns("src", "dst");
    private static readonly Schema NodeSchema = Columns("node");
    private static readonly Schema DistanceSchema = Columns("node", "d");

    [Fact]
    public void SqlRowsThroughArrow_LinearClosure_RestoredThenStepped_EqualsUninterrupted()
    {
        var side = NestedSqlCodecs.Keyed(ArrowSqlSnapshotCodecs.Instance, NodeSchema, EdgeSchema, out _);
        var rows = NestedSqlCodecs.Keys(ArrowSqlSnapshotCodecs.Instance, EdgeSchema, out _);
        Check<StructuralRow, StructuralRow>(
            (b, e, _) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var r = s.Variable<StructuralRow>();
                var step = s.Join(r.Stream, edges, p => new StructuralRow(p[1]), x => new StructuralRow(x[0]), (p, x) => new StructuralRow(p[0], x[1]), side, side);
                r.Define(s.Distinct(s.Plus(edges, step), rows));
                return s.Export(r.Stream);
            }),
            Row,
            iter: 150);
    }

    [Fact]
    public void SqlRowsThroughArrow_ShortestPathsWithMin_RestoredThenStepped_EqualsUninterrupted()
    {
        var distances = NestedSqlCodecs.Keyed(ArrowSqlSnapshotCodecs.Instance, NodeSchema, DistanceSchema, out _);
        var edgeRows = NestedSqlCodecs.Keyed(ArrowSqlSnapshotCodecs.Instance, NodeSchema, EdgeSchema, out _);
        Check<StructuralRow, StructuralRow>(
            (b, e, sources) => b.Nested(s =>
            {
                var edges = s.Import(e);
                var start = s.Map(s.Import(sources), p => new StructuralRow(p[0], 0));
                var dist = s.Variable<StructuralRow>();
                var step = s.Join(
                    dist.Stream, edges, d => new StructuralRow(d[0]), x => new StructuralRow(x[0]),
                    (d, x) => new StructuralRow(x[1], (int)d[1]! + Length(((int)x[0]!, (int)x[1]!))),
                    distances, edgeRows);
                dist.Define(s.Aggregate(
                    s.Plus(start, step), r => new StructuralRow(r[0]), r => r, new MinOfSecond(),
                    (k, m) => new StructuralRow(k[0], m), distances, distances));
                return s.Export(dist.Stream);
            }),
            Row,
            iter: 150);
    }

    // ---- what a snapshot refuses ----

    [Fact]
    public async Task ASnapshot_DoesNotLoadIntoADifferentBody()
    {
        // The body: the closure, with one change of its structure (a body of the same operators
        // with other rounds; one operator more; an operator of another kind in the same place).
        static RootCircuit Closure(string change) => RootCircuit.Build(b =>
        {
            var (_, e) = b.ZSetInput<(int, int), Z64>();
            b.Output(b.Nested(
                s =>
                {
                    var edges = s.Import(e);
                    var r = s.Variable<(int, int)>();
                    var reach = change == "operator more" ? s.Filter(r.Stream, p => p.Item1 != p.Item2) : r.Stream;
                    var step = s.Join(reach, edges, p => p.Item2, x => x.Item1, Compose, IntToPair, IntToPair);
                    var all = change == "other kind" ? s.Map(step, p => p) : s.Plus(edges, step);
                    r.Define(s.Distinct(all, PairKeys));
                    return s.Export(r.Stream);
                },
                change == "rounds" ? new NestedLoopOptions { Rounds = 5 } : NestedLoopOptions.Default));
        });

        var fs = new InMemoryTableFileSystem();
        await Snapshot.WriteAsync(Closure("none"), fs);

        await Snapshot.ReadAsync(Closure("none"), fs);
        foreach (var change in new[] { "rounds", "operator more", "other kind" })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Snapshot.ReadAsync(Closure(change), fs).AsTask());
        }
    }

    [Fact]
    public async Task WithoutACodec_ASnapshotFailsRatherThanDropTheLoopsState()
    {
        var circuit = RootCircuit.Build(b =>
        {
            var (_, e) = b.ZSetInput<(int, int), Z64>();
            b.Output(b.Nested(s =>
            {
                var edges = s.Import(e);
                var r = s.Variable<(int, int)>();
                var step = s.Join(r.Stream, edges, p => p.Item2, x => x.Item1, Compose, IntToPair, IntToPair);
                r.Define(s.Distinct(s.Plus(edges, step)));
                return s.Export(r.Stream);
            }));
        });

        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => Snapshot.WriteAsync(circuit, new InMemoryTableFileSystem()).AsTask());
        Assert.Contains("nested distinct", error.Message, StringComparison.Ordinal);
        Assert.Equal(string.Empty, circuit.Operators.OfType<ISnapshotable>().Single().SchemaFingerprint);
    }

    // ---- the harness ----

    private static (int, int) Tuple((int, int) p) => p;

    private static StructuralRow Row((int, int) p) => new(p.Item1, p.Item2);

    private sealed class Harness<TIn, T>
        where TIn : notnull
        where T : notnull
    {
        private readonly InputHandle<ZSet<TIn, Z64>> _first;
        private readonly InputHandle<ZSet<TIn, Z64>> _second;
        private readonly OutputHandle<ZSet<T, Z64>> _output;

        public Harness(Program<TIn, T> program)
        {
            InputHandle<ZSet<TIn, Z64>>? first = null, second = null;
            OutputHandle<ZSet<T, Z64>>? output = null;
            Circuit = RootCircuit.Build(b =>
            {
                var (h1, s1) = b.ZSetInput<TIn, Z64>();
                var (h2, s2) = b.ZSetInput<TIn, Z64>();
                first = h1;
                second = h2;
                output = b.Output(program(b, s1, s2));
            });
            _first = first!;
            _second = second!;
            _output = output!;
        }

        public RootCircuit Circuit { get; }

        public Dictionary<T, long> Step((ZSet<TIn, Z64> First, ZSet<TIn, Z64> Second) deltas)
        {
            _first.Push(deltas.First);
            _second.Push(deltas.Second);
            Circuit.Step();
            return _output.Current.ToDictionary(kv => kv.Key, kv => kv.Value.Value);
        }
    }

    /// <summary>
    /// For random sequences of inserts and deletes into two relations: run them uninterrupted;
    /// then run them again, saving after a first cut and restoring into a fresh circuit, saving that
    /// one after a second cut and restoring again. Every step after a restore must give the
    /// uninterrupted run's output.
    /// </summary>
    private static void Check<TIn, T>(Program<TIn, T> program, Func<(int, int), TIn> row, int iter = 300)
        where TIn : notnull
        where T : notnull
    {
        var genOp = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 4], Gen.Int[0, 4], Gen.Int[0, 4].Select(n => n < 3));
        var gen = Gen.Select(genOp.Array[0, 6].Array[1, 12], Gen.Int[0, 12], Gen.Int[0, 12]);
        gen.Sample((plan, a, c) =>
        {
            var steps = Deltas(plan, row);
            var first = Math.Min(Math.Min(a, c), steps.Count);
            var second = Math.Min(Math.Max(a, c), steps.Count);

            var uninterrupted = new Harness<TIn, T>(program);
            var expected = steps.Select(uninterrupted.Step).ToList();

            var run = new Harness<TIn, T>(program);
            for (var i = 0; i < steps.Count; i++)
            {
                if (i == first || i == second)
                {
                    run = Restored(run, program);
                }

                if (!Same(run.Step(steps[i]), expected[i]))
                {
                    return false;
                }
            }

            return true;
        }, iter: iter);
    }

    private static Harness<TIn, T> Restored<TIn, T>(Harness<TIn, T> from, Program<TIn, T> program)
        where TIn : notnull
        where T : notnull
    {
        var fs = new InMemoryTableFileSystem();
        Snapshot.WriteAsync(from.Circuit, fs).AsTask().GetAwaiter().GetResult();
        var restored = new Harness<TIn, T>(program);
        Snapshot.ReadAsync(restored.Circuit, fs).AsTask().GetAwaiter().GetResult();
        return restored;
    }

    private static List<(ZSet<TIn, Z64>, ZSet<TIn, Z64>)> Deltas<TIn>(
        (int Relation, int A, int C, bool Insert)[][] plan, Func<(int, int), TIn> row)
        where TIn : notnull
    {
        var relations = new[] { new HashSet<(int, int)>(), new HashSet<(int, int)>() };
        var steps = new List<(ZSet<TIn, Z64>, ZSet<TIn, Z64>)>();
        foreach (var step in plan)
        {
            var deltas = new[] { new List<(TIn, Z64)>(), new List<(TIn, Z64)>() };
            foreach (var (relation, a, c, insert) in step)
            {
                if (insert ? relations[relation].Add((a, c)) : relations[relation].Remove((a, c)))
                {
                    deltas[relation].Add((row((a, c)), insert ? Z64.One : new Z64(-1)));
                }
            }

            steps.Add((ZSet.FromEntries(deltas[0]), ZSet.FromEntries(deltas[1])));
        }

        return steps;
    }

    private static bool Same<T>(Dictionary<T, long> a, Dictionary<T, long> b)
        where T : notnull =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var w) && w == kv.Value);

    private static Schema Columns(params string[] names) =>
        new([.. names.Select(n => new SchemaColumn(n, new SqlIntegerType(Nullable: false)))]);

    /// <summary>MIN over the second column of SQL rows (node, distance).</summary>
    private sealed class MinOfSecond : IAggregator<StructuralRow, int>
    {
        public Optional<int> Compute(IMultiset<StructuralRow, Z64> multiset)
        {
            int? best = null;
            foreach (var (row, w) in multiset)
            {
                if (Z64.IsPositive(w) && (best is null || (int)row[1]! < best))
                {
                    best = (int)row[1]!;
                }
            }

            return best is { } b ? Optional<int>.Some(b) : Optional<int>.None;
        }
    }

    // ---- a plain binary codec for tuples ----

    private static readonly BinaryForm<int> Ints = new("int", (w, n) => w.Write(n), r => r.ReadInt32());

    private static readonly BinaryForm<(int, int)> Pairs = new(
        "pair", (w, p) => { w.Write(p.Item1); w.Write(p.Item2); }, r => (r.ReadInt32(), r.ReadInt32()));

    private static readonly BinaryForm<NoValue> Nothing = new("nothing", (_, _) => { }, _ => default);

    private static readonly INestedKeyedCodec<int, NoValue> IntKeys = new Binary<int, NoValue>(Ints, Nothing);

    private static readonly INestedKeyedCodec<(int, int), NoValue> PairKeys = new Binary<(int, int), NoValue>(Pairs, Nothing);

    private static readonly INestedKeyedCodec<int, int> IntToInt = new Binary<int, int>(Ints, Ints);

    private static readonly INestedKeyedCodec<int, (int, int)> IntToPair = new Binary<int, (int, int)>(Ints, Pairs);

    private static readonly INestedKeyedCodec<int, long> IntToLong =
        new Binary<int, long>(Ints, new("long", (w, n) => w.Write(n), r => r.ReadInt64()));

    private static readonly INestedKeyedCodec<int, (int, long)> IntToIntLong = new Binary<int, (int, long)>(
        Ints, new("int-long", (w, p) => { w.Write(p.Item1); w.Write(p.Item2); }, r => (r.ReadInt32(), r.ReadInt64())));

    private sealed record BinaryForm<T>(string Name, Action<BinaryWriter, T> Write, Func<BinaryReader, T> Read);

    private sealed class Binary<TKey, TValue>(BinaryForm<TKey> keys, BinaryForm<TValue> values) : INestedKeyedCodec<TKey, TValue>
        where TKey : notnull
        where TValue : notnull
    {
        public string SchemaFingerprint => $"{keys.Name}-{values.Name}";

        public async ValueTask SaveAsync(
            ISnapshotWriter writer, string fileName, IReadOnlyList<NestedTimedEntry<TKey, TValue>> entries, CancellationToken cancellationToken = default)
        {
            using var buffer = new MemoryStream();
            using (var w = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(entries.Count);
                foreach (var (key, value, iteration, weight) in entries)
                {
                    keys.Write(w, key);
                    values.Write(w, value);
                    w.Write(iteration);
                    w.Write(weight.Value);
                }
            }

            await using var file = await writer.CreateAsync(fileName, cancellationToken).ConfigureAwait(false);
            await file.WriteAsync(buffer.ToArray(), cancellationToken).ConfigureAwait(false);
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<IReadOnlyList<NestedTimedEntry<TKey, TValue>>> LoadAsync(
            ISnapshotReader reader, string fileName, CancellationToken cancellationToken = default)
        {
            await using var file = await reader.OpenReadAsync(fileName, cancellationToken).ConfigureAwait(false);
            var length = await file.GetLengthAsync(cancellationToken).ConfigureAwait(false);
            using var owner = await file.ReadAsync(new Core.IO.FileRange(0, length), cancellationToken).ConfigureAwait(false);
            using var r = new BinaryReader(new MemoryStream(owner.Memory[..(int)length].ToArray()));
            var entries = new List<NestedTimedEntry<TKey, TValue>>();
            for (var left = r.ReadInt32(); left > 0; left--)
            {
                entries.Add(new(keys.Read(r), values.Read(r), r.ReadInt32(), new Z64(r.ReadInt64())));
            }

            return entries;
        }
    }
}
