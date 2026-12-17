// Copyright (c) clast-project. All rights reserved.
// Licensed under the MIT License. See LICENSE in the project root for license information.
namespace DbspNet.Tests.EndToEnd;

/// <summary>
/// Constant relations against DuckDB 2.0.1, through <see cref="ListsDuckDbTests"/>' check: after every step of
/// random inserts and deletes, every compile path's accumulated output equals DuckDB's rows. <c>VALUES</c>, a
/// SELECT without FROM and an UNNEST alone in FROM joined with the table, beside it, around a subquery over it,
/// as the preserved side of a LEFT JOIN and inside a correlated EXISTS.
/// </summary>
public class ConstantRelationsDuckDbTests
{
    public static TheoryData<string, string> Queries => new()
    {
        { "values-join", "SELECT t.g, v.name FROM t JOIN (VALUES (0, 'zero'), (1, 'one'), (1, 'uno')) AS v(k, name) ON t.g = v.k" },
        { "union-with-constants", "SELECT g FROM t UNION ALL SELECT 7 UNION ALL SELECT 7" },
        { "subquery-over-one-row", "SELECT (SELECT COUNT(*) FROM t) AS n, len([1, 2]) AS k" },
        { "unnest-alone-left-join", "SELECT c.x, COUNT(t.g) FROM (SELECT unnest([0, 1, 2]) AS x) AS c LEFT JOIN t ON t.g = c.x GROUP BY c.x" },
        { "values-left-join", "SELECT v.k, COUNT(t.g), MIN(t.l) FROM (VALUES (0), (1), (2), (2)) AS v(k) LEFT JOIN t ON t.g = v.k GROUP BY v.k" },
        { "unnest-alone-first", "SELECT u.x, t.g FROM UNNEST([0, 1, 1]) AS u(x), t WHERE u.x = t.g" },
        { "values-in-exists", "SELECT g, l FROM t WHERE EXISTS (SELECT 1 FROM (VALUES (1), (2)) AS v(k) WHERE v.k = t.g)" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public void EveryStep_EqualsDuckDb(string name, string sql) => ListsDuckDbTests.EveryStepEqualsDuckDb(name, sql, null);
}
