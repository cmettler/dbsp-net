// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using Clast.DatabaseDecimal.Values;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Plan;
using DbspNet.Sql.TypeSystem;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// ASOF joins against DuckDB 2.0.1 (docs/design-asof-join.md), under <see cref="SqlDialect.DuckDb"/>: after every step
/// of random multiset inserts and deletes into both sides, every compile path (the plan as written, structural, spine,
/// optimized, typed rows where the typed compiler takes the plan, parallel structural and parallel typed on two workers,
/// a program and a parallel program) and the batch oracle give DuckDB's rows. DuckDB picks any of the right rows at the best time (its plans differ, and its threads
/// make one plan differ from run to run), so a view is compared twice: without the right row's other columns, with
/// DuckDB's ASOF join itself; and whole, with a LATERAL query of DuckDB's that states DbspNet's rule (the greatest right
/// row: its columns descending, NULL last). The values are few, so rows tie, repeat, miss and are NULL. Each comparison,
/// INNER and LEFT, runs over each time type: INTEGER, DOUBLE with NaN, -0.0 and infinities, a DATE against a TIMESTAMP,
/// two DECIMALs, VARCHAR.
/// </summary>
public class AsofJoinDuckDbTests
{
    private static readonly string[] Ops = [">=", ">", "<=", "<"];

    /// <summary>A family of time values: the column types, and each side's values as DbspNet's input and as SQL; a time
    /// is compared as its text (<see cref="Shown"/>).</summary>
    private sealed record Family(string LeftType, string RightType, (object? Value, string Sql)[] Left, (object? Value, string Sql)[] Right)
    {
        /// <summary>A time's text in both engines: a DOUBLE plus 0.0 first, as DbspNet writes -0.0 as 0.0 (DuckDB
        /// as -0.0, docs/design-hugeint.md).</summary>
        public string Shown(string column) =>
            LeftType == "DOUBLE" ? $"CAST({column} + 0.0 AS VARCHAR)" : $"CAST({column} AS VARCHAR)";
    }

    private static readonly Dictionary<string, Family> Families = new(StringComparer.Ordinal)
    {
        ["int"] = new("INT", "INT", Ints(), Ints()),
        ["double"] = new(
            "DOUBLE",
            "DOUBLE",
            [(null, "NULL"), (double.NaN, "'nan'::DOUBLE"), (-0.0, "'-0.0'::DOUBLE"), (double.NegativeInfinity, "'-inf'::DOUBLE"),
                (double.PositiveInfinity, "'inf'::DOUBLE"), (1.5, "1.5::DOUBLE"), (2.0, "2.0::DOUBLE"), (3.0, "3.0::DOUBLE")],

            // 0.0 on the right only: a row with -0.0 and one with 0.0 are one row of DbspNet's (equal values).
            [(null, "NULL"), (double.NaN, "'nan'::DOUBLE"), (0.0, "0.0::DOUBLE"), (double.NegativeInfinity, "'-inf'::DOUBLE"),
                (double.PositiveInfinity, "'inf'::DOUBLE"), (1.5, "1.5::DOUBLE"), (2.0, "2.0::DOUBLE"), (2.5, "2.5::DOUBLE")]),
        ["date-timestamp"] = new(
            "DATE",
            "TIMESTAMP",
            [(null, "NULL"), Date("2024-01-01"), Date("2024-01-02"), Date("2024-01-03")],
            [(null, "NULL"), Ts("2024-01-01 00:00:00"), Ts("2024-01-01 12:00:00"), Ts("2024-01-02 00:00:00"),
                Ts("2024-01-02 23:59:59"), Ts("2024-01-03 00:00:00")]),
        ["decimal"] = new(
            "DECIMAL(5,2)",
            "DECIMAL(4,1)",
            [(null, "NULL"), Dec(125, "1.25"), Dec(120, "1.20"), Dec(130, "1.30"), Dec(200, "2.00")],
            [(null, "NULL"), Dec(12, "1.2"), Dec(13, "1.3"), Dec(20, "2.0"), Dec(5, "0.5")]),
        ["varchar"] = new("VARCHAR", "VARCHAR", Texts(), Texts()),
    };

    /// <summary>The ON of each case, <c>{op}</c> the comparison; <c>{flip}</c> it written the other way round.</summary>
    private static readonly Dictionary<string, string> Cases = new(StringComparer.Ordinal)
    {
        ["key"] = "l.k = r.k AND l.t {op} r.t",
        ["null-safe-key"] = "l.k IS NOT DISTINCT FROM r.k AND l.t {op} r.t",
        ["no-key"] = "l.t {op} r.t",
        ["residual"] = "l.k = r.k AND l.t {op} r.t AND (l.id + r.v) % 3 <> 0",
        ["one-side-conjuncts"] = "l.k = r.k AND l.t {op} r.t AND r.v <> 1 AND l.id <> 0",
        ["reversed"] = "r.k = l.k AND r.t {flip} l.t",

        // Keys declared NOT NULL: no NULL-key bypass, so the typed compilers take these (and every case without a key).
        ["not-null-key"] = "l.k = r.k AND l.t {op} r.t",
        ["not-null-key-residual"] = "l.k = r.k AND l.t {op} r.t AND (l.id + r.v) % 3 <> 0",
    };

    public static TheoryData<string, string> Theories()
    {
        var data = new TheoryData<string, string>();
        foreach (var family in Families.Keys)
        {
            foreach (var c in Cases.Keys)
            {
                // Every case over INTEGER; the others where the time's type matters.
                if (family == "int" || c is "key" or "no-key" or "residual" or "not-null-key")
                {
                    data.Add(family, c);
                }
            }
        }

        return data;
    }

    private enum Path
    {
        Typed,
        TypedRows,
        Structural,
        Spine,
        Optimized,
        ParallelStructural,
        ParallelTyped,
    }

    [Theory]
    [MemberData(nameof(Theories))]
    public void EveryStep_EqualsDuckDb(string familyName, string caseName)
    {
        var family = Families[familyName];
        var views = new List<(string Name, string Sql, string Asof, string Oracle)>();
        foreach (var op in Ops)
        {
            foreach (var left in new[] { false, true })
            {
                var on = Cases[caseName].Replace("{op}", op, StringComparison.Ordinal).Replace("{flip}", Flip(op), StringComparison.Ordinal);
                var join = left ? "ASOF LEFT JOIN" : "ASOF JOIN";
                // The left row and the right time are the same whichever right row at the best time is chosen; the
                // right row's other columns (its key too, without one) are not.
                var cols = $"l.id, l.k, {family.Shown("l.t")} AS lt, {family.Shown("r.t")} AS rt";
                var order = op is ">=" or ">" ? "DESC" : "ASC";
                var oracle = $"SELECT l.id, l.k, {family.Shown("l.t")}, {family.Shown("rr.t")}, rr.k, rr.v FROM l {(left ? "LEFT JOIN" : "JOIN")} " +
                    $"LATERAL (SELECT * FROM r WHERE {on} ORDER BY r.t {order}, r.k DESC NULLS LAST, r.t DESC NULLS LAST, " +
                    "r.v DESC NULLS LAST LIMIT 1) AS rr ON true";
                views.Add((
                    $"v{views.Count}",
                    $"SELECT {cols}, r.k AS rk, r.v FROM l {join} r ON {on}",
                    $"SELECT {cols} FROM l {join} r ON {on}",
                    oracle));
            }
        }

        Run(
            family,
            views.Select(v => (v.Name, v.Sql, v.Asof, (string?)v.Oracle, TieInsensitive: true)).ToList(),
            notNullKeys: caseName.StartsWith("not-null", StringComparison.Ordinal),
            typed: caseName.StartsWith("not-null", StringComparison.Ordinal) || caseName == "no-key");
    }

    /// <summary>The other spellings and places of an ASOF join, over INTEGER times, against DuckDB's rows of the same
    /// query (in DuckDB's spelling where DbspNet's differs). Each reads no right column a tie would change.</summary>
    public static TheoryData<string, string, string> Shapes => new()
    {
        { "using", "SELECT k, t, id, v IS NULL AS padded FROM l ASOF LEFT JOIN r USING (k, t)", "" },
        {
            "feldera",
            "SELECT l.id, l.k, l.t, r.k, r.t FROM l LEFT ASOF JOIN r MATCH_CONDITION(l.t >= r.t) ON l.k = r.k",
            "SELECT l.id, l.k, l.t, r.k, r.t FROM l ASOF LEFT JOIN r ON l.k = r.k AND l.t >= r.t"
        },
        { "expressions", "SELECT l.id, l.k, l.t, r.k, r.t FROM l ASOF JOIN r ON l.k + 1 = r.k + 1 AND l.t + 1 > r.t", "" },
        { "under-an-aggregate", "SELECT r.t, COUNT(*) AS n FROM l ASOF LEFT JOIN r ON l.k = r.k AND l.t >= r.t GROUP BY r.t", "" },
        {
            "chained-over-a-cte",
            "WITH rr AS (SELECT * FROM r WHERE v IS DISTINCT FROM 3) SELECT l.id, a.t, b.t FROM l " +
            "ASOF JOIN rr AS a ON l.k = a.k AND l.t >= a.t ASOF LEFT JOIN r AS b ON l.k = b.k AND l.t < b.t",
            ""
        },
        {
            "joined-on",
            "SELECT x.id, x.rt, r2.v FROM (SELECT l.id, l.k, r.t AS rt FROM l ASOF JOIN r ON l.k = r.k AND l.t > r.t) AS x " +
            "JOIN r AS r2 ON r2.k = x.k AND r2.t = x.rt",
            ""
        },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void EveryStep_EqualsDuckDb_OfEachShape(string name, string sql, string duckDbSql)
    {
        _ = name;
        Run(Families["int"], [("v0", sql, duckDbSql.Length == 0 ? sql : duckDbSql, null, TieInsensitive: false)], notNullKeys: false, typed: false);
    }

    private static void Run(
        Family family,
        List<(string Name, string Sql, string Asof, string? Oracle, bool TieInsensitive)> views,
        bool notNullKeys,
        bool typed)
    {
        var key = notNullKeys ? "k INT NOT NULL" : "k INT";
        string[] ddl =
        [
            $"CREATE TABLE l ({key}, t {family.LeftType}, id INT)",
            $"CREATE TABLE r ({key}, t {family.RightType}, v INT)",
        ];
        var program = ddl.Concat(views.Select(v => $"CREATE VIEW {v.Name} AS {v.Sql}")).ToArray();
        var outputs = new HashSet<string>(views.Select(v => v.Name), StringComparer.Ordinal);
        var resolved = SqlProgram.Resolve(program, outputs, dialect: SqlDialect.DuckDb).Views.ToDictionary(v => v.ViewName, v => v.Query);
        foreach (var (name, plan) in resolved)
        {
            Assert.True(!typed || TypedPlanCompiler.TryCompile(plan, out _), $"{name}: not on the typed path");
        }

        // A change: its side, key (NULL or 0-2), time (an index into the side's values), id or value (NULL or 0-3 on the
        // right), and whether it inserts a new row, repeats one, or deletes one or every copy.
        var genChange = Gen.Select(Gen.Bool, Gen.Int[-1, 2], Gen.Int[0, 7], Gen.Int[-1, 3], Gen.Int[0, 9], Gen.Int[0, 999]);
        genChange.Array[0, 7].Array[1, 6].Sample(steps =>
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            Execute(duck, ddl[0]);
            Execute(duck, ddl[1]);
            using var engines = new Engines(resolved, program, outputs);
            var bags = new Dictionary<string, Dictionary<string, (object?[] Row, string[] Sql, long Count)>>(StringComparer.Ordinal)
            {
                ["l"] = new(StringComparer.Ordinal),
                ["r"] = new(StringComparer.Ordinal),
            };
            var history = new List<string>();
            for (var s = 0; s < steps.Length; s++)
            {
                var deltas = new Dictionary<string, Dictionary<string, (object?[] Row, long Weight)>>(StringComparer.Ordinal)
                {
                    ["l"] = new(StringComparer.Ordinal),
                    ["r"] = new(StringComparer.Ordinal),
                };
                foreach (var (toLeft, k, t, x, kind, pick) in steps[s])
                {
                    var table = toLeft ? "l" : "r";
                    var bag = bags[table];
                    var times = toLeft ? family.Left : family.Right;
                    object?[] row;
                    string[] sql;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        if (kind < 2 && bag.Count > 0)
                        {
                            var again = bag.Values.ElementAt(pick % bag.Count);
                            (row, sql) = (again.Row, again.Sql);
                        }
                        else
                        {
                            var (value, text) = times[t % times.Length];
                            int? third = toLeft ? Math.Max(x, 0) : (x < 0 ? null : x);
                            int? keyValue = k < 0 && !notNullKeys ? null : Math.Max(k, 0);
                            row = [keyValue, value, third];
                            sql = [keyValue is { } kv ? Text(kv) : "NULL", text, third is { } n ? Text(n) : "NULL"];
                        }

                        weight = 1;
                    }
                    else
                    {
                        var e = bag.Values.ElementAt(pick % bag.Count);
                        (row, sql) = (e.Row, e.Sql);
                        weight = kind == 9 ? -e.Count : -1;
                    }

                    var key = string.Join("|", sql);
                    var count = (bag.TryGetValue(key, out var have) ? have.Count : 0) + weight;
                    if (count == 0)
                    {
                        bag.Remove(key);
                    }
                    else
                    {
                        bag[key] = (row, sql, count);
                    }

                    var delta = deltas[table];
                    delta[key] = (row, (delta.TryGetValue(key, out var d) ? d.Weight : 0) + weight);
                }

                history.Add($"step {s}: " + string.Join(", ", deltas.SelectMany(
                    t => t.Value.Where(x => x.Value.Weight != 0).Select(x => $"{t.Key}({x.Key}) {x.Value.Weight:+#;-#}"))));
                engines.Step(deltas.ToDictionary(
                    t => t.Key, t => t.Value.Values.Where(x => x.Weight != 0).Select(x => (x.Row, x.Weight)).ToList(), StringComparer.Ordinal));

                foreach (var (table, bag) in bags)
                {
                    Execute(duck, "DELETE FROM " + table);
                    foreach (var (_, sql, n) in bag.Values)
                    {
                        for (var i = 0; i < n; i++)
                        {
                            Execute(duck, $"INSERT INTO {table} VALUES ({string.Join(", ", sql)})");
                        }
                    }
                }

                var tables = bags.ToDictionary(t => t.Key, t => ZSetOf(t.Value.Values.Select(v => (v.Row, v.Count))), StringComparer.Ordinal);
                foreach (var view in views)
                {
                    var asof = Query(duck, view.Asof);
                    var oracle = view.Oracle is null ? null : Query(duck, view.Oracle);
                    var batch = Normalize(BatchPlanEvaluator.Evaluate(resolved[view.Name], new BatchEvalContext(tables, [])));
                    foreach (var (path, rows) in engines.Views(view.Name).Prepend(("batch oracle", batch)))
                    {
                        var where = $"{view.Sql}\n  {path} path, step {s}";
                        if (oracle is not null)
                        {
                            Assert.True(Same(rows, oracle), $"{where}: expected (the tie rule) {Show(oracle)}, got {Show(rows)}\n  " + string.Join("\n  ", history));
                        }

                        var shown = view.TieInsensitive ? DropLastColumns(rows, 2) : rows;
                        Assert.True(Same(shown, asof), $"{where}: expected (DuckDB's ASOF) {Show(asof)}, got {Show(shown)}\n  " + string.Join("\n  ", history));
                    }
                }
            }
        }, iter: 8);
    }

    /// <summary>Every compile path, each over every view.</summary>
    private sealed class Engines : IDisposable
    {
        private readonly Dictionary<(string View, Path Path), object> _queries = [];
        private readonly Dictionary<(string View, Path Path), Dictionary<string, long>> _accumulated = [];
        private readonly CompiledProgram _program;
        private readonly ParallelCompiledProgram _parallel;

        public Engines(Dictionary<string, LogicalPlan> plans, string[] program, HashSet<string> outputs)
        {
            foreach (var (view, plan) in plans)
            {
                _queries[(view, Path.Typed)] = PlanToCircuit.Compile(plan);
                if (TypedPlanCompiler.TryCompile(plan, out var typedRows))
                {
                    _queries[(view, Path.TypedRows)] = typedRows!;
                }

                _queries[(view, Path.Structural)] = PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true });
                _queries[(view, Path.Spine)] = PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine });
                _queries[(view, Path.Optimized)] = PlanToCircuit.Compile(PlanOptimizer.Optimize(plan));
                Assert.True(PlanToCircuit.TryCompileParallel(plan, 2, out var parallel), $"{view}: no parallel structural compile");
                _queries[(view, Path.ParallelStructural)] = parallel!;
                if (TypedPlanCompiler.TryCompileParallel(plan, 2, out var typed))
                {
                    _queries[(view, Path.ParallelTyped)] = typed!;
                }
            }

            foreach (var key in _queries.Keys)
            {
                _accumulated[key] = new Dictionary<string, long>(StringComparer.Ordinal);
            }

            _program = SqlProgram.Compile(program, outputs, dialect: SqlDialect.DuckDb);
            Assert.True(SqlProgram.TryCompileParallel(program, outputs, 2, out var parallelProgram, dialect: SqlDialect.DuckDb));
            _parallel = parallelProgram!;
        }

        public void Step(Dictionary<string, List<(object?[] Row, long Weight)>> deltas)
        {
            foreach (var (table, changes) in deltas)
            {
                if (changes.Count == 0)
                {
                    continue;
                }

                foreach (var (key, query) in _queries)
                {
                    switch (query)
                    {
                        case CompiledQuery q when q.Inputs.ContainsKey(table):
                            q.Table(table).Push(changes);
                            break;
                        case ParallelStructuralCompiledQuery p when p.Inputs.ContainsKey(table):
                            p.Table(table).Push(changes);
                            break;
                        case ParallelTypedCompiledQuery t when t.Inputs.ContainsKey(table):
                            t.Table(table).Push(changes);
                            break;
                        case TypedCompiledQuery t when t.Inputs.ContainsKey(table):
                            t.Table(table).Push(changes);
                            break;
                    }
                }

                _program.Inputs[table].Push(changes);
                _parallel.Table(table).Push(changes);
            }

            foreach (var (key, query) in _queries)
            {
                switch (query)
                {
                    case CompiledQuery q:
                        q.Step();
                        Add(_accumulated[key], Normalize(q.Current));
                        break;
                    case ParallelStructuralCompiledQuery p:
                        p.Step();
                        Add(_accumulated[key], Normalize(p.Current));
                        break;
                    case ParallelTypedCompiledQuery t:
                        t.Step();
                        Add(_accumulated[key], Normalize(t.Current));
                        break;
                    case TypedCompiledQuery t:
                        t.Step();
                        Add(_accumulated[key], Normalize(t.Current));
                        break;
                }
            }

            _program.Step();
            _parallel.Step();
        }

        public IEnumerable<(string Path, Dictionary<string, long> Rows)> Views(string view)
        {
            foreach (var ((v, path), rows) in _accumulated)
            {
                if (v == view)
                {
                    yield return (path.ToString(), rows.Where(kv => kv.Value != 0).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal));
                }
            }

            yield return ("program", Normalize(_program.Outputs[view].CurrentView));
            yield return ("parallel program", Normalize(_parallel.Outputs[view].CurrentView));
        }

        public void Dispose()
        {
            foreach (var query in _queries.Values)
            {
                (query as IDisposable)?.Dispose();
            }

            _parallel.Dispose();
        }

        private static void Add(Dictionary<string, long> into, Dictionary<string, long> delta)
        {
            foreach (var (k, w) in delta)
            {
                into[k] = into.GetValueOrDefault(k) + w;
            }
        }
    }

    private static (object? Value, string Sql)[] Ints() =>
        [(null, "NULL"), .. Enumerable.Range(0, 7).Select(i => ((object?)i, Text(i)))];

    private static (object? Value, string Sql)[] Texts() =>
        [(null, "NULL"), (Utf8String.Of(""), "''"), (Utf8String.Of("a"), "'a'"), (Utf8String.Of("ab"), "'ab'"), (Utf8String.Of("b"), "'b'")];

    private static (object? Value, string Sql) Date(string text) => (Date32.Parse(text), $"DATE '{text}'");

    private static (object? Value, string Sql) Ts(string text) => (Timestamp.Parse(text), $"TIMESTAMP '{text}'");

    private static (object? Value, string Sql) Dec(long mantissa, string text) => (new Decimal128(mantissa), text);

    private static string Flip(string op) => op switch
    {
        ">=" => "<=",
        ">" => "<",
        "<=" => ">=",
        _ => ">",
    };

    private static string Text(int i) => i.ToString(CultureInfo.InvariantCulture);

    private static ZSet<StructuralRow, Z64> ZSetOf(IEnumerable<(object?[] Row, long Count)> rows)
    {
        var builder = new ZSetBuilder<StructuralRow, Z64>();
        foreach (var (row, count) in rows)
        {
            builder.Add(new StructuralRow(row), new Z64(count));
        }

        return builder.Build();
    }

    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        Utf8String u => u.ToStringDecoded(),
        bool b => b ? "true" : "false",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static Dictionary<string, long> Normalize(ZSet<StructuralRow, Z64> rows)
    {
        var list = new List<(object?[] Values, long Weight)>();
        foreach (var (row, weight) in rows)
        {
            list.Add((Enumerable.Range(0, row.Count).Select(i => row[i]).ToArray(), weight.Value));
        }

        return Normalize(list);
    }

    private static Dictionary<string, long> Normalize(IEnumerable<(object?[] Values, long Weight)> rows)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (values, weight) in rows)
        {
            var key = string.Join("|", values.Select(Cell));
            result[key] = result.GetValueOrDefault(key) + weight;
        }

        foreach (var key in result.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList())
        {
            result.Remove(key);
        }

        return result;
    }

    private static Dictionary<string, long> DropLastColumns(Dictionary<string, long> rows, int count)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, w) in rows)
        {
            var shorter = key;
            for (var i = 0; i < count; i++)
            {
                shorter = shorter[..shorter.LastIndexOf('|')];
            }

            result[shorter] = result.GetValueOrDefault(shorter) + w;
        }

        return result;
    }

    private static Dictionary<string, long> Query(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var rows = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var key = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.IsDBNull(i) ? null : reader.GetValue(i))));
            rows[key] = rows.GetValueOrDefault(key) + 1;
        }

        return rows;
    }

    private static void Execute(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static bool Same(Dictionary<string, long> a, Dictionary<string, long> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var w) && w == kv.Value);

    private static string Show(Dictionary<string, long> rows) =>
        "{" + string.Join(", ", rows.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value == 1 ? kv.Key : $"{kv.Key} x{kv.Value}")) + "}";
}
