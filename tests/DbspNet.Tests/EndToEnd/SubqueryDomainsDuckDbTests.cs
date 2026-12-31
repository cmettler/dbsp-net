// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
using System.Collections;
using System.Globalization;
using CsCheck;
using DbspNet.Core.Algebra;
using DbspNet.Core.Collections;
using DbspNet.Sql.Compiler;
using DbspNet.Sql.Optimizer;
using DbspNet.Sql.Parser;
using DbspNet.Sql.Plan;
using DuckDB.NET.Data;

namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Correlated subqueries against DuckDB 2.0.1 (docs/design-decorrelation.md): after every step of random multiset
/// inserts and deletes into two tables, every compile path's accumulated output, and the batch oracle over the
/// tables as they stand, equal DuckDB's rows. The columns
/// are nullable and their values few, so outer values repeat, are NULL, and find no inner row. The queries cover
/// each place a subquery reads an outer column (any predicate in its WHERE, its select list, an aggregate's
/// argument, HAVING, a join's ON, an UNNEST of an outer list, a derived table, a set operation, VALUES), the forms
/// that read the result (a scalar, EXISTS, IN, NOT IN), a subquery nested in one that reads two levels out, and
/// subqueries in the body of a recursive CTE, which the loop's own compiler builds.
/// </summary>
[Trait("Category", OracleDepth.Category)]
public class SubqueryDomainsDuckDbTests
{
    private const string TableA = "CREATE TABLE a (k INT, x INT)";
    private const string TableB = "CREATE TABLE b (k INT, y INT, l INT[])";

    private enum CompilePath
    {
        Typed,
        Structural,
        Spine,
        Optimized,
    }

    /// <summary>Our query, and DuckDB's spelling of it where it differs.</summary>
    public static TheoryData<string, string, string?> Queries => new()
    {
        { "scalar-non-equi", "SELECT a.k, a.x FROM a WHERE a.x > (SELECT MAX(b.y) FROM b WHERE b.k < a.k)", null },
        { "count-non-equi", "SELECT a.k, a.x, (SELECT COUNT(*) FROM b WHERE b.y <= a.x) AS c FROM a", null },
        { "count-of-a-computed-equality", "SELECT a.k, (SELECT COUNT(*) FROM b WHERE b.y = a.x + 1) AS c FROM a", null },
        { "null-outer-value-is-evaluated", "SELECT a.x, (SELECT COUNT(*) FROM b WHERE a.x IS NULL) AS c, (SELECT MIN(b.y) FROM b WHERE COALESCE(b.k, -1) = COALESCE(a.x, -1)) AS m FROM a", null },
        { "exists-non-equi", "SELECT a.k, a.x FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.y > a.x)", null },
        { "not-exists-of-a-computed-equality", "SELECT a.k, a.x FROM a WHERE NOT EXISTS (SELECT 1 FROM b WHERE b.y = a.x + 1)", null },
        { "exists-of-an-aggregate", "SELECT a.k FROM a WHERE EXISTS (SELECT COUNT(*) FROM b WHERE b.y < a.x)", null },
        { "exists-in-select", "SELECT a.k, EXISTS (SELECT 1 FROM b WHERE b.k <> a.k) AS e FROM a", null },
        { "in-non-equi", "SELECT a.k, a.x FROM a WHERE a.x IN (SELECT b.y FROM b WHERE b.k <> a.k)", null },
        { "not-in-nullable", "SELECT a.k, a.x FROM a WHERE a.x NOT IN (SELECT b.y FROM b WHERE b.k = a.k OR b.k IS NULL)", null },
        { "in-in-select", "SELECT a.k, a.x, a.x IN (SELECT b.y FROM b WHERE b.k > a.k) AS i FROM a", null },
        { "outer-value-in-an-aggregate", "SELECT a.k, a.x, (SELECT SUM(b.y * a.x) FROM b WHERE b.k = a.k) AS s FROM a", null },
        { "outer-value-in-the-select-list", "SELECT a.k, (SELECT DISTINCT a.x + 1 FROM b WHERE b.k = a.k) AS v FROM a", null },
        { "outer-value-in-a-group", "SELECT a.k, (SELECT COUNT(*) + a.x FROM b WHERE b.y > a.k) AS v FROM a", null },
        { "having", "SELECT a.k, a.x FROM a WHERE EXISTS (SELECT b.k FROM b GROUP BY b.k HAVING SUM(b.y) > a.x)", null },
        { "join-on", "SELECT a.k, (SELECT COUNT(*) FROM b JOIN b AS c ON b.k = c.k AND c.y < a.x) AS n FROM a", null },
        { "both-join-sides", "SELECT a.k, (SELECT COUNT(*) FROM (SELECT y FROM b WHERE b.k = a.k) AS p JOIN (SELECT y FROM b WHERE b.y > a.x) AS q ON p.y = q.y) AS n FROM a", null },
        { "unnest-of-an-outer-list", "SELECT b.k, (SELECT SUM(u.e) FROM UNNEST(b.l) AS u(e)) AS s FROM b", null },
        { "duckdb-unnest-of-an-outer-list", "SELECT b.k, b.l, (SELECT ARRAY_AGG(u.e ORDER BY u.e NULLS LAST) FROM (SELECT unnest(b.l) AS e) AS u WHERE u.e > 0) AS p FROM b", null },
        { "derived-table", "SELECT a.k, (SELECT COUNT(*) FROM (SELECT DISTINCT b.y FROM b WHERE b.k <> a.k) AS u) AS n FROM a", null },
        { "union-all", "SELECT a.k, (SELECT COUNT(*) FROM (SELECT b.y FROM b WHERE b.y < a.x UNION ALL SELECT b.k FROM b WHERE b.k = a.k) AS u) AS n FROM a", null },
        { "values", "SELECT a.k, (SELECT SUM(v.c) FROM (VALUES (a.x), (a.k), (1)) AS v(c)) AS s FROM a", null },
        { "two-levels", "SELECT a.k, (SELECT COUNT(*) FROM b WHERE b.y > (SELECT MIN(c.y) FROM b AS c WHERE c.k = a.k)) AS n FROM a", null },
        { "two-levels-non-equi", "SELECT a.k, a.x, (SELECT COUNT(*) FROM b WHERE b.y < a.x AND EXISTS (SELECT 1 FROM b AS c WHERE c.k = b.k AND c.y > a.x)) AS n FROM a", null },
        { "subquery-in-an-aggregate", "SELECT a.k, SUM((SELECT COUNT(*) FROM b WHERE b.y < a.x)) AS s FROM a GROUP BY a.k", null },
        { "subquery-in-a-group-key", "SELECT MIN(a.x) AS m, COUNT(*) AS n FROM a GROUP BY (SELECT COUNT(*) FROM b WHERE b.y < a.x)", null },
        { "subquery-in-an-unnested-list", "SELECT b.k, u.e FROM b, (SELECT unnest((SELECT ARRAY_AGG(c.y) FROM b AS c WHERE c.k = b.k)) AS e) AS u", null },
        { "scalar-in-a-recursive-cte", "WITH RECURSIVE r AS (SELECT 0 AS n UNION SELECT r.n + 1 FROM r WHERE r.n < 4 AND (SELECT COUNT(*) FROM b WHERE b.y <= r.n) <= 1) SELECT n FROM r", null },
        { "exists-for-a-null-outer-value", "SELECT a.k, a.x FROM a WHERE EXISTS (SELECT 1 FROM b WHERE a.x IS NULL OR b.y = a.x + 1)", null },
        { "two-levels-null-outer-value", "SELECT a.k, a.x, (SELECT COUNT(*) FROM b WHERE EXISTS (SELECT 1 FROM b AS c WHERE c.k = b.k AND (c.y > a.x OR a.x IS NULL))) AS n FROM a", null },
        { "nearest-level-wins", "SELECT a.k, (SELECT COUNT(*) FROM b WHERE EXISTS (SELECT 1 FROM (VALUES (1), (2)) AS v(z) WHERE v.z = k)) AS n FROM a", null },
        { "right-join-side", "SELECT a.k, (SELECT COUNT(*) FROM b JOIN (SELECT c.y FROM b AS c WHERE c.y > a.x) AS q ON b.y = q.y AND b.k < a.x) AS n FROM a", null },
        { "except", "SELECT a.k, (SELECT COUNT(*) FROM (SELECT b.y FROM b WHERE b.k <> a.k EXCEPT SELECT b.y FROM b WHERE b.y > a.x) AS u) AS n FROM a", null },
        { "equality-and-a-correlated-derived-table", "SELECT a.k, (SELECT MAX(u.y) FROM (SELECT b.y, b.k FROM b WHERE b.y < a.x) AS u WHERE u.k = a.k) AS m FROM a", null },
        { "in-with-an-outer-value-in-the-select-list", "SELECT a.k, a.x FROM a WHERE a.x IN (SELECT b.y + a.k FROM b WHERE b.k = a.k)", null },
        { "count-with-a-conjunct-of-its-own", "SELECT a.k, (SELECT COUNT(*) FROM b WHERE b.y < a.x AND b.k IS NOT NULL) AS c FROM a", null },
        { "exists-of-an-equality-and-a-correlated-derived-table", "SELECT a.k FROM a WHERE EXISTS (SELECT 1 FROM (SELECT b.k FROM b WHERE b.y < a.k) AS u WHERE u.k = a.k)", null },
        { "both-join-sides-with-null-keys", "SELECT a.k, a.x, (SELECT COUNT(*) FROM (SELECT y FROM b WHERE b.k = a.k OR b.k IS NULL) AS p JOIN (SELECT y FROM b WHERE b.k > a.x OR a.x IS NULL) AS q ON p.y = q.y) AS n FROM a", null },
        { "two-levels-non-equi-scalar", "SELECT a.k, (SELECT COUNT(*) FROM b WHERE b.y > (SELECT MIN(c.y) FROM b AS c WHERE c.k < a.k + b.k)) AS n FROM a", null },
        { "left-join-preserved-side", "SELECT a.k, (SELECT COUNT(c.y) + COUNT(*) FROM (SELECT b.y FROM b WHERE b.k < a.k) AS p LEFT JOIN b AS c ON p.y = c.y) AS n FROM a", null },
        { "left-join-on-reads-the-outer-value", "SELECT a.k, a.x, (SELECT COUNT(c.y) + COUNT(*) FROM b LEFT JOIN b AS c ON b.y = c.y AND b.k < a.x) AS n FROM a", null },
        { "right-join-preserved-side", "SELECT a.k, (SELECT COUNT(c.k) + COUNT(*) FROM b AS c RIGHT JOIN (SELECT b.y FROM b WHERE b.k < a.k) AS p ON p.y = c.y) AS n FROM a", null },
        { "group-by-a-subquery-item", "SELECT (SELECT COUNT(*) FROM b WHERE b.y < a.x) AS g, COUNT(*) AS n FROM a GROUP BY 1", null },
        { "star-with-not-in", "SELECT * FROM a WHERE a.x NOT IN (SELECT b.y FROM b WHERE b.k = a.k)", null },
        { "scalar-with-a-group-by-of-its-own", "SELECT a.k, (SELECT SUM(b.y) FROM b WHERE b.k = a.k GROUP BY b.k) AS s FROM a", null },
        { "join-on-an-equality-with-an-outer-value", "SELECT a.k, (SELECT COUNT(*) FROM b JOIN b AS c ON b.k = c.k AND c.y = a.x) AS n FROM a", null },
        { "a-filter-then-subqueries", "SELECT a.k, a.x FROM a, b WHERE a.k = b.k AND EXISTS (SELECT 1 FROM b AS c WHERE c.y < a.x) AND a.x > (SELECT MIN(c.y) FROM b AS c WHERE c.k <> a.k)", null },
        { "field-of-an-outer-struct", "SELECT t.k, (SELECT COUNT(*) FROM b WHERE b.y < t.s.v) AS n, (SELECT MAX(b.k) FROM b WHERE b.y = s.w) AS m FROM (SELECT a.k, {'v': a.x, 'w': a.k} AS s FROM a) AS t", null },
        // Logica's combine as Logicanet prints it: an aggregate over the entangled unnest of [0], and ArgMax's
        // ARRAY_AGG ordered by the arg.
        { "logica-combine", "SELECT b.k, (SELECT SUM((CASE WHEN u_2.unnested_pod = 0 THEN u.unnested_pod * 2 ELSE NULL END)) AS logica_value FROM (select unnest(b.l) as unnested_pod) as u, (select unnest([0]) as unnested_pod) as u_2 WHERE u.unnested_pod > 0) AS c FROM b", null },
        { "logica-arg-max-combine", "SELECT a.k, (SELECT ARRAY_AGG(((CASE WHEN u_2.unnested_pod = 0 THEN {'arg': b.y, 'value': b.y + a.x} ELSE NULL END)).value ORDER BY ((CASE WHEN u_2.unnested_pod = 0 THEN {'arg': b.y, 'value': b.y + a.x} ELSE NULL END)).arg) AS logica_value FROM b, (select unnest([0]) as unnested_pod) as u_2 WHERE b.k = a.k) AS c FROM a", null },
        // A combine nested in a combine over the list of an outer struct (modification_inside).
        { "logica-nested-combine", "SELECT t.k, (SELECT SUM((SELECT SUM(w.v) FROM (select unnest((u.c).items) as v) as w)) FROM (select unnest(t.cities) as c) as u) AS total FROM (SELECT b.k, [{'n': b.y, 'items': b.l}] AS cities FROM b) AS t", null },
        { "limit", "SELECT a.k, (SELECT b.y FROM b WHERE b.k < a.k ORDER BY b.y NULLS LAST LIMIT 1) AS y FROM a", null },
        { "limit-with-an-offset", "SELECT a.k, (SELECT COUNT(u.y) FROM (SELECT b.y FROM b WHERE b.k <= a.k ORDER BY b.y NULLS LAST LIMIT 2 OFFSET 1) AS u) AS n FROM a", null },
        { "window-aggregate", "SELECT a.k, a.x FROM a WHERE a.x IN (SELECT SUM(b.y) OVER (PARTITION BY b.k) AS r FROM b WHERE b.k < a.k)", null },
        { "window-rank", "SELECT a.k, a.x FROM a WHERE a.x IN (SELECT RANK() OVER (ORDER BY b.y NULLS LAST) AS r FROM b WHERE b.k < a.k)", null },
        { "window-lag", "SELECT a.k, a.x FROM a WHERE a.x IN (SELECT LAG(b.y) OVER (PARTITION BY b.k ORDER BY b.y NULLS LAST) AS p FROM b WHERE b.k < a.k)", null },
        { "window-rank-below-a-filter", "SELECT a.k, a.x FROM a WHERE EXISTS (SELECT 1 FROM (SELECT b.y, ROW_NUMBER() OVER (PARTITION BY b.k ORDER BY b.y NULLS LAST) AS rn FROM b WHERE b.k = a.k) AS t WHERE rn <= 1 AND t.y = a.x)", null },
        { "window-partitioned-by-an-outer-value", "SELECT a.k, a.x FROM a WHERE EXISTS (SELECT 1 FROM (SELECT b.k, b.y, RANK() OVER (PARTITION BY a.x ORDER BY b.y NULLS LAST) AS rn FROM b) AS t WHERE rn <= 2 AND t.k = a.k)", null },
        { "limit-in", "SELECT a.k, a.x FROM a WHERE a.x IN (SELECT b.y FROM b WHERE b.k = a.k ORDER BY b.y NULLS LAST LIMIT 1)", null },
        { "limit-two-levels", "SELECT a.k FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.k = a.k AND b.y IN (SELECT c.y FROM b AS c WHERE c.k = a.x ORDER BY c.y NULLS LAST LIMIT 1))", null },
        { "left-join-padded-side", "SELECT a.k, (SELECT 10 * COUNT(*) + COUNT(d.y) FROM b AS c LEFT JOIN (SELECT b.y FROM b WHERE b.k = a.k) AS d ON d.y = c.y) AS n FROM a", null },
        { "full-join-padded-side", "SELECT a.k, (SELECT 10 * COUNT(*) + COUNT(d.y) FROM b AS c FULL JOIN (SELECT b.y FROM b WHERE b.k = a.k) AS d ON d.y = c.y) AS n FROM a", null },

        // LATERAL: what it reads goes through it one by one, or through what looks at several rows as values.
        { "lateral", "SELECT a.k, a.x, t.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k = a.k) AS t", null },
        { "lateral-non-equi", "SELECT a.k, a.x, t.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k < a.k OR a.x IS NULL) AS t", null },
        { "lateral-uncorrelated", "SELECT a.k, t.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k = 1) AS t WHERE t.y > a.x", null },
        { "lateral-in-the-select-list", "SELECT t.*, a.k FROM a CROSS JOIN LATERAL (SELECT b.y + a.x AS v, a.k AS w FROM b WHERE b.k = 1) AS t", null },
        { "lateral-on", "SELECT a.k, a.x, t.v FROM a JOIN LATERAL (SELECT b.y + a.x AS v, b.k FROM b WHERE b.y < 2) AS t ON t.k = a.k AND t.v > a.x", null },
        { "lateral-values", "SELECT a.k, t.v FROM a, LATERAL (SELECT v.c + a.k AS v FROM (VALUES (a.x), (a.k), (1)) AS v(c) WHERE v.c <> a.x) AS t", null },
        { "lateral-no-from", "SELECT a.k, t.v FROM a, LATERAL (SELECT a.k * 10 + a.x AS v) AS t WHERE t.v > 0", null },
        { "lateral-union-all", "SELECT a.k, t.v FROM a, LATERAL (SELECT b.y AS v FROM b WHERE b.k = a.k UNION ALL SELECT a.x UNION ALL SELECT b.k FROM b WHERE b.y > a.x) AS t", null },
        { "lateral-unnest", "SELECT b.k, t.v FROM b, LATERAL (SELECT u.e + b.k AS v FROM (SELECT unnest(b.l) AS e) AS u WHERE u.e > 0) AS t", null },
        { "lateral-aggregate", "SELECT a.k, a.x, t.n, t.s FROM a, LATERAL (SELECT COUNT(*) AS n, SUM(b.y) AS s FROM b WHERE b.y < a.x) AS t", null },
        { "lateral-group-by", "SELECT a.k, a.x, t.k, t.s FROM a, LATERAL (SELECT b.k, SUM(b.y + a.x) AS s FROM b WHERE b.k = a.k OR b.k = 1 GROUP BY b.k) AS t", null },
        { "lateral-distinct", "SELECT a.k, a.x, t.y FROM a, LATERAL (SELECT DISTINCT b.y FROM b WHERE b.k <> a.k) AS t WHERE t.y = a.x", null },
        { "lateral-except", "SELECT a.k, t.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k <> a.k EXCEPT SELECT b.y FROM b WHERE b.y > a.x) AS t", null },
        { "lateral-limit", "SELECT a.k, a.x, t.y, t.k FROM a, LATERAL (SELECT b.y, b.k FROM b WHERE b.k <= a.k ORDER BY b.y DESC NULLS LAST, b.k LIMIT 2) AS t", null },
        { "lateral-window", "SELECT a.k, t.y, t.r FROM a, LATERAL (SELECT b.y, RANK() OVER (ORDER BY b.y NULLS LAST) AS r FROM b WHERE b.k <= a.k) AS t", null },
        { "lateral-join-reads-by-the-left", "SELECT a.k, t.y, t.z FROM a, LATERAL (SELECT b.y, c.y AS z FROM b JOIN b AS c ON b.y = c.k WHERE b.k = a.k) AS t", null },
        { "lateral-join-reads-by-the-right", "SELECT a.k, t.y, t.z FROM a, LATERAL (SELECT b.y, c.y AS z FROM b JOIN (SELECT b.k, b.y FROM b WHERE b.k = a.k) AS c ON b.y = c.y) AS t", null },
        { "lateral-join-reads-by-both", "SELECT a.k, a.x, t.y, t.z FROM a, LATERAL (SELECT p.y, q.y AS z FROM (SELECT b.k, b.y FROM b WHERE b.k = a.k) AS p JOIN (SELECT b.k, b.y FROM b WHERE b.y > a.x) AS q ON p.y = q.k AND q.y <> a.k) AS t", null },
        { "lateral-join-reads-by-on", "SELECT a.k, t.y, t.z FROM a, LATERAL (SELECT b.y, c.y AS z FROM b JOIN b AS c ON b.k = c.k AND c.y = a.x) AS t", null },
        { "lateral-left-join-inside", "SELECT a.k, t.y, t.z FROM a, LATERAL (SELECT p.y, c.y AS z FROM (SELECT b.y FROM b WHERE b.k = a.k) AS p LEFT JOIN b AS c ON p.y = c.k) AS t", null },
        { "lateral-exists-inside", "SELECT a.k, a.x, t.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k = a.k AND EXISTS (SELECT 1 FROM b AS c WHERE c.k = b.y AND c.y > a.x)) AS t", null },
        { "lateral-not-in-inside", "SELECT a.k, a.x, t.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k = a.k AND a.x NOT IN (SELECT c.y FROM b AS c WHERE c.k = b.y)) AS t", null },
        { "lateral-scalar-inside", "SELECT a.k, a.x, t.y, t.n FROM a, LATERAL (SELECT b.y, (SELECT COUNT(*) FROM b AS c WHERE c.k = b.k AND c.y < a.x) AS n FROM b WHERE b.k = a.k) AS t", null },
        { "lateral-scalar-of-its-own-inside", "SELECT a.k, t.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k = a.k AND b.y >= (SELECT MIN(c.y) FROM b AS c WHERE c.k = 1)) AS t", null },
        { "lateral-twice", "SELECT a.k, a.x, t.y, u.y FROM a, LATERAL (SELECT b.y FROM b WHERE b.k = a.k) AS t, LATERAL (SELECT c.y FROM b AS c WHERE c.k = t.y AND c.y <> a.x) AS u", null },
        { "lateral-in-lateral", "SELECT a.k, a.x, t.y, t.z FROM a, LATERAL (SELECT b.y, u.z FROM b, LATERAL (SELECT c.y AS z FROM b AS c WHERE c.k = b.y AND c.y >= a.x) AS u WHERE b.k = a.k) AS t", null },
        { "lateral-aggregate-in-lateral", "SELECT a.k, a.x, t.y, t.n FROM a, LATERAL (SELECT b.y, u.n FROM b, LATERAL (SELECT COUNT(*) AS n FROM b AS c WHERE c.k = b.y AND c.y >= a.x) AS u WHERE b.k = a.k) AS t", null },
        { "lateral-in-a-subquery", "SELECT a.k, a.x, (SELECT SUM(t.y) FROM b, LATERAL (SELECT c.y FROM b AS c WHERE c.k = b.y AND c.y > a.x) AS t WHERE b.k = a.k) AS s FROM a", null },
        { "lateral-aggregate-in-a-subquery", "SELECT a.k, a.x, (SELECT SUM(t.n) FROM b, LATERAL (SELECT COUNT(*) AS n FROM b AS c WHERE c.k = b.y AND c.y > a.x) AS t) AS s FROM a", null },
        { "lateral-left", "SELECT a.k, a.x, t.y FROM a LEFT JOIN LATERAL (SELECT b.y FROM b WHERE b.k = a.k AND b.y > 0) AS t ON true", null },
        { "lateral-left-computed", "SELECT a.k, a.x, t.v, t.one FROM a LEFT JOIN LATERAL (SELECT b.y + a.x AS v, 1 AS one FROM b WHERE b.k = a.k) AS t ON true", null },
        { "lateral-left-aggregate", "SELECT a.k, a.x, t.k, t.n FROM a LEFT JOIN LATERAL (SELECT b.k, COUNT(*) AS n FROM b WHERE b.y < a.x GROUP BY b.k) AS t ON true", null },
        { "lateral-left-unnest", "SELECT b.k, b.y, t.e FROM b LEFT JOIN LATERAL (SELECT u.e FROM (SELECT unnest(b.l) AS e) AS u WHERE u.e > b.k) AS t ON true", null },
        { "lateral-in-a-recursive-cte", "WITH RECURSIVE r AS (SELECT a.k, 0 AS n FROM a UNION SELECT t.y, r.n + 1 FROM r, LATERAL (SELECT b.y FROM b WHERE b.k = r.k) AS t WHERE r.n < 3) SELECT k, n FROM r", null },
        { "exists-in-a-recursive-cte", "WITH RECURSIVE r AS (SELECT 0 AS n UNION SELECT r.n + 1 FROM r WHERE r.n < 4 AND EXISTS (SELECT 1 FROM b WHERE b.y = r.n OR b.k > r.n)) SELECT n FROM r", null },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql, string? duckDbSql) => Check(name, sql, duckDbSql);

    /// <summary>Compares every compile path and the batch oracle with DuckDB after every step.</summary>
    internal static void Check(string name, string sql, string? duckDbSql)
    {
        var plan = Resolve(sql);
        // A value: NULL (-1) or 0 to 2; a list: NULL (length -1), or 0 to 3 such elements.
        var genValue = Gen.Int[-1, 2];
        var genList = Gen.Select(Gen.Int[-1, 3], genValue.Array[3]);
        var genRow = Gen.Select(Gen.Bool, genValue, genValue, genList);
        var genOp = Gen.Select(genRow, Gen.Int[0, 9], Gen.Int[0, 999]);
        genOp.Array[0, 6].Array[1, 8].Sample(steps =>
        {
            var duck = DuckDbOracle.Open(TableA, TableB);
            var queries = Enum.GetValues<CompilePath>().ToDictionary(p => p, p => Compile(plan, p));
            var accumulated = queries.Keys.ToDictionary(p => p, _ => ZSet<StructuralRow, Z64>.Empty);
            var bags = new Dictionary<string, Dictionary<string, (object?[] Row, long Count)>>
            {
                ["a"] = new(StringComparer.Ordinal),
                ["b"] = new(StringComparer.Ordinal),
            };
            var history = new List<string>();
            for (var s = 0; s < steps.Length; s++)
            {
                var deltas = new Dictionary<string, Dictionary<string, (object?[] Row, long Weight)>>
                {
                    ["a"] = new(StringComparer.Ordinal),
                    ["b"] = new(StringComparer.Ordinal),
                };
                foreach (var ((toA, k, v, list), kind, pick) in steps[s])
                {
                    var table = toA ? "a" : "b";
                    var bag = bags[table];
                    object?[] row;
                    long weight;
                    if (kind < 6 || bag.Count == 0)
                    {
                        row = kind < 2 && bag.Count > 0
                            ? bag.Values.ElementAt(pick % bag.Count).Row
                            : toA ? [Value(k), Value(v)] : [Value(k), Value(v), List(list)];
                        weight = 1;
                    }
                    else
                    {
                        var e = bag.Values.ElementAt(pick % bag.Count);
                        row = e.Row;
                        weight = kind == 9 ? -e.Count : -1;
                    }

                    var key = string.Join("|", row.Select(Cell));
                    var count = (bag.TryGetValue(key, out var have) ? have.Count : 0) + weight;
                    if (count == 0)
                    {
                        bag.Remove(key);
                    }
                    else
                    {
                        bag[key] = (row, count);
                    }

                    var delta = deltas[table];
                    delta[key] = (row, (delta.TryGetValue(key, out var d) ? d.Weight : 0) + weight);
                }

                history.Add($"step {s}: " + string.Join(", ", deltas.SelectMany(t => t.Value.Where(x => x.Value.Weight != 0).Select(x => $"{t.Key}({x.Key}) {x.Value.Weight:+#;-#}"))));
                foreach (var (path, q) in queries)
                {
                    foreach (var (table, delta) in deltas)
                    {
                        var changes = delta.Values.Where(x => x.Weight != 0).Select(x => (x.Row, x.Weight)).ToList();
                        // A table the query does not read has no input.
                        if (changes.Count > 0 && q.Inputs.ContainsKey(table))
                        {
                            q.Table(table).Push(changes);
                        }
                    }

                    q.Step();
                    accumulated[path] += q.Current;
                }

                foreach (var (table, bag) in bags)
                {
                    DuckDbOracle.Replace(duck, table, bag.Values, row => string.Join(", ", row.Select(Literal)));
                }

                var expected = Query(duck, duckDbSql ?? sql);
                var tables = bags.ToDictionary(t => t.Key, t => ZSetOf(t.Value.Values), StringComparer.Ordinal);
                var batch = Normalize(BatchPlanEvaluator.Evaluate(plan, new BatchEvalContext(tables, [])));
                Assert.True(
                    Same(batch, expected),
                    $"{name}, batch oracle, step {s}: expected {Show(expected)}, got {Show(batch)}\n  " + string.Join("\n  ", history));
                foreach (var (path, rows) in accumulated)
                {
                    var actual = Normalize(rows);
                    Assert.True(
                        Same(actual, expected),
                        $"{name}, {path} path, step {s}: expected {Show(expected)}, got {Show(actual)}\n  " + string.Join("\n  ", history));
                }
            }
        }, iter: OracleDepth.Iterations(25));
    }

    private static int? Value(int v) => v < 0 ? null : v;

    private static ZSet<StructuralRow, Z64> ZSetOf(IEnumerable<(object?[] Row, long Count)> rows)
    {
        var builder = new ZSetBuilder<StructuralRow, Z64>();
        foreach (var (row, count) in rows)
        {
            builder.Add(new StructuralRow(row), new Z64(count));
        }

        return builder.Build();
    }

    private static StructuralRow? List((int Length, int[] Items) spec) =>
        spec.Length < 0 ? null : new StructuralRow([.. spec.Items.Take(spec.Length).Select(v => (object?)Value(v))]);

    private static LogicalPlan Resolve(string sql)
    {
        var resolver = new Resolver(new Catalog());
        resolver.Resolve(Parser.ParseStatement(TableA));
        resolver.Resolve(Parser.ParseStatement(TableB));
        return ((SelectPlan)resolver.Resolve(Parser.ParseStatement(sql))).Query;
    }

    private static CompiledQuery Compile(LogicalPlan plan, CompilePath path) => path switch
    {
        CompilePath.Typed => PlanToCircuit.Compile(plan),
        CompilePath.Structural => PlanToCircuit.Compile(plan, options: new CompileOptions { ShareArrangements = true }),
        CompilePath.Spine => PlanToCircuit.Compile(plan, options: new CompileOptions { TraceFamily = TraceFamily.Spine }),
        CompilePath.Optimized => PlanToCircuit.Compile(PlanOptimizer.Optimize(plan)),
        _ => throw new ArgumentOutOfRangeException(nameof(path)),
    };

    private static string Literal(object? v) => v switch
    {
        null => "NULL",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Literal(r[i]))) + "]",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!,
    };

    /// <summary>A cell as text: numbers as integers, a list (ours a row, DuckDB's a list) as its elements.</summary>
    private static string Cell(object? v) => v switch
    {
        null => "NULL",
        sbyte or byte or short or int or long or System.Numerics.BigInteger => Convert.ToString(v, CultureInfo.InvariantCulture)!,
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        StructuralRow r => "[" + string.Join(", ", Enumerable.Range(0, r.Count).Select(i => Cell(r[i]))) + "]",
        IList l => "[" + string.Join(", ", l.Cast<object?>().Select(Cell)) + "]",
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
            var key = string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Cell(reader.IsDBNull(i) ? null : Read(reader, i))));
            rows[key] = rows.GetValueOrDefault(key) + 1;
        }

        return rows;
    }

    /// <summary>A cell; a list as a list of nullable elements (DuckDB.NET's List&lt;int&gt; refuses NULL elements).</summary>
    private static object? Read(System.Data.Common.DbDataReader reader, int i)
    {
        var type = reader.GetFieldType(i);
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(List<>))
        {
            return reader.GetValue(i);
        }

        var element = type.GetGenericArguments()[0];
        var nullable = element.IsValueType && Nullable.GetUnderlyingType(element) is null ? typeof(Nullable<>).MakeGenericType(element) : element;
        var read = typeof(System.Data.Common.DbDataReader).GetMethod(nameof(System.Data.Common.DbDataReader.GetFieldValue))!
            .MakeGenericMethod(typeof(List<>).MakeGenericType(nullable));
        return read.Invoke(reader, [i]);
    }

    private static bool Same(Dictionary<string, long> a, Dictionary<string, long> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var w) && w == kv.Value);

    private static string Show(Dictionary<string, long> rows) =>
        "{" + string.Join(", ", rows.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value == 1 ? kv.Key : $"{kv.Key} x{kv.Value}")) + "}";
}
