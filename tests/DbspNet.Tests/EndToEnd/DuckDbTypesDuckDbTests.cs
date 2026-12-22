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
/// DuckDB 2.0.1's types and values where <c>hash()</c> shows them (2026-12-21), under <see cref="SqlDialect.DuckDb"/>:
/// DATE arithmetic, a DECIMAL without precision, the integer types of the string and list positions and lengths,
/// ROUND, FLOOR, CEIL and SIGN, EXTRACT(SECOND), the common type of two DECIMALs, COUNT of an argument that raises, the
/// range checks inside a cast to a LIST or a STRUCT, and a LIST or a STRUCT cast to VARCHAR. After every step of random
/// multiset inserts and deletes, every compile path's (the plan typed, structural, spine and optimized; a program and a
/// parallel program on two workers, which optimize) accumulated rows of <c>hash()</c> of each column equal DuckDB's
/// (a hash is bit for bit DuckDB's, so it differs where the type or the value does), and every column's type is
/// DuckDB's (<c>DESCRIBE</c>; DuckDB's TINYINT, SMALLINT and UBIGINT are DbspNet's INTEGER and HUGEINT). A step DuckDB
/// refuses must be refused by every path, its message holding the path's; that ends the history. Table <c>u</c> holds
/// <c>t</c>'s columns the typed compiler's rows hold, so its queries run on the typed path. The review of d16a480
/// (2026-12-21) added TIMESTAMP - DATE and DuckDB's <c>date_diff</c>, ROUND's folded precision and its rounding of a
/// DOUBLE, a REAL and a SMALLINT or TINYINT, the messages of a cast to an integer, STRUCT field names as written, the
/// string functions and <c>second</c>, and aggregates written with FILTER.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class DuckDbTypesDuckDbTests
{
    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
        Program,
        ParallelProgram,
    }

    private const string Ddl =
        "CREATE TABLE t (g INT NOT NULL, i INT, z INT NOT NULL, d DATE, e DATE, m DECIMAL(5,2), n DECIMAL(4,3), w DECIMAL(18,3), s VARCHAR, l INT[])";

    private const string TypedDdl = "CREATE TABLE u (g INT NOT NULL, i INT, z INT NOT NULL, d DATE, e DATE, m DECIMAL(5,2), n DECIMAL(4,3), s VARCHAR)";

    /// <summary>The positions in a row of <c>t</c> of <c>u</c>'s columns.</summary>
    private static readonly int[] TypedColumns = [0, 1, 2, 3, 4, 5, 6, 8];

    private static readonly int?[] Ints = [null, 0, 1, -1, 2, -3, 400, 100000];

    private static readonly int[] Zs = [0, 1, 2, -1];

    private static readonly string?[] Dates = [null, "2024-01-01", "2023-12-31", "2000-02-29", "1999-01-01"];

    /// <summary>Mantissas of a DECIMAL(5,2), a DECIMAL(4,3) and a DECIMAL(18,3).</summary>
    private static readonly long?[] M = [null, 81774, -99999, 0, 125, -125, 250];

    private static readonly long?[] N = [null, 1234, -9999, 0, 2500];

    private static readonly long?[] W = [null, 123456789012345678, -5, 2500, 999];

    private static readonly string?[] Texts = [null, "abc", "b", "", "a b", "it's", "h\u00e9llo", "NULL", " lead", "x,y"];

    private static readonly int?[]?[] Lists = [null, [], [1, 2], [2, null], [-1]];

    /// <summary>The query, its columns after <c>g</c> each hashed for the comparison of values.</summary>
    public static TheoryData<string, string> Queries => new()
    {
        // DATE - DATE a BIGINT of days, DATE ± INTEGER a DATE, DATE ± INTERVAL a TIMESTAMP.
        { "date-arithmetic", "SELECT g, d - e, e - d, d + i, d - i, i + d, d + INTERVAL '1' HOUR, d - INTERVAL '36' HOUR, INTERVAL '1' MONTH + d FROM t" },
        // DECIMAL without precision: DECIMAL(18,3).
        { "decimal-without-precision", "SELECT g, CAST(m AS DECIMAL), CAST(n AS NUMERIC), CAST(i AS DECIMAL), CAST(w / 1000000 AS DECIMAL) FROM t WHERE w IS NULL OR abs(w) < 1000000000000" },
        // BIGINT lengths and string positions, INTEGER list positions.
        { "lengths-and-positions", "SELECT g, length(s), len(s), strpos(s, 'b'), position('b' IN s), list_position(l, 2), list_indexof(l, 1), array_position(l, i), len(l), length(s) - 10 FROM t" },
        // ROUND, FLOOR and CEIL of a DECIMAL in DuckDB's types; of an integer FLOOR and CEIL a DOUBLE, ROUND to tens;
        // SIGN DuckDB's TINYINT.
        { "rounding", "SELECT g, round(m), round(m, 1), round(m, -1), round(m, -4), round(w, 2), round(w, 7), floor(m), ceil(n), floor(w), floor(i), ceil(i), " +
            "round(i, -1), round(i * 15, -1), round(i * 15, -2), round(CAST(i AS DECIMAL(9,0)), -1), sign(m), sign(i), sign(w), sign(CAST(i AS DOUBLE)), sign(CAST(i AS DOUBLE) / 0) FROM t" },
        { "extract-second", "SELECT g, extract(second FROM CAST(d AS TIMESTAMP) + INTERVAL '1.5' SECOND), extract(epoch FROM CAST(d AS TIMESTAMP)) FROM t" },
        // Two DECIMALs compare in a type that holds both (817.74 against a DECIMAL(4,3)).
        { "decimal-common-types", "SELECT g, m > n, m = n, n < m, m > CAST(0 AS DECIMAL(4,3)), m IN (n, CAST(817.74 AS DECIMAL(6,2))), CASE WHEN g > 0 THEN m ELSE n END, COALESCE(n, m), COALESCE(m, i) FROM t" },
        // Range checks inside nested casts, where they pass.
        { "nested-casts", "SELECT g, CAST([abs(i)] AS UBIGINT[]), CAST({'a': abs(i), 'b': [i % 100]} AS STRUCT(a UBIGINT, b SMALLINT[])), TRY_CAST([i, 5] AS UBIGINT[]), TRY_CAST([[i * 1000]] AS SMALLINT[][]) FROM t" },
        // ...and where they raise DuckDB's error.
        { "nested-cast-raises", "SELECT g, CAST([i] AS UBIGINT[]) FROM t" },
        { "struct-cast-raises", "SELECT g, CAST({'a': [i * 1000]} AS STRUCT(a SMALLINT[])) FROM t" },
        { "list-cast-raises", "SELECT g, CAST([i * 1000] AS SMALLINT[]) FROM t" },
        // A LIST or a STRUCT as DuckDB writes it.
        { "nested-text", "SELECT g, CAST(l AS VARCHAR), CAST({'a': s, 'b': l, 'c': m} AS VARCHAR), CAST([s, 'x y', '', NULL] AS VARCHAR), CAST([d] AS VARCHAR), CAST(ROW(i, s) AS VARCHAR), CAST(ROW(s) AS VARCHAR) FROM t" },
        // On the typed path (u).
        { "typed-date-arithmetic", "SELECT g, d - e, d + i, i + d, d - i, d + INTERVAL '1' HOUR, d - INTERVAL '36' HOUR FROM u" },
        { "typed-lengths", "SELECT g, length(s), len(s), length(s) - 10 FROM u" },
        { "typed-rounding", "SELECT g, round(m), round(m, 1), round(m, -1), floor(m), ceil(n), round(i, -1), round(i * 15, -1), round(i * 15, -2), sign(m), sign(i), sign(CAST(i AS DOUBLE)) FROM u" },
        { "typed-decimal-common-types", "SELECT g, m > n, m = n, m > CAST(0 AS DECIMAL(4,3)), CASE WHEN g > 0 THEN m ELSE n END, COALESCE(m, i) FROM u" },

        // COUNT evaluates an argument that may raise, also on the typed path (u), linear or beside a MIN.
        { "count-of-a-raising-argument", "SELECT g, count(g // z), count(i // z), count(z) FROM u GROUP BY g" },
        { "count-of-a-raising-literal", "SELECT count(1 // 0) FROM u" },
        { "count-of-a-raising-argument-beside-a-min", "SELECT g, count(g // z), min(i) FROM u GROUP BY g" },
        { "count-of-a-guarded-argument", "SELECT g, count(i // CASE WHEN z <> 0 THEN z END), count(z // 1), count(m) FROM u GROUP BY g" },

        // The review of d16a480 (2026-12-21). TIMESTAMP - DATE an INTERVAL, a DATE beside a TIMESTAMP in date_diff
        // (DuckDB's weeks: whole weeks of days).
        { "timestamp-minus-date", "SELECT g, (d + INTERVAL '1' DAY) - e, e - (d + INTERVAL '36' HOUR), CAST(d AS TIMESTAMP) + INTERVAL '90' SECOND - e, " +
            "date_diff('day', d + INTERVAL '1' DAY, e), datediff('hour', e, d + INTERVAL '36' HOUR), date_diff('week', d, e), datediff('week', e + INTERVAL '1' DAY, d) FROM t" },
        // ROUND's precision folded as DuckDB folds it; of a DOUBLE and a REAL as DuckDB rounds them.
        { "round-precision-folded", "SELECT g, round(m, 1 + 1), round(m, CAST(1 AS INTEGER)), round(m, -(1)), round(w, 2 - 4), round(m, -2147483648), round(m, 2147483647) FROM t" },
        { "round-of-a-double", "SELECT g, round(CAST(m AS DOUBLE) / 7, 2), round(CAST(m AS DOUBLE), -1), round(CAST(m AS DOUBLE) * 1000, -5), round(CAST(m AS DOUBLE) / 3, 16), " +
            "round(CAST(m AS DOUBLE) / 3, 400), round(CAST(m AS DOUBLE), -400), round(CAST(m AS DOUBLE) + 0.005, 2), round(CAST(m AS REAL) / 7, 2), round(CAST(m AS REAL), -1), round(CAST(i AS DOUBLE) + 0.5) FROM t" },
        { "typed-round-of-a-double", "SELECT g, round(CAST(m AS DOUBLE) / 7, 2), round(CAST(m AS DOUBLE), -1), round(CAST(m AS DOUBLE) / 3, 16), round(CAST(m AS DOUBLE) + 0.005, 2) FROM u" },
        { "round-of-a-tinyint", "SELECT g, round(CAST(i % 100 AS TINYINT), -1), round(CAST(i % 100 AS SMALLINT), -2), round(CAST(i % 100 AS TINYINT), -3) FROM t" },
        { "round-of-a-tinyint-raises", "SELECT g, round(CAST(CASE WHEN i BETWEEN -3 AND 2 THEN i + 125 END AS TINYINT), -1) FROM t" },
        { "round-of-a-decimal-38-raises", "SELECT g, round(CAST(99999999999999999999999999999999999999 AS DECIMAL(38,0)) - CAST(abs(i) AS DECIMAL(38,0)), -1) FROM t" },
        // A cast to an integer that fails raises DuckDB's message, which names the value before the cast.
        { "bigint-to-smallint-raises", "SELECT g, CAST(CAST(i AS BIGINT) * 100000 AS SMALLINT) FROM t" },
        { "double-to-tinyint-raises", "SELECT g, CAST(CAST(i AS DOUBLE) * 1.5 AS TINYINT) FROM t" },
        { "decimal-to-tinyint-raises", "SELECT g, CAST(m AS TINYINT) FROM t" },
        { "text-to-smallint-raises", "SELECT g, CAST(CASE WHEN s = 'abc' THEN s END AS SMALLINT) FROM t" },
        { "double-to-integer-raises", "SELECT g, CAST(CAST(i AS DOUBLE) * 100000 AS INTEGER) FROM t" },
        { "typed-bigint-to-smallint-raises", "SELECT g, CAST(CAST(i AS BIGINT) * 100000 AS SMALLINT) FROM u" },
        { "date-minus-least-integer-raises", "SELECT g, d - (-2147483647 - 1) FROM t" },
        // STRUCT field names keep their case (the text shows them, DESCRIBE too) and are matched without regard to it.
        { "struct-field-names", "SELECT g, CAST(struct_pack(Abc := i, dEf := s) AS VARCHAR), CAST({Xy: i, 'Zw': s} AS VARCHAR), CAST(CAST(ROW(i) AS STRUCT(Abc INTEGER)) AS VARCHAR), " +
            "struct_pack(Abc := i).aBC, CAST([struct_pack(Abc := i), struct_pack(abc := g)] AS VARCHAR), struct_pack(Abc := i, Q := g) FROM t" },
        // DuckDB's string functions and second().
        { "string-functions", "SELECT g, char_length(s), character_length(s), strlen(s), instr(s, 'b'), left(s, i), right(s, i), left(s, -2), right(s, 2), " +
            "second(CAST(d AS TIMESTAMP) + INTERVAL '75' SECOND), second(d), second(INTERVAL '90' SECOND * i) FROM t" },
        { "typed-string-functions", "SELECT g, strlen(s), char_length(s), character_length(s) - 1 FROM u" },
        // Aggregates written with FILTER, whose arguments cannot raise (DbspNet computes one only where the filter holds,
        // DuckDB may compute it for the rows the filter drops: DuckDbValuesTests).
        { "aggregate-filter", "SELECT g, count(i // 2) FILTER (WHERE z > 0), min(abs(i)) FILTER (WHERE i > 0), count(i) FILTER (WHERE i > 0) FROM u GROUP BY g" },
        { "aggregate-filter-structural", "SELECT g, sum(i * 2) FILTER (WHERE z <> 0), max(i // 3) FILTER (WHERE z > 0), count(DISTINCT i % 7) FILTER (WHERE z < 2) FROM t GROUP BY g" },

        // The review of de325f2 (2026-12-21). Two branches that differ only in the case of a STRUCT field name are not
        // one: each shows its own names (the optimizer shared them, and the second printed the first's names).
        { "struct-names-in-two-branches", "SELECT g, s FROM (SELECT g, CAST({Abc: i} AS VARCHAR) AS s FROM t UNION ALL SELECT g, CAST({abc: i} AS VARCHAR) FROM t) q" },
        { "struct-names-in-two-derived-tables", "SELECT g, s FROM (SELECT g, CAST(x AS VARCHAR) AS s FROM (SELECT g, CAST(ROW(i) AS STRUCT(Abc INTEGER)) AS x FROM t) a " +
            "UNION ALL SELECT g, CAST(y AS VARCHAR) FROM (SELECT g, CAST(ROW(i) AS STRUCT(aBC INTEGER)) AS y FROM t) b) q" },
        { "struct-names-in-two-aggregates", "SELECT g, s FROM (SELECT g, CAST(max(x) AS VARCHAR) AS s FROM (SELECT g, {Abc: i} AS x FROM t) a GROUP BY g " +
            "UNION ALL SELECT g, CAST(max(y) AS VARCHAR) FROM (SELECT g, {abc: i} AS y FROM t) b GROUP BY g) q" },
        { "struct-names-in-two-distincts", "SELECT g, s FROM (SELECT g, CAST(x AS VARCHAR) AS s FROM (SELECT DISTINCT g, [{Abc: i}] AS x FROM t) a " +
            "UNION ALL SELECT g, CAST(y AS VARCHAR) FROM (SELECT DISTINCT g, [{abc: i}] AS y FROM t) b) q" },
        // A CASE's STRUCT names are its ELSE's, as DuckDB's binder folds its type from the ELSE.
        { "struct-names-of-a-case", "SELECT g, CAST(CASE WHEN z > 0 THEN {abc: i} WHEN z < 0 THEN {aBc: g} ELSE {Abc: z} END AS VARCHAR), " +
            "CAST(CASE WHEN z > 0 THEN [{abc: i}] ELSE [{Abc: g}] END AS VARCHAR), CAST(CASE WHEN z > 0 THEN {abc: i} END AS VARCHAR) FROM t" },
        // DuckDB's common DECIMAL type of a set operation, whatever form its branches have (DbspNet types a decimal
        // literal wider, so a hash, DESCRIBE and a cut scale show where it is not read through).
        { "set-op-decimal-distinct-branch", "SELECT g, c FROM (SELECT DISTINCT g, w AS c FROM t UNION ALL SELECT g, 0.5 FROM t) q" },
        { "set-op-decimal-star-branch", "SELECT g, c FROM (SELECT * FROM (SELECT g, w AS c FROM t) a UNION ALL SELECT g, 0.125 FROM t) q" },
        { "set-op-decimal-derived-literal", "SELECT g, c FROM (SELECT x.g, x.c FROM (SELECT g, 0.5 AS c FROM t) x UNION ALL SELECT g, m FROM t) q" },
        { "set-op-decimal-nested", "SELECT g, c FROM (SELECT g, m AS c FROM t UNION ALL SELECT g, 0.125 FROM t INTERSECT SELECT g, 0.125 FROM t) q" },
        { "set-op-decimal-values-branch", "SELECT g, c FROM (SELECT g, w AS c FROM t UNION ALL VALUES (1, 0.5)) q" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql)
    {
        var plan = SqlProgram.Resolve([Ddl, TypedDdl, "CREATE VIEW v AS " + sql], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        var types = plan.Schema.Columns.Select(c => DuckDbName(c.Type)).ToList();
        var typedTable = sql.Contains(" FROM u", StringComparison.Ordinal);
        Assert.True(!typedTable || TypedPlanCompiler.TryCompile(plan, out _), $"{name}: not on the typed path");

        // DbspNet's values: the query's columns after g, each hashed (a COUNT's too).
        var hashed = Hashed(sql);
        var genRow = Gen.Select(Gen.Int[0, 2], Gen.Int[0, int.MaxValue].Array[10]);
        var genOp = Gen.Select(genRow, Gen.Int[0, 9], Gen.Int[0, 999]);
        genOp.Array[0, 6].Array[1, 8].Sample(steps =>
        {
            using var duck = new DuckDBConnection("Data Source=:memory:");
            duck.Open();
            Execute(duck, Ddl);
            Execute(duck, TypedDdl);
            Assert.Equal(DescribeTypes(duck, sql), types);
            // A constant relation (VALUES) keeps a program off the parallel compile, which refuses it.
            var engines = Enum.GetValues<CompilePath>()
                .Where(p => p != CompilePath.ParallelProgram || !sql.Contains("VALUES", StringComparison.Ordinal))
                .ToDictionary(p => p, p => Engine.Of(p, hashed.Plan, hashed.DuckDb));

            // hash() compiles structurally only, so over u the query itself also runs on the typed path, where it must
            // give the structural path's rows (whose hashes are DuckDB's) and raise where DuckDB raises.
            var plain = typedTable
                ? new[] { Compile(plan, CompilePath.Typed), Compile(plan, CompilePath.Structural) }
                : [];
            var plainAccumulated = plain.Select(_ => ZSet<StructuralRow, Z64>.Empty).ToArray();
            var bag = new Dictionary<string, (object?[] Row, long Count)>(StringComparer.Ordinal);
            var history = new List<string>();
            try
            {
                for (var s = 0; s < steps.Length; s++)
                {
                    var delta = new Dictionary<string, (object?[] Row, long Weight)>(StringComparer.Ordinal);
                    foreach (var ((g, picks), kind, pick) in steps[s])
                    {
                        object?[] row;
                        long weight;
                        if (kind < 6 || bag.Count == 0)
                        {
                            row = kind < 2 && bag.Count > 0 ? bag.Values.ElementAt(pick % bag.Count).Row : NewRow(g, picks);
                            weight = 1;
                        }
                        else
                        {
                            var e = bag.Values.ElementAt(pick % bag.Count);
                            row = e.Row;
                            weight = kind == 9 ? -e.Count : -1;
                        }

                        var key = string.Join("|", row.Select((v, c) => Literal(v, c)));
                        var count = (bag.TryGetValue(key, out var have) ? have.Count : 0) + weight;
                        if (count == 0)
                        {
                            bag.Remove(key);
                        }
                        else
                        {
                            bag[key] = (row, count);
                        }

                        delta[key] = (row, (delta.TryGetValue(key, out var d) ? d.Weight : 0) + weight);
                    }

                    history.Add($"step {s}: " + string.Join(", ", delta.Where(x => x.Value.Weight != 0).Select(x => $"({x.Key}) {x.Value.Weight:+#;-#}")));
                    var changes = delta.Values.Where(x => x.Weight != 0).Select(x => (x.Row, x.Weight)).ToList();

                    Execute(duck, "DELETE FROM t");
                    Execute(duck, "DELETE FROM u");
                    var values = bag.Values.SelectMany(e => Enumerable.Repeat("(" + string.Join(", ", e.Row.Select((v, c) => Literal(v, c))) + ")", (int)e.Count)).ToList();
                    var typedValues = bag.Values.SelectMany(e => Enumerable.Repeat("(" + string.Join(", ", TypedColumns.Select(c => Literal(e.Row[c], c))) + ")", (int)e.Count)).ToList();
                    if (values.Count > 0)
                    {
                        Execute(duck, "INSERT INTO t VALUES " + string.Join(", ", values));
                        Execute(duck, "INSERT INTO u VALUES " + string.Join(", ", typedValues));
                    }

                    Dictionary<string, long>? expected;
                    string? duckError = null;
                    try
                    {
                        expected = Query(duck, hashed.DuckDb);
                    }
                    catch (DuckDBException e)
                    {
                        expected = null;
                        duckError = e.Message;
                    }

                    foreach (var (path, engine) in engines)
                    {
                        var where = $"{name}, {path} path, step {s}";
                        try
                        {
                            engine.Step(changes);
                        }
                        catch (Exception e) when (duckError is not null && Unwrap(e) is ArithmeticException or InvalidCastException or FormatException)
                        {
                            // The same error: DuckDB's message holds the path's, but for the value, which may be another failing
                            // row's (the two engines read the rows in other orders).
                            Assert.True(
                                Numberless(duckError).Contains(Numberless(Unwrap(e).Message), StringComparison.Ordinal),
                                $"{where}: DuckDB raised {duckError}, the path {Unwrap(e).Message}\n  " + string.Join("\n  ", history));
                            continue;
                        }

                        Assert.True(expected is not null, $"{where}: DuckDB raised {duckError}, the path gave rows\n  " + string.Join("\n  ", history));
                        var actual = Normalize(engine.View);
                        Assert.True(Same(actual, expected!), $"{where}: expected {Show(expected!)}, got {Show(actual)}\n  " + string.Join("\n  ", history));
                    }

                    for (var i = 0; i < plain.Length; i++)
                    {
                        if (changes.Count > 0)
                        {
                            plain[i].Table("u").Push([.. changes.Select(x => ((object?[])[.. TypedColumns.Select(c => x.Row[c])], x.Weight))]);
                        }

                        var where = $"{name}, the query on the {(i == 0 ? "typed" : "structural")} path, step {s}";
                        var failed = Record.Exception(() => plain[i].Step());
                        Assert.True(
                            (failed is null) == (duckError is null),
                            $"{where}: DuckDB raised {duckError ?? "nothing"}, the path {failed?.Message ?? "nothing"}\n  " + string.Join("\n  ", history));
                        if (failed is null)
                        {
                            plainAccumulated[i] += plain[i].Current;
                        }
                    }

                    if (plain.Length > 0 && expected is not null)
                    {
                        Assert.True(
                            plainAccumulated[0].Equals(plainAccumulated[1]),
                            $"{name}, step {s}: the typed path's rows are not the structural path's\n  " + string.Join("\n  ", history));
                    }

                    if (expected is null)
                    {
                        // Every path raised as DuckDB did; a failed step leaves a circuit poisoned, so the history ends.
                        break;
                    }
                }
            }
            finally
            {
                foreach (var engine in engines.Values)
                {
                    engine.Dispose();
                }
            }
        }, iter: OracleDepth.Iterations(20));
    }

    private static Exception Unwrap(Exception e) => e is AggregateException { InnerExceptions: [var inner] } ? Unwrap(inner) : e;

    /// <summary>One compile path of the hashed query: the plan compiled four ways, or the program of its SQL text
    /// (<see cref="SqlProgram.Compile"/>, which optimizes, and <see cref="SqlProgram.TryCompileParallel"/> on two
    /// workers); its rows so far.</summary>
    private sealed class Engine : IDisposable
    {
        private readonly CompiledQuery? _query;
        private readonly CompiledProgram? _program;
        private readonly ParallelCompiledProgram? _parallel;
        private ZSet<StructuralRow, Z64> _accumulated = ZSet<StructuralRow, Z64>.Empty;

        private Engine(CompiledQuery? query, CompiledProgram? program, ParallelCompiledProgram? parallel)
        {
            _query = query;
            _program = program;
            _parallel = parallel;
        }

        public static Engine Of(CompilePath path, LogicalPlan plan, string sql)
        {
            string[] program = [Ddl, TypedDdl, "CREATE VIEW v AS " + sql];
            var outputs = new HashSet<string>(["v"]);
            switch (path)
            {
                case CompilePath.Program:
                    return new Engine(null, SqlProgram.Compile(program, outputs, dialect: SqlDialect.DuckDb), null);
                case CompilePath.ParallelProgram:
                    Assert.True(SqlProgram.TryCompileParallel(program, outputs, 2, out var parallel, dialect: SqlDialect.DuckDb), $"not parallel: {sql}");
                    return new Engine(null, null, parallel);
            }

            return new Engine(Compile(plan, path), null, null);
        }

        public ZSet<StructuralRow, Z64> View =>
            _program?.Outputs["v"].CurrentView ?? _parallel?.Outputs["v"].CurrentView ?? _accumulated;

        /// <summary>One step of <paramref name="changes"/> to <c>t</c>, and to <c>u</c> its columns.</summary>
        public void Step(List<(object?[] Row, long Weight)> changes)
        {
            List<(object?[] Row, long Weight)> typed = [.. changes.Select(x => ((object?[])[.. TypedColumns.Select(c => x.Row[c])], x.Weight))];
            if (changes.Count > 0)
            {
                foreach (var (table, rows) in new[] { ("t", changes), ("u", typed) })
                {
                    if (_query is not null && _query.Inputs.ContainsKey(table))
                    {
                        _query.Table(table).Push(rows);
                    }
                    else if (_program is not null && _program.Inputs.ContainsKey(table))
                    {
                        _program.Inputs[table].Push(rows);
                    }
                    else if (_parallel is not null && _parallel.Inputs.ContainsKey(table))
                    {
                        _parallel.Table(table).Push(rows);
                    }
                }
            }

            if (_query is not null)
            {
                _query.Step();
                _accumulated += _query.Current;
            }

            _program?.Step();
            _parallel?.Step();
        }

        public void Dispose() => _parallel?.Dispose();
    }

    /// <summary>The query with every column after the first hashed (all of them where it has one), for both sides:
    /// <c>SELECT g, hash(c1), ... FROM ...</c>.</summary>
    private static (LogicalPlan Plan, string DuckDb) Hashed(string sql)
    {
        var items = new List<string>();
        var depth = 0;
        var quoted = false;
        var start = "SELECT ".Length;
        var from = -1;
        for (var i = start; from < 0; i++)
        {
            var c = sql[i];
            if (!quoted && depth == 0 && string.CompareOrdinal(sql, i, " FROM ", 0, 6) == 0)
            {
                from = i;
                break;
            }

            if (c == '\'')
            {
                quoted = !quoted;
            }
            else if (!quoted && c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (!quoted && c is ')' or ']' or '}')
            {
                depth--;
            }
            else if (!quoted && depth == 0 && c == ',')
            {
                items.Add(sql[start..i].Trim());
                start = i + 1;
            }
        }

        items.Add(sql[start..from].Trim());
        IEnumerable<string> hashed = items.Count == 1
            ? [$"hash({items[0]})"]
            : items.Take(1).Concat(items.Skip(1).Select(x => $"hash({x})"));
        var text = "SELECT " + string.Join(", ", hashed) + sql[from..];
        var plan = SqlProgram.Resolve([Ddl, TypedDdl, "CREATE VIEW v AS " + text], new HashSet<string>(["v"]), dialect: SqlDialect.DuckDb)
            .Views.Single(v => v.ViewName == "v").Query;
        return (plan, text);
    }

    private static string Numberless(string message) => System.Text.RegularExpressions.Regex.Replace(message, "-?[0-9]+", "#");

    private static object?[] NewRow(int g, int[] picks)
    {
        static T Pick<T>(T[] domain, int p) => domain[p % domain.Length];
        static Decimal128? Dec(long? m) => m is { } v ? new Decimal128(v) : null;
        static Date32? Date(string? text) => text is null ? null : Date32.Parse(text);
        var list = Pick(Lists, picks[9]);
        return
        [
            g, Pick(Ints, picks[0]), Pick(Zs, picks[1]), Date(Pick(Dates, picks[2])), Date(Pick(Dates, picks[3])),
            Dec(Pick(M, picks[4])), Dec(Pick(N, picks[5])), Dec(Pick(W, picks[6])), Pick(Texts, picks[7]) is { } text ? Utf8String.Of(text) : null,
            list is null ? null : new StructuralRow([.. list.Select(x => (object?)x)]),
        ];
    }

    /// <summary>The scale of each DECIMAL column of <see cref="Ddl"/>, by position.</summary>
    private static int ScaleOf(int column) => column switch
    {
        5 => 2,
        _ => 3,
    };

    /// <summary>A value as DuckDB reads it in an INSERT.</summary>
    private static string Literal(object? v, int column) => v switch
    {
        null => "NULL",
        Decimal128 m => DecimalText(m.Mantissa, ScaleOf(column)),
        Date32 d => $"DATE '{d}'",
        Utf8String u => "'" + u.ToStringDecoded().Replace("'", "''", StringComparison.Ordinal) + "'",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Literal(r[i], column))) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static string DecimalText(Int128 mantissa, int scale)
    {
        var digits = Int128.Abs(mantissa).ToString(CultureInfo.InvariantCulture).PadLeft(scale + 1, '0');
        return (mantissa < 0 ? "-" : "") + digits[..^scale] + "." + digits[^scale..];
    }

    /// <summary>The name DuckDB's <c>DESCRIBE</c> gives a type, and DuckDB's narrow integer types as DbspNet's.</summary>
    private static string DuckDbName(SqlType type) => (type switch
    {
        SqlDoubleType => "DOUBLE",
        SqlRealType => "FLOAT",
        SqlIntervalType => "INTERVAL",
        SqlListType l => DuckDbName(l.Element) + "[]",
        SqlStructType s => s.IsTuple ? "STRUCT(" + string.Join(",", s.Fields.Select(f => DuckDbName(f.Type))) + ")" : "STRUCT(" + string.Join(",", s.Fields.Select(f => $"{f.Name}{DuckDbName(f.Type)}")) + ")",
        _ => type.Name,
    }).Replace(" ", "", StringComparison.Ordinal);

    private static List<string> DescribeTypes(DuckDBConnection duck, string sql)
    {
        using var cmd = duck.CreateCommand();
        cmd.CommandText = "DESCRIBE " + sql;
        using var reader = cmd.ExecuteReader();
        var types = new List<string>();
        while (reader.Read())
        {
            types.Add(reader.GetString(1).Replace(" ", "", StringComparison.Ordinal)
                .Replace("TINYINT", "INTEGER", StringComparison.Ordinal)
                .Replace("SMALLINT", "INTEGER", StringComparison.Ordinal)
                .Replace("UBIGINT", "HUGEINT", StringComparison.Ordinal));
        }

        return types;
    }

    private static CompiledQuery Compile(LogicalPlan plan, CompilePath path) => path switch
    {
        CompilePath.Typed => PlanToCircuit.Compile(plan),
        CompilePath.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
        CompilePath.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
        CompilePath.Optimized => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    /// <summary>A cell as text: an integer, hash or not, by its digits.</summary>
    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    private static Dictionary<string, long> Normalize(ZSet<StructuralRow, Z64> rows)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (row, weight) in rows)
        {
            var key = string.Join("|", Enumerable.Range(0, row.Count).Select(i => Cell(row[i])));
            result[key] = result.GetValueOrDefault(key) + weight.Value;
        }

        foreach (var key in result.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList())
        {
            result.Remove(key);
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
