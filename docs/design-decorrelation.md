# Decorrelation: subqueries that read the queries they are nested in

A correlated subquery reads columns of a query it is nested in: `(SELECT COUNT(*) FROM b WHERE b.y < a.x)` in a
query over `a`. SQL evaluates it once for each outer row; an incremental engine cannot, so the resolver rewrites
every correlated subquery into a plan of ordinary nodes that reads no column outside itself, and joins its result
back to the outer rows. This note says how, what it means, and what it costs. The meaning is DuckDB 2.0.1's
(`EndToEnd/CorrelatedSubqueriesDuckDbTests` checks it), which here is also PostgreSQL's and SQLite's.

## Scopes

A subquery is resolved in an `OuterScope`: the columns of the query it is nested in (its FROM items, and the hidden
columns laid on them so far), then what that query sees outside itself, and so on out. A name the subquery does not
bind is looked up level by level, the nearest first, a column before a field of a STRUCT column at each level: a
nearer name hides a farther one, as in DuckDB. For a subquery in the select list or HAVING of a query that
aggregates, that query's level holds its groups' keys and aggregates (`Local`), and its other columns
(`Ungrouped`) still bind their names there, as an error (a column outside GROUP BY), so they hide the names further
out too. A `ResolvedCorrelationRef` indexes all levels laid end to end, the
nearest first. To the query that made the scope, an index below its own column count is a column of its own, any
other a correlation reference of its own (`OuterScope.Value`). So a subquery reads any level out, and decorrelating it
against the query that made the scope leaves each read of a farther level as a correlation reference of that query,
which the next decorrelation, one level out, takes. Nesting has no limit.

The scope reaches every place a subquery's columns are read: WHERE, the select list, an aggregate's arguments and
`ORDER BY`, `GROUP BY`, `HAVING`, `JOIN … ON`, the list of an `UNNEST` (in FROM, DuckDB's `(SELECT unnest(x)) AS t`,
and in a select list), a derived table, the branches of a set operation, the rows of `VALUES`. It does not reach a
CTE declared inside the subquery, a window function's arguments or a temporal filter: a name there that only an
enclosing query binds is unknown.

## Two ways

**Equalities, the fast case.** When every correlation is an equality `inner column = outer value` in the subquery's
outermost WHERE (a widening cast aside), and nothing else reads an outer value (below the filter, in the select list,
an aggregate or a GROUP BY of its own), the equality is taken out of the filter and the inner column becomes a key:
projected in front of the subquery's columns for `IN` and `EXISTS`, added to the aggregate's `GROUP BY` for a scalar
subquery over `Project(Aggregate(Filter(…)))`. The outer row is joined to the subquery's rows on it. A NULL outer
value matches nothing, which is the subquery's own answer (`inner = NULL` holds for no row).

**The domain of the outer values, everything else.** (Neumann and Kemper, "Unnesting Arbitrary Queries", BTW 2015;
DuckDB's and Calcite's decorrelation are built on it.) Let `D` be the distinct combinations of the outer values the
subquery reads, one column each, a `DISTINCT` over the outer plan. That plan is the query's as it was before the
subqueries were laid on it: a scalar subquery's or a non-WHERE `EXISTS`/`IN`'s layers add columns and no rows, so
it is the same rows; WHERE's `EXISTS`/`IN` are semi-joins that drop rows, so their domain may hold values no row keeps
(which costs and changes nothing: they raise no error). Over the plan after the earlier layers, each domain held the
earlier subqueries' joins, and the optimizer, which copies what it rewrites and does not share semi-joins, grew the
circuit exponentially with the subqueries of one query. The subquery is evaluated for all the values at once:
`Resolver.Domain.Push` rewrites it, node by node, into a plan whose rows are each value of `D` in front of the
subquery's rows for that value, every correlation reference reading `D`'s column:

| node | pushed |
|---|---|
| reads no outer value anywhere below | `D` × the node (a cross join) |
| `Filter` over what reads none | `D` joined to its input on the predicate: an equality of an outer value and an expression of the input keys the join, the conjuncts that read no outer value filter the input first, the rest is the residual |
| `Filter`, `Project`, `Unnest`, `Distinct` | the same node over the pushed input, `D`'s columns passed through |
| `Aggregate` | grouped by `D`'s columns too; a global aggregate (no `GROUP BY`) has a row over no rows (COUNT 0, the rest NULL), which a group by `D` lacks for a value with no rows: those values (`D` less the values that have a group) get that row |
| `UNION ALL`, `EXCEPT` (a difference) | each branch pushed |
| `Join` | an inner join's ON conjuncts that read an outer value are pushed as a filter above it (so an equality of an outer value keys the domain's join); then `D` on the side that reads it, the keys and residual moved with it; when both sides read it, on both, matched NULL to NULL, the join's own keys keeping SQL's equality by a NOT NULL filter on each side first |
| `VALUES` with an outer value | each row projected over `D` |
| a subquery already decorrelated inside (a semi-join, a scalar join) | its input pushed, and its subquery too if that reads the domain, joined on `D` as well |
| `ORDER BY … LIMIT`, a window function, the NULL-padded side of an outer join | refused by name (below) |

The result is joined back on `D`'s columns, `SemiJoinEqui.NullSafe`: NULL matches NULL, since SQL evaluates the
subquery for a NULL outer value as for any other (`(SELECT COUNT(*) FROM b WHERE a.x IS NULL)` counts all of `b` for
a NULL `x`). The semi-join, the anti-join and the scalar join honour the flag in the circuit, in the loop's own
compiler and in the batch oracle. A scalar subquery that is a global aggregate under a projection reading no outer
value is grouped by `D` and no more: an outer value with no group gets the projection over the empty-set row at the
join back (`EmptyValue`), as on the fast path. A scalar subquery may return at most one row for an outer row:
`SingleRowGuard` counts its rows per value of `D`, and a second fails the step with DuckDB's error (a subquery with a
`GROUP BY` of its own therefore takes the domain path: on the fast path the guard counted every inner key's rows,
also a key no outer row has). WHERE's conjuncts that hold no subquery filter the rows before any subquery is
evaluated, as DuckDB pushes such a filter below its joins: a subquery is not evaluated, and raises nothing, for a row
the filter drops.

## Where a scalar subquery may stand

Before: WHERE, the select list, HAVING. Now also: an aggregate's arguments and a `GROUP BY` key (evaluated for each
row before the aggregation, as hidden columns of the pre-aggregate plan, which the aggregate reads; those elsewhere in
the select list and HAVING are evaluated for each group, after it), the list of an `UNNEST` in FROM or in a select
list (hidden columns of the FROM items before it, dropped after the unnest). `GROUP BY 1` over a subquery item makes
the item the key, evaluated for each row. Not recognized: a select item that repeats, spelled out, a `GROUP BY` key
holding a subquery (`SELECT (SELECT …) … GROUP BY (SELECT …)`, which DuckDB reads as the key; here the item is
evaluated per group, where the row's columns are gone: "unknown column").

## Cost

`D` is a `DISTINCT` over the outer plan: state of one row per combination of values. Every leaf of the subquery that
reads no outer value but sits below a node that does is joined to `D`: the subquery's state is, at most, `D` times
what it reads. An equality between an outer value and an expression of the subquery's rows keys that join; any other
comparison (`b.y < a.x`, `x % y = 0`) is a cross product and a filter. DuckDB pays the same for such a predicate (a
nested-loop join; for `<` and `>` alone its range joins, IEJoin and the piecewise merge join, do better), and so does
Feldera, which keys a join on its equalities and filters the rest after it (`CalciteToDBSPCompiler`: a join with no
equality has an empty key). Incrementally, a change costs what it touches: a new outer value is evaluated against the
subquery's input, a change of the input against the values of `D`. For Logica's combines (`(SELECT ARRAY_AGG(…) FROM
unnest(t.list) …)`) `D` is the distinct lists and the leaves are their own elements: linear.

## Refused by name

- An aggregate whose arguments read columns of an enclosing query and none of the subquery's own: SQL makes it an
  aggregate of that query (`SELECT (SELECT SUM(a.x) FROM b) FROM a` is one row, the sum over `a`), which would have
  to be hoisted into it. Before the review of 5b3 it was grouped by the outer values, each row's own value, silently.

- An outer value read below the subquery's `ORDER BY … LIMIT / OFFSET` (a per-value top-k: `PartitionedTopKPlan`
  would carry it, not done).
- An outer value read below a window function (its partition would need `D`'s columns).
- An outer value read on the NULL-padded side of an outer join (it would need a null-safe outer join), and so any
  `FULL` join reading one. The preserved side, or the ON condition alone, may read it: the domain goes on the
  preserved side.

## How it is checked

- `EndToEnd/CorrelatedSubqueriesDuckDbTests`: 52 queries over two tables with nullable columns and a list, after
  every step of random inserts and deletes into both, every compile path's accumulated output (typed, structural,
  spine, optimized) and the batch oracle over the tables as they stand against DuckDB 2.0.1's rows. Each place an
  outer value is read, each form that reads the result, NULL outer values, two levels, the nearest name, a field of
  an outer STRUCT, the preserved side of an outer join, Logica's combines as Logicanet prints them (nested over an
  outer struct's list too), recursive CTEs whose body holds a correlated subquery, `GROUP BY 1` over a subquery item,
  `SELECT *` beside `NOT IN`.
- `Sql/DecorrelationRefusalTests`: the refusals above, by their messages, that the preserved side of an outer join
  (or its ON condition alone) reading an outer value is not refused, and that an ungrouped column hides a name.
- `Sql/DecorrelationTests`: the circuit grows linearly with the subqueries of one query (select list and WHERE, on
  the program path, which optimizes), an equality with an outer value in an inner join's ON keys the domain's join,
  a filter before a subquery, a subquery with a GROUP BY of its own.
- `Sql/CorrelatedExistsTests`, `CorrelatedInSubqueryTests`, `CorrelatedScalarSubqueryTests`, `InputContractTests`,
  `RandomPrograms/DataErrorTests`: the cases that used to be refused, with their results (a cast that can fail is
  computed for each row and raises, a cast that changes the value is compared after it).
- The sqllogictest gate: the 2,351 queries of select1–3 classified `non-equi-correlation` until 2026-12-18 now all
  give SQLite's answers.
- `tests/mutants/sql.toml`, the 5b3 block: each rule of the push, the null-safe keys on every path, the scopes, the
  fast path's conditions, the review's fixes.
- An inversion review (an independent agent trying to break the change, each finding checked against DuckDB 2.0.1 on
  six compile paths) found: an aggregate of the enclosing query computed in the subquery (silently wrong); the
  circuit growing exponentially with the subqueries of one query on the optimized program path; the domain over the
  FROM before WHERE's own conjuncts (a cross product's cost, and a scalar subquery's second row raised for a row the
  filter drops); an equality with an outer value in ON crossed rather than keyed; an ungrouped name bound one level
  further out; the fast path guarding every inner key of a subquery grouped by its own keys; `GROUP BY 1` over a
  subquery item refused. All fixed and tested as above. On the way it found, older than this work, NOT IN's hidden
  null count seen by `SELECT *` (fixed: the counts are projected away).
