# Decorrelation: subqueries that read the queries they are nested in

A correlated subquery reads columns of a query it is nested in: `(SELECT COUNT(*) FROM b WHERE b.y < a.x)` in a
query over `a`. SQL evaluates it once for each outer row; an incremental engine cannot, so the resolver rewrites
every correlated subquery into a plan of ordinary nodes that reads no column outside itself, and joins its result
back to the outer rows. This note says how, what it means, and what it costs. The meaning is DuckDB 2.0.1's
(`EndToEnd/SubqueryDomainsDuckDbTests` checks it), which here is also PostgreSQL's and SQLite's.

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
and in a select list), a derived table, the branches of a set operation, the rows of `VALUES`, a CTE, a comparison with
`NOW()`. It does not reach a window function's arguments: a name there that only an enclosing query binds is unknown.

## Two ways

**Equalities, the fast case.** When every correlation is an equality `inner column = outer value` in the subquery's
outermost WHERE (a widening cast aside), and nothing else reads an outer value (below the filter, in the select list,
an aggregate or a GROUP BY of its own), the equality is taken out of the filter and the inner column becomes a key:
projected in front of the subquery's columns for `IN` and `EXISTS`, added to the aggregate's `GROUP BY` for a scalar
subquery over `Project(Aggregate(Filter(…)))`. The outer row is joined to the subquery's rows on it. A NULL outer
value matches nothing, which is the subquery's own answer (`inner = NULL` holds for no row). What a scalar subquery
computes from its aggregates is computed at the join (`CorrelatedScalarSubqueryJoinPlan.Value`) if it may raise: for every
outer row, also one whose `CASE` does not read it, and for no key that no outer row has.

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
| `Filter` over what reads none | `D` joined to its input on the predicate: an equality of an outer value and an expression of the input keys the join, the conjuncts that read no outer value filter the input first, the rest is the residual. The tables of a cross join (`FROM b, c`) are joined one after the other (`Domain.Join`): first to `D` those that an equality links to it, with those that equalities link to them; the others then to what is there, each on the conjuncts between the two, so that no pair of rows is held that a conjunct drops. A conjunct that may raise waits until those written in front of it have been evaluated |
| `Filter`, `Project`, `Unnest`, `Distinct` | the same node over the pushed input, `D`'s columns passed through |
| `Aggregate` | grouped by `D`'s columns too; a global aggregate (no `GROUP BY`) has a row over no rows (COUNT 0, the rest NULL), which a group by `D` lacks for a value with no rows: those values (`D` less the values that have a group) get that row |
| `UNION ALL`, `EXCEPT` (a difference) | each branch pushed |
| `Join` | an inner join's ON conjuncts that read an outer value are pushed as a filter above it (so an equality of an outer value keys the domain's join); then `D` on the side that reads it, the keys and residual moved with it; when both sides read it, or the side an outer join pads, on both, matched NULL to NULL, the join's own keys keeping SQL's equality by a NOT NULL filter first (on each side, or on the padded one). A `FULL JOIN` keeps every row, so those with a NULL key are padded beside it, and a row's value of `D` is that of the side that has one |
| `VALUES` with an outer value | each row projected over `D` |
| a subquery already decorrelated inside (a semi-join, a scalar join) | its input pushed, and its subquery too if that reads the domain, joined on `D` as well |
| `ORDER BY … LIMIT / OFFSET`, a window function | partitioned by `D`'s columns too: an order, a rank or a frame is one of the value's rows (a LIMIT becomes a per-partition top-k, with an OFFSET a rank and a filter on it) |
| a CTE, a recursion, a trampoline | below |

The rows whose values `D` holds are read twice, for `D` and for the join back. If they take state to compute, a CTE
computes them once for both (`ReadTwice`).

The result is joined back on `D`'s columns, a `NullSafeSemiJoinEqui` each: NULL matches NULL, since SQL evaluates the
subquery for a NULL outer value as for any other (`(SELECT COUNT(*) FROM b WHERE a.x IS NULL)` counts all of `b` for
a NULL `x`). The semi-join, the anti-join and the scalar join honour the flag in the circuit, in the loop's own
compiler and in the batch oracle. A scalar subquery that is a global aggregate under a projection reading no outer
value is grouped by `D` and no more: an outer value with no group gets the projection over the empty-set row at the
join back (`EmptyValue`), as on the fast path. A scalar subquery may return at most one row for an outer row:
`SingleRowGuard` counts its rows per value of `D`, and a second fails the step with DuckDB's error (a subquery with a
`GROUP BY` of its own therefore takes the domain path: on the fast path the guard counted every inner key's rows,
also a key no outer row has).

WHERE's conjuncts that hold no subquery filter the rows before any subquery is evaluated (`FilterFirst`), as DuckDB pushes
such a filter below its joins: a subquery is not evaluated, and raises nothing, for a row the filter drops. Two kinds stay
above the subqueries:

- one that may raise, or reads a column computed by what may raise: another conjunct may keep a row from it. Not in DuckDB's
  dialect, where both go first, as DuckDB has it (its decision on an average's digits reads that plan too);
- one that reads a column of a query further out, where no subquery needs it: the equality is found there when this query is
  decorrelated itself. Where a subquery is evaluated over `D`, or reads further out, it goes first, and links the rows of
  `D` to that query.

## CTEs and recursions

A CTE belongs to the query that declares it, and what it reads outside itself is what that query does: `CteRef.Outer` is
the scope its correlation references index. To a subquery further in, which only reads the CTE, it is a relation like any
other. When the declaring query is decorrelated, `D`'s columns go into the CTE (`Domain.Pushed`), once for all that read it: a
CTE that is computed once stays computed once, for all values of `D` together.

A loop (`WITH RECURSIVE`, `WITH MUTUALLY RECURSIVE`, `WITH TRAMPOLINE`) that reads an outer value gets `D`'s columns in front of
every relation of it (`RecursiveLoop.Over`), and its bodies are pushed like any plan. The rows carry the value round the loop,
and what a body joins, groups or counts it does within the value, so each value's loop goes its own way and all go at the same
time. Nothing about the loop changes but its columns: a trampoline that was linear still is.

The number of iterations is the largest any value needs. A loop is evaluated for every value of `D`, and one that does not end
fails the step, whichever value it is.

## LATERAL

`FROM a, LATERAL (query) t`: a subquery in FROM that reads the items before it, evaluated for each of their rows; as `JOIN
LATERAL … ON` and `LEFT JOIN LATERAL … ON` too. Unlike a subquery in WHERE or the select list it gives rows, not a value or
a yes, so its result need not be joined back to the outer rows: they can go through it themselves.

`Resolver.DependentJoin.With(p, on)` rewrites `p`, node by node, into a plan whose rows are each outer row in front of `p`'s
rows for it, those that meet `on`. As long as a node treats its rows one by one, it is the same node over the outer rows and
its input:

| node | rewritten |
|---|---|
| reads no outer value anywhere below | the outer rows joined to it on `on` |
| `Filter` | its conjuncts that read an outer value go into `on`, down to where the rows are joined: an equality keys that join. The rest filters the input |
| `Project` | the same over the rewritten input, `on` read through it |
| `UNION ALL`, `VALUES`, `Unnest` | each branch, each row, the unnest over the outer rows |
| an inner `Join` | the outer rows joined to one side, that joined to the other. The side that has to do with the outer rows first; the left if both have |
| a left join whose right side reads nothing, a semi-join, a scalar join | the same over the rewritten input; a subquery inside that reads the outer rows is evaluated over their distinct values (`Domain`) |
| an aggregate, `DISTINCT`, `LIMIT`, a window, any other join, a CTE or a loop that reads the outer rows | evaluated for the distinct values it reads (`Domain`), joined to the outer rows on them, NULL to NULL |

The last row is where the two differ from each other: `Domain` needs a set, since a row that is there twice would be counted
twice by an aggregate; the outer rows are a multiset. Everything above it is linear in the outer rows and keeps no state but
its joins'. That is what a trampoline needs (docs/design-trampoline.md): a branch `FROM t, LATERAL (SELECT … FROM edges WHERE
edges.src = t.node)` stays in the linear mode.

`LEFT JOIN LATERAL`: where the subquery is a condition on something that does not read the outer rows, under a choice of
columns, it is an ordinary left join on that condition. Else it is the join, and the outer rows that are not in it, whole
(an anti-join on all their columns), with NULLs.

## Where a scalar subquery may stand

Before: WHERE, the select list, HAVING. Now also: an aggregate's arguments and a `GROUP BY` key (evaluated for each
row before the aggregation, as hidden columns of the pre-aggregate plan, which the aggregate reads; those elsewhere in
the select list and HAVING are evaluated for each group, after it), the list of an `UNNEST` in FROM or in a select
list (hidden columns of the FROM items before it, dropped after the unnest). `GROUP BY 1` over a subquery item: an item
that reads no column but the other keys is the same for every row of a group, so it is no key and is evaluated for each
group; any other is the key, evaluated for each row, an `EXISTS` or `IN` in it too. Not recognized: a select item that repeats, spelled out, a `GROUP BY` key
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

## How it is checked

- `EndToEnd/SubqueryDomainsDuckDbTests`: 97 queries, 34 of them with `LATERAL`, over two tables with nullable columns and a list, after
  every step of random inserts and deletes into both, every compile path's accumulated output (typed, structural,
  spine, optimized) and the batch oracle over the tables as they stand against DuckDB 2.0.1's rows. Each place an
  outer value is read, each form that reads the result, NULL outer values, two levels, the nearest name, a field of
  an outer STRUCT, the preserved side of an outer join, Logica's combines as Logicanet prints them (nested over an
  outer struct's list too), recursive CTEs whose body holds a correlated subquery, `GROUP BY 1` over a subquery item,
  `SELECT *` beside `NOT IN`.
- `EndToEnd/CorrelatedSubqueriesDuckDbTests` and `Sql/CorrelatedSubqueryDomainTests`: upstream's own tests of the same (#194):
  the places a subquery can read an outer row, joined tables, the plans, and which errors a filter in front keeps away.
- `Sql/CorrelationRefusalTests`: the refusals' messages.
- `EndToEnd/CorrelatedCtesDuckDbTests`: 37 more, checked the same way: both sides of every kind of outer join, CTEs (read twice,
  one inside another, declared two levels out), recursions in every place a subquery may stand, mutual recursion.
- `EndToEnd/TrampolineCorrelatedPbtTests`: every trampoline of the other tests, its tables filtered by an outer row's values,
  against the program run once for each outer row with the values written in.
- `Sql/DecorrelationRefusalTests`: the refusals above, by their messages, and that an ungrouped column hides a name.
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
