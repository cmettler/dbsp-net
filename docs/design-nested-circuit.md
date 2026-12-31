# Nested circuits: DBSP's incremental recursion

Status: **shipped** (`DbspNet.Core.Operators.Nested`: `NestedOperators.Nested`, `NestedScope`). `WITH RECURSIVE`
and `WITH MUTUALLY RECURSIVE` compile onto it (§ SQL), with joins of every kind, aggregates, subqueries and negation
where a body reads the recursion. Snapshots save the loop's traces through the outer operators' codecs (§ Snapshots).

The reference is Feldera's `dbsp` crate at `44cbd0dd6` (2026-12-11); citations are `path:line` in
`crates/dbsp/src/` there.

## Why

The operator `WITH RECURSIVE` compiled onto before, `SemiNaiveFixpointOperator` (removed since, § Cost), maintained
one positive, set-semantic recursive relation: the body was stateless and recomputed from integrals every iteration,
it held no aggregate, no negation, no `DISTINCT` of its own and one recursive relation only, and a step cost
O(iterations × (|R| + |inputs|)) (docs/skipped.md, recursion). DBSP's answer to all of that is one construction, the
nested circuit with incremental operators inside (the DBSP paper, §6; Feldera's `recursive()`): any Z-set operator
may sit in the loop, several variables may read each other, and the loop's state carries over from step to step so
that a step costs what it changes.

## The API

```csharp
var closure = builder.Nested(scope =>
{
    var edges = scope.Import(edgesStream);                  // an outer stream into the loop (δ₀)
    var r = scope.Variable<(int Src, int Dst)>();           // a recursive variable (z⁻¹)
    var step = scope.Join(r.Stream, edges, p => p.Dst, e => e.Item1, (p, e) => (p.Src, e.Item2));
    r.Define(scope.Distinct(scope.Plus(edges, step)));     // close the loop
    return scope.Export(r.Stream);                          // out of the loop: an outer stream of changes
}, new NestedLoopOptions { Rounds = null, MaxIterations = 10_000 });
```

- `Import` brings an outer `Stream<ZSet<T, Z64>>` in; `Export` takes a `NestedStream<T>` out as a new outer
  stream. Inner streams are a type of their own, `NestedStream<T>`, so an inner stream cannot reach an outer
  operator or the reverse; a stream of another scope, or a closed one, is refused.
- `Variable<T>()` gives a `NestedVariable<T>`: `Stream` is what the body reads, `Define` closes the loop. Any
  number of variables share the scope (mutual recursion).
- Operators: `Filter`, `Map`, `FlatMap`, `Negate`, `Plus`, `Minus` (linear); `Join` (inner equi-join);
  `Distinct`; `Aggregate` (any `IAggregator`, one row per non-empty group); `SemiJoin` and `AntiJoin`, composed
  of the others.
- Each stream has its own row type.

## Meaning

Run from scratch over the inputs as they stand after an outer step `t`, the loop gives every stream a value per
iteration `v(t, i)`:

- an import holds its relation at every iteration;
- a variable holds `x(0) = ∅` and then `x(i + 1) = d(i)`, its definition's value one iteration earlier;
- an operator holds itself applied to its inputs' values.

An export leaves with its stream's value at the end of the loop: at the fixpoint, where no variable changes any
more, or at iteration `Rounds − 1`. With a variable's definition exported and `Rounds = N`, that is N applications
of the body to the empty set. Each step the export carries the change of that value against the previous step's.

That is the naive, non-inflationary iteration `x ← f(x)` from the empty set, the same as Feldera's
(`nonlinear_recursion_tests/state_machine.rs:17-19`, `harness.rs:264-285`); for a monotone body it is the least
fixpoint. No `DISTINCT` is implied: a body that wants set semantics applies `Distinct` itself, unlike Feldera's
`recursive()`, which applies it to every variable (`operator/dynamic/recursive.rs:220-258`). A body over multisets
converges only where its derivations are finite (an acyclic graph); a body with negation or aggregation may never
converge. Nothing checks monotonicity or stratification, as in Feldera (`recursion.mdx:11`).

`NestedLoopOptions`:

- `Rounds` (null: until a fixpoint) bounds the loop by meaning: the result is the bounded iteration's, and it is
  maintained incrementally like any other (§ "Rounds are consistent"). Feldera has no such option; one of its
  benchmarks builds the same bound by hand (`benches/transitive_closure_cyclic.rs:331-349`).
- `MaxIterations` (default 10,000; `int.MaxValue` lifts it) fails the step when a loop goes past it, a guard
  against divergence. Feldera has none. A loop bounded by `Rounds` at or below it never fails.

## How: changes in two dimensions

Every inner stream carries, at iteration `i` of step `t`, the change of its value in both dimensions:

```
δ(t, i) = v(t, i) − v(t, i − 1) − v(t − 1, i) + v(t − 1, i − 1)
```

Summed over every `(t', i') ≤ (t, i)` it gives back `v(t, i)`. An import's change enters at iteration 0 and is
empty after (`δ₀`); a variable's change at `i` is its definition's at `i − 1`; an export sums its stream's changes
over the iterations of the step, which is `v(t, end) − v(t − 1, end)`.

**Time.** A time is (step, iteration), ordered component by component; the least upper bound takes the larger of
each. Feldera stamps every trace update with it and, at the end of each step, moves its traces' compaction
frontier to `(t, 0)`, so updates of all earlier steps fold onto one outer coordinate and keep their iteration
(`trace.rs:291-299`, `operator/dynamic/trace.rs:1070-1077`). Here the fold is done eagerly: an update is
`(value, iteration, current step or earlier, weight)` (`TimedEntry`), and `TimedTrace.Fold` consolidates the
step's updates into the earlier ones by value and iteration at the end of the step. At iteration `i` an update is
at or before the current time when its iteration is at most `i`, whatever its step; an update of an earlier step
at a later iteration `j` lies ahead, at `(t, j)`.

**Linear operators** (filter, map, flat map, negate, plus, minus) commute with differentiation: they apply to the
changes and keep nothing.

**Join** (`NestedJoinOp`; Feldera `operator/dynamic/join.rs:651-750`, `:1710-1811`). The join is bilinear, so its
change at time `s` is the sum over every pair of a left update at `s₁` and a right update at `s₂` with
`s₁ ⊔ s₂ = s`. At iteration `i` of step `t` those are, per key: (1) the left change with every right update at or
before `(t, i)`, the right change included; (2) the right change with every left update before the left change;
(3) the left's updates of this step before `i` with the right's updates of earlier steps at exactly `i`; (4) the
same the other way round. A cursor per key and side walks the key's history through the step, as the aggregate's
does: the earlier steps' updates up to the iteration, found by bisection at the first read (the traces keep them
sorted by iteration), and this step's. A part that has retracted a row is summed by value from its second read on
and read as its sum while the sum holds at most half as many values as the part has updates; a part that only grows
(a closure's rows, each added once) is read as it is. So a change meets the other side as it stands: a row
replaced in every iteration (a counter, a loop's control row, an aggregate's output read back) costs a join its
current value, not every update of the step before it, which made such a loop quadratic in its iterations.
Pairs 3 and 4 lie ahead of the change that forms them. While a side's changes in the step only add rows, each meets
the other side's updates of earlier steps ahead at once and its rows wait in a map of rows computed ahead until the
loop gets there; rows computed ahead for one iteration add up (Feldera's commit 7c164303d fixed them replacing each
other). From the first iteration at which a side's change retracts a row, its updates from then on are summed
instead and the key is scheduled at the next iteration at which the other side has an update of an earlier step
(keys of interest, as distinct and the aggregate do): there the sum meets those updates, once for all the changes
before it. State: both timed traces; the cursors, the schedule and the rows computed ahead live for one step.

**Distinct** (`NestedDistinctOp`; Feldera `operator/dynamic/distinct.rs:787-939`). With `f(s) = [W(s) > 0]` and
`W(s)` the row's weight summed over its updates at or before `s`, the change at `(t, i)` is the four-corner
difference `f(t, i) − f(t, i − 1) − f(t − 1, i) + f(t − 1, i − 1)`, computed in one pass over the row's history.
A row can also change at `(t, j)` without an input change there: when an update of this step at an earlier
iteration meets one of an earlier step at `j`. So every evaluated row is scheduled again at the first later
iteration its history holds (Feldera's keys of interest), and the chain follows the row through its history.
State: the input's timed trace.

**Aggregate** (`NestedAggregateOp`; Feldera `operator/dynamic/aggregate.rs:898-969` with
`operator/dynamic/upsert.rs:286-304`). A group's output at `(t, i)` is the aggregate of its values at or before
that time. The operator keeps a timed trace of what it emitted; the emitted changes at or before `(t, i)` sum to
what the output holds there, so it emits the new row and retracts that sum. Times are processed in order, so the
retraction is exactly the three earlier corners. Groups are scheduled as distinct schedules rows. Within an outer
step a group's evaluations come at increasing iterations, so a cursor per group walks forward through its history,
which the traces keep sorted by iteration for earlier steps: the first evaluation in a step folds the group's values
up to its iteration, each later one only the updates since, into the group and the aggregator's incremental state
(`IAggregator.Update`, as the outer aggregate uses it), and adds the earlier steps' output up to there to what the
output holds. A step costs a group its size once plus its changes; computed from scratch at every evaluation, a
global `COUNT` over a recursion that grows a row per iteration was quadratic in the depth (an independent review
measured 190 ms for one deleted edge of an 800-edge chain, now 9 ms). State: the input's and the output's timed
traces; the cursors live for one step.

**Antijoin** is `left − left ⋉ distinct(keys(right))` (Feldera `join.rs:753-858`); semijoin the join with the
distinct keys. Read from a variable, that is negation inside the recursion.

**The driver** (`NestedCircuitOperator`), once per outer step:

1. If no import changed and no operator has work scheduled, the step changes nothing at any iteration: it
   computes none. (Feldera runs at least two iterations per step, `delta0.rs:110-118`.)
2. Iteration `i`: imports carry the step's changes at 0 and nothing after; variables carry their definitions'
   changes of the iteration before; the operators run in wiring order; the exports add up their streams'
   changes.
3. The next iteration is `i + 1` while a definition changed; otherwise the earliest iteration at which an operator
   has work scheduled (rows computed ahead, keys to re-evaluate), since every iteration in between changes
   nothing; with nothing scheduled the loop is at its fixpoint. This is Feldera's fixpoint rule (every operator
   with empty input and output and nothing scheduled, `circuit_builder.rs:2984-2995`), with the empty iterations
   skipped.
4. `Rounds` ends the loop at iteration `Rounds − 1`; going past `MaxIterations` fails the step.
5. End of the step: every operator folds its traces; nothing may be left scheduled (it would lie beyond the
   loop); the variables start the next step from the empty set; the exports publish.

### Rounds are consistent; a stop that depends on the data is not

Bounded by `Rounds = N`, every step computes iterations `0 … N − 1` (or reaches the fixpoint earlier, after which
every change is zero). Every trace update then lies at an iteration below N, so does every time an operator
schedules (an upper bound of two such times), and all scheduled work is done by iteration `N − 1`. Each export
gives `v(t, N − 1) − v(t − 1, N − 1)`, so the outer side holds `v(t, N − 1)` at every step.

A loop that stopped where the data says (a stop relation becoming non-empty) would stop at different iterations in
different steps. A step that stops at 5 after one that ran to 10 leaves the traces holding iterations 6 … 10 of
an earlier step that this step never recomputed, and its export, `v(t, 5) − v(t − 1, 5)`, does not take the
outer side from `v(t − 1, 10)` to `v(t, 5)`. A caller that needs such a stop expresses it in the data: a gate
that freezes the variables once the stop holds (they no longer change), and the loop runs to its fixpoint.

## Cost

- Iterations per step: about the deepest derivation, old or new, among the rows the step touches; none for a step
  without change.
- Work per iteration: the changes, plus the rows and groups scheduled at it, each paying a pass over its history
  (every iteration at which it changed); an aggregate's group pays its size once per step and then its changes. A
  join pays, per change, the other side of its key as it stands: its updates as they are, or, once that side has
  retracted a row, its values; and the other side's updates of earlier steps ahead, at once while the change's side
  only adds rows, else summed where they lie.
- Memory: each join keeps both sides, distinct its input, aggregate its input and output, each update with its
  iteration: the inner changes of the latest run, consolidated across steps. An import read by a join is held
  again in the join's trace (as in Feldera: the parent's trace is not shared).
- The traces are dictionaries of lists in memory: no spine, no spill, single worker (in a program on
  several, the loop runs on worker 0: docs/design-nested-circuit-optimizations.md, N9).

Transitive closure of a path `1 → … → n` through the Core API, `(int, int)` rows, Release, one machine: the whole
path loaded in one step; one edge appended (median of 20 steps); a middle edge deleted and restored (median of 5
pairs). `SemiNaiveFixpointOperator` for comparison, on the same body (it is removed since, see below).

| closure | n | rows | operator | load | extend | delete + restore | state entries | load iterations |
|---|---|---|---|---|---|---|---|---|
| linear | 200 | 19,900 | semi-naive | 265 ms | 4.3 ms | 165 ms | | |
| | | | nested | 51 ms | 0.66 ms | 24 ms | 50,624 | 200 |
| linear | 500 | 124,750 | semi-naive | 2,664 ms | 19.2 ms | 2,220 ms | | |
| | | | nested | 188 ms | 2.2 ms | 75 ms | 275,624 | 500 |
| linear | 1,000 | 499,500 | semi-naive | 30,050 ms | 86 ms | 21,845 ms | | |
| | | | nested | 637 ms | 2.4 ms | 376 ms | 1,050,624 | 1,000 |
| non-linear | 200 | 19,900 | semi-naive | 59 ms | 4.7 ms | 102 ms | | |
| | | | nested | 68 ms | 1.4 ms | 96 ms | 99,039 | 10 |
| non-linear | 500 | 124,750 | semi-naive | 742 ms | 38.6 ms | 1,362 ms | | |
| | | | nested | 874 ms | 9.3 ms | 1,414 ms | 545,459 | 11 |
| non-linear | 1,000 | 499,500 | semi-naive | 6,576 ms | 185 ms | 11,854 ms | | |
| | | | nested | 6,323 ms | 27.7 ms | 11,088 ms | 2,088,959 | 12 |

The semi-naive operator rebuilt the relation every iteration, so its linear closure paid O(n) iterations of
O(n²); the nested circuit's iteration pays its changes only, and the linear closure's load and delete fall from
quadratic in the iterations to about the size of the change. The non-linear closure needs few iterations either
way, and deleting the middle edge of the path changes a quarter of all paths, so both pay for the change. The
state is about two entries per row of the result for the linear closure (the join's trace of the variable and
distinct's trace, plus the edges) and four for the non-linear one.

Through SQL, the same closures as `WITH RECURSIVE … UNION ALL` queries over `edges (src INT NOT NULL, dst INT NOT
NULL)`, compiled by `PlanToCircuit` without a recursion limit, the same measures: the build before `WITH RECURSIVE`
moved to the nested circuit (`f837c0b`, the semi-naive operator) against the build after it.

| closure | n | rows | build | load | extend | delete + restore |
|---|---|---|---|---|---|---|
| linear | 200 | 19,900 | semi-naive | 329 ms | 5.1 ms | 230 ms |
| | | | nested | 143 ms | 1.3 ms | 58 ms |
| linear | 500 | 124,750 | semi-naive | 4,396 ms | 42 ms | 4,216 ms |
| | | | nested | 237 ms | 0.84 ms | 212 ms |
| linear | 1,000 | 499,500 | semi-naive | 78,053 ms | 355 ms | 57,309 ms |
| | | | nested | 998 ms | 1.4 ms | 1,002 ms |
| non-linear | 200 | 19,900 | semi-naive | 680 ms | 22 ms | 1,679 ms |
| | | | nested | 592 ms | 4.8 ms | 1,227 ms |
| non-linear | 500 | 124,750 | semi-naive | 13,442 ms | 232 ms | 24,451 ms |
| | | | nested | 10,948 ms | 53 ms | 19,040 ms |
| non-linear | 1,000 | 499,500 | semi-naive | 141,761 ms | 1,186 ms | 231,305 ms |
| | | | nested | 106,670 ms | 217 ms | 175,297 ms |

The nested circuit is ahead on every measure, so `SemiNaiveFixpointOperator`, the naive `FixpointOperator`, their
`NestedScopeBuilder` and import traces, and Core's `Fixpoint` and `SemiNaiveFixpoint` are removed. Through SQL the
linear closure costs about what it costs in Core (1.0 s against 0.64 s to load at n = 1,000); the non-linear one
cost about seventeen times as much (107 s against 6.3 s). That was the rows made for each pair of its join; since they are
made only once (docs/design-nested-circuit-optimizations.md, N4) it is two to two and a half times.

A row replaced in every iteration and read by a join is the shape of Logica's loops: a counter `C() Max= C() + 1 :-
C() < n; C() Max= C()`, an aggregate read back by the next round, a loop's control row. Through the Core API, the
counter joined with itself (`AJoinInTheLoop_MeetsTheOtherSideAsItStands_NotEveryUpdateOfTheStep`, the same shape at
n = 400), Release, one machine; the seed then moved from 0 to 1, which changes every iteration's row:

| counter to n | join reads every update of the step | join reads the other side as it stands |
|---|---|---|
| 1,000: load | 293 ms, 4,004,001 pairs | 64 ms, 4,001 pairs |
| 1,000: seed moved | 651 ms, 21,016,003 pairs | 41 ms, 25,998 pairs |
| 2,000: load | 176 ms, 16,008,001 pairs | 21 ms, 8,001 pairs |
| 2,000: seed moved | 2,327 ms, 84,032,003 pairs | 39 ms, 51,998 pairs |
| 4,000: load | 646 ms, 64,016,001 pairs | 34 ms, 16,001 pairs |
| 4,000: seed moved | 9,288 ms, 336,064,003 pairs | 83 ms, 103,998 pairs |

The closures of the first table, run alternately with the two joins three times each, are the same within the
machine's noise (linear n = 1,000: load 418–577 ms against 486–554 ms, delete + restore 350–467 ms against
362–387 ms; non-linear n = 500: load 748–973 ms against 879–937 ms, extend 7.8–9.1 ms against 7.4–9.7 ms, delete
+ restore 1,538–1,786 ms against 1,515–1,686 ms): their parts only grow, so they are read as they are, and their
rows ahead are computed at once as before. A first version that summed every part and scheduled every side cost
them up to four times as much (the non-linear closure's extend 29 ms against 7 ms): a dictionary reads slower than a
list, a sum of distinct rows saves nothing, and a key scheduled at every iteration of its history pays its lookups
each time.

## Snapshots

Between outer steps the loop's state is its operators' timed traces, every entry an update of an earlier step:
nothing is computed ahead, nothing scheduled, and the variables are empty. A snapshot saves each trace through a
codec, every entry with its iteration; a restore puts the entries back as updates of earlier steps. The inner clock
needs no saving, since every step starts at iteration 0.

- **Codecs.** `INestedKeyedCodec<TKey, TValue>` saves one trace: a side of a join under the join's key, the rows of a
  distinct as keys without a value, the input and the output of an aggregate under the group's key. `NestedCodecs.Keyed`
  builds it on an outer operator's trace codec, the iteration inside the stored value. Over SQL rows (`NestedSqlCodecs`)
  that is one more column, `$iteration INTEGER NOT NULL`, after the value's own, so the files, their checks and the
  codec's schema fingerprint are the outer operators' own.
- **One format.** A large trace is held in blocks (docs/design-nested-circuit-optimizations.md, Built, N6). They are
  written as they are, in the format in which the same codec writes the entries of a trace in a dictionary. So a
  checkpoint is read whichever way a trace was held when it was written, and how it is held then depends on its size.
- **Nothing left out.** A body whose join, distinct or aggregate has no codec cannot be saved: `SaveAsync` throws and
  names the operator, and the schema fingerprint is empty, as for an outer operator without a codec.
- **Fingerprint.** The outer circuit's fingerprint sees one operator, the loop. The loop's schema fingerprint names
  every inner operator, import, variable and export by type, with the codecs' fingerprints and the rounds, so a
  snapshot does not load into another body. Like the outer fingerprint, it does not see a changed predicate or
  projection.
- **Aggregates.** The nested aggregate needs nothing beyond its traces: it folds a group anew in every step from its
  values and retracts what its output trace holds, so a restored group retracts exactly what was emitted. The failure
  of `docs/design-incremental-persistence.md` §7.2, a retraction recomputed differently after a restore, cannot
  arise. Its DOUBLE sums (`SUM`, `AVG`, the moments of `STDDEV` and `VARIANCE`) are exact (`ExactDoubleSum`): the
  exact sum of the group, rounded once, so the bits do not depend on the order a step folds the group in, and a
  restored or a fresh circuit gives the same bits as the uninterrupted one (with a running double sum an independent
  review found 35 of 40 histories differing from a fresh run in the last bits).
- **Cost.** One file per trace. A dictionary writes every entry once and is read back whole; of blocks a checkpoint writes
  only the runs that are new since the last one. A join's key columns are stored beside the row that has them too.

## SQL

The plan of a recursive query is a `RecursiveLoop` (`Plan/LogicalPlan.cs`): relations, each with a `CteRef` and a
body, and optionally `Rounds` and `ErrorLimit`; a `RecursivePlan` reads one relation's value at the end of the loop
and is that relation's `CteRef.Plan`. Its meaning is Materialize's `WITH MUTUALLY RECURSIVE`: every relation starts
empty, each iteration updates the relations in order (a body reads the relations before it at their new value and
itself and those after it at their current value), until an iteration changes nothing. A body is a multiset like any
query. `WITH RECURSIVE r AS (base UNION [ALL] step)` is a loop of one relation whose body is
`DISTINCT(base UNION ALL step)`: a set, whichever union joins the branches. The resolver partitions the branches by
whether they read `r` anywhere (derived tables and subqueries included); a CTE of a `WITH RECURSIVE` clause that
never reads itself is an ordinary CTE. The base branches give the columns' types; a column is nullable when any
branch can give it NULL, so when a step gives NULL where the base does not (a `LEFT JOIN`, a NULL literal), the
column becomes nullable and the steps are resolved again (what they give may depend on it) until no column changes.
Until 2026-12 the base alone decided, and the typed path failed on the first NULL in a column it held NOT NULL.

`WITH MUTUALLY RECURSIVE [(option)] name (column type, …) AS (query), … query` is Materialize's syntax and meaning:
a loop whose relations are the bindings in their order, each body as written (a multiset unless it says `UNION` or
`DISTINCT`) and each binding's columns as declared, every one nullable (`NOT NULL` and keys are an error, as in
Materialize).

- **Scope.** Every body sees all the bindings (before it, after it and itself), the enclosing CTEs and the tables;
  it needs no base case and need not read a binding. A name an enclosing CTE has is an error, as for `WITH`. The
  clause stands wherever `WITH` does: a query, a view, a derived table, a subquery.
- **Types.** A body's columns must have the declared types or types that widen to them implicitly (the rule of a
  `UNION`'s branches); otherwise the resolver names the binding, the column and both types, and a `CAST` in the
  body converts. Stricter than Materialize, which also narrows by an assignment cast that may fail at run time.
- **The option**, at most one, n ≥ 1. `RETURN AT RECURSION LIMIT n` is the loop's `Rounds`: the values after n
  iterations, as Materialize's documentation says (its code appears to give those after n − 1) and as Logica's depth
  n means. `ERROR AT RECURSION LIMIT n`, and a bare `RECURSION LIMIT n`, is its `ErrorLimit`: the step fails when
  the n-th iteration still changes a binding, as Materialize's code and the global limit count, so a recursion that
  settles after k iterations, the (k + 1)-th changing nothing, needs a limit above k. Without an option the global
  limit applies, as for `WITH RECURSIVE`.

DuckDB has no `WITH MUTUALLY RECURSIVE`, and its recursion reads only the last iteration's new rows at every
reference, so a non-linear one misses pairs (the closure of `1 → 2 → 3 → 4` has 5 pairs there, not 6). The tests
compare it on linear, monotone queries only, a mutual one written as one recursive CTE whose rows carry their
relation.

`PlanToCircuit.CompileLoop` compiles a loop once, however many `RecursivePlan`s read it:

- **Optimizing** (since 2026-12-27). Each body, and each ordinary CTE that reads the loop, is optimized like a CTE's
  body before anything of it compiles: an iteration evaluates it as a query over the relations' values, so what holds
  for a query holds for it. It matters most for a step written with commas, `FROM r, e WHERE r.dst = e.src`, which was all
  pairs of the two under a filter, in every iteration (docs/skipped.md, comma joins). The plan keeps the bodies as
  resolved, and so the batch evaluator, the oracle of the tests, evaluates them as written; the fingerprint is of what
  compiles.
- **Hoisting.** Every largest subplan of the bodies that reads no relation of the loop (`LoopReads`, through CTE
  bodies too) compiles in front of the loop with the whole compiler, and enters the loop as an import, once per
  stream. So whatever a body reads beside the recursion is any query: aggregates, outer joins, subqueries, window
  functions, other CTEs.
- **The recursive path.** What reads a relation is built of the scope's operators (`LoopBodyCompiler`), each as
  the outer compiler builds it from operators, and each subplan once per body even where the resolver shares it
  (`EXCEPT` reads its left side twice, the single-row guard and `NOT IN` their subquery): compiled per occurrence, a
  chain of eight `EXCEPT` had 2304 operators in the loop, now 41:
  - the relation's variable (or, for a relation before the body's own, its body's stream of the same iteration),
    and an ordinary CTE that reads the loop, compiled in place;
  - filters, projections, `UNION ALL`, `DISTINCT`, `EXCEPT` (a difference), `INTERSECT` (the resolver's distinct
    join);
  - joins of every kind: the inner equi-join with its residual, and for `LEFT`, `RIGHT` and `FULL` the rows of a
    preserved side found in no matched pair (by whole row, presence `≠ 0`) padded with NULL, as
    `CompileOuterJoinWithResidual` does outside;
  - `GROUP BY` and global aggregates on the nested aggregate with the composite aggregator, its DOUBLE sums exact
    (§ Snapshots), as in the oracle; without `GROUP BY` the empty-set row (COUNT 0, the rest NULL) stands in while
    the input is empty, `aggregate − map(aggregate → zero) + zero`, the zero row a constant imported into the loop;
  - `IN`, `EXISTS` and their negations (a semi-join on the subquery's distinct keys without NULL; the anti-join
    is the outer rows less the matched), uncorrelated and correlated scalar subqueries (a left join appending the
    scalar, and where nothing matches the subquery's value over no rows: 0 for `COUNT`, NULL for the rest).

  Rejected there, with a message that names it: window functions, `ORDER BY … LIMIT` and rankings, filters on
  `NOW()`, and a recursive query nested in the body that reads the outer recursion (as Feldera). Iterated from
  the empty relation, a body that negates or aggregates its own recursion need not reach a fixpoint: no
  stratification is checked, and the limit fails such a step.
- **Options.** `Rounds` and `ErrorLimit` become the loop's `NestedLoopOptions`, with the relations' names for the
  limit's message; without `ErrorLimit` the compile options' limit (`DBSPNET_RECURSION_LIMIT`) applies, raised to
  the rounds when they exceed it.
- **Snapshots.** With snapshot codecs, every join, distinct and aggregate of the recursive path gets `NestedSqlCodecs`.
- **Typed path.** The typed compiler compiles a loop and what it reads structurally over the boundary's scans
  (`PlanToCircuit.BoundaryLoops`) and lifts its exports, so a query around a recursion stays typed. It compiles into
  the circuit being built, so when the attempt fails after a loop (a `ROW_NUMBER` beside the recursion), the
  structural compile that replaces it reads the same loop from a cache both share, for a query and for each view of a
  program; it used to build a second loop beside the orphaned one, which ran every step, held the same state and went
  into every snapshot. What else the failed attempt built stays in the circuit, as before.
- **Oracle.** `BatchPlanEvaluator` iterates the bodies from the empty relations in the same order, each iteration in
  a context of its own (an ordinary CTE that reads the loop is evaluated again); nothing is shared with the circuit.

Logicanet's lowering can set `Rounds` and `ErrorLimit` in a plan or write them in SQL (`RETURN AT` / `ERROR AT
RECURSION LIMIT`).

## Against Feldera

| | Feldera | here |
|---|---|---|
| changes in two dimensions, `δ₀`, exports summed per step | yes | yes |
| join: pairs at their upper bound, rows computed ahead added up | `JoinTrace` | `NestedJoinOp`; a cursor per key through the step, sums once a side retracts, keys of interest for a summed side |
| distinct: four corners, keys of interest | `DistinctIncremental` | `NestedDistinctOp` |
| aggregate: recompute, retract via an output trace | `AggregateIncremental` + `upsert` (per key and time, from the group) | `NestedAggregateOp` (per key, a cursor through the step) |
| antijoin, semijoin | composed | composed |
| time | `Product<u32,u32>`, frontier `(t, 0)` applied lazily at merges | `(iteration, earlier/current)`, folded at the end of each step |
| `DISTINCT` on variables | always (`recursive()`) | the body's choice |
| bounded rounds | by hand in a benchmark | `Rounds` |
| divergence | iterates forever | `MaxIterations` fails the step |
| empty iterations, empty steps | run (≥ 2 iterations per step) | skipped |
| traces | spines, spill, sharded across workers | in memory, one worker |
| checkpoint | yes (traces and the child's clock) | the traces, through the outer codecs, the iteration as a column; the clock needs none |

## Tests

- `NestedOperatorDefinitionTests`: join, distinct, MIN, SUM and antijoin against their definitions on random
  values over 5 steps × 6 iterations, fed as their changes in both dimensions (Feldera's method,
  `distinct.rs:1790-1940`), and a scripted case of two rows computed ahead for one iteration.
- `NestedCircuitTests`: programs against their meaning computed from scratch after every step of random inserts and
  deletes: linear and non-linear closure, mutual recursion, shortest paths with MIN on cycles, totals read back by
  the recursion (SUM), reachability that avoids blocked nodes (antijoin of an input), win-move for four rounds
  (antijoin of the recursion), walk counts over a DAG (multisets), five rounds of sums on cycles, a counter for six
  rounds, a running maximum read through a join with itself and a non-linear counter (rows that come and go on both
  sides of one join); the limit, rounds up to the limit, a step without change, and building errors; an aggregate's
  rows folded in a step of a deep chain (about n, not n²/2); a counter's join with itself to n, its pairs about 4n,
  not 4n², also after the seed moves.
- `ExactDoubleSumTests`: the exact sum against the exact value written out and rounded by `double.Parse`, on random
  terms and weights, subnormals, the largest double and overflow; the same bits in any order with transient terms
  added and retracted; ties to even; infinities and NaN counted and cancelled; products split exactly.
- `LoopDoubleAggregateTests`: DOUBLE `SUM`, `AVG` and `STDDEV_POP` in a loop give the same bits incrementally, in a
  fresh circuit, in the oracle and after a restore midway, over random histories.
- `NestedCircuitSnapshotTests`: save, restore into a fresh circuit and step on, twice in a row at random steps, against
  the same steps uninterrupted, by value: closure, mutual recursion, MIN, antijoin of an input and of the recursion,
  bounded SUM, a body that keeps nothing; closure and MIN over SQL rows through the Arrow codecs. A snapshot does not
  load into a body with other rounds, one operator more, or another kind of operator in the same place; a body
  without a codec fails the snapshot.
- SQL: `RecursiveCteTests` (closure, cycles, retraction, the limit; ordinary CTEs beside, `UNION`, self-references in a
  derived table and an `IN` subquery, an aggregate read beside the recursion; on the recursive path `IN`, `NOT
  EXISTS`, `EXCEPT`, `LEFT JOIN`, `MIN`, a global `MIN` and `COUNT(*)` in scalar subqueries, and the rejected forms
  by name; rounds and a loop's own limit set in the plan, against the oracle, on both compile paths),
  `RecursiveCtePbtTests` (random inserts and deletes against `BatchPlanEvaluator`, flat and spine: among them a
  hoisted aggregate, an ordinary CTE beside, a derived-table step, negation of an input, `IN` on the recursion,
  `MIN` distances, `LEFT` and `FULL` joins, uncorrelated and correlated scalar subqueries),
  `RecursiveCteDuckDbTests` (six monotone `UNION` queries against DuckDB 2 over the final tables, and three
  `WITH MUTUALLY RECURSIVE` ones against DuckDB's recursion over tagged rows), `RecursionAgainstIteratedDuckDbTests`
  (an oracle sharing no code with DbspNet: the definition iterated binding by binding, each body evaluated by DuckDB
  2 over tables that hold the bindings' values, after every step of random multiset inserts and deletes, on the
  typed, structural, spine and optimized paths: 42 queries with multisets, rounds, aggregates read back, outer
  joins, NULLs, `NOT IN`, negation, correlated and uncorrelated subqueries, `EXCEPT`, `INTERSECT`, `ARG_MIN`, STRUCT and LIST columns, `UNNEST`), `RecursiveCteSnapshotTests`, and the
  `recursive`, `recursive_min`, `recursive_left` and `recursive_mutual` shapes of `PersistenceConformanceTests`.
- `WITH MUTUALLY RECURSIVE`: `MutuallyRecursiveTests` (the parser, its options and refusals; the resolver's
  refusals, widening, the option as the loop's rounds or limit; worked-out results on both compile paths and in the
  oracle: even and odd paths read by each other, incrementally; the order of the updates after one iteration; a
  multiset, a set and a divergent multiset; the limits counted on a chain; the global limit and what replaces it; a
  derived table, a plain `WITH` inside a binding, an enclosing CTE), and in `RecursiveCtePbtTests` against the oracle:
  even and odd paths, negation of an earlier binding, an aggregate read by another binding, a multiset for three
  rounds, two rounds where the order shows, a forward reference to a binding that reads none, and a view.
- Mutants `nested-*` in `tests/mutants/core.toml` (`nested-snapshot-*` for snapshots), and `recursive-*` and
  `mutual-*` in `tests/mutants/sql.toml` (the parser's and resolver's rules and the loop's compile): each undoes one
  rule above.

## Next

- Cost: sorted per-key histories, spine-backed traces, sharing an import's trace with the outer circuit
  (docs/design-nested-circuit-optimizations.md).
