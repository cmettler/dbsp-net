// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Property-based "incremental ≡ batch" oracle for recursive CTEs, the test of
/// record for the nested fixpoint circuit. Drives random sequences of edge
/// inserts <b>and deletes</b> through the canonical transitive-closure query and
/// asserts, after every tick, that the accumulated output equals the batch
/// transitive closure of the current edge set. Exercises the retraction path
/// that the hand-written cases only spot-check — and is the safety net for the
/// loop's incremental work across steps.
/// </summary>
public class RecursiveCtePbtTests
{
    private const string ReachQuery =
        "WITH RECURSIVE reach AS ( " +
        "    SELECT src, dst FROM edges " +
        "    UNION ALL " +
        "    SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src) " +
        "SELECT src, dst FROM reach";

    private static CompiledQuery CompileReach(TraceFamily traceFamily)
    {
        var catalog = new Catalog();
        var resolver = new Resolver(catalog);
        resolver.Resolve(Parser.ParseStatement("CREATE TABLE edges (src INT NOT NULL, dst INT NOT NULL)"));
        var plan = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(ReachQuery))).Query;
        return PlanToCircuit.Compile(plan, snapshotCodecs: null, new CompileOptions { TraceFamily = traceFamily });
    }

    [Fact]
    public void TransitiveClosure_RandomInsertDeleteTicks_EqualsBatchEachTick_Flat() =>
        RunInsertDeleteProperty(TraceFamily.Flat);

    // Same oracle over the spine import-trace family — the LSM batches must
    // integrate and consolidate identically to the flat dictionary.
    [Fact]
    public void TransitiveClosure_RandomInsertDeleteTicks_EqualsBatchEachTick_Spine() =>
        RunInsertDeleteProperty(TraceFamily.Spine);

    private static void RunInsertDeleteProperty(TraceFamily traceFamily)
    {
        // Small node space so closures are dense and cyclic; each op is an
        // edge plus an insert(true)/delete(false) flag, applied with set-guards
        // at run time so the circuit only ever sees clean +1 / -1 transitions.
        // Deletes are biased to fire often (2-in-5 ops) so the retraction /
        // re-derivation path is exercised heavily, not just inserts.
        var genNode = Gen.Int[0, 4];
        var genIsInsert = Gen.Int[0, 4].Select(n => n < 3); // ~3/5 inserts, 2/5 deletes
        var genOp = Gen.Select(genNode, genNode, genIsInsert);
        var genPlan = genOp.Array[0, 5].Array[1, 8];

        genPlan.Sample(plan =>
        {
            var q = CompileReach(traceFamily);
            var edges = new HashSet<(int Src, int Dst)>();
            var accumulated = new Dictionary<(int, int), long>();

            foreach (var tick in plan)
            {
                foreach (var (src, dst, insert) in tick)
                {
                    if (insert)
                    {
                        if (edges.Add((src, dst)))
                        {
                            q.Table("edges").Insert(src, dst);
                        }
                    }
                    else if (edges.Remove((src, dst)))
                    {
                        q.Table("edges").Delete(src, dst);
                    }
                }

                q.Step();
                foreach (var (row, w) in q.Current)
                {
                    var key = ((int)row[0]!, (int)row[1]!);
                    accumulated[key] = accumulated.GetValueOrDefault(key) + w.Value;
                }

                // Set semantics: every accumulated row settles at weight 0 or 1.
                if (!accumulated.Values.All(v => v is 0 or 1))
                {
                    return false;
                }

                var live = accumulated.Where(kv => kv.Value == 1).Select(kv => kv.Key).ToHashSet();
                if (!live.SetEquals(BatchTransitiveClosure(edges)))
                {
                    return false;
                }
            }

            return true;
        }, iter: 2000);
    }

    /// <summary>
    /// Inputs that hold a row more than once: a step may raise or lower a row's count without changing whether it is
    /// there, and by two as well as by one. The recursion is over the rows that are there.
    /// </summary>
    [Theory]
    [InlineData(TraceFamily.Flat, false)]
    [InlineData(TraceFamily.Spine, true)]
    public void TransitiveClosure_OverMultisets_RandomWeightChanges_EqualsBatchEachTick(TraceFamily traceFamily, bool optimized)
    {
        const string Query =
            "WITH RECURSIVE r AS (SELECT src, dst FROM edges UNION ALL SELECT r.src, h.dst FROM r JOIN hops h ON r.dst = h.src) SELECT src, dst FROM r";
        string[] tables = ["edges", "hops"];
        var genOp = Gen.Select(Gen.Int[0, 1], Gen.Int[0, 3], Gen.Int[0, 3], Gen.OneOfConst(-2, -1, 1, 2));
        genOp.Array[0, 8].Array[1, 8].Sample(plan =>
        {
            var resolver = new Resolver(new Catalog());
            foreach (var table in tables)
            {
                resolver.Resolve(Parser.ParseStatement($"CREATE TABLE {table} (src INT NOT NULL, dst INT NOT NULL)"));
            }

            var resolved = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(Query))).Query;
            var q = PlanToCircuit.Compile(
                optimized ? PlanOptimizer.Optimize(resolved) : resolved, snapshotCodecs: null, new CompileOptions { TraceFamily = traceFamily });
            var counts = new[] { new Dictionary<(int Src, int Dst), int>(), new Dictionary<(int Src, int Dst), int>() };
            var accumulated = new Dictionary<(int, int), long>();
            foreach (var tick in plan)
            {
                foreach (var (input, src, dst, change) in tick)
                {
                    var held = counts[input].GetValueOrDefault((src, dst));
                    var next = Math.Clamp(held + change, 0, 3);
                    counts[input][(src, dst)] = next;
                    for (var i = held; i != next; i += Math.Sign(next - held))
                    {
                        if (next > held)
                        {
                            q.Table(tables[input]).Insert(src, dst);
                        }
                        else
                        {
                            q.Table(tables[input]).Delete(src, dst);
                        }
                    }
                }

                q.Step();
                foreach (var (row, w) in q.Current)
                {
                    var key = ((int)row[0]!, (int)row[1]!);
                    accumulated[key] = accumulated.GetValueOrDefault(key) + w.Value;
                }

                var there = counts.Select(c => c.Where(e => e.Value > 0).Select(e => e.Key).ToHashSet()).ToArray();
                var reached = new HashSet<(int Src, int Dst)>(there[0]);
                for (var before = -1; before != reached.Count;)
                {
                    before = reached.Count;
                    reached.UnionWith((from r in reached from h in there[1] where r.Dst == h.Src select (r.Src, h.Dst)).ToArray());
                }

                if (!accumulated.Values.All(v => v is 0 or 1)
                    || !accumulated.Where(e => e.Value == 1).Select(e => e.Key).ToHashSet().SetEquals(reached))
                {
                    return false;
                }
            }

            return true;
        }, iter: 1000);
    }

    // Recursions whose body reads an occurrence more than once, each with the
    // tables its ticks change. Every one of them is maintained wrongly by a
    // driver that binds all occurrences of a source to the same value: the
    // frontier joined with itself misses frontier ⋈ R, and a branch evaluated
    // with every input set to its delta misses ΔA ⋈ B.
    public static TheoryData<string, string[], string> Shapes => new()
    {
        // Non-linear transitive closure: tc ⋈ tc.
        {
            "nonlinear",
            ["edges"],
            "WITH RECURSIVE tc AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION ALL " +
            "    SELECT a.src, b.dst FROM tc a JOIN tc b ON a.dst = b.src) " +
            "SELECT src, dst FROM tc"
        },
        // Same generation: the step reads two inputs around the self-reference.
        {
            "same-generation",
            ["flat", "up", "down"],
            "WITH RECURSIVE sg AS ( " +
            "    SELECT src, dst FROM flat " +
            "    UNION ALL " +
            "    SELECT u.src, d.dst FROM up u JOIN sg ON u.dst = sg.src JOIN down d ON sg.dst = d.src) " +
            "SELECT src, dst FROM sg"
        },
        // One table twice in the base (paths of length two or more).
        {
            "self-join-base",
            ["edges"],
            "WITH RECURSIVE p AS ( " +
            "    SELECT a.src, b.dst FROM edges a JOIN edges b ON a.dst = b.src " +
            "    UNION ALL " +
            "    SELECT p.src, e.dst FROM p JOIN edges e ON p.dst = e.src) " +
            "SELECT src, dst FROM p"
        },
        // Two self-references and an input in one branch.
        {
            "nonlinear-through-edge",
            ["edges", "links"],
            "WITH RECURSIVE r AS ( " +
            "    SELECT src, dst FROM links " +
            "    UNION ALL " +
            "    SELECT a.src, b.dst FROM r a JOIN edges e ON a.dst = e.src JOIN r b ON e.dst = b.src) " +
            "SELECT src, dst FROM r"
        },
        // UNION, and an aggregate the step reads beside the recursion: it compiles in front of
        // the loop, and its retractions (a deleted maximum) enter the loop as changes.
        {
            "union-hoisted-aggregate",
            ["edges"],
            "WITH RECURSIVE far AS ( " +
            "    SELECT src, dst FROM edges " +
            "    UNION " +
            "    SELECT f.src, m.dst FROM far f JOIN (SELECT src, MAX(dst) AS dst FROM edges GROUP BY src) m " +
            "    ON f.dst = m.src) " +
            "SELECT src, dst FROM far"
        },
        // An ordinary CTE in the WITH RECURSIVE clause, read by the base and the step.
        {
            "ordinary-cte-beside",
            ["edges"],
            "WITH RECURSIVE e AS (SELECT src, dst FROM edges WHERE src <> dst), r AS ( " +
            "    SELECT src, dst FROM e " +
            "    UNION ALL " +
            "    SELECT r.src, e.dst FROM r JOIN e ON r.dst = e.src) " +
            "SELECT src, dst FROM r"
        },
        // The self-reference inside a derived table of the step.
        {
            "derived-table-step",
            ["edges", "links"],
            "WITH RECURSIVE r AS ( " +
            "    SELECT src, dst FROM links " +
            "    UNION ALL " +
            "    SELECT d.src, d.dst FROM (SELECT r.src, e.dst FROM r JOIN edges e ON r.dst = e.src " +
            "    WHERE r.src <> e.dst) AS d) " +
            "SELECT src, dst FROM r"
        },
        // Where the step reads the recursion: negation of an input (a correlated NOT EXISTS).
        {
            "not-exists-on-an-input",
            ["starts", "edges", "blocked"],
            "WITH RECURSIVE r AS ( " +
            "    SELECT src AS n FROM starts " +
            "    UNION " +
            "    SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src " +
            "    WHERE NOT EXISTS (SELECT 1 FROM blocked b WHERE b.src = e.dst)) " +
            "SELECT n FROM r"
        },
        // IN with the recursion in the subquery.
        {
            "in-the-recursion",
            ["edges"],
            "WITH RECURSIVE r AS ( " +
            "    SELECT src AS n FROM edges WHERE src = 0 " +
            "    UNION " +
            "    SELECT dst AS n FROM edges WHERE src IN (SELECT n FROM r)) " +
            "SELECT n FROM r"
        },
        // MIN over the recursion: shortest distances, read back by the next iteration.
        {
            "min-distance",
            ["starts", "edges"],
            "WITH RECURSIVE d AS ( " +
            "    SELECT src AS n, 0 AS dist FROM starts " +
            "    UNION " +
            "    SELECT e.dst AS n, MIN(d.dist + 1) AS dist FROM d JOIN edges e ON d.n = e.src GROUP BY e.dst) " +
            "SELECT n, MIN(dist) AS dist FROM d GROUP BY n"
        },
        // A LEFT JOIN of the recursion: a row with no link is padded.
        {
            "left-join",
            ["starts", "links"],
            "WITH RECURSIVE r AS ( " +
            "    SELECT src AS n, 0 AS d FROM starts " +
            "    UNION " +
            "    SELECT r.n, COALESCE(l.dst, -1) AS d FROM r LEFT JOIN links l ON r.d = l.src WHERE r.d >= 0) " +
            "SELECT n, d FROM r"
        },
        // A FULL JOIN of the recursion and an input: both sides padded.
        {
            "full-join",
            ["starts", "links"],
            "WITH RECURSIVE r AS ( " +
            "    SELECT src AS n FROM starts " +
            "    UNION " +
            "    SELECT COALESCE(l.dst, r.n) AS n FROM r FULL JOIN links l ON r.n = l.src) " +
            "SELECT n FROM r"
        },
        // A global aggregate of the recursion in a scalar subquery (its empty-set row is NULL).
        {
            "scalar-subquery",
            ["starts", "edges"],
            "WITH RECURSIVE r AS ( " +
            "    SELECT src AS n FROM starts " +
            "    UNION " +
            "    SELECT e.dst AS n FROM r JOIN edges e ON r.n = e.src WHERE e.dst > (SELECT MIN(n) FROM r)) " +
            "SELECT n FROM r"
        },
        // A correlated scalar subquery over the recursion.
        {
            "correlated-scalar-subquery",
            ["starts", "edges"],
            "WITH RECURSIVE r AS ( " +
            "    SELECT src AS n FROM starts " +
            "    UNION " +
            "    SELECT e.dst AS n FROM edges e " +
            "    WHERE e.dst > (SELECT MIN(r2.n) FROM r r2 WHERE r2.n = e.src)) " +
            "SELECT n FROM r"
        },

        // WITH MUTUALLY RECURSIVE (Materialize's): bindings updated in order, each a multiset unless its
        // body says otherwise.

        // Paths of odd and of even length, each read by the other: odd a set, even the multiset of
        // its derivations.
        {
            "mutual-even-odd",
            ["edges"],
            "WITH MUTUALLY RECURSIVE " +
            "    odd (src INT, dst INT) AS ( " +
            "        SELECT src, dst FROM edges " +
            "        UNION " +
            "        SELECT e.src, v.dst FROM edges e JOIN even v ON e.dst = v.src), " +
            "    even (src INT, dst INT) AS (SELECT e.src, o.dst FROM edges e JOIN odd o ON e.dst = o.src) " +
            "SELECT src, dst, 1 AS parity FROM odd UNION ALL SELECT src, dst, 0 AS parity FROM even"
        },
        // A later binding negates an earlier one, which never reads it back.
        {
            "mutual-negation-of-an-earlier-binding",
            ["starts", "edges"],
            "WITH MUTUALLY RECURSIVE " +
            "    reach (src INT, dst INT) AS ( " +
            "        SELECT src, dst FROM edges " +
            "        UNION " +
            "        SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src), " +
            "    unreached (src INT, dst INT) AS ( " +
            "        SELECT s.src, s.dst FROM starts s " +
            "        WHERE NOT EXISTS (SELECT 1 FROM reach r WHERE r.src = s.src AND r.dst = s.dst)) " +
            "SELECT src, dst FROM unreached"
        },
        // An aggregate of one binding read by another.
        {
            "mutual-aggregate",
            ["edges"],
            "WITH MUTUALLY RECURSIVE " +
            "    reach (src INT, dst INT) AS ( " +
            "        SELECT src, dst FROM edges " +
            "        UNION " +
            "        SELECT r.src, e.dst FROM reach r JOIN edges e ON r.dst = e.src), " +
            "    fan (src INT, n BIGINT) AS (SELECT src, COUNT(*) FROM reach GROUP BY src), " +
            "    hubs (src INT) AS (SELECT src FROM fan WHERE n >= 3) " +
            "SELECT src, n FROM fan WHERE src IN (SELECT src FROM hubs)"
        },
        // The multiset of walks of up to three edges: without the rounds it would never converge on a cycle.
        {
            "mutual-bag-rounds",
            ["edges"],
            "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 3) " +
            "    walk (src INT, dst INT) AS ( " +
            "        SELECT src, dst FROM edges " +
            "        UNION ALL " +
            "        SELECT w.src, e.dst FROM walk w JOIN edges e ON w.dst = e.src) " +
            "SELECT src, dst FROM walk"
        },
        // Two rounds, where the order of the updates shows: q reads p's value of the same iteration.
        {
            "mutual-rounds-order",
            ["edges", "links"],
            "WITH MUTUALLY RECURSIVE (RETURN AT RECURSION LIMIT 2) " +
            "    p (src INT, dst INT) AS ( " +
            "        SELECT src, dst FROM edges " +
            "        UNION " +
            "        SELECT q.src, e.dst FROM q JOIN edges e ON q.dst = e.src), " +
            "    q (src INT, dst INT) AS (SELECT p.src, l.dst FROM p JOIN links l ON p.dst = l.src) " +
            "SELECT src, dst FROM q"
        },
        // A binding that reads a later one, which reads no binding.
        {
            "mutual-forward-non-recursive",
            ["edges", "links"],
            "WITH MUTUALLY RECURSIVE " +
            "    b (src INT, dst INT) AS (SELECT a.src, l.dst FROM a JOIN links l ON a.dst = l.src), " +
            "    a (src INT, dst INT) AS (SELECT src, dst FROM edges) " +
            "SELECT src, dst FROM b"
        },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    [Trait("Category", OracleDepth.Category)]
    public void Shape_RandomInsertDeleteTicks_EqualsBatchEachTick_Flat(string name, string[] tables, string sql) =>
        RunShapeProperty(name, tables, sql, TraceFamily.Flat, optimize: false);

    [Theory]
    [MemberData(nameof(Shapes))]
    [Trait("Category", OracleDepth.Category)]
    public void Shape_RandomInsertDeleteTicks_EqualsBatchEachTick_SpineOptimized(string name, string[] tables, string sql) =>
        RunShapeProperty(name, tables, sql, TraceFamily.Spine, optimize: true);

    // The loop on one worker, what is around it on all of them.
    [Theory]
    [MemberData(nameof(Shapes))]
    [Trait("Category", OracleDepth.Category)]
    public void Shape_RandomInsertDeleteTicks_EqualsBatchEachTick_OnThreeWorkers(string name, string[] tables, string sql) =>
        RunShapeProperty(name, tables, sql, TraceFamily.Flat, optimize: true, workers: 3);

    // The batch side evaluates the recursive CTE as its least fixpoint by naive
    // iteration (BatchPlanEvaluator), which shares no code with the circuit.
    private static void RunShapeProperty(
        string name, string[] tables, string sql, TraceFamily traceFamily, bool optimize, int workers = 1)
    {
        var genTable = Gen.Int[0, tables.Length - 1];
        var genNode = Gen.Int[0, 4];
        var genIsInsert = Gen.Int[0, 4].Select(n => n < 3); // ~3/5 inserts, 2/5 deletes
        var genOp = Gen.Select(genTable, genNode, genNode, genIsInsert);
        var genPlan = genOp.Array[0, 6].Array[1, 8];

        genPlan.Sample(plan =>
        {
            var catalog = new Catalog();
            var resolver = new Resolver(catalog);
            foreach (var table in tables)
            {
                resolver.Resolve(Parser.ParseStatement($"CREATE TABLE {table} (src INT NOT NULL, dst INT NOT NULL)"));
            }

            var logical = ((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query;
            var compiled = optimize ? PlanOptimizer.Optimize(logical) : logical;
            var options = new CompileOptions { TraceFamily = traceFamily };
            ParallelStructuralCompiledQuery? many = null;
            Assert.True(workers == 1 || PlanToCircuit.TryCompileParallel(compiled, workers, out many, options: options), "refused");
            using var stopped = many;
            var one = many is null ? PlanToCircuit.Compile(compiled, snapshotCodecs: null, options) : null;

            var contents = tables.ToDictionary(t => t, _ => new HashSet<(int Src, int Dst)>(), StringComparer.Ordinal);
            var accumulated = ZSet<StructuralRow, Z64>.Empty;
            foreach (var tick in plan)
            {
                foreach (var (t, src, dst, insert) in tick)
                {
                    var table = tables[t];
                    if (insert)
                    {
                        if (contents[table].Add((src, dst)))
                        {
                            many?.Table(table).Insert(src, dst);
                            one?.Table(table).Insert(src, dst);
                        }
                    }
                    else if (contents[table].Remove((src, dst)))
                    {
                        many?.Table(table).Delete(src, dst);
                        one?.Table(table).Delete(src, dst);
                    }
                }

                many?.Step();
                one?.Step();
                accumulated += many?.Current ?? one!.Current;

                var states = contents.ToDictionary(
                    kv => kv.Key,
                    kv => ZSet.FromEntries(kv.Value.Select(e => (new StructuralRow([e.Src, e.Dst]), Z64.One))),
                    StringComparer.Ordinal);
                var batch = BatchPlanEvaluator.Evaluate(
                    logical, new BatchEvalContext(states, new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
                if (!accumulated.Equals(batch))
                {
                    Console.Error.WriteLine($"{name} ({traceFamily}, optimize={optimize}, workers={workers})");
                    Console.Error.WriteLine("tables: " + string.Join("; ", contents.Select(kv =>
                        kv.Key + " " + string.Join(" ", kv.Value.Order().Select(e => $"{e.Src}->{e.Dst}")))));
                    Console.Error.WriteLine("accumulated (circuit): " + accumulated);
                    Console.Error.WriteLine("batch       (oracle):  " + batch);
                    return false;
                }
            }

            return true;
        }, iter: OracleDepth.Iterations(workers == 1 ? 500 : 200));
    }

    // Programs whose recursive view reads a view that is no output and is read
    // once. The compiler inlines such a view at its reference; in a recursive
    // body that reference compiles in front of the loop, which imports it as it
    // imports a table. Before, the body found no stream for it and the compile
    // failed with a KeyNotFoundException.
    public static TheoryData<string, string[], string[]> ProgramShapes => new()
    {
        // A WITH MUTUALLY RECURSIVE view, read by another.
        {
            "mutual-in-a-view",
            ["edges", "links"],
            [
                "CREATE VIEW parity AS WITH MUTUALLY RECURSIVE " +
                "    odd (src INT, dst INT) AS ( " +
                "        SELECT src, dst FROM edges " +
                "        UNION " +
                "        SELECT e.src, v.dst FROM edges e JOIN even v ON e.dst = v.src), " +
                "    even (src INT, dst INT) AS (SELECT DISTINCT e.src, o.dst FROM edges e JOIN odd o ON e.dst = o.src) " +
                "SELECT src, dst FROM even",
                "CREATE VIEW hopped AS SELECT p.src, l.dst FROM parity p JOIN links l ON p.dst = l.src",
            ]
        },
        // The step reads a join of two tables through a view.
        {
            "view-read-once-in-the-step",
            ["edges", "links"],
            [
                "CREATE VIEW hop AS SELECT a.src, b.dst FROM edges a JOIN links b ON a.dst = b.src",
                "CREATE VIEW reach AS WITH RECURSIVE r AS ( " +
                "    SELECT src, dst FROM edges " +
                "    UNION ALL " +
                "    SELECT r.src, hop.dst FROM r JOIN hop ON r.dst = hop.src) " +
                "SELECT src, dst FROM r",
            ]
        },
        // The base reads a view of a view, both inlined.
        {
            "views-read-once-in-the-base",
            ["edges", "links"],
            [
                "CREATE VIEW loops AS SELECT src, dst FROM links WHERE src <> dst",
                "CREATE VIEW starts AS SELECT l.src, e.dst FROM loops l JOIN edges e ON l.dst = e.src",
                "CREATE VIEW reach AS WITH RECURSIVE r AS ( " +
                "    SELECT src, dst FROM starts " +
                "    UNION ALL " +
                "    SELECT r.src, e.dst FROM r JOIN edges e ON r.dst = e.src) " +
                "SELECT src, dst FROM r",
            ]
        },
    };

    [Theory]
    [MemberData(nameof(ProgramShapes))]
    [Trait("Category", OracleDepth.Category)]
    public void ProgramShape_RandomInsertDeleteTicks_EqualsBatchEachTick_Flat(string name, string[] tables, string[] views) =>
        RunProgramProperty(name, tables, views, TraceFamily.Flat);

    [Theory]
    [MemberData(nameof(ProgramShapes))]
    [Trait("Category", OracleDepth.Category)]
    public void ProgramShape_RandomInsertDeleteTicks_EqualsBatchEachTick_Spine(string name, string[] tables, string[] views) =>
        RunProgramProperty(name, tables, views, TraceFamily.Spine);

    [Theory]
    [MemberData(nameof(ProgramShapes))]
    [Trait("Category", OracleDepth.Category)]
    public void ProgramShape_RandomInsertDeleteTicks_EqualsBatchEachTick_OnThreeWorkers(string name, string[] tables, string[] views) =>
        RunProgramProperty(name, tables, views, TraceFamily.Flat, workers: 3);

    // The last view is the program's only output. The batch side evaluates every
    // view in order with BatchPlanEvaluator, each reading the ones before it.
    private static void RunProgramProperty(string name, string[] tables, string[] views, TraceFamily traceFamily, int workers = 1)
    {
        string[] statements = [.. tables.Select(t => $"CREATE TABLE {t} (src INT NOT NULL, dst INT NOT NULL)"), .. views];
        var output = SqlProgram.Resolve(statements, new HashSet<string>(StringComparer.Ordinal)).Views[^1].ViewName;
        var outputs = new HashSet<string>([output], StringComparer.Ordinal);
        var resolved = SqlProgram.Resolve(statements, outputs);

        var genTable = Gen.Int[0, tables.Length - 1];
        var genNode = Gen.Int[0, 4];
        var genIsInsert = Gen.Int[0, 4].Select(n => n < 3); // ~3/5 inserts, 2/5 deletes
        var genOp = Gen.Select(genTable, genNode, genNode, genIsInsert);
        var genPlan = genOp.Array[0, 6].Array[1, 8];

        genPlan.Sample(plan =>
        {
            var options = new CompileOptions { TraceFamily = traceFamily };
            ParallelCompiledProgram? many = null;
            Assert.True(workers == 1 || SqlProgram.TryCompileParallel(statements, outputs, workers, out many, options: options), "refused");
            using var stopped = many;
            var one = many is null ? SqlProgram.Compile(statements, outputs, options: options) : null;
            var contents = tables.ToDictionary(t => t, _ => new HashSet<(int Src, int Dst)>(), StringComparer.Ordinal);
            foreach (var tick in plan)
            {
                foreach (var (t, src, dst, insert) in tick)
                {
                    var table = tables[t];
                    if (insert)
                    {
                        if (contents[table].Add((src, dst)))
                        {
                            many?.Table(table).Insert(src, dst);
                            one?.Table(table).Insert(src, dst);
                        }
                    }
                    else if (contents[table].Remove((src, dst)))
                    {
                        many?.Table(table).Delete(src, dst);
                        one?.Table(table).Delete(src, dst);
                    }
                }

                many?.Step();
                one?.Step();

                var states = contents.ToDictionary(
                    kv => kv.Key,
                    kv => ZSet.FromEntries(kv.Value.Select(e => (new StructuralRow([e.Src, e.Dst]), Z64.One))),
                    StringComparer.Ordinal);
                foreach (var view in resolved.Views)
                {
                    states[view.ViewName] = BatchPlanEvaluator.Evaluate(
                        view.Query, new BatchEvalContext(states, new Dictionary<CteRef, ZSet<StructuralRow, Z64>>()));
                }

                var actual = many?.Outputs[output].CurrentView ?? one!.Outputs[output].CurrentView;
                if (!actual.Equals(states[output]))
                {
                    Console.Error.WriteLine($"{name} ({traceFamily}, workers={workers})");
                    Console.Error.WriteLine("tables: " + string.Join("; ", contents.Select(kv =>
                        kv.Key + " " + string.Join(" ", kv.Value.Order().Select(e => $"{e.Src}->{e.Dst}")))));
                    Console.Error.WriteLine("program (circuit): " + actual);
                    Console.Error.WriteLine("batch   (oracle):  " + states[output]);
                    return false;
                }
            }

            return true;
        }, iter: OracleDepth.Iterations(workers == 1 ? 300 : 200));
    }

    private static HashSet<(int, int)> BatchTransitiveClosure(IEnumerable<(int Src, int Dst)> edges)
    {
        var e = edges.ToHashSet();
        var tc = new HashSet<(int, int)>(e);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (a, b) in tc.ToList())
            {
                foreach (var (c, d) in e)
                {
                    if (b == c && tc.Add((a, d)))
                    {
                        changed = true;
                    }
                }
            }
        }

        return tc;
    }
}
