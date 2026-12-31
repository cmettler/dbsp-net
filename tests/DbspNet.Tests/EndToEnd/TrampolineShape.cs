// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Globalization;
using System.Text;
using DbspNet.Tests.Sql;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// A random trampoline over the tables of <see cref="TrampolineHarness"/> and <see cref="G"/>. The other tests of trampolines
/// vary the data of programs written by hand; here the shape of the branches varies: joins of every kind and in every order,
/// subqueries in conditions and values, derived tables, CTEs read twice, and what of it goes on to which branch.
/// </summary>
/// <param name="r">What decides.</param>
/// <param name="errors">Whether it divides by what may be zero.</param>
/// <param name="cyclic">Whether rows go on until a lookup says that they end. Else each has a number of rounds.</param>
/// <param name="alike">Whether most joins look in one table by one column, so that branches can share them.</param>
/// <param name="groups">Whether some branches aggregate, each for itself.</param>
internal sealed class TrampolineShape(Random r, bool errors, bool cyclic, bool alike = false, bool groups = false)
{
    /// <summary>A table beside those of <see cref="TrampolineHarness"/>, of the other types.</summary>
    public const string G = "CREATE TABLE g (k BIGINT, d DECIMAL(6,2), s VARCHAR, r DOUBLE)";

    private int _alias;
    private int _depth;
    private string _text = "";
    private int? _table;
    private string? _kind;

    private string New() => "q" + _alias++;

    private T Pick<T>(params T[] of) => of[r.Next(of.Length)];

    private bool Chance(int percent) => r.Next(100) < percent;

    // The columns in scope, by their types.
    private sealed record Scope(List<string> Ints, List<string> Strings, List<string> Doubles, List<string> Wide);

    /// <summary>The program.</summary>
    public string Build()
    {
        var branches = alike ? Pick(2, 3, 3, 4) : Pick(1, 1, 2, 2, 3);
        var sb = new StringBuilder("WITH TRAMPOLINE w(b INTEGER, n INTEGER, x INTEGER, y INTEGER, s VARCHAR, r DOUBLE) BRANCH(b) AS (\n  ");
        var rounds = cyclic ? 0 : Pick(1, 2, 3);
        var text = Pick("CAST(x AS VARCHAR)", "CASE WHEN y > 1 THEN 'a' END", "'b'");
        sb.Append(CultureInfo.InvariantCulture, $"SELECT 1 + id % {branches}, {rounds}, x, y, {text}, {Pick("CAST(y AS DOUBLE)", "0.5", "NULL")} FROM t");
        for (var i = 1; i <= branches; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n  BRANCH {i}: {Branch(branches)}");
        }

        return _text = sb.Append(")\nSELECT * FROM w").ToString();
    }

    /// <summary>The program that was built.</summary>
    public override string ToString() => _text;

    /// <summary><paramref name="sql"/> in another query, or in a branch of another trampoline.</summary>
    public string Within(string sql) => r.Next(9) switch
    {
        // f is a trampoline's result.
        0 => "WITH f AS (WITH TRAMPOLINE p(b, k, v, n) BRANCH(b) AS (SELECT 1, k, v, 2 FROM f BRANCH 1: SELECT CASE WHEN p.n > 0 THEN 1 ELSE 0 END, p.k, " +
             $"COALESCE(e.dst, p.v), p.n - 1 FROM p LEFT JOIN e ON e.src = p.v) SELECT k, v FROM p) SELECT * FROM ({sql}) z",

        // f is a recursion's.
        1 => $"WITH f AS (WITH RECURSIVE p(k, v) AS (SELECT k, v FROM f UNION SELECT p.k, e.dst FROM p JOIN e ON e.src = p.v) SELECT k, v FROM p) SELECT * FROM ({sql}) z",

        // One for each row of t.
        2 => $"SELECT o.id, l.* FROM t o, LATERAL (WITH t AS (SELECT o.id AS id, o.x AS x, o.y AS y) SELECT * FROM ({sql}) z) l",
        3 => $"SELECT o.id, l.* FROM t o LEFT JOIN LATERAL (WITH e AS (SELECT src, dst FROM e WHERE dst <> o.id) SELECT * FROM ({sql}) z) l ON TRUE",
        4 => "SELECT o.id, l.* FROM t o, LATERAL (WITH f AS (SELECT k, v FROM f WHERE k = o.x OR v > o.y), t AS (SELECT o.id AS id, o.x AS x, o.y AS y) " +
             $"SELECT * FROM ({sql}) z) l",

        // In a branch of another.
        5 => "WITH TRAMPOLINE o(b INTEGER, id INTEGER, x INTEGER, y INTEGER) BRANCH(b) AS (SELECT 1, id, x, y FROM t " +
             $"BRANCH 1: WITH t AS (SELECT id, x, y FROM o) SELECT 2, z.n, z.x, z.y FROM ({sql}) z " +
             "BRANCH 2: SELECT 0, o.id, COALESCE(f.v, o.x), o.y FROM o LEFT JOIN f ON f.k = o.y) SELECT * FROM o",

        // The tables it looks up in are of the outer one's rows, too.
        6 => "WITH TRAMPOLINE o(b INTEGER, id INTEGER, x INTEGER, y INTEGER) BRANCH(b) AS (SELECT 1, id, x, y FROM t " +
             $"BRANCH 1: WITH t AS (SELECT id, x, y FROM o), f AS (SELECT x AS k, y AS v FROM o) SELECT 2, z.n, z.x, z.y FROM ({sql}) z " +
             $"BRANCH 2: WITH t AS (SELECT id, x, y FROM o), f AS (SELECT DISTINCT y AS k, x AS v FROM o) SELECT 0, z.n, z.x, z.y FROM ({sql}) z) SELECT * FROM o",
        7 => "WITH TRAMPOLINE o(b INTEGER, id INTEGER, x INTEGER, y INTEGER) BRANCH(b) AS (SELECT 1, id, x, y FROM t " +
             $"BRANCH 1: WITH f AS (SELECT o.x AS k, f.v AS v FROM o LEFT JOIN f ON f.k = o.y) SELECT 0, z.n, z.x, z.y FROM ({sql}) z) SELECT * FROM o",

        // Both.
        _ => "SELECT o.id, l.* FROM (SELECT DISTINCT id, x, y FROM t) o, LATERAL (WITH TRAMPOLINE p(b INTEGER, id INTEGER, x INTEGER, y INTEGER) BRANCH(b) AS " +
             "(SELECT 1, id, x, y FROM t WHERE id <= o.id BRANCH 1: WITH t AS (SELECT id, x, y FROM p), f AS (SELECT k, v FROM f WHERE k <> o.x OR v = o.y) " +
             $"SELECT 0, z.n, z.x, z.y FROM ({sql}) z) SELECT id AS i2, x, y FROM p) l",
    };

    private string Branch(int branches)
    {
        if (cyclic)
        {
            // Goes on until a lookup says that it ends.
            var on = Core("w", branches, Scoped("w"), cyc: true);
            return "SELECT 0, n, x, y, s, r FROM w UNION ALL " + on;
        }

        switch (r.Next(6))
        {
            case 0:
                return Core("w", branches, Scoped("w")) + " UNION ALL " + Core("w", branches, Scoped("w"));
            case 1:
            {
                // A CTE with a lookup, read twice.
                var c = New();
                var inner = Source(Scoped("w"), "w", out var scope);
                var body = $"SELECT w.n AS n, {Int(scope)} AS x, {Int(scope)} AS y, {Str(scope)} AS s, {Dbl(scope)} AS r FROM {inner}{Where(scope)}";
                return $"WITH {c} AS ({body}) {Core(c, branches, Scoped(c))} UNION ALL {Core(c, branches, Scoped(c))}";
            }

            case 2:
            {
                // A derived table.
                var c = New();
                var inner = Source(Scoped("w"), "w", out var scope);
                var body = $"SELECT w.n AS n, {Int(scope)} AS x, {Int(scope)} AS y, {Str(scope)} AS s, {Dbl(scope)} AS r FROM {inner}{Where(scope)}";
                return Core($"({body}) {c}", branches, Scoped(c), name: c);
            }

            default:
                return Core("w", branches, Scoped("w"));
        }
    }

    private static Scope Scoped(string a) => new([$"{a}.x", $"{a}.y", $"{a}.n"], [$"{a}.s"], [$"{a}.r"], []);

    private string Core(string from, int branches, Scope of, bool cyc = false, string? name = null)
    {
        name ??= from;
        var source = Source(of, from, out var scope);
        var where = Where(scope);
        if (cyc)
        {
            var l = $"1 + ABS(COALESCE({name}.x, 0)) % {branches}";
            var on = Pick($"{name}.x IS NOT NULL", $"({name}.x < 3 OR {Bool(scope)})", Bool(scope));
            return $"SELECT {(branches == 1 ? "1" : l)}, 0, (COALESCE({name}.x, 0) + {Pick("1", "2", "3")}) % 6, {Pick("0", $"{name}.y")}, " +
                $"{Pick("'c'", $"{name}.s")}, 0.5 FROM {source}{(where.Length == 0 ? " WHERE " : where + " AND ")}{on}";
        }

        if (groups && Chance(50))
        {
            var (key, value) = (Int(scope, simple: true), Int(scope, simple: true));
            return $"SELECT CASE WHEN {name}.n > 0 THEN {r.Next(1, branches + 1)} ELSE 0 END, {name}.n - 1, {key}, " +
                $"CAST({Pick("COUNT(*)", $"COUNT({value})", $"MIN({value})", $"MAX({value})", $"SUM({value})")} AS INTEGER) % 7, MIN({Str(scope)}), MAX({Dbl(scope)}) " +
                $"FROM {source}{where} GROUP BY {name}.n, {key}";
        }

        var label = branches == 1 || Chance(50) ? r.Next(1, branches + 1).ToString(CultureInfo.InvariantCulture)
            : $"CASE WHEN {Bool(scope)} THEN {r.Next(1, branches + 1)} ELSE {r.Next(0, branches + 1)} END";
        return $"SELECT CASE WHEN {name}.n > 0 THEN {label} ELSE 0 END, {name}.n - 1, {Int(scope)}, {Int(scope)}, {Str(scope)}, {Dbl(scope)} FROM {source}{where}";
    }

    private (string Sql, Scope Has) Table()
    {
        var a = New();
        Scope Two(string k, string v) => new([$"{a}.{k}", $"{a}.{v}"], [], [], []);
        var which = r.Next(11);
        if (alike && Chance(85))
        {
            which = _table ??= which;
        }

        return which switch
        {
            0 or 1 => ($"f {a}", Two("k", "v")),
            2 or 3 => ($"e {a}", Two("src", "dst")),
            4 => ($"(SELECT k, MAX(v) AS v FROM f GROUP BY k) {a}", Two("k", "v")),
            5 => ($"(SELECT k, v FROM f WHERE v > {r.Next(3)}) {a}", Two("k", "v")),
            6 => ($"(SELECT MAX(v) AS v, MIN(k) AS k FROM f{Pick("", " HAVING COUNT(*) > 2")}) {a}", Two("k", "v")),
            7 => ($"(SELECT DISTINCT src AS k, dst % 3 AS v FROM e) {a}", Two("k", "v")),
            8 or 9 => ($"g {a}", new([], [$"{a}.s"], [$"{a}.r"], [$"{a}.k", $"{a}.d"])),
            _ => ($"(SELECT e.src AS k, f.v AS v FROM e LEFT JOIN f ON e.dst = f.k) {a}", Two("k", "v")),
        };
    }

    private string Source(Scope of, string from, out Scope scope)
    {
        scope = new([.. of.Ints], [.. of.Strings], [.. of.Doubles], [.. of.Wide]);
        var sb = new StringBuilder(from);
        var joins = Pick(0, 1, 1, 1, 2, 2, 3);
        for (var i = 0; i < joins; i++)
        {
            if (i > 0 || !Chance(20))
            {
                if (Chance(12))
                {
                    // A dependent one.
                    var a = New();
                    var key = Int(scope, simple: true);
                    var body = Pick(
                        $"SELECT f.v AS v, f.k AS k FROM f WHERE f.k = {key}",
                        $"SELECT f.v AS v, f.k AS k FROM f WHERE f.k = {key} AND f.v > {Int(scope, simple: true)}",
                        $"SELECT e.dst AS v, e.src AS k FROM e LEFT JOIN f ON f.k = e.dst WHERE e.src = {key}",
                        $"SELECT e.dst + {key} AS v, 1 AS k FROM e WHERE e.src = {key}");
                    var on = Pick("TRUE", $"{a}.v > {Int(scope, simple: true)}");
                    sb.Append(CultureInfo.InvariantCulture, $" {Pick("JOIN", "LEFT JOIN", "LEFT JOIN")} LATERAL ({body}) {a} ON {on}");
                    scope.Ints.Add($"{a}.v");
                    scope.Ints.Add($"{a}.k");
                    continue;
                }

                var (table, has) = Table();
                var kind = Pick("JOIN", "LEFT JOIN", "LEFT JOIN", "LEFT JOIN");
                if (alike && Chance(85))
                {
                    kind = _kind ??= Pick("JOIN", "LEFT JOIN");
                }

                var condition = On(scope, has);
                sb.Append(CultureInfo.InvariantCulture, $" {kind} {table} ON {condition}");
                Add(scope, has);
            }
            else
            {
                var (table, has) = Table();
                var condition = On(scope, has);
                sb.Insert(0, $"{table} RIGHT JOIN ").Append(CultureInfo.InvariantCulture, $" ON {condition}");
                Add(scope, has);
            }
        }

        return sb.ToString();
    }

    private static void Add(Scope scope, Scope has)
    {
        scope.Ints.AddRange(has.Ints);
        scope.Strings.AddRange(has.Strings);
        scope.Doubles.AddRange(has.Doubles);
        scope.Wide.AddRange(has.Wide);
    }

    private string On(Scope rows, Scope table)
    {
        var parts = new List<string>();
        var keys = Pick(0, 1, 1, 1, 1, 2);
        if (alike && Chance(75))
        {
            keys = 0;
            parts.Add($"{(table.Ints.Count > 0 ? table.Ints[0] : table.Wide[0])} = {Int(rows, simple: true)}");
        }

        for (var i = 0; i < keys; i++)
        {
            var eq = Pick("=", "=", "=", "IS NOT DISTINCT FROM");
            if (table.Ints.Count > 0)
            {
                parts.Add($"{Pick([.. table.Ints])} {eq} {Int(rows, simple: true)}");
            }
            else
            {
                parts.Add(r.Next(4) switch
                {
                    0 => $"{table.Strings[0]} {eq} {rows.Strings[0]}",
                    1 => $"{table.Doubles[0]} {eq} {rows.Doubles[0]}",
                    _ => $"{Pick([.. table.Wide])} {eq} {Int(rows, simple: true)}",
                });
            }
        }

        if (parts.Count == 0 || Chance(35))
        {
            var i = table.Ints.Count > 0 ? Pick([.. table.Ints]) : Pick([.. table.Wide]);
            parts.Add(r.Next(errors ? 6 : 5) switch
            {
                0 => $"{i} > {Int(rows, simple: true)}",
                1 => $"{i} <> {r.Next(5)}",
                2 => $"{Int(rows, simple: true)} > {r.Next(4)}",
                3 => $"{i} <= COALESCE({Int(rows, simple: true)}, 2)",
                4 => $"({i} > 2 OR {Int(rows, simple: true)} IS NULL)",
                _ => $"12 / ({i} - {Int(rows, simple: true)}) <> 3",
            });
        }

        return string.Join(" AND ", parts);
    }

    private string Where(Scope scope)
    {
        var n = Pick(0, 0, 1, 1, 2);
        return n == 0 ? "" : " WHERE " + string.Join(" AND ", Enumerable.Range(0, n).Select(_ => Bool(scope)));
    }

    private string Bool(Scope scope)
    {
        var i = Int(scope, simple: true);
        if (_depth > 0)
        {
            return $"{i} > {r.Next(4)}";
        }

        _depth++;
        try
        {
            var inner = Pick(
                "SELECT k FROM f",
                "SELECT v FROM f",
                "SELECT src FROM e",
                $"SELECT v FROM f WHERE f.k = {Int(scope, simple: true)}",
                $"SELECT dst FROM e WHERE e.src = {Int(scope, simple: true)}",
                "SELECT CAST(k AS INTEGER) FROM g",
                "SELECT k FROM f WHERE v > 2");
            return r.Next(12) switch
            {
                0 => $"{i} > {r.Next(4)}",
                1 => $"{i} IS {Pick("", "NOT ")}NULL",
                2 => $"{i} IN ({inner})",
                3 or 4 => $"{i} NOT IN ({inner})",
                5 => $"EXISTS (SELECT 1 FROM f WHERE f.k = {i})",
                6 => $"NOT EXISTS (SELECT 1 FROM f WHERE f.k = {i}{Pick("", $" AND f.v = {Int(scope, simple: true)}")})",
                7 => $"{i} {Pick("<", ">", "=")} {Scalar(scope)}",
                8 => $"({i} < 3 OR {Int(scope, simple: true)} IN ({inner}))",
                9 => $"({i} < 3 OR {Int(scope, simple: true)} NOT IN ({inner}))",
                10 => $"COALESCE({i} IN ({inner}), {Pick("TRUE", "FALSE")})",
                _ => $"({i} IS NULL OR EXISTS (SELECT 1 FROM e WHERE e.dst = {i}))",
            };
        }
        finally
        {
            _depth--;
        }
    }

    private string Scalar(Scope scope)
    {
        var k = Int(scope, simple: true);
        return Pick(
            "(SELECT MAX(v) FROM f)",
            "(SELECT CAST(COUNT(*) AS INTEGER) FROM f)",
            "(SELECT MIN(dst) FROM e WHERE src > 1)",
            "(SELECT MAX(k) FROM f WHERE v = 9)",
            $"(SELECT MAX(v) FROM f WHERE f.k = {k})",
            $"(SELECT CAST(COUNT(*) AS INTEGER) FROM f WHERE f.k = {k})",
            $"(SELECT CAST(COUNT(v) AS INTEGER) + 1 FROM f WHERE f.k = {k})",
            $"(SELECT COALESCE(MIN(dst), 4) FROM e WHERE e.src = {k})",
            $"(SELECT CAST(COUNT(*) AS INTEGER) FROM g WHERE g.k = {k})",
            $"(SELECT MAX(v) FROM f WHERE f.k = {k} HAVING COUNT(*) > 1)",
            $"(SELECT MIN(e.dst) FROM e JOIN f ON e.src = f.k WHERE f.v = {k})");
    }

    private string Int(Scope scope, bool simple = false)
    {
        var a = Pick([.. scope.Ints]);
        if (simple)
        {
            return a;
        }

        return r.Next(errors ? 10 : 9) switch
        {
            0 or 1 or 2 => a,
            3 => $"({a} + 1) % 5",
            4 => $"COALESCE({a}, {r.Next(4)})",
            5 => $"({a} + {Pick([.. scope.Ints])}) % 5",
            6 when _depth == 0 => $"({Scalar(scope)}) % 5",
            6 or 7 => $"CASE WHEN {Bool(scope)} THEN {a} ELSE {Pick([.. scope.Ints])} END",
            8 when scope.Wide.Count > 0 => $"CAST({Pick([.. scope.Wide])} AS INTEGER)",
            8 => a,
            _ => $"(12 / ({a} - {Pick([.. scope.Ints])})) % 5",
        };
    }

    private string Str(Scope scope) => r.Next(4) switch
    {
        0 => "'a'",
        1 => $"COALESCE({Pick([.. scope.Strings])}, 'z')",
        _ => Pick([.. scope.Strings]),
    };

    private string Dbl(Scope scope) => r.Next(4) switch
    {
        0 => "0.5",
        1 => $"-{Pick([.. scope.Doubles])}",
        _ => Pick([.. scope.Doubles]),
    };
}
