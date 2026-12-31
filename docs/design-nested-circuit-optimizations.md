# The nested circuit: what could make it smaller and faster

Status: a list of candidates, none built unless it says so. It collects what reading for the trampoline
(docs/design-trampoline.md) turned up for the other loop, the nested circuit behind `WITH RECURSIVE` and `WITH MUTUALLY
RECURSIVE` (docs/design-nested-circuit.md). Numbers marked *est.* are worked out, not measured; § Measure first says
which measurement decides which candidate.

## What two-dimensional time costs today

1. Every trace entry carries an iteration, and a key's history is every (value, iteration) pair: about two entries per
   result row for the linear closure and four for the non-linear one.
2. A join keeps both inputs. So an import is held once per join that reads it, and once more by the outer circuit, and the
   result of a join that feeds a join is held too, with iterations.
3. `TimedTrace` is a dictionary of lists: about 190 bytes for a key with one update (*est.*), against 16 to 24 in a sorted
   run of the outer circuit's traces.
4. One thread.
5. Every operator of the body is stepped in every iteration, with or without work.

A trampoline has none of these costs, because its rows live for one hop, so the round can be a column. A relation that
accumulates cannot do that: it would be held once per round. So the nested circuit is not replaced; it is to be made
cheaper.

## Checked, and in order

Three failures that others have reported were checked against ours.

- **N1. A step without a change** ran the whole fixpoint in Feldera (feldera#7744: 83 % of the commit time of one
  pipeline). `NestedCircuitOperator.Step` starts at iteration 0 only if an import changed, else at the earliest iteration
  an operator has work scheduled for; with neither, it runs none.
- **N2. Stopping at the first empty change** is wrong for changes in two dimensions (Yang, Chajed, Reps, "Fixing the
  Fixpoint", arXiv 2610.00530). Their example: the path 1→2→3→4 is replaced by the edges (1,5), (2,6), (5,3), (6,4). The
  first change inside the loop is empty, since (1,3) and (2,4) are derived in both; that (1,4) is gone shows one iteration
  later. Our loop goes on while an operator has work scheduled for a later iteration, which is their sound criterion.
  `RecursiveCteTests` has the example.
- **N3. State that does not shrink after deletions** (feldera#7996, #8036: 8 to 21 times the live rows under churn),
  because an insertion and a deletion at different inner times did not meet when batches were merged. `TimedTrace.Fold`
  sums by value and iteration at the end of each step, so what is held is the changes over the iterations of the present
  data, whatever happened before. `RecursiveCteTests` churns a graph and compares with a loop that has seen only the
  present one: the same number of entries, and none once the graph is empty.

Restoring the state inside a loop (feldera#6765: silently empty after a restore) was covered before
(`RecursiveCteSnapshotTests`, `NestedCircuitSnapshotTests`).

## Built

**Keys for the joins of a body** (2026-12-27). Bodies were compiled as they were written, not optimized, and a join written
`FROM r AS p, r AS q WHERE q.x = p.y` was every pair of rows with a filter behind it, in a loop and outside one. Logica prints
all its joins like this: 944 of the 946 joins of its 634 goals had no key. Now a join without a key takes the equalities
between its sides from the WHERE (docs/skipped.md, comma joins), and each relation of a loop, with the ordinary CTEs that read
it, goes through the optimizer. Medians of three to five runs, one after the other on a quiet machine, .NET 10, one worker; "one
change" is a step with one changed edge:

| program | nodes | first step | one change |
|---|---:|---:|---:|
| Logica's non-linear closure | 240 | 4,726 → 71 ms | 7.6 → 0.4 ms |
| the same, linear | 600 | 2,593 → 93 ms | 8.7 → 0.7 ms |
| shortest distances, non-linear, `MIN` | 240 | 5,808 → 127 ms | 30.4 → 0.8 ms |
| paths, `MIN` over a struct | 60 | 830 → 44 ms | 573 → 16 ms |
| no loop: a join of two in a WHERE | 3,000 | 66 → 12 ms | 73 → 6 µs |
| no loop: a join of three in a WHERE | 600 | 64 → 5 ms | 332 → 19 µs |

Programs that had their keys, `JOIN … ON`, cost what they did. The optimizer keeps the order of FROM, so tables that nothing
links stay all pairs.

The body is optimized like a query, but for one rule (2026-12-28): a conjunct that may raise is not moved below a join. There it
would be evaluated for every row of a table, also for those the loop never reaches, whose error no result shows.

**N4. A join with the filters and projections behind it** (2026-12-27). The body of a loop made a row of all columns for each pair,
a set of those rows, and from it, operator by operator, the next set. Now the filters and projections behind an inner join are
evaluated in the join, on the two rows as they lie, and what they give is looked up by its cells: a row is made only if the
iteration has none like it yet. For a path of 200 nodes the closure's join meets 1.33 million pairs and gives 20,100 rows. What
another part of the loop reads too stays an operator of its own, and a chain that stands behind no join is one pass over its
input.

It has a condition, though a linear operator commutes with both dimensions of change: an expression that cannot be evaluated.
A step that deletes a row and inserts another that it would have joined meets the two at 1 and at −1, though they never stood
side by side, and a filter behind the join never saw the pair, as the set had dropped it. So the join holds the error of a pair
and raises it at the end of the pair's iteration if the pair is left, as the outer circuit's joins do for a residual
(`DeferredResidualErrors`). The join's own residual now stands in the join as well, under the same rule.

**N5, the first half: short histories** (2026-12-27). `Fold` made a dictionary for every key the step had touched. Up to eight updates
are now added up by comparing them, and a key's list begins with room for one: a distinct has one update a key as long as rows are
only added.

Both together, medians of three runs of three, before and after in turn on a quiet machine, .NET 10, one worker:

| program | nodes | first step | one change | held |
|---|---:|---:|---:|---:|
| non-linear closure of a path | 200 | 527 → 96 ms | 231 → 57 ms | 25 → 8 MB |
| the same as Logica writes it | 200 | 452 → 144 ms | 244 → 76 ms | 36 → 16 MB |
| the same body through the Core API | 200 | 59 → 41 ms | 29 → 26 ms | 8 → 6 MB |
| linear closure of a path | 600 | 247 → 193 ms | 82 → 73 ms | 72 → 55 MB |
| non-linear closure of a random graph | 240 | 14 → 8 ms | 0.13 → 0.11 ms | 2 → 2 MB |
| shortest distances, non-linear, `MIN` | 240 | 39 → 26 ms | 0.43 → 0.39 ms | 8 → 7 MB |

The gain is where many pairs give the same row. The two random graphs, with 300 changes a run, are a tenth to a fifth faster at a
change. A path in SQL now costs two to two and a half times what the same loop costs through the Core API; it was eight to nine.
Not done: the traces of a join still hold all columns of its sides, not only those that the body reads.

A loop has fewer operators than before, so a checkpoint of one from before is refused, by its fingerprint.

**A relation that is a set, written with GROUP BY** (2026-12-27). Logicanet writes every `distinct` relation as a GROUP BY without
aggregates, and that kept two tables: every derivation of every row in the group's trace, and the row given for each group. Such a
GROUP BY is the DISTINCT of its keys and now compiles to one, in a loop and in the outer circuit, there also over typed rows. It keeps
what a GROUP BY has over a DISTINCT: it exchanges nothing where its input is partitioned by some of its keys, and it takes a frontier
through a function of a column (`date_trunc`).

**N6, a first step: one update lies in the dictionary** (2026-12-27). Most keys of a loop's trace have one update, all of a distinct's as
long as rows are only added. It stood in a list with an array of its own; now a key's entry in the dictionary holds it, and only a second
update makes a list. `Fold` goes back to it when one is left.

Both together, one worker (medians of the runs of one process each; "one" is the step for one changed edge):

| program | first step | one | held |
|---|---|---|---|
| Logica's non-linear closure of a path, 200 nodes | 140 → 92 ms | 77 → 53 ms | 16 → 9 MB |
| Logica's linear closure, 3,000 nodes | 208 → 126 ms | 0.21 → 0.24 ms | 34 → 14 MB |
| Logica's linear closure of a path, 600 nodes | 46 → 18 ms | 0.88 → 0.79 ms | 11 → 4 MB |
| the linear closure as `UNION`, of a path, 600 nodes | 187 → 155 ms | 67 → 63 ms | 55 → 46 MB |
| shortest ways with `MIN`, 240 nodes | 46 → 45 ms | 0.43 → 0.48 ms | 7 → 7 MB |

The last two have no such GROUP BY: only the update in place counts there. Outside a loop `SELECT a, b FROM t GROUP BY a, b` over
200,000 rows in 20,851 groups takes 37 ms instead of 70 and holds 0.8 MB instead of 2.0 (as spines 44 instead of 110 ms, 0.4 instead of
2.9 MB), which is what `SELECT DISTINCT a, b` takes.

A query with such a GROUP BY and a loop that has one have other operators than before, so a checkpoint of one from before is refused, by
its fingerprint. The trace's new form is not part of a checkpoint.

**N6, a second step: a large trace is held in blocks** (2026-12-28). A trace that ends a step with more than 131,072 entries
(`TraceBlocksMode.LoopEntries`) moves to the blocks of the outer circuit's traces (`BlockedIndexedTrace`), with the iteration as
one more column of the value. Its dictionary then holds the keys of the current step only: a key asked for in a step is read from
the blocks once, its updates of earlier steps added up and sorted by iteration, and what the step changes is written behind the
rest at its end. So a loop's traces spill under memory pressure, report their bytes to the memory limit, and are checkpointed by
the runs that are new, as the outer ones are. A trace does not go back while it runs; after a restore its size decides again.

One worker, medians of three processes each (of two for the changed edge: 300 edges taken out and put back):

| program | rows | first step | one changed edge | held |
|---|---:|---:|---:|---:|
| shortest ways with `MIN`, 240 nodes | 3,925 | 82 → 99 ms | 0.39 → 0.44 ms | 6 → 6 MB |
| the linear closure as `UNION`, 3,000 nodes | 57,668 | 162 → 171 ms | 0.08 → 0.09 ms | 14 → 14 MB |
| the same of a path, 600 nodes | 180,300 | 186 → 244 ms | 84 → 195 ms | 42 → 14 MB |
| the same, 30,000 nodes | 595,571 | 1,038 → 1,340 ms | 0.07 → 0.20 ms | 135 → 58 MB |
| Logica's linear closure, 30,000 nodes | 595,571 | 1,211 → 1,446 ms | 0.08 → 0.19 ms | 139 → 58 MB |
| the linear closure as `UNION`, 100,000 nodes | 1,953,539 | 4,410 → 4,706 ms | 0.08 → 0.19 ms | 467 → 169 MB |

The first two stay below the limit; what differs there is noise. An edge in the middle of the path changes tens of thousands of rows.

Below the limit nothing changes. Above it the loop holds a good third of what it held, and a changed row costs 0.1 ms more where its
keys have few rows: they are searched in the runs and decoded, where the dictionary had them at hand. That is why the limit is there;
at 125 bytes an entry, a trace below it takes 16 MB.

What a key with many rows costs depends on whether its history is asked for. An update alone reads nothing: a leaf of a tree of 50,000
nodes, whose root has them all under its key, costs 0.15 ms (2.7 ms in the dictionary). A history that the step does ask for is read
and decoded as a whole, once a step, and is gone at its end:

| one key has all rows | one change and held, dictionary | in blocks |
|---|---:|---:|
| 200,000 edges out of a node nobody reaches, one of them changed | 11.7 ms, 31 MB | 0.02 ms, 8 MB |
| a join `ON e.a > r.a AND e.a < r.a + 2` with 200,000 edges: all under one key | 22 ms, 31 MB | 157 ms, 7 MB |
| `MAX` over a recursion of 200,000 rows, in the loop | 41 ms, 41 MB | 143 ms, 11 MB |
| a counter up to 150,000, one row replaced in every iteration | 828 ms, 74 MB | 2,680 ms, 17 MB |

So a loop that reads one very large key again at every step is three to seven times slower in blocks. What would help is a history
sorted by iteration within a run, of which only the end is read (N6 below).

The step that crosses the limit holds both forms for a moment. With a fixed heap the loop of 30,000 nodes gets through its first step
from between 220 and 260 MB on, where the dictionaries alone needed between 190 and 220; without a limit the working set peaks at
494 MB instead of 353, and at 1,306 instead of 986 for 100,000 nodes. Moving the entries in parts of 16,384 to 262,144 made the step up
to 1.2 s slower, since the parts are runs to merge, and did not lower that peak.

A write of 512 entries or more is encoded as a run at once; a smaller one goes through a delta of the outer trace, which sorts it
faster (111 against 244 µs for a changed edge).

A loop's checkpoint from before is refused: a join's side and a distinct's rows are stored under a key now.

**N6, a third step: a step's updates are put into a long history** (2026-12-29). At the end of a step the dictionary added up the whole
history of every key the step had touched, through a second dictionary once there were more than eight updates: one row more under a
key with 100,000 cost all of them. A history of earlier steps is sorted by iteration and holds a value once an iteration, so now only
the step's updates are put into it. The iterations they are in are found by binary search. The earlier updates of these are gone
through, and a tag of six bits, the end of the value's hash code, tells most of them apart without reading the value. A weight is
changed in place; what comes in or goes out moves the rest in blocks.

That pays while the step's updates are few: up to 32, or one for 256 of the history. With more of them the tags no longer tell much
apart, and the whole history is added up as before.

One worker, medians of three processes each, each the median over its steps, for one changed row; the memory held did not change:

| program | one changed row |
|---|---:|
| the closure of a star of 3,000 nodes | 0.62 → 0.04 ms |
| the same, 30,000 | 3.04 → 0.16 ms |
| a node nobody reaches, with 100,000 edges | 8.43 → 0.24 ms |
| the closure of a tree of 10,000 nodes, all under its root's key | 1.18 → 0.08 ms |
| `MAX` over a recursion of 60,000 rows, in the loop | 13.4 → 8.9 ms |
| a join `ON e.a > r.a AND e.a < r.a + 2` with 100,000 edges | 10.3 → 10.5 ms |
| a counter up to 15,000, one row replaced in every iteration | 81 → 86 ms |
| what a random graph of 60,000 edges reaches from a node, the node taken out or put back | 118 → 114 ms |

The last four read the history they change, or have short ones. The counter's times lie between 66 and 95 ms (six processes each),
so its two medians are the same within their spread. The first step takes what it took, and so do small loops. (The
dictionary's column in the table above is from before this step.)

- **Sorted by hash code within an iteration** the earlier update would be found by a search too, and the end of a step cost still less.
  But a join that reads the history then goes through its rows in the order of their hash codes, at random in memory: 26 instead of
  11 ms for the `MAX`. So the order stays the one the updates came in.
- **Every step put in, however large**, was the first form. The review found what it cost: with all 100,000 edges of a node changed a
  step took 30 instead of 18 ms, and a key that had up to eight updates before a large step lost the order of its history, so that a
  join reading it took 7.5 instead of 6.1 ms. Now both take what they took before.
- **A restore** takes the entries as they were saved, added up already, and only sorts and tags them: 1.8 instead of 3.7 ms for a key
  of 100,000.
- **In blocks** a sum of weights is held to the rule for any merged run (docs/design-data-errors.md, #49): what two runs hold of a row
  must fit a long together, also where a third would bring it back into the range. In the dictionary only the total of all steps must.
- **An entry has four fields.** With the tag as a fifth the JIT kept the struct in memory, and the random graph took 119 instead
  of 98 ms. The tag and the mark of the current step share a byte.

What is left of a changed row's cost under a large key is the operator that reads the key's history: an aggregate reads its group once
a step.

**N9, a first step: only the loop on one worker** (2026-12-28). A program with a recursion anywhere in it ran on one worker as a whole, as
the parallel compile refused it. Now what the loop imports is gathered on worker 0, as for a global rank, the loop runs there, and what
stands in front of it and behind it is spread over the workers. The loops of the other workers are empty. A re-shard keeps the loop's
state on worker 0.

Medians of three processes each; 0 workers are the program compiled for one, as every such program was before. "around" sums facts to
edges, follows the edges in a loop, joins the facts with what it finds and sums them again; "loop" is a loop over the table and nothing
else.

| program | workers | first step | one changed fact | 1,000 changed facts |
|---|---|---|---|---|
| around, 100,000 facts | 0 | 1,050 ms | 80 µs | 33 ms |
| | 2 | 815 ms | 147 µs | 26 ms |
| | 4 | 632 ms | 201 µs | 20 ms |
| | 8 | 509 ms | 189 µs | 19 ms |
| around, 1,000,000 facts | 0 | 5,776 ms | 69 µs | 33 ms |
| | 2 | 4,788 ms | 138 µs | 30 ms |
| | 4 | 3,931 ms | 117 µs | 22 ms |
| | 8 | 3,446 ms | 164 µs | 25 ms |
| loop, 300,000 facts | 0 | 855 ms | 33 µs | 19 ms |
| | 8 | 928 ms | 78 µs | 31 ms |

They hold the same. A program that is nearly all loop gains nothing and pays for the exchanges.

## Candidates

In the order in which they should be taken up.

**N5, the second half. Step only what has work.** An iteration should step the operators that have input or work scheduled, by a
ready queue, not all of them: 41 for the chain of `EXCEPT`s in docs/design-nested-circuit.md.

**N6. Timed traces as sorted runs** (LFTJ §3.1 for what the index must offer). Its first three steps are built, see above. What
is left: a key's history sorted by iteration within a run, so that a reader needs no list of its own; iterations run-length
encoded and no column for weights that are all 1, which is what remains of FlowLog's Boolean weights once inputs can be
deleted; and a join's key not stored twice where its columns are the row's.

**N7. Share arrangements** (FlowLog §7, McSherry et al., PVLDB 2020). An import read in the loop needs no trace of its own:
all its updates are at iteration 0, so the outer circuit's arrangement serves, given its version before and after the
step's change. A variable read by several joins on one key needs one trace. For a closure that is nothing (the edges are
1,000 of a million entries); for a program whose loop joins large fact tables it is most of the state. With it, shared
subplans across the bodies of a loop, not only within one. A body may share a subplan with another only if both read the
same version of each binding (`WITH MUTUALLY RECURSIVE` updates them in order).
Within a body there is a cheaper way to the same end, a rewrite: several joins of a binding's rows with one table on one key are one
join, over the union of the rows, each with the number of the join it is for. Trampolines have it (docs/design-trampoline.md, One
lookup for all branches): with four branches over a table of 200,000 rows a third of the time and less than half of the memory.
It changes one body's plan and needs nothing of the engine.

**N8. No trace of an intermediate join** (BiGJoin §3.3). For `(A ⋈ B) ⋈ C` with delta queries, each change is extended
through indexes of the other inputs, and the trace of `A ⋈ B` goes. In two dimensions the change drives over the
partners' updates up to its iteration in this step and over all of earlier steps, and the row waits for the largest
iteration among them, as `NestedJoinOp` does for two inputs. The cost is per update of a partner's history, not per value:
so it is for partners with a short history (imports, relations that only grow), and the binary join stays for rows that are
replaced in every iteration, where it is the difference between 0.38 s and 164 s (docs/design-nested-circuit.md, § Cost).
Before it, and cheaper: **order the joins of a body** by the most variables any intermediate has (FlowLog §5), since here
an intermediate is state.

**N9. Several workers, one thread by default.** (Its first step is built, see above: this is the loop itself.) A loop is a chain of rounds, so parallelism is the work per round divided
by the workers, and most rounds of an incremental step have a handful of rows. So a round runs on one thread over all
shards, and the scheduler's job is to find the rare large one. The rule, the same for a tick of a trampoline
(oracle scheduling, Acar et al., OOPSLA 2011; heartbeat scheduling, Westrick et al., POPL 2024), with τ the cost of a
rendezvous and N = 20·τ:

1. Fewer than about 64 rows pending and keys due: inline, without asking.
2. Each N of work done earns a token (counted in rows read and written, calibrated once), a handful are saved.
3. A round starts parallel if there is a token and the estimated work of its largest shard is at least N.
4. A round that runs inline and has used N with rows left hands the rest over, whole keys at a time, for a token. This
   bounds what a join that explodes can cost.

Coordination is then at most 1/20 of the work, whatever the estimates. The precondition is the larger part: exchanges
that can deliver by a call instead of a mailbox. DuckDB measured the same from the other side: 0.2 to 0.4 ms to set up a
small wave made programs up to 4.8 times slower (duckdb#28461). Whoever computes a round, the result is the same, so none
of this is part of snapshots or fingerprints.

Built for trampolines, by a simpler rule (docs/design-trampoline.md, Small ticks on one thread): one thread begins, and
after 100 µs hands over to all. That bounds the loss of each round by itself, without tokens and without a calibrated count
of work. The exchanges are written in halves (send, meet, receive), which the nested circuit could use as they are.

**N10. Linear bindings need no iterations.** A binding whose body is linear in the recursive references, with `UNION ALL`
and without a bound, is a trampoline in linear mode with one branch: `X = q0 + A·X`. The nested circuit keeps its history
by iteration; the trampoline's driver needs `X` alone, spills, and runs on several workers. The condition is that the loop
ends (on cyclic data a `UNION ALL` recursion does not, in either). A walk up a tree, a bill of materials and most
hierarchies have that shape. The benchmark `climb` is one: 194 ms against 425 ms, 52 µs against 2,524 µs for a changed
row, 32 MB against 54 MB. This is a rewrite of plans, no new operator, and the first of the candidates that also brings
scale-out.

As a set, too: a recursion with `UNION` and one recursive reference is a branch that is `DISTINCT` and gives out what it
finds (`TEE`), under `EMIT DISTINCT`. What can be reached from 100 of 100,000 nodes with 200,000 edges takes 845, 777, 587 and
442 ms on 1, 2, 4 and 8 workers that way, against 561 ms in the nested circuit, which has one only. The price is memory, 142 MB for
116, and most of it is the `DISTINCT`: `climb` holds 143 MB as a set and 32 MB as rows. So the rule should leave the
`DISTINCT` out where a key shows that no row comes twice, and on one worker a set is better left to the nested circuit.

**N11. A bounded loop as rounds.** `RETURN AT RECURSION LIMIT n` over relations that are replaced in every round (the
control rows, counters and aggregates of a compiled program) holds about as many entries with the round as a column as in
two dimensions, and in that form it runs on the trampoline's rounds mode, with spilling, workers and run-chain
checkpoints. For a relation that accumulates it is up to n times worse, so it is a choice per loop.

**N12. Drop what can be derived** (Join-On-Demand; Ammar et al., PVLDB 15(11), 2022). The output changes of the join in
front of a `MIN` are not kept but derived again when a group needs them: up to 8.2 times fewer entries in their tests.
Applies to an aggregate's input trace here.

**N13. Enter the loop by priority.** For `MIN` and `MAX` recursions, a value enters at an iteration derived from it
(differential dataflow's `enter_at` in `propagate`), so small labels settle before larger ones start: fewer rows are
derived only to be replaced.

Later, each after a measurement: rows computed ahead kept as products until their iteration comes; heavy keys split
between workers; worst-case optimal joins for cyclic bodies; a checkpoint inside a step.

## Looked at, and not for us

- **Boolean or `MIN` weights as the semiring**: FlowLog itself falls back to integers once inputs can be deleted (§9).
- **The sensitivity indices of incremental Leapfrog Triejoin**: as large as the evaluation is long.
- **Hash array mapped tries** for versions of a trace: a pointer per level, where a sorted run needs none.
- **Replicating inputs to workers (Shares)**: memory grows with the workers.
- **Semi-joins in front of multiway joins**: a semi-join is itself three traces here, and N8 removes the intermediate
  they are meant to shrink.

## Measure first

| measurement | decides |
|---|---|
| rows and time per operator inside the loop, the non-linear closure through SQL and in Core | N4 |
| allocations of `Fold`; operators stepped without input per iteration | N5 |
| bytes per trace entry, against a run | N6 |
| entries held as imports, variables and intermediates, in the loops of Logica's corpus | N7, N8 |
| the cost of a rendezvous at 2, 4, 8, 12 workers, threads hot and parked; rows per round on the same corpus | N9 |
| how many recursive queries are linear with `UNION ALL` | N10 |
| the sum over the rounds of the relations' sizes against the entries held, for bounded loops | N11 |

## References

- Zhao, Yu, Rao, Frisk, Fan, Koutris: FlowLog. arXiv 2511.00865, to appear in PVLDB 19.
- Ammar, McSherry, Salihoglu, Joglekar: Distributed Evaluation of Subgraph Queries Using Worst-case Optimal Low-Memory
  Dataflows. PVLDB 11(6), 2018.
- Ammar et al., on dropping differences in differential computation. PVLDB 15(11), 2022, arXiv 2208.00273.
- McSherry, Lattuada, Schwarzkopf, Roscoe: Shared Arrangements. PVLDB 13, 2020.
- Yang, Chajed, Reps: Fixing the Fixpoint. arXiv 2610.00530, 2026.
- Veldhuizen: Leapfrog Triejoin. ICDT 2014.
- Acar, Charguéraud, Rainey: Oracle Scheduling. OOPSLA 2011. Westrick, Fluet, Rainey, Acar: Automatic Parallelism
  Management. POPL 2024.
- Feldera issues 6765, 7744, 7996, 8036.
