# Trampolines: iteration as an ordinary circuit fed back into itself

Status: built, on branch `trampoline` (§ Status and next steps says what is not).

A trampoline iterates by dispatching rows: every row names the branch query that works on it next, and a row that names
branch 0 is a result. `WITH TRAMPOLINE` is from Lambrecht, Birler, Grust, Neumann, "Trampoline-Style Queries for SQL"
(CIDR 2025); DuckDB's `WITH RECURSIVE … USING TRAMPOLINE` is pull request
[duckdb#28461](https://github.com/duckdb/duckdb/pull/28461). This document is about running trampolines
incrementally, with little memory, on many workers, and checkpointed like any other state.

The nested circuit (docs/design-nested-circuit.md) already runs any recursion. It keeps its state per iteration in memory
(`TimedTrace`), on one worker, without spilling. A trampoline does not need that machinery, and what it does without is
what this design is about.

## The idea

Two sentences carry the design.

1. **A trampoline is an ordinary circuit whose output is its input.** The branches compile, with the whole compiler,
   to an ordinary one-dimensional circuit from "rows in flight" to "rows in flight". One step of the outer circuit runs
   that inner circuit as many ticks as it takes until nothing is in flight.
2. **Time is a column.** Where a branch looks at more than one row at a time, it has to know which rows are in flight
   *together*. That is data: a round number, in a column of the row, increased by every hop. The inner circuit needs no
   second time dimension, and its traces are the ones every other operator has.

From this follows, without further work: spilling, block traces, run-chain checkpoints, exchanges between workers. An
inner join is `BlockedJoinOp`, not a nested join.

Why this is no trick for every recursion: a row of a trampoline lives for one hop, so "the rows of round r" is a relation
of its own. A recursion that accumulates (`x ← f(x)` with `DISTINCT`) holds the whole relation at every round; with the
round as a column that is rounds × size, which is what DBSP's second time dimension avoids.

## Syntax

DuckDB's form, and the paper's:

```sql
WITH RECURSIVE t(b, x, y) USING TRAMPOLINE (b) [EMIT DISTINCT] AS (
  q0
  BRANCH 1 [MERGE | DISTINCT] [TEE]: q1
  BRANCH 2: q2
)
SELECT … FROM t

WITH TRAMPOLINE [(ERROR | RETURN AT RECURSION LIMIT n)]
  t(b INTEGER, x BIGINT, y VARCHAR) BRANCH(b) AS (q0 BRANCH 1: q1 BRANCH 2: q2)
SELECT … FROM t
```

They mean the same but for two things: `b` in the result is 0 in DuckDB's form, and the branch that sent the row (0 for
`q0`) in the paper's; and a limit of its own can be given in the paper's only. The branch modifiers are allowed in both.
Column types may be declared; else they are what the queries give together, resolved until they settle (a `DECIMAL` that
grows with every hop never does, which is an error that asks for a type).

## Meaning

`q0` runs once. Each row it gives goes to the branch its `b` names; a branch's query reads the rows sent to it as `t`;
each row it gives goes on in the same way. A row with `b = 0` is a result. The trampoline ends when no row is in flight.
Rows are a multiset throughout. A NULL in `b`, or a number that names no branch, fails the step.

**What a branch sees at once is a wave**: the rows that one run of one query sent to it. A branch runs once per wave,
never on none. For a branch that treats rows one by one there is no difference between one wave and another. A branch
that aggregates, deduplicates, joins the rows with themselves or ranks them sees one wave at a time. This is DuckDB's
rule; it keeps the rows of two senders apart that happen to arrive at a branch at the same moment.

| | |
|---|---|
| `BRANCH k MERGE` | the branch sees all rows sent to it in a round at once (a barrier; `GATHER` in Flummi) |
| `BRANCH k DISTINCT` | as `MERGE`, and a row is admitted only the first time it is sent to `k` (semi-naive evaluation) |
| `BRANCH k TEE` | each row sent to `k` is also a result, before admission |
| `EMIT DISTINCT` | the results are a set |
| `frontier.t` | in a branch: every row the branches work on in this round |

A **round** is what one hop leads from: `q0`'s rows are of round 0, and what a branch gives for rows of round `r` is of
round `r + 1`.

**The limit.** A trampoline need not end. `ERROR AT RECURSION LIMIT n` is a limit on the round a row is in: a program with
rows in flight after `n` rounds fails, whichever steps they came in, and the error names the trampoline. `RETURN AT RECURSION
LIMIT n` instead drops them. Without a limit of its own a trampoline is under the global recursion limit, which is there to
stop what does not end: in the linear mode (§ Two modes) it counts how often the changes of a step go round, not how often
the rows before them did. Rows that cancel are not in flight.

### In terms of what exists

Give the rows in flight a column `$round`. Then a trampoline is a `RecursiveLoop` of two relations:

```
hop    = SELECT 0 AS $round, q0.*
         UNION ALL SELECT $round + 1, q_k.* FROM (q_k evaluated per $round over T where b = k)     -- each k
T      = SELECT * FROM hop WHERE b <> 0        -- in flight
result = SELECT * FROM hop WHERE b = 0
```

`$round` strictly increases along every way round the loop, so the equations have exactly one solution, computed round by
round, whatever the branches do (negation and aggregation included). So a trampoline is not a new kind of recursion in
the plan: it is a `RecursiveLoop` with a marker (`TrampolineLoop`), and the batch evaluator and the nested circuit know
what it means without knowing the word. They are the oracle and the baseline.

"Evaluated per `$round`" is a rewrite of the branch's plan (`PerRound`): the round joins the keys of joins, `GROUP BY`,
`DISTINCT`, windows and ASOF joins. `DISTINCT` on a branch is `SELECT MIN($round), row … GROUP BY row` over what was sent to it.

An ASOF join is refused where its `ON` compares both sides by an expression that may raise an error: on the way to a
round's rows it meets pairs that the round itself does not have, and there is no place yet that holds their errors.

### Waves

Two waves that reach a branch in the same round have to be told apart only if the branch, or one after it, would notice.
They are the ends of two different ways of the same length through the branches. `TrampolineRoutes` searches the pairs of
branches that two such ways can be at, from what the text of each query says about `b` (constants, `CASE` arms, NULL; a
computed `b` can go anywhere). Usually there are none: one loop, or branches that treat rows one by one.

Where there are, rows get a column `$wave`, a 128-bit hash of the way they came, and it joins the keys next to the round.
The number of waves can be exponential in the rounds; here each costs the hash in its rows and no more. DuckDB's pull
request reports that program class as its memory failure: there a wave is a buffer.

### Read from a query around it

A trampoline may read an outer row: in a scalar subquery, in `EXISTS`, in `LATERAL`. Its rows then carry the outer values, one
column each, behind the round (docs/design-decorrelation.md, CTEs and recursions), so there is one trampoline for all outer
rows, their runs side by side in the same ticks. Its mode does not change: the values are columns that a join looks up by and a
group is of. Equal outer values are computed once.

### Loops inside a branch

A branch may have a recursion or a trampoline of its own. If it does not read the rows in flight it is computed once, outside,
like any import. If it does, each round needs its own: `PerRound` puts the round in front of its relations, as decorrelation puts
an outer value there, and the loops of all rounds are one. An inner trampoline is fed until it is empty within one tick of the
outer one; its own round is a second column.

On several workers a recursion in a branch (not a trampoline) runs on worker 0, as recursions do, and the trampoline on all. The
nested circuit does not run loops in loops, so there it is an error.

One difference from DuckDB. What a branch reads beside the rows in flight, a recursion say that starts from the outer row, is
computed for every outer row; DuckDB computes it for those whose runs reach the branch. The results are the same. But if it does
not end for a row that never comes there, the step fails.

## Two modes

### Rounds (a branch looks at several rows)

The loop's plan is the one above. The inner circuit's operators are incremental, so their state `I(T)` is the old
solution at the start of a step. The driver keeps the changes still to be fed, by round:

```
feed every import's change; tick; put the output in `pending`, by its round
while pending is not empty:
    r := the smallest pending round
    feed pending[r]; tick; add the output to `pending`          -- all of it has a round > r
```

*Invariant*: before each tick, for every round below `r` the integral of what was fed is the new solution at that round.
What a round receives comes from the rounds below only, so when `r` is the smallest pending round its change is complete;
it is fed once, consolidated. Hence:

- the output is exact at the step's end. Within the step it is not yet: the imports' change meets the old rows of all rounds
  in the first tick, and what it gives with a row that a later round takes away is taken back then;
- a change that evens out stops: rows that arrive the same by another way cancel in `pending` and cost nothing further;
- the step ends after at most the larger of the old and new number of rounds, on cyclic data too. "Nothing is pending" is
  an exact test: there is no history by iteration from which a later change could still come, which is why stopping at the
  first empty change is wrong for a nested circuit (docs/design-nested-circuit-optimizations.md, N2).

A step costs the ticks for the rounds it changes, each tick what it changes. The price of the mode is the column: a run
that takes one hop more than before has all its later rows at another round, and they are taken back and derived again.

**Errors.** So a row of an old solution may meet an entry that it is never there with at a step's end, and `6 / f.k` for the two
is no error of the program. An expression that raises gives nothing for its row then, and the error is held with the row's weight
(`HeldErrors`). When the step takes the row back, the same expression raises the same error with the opposite weight. Before the
step ends, by coming to its end or to its limit, the weights are summed over all workers, for the two may be at different ones:
what is not zero is an error of a row that is there, and fails the step as anywhere else (docs/design-data-errors.md). State
needs no repair, as what gave nothing gives nothing when it is taken back.

They are held in filters and projections, and in the residual of a join (for the spine traces in the filter behind it). Any other operator that computes something from a row, a
group's key or argument, a sort key, the list of an `UNNEST`, has a filter before it that computes it first, so that no row comes
to it that raises (`PlanToCircuit.EvaluatedBefore`); there is none if the expression cannot raise. Not held is what is no
expression of one row: a sum that overflows for a group that is there for a round only, and an error in a loop inside a branch.
These fail the step at once, though they might have gone.

### Linear (every branch treats rows one by one)

If every branch is linear in `T` (filters, projections, `UNNEST`, joins, semi-joins and lookups (§ Lookups) with relations outside
the loop, `UNION ALL`), no branch can tell which rows are in flight together. The result is `X = q0 + A·X`, the sum over all
rounds, where `A` is one hop. The round is not needed, so the state is `X` without it: smaller, and a run that shifts by
a hop changes nothing.

The rounds were also what made the solution unique. Without them, feeding all changes at once is **wrong**: with edges
`a→b, b→d` changed to `a→c, b→b` a taken-back `b` keeps itself alive on the new loop `b→b`. So a step has two phases:

- **down**: only what makes less: `A_mid = min(A_old, A_new)`, `q0_mid = min(q0_old, q0_new)`. All changes are
  negative, `X` shrinks from `X_old` to `X_mid`, the solution for `A_mid`. The phase ends, since a hop of a taken-back row
  is a hop the old program made, and that one ended.
- **up**: the rest. All changes are positive, `X` grows from `X_mid` to `X_new`. It ends exactly if the new program does.

With ordinary operators the phases are a matter of *what is fed when*. An import used monotonically (a join, a semi-join)
has the negative part of its change fed in the first phase, the positive part in the second; one used the other way round
(the right side of `NOT EXISTS`) positive first. Within a phase the order of feeding does not matter: the operators are
bilinear, and any order gives the same sum.

The price is that a changed join takes its runs back to the start of the change and derives them again, even if both ends
agree.

### Lookups

An outer join that keeps the rows in flight, a scalar subquery, and the counts behind `NOT IN` over a column that may be NULL
have one thing in common: a row looks something up under a key and is told also if there is nothing. While the table stands
still that is linear in the rows, and during a step it does stand still. But it is linear in the table in neither direction:
the first entry under a key takes back what the rows gave for having found nothing, so no part of the change makes only less.
Feeding a part in each phase does not do.

So a lookup gets the table's change whole, in the first phase, and is told the phase (`TrampolineLookupOp`). Let `old` and `new`
be what a row gives over the table before and after. The operator gives

- in the first phase, for the rows that are here, `-(old - min(old, new))`; a row that is taken back meanwhile gives `min(old, new)`;
- in the second, `new - min(old, new)`; from then on the table is the new one.

`min(old, new)` is at most `old` and at most `new`, which is all that the two phases need. Both parts are computed in one pass
over the rows of the changed keys, in the first phase; the second part waits, and a row that is taken back takes its share of
it along.

**What does not change is not touched.** The filters and projections behind a lookup are part of it: `old` and `new` are what
comes out behind them. If a bound moves, `x < (SELECT MAX(id) FROM s)`, only the rows that it now lets through or stops give
something else, and only those go round. For the same reason a count that is only asked whether it is 0 is joined as its
sign (`Resolver.SignOfCount`), and of the table of a `NOT IN` only whether it has rows and a NULL
(`Resolver.LayerSubqueryStatus`): one more row there is no change then.

**Errors.** In the first phase a row meets new entries that it may never be there with, being about to be taken back. If they
cannot be computed together (a division by zero), it is taken to give nothing for them, and the key is looked at again in
the second phase: if the row is still there, the error is real. Still there means with a weight: a trace holds a row that
went in an earlier step until it is merged, once with +1 and once with −1, and to a sum that is nothing, but to an error it is two rows.
What counts as an error of the data is what does everywhere (docs/design-data-errors.md): arithmetic and format, so a function
must not refuse a value with an exception of any other kind.

**What a changed entry costs.** Whether a row has found something changes only if, of the entries that change, one matched it
before and none does after, or the other way round. Only then are the key's other entries asked, until one matches, beginning
with the one that matched the row before this one. If the key is all there is to match by, that is the first, so a change costs the rows of its
keys. With a condition besides the key, rows that match nothing are compared with every entry of their key, once a step in which one
that changes matches them. Rounds mode has a count for each row instead, which is state of its own.

**What it holds**: the rows by the key and the table by the key, like a join. Scalar subqueries that do not depend on the row are
one lookup without a key, in one row that has all their values. Without a key, or if the table is small, each worker has a
copy of the table and the rows stay where they are. Otherwise rows with one key are one worker's, however many they are: a `LEFT
JOIN` elsewhere spreads those that share a default value (docs/design-bounded-memory.md §5.49), a lookup does not.

Not lookups, so still in rounds: a `FULL JOIN`, an outer join that keeps the table's rows (`T RIGHT JOIN e`: a row of `e` is
padded if *no* row in flight finds it), and a subquery correlated by something other than an equality.

**Why it matters here.** A program written as a loop reads tables like this, `LET x = (SELECT … WHERE k = x)`, and one such line
used to put all of it into rounds. Outside a trampoline, an outer join has to be incremental in both inputs at any time and
there is no order to make use of. Here the driver says when what comes in only makes less.

### One lookup for all branches

Programs of many branches look in few tables. Compiled as they are written, each branch has a join of its own, so a table that
four branches look in is held four times and four times built, and with several workers every tick has two exchanges for each
of them. But a join is linear in the rows in flight, `σ₁F ⋈ T ∪ σ₂F ⋈ T = (σ₁F ∪ σ₂F) ⋈ T`. So the program is rewritten before it
compiles (`SharedLookups`): the rows of the branches are looked up together, each with the number of the branch it is for, and what
is found goes back by that number, like a call that returns.

    BRANCH 1: SELECT f(w, e) FROM w JOIN e ON w.at = e.src                     BRANCH 1: SELECT f(x) FROM x WHERE $use = 0
    BRANCH 2: SELECT g(w, e) FROM w JOIN e ON w.at = e.src WHERE p(w, e)   →   BRANCH 2: SELECT g(x) FROM x WHERE $use = 1 AND p(x)

    x = (SELECT 0 AS $use, at AS $key, … FROM w WHERE b = 1 UNION ALL SELECT 1, at, … FROM w WHERE b = 2) JOIN e ON $key = e.src

- **What is one.** Joins, outer joins that keep the rows, `EXISTS`, `NOT EXISTS` and scalar subqueries, each with its own kind, that
  look in the same table (the same subplan, however often it is written) under the same columns, read the same columns of it, and of
  which none needs what another finds. Conditions on what is found stay each branch's own. What follows a shared lookup may be
  shared in its turn, so branches that go from table to table together have one join for each table. It need not be branches: a branch
  that looks in a table twice, by two columns, has two uses of one lookup.
- **Uses that read other columns of the table stay apart.** The ones of a key are as many entries as differ in what is read. Say `m` rows
  look under one key that has `m` entries, `(k, v)` all with the same `v`: who reads `v` finds one entry for a row, who reads another
  column finds `m`. With both columns in one join the first would find `m`, too, `m²` in all to say what `m` said. That is
  not a matter of how much is read: one column more is enough.
- **A row has the columns that its use reads**, those of different uses in one where they are of one type. The others are NULL, so that
  rows which differ in nothing that is read are one, as they were.
- **Rows that are read whole go in as they are.** If every branch reads all of a row in flight, the number of the branch, which the row
  has, is that of the use, and no row is made for it. (With a new row for each, one changed row took `ways` 12 to 21 % longer.)
- **The very same rows are read once.** If one use reads all that another reads of them, there is nothing to tell apart: one node,
  two readers. In the linear mode, behind another lookup, only if they read the same: else a change that one of them does not see
  would take its rows round. The counts that decide a `NOT IN` are the same row for all that ask the same table.
- **A branch computes for its own rows only**, by what it does with them after the number is asked.

**One pass, whoever reads it.** `∪ᵢ πᵢσ₍c₌ᵢ₎(X)`, compiled as it is written, looks at every row of `X` once for every branch. A number
is what a jump table is for, so the compiler makes one pass of it, in which the number says what becomes of a row
(`PlanToCircuit.Dispatch`, `RowWays`). There are three places for that:

- where the parts are summed again, as most branches are, it is one step in a chain of filters and projections;
- where each goes its own way, a `GROUP BY` for each branch say, it is one operator with an output for each (`DispatchOp`);
- in the linear mode it is the lookup's own work. What a row gives is compared before and after a change of the table (§ Lookups), and
  that behind the filters and projections of each reader. So a bound that moves sends round the rows of those that see it. What
  is computed of what is found is therefore computed for each reader, also where several read the same node.

It is the same in front of a shared lookup: the rows in flight get their number in one pass, for however many branches, also where a
branch reads them as a CTE. A row that is found goes to those that read it. That is one place if the number tells them apart, and one
for each if two read the very same rows; so the outputs of a tick hold together what those of separate lookups would. A row stays on
its worker on the way, so a `GROUP BY` by the key it was looked up by needs no exchange.

*The law*: sharing makes no more work than each branch with a lookup of its own. No join finds more rows, and no row goes round that
would not go round otherwise. It is about rows and not about ticks: a change that reaches a branch by two ways may meet in one tick in
one form and in two in the other, and is then taken back in between. So the random programs are asked, after every step, how often each
row was written in it (`Shared_NoMoreRowsGoRound`).

The result is a plan like any other. Spilling, re-sharding and the one thread for small ticks know nothing of it. A program that
names no table twice compiles to what it did. But it is more of a graph than plans were: with `b` branches that all go through `n`
lookups there are `bⁿ` ways to the first one. So what walks a plan in the compiler counts its nodes and not the ways to them. The same
holds for the resolver, since CTEs of a branch that each read the one before twice are such a graph as they are written.

Not shared are a table with a filter and the same table with another one or none; two that read other columns of it; an inner join and
an outer one; and an entry of the circuit around the trampoline (Next, 1). With
`DBSPNET_SIGNED_INPUTS` nothing is shared: whether entries that sum to nothing are there depends on the columns that are read. And if
rows of two branches have a frequent key each and not the same, only the first one's is spread over the workers.

### Which mode

Linear when every branch is and the query sets no limit of its own (a limit is on rounds, which the linear mode does not
know); rounds otherwise. A program can be forced into rounds (`Resolver.ForceTrampolineRounds`), which is how each mode
checks the other. Runs know their rounds and are the same in both, so a limit costs them nothing.

### One rule for the next tick

In both modes the driver feeds **the least stage in flight**. In rounds mode the stage of a row is its round. In linear
mode it is minus how often the row has gone round, so the least is the deepest. That is a choice for memory (§ Memory),
free there because any order gives the same sum.

## Runs

If every branch looks nothing up (filters, projections and `UNION ALL` over the rows in flight: Collatz, `gcd`, a parser
over a string column, most loops written as a program), a row needs no company at all. Then there is no inner circuit.
`TrampolineRunOp` takes each row through up to 64 rounds at a time, in place; rows that go on after that are consolidated,
so two runs that have met cost one from there. Round by round they could have been merged up to 63 rounds earlier, so the
loss is bounded by the burst, and a hash table per round is saved.

A `UNION ALL` gives several rows for a row: a result on the way, or a second row that goes on. A branch is then a tree of
steps, the ways of a union sharing what comes before it (`TrampolineBranch`, up to 64 ways). One row in flight runs on; any
other is put aside with the number of rounds behind it. Rows put aside are taken up with the fewest rounds first, and a
burst ends at the next multiple of 64, so ways of different lengths meet there and become one: the number of rows in
flight is bounded by the different ones, not by the ways. The limit counts rounds, so it holds for each row exactly.

The operator is linear: what is taken back runs with its weight. It has no state, needs no phases, and is the same in both
modes.

After 256 bursts it is compiled (`TrampolineBurstCompiler`): a loop over one local variable per column, so a round is
arithmetic on registers and allocates nothing; a row is built when it leaves. Interpreted first because compiling costs
more than a small first step. A program with a type or function the typed compiler does not know stays interpreted.

## The driver

One operator of the outer circuit, `TrampolineOp`, owns the inner `RootCircuit` and steps it. The inner circuit is built by
the ordinary compiler from a closed program: its tables are the loop's **imports** (the largest subplans that do not read
`T`, compiled in the outer circuit) and `T`; its views are the loop's relations. The optimizer runs on that program like on
any other, so predicates and projections reach the joins inside a branch.

- `Import(stream, polarity)`: an outer stream, fed in the first tick (in the linear mode by sign, or whole into a lookup).
- `Variable(stage)`: rows in flight; `stage` reads the round column, or is absent in the linear mode.
- `Export(stream)`: an outer stream of what the inner stream summed to over the step's ticks.

A result row is only exported. It is never fed back, and no trace holds it.

An idle step (no import changed) costs one test per import, no tick.

## Scaling out

The inner circuit is built with the outer circuit's `ParallelBuildContext`, so its joins and aggregates exchange rows by
their keys like any others. **The dispatcher is the exchange**: a row in flight travels to the worker that holds the key
its next branch looks up. This is what the nested circuit does not have: the loop of a `WITH RECURSIVE` runs on one worker.
A subquery without an equality has no such key: its pairs are spread over a grid of the workers as outside a trampoline
(docs/design-structural-parallel.md §9.7), also where branches look together. Behind what tells the branches apart again its
pairs count as being nowhere in particular, so a `GROUP BY` of them exchanges.

**Agreement.** Every worker runs the same ticks in step. What comes next, one sequential program says for all of them
(`TrampolineDriver.Control`): the least stage in flight at any worker, and those who have rows of it feed them. The worker
that comes last to a meeting runs that program, since the others wait for it anyway. The meeting is the end of a tick, too.

**No agreement where no row moves.** A trampoline whose inner circuit has no exchange (runs, and branches that look
nothing up) runs its ticks alone on each worker.

**A row and what takes it back must meet before the row goes round.** Between two exchanges an operator may write +1 for a
row on one worker and −1 on another. In a circuit without a loop that is fine: they meet at the next exchange or in the
output. Fed back, both would go round, on two workers, and in linear mode for ever. So what goes round has to be **settled**
(`PartitionInfo.IsSettled`): what takes a row back comes out on the worker the row did, in the same step or a later one, so
that what a worker has given is a part of the relation and never less than nothing of a row. An exchange settles, and most
operators keep or make it so. Two do not: `NOT EXISTS` and `EXCEPT` outside a trampoline; and a join with a relation that every
worker has (a scalar subquery, a small table), which keeps its left rows where they came: if no column says where that is, a
checkpoint for another number of workers puts them anywhere. `Settle` exchanges by the whole row where a stream enters the
trampoline (its start and what the branches read) or goes round in it and is not known to be settled. Inside, `NOT EXISTS` and
`EXCEPT` exchange their inputs before they subtract. A program without these has no exchange more.

Settled also makes a worker's own look at the rows in flight exact: at the limit each worker drops the rounds whose rows
have cancelled, and if none has any left the step has ended.

**What it costs.** A worker without rows of the agreed stage waits for those who have some; in linear mode that is the
price of exact depth. A tick that all workers run costs a meeting per exchange and one to agree, which is most of a small
tick, and small ticks are what an incremental engine mostly sees. So those are run otherwise:

### Small ticks on one thread

The worker that decides what comes next runs a small tick itself, for all workers, while they wait. It goes on from tick
to tick and wakes the others only where all of them have to work, or when the step has ended.

**It is the same tick.** The state stays divided among the workers as it was. An exchange is written in halves
(`IMeetingOperator`): send, meet, receive. The one thread steps each worker's circuit up to where it has sent, then each
from where it receives to the next exchange (`RootCircuit.StepTogether`). Nobody receives before all have sent, and more a
meeting does not do. Every circuit computes the same from the same rows in the same order, so results, state and
checkpoints are the same to the byte, and no fingerprint knows of it.

**Who runs it** (`TrampolineTogether`):

1. Every worker, from the start, if the workers other than the one with most have 256 rows or more to feed. That is work
   that one thread would hardly be done with before the workers have met.
2. Else one thread, for 100 µs. If the tick is not done by then, every worker goes on with its own circuit from where it is.

There is no estimate in this, on purpose. How many rows a join gives is not known before it has run; a wrong guess costs a
lot in either direction. Stopping after about what the tick's meetings would have cost means that a tick takes at most about
twice what the better way takes, whatever it turns out to be (the argument of renting skis). The thread looks at the clock
before each circuit's way to its next exchange, so what it cannot leave is one worker's part of the work, which takes as
long on that worker's own thread. The two numbers are not sensitive (§ Measurements), so they are no option of the user's.

**Where it cannot.** Not on a circuit's first tick, which learns when each stream can be let go, and not while operators are
timed. An operator that meets its other replicas without saying so (`RangeRankOp`) would wait for them for ever: the
circuit counts what its operators own up to against what the build has made, and if that differs, every tick is run by all
workers. A trampoline in a branch says it too: the one thread runs its ticks as part of the outer one, and if it hands one
of them over, the outer one goes with it.

**What waiting workers do meanwhile.** Under memory pressure they freeze their own traces, as at any meeting. The one thread
borrows a worker's circuit only while it is at that worker's part of a tick (`PressureRelief.Borrow`), so between two parts, and
while it is at another's, there is time for that, however long it goes on. If the worker is at it when its turn comes, the thread
waits.

**Who hangs.** For the hang watch, the one that steps is the one that runs. Every operator it begins is a sign of life, in an
inner circuit as in an outer one, and so is every row's burst of a run; a trampoline that goes round for an hour is long, not stuck.
Waiting for a worker that frees memory is a sign of life, too, so if that one is stuck, on a disk say, it is the one that is
found, and only its place is lost. The thread that goes on alone asks in every tick whether another worker has failed, as it
otherwise would at the next meeting. If a tick fails, the circuits of all workers are poisoned, as when each runs its own.

### Small steps on one thread

A step of a parallel circuit is a tick like those, but before it the workers are asleep. Waking 8 of them takes 197 µs, and
bringing a `GROUP BY` up to date for one row a fraction of that. So the thread that asks for a step (`ParallelCircuit.Step`) runs a
small one itself, for all workers and in the same way, and wakes them for the rest of one that turns out not to be small. That is
for every parallel circuit, with a trampoline in it or not. Results, state and checkpoints are the same to the byte here, too. (In a
chain of incremental checkpoints it is what they hold: the files of merged runs differ between two runs on the workers, too.)

**Which steps** (`StepTogether`, `SmallSteps`):

1. Not one that has 64 rows or more to begin with. Every worker runs its part of it from the start.
2. Any other is begun here, for *workers* × (25 + 2 × *meetings*) µs, which is about what waking them and their meetings
   take. Then every worker goes on with its own circuit from where it is.
3. After one that was handed over, the next 1, 2, 4 and at last 32 steps with as many rows or more are for the workers from the
   start. When one as large is done here again, the next such rest is half as long, and after a rest of 1 all is forgotten. So
   where small and large steps with as many rows take turns, half of the large ones begin in vain; with more small ones between
   them it is nearly all.

The third is what a tick inside a trampoline does without. There the workers spin at a meeting, and having begun in vain costs
little; here it costs the whole time of 2 on top of waking them, up to 1.8 times what the step takes otherwise. How much work a
step is does not show in its rows, since one may meet none or a thousand others. But a program is fed much the same from one step to
the next, so the last ones tell. With this rule the six programs measured lost a third at worst, on steps of 3 and 13 µs, and a
fifth on longer ones. Steps made to end just before the time of 2 is up lose more, since none of them counts as too large
(§ Measurements). What would tell a small step from a large one with as many rows is which tables they are for: not built.

**Trampolines in it** go by their own rule, whichever thread is there first, so the time they take does not count for 2. But the
whole step has to end after 10 ms: then the trampoline leaves its ticks to all workers, and they take over the rest of the
step. Waking them is nothing beside that, and only they are watched and free memory while they wait.

**Where it cannot**: as above on a first step, while operators are timed and with an operator that meets others unsaid. And

- where each worker's time in a step is taken (`StepProfiler`);
- in a task of a scheduler of the caller's own. It may run one task at a time, and what a step reads from a file has to go on
  somewhere while the step waits for it. (A `SynchronizationContext` of the caller's is put aside for the step.)
- if there is a stall timeout: the watch is for the workers' threads, and the one that steps here is the one that watches;
- under memory pressure, from `Moderate` on. A worker that waits for others inside a step frees its traces, one that has not
  begun it does not. What remains is a step begun while there was enough, one part of which on one worker takes all there is: the
  others free theirs when that part is over, and not before.

A step that fails does so as on the workers' threads: one error, every replica poisoned, the same place named, and of the other
workers where they were when it stopped them. While it runs, a worker whose turn it is not says so (`WorkerState.AtTurn`), so that
`/stats` shows which one is stuck. From "done" to the next "go" the thread that asks for steps writes down where the workers are, not
they: they may wake up when it is in the next step already. The tests of faults run both ways, and the random programs four: as it
is, on the workers only, on one thread only, and handed over somewhere.

## Memory

What is held between steps:

| state | rounds | linear | runs |
|---|---|---|---|
| rows in flight | none: a step ends when there are none | none | none |
| a branch's rows, at a join or a lookup with an import that can change | every row with its round | every row | – |
| a table that is looked in, by its key | once for all branches | once for all branches | – |
| aggregates, windows on `T` | per round and group | – | – |
| results | none (exported) | none | none |

Principles, each a decision the plan can carry:

1. **A row is kept only where a later change could need it.** A branch that looks nothing up keeps nothing.
2. **Only live columns.** The optimizer prunes a branch's rows before its join.
3. **In flight is bounded.** In linear mode a tick is fed at most a block of rows (65,536), the deepest first. More than a
   block is cut into blocks of one size (a small rest would go all the way round on its own), and blocks of the same stage
   are put together while they fit a tick, so that equal rows still meet. Rows in flight are then at most the block times
   the fan-out times the depth, instead of a whole round. Rounds mode cannot do this: a round is fed whole.
4. **Traces spill** as everywhere (blocks, runs, memory pressure), and so does what a step holds: the rows in flight and the
   results.
5. **Nothing is copied that does not change.** A union with an empty side and a filter that drops nothing hand on their
   input. Most branches of a tick get no row, so in a loop this is the common case.

## Checkpoints

A checkpoint is taken between outer steps, when nothing is in flight. So the state of a trampoline is the state of its
inner operators and nothing else: `TrampolineOp` saves each inner operator under a name of its own (`inner{i}.`), through
the same codecs and run chains; unchanged runs are not written again. The fingerprint of its operators covers the inner ones, the mode,
imports and variables, by names of types that do not say which build they are of (`StableTypeName`), and how the pairs of a subquery
without an equality are placed (`IFingerprintPlacement`), as the outer circuit's does. That of the plan (`PlanFingerprint`, docs/persistence.md) covers the whole program, a trampoline's branches,
loops and limits included: one that changed, be it by a constant, does not restore, for what its operators hold is of rows that the
new one would never have sent. Only the aliases of tables and the names of CTEs do not count. A checkpoint of `n` workers restores on `m`:
the inner operators re-shard like outer ones, each asked for the order and the store of its own files
(`ISnapshotOwner.OwnerOf` finds it by the prefix). Runs have no state to save.

How often an inner circuit has ticked is not in a checkpoint, and need not be: what a circuit does in its first tick only, giving its
constants, is done outside. A constant in a branch is an import like any relation that does not read the rows in flight, of the outermost
trampoline if they are nested; an inner circuit refuses to have one of its own (`CircuitBuilder.FirstTick`).

A checkpoint inside a step would be the inner state, the rows in flight, what was exported so far and the step's input:
all of it data in batches already, so it is possible. It is not built.

## Testing

- **Against the meaning.** Every program, over random steps of inserts and deletes, is compared after every step with the
  batch evaluator on the loop's plan, which shares no code with the driver, and with the definition above
  (`TrampolineHarness.ByDefinition`, which runs each branch once per wave). The ways compared: linear and rounds, as a
  circuit and as runs (interpreted and compiled), the nested circuit, one worker and several. In half of the histories
  what a step holds goes to blocks, two rows at a time.
- **From a query around it.** Every one of these programs once more with its tables filtered by the values of an outer row, against
  the definition run for each outer row on its own (`TrampolineCorrelatedPbtTests`).
- **Against DuckDB.** The SQL logic tests of duckdb#28461 (MIT) are in `tests/DbspNet.Tests/Sql/duckdb-trampoline`; what
  each statement does here is in `outcomes.txt`.
- **Checkpoints.** The conformance suite saves in the middle of a history, restores, and goes on like the run that was not
  interrupted, with flat traces, spines and blocks; the re-shard suite restores with another number of workers. Both have
  trampolines of either mode, with a loop inside a branch, and for each row of a query around them. (A recursion inside a
  branch runs on one worker, so only the first suite has it.)
- **Who runs a tick.** One thread hands over at every place there is, one run for each; every worker's checkpoint is the same
  to the byte whoever ran the ticks; the random programs once with every worker at its part and once handed over now and
  then; faults in each operator with one thread at every step and with none, hangs on the workers' threads
  (`TrampolineTogetherTests`, `StepFaultInjectionTests`); what others see of such a step, what it frees and in whose context it is
  (`SmallStepSurroundingsTests`).
- **A lookup on its own**, over random ticks: the first phase only takes away, the second only adds, a row that gives the same is in
  neither (`TrampolineLookupOpTests`); and a pair that cannot be computed fails a step only if it is there after it.
- **Programs of any shape.** The tests above have a list of programs and random data. `TrampolineShapesPbtTests` makes up the
  programs, too: how many branches, what each looks up and how, conditions, unions, loops inside branches, a query around it;
  with values that make errors, on data that has cycles, restored in the middle.
- **Shared lookups.** Programs with something to share and with something that only looks like it, each against the definition in all
  the ways above, and with the number of its lookups with and without sharing (`TrampolineSharedLookupsPbtTests`). For random programs
  sharing never makes one more, and in a quarter of them there are some less; and it sends no more rows round. One kind of random
  program has branches that look in one table by one column, the kind that goes wrong if they are mixed up.
- **Waiting.** The pressure rises while one thread is in a long operator; a spill is stuck; a worker fails while another goes
  round alone; more ticks than the hang watch has patience for (`TrampolineWaitingTests`).
- **Errors.** A step in which the row goes and the entry comes that would fail together, for every kind of expression a branch can
  have, in both modes, on one worker and several: it does not fail, and it does if both are there (`TrampolineDataErrorTests`).
- **By hand.** The cycles that a one-phase linear mode gets wrong; exact limits; errors by name; checkpoints given to programs that
  differ in a constant, a branch or a column.

## Measurements

`DbspNet.Benchmarks trampoline`, Release, net10.0, one machine with 10 cores (20 threads). First step, then one changed row, the
median of 400. `nested` is the same trampoline read as a recursion, on the nested circuit. Every number is the median of three
processes, one for each program, mode and number of workers: what ran before it in the same process can double what a small step
takes (the JIT compiler goes by the profile of what it has seen).

20,000 rows, one worker:

| program | mode | first step | one changed row | held |
|---|---|---|---|---|
| `collatz`: each number's steps to 1 | runs | 42 ms | 17 µs | the results |
| | nested | 1,902 ms | 212 µs | |
| `climb`: each node to its root, joining the parents | linear | 187 ms | 50 µs | 32 MB |
| | nested | 428 ms | 2,504 µs | 54 MB |
| `reach`: nodes that can be reached, `BRANCH 1 DISTINCT` | rounds | 100 ms | 26 µs | 28 MB |
| | nested | 246 ms | 56 µs | 50 MB |
| `labels`: the least label of a component, `MERGE` | rounds | 1,228 ms | 306 µs | 234 MB |
| | nested | 3,593 ms | 1,020 µs | 501 MB |

`reach` as a plain `WITH RECURSIVE … UNION` takes 66 ms, 16 µs and 22 MB on the nested circuit: a relation that only grows
is what that circuit is for, and still the better way to write it.

100,000 rows (`labels` 20,000), the first step in ms on 1, 2, 4 and 8 workers:

| program | 1 | 2 | 4 | 8 |
|---|---|---|---|---|
| `collatz` | 184 | 108 | 84 | 63 |
| `climb`, linear | 1,222 | 906 | 643 | 524 |
| `climb`, rounds | 1,537 | 1,123 | 745 | 659 |
| `reach` | 691 | 448 | 311 | 250 |
| `labels` | 1,231 | 847 | 522 | 497 |

One changed row in µs, the same sizes, and what it takes if every worker runs its part of the step and of every tick in it:

| program | ticks | 1 | 2 | 4 | 8 | every worker: 2 | 4 | 8 |
|---|---|---|---|---|---|---|---|---|
| `climb`, linear | 23 | 73 | 101 | 133 | 209 | 151 | 185 | 1,495 |
| `reach` | 4 | 27 | 42 | 45 | 67 | 160 | 267 | 632 |
| `labels` | 10 | 337 | 428 | 538 | 784 | 477 | 501 | 1,869 |

With 8 workers one thread is two to nine times as fast. With 2 and 4 it is 1.4 to 6 times as fast where a step is short, and a
draw in `labels`: so few threads all go on spinning between two ticks, a meeting costs next to nothing then (below), and what is left
is that one does the work of all. The rule is the same for any number of workers nevertheless. What it costs here is 40 µs at
most, and whether threads get to spin is not for the engine to say when other programs run on the machine.

What is left over one worker is what a step does for each of them: every operator of every replica is stepped, in every tick,
whether it has rows or not.

What it costs that workers meet (`DbspNet.Benchmarks rendezvous`), in µs, by how long the last one lets the others wait, and
for a step of an empty circuit after a pause of 2 ms:

| workers | 0 | 5 µs | 20 µs | 100 µs | 500 µs | empty step |
|---|---|---|---|---|---|---|
| 2 | 0.2 | 0.2 | 3.6 | 2.7 | 3.1 | 33 |
| 4 | 0.4 | 0.7 | 7.1 | 7.5 | 6.7 | 67 |
| 8 | 1.2 | 1.9 | 15 | 17 | 17 | 197 |
| 12 | 77 | 71 | 63 | 24 | 25 | 341 |

Threads that still spin meet for next to nothing, parked ones do not, and with 12 of them on 10 cores some always are.

Lookups: programs that ran in rounds before there was the operator, 20,000 rows, one worker, before and with it, the median of three
processes:

| program | first step, ms | one changed row, µs | held, MB |
|---|---|---|---|
| `c-left`: `climb` with a `LEFT JOIN` | 232 → 176 | 51 → 53 | 40 → 35 |
| `c-scalar`: with a scalar subquery | 262 → 190 | 63 → 69 | 51 → 45 |
| `f-let`: with `LET` in Flummi | 346 → 274 | 93 → 86 | 57 → 51 |
| `c-bound`: until a bound, `(SELECT MAX(id) FROM s)` | 227 → 224 | 61 → 69 | 53 → 43 |
| `c-notin`: past a `NOT IN` over a nullable column | 425 → 351 | 133 → 118 | 120 → 86 |
| `parts`: what every part is made of in the end, many ways to each | 173 → 151 | 425 → 235 | 30 → 21 |
| `ways`: the same in two branches, which share their lookups (below) | 1,170 → 169 | 729 → 259 | 178 → 21 |

What it gives depends on the data. In a tree no node is met in two rounds, so there is only the round column to save, and the two
phases take almost twice the ticks (21 for 12): one changed row takes about as long as before. Where many ways lead to one node, the
rows of all of them are one. In `ways` a branch with a `LEFT JOIN` counted as one that sees its wave, so before, every row
carried the way it came too.

On 8 workers it is the same picture (before small steps were one thread's): first step and one changed row take 82 ms and 329 µs for 84 and 364 in `c-left`, 85 and 366 for 106
and 446 in `c-scalar`, 68 and 911 for 517 and 1,721 in `ways`. If the bound itself moves (`c-bound`, 5,000 rows), every row it
was asked for is asked again: 4.4 ms for 8.4.

One lookup for all branches: four branches that look in one table of 200,000 rows (`hops`, 200 rows go through it; `hops-left` with a
`LEFT JOIN`) and `ways` from above (20,000), each branch with a lookup of its own (the arm `apart`) and with one for all, the median of three processes:

| program | workers | first step, ms | one changed row, µs | held, MB | exchanges a tick |
|---|---|---|---|---|---|
| `hops` | 1 | 554 → 152 | 19 → 12 | 153 → 65 | – |
| | 4 | 331 → 144 | 27 → 50 | 154 → 65 | 8 → 2 |
| | 8 | 299 → 86 | 50 → 54 | 155 → 65 | 8 → 2 |
| `hops-left` | 1 | 550 → 182 | 11 → 10 | 153 → 65 | – |
| | 4 | 372 → 125 | 43 → 38 | 154 → 65 | 8 → 2 |
| | 8 | 312 → 93 | 42 → 24 | 155 → 65 | 8 → 2 |
| `ways` | 1 | 189 → 158 | 303 → 251 | 28 → 21 | – |
| | 4 | 93 → 77 | 526 → 417 | 29 → 22 | 4 → 2 |
| | 8 | 79 → 66 | 775 → 589 | 30 → 22 | 4 → 2 |

Each copy of the table by its key took 30 MB, and now there is one. A changed row that meets a few rows of `hops` takes as long as
before, within what one process differs from the next (19 to 76 µs on 8 workers).

Small steps on one thread, `DbspNet.Benchmarks small-steps`: 100,000 rows, the median step in µs that changes one of them, if every
worker always runs its part and as it is. One process for each program and number of workers, in which both take turns:

| program | 2 workers | 4 | 8 |
|---|---|---|---|
| `filter` | 6 → 5 | 7 → 6 | 93 → 10 |
| `group`: a `GROUP BY` | 63 → 38 | 75 → 43 | 170 → 55 |
| `joins`: two joins and a `GROUP BY` | 162 → 165 | 187 → 222 | 386 → 209 |
| `rank`: a `RANK` in groups of 100 | 220 → 242 | 303 → 306 | 358 → 403 |
| `many`: 12 `GROUP BY`, six behind a join | 242 → 225 | 474 → 422 | 804 → 257 |
| `climb` | 331 → 253 | 388 → 327 | 518 → 356 |

And by the rows that change, as a part of what every worker always takes, the geometric mean of the six; in brackets if one thread
runs all of them:

| rows changed | 2 workers | 4 | 8 |
|---|---|---|---|
| 1 | 0.86 (0.83) | 0.87 (0.80) | 0.41 (0.38) |
| 1, after a pause of 2 ms | 0.82 (0.71) | 0.68 (0.66) | 0.38 (0.36) |
| 3 | 0.73 (0.78) | 0.93 (0.97) | 0.31 (0.31) |
| 10 | 0.93 (1.03) | 0.88 (1.04) | 0.47 (0.52) |
| 10, after a pause of 2 ms | 0.95 (0.93) | 0.94 (0.96) | 0.73 (0.67) |
| 30 | 0.91 (1.03) | 0.87 (1.21) | 0.67 (0.88) |
| 100 | 1.02 (1.25) | 0.99 (1.50) | 1.00 (1.44) |
| 1,000 | 1.00 (1.39) | 1.02 (1.81) | 0.99 (2.09) |

The largest losses of a program are 4 µs for 3 and 17 for 13 (`filter` and `group`, 3 rows, 4 workers), then a fifth (`many`, 10 rows
after a pause, 2 workers).

Two kinds of steps were made to lose. Of steps that end just before the time is up (a filter of 4, 12 or 30 string terms, 8 to 63
rows, 2 to 8 workers) the worst are 14 µs for 6 (6 workers, 4 terms, 16 rows) and 145 µs for 88 (6 workers, 12, 63 rows). And
of a table that every worker has, one changed row meets 10,000 others, while one of the large table meets one: in turns, 8 workers
begin 50 of 100 of the large steps in vain, and each can take up to twice as long.

Which numbers for a trampoline's ticks: `climb` over 40,000 rows on 8 workers, the median step in ms, by the nodes that move in it, the mean of
two runs:

| rows, µs | 1 | 8 | 32 | 128 | 512 | 2,048 |
|---|---|---|---|---|---|---|
| every worker, always | 2.0 | 1.9 | 3.3 | 5.1 | 26 | 76 |
| 64, 100 | 0.5 | 1.2 | 2.2 | 4.4 | 26 | 70 |
| **256, 100** | 0.3 | 0.9 | 2.1 | 5.7 | 26 | 78 |
| 256, 300 | 0.3 | 0.9 | 1.9 | 6.2 | 28 | 73 |
| 1,024, 100 | 0.4 | 0.9 | 2.0 | 5.8 | 28 | 76 |
| 1,024, 1,000 | 0.4 | 0.9 | 1.9 | 5.0 | 28 | 75 |
| one worker | 0.1 | 0.5 | 1.4 | 3.6 | 23 | 84 |

What shows is that one thread may take the small ticks. The numbers do not: they differ by no more than two runs of one of them.
Nor do 8 workers gain anything on one in steps of this size.

Programs that a compiler wrote, against mutual recursion in Materialize's form: docs/design-flummi.md, Measurements.

## What others found, and what we took

**DuckDB (duckdb#28461).** Its semantics, whole. Its proof that waves may merge is the analysis behind our linear mode by
another name: a branch additive in its wave is a linear operator, and its incremental version is itself. Three of its
measurements are decisions here: setting up a wave to run in parallel (0.2 to 0.4 ms) made programs of small waves 1.6 to
4.8 times slower; running independent branches at the same time was a net loss, so we do not; a buffer per wave failed on
memory, so a wave here is a hash in a row.

**BiGJoin** (Ammar et al.). Rows in flight bounded by a batch, the deepest first (§ Memory, 3). Its answer to frequent keys is not
taken yet (Next, 9).

**Trampolined Style** (Ganz et al.), **Stackless Scala** (Bjarnason). A thread in flight is a continuation as data, and the
scheduler is a separate part that can be exchanged: here `ITrampolinePending`. Not taken: a closure per bounce, which is
garbage for every hop.

**Flummi and the Tübingen compilers** (Grust et al.). What programs look like when a compiler writes them: many small
branches, wide rows of which few columns are live, `GATHER` as a barrier. Flummi is GPL-3, so it was read for its ideas
and no code or program of it is here. The language has a compiler of our own (docs/design-flummi.md).

## Status and next steps

Built: both syntaxes, DuckDB's semantics, both modes, runs, several workers, checkpoints and re-sharding, outer rows read from
inside, loops inside branches, small ticks and small steps on one thread, lookups without rounds, one lookup for all branches, and
Flummi in front (docs/design-flummi.md).

Of DuckDB's own tests 240 statements give DuckDB's result and none another; the rest use something else that is not here
(`outcomes.txt` says what, statement by statement).

Next, in the order of what they give:

1. **The outer circuit's own arrangement.** If the circuit around the trampoline has a trace of the table by the same key, the one
   inside is a copy. A step would have to see that trace as it was before the change and as it is after it
   (docs/design-nested-circuit-optimizations.md, N7). The same would do for uses that read other columns of a table
   (§ One lookup for all branches): one trace of it with all the columns, and each use joins with what it reads of an entry.
2. **A branch with several lookups as a delta query** (BiGJoin §3.3), without a trace of the intermediate join.
3. **Straight-line branches joined**: dispatch only on a way back, before an exchange, or before a branch that sees waves.
   The hops saved still count as rounds where the round is seen.
4. **Live columns per branch**, not only per join.
5. **`BRANCH k DISTINCT` without a second table**: admission and the join's trace hold the same rows.
6. **Outer rows through a linear trampoline themselves**, as they go through a join in `LATERAL`: no `DISTINCT` over them, no
   join back.
7. **Joins as lookups.** An inner join is a lookup that gives nothing for nothing. A changed table would then send round only the
   rows for which the join and what follows it give something else.
8. **The rows in flight put before their branches.** DuckDB puts a row in its branch's buffer when it arrives. Here a branch whose rows
   are summed with the others' has them from the one pass (§ One lookup for all branches), but one that aggregates the rows in
   flight, or looks them up in a table of its own, still filters them for itself.
9. **One question for each key.** The rows with one key all go to the worker that has it, so if most have the same, that one works
   and the others wait. BiGJoin leaves the rows where they are and sends each key once, with the answers coming back: at most as many
   questions for a key as there are workers. For an inner join and a `LEFT JOIN` in rounds a frequent key is spread
   (docs/design-bounded-memory.md §5.49) if it is a constant of the query; this would do for any.
10. **Work stealing for runs.** Runs have no state, so a worker that is done could take rows from one that is not. It would help
   where some rows run much longer than others.

## References

- L. Lambrecht, A. Birler, T. Grust, T. Neumann: Trampoline-Style Queries for SQL. CIDR 2025.
- DuckDB pull request 28461, `WITH RECURSIVE … USING TRAMPOLINE` (MIT).
- S. Ganz, D. Friedman, M. Wand: Trampolined Style. ICFP 1999.
- R. Bjarnason: Stackless Scala With Free Monads. Scala Workshop 2012.
- K. Ammar, F. McSherry, S. Salihoglu, M. Joglekar: Distributed Evaluation of Subgraph Queries Using Worst-case Optimal
  Low-Memory Dataflows. PVLDB 11(6), 2018.
- Yang, Chajed, Reps: Fixing the Fixpoint. arXiv 2610.00530, 2026.
