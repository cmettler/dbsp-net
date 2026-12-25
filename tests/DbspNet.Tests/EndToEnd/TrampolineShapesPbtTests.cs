// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Circuit;
using DbspNet.Core.Collections;
using DbspNet.Core.Operators.Stateful.Blocks;
using DbspNet.Core.Operators.Trampoline;
using DbspNet.Persistence;
using DbspNet.Persistence.IO;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Random trampolines (<see cref="TrampolineShape"/>) over random steps of inserts and deletes. On one worker and on several, a few
/// rows a tick, with deltas spilled, and from checkpoints, they give what the batch evaluation of the same program by rounds gives.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class TrampolineShapesPbtTests
{
    private static readonly string[] Names = ["e", "f", "t", "g"];

    /// <summary>What one kind of test has met, to say that it was not nothing.</summary>
    private sealed class Counts
    {
        public int Programs, Lookups, Steps, Failing, Restores;
    }

    private readonly record struct Change(string Table, object?[] Row, long Weight)
    {
        public override string ToString() => $"{Table}({string.Join(",", Row.Select(v => v ?? "NULL"))})*{Weight}";
    }

    /// <summary>Every row has so many rounds to go.</summary>
    [Fact]
    public void ByNumber()
    {
        var counts = Sample(400, r => new TrampolineShape(r, errors: false, cyclic: false).Build());
        Assert.True(counts.Lookups > counts.Programs && counts.Steps > 2 * counts.Programs, $"{counts.Lookups} lookups and {counts.Steps} steps of {counts.Programs}");
    }

    /// <summary>Most branches look in one table by one column.</summary>
    [Fact]
    public void Alike() => Sample(400, r => new TrampolineShape(r, errors: false, cyclic: false, alike: true).Build());

    /// <summary>The same where branches aggregate what they find, round by round.</summary>
    [Fact]
    public void AlikeInRounds() => Sample(400, r => new TrampolineShape(r, errors: false, cyclic: false, alike: true, groups: true).Build(), staged: true);

    /// <summary>What is divided by is zero at times: a step fails only if the evaluation of what is there after it does.</summary>
    [Fact]
    public void WithErrors()
    {
        var counts = Sample(400, r => new TrampolineShape(r, errors: true, cyclic: false).Build(), errors: true);
        Assert.True(counts.Failing * 40 > counts.Steps, $"{counts.Failing} steps fail, {counts.Steps} do not");
    }

    /// <summary>Rows go round until a lookup ends it, also by cycles of what is taken away.</summary>
    [Fact]
    public void UntilTheyEnd() => Sample(300, r => new TrampolineShape(r, errors: false, cyclic: true).Build(), cyclic: true);

    /// <summary>In other queries, and in branches of other trampolines.</summary>
    [Fact]
    public void WithinOthers() => Sample(300, r =>
    {
        var shape = new TrampolineShape(r, errors: false, cyclic: false);
        return shape.Within(shape.Build());
    });

    /// <summary>With checkpoints between the steps, restored with other numbers of workers, however they are compiled.</summary>
    [Fact]
    public void Restored()
    {
        var counts = new Counts();
        Gen.Int.Sample(seed => CheckRestored(seed, counts), iter: OracleDepth.Iterations(400));
        Assert.True(counts.Restores > counts.Programs / 2, $"{counts.Restores} restores of {counts.Programs}");
    }

    /// <summary>That branches share a lookup sends no row round that would not go round if each had its own, and none more often
    /// (docs/design-trampoline.md, One lookup for all branches). In how many ticks they go, and how many are in flight between two, is
    /// not said: with other operators a row may come a tick sooner or later, and meet other rows.</summary>
    [Fact]
    public void Shared_NoMoreRowsGoRound()
    {
        var (programs, share) = (0, 0);
        Gen.Int.Sample(
            seed =>
            {
                var r = new Random(seed);
                var shape = new TrampolineShape(r, errors: false, cyclic: false, alike: r.Next(4) > 0, groups: r.Next(4) == 0);
                var plan = TrampolineHarness.Resolve(shape.Build(), rounds: r.Next(4) == 0, TrampolineShape.G);
                var (apart, shared) = (Compiled(false), Compiled(true));
                if (!apart.Circuit.Operators.OfType<TrampolineOp>().Any())
                {
                    // It looks nothing up, and its rows run on their own.
                    return;
                }

                Interlocked.Increment(ref programs);
                Interlocked.Add(ref share, Of(apart).Circuit.Operators.Count == Of(shared).Circuit.Operators.Count ? 0 : 1);
                var round = new[] { apart, shared }.ToDictionary(q => q, GoesRound);
                foreach (var step in Steps(r))
                {
                    foreach (var q in new[] { apart, shared })
                    {
                        round[q].Clear();
                        foreach (var (table, row, weight) in step.Where(c => q.Inputs.ContainsKey(c.Table)))
                        {
                            q.Table(table).Push([(row, weight)]);
                        }

                        q.Step();
                    }

                    var (a, b) = (round[apart], round[shared]);
                    Assert.True(
                        b.All(row => row.Value <= a.GetValueOrDefault(row.Key)),
                        $"{b.Values.Sum()} rows instead of {a.Values.Sum()}, after {string.Join(" ", step)}\n{shape}");
                }

                CompiledQuery Compiled(bool shares) => PlanToCircuit.Compile(plan, options: new CompileOptions { TrampolineSharesLookups = shares });
                static TrampolineOp Of(CompiledQuery q) => q.Circuit.Operators.OfType<TrampolineOp>().Single();

                // How often each row is sent round in a step, whether it comes or goes.
                static Dictionary<StructuralRow, long> GoesRound(CompiledQuery q)
                {
                    var rows = new Dictionary<StructuralRow, long>();
                    var trampoline = Of(q);
                    var variable = Assert.IsType<TrampolineVariable<StructuralRow>>(Assert.Single(trampoline.Variables));
                    trampoline.AfterTick = () =>
                    {
                        foreach (var (row, weight) in variable.Written)
                        {
                            rows[row] = rows.GetValueOrDefault(row) + Math.Abs(weight.Value);
                        }
                    };
                    return rows;
                }
            },
            iter: OracleDepth.Iterations(1200));
        Assert.True(share * 3 > programs, $"{share} of {programs} programs share");
    }

    private static Counts Sample(long full, Func<Random, string> build, bool errors = false, bool cyclic = false, bool staged = false)
    {
        var counts = new Counts();
        Gen.Int.Sample(
            seed =>
            {
                var r = new Random(seed);
                Check(build(r), Steps(r, cyclic), errors, cyclic, staged, counts);
            },
            iter: OracleDepth.Iterations(full));
        Assert.True(counts.Programs * 3 > OracleDepth.Iterations(full), $"only {counts.Programs} {(staged ? "in" : "without")} rounds");
        return counts;
    }

    // ---- The steps ----

    private static object?[] Row(Random r, string table)
    {
        object? Some() => r.Next(100) < 15 ? null : r.Next(5);
        T? Of<T>(params T[] values) => values[r.Next(values.Length)];
        return table switch
        {
            "e" => [r.Next(5), r.Next(5)],
            "f" => [Some(), Some()],
            "t" => [r.Next(5), Some(), Some()],
            _ =>
            [
                Some() is int k ? (long)k : null,
                Of(null, "0.00", "1.00", "2.50", "3.00", "3.00"),
                Of(null, "a", "b", "1", "2", "z"),
                Of<double?>(null, 0.0, -0.0, 0.5, 1.0, 3.0, double.NaN),
            ],
        };
    }

    private static List<Change>[] Steps(Random r, bool cyclic = false)
    {
        var there = new List<(string Table, object?[] Row)>();

        // Many rows of one key at times.
        var many = !cyclic && r.Next(6) == 0;
        var steps = new List<Change>[cyclic ? 14 : r.Next(2, 7)];
        for (var i = 0; i < steps.Length; i++)
        {
            steps[i] = [];
            var changes = cyclic ? r.Next(1, 6) : i > 0 ? r.Next(1, 7) : r.Next(6, many ? 50 : 22);
            for (var j = 0; j < changes; j++)
            {
                if (i > 0 && r.Next(2) == 0 && there.Count > 0)
                {
                    var at = r.Next(there.Count);
                    steps[i].Add(new(there[at].Table, there[at].Row, -1));
                    there.RemoveAt(at);
                }
                else
                {
                    var table = many && i == 0 && r.Next(2) == 0 ? "t" : Names[r.Next(4)];
                    var row = many && i == 0 && table == "t" ? [r.Next(100), 1, r.Next(5)] : Row(r, table);
                    steps[i].Add(new(table, row, 1));
                    there.Add((table, row));
                }
            }
        }

        return steps;
    }

    // The rows as the circuits hold them.
    private static readonly ConcurrentDictionary<string, StructuralRow> Held = new(StringComparer.Ordinal);

    private static StructuralRow Hold(string table, object?[] row) => Held.GetOrAdd(
        table + string.Join("|", row.Select(v => v is double d ? BitConverter.DoubleToInt64Bits(d).ToString(CultureInfo.InvariantCulture) : v ?? "NULL")),
        _ =>
        {
            var q = PlanToCircuit.Compile(TrampolineHarness.Resolve($"SELECT * FROM {table}", false, TrampolineShape.G));
            q.Table(table).Push([(row, 1L)]);
            q.Step();
            return Assert.Single(q.Current).Key;
        });

    // -0.0 and 0.0 are one value.
    private static string Show(IEnumerable<KeyValuePair<StructuralRow, Z64>> rows) => string.Join(" ", rows
        .Select(r => $"({string.Join(",", Enumerable.Range(0, r.Key.Count).Select(i => r.Key[i] is double and 0.0 ? "0" : r.Key[i] ?? "NULL"))})*{r.Value.Value}")
        .Order(StringComparer.Ordinal));

    // Only a recursion that is no trampoline may keep a program on one worker (docs/design-trampoline.md, Workers).
    private static void MayBeRefused(string sql) => Assert.Contains("WITH RECURSIVE", sql, StringComparison.Ordinal);

    // ---- A program over steps, in several ways ----

    private sealed class Running : IDisposable
    {
        private readonly CompiledQuery? _one;
        private readonly ParallelStructuralCompiledQuery? _many;
        private ZSet<StructuralRow, Z64> _sum = ZSet<StructuralRow, Z64>.Empty;

        public Running(string sql, LogicalPlan plan, CompileOptions options, int workers)
        {
            if (workers > 1 && !PlanToCircuit.TryCompileParallel(plan, workers, out _many, options: options))
            {
                MayBeRefused(sql);
            }

            _one = _many is null ? PlanToCircuit.Compile(plan, options: options) : null;
        }

        public string Sum => Show(_sum);

        public int Lookups => _one!.Circuit.Operators.OfType<TrampolineOp>()
            .Sum(t => t.Circuit.Operators.Count(o => o is IIntrospectable { MetricName: "TrampolineLookup" }));

        public void Step(IEnumerable<Change> changes)
        {
            foreach (var (table, row, weight) in changes)
            {
                if (_one is not null && _one.Inputs.TryGetValue(table, out var input))
                {
                    input.Push([(row, weight)]);
                }
                else if (_many is not null && _many.Inputs.TryGetValue(table, out var sharded))
                {
                    sharded.Push([(row, weight)]);
                }
            }

            _one?.Step();
            _many?.Step();
            _sum += _one?.Current ?? _many!.Current;
        }

        public void Dispose() => _many?.Dispose();
    }

    private static void Check(string sql, List<Change>[] steps, bool errors, bool cyclic, bool staged, Counts counts)
    {
        var plan = TrampolineHarness.Resolve(sql, false, TrampolineShape.G);
        if (TrampolineHarness.Loops(plan).All(l => l.Trampoline!.Staged) != staged)
        {
            return;
        }

        Interlocked.Increment(ref counts.Programs);
        var rounds = TrampolineHarness.Resolve(sql, true, TrampolineShape.G);
        var tables = Names.ToDictionary(n => n, _ => ZSet<StructuralRow, Z64>.Empty, StringComparer.Ordinal);
        var taken = new List<(List<Change> Changes, string Expected)>();
        foreach (var step in steps)
        {
            var after = new Dictionary<string, ZSet<StructuralRow, Z64>>(tables, StringComparer.Ordinal);
            var changes = new List<Change>();
            foreach (var change in step)
            {
                // What a step that is not taken would have added is not there to be taken away.
                var held = Hold(change.Table, change.Row);
                if (change.Weight > 0 || after[change.Table].WeightOf(held).Value > 0)
                {
                    after[change.Table] += ZSet.Singleton(held, new Z64(change.Weight));
                    changes.Add(change);
                }
            }

            try
            {
                if (cyclic && IsEndless(sql, after))
                {
                    continue;
                }

                var result = TrampolineHarness.Batch(rounds, after);
                if (result.Count > 4000)
                {
                    return;
                }

                taken.Add((changes, Show(result)));
                Interlocked.Increment(ref counts.Steps);
                tables = after;
            }
            catch (ArithmeticException) when (errors)
            {
                Interlocked.Increment(ref counts.Failing);
            }
        }

        void Run(string way, LogicalPlan plan, CompileOptions options, int workers)
        {
            using var running = new Running(sql, plan, options, workers);
            if (way == "one")
            {
                Interlocked.Add(ref counts.Lookups, running.Lookups);
            }

            for (var i = 0; i < taken.Count; i++)
            {
                var got = "";
                try
                {
                    running.Step(taken[i].Changes);
                    got = running.Sum;
                }
                catch (Exception e)
                {
                    Assert.Fail($"{way}, step {i} throws {e}\n{sql}\n{Text(taken.Select(t => t.Changes))}");
                }

                Assert.True(got == taken[i].Expected, $"{way}, step {i}:\n  expected {taken[i].Expected}\n  got      {got}\n{sql}\n{Text(taken.Select(t => t.Changes))}");
            }
        }

        var optimized = PlanOptimizer.Optimize(plan);
        Run("one", plan, new CompileOptions(), 1);
        using (SpillSettings.UseStepSpill(rows: 0, forcedChunk: 2))
        {
            Run("a few rows a tick", optimized, new CompileOptions { TrampolineTickRows = 2 }, 1);
        }

        Run("two workers", plan, new CompileOptions(), 2);
        Run("three workers", optimized, new CompileOptions { TrampolineTickRows = 5, TrampolineTogether = null }, 3);
        if (!errors)
        {
            // By rounds a step can fail with a pair that never is.
            Run("rounds", rounds, new CompileOptions(), 1);
        }
    }

    private static string Text(IEnumerable<List<Change>> steps) => string.Join("\n", steps.Select(s => "  " + string.Join(" ", s)));

    // Whether something is left after more rounds than there are rows that can go round.
    private static bool IsEndless(string sql, Dictionary<string, ZSet<StructuralRow, Z64>> tables)
    {
        var limited = sql.Replace("WITH TRAMPOLINE", "WITH TRAMPOLINE (ERROR AT RECURSION LIMIT 40)", StringComparison.Ordinal);
        using var running = new Running(limited, TrampolineHarness.Resolve(limited, false, TrampolineShape.G), new CompileOptions(), 1);
        try
        {
            running.Step(tables.SelectMany(t => t.Value.Select(r => new Change(t.Key, TrampolineHarness.Values(r.Key), r.Value.Value))));
            return false;
        }
        catch (Exception e) when (e is OverflowException || (e is InvalidOperationException && e.Message.Contains("40", StringComparison.Ordinal)))
        {
            // Or there are more of one than can be counted.
            return true;
        }
    }

    // ---- With checkpoints ----

    private sealed class Program : IDisposable
    {
        private readonly CompiledProgram? _one;
        private readonly ParallelCompiledProgram? _many;

        public Program(string sql, int workers, CompileOptions options)
        {
            string[] all = [.. TrampolineHarness.Tables, TrampolineShape.G, "CREATE VIEW v AS " + sql];
            var views = new HashSet<string>(["v"], StringComparer.Ordinal);
            if (workers > 1 && !SqlProgram.TryCompileParallel(all, views, workers, out _many, ArrowSqlSnapshotCodecs.Instance, options))
            {
                MayBeRefused(sql);
            }

            _one = _many is null ? SqlProgram.Compile(all, views, ArrowSqlSnapshotCodecs.Instance, options) : null;
        }

        public bool IsOne => _one is not null;

        public string View => Show(_one is not null ? _one.Outputs["v"].CurrentView : _many!.Outputs["v"].CurrentView);

        public void Step(List<Change> step)
        {
            foreach (var (table, row, weight) in step)
            {
                switch (_one, weight > 0)
                {
                    case (not null, true):
                        _one.Table(table).Insert(row);
                        break;
                    case (not null, false):
                        _one.Table(table).Delete(row);
                        break;
                    case (null, true):
                        _many!.Table(table).Insert(row);
                        break;
                    default:
                        _many!.Table(table).Delete(row);
                        break;
                }
            }

            _one?.Step();
            _many?.Step();
        }

        public void Save(InMemoryTableFileSystem files)
        {
            if (_one is not null)
            {
                Snapshot.WriteAsync(_one.Circuit, files).AsTask().GetAwaiter().GetResult();
            }
            else
            {
                ParallelSnapshot.WriteAsync(_many!.Circuit, files).AsTask().GetAwaiter().GetResult();
            }
        }

        public void Load(InMemoryTableFileSystem files, bool otherWorkers)
        {
            if (_one is not null)
            {
                Snapshot.ReadAsync(_one.Circuit, files).AsTask().GetAwaiter().GetResult();
                return;
            }

            if (otherWorkers)
            {
                ParallelReshard.RewriteAsync(files, _many!).AsTask().GetAwaiter().GetResult();
            }

            ParallelSnapshot.ReadAsync(_many!.Circuit, files).AsTask().GetAwaiter().GetResult();
        }

        public void Dispose() => _many?.Dispose();
    }

    private static void CheckRestored(int seed, Counts counts)
    {
        var r = new Random(seed);
        var shape = new TrampolineShape(r, errors: false, cyclic: false, alike: r.Next(2) == 0, groups: r.Next(3) == 0);
        var sql = shape.Build();
        if (r.Next(2) == 0)
        {
            sql = shape.Within(sql);
        }

        var rounds = TrampolineHarness.Resolve(sql, true, TrampolineShape.G);
        var steps = Steps(r);
        var tables = Names.ToDictionary(n => n, _ => ZSet<StructuralRow, Z64>.Empty, StringComparer.Ordinal);
        var expected = new List<string>();
        foreach (var step in steps)
        {
            // An input takes no row away that is not there.
            step.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            foreach (var (table, row, weight) in step)
            {
                tables[table] += ZSet.Singleton(Hold(table, row), new Z64(weight));
            }

            var result = TrampolineHarness.Batch(rounds, tables);
            if (result.Count > 3000)
            {
                return;
            }

            expected.Add(Show(result));
        }

        Interlocked.Increment(ref counts.Programs);
        bool Either() => r.Next(2) == 0;
        var options = new CompileOptions
        {
            BroadcastSmallDimensionJoins = Either(),
            TrampolineTickRows = Either() ? 3 : 1 << 16,
            TraceFamily = r.Next(4) == 0 ? TraceFamily.Spine : TraceFamily.Flat,
            RelationRowCounts = Either() ? null : new Dictionary<string, long> { ["e"] = 10, ["f"] = 10, ["g"] = 10, ["t"] = 100_000_000 },
            EliminateDeadColumns = Either(),
            TypeEligibleProgramViews = Either(),
            ShareArrangements = Either(),
            CoalesceJoinExchange = Either(),
        };
        using var spill = r.Next(3) == 0 ? SpillSettings.UseStepSpill(rows: 0, forcedChunk: 2) : null;
        var workers = r.Next(4) == 0 ? 1 : r.Next(2, 6);
        var how = new StringBuilder(sql).Append('\n').Append(options).Append(CultureInfo.InvariantCulture, $"\nspilling {spill is not null}, {workers} workers");
        var program = new Program(sql, workers, options);
        workers = program.IsOne ? 1 : workers;
        try
        {
            for (var i = 0; i < steps.Length; i++)
            {
                try
                {
                    program.Step(steps[i]);
                }
                catch (Exception e)
                {
                    Assert.Fail($"step {i} throws {e}\n{how}\n{Text(steps)}");
                }

                Assert.True(program.View == expected[i], $"step {i}:\n  expected {expected[i]}\n  got      {program.View}\n{how}\n{Text(steps)}");
                if (i + 1 < steps.Length && Either())
                {
                    var files = new InMemoryTableFileSystem();
                    program.Save(files);
                    program.Dispose();

                    // One worker's checkpoint is another format, and the spine's is of the workers it was written with.
                    var now = workers == 1 || options.TraceFamily == TraceFamily.Spine ? workers : r.Next(2, 6);
                    how.Append(CultureInfo.InvariantCulture, $", {now} after step {i}");
                    program = new Program(sql, now, options);
                    program.Load(files, now != workers);
                    workers = now;
                    Interlocked.Increment(ref counts.Restores);
                    Assert.True(program.View == expected[i], $"restored after step {i}:\n  expected {expected[i]}\n  got      {program.View}\n{how}\n{Text(steps)}");
                }
            }
        }
        finally
        {
            program.Dispose();
        }
    }
}
