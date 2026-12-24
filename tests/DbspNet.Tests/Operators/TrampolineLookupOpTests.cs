// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful;
using DbspNet.Core.Operators.Trampoline;

namespace DbspNet.Tests.Operators;

/// <summary>A lookup in a trampoline without rounds, phase by phase (docs/design-trampoline.md, Lookups).</summary>
public class TrampolineLookupOpTests
{
    // A row matches the entries that are no less than it. What it gives says little of the entry, so that one often gives what
    // another did, and some of it a filter drops.
    private sealed class Lookup : ITrampolineLookup<int, (int Id, int Least), int, string>
    {
        /// <summary>How often a pair was looked at.</summary>
        public int Pairs { get; private set; }

        public bool Matches((int Id, int Least) row, int entry)
        {
            Pairs++;
            return entry >= row.Least;
        }

        public string? Found((int Id, int Least) row, int entry) => entry % 5 == 4 ? null : $"{row.Id}:{entry % 12}";

        public string? NotFound((int Id, int Least) row) => row.Id % 4 == 3 ? null : $"{row.Id}:0";

        public bool IsOfTheData(Exception error) => false;
    }

    private sealed class Running
    {
        private readonly Stream<IndexedZSet<int, (int Id, int Least), Z64>> _rows = new(IndexedZSet<int, (int, int), Z64>.Empty);
        private readonly Stream<IndexedZSet<int, int, Z64>> _table = new(IndexedZSet<int, int, Z64>.Empty);
        private readonly Stream<ZSet<string, Z64>> _output = new(ZSet<string, Z64>.Empty);
        private readonly TrampolinePhase _phase = new();
        private readonly TrampolineLookupOp<int, (int Id, int Least), int, string> _op;

        public Lookup Lookup { get; } = new();

        public Running() => _op = new(
            _rows, _table, _output, Lookup, _phase, new ManagedGroupTrace<int, (int Id, int Least), Z64>(), new ManagedGroupTrace<int, int, Z64>(), null, null);

        public ZSet<string, Z64> Tick(TrampolineFeed phase, IndexedZSet<int, (int Id, int Least), Z64> rows, IndexedZSet<int, int, Z64> table)
        {
            _phase.Now = phase;
            _rows.SetCurrent(rows);
            _table.SetCurrent(table);
            _op.Step();
            return _output.Current;
        }
    }

    private static ZSet<string, Z64> Expected(Dictionary<(int Key, int Id, int Least), long> rows, Dictionary<(int Key, int Entry), long> table)
    {
        var lookup = new Lookup();
        var result = ZSet<string, Z64>.Empty;
        foreach (var ((key, id, least), weight) in rows)
        {
            var found = table.Where(e => e.Key.Key == key && lookup.Matches((id, least), e.Key.Entry)).ToList();
            foreach (var (entry, times) in found)
            {
                Add(lookup.Found((id, least), entry.Entry), weight * times);
            }

            if (found.Count == 0)
            {
                Add(lookup.NotFound((id, least)), weight);
            }
        }

        return result;

        void Add(string? given, long weight) => result = given is null ? result : result + ZSet.Singleton(given, new Z64(weight));
    }

    private static readonly Gen<(int Key, int Id, int Least)> Row = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 9], Gen.Int[0, 24]);

    private static readonly Gen<(int Key, int Entry)> Entry = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 24]);

    // What is there after a step: the weight of each.
    private static Dictionary<T, long> Of<T>((T Value, int Weight)[] of)
        where T : notnull => of.Where(x => x.Weight > 0).DistinctBy(x => x.Value).ToDictionary(x => x.Value, x => (long)x.Weight);

    private static IndexedZSet<int, TValue, Z64> Indexed<TValue>(IEnumerable<(int Key, TValue Value, long Weight)> of)
        where TValue : notnull
    {
        var builder = new IndexedZSetBuilder<int, TValue, Z64>();
        foreach (var (key, value, weight) in of)
        {
            builder.Add(key, value, new Z64(weight));
        }

        return builder.Build();
    }

    /// <summary>The first phase only takes away, the second only adds, together they are the change; and what a row that stays gives
    /// before and after is in neither.</summary>
    [Fact]
    public void EveryPhase_OnlyTakesAway_OrOnlyAdds()
    {
        var many = 0;
        Gen.Select(Gen.Select(Row, Gen.Int[0, 2]).Array[0, 12], Gen.Select(Entry, Gen.Int[0, 2]).Array[0, 40], Gen.Int[1, 5], Gen.Bool).Array[1, 6].Sample(
            steps =>
            {
                var op = new Running();
                var (rows, table) = (new Dictionary<(int Key, int Id, int Least), long>(), new Dictionary<(int Key, int Entry), long>());
                foreach (var (someRows, someEntries, perTick, sameRows) in steps)
                {
                    var (rowsAfter, tableAfter) = (sameRows ? rows : Of(someRows), Of(someEntries));
                    List<(int Key, (int Id, int Least) Value, long Weight)> Rows(bool less) => [.. rows.Keys.Union(rowsAfter.Keys)
                        .Select(r => (r.Key, (r.Id, r.Least), rowsAfter.GetValueOrDefault(r) - rows.GetValueOrDefault(r)))
                        .Where(r => less ? r.Item3 < 0 : r.Item3 > 0)];
                    var change = Indexed(table.Keys.Union(tableAfter.Keys)
                        .Select(e => (e.Key, e.Entry, tableAfter.GetValueOrDefault(e) - table.GetValueOrDefault(e))));
                    many += change.GroupFor(0).Count > 9 ? 1 : 0;

                    var sum = ZSet<string, Z64>.Empty;
                    var taken = ZSet<string, Z64>.Empty;
                    foreach (var phase in new[] { TrampolineFeed.Down, TrampolineFeed.Up })
                    {
                        // The table's change is there in the first tick, whether rows are or not; the second phase has a tick if it changed.
                        var chunks = Rows(phase == TrampolineFeed.Down).Chunk(perTick).ToList();
                        for (var i = 0; i < Math.Max(chunks.Count, 1); i++)
                        {
                            var output = op.Tick(
                                phase,
                                i < chunks.Count ? Indexed(chunks[i]) : IndexedZSet<int, (int, int), Z64>.Empty,
                                i == 0 && phase == TrampolineFeed.Down ? change : IndexedZSet<int, int, Z64>.Empty);
                            Assert.All(output, o => Assert.True(o.Value.Value < 0 == (phase == TrampolineFeed.Down), $"{phase}: {o.Key}*{o.Value.Value}"));
                            sum += output;
                            taken += phase == TrampolineFeed.Down ? output : ZSet<string, Z64>.Empty;
                            Assert.True(!sameRows || phase == TrampolineFeed.Down || output.All(o => !taken.Contains(o.Key)) || SharedIds(rows));
                        }
                    }

                    Assert.Equal(Expected(rowsAfter, tableAfter), Expected(rows, table) + sum);
                    (rows, table) = (rowsAfter, tableAfter);
                }
            },
            iter: 300);
        Assert.True(many > 20, $"only {many} changes of many entries");
    }

    // Two rows with one id may give the same, one of them less and the other more of it.
    private static bool SharedIds(Dictionary<(int Key, int Id, int Least), long> rows) =>
        rows.Keys.Select(r => r.Id).Distinct().Count() < rows.Count;

    /// <summary>An entry that comes or goes is looked at with every row of its key. The other entries only are where it says
    /// something else of a row than before, and then up to the first that matches, often the one that did for the last row.</summary>
    [Theory]
    [InlineData(100, 2000, 1, 0, 1000)] // it matches nothing, as before
    [InlineData(100, 2, 1, 5, 2000)] // it matches what others do
    [InlineData(100, 2, -1, 5, 2000)]
    [InlineData(100, 195, 1, 5, 2000)] // few of the others match
    [InlineData(100, 195, -1, 5, 2000)]
    public void AnEntry_IsLookedAtWithEveryRow_NotEveryPair(int entries, int least, int weight, int given, int most)
    {
        const int rows = 1000;
        const int entry = 200;
        var op = new Running();
        op.Tick(
            TrampolineFeed.Down,
            IndexedZSet<int, (int, int), Z64>.Empty,
            Indexed(Enumerable.Range(0, entries).Select(e => (0, 100 + e, 1L)).Concat(weight < 0 ? [(0, entry, 1L)] : [])));
        op.Tick(TrampolineFeed.Up, Indexed(Enumerable.Range(0, rows).Select(i => (0, (4 * i, least), 1L))), IndexedZSet<int, int, Z64>.Empty);
        var before = op.Lookup.Pairs;

        var down = op.Tick(TrampolineFeed.Down, IndexedZSet<int, (int, int), Z64>.Empty, Indexed([(0, entry, (long)weight)]));
        var up = op.Tick(TrampolineFeed.Up, IndexedZSet<int, (int, int), Z64>.Empty, IndexedZSet<int, int, Z64>.Empty);
        Assert.Equal(given == 0 ? 0 : rows, down.Count + up.Count);
        Assert.InRange(op.Lookup.Pairs - before, rows, most + entries);
    }

    /// <summary>Its table does not change in the middle of a step.</summary>
    [Fact]
    public void TheTableChanges_InTheFirstPhase()
    {
        var change = Indexed([(0, 3, 1L)]);
        Assert.Throws<InvalidOperationException>(() => new Running().Tick(TrampolineFeed.Up, IndexedZSet<int, (int, int), Z64>.Empty, change));
        var twice = new Running();
        twice.Tick(TrampolineFeed.Down, IndexedZSet<int, (int, int), Z64>.Empty, change);
        Assert.Throws<InvalidOperationException>(() => twice.Tick(TrampolineFeed.Down, IndexedZSet<int, (int, int), Z64>.Empty, change));
    }
}
