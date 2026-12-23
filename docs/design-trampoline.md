# Trampolines: iteration as an ordinary circuit fed back into itself

Status: **draft** (branch `trampoline`); § Status at the end says what is built.

`WITH TRAMPOLINE` (Lambrecht, Birler, Grust, Neumann, "Trampoline-Style Queries for SQL", CIDR 2025) iterates by
dispatching rows: every row names the branch query that works on it next, and a row that names branch 0 is a result.
This document is about running it incrementally, with little memory, on many workers, and checkpointed like any other
state.

The nested circuit (docs/design-nested-circuit.md) already runs any recursion. It keeps its state per iteration in
memory (`TimedTrace`), on one worker, without spilling. A trampoline does not need that machinery, and what it does
without is what this design is about.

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

## Meaning

```sql
WITH TRAMPOLINE T(b, c1, …, cm) BRANCH(b) AS (
  q0
  BRANCH 1: q1
  …
  BRANCH n: qn
)
SELECT … FROM T
```

Round 0 is `q0`. Round `r+1` is the union (all rows, with multiplicity) of `q_t(T_r,t)` over the branches `t`, where
`T_r,t` are the rows of round `r` with `b = t`, and a branch without such rows does not run. A row with `b = 0` is a
result, with `b` set to the branch that emitted it (0 for `q0`). A row whose `b` names no branch, or is NULL, ends without
a result. The trampoline is done when a round has no rows for any branch.

One deviation from the paper, which keeps the working tables of a round apart by the branch that wrote them and evaluates
a branch once per table: here a branch sees all rows of the round directed to it, once. For a branch that treats rows
one by one (linear, below) there is no difference. For the others, "all rows that arrive together" is what `GATHER`
in Flummi and a barrier need, and it does not depend on how the program was cut into branches.

**In terms of what exists.** Give `T` a column `$round`. Then the trampoline is one binding of `WITH MUTUALLY RECURSIVE`:

```
B      = SELECT 0 AS $round, 0 AS $from, q0.*
         UNION ALL SELECT $round + 1, t, q_t.*  FROM (q_t evaluated per $round over T where b = t)     -- each t
T      = SELECT * FROM B WHERE b IN (1, …, n)         -- in flight
result = SELECT $from AS b, c1, …, cm FROM B WHERE b = 0
```

`$round` strictly increases along every way round the loop, so the equations have exactly one solution, computed round
by round, whatever the branches do (negation and aggregation included). So a trampoline is not a new kind of recursion
in the plan: it is a `RecursiveLoop` with a **stage column**, and the batch evaluator and the nested circuit already know
what it means. They are the oracle and the baseline.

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

- the output is exact: the driver never derives a row it takes back in the same step;
- a change that evens out stops: rows that arrive the same by another way cancel in `pending` and cost nothing further;
- the step ends after at most the larger of the old and new number of rounds, on cyclic data too.

A step costs the ticks for the rounds it changes, each tick what it changes. The price of the mode is the column: a run
that takes one hop more than before has all its later rows at another round, and they are taken back and derived again.

### Linear (every branch treats rows one by one)

If every branch is linear in `T` (filters, projections, `UNNEST`, joins and semi-joins with relations outside the loop,
`UNION ALL`), no branch can tell which rows are in flight together. The result is `X = q0 + A·X`, the sum over all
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
bilinear, and any order gives the same sum. So the driver may feed `pending` in portions (§ Memory).

The price is that a changed lookup takes its runs back to the start of the change and derives them again, even if both
ends agree.

### Which mode

Linear when every branch is; rounds otherwise. A program can be forced into rounds (`CompileOptions`), which is how each
mode checks the other.

## The driver

One operator of the outer circuit, `TrampolineOp`, owns the inner `RootCircuit` and steps it. The inner circuit is built by
the ordinary compiler from a closed program: its tables are the loop's **imports** (the largest subplans that do not read
`T`, compiled in the outer circuit) and its **variables** (`T`); its views are the loop's relations. The optimizer
runs on that program like on any other, so predicates and projections reach the joins inside a branch.

- `Import(stream, polarity)`: an outer stream, fed in the first tick (by sign in the linear mode).
- `Variable(stage)`: rows in flight; `stage` reads the round column, or is absent in the linear mode.
- `Export(stream)`: an outer stream of what the inner stream summed to over the step's ticks.

A result row (`b = 0`) is only exported. It is never fed back, and no trace holds it.

An idle step (no import changed) costs one test per import, no tick.

**Divergence.** A trampoline need not end. The limit is on rounds (hops in the linear mode), the recursion limit unless the
query says `ERROR AT RECURSION LIMIT n`, and names the trampoline.

## Scaling out

The inner circuit is built with the outer circuit's `ParallelBuildContext`, so its joins and aggregates exchange rows by
their keys like any others. **The dispatcher is the exchange**: a row in flight travels to the worker that holds the key
its next branch looks up. Every worker runs the same ticks in step. After each tick the workers agree on one number, the
smallest pending round over all of them (whether anything is pending, in the linear mode), through one all-gather
(`CircuitBuilder.Rendezvous`); the loop ends for all when there is none.

This is what the nested circuit does not have: `WITH RECURSIVE` keeps a program on one worker.

## Memory

What is held between steps:

| state | rounds | linear |
|---|---|---|
| rows in flight (`pending`) | none: a step ends when there are none | none |
| a branch's rows `T_t`, at a join with an import that can change | every row with its round | every row |
| the import, by its key | once, as in any join | once |
| aggregates, windows on `T` | per round and group | not possible |
| results | none (exported) | none |

Principles, each a decision the plan can carry:

1. **A row is kept only where a later change could need it.** A branch that looks nothing up keeps nothing.
2. **Only live columns.** The optimizer prunes a branch's rows before its join.
3. **In flight is bounded.** In the linear mode the driver feeds at most a block of rows per tick when more are pending,
   the newest first. Depth first, rows in flight are at most the block times the fan-out times the depth, instead of a
   whole round. Below that size it feeds everything pending, breadth first, where equal rows still meet and merge.
4. **Traces spill** as everywhere (blocks, runs, memory pressure).

## Checkpoints

A checkpoint is taken between outer steps, when nothing is in flight. So the state of a trampoline is the state of its
inner operators and nothing else: `TrampolineOp.SaveAsync` saves each inner operator under a name of its own
(`inner{i}.`), through the same codecs and run chains; unchanged runs are not written again. The fingerprint covers the
inner operators, the mode, imports and variables: a trampoline whose program changed does not restore.

## Testing

Every program, over random steps of inserts and deletes, is compared after every step with the batch evaluator on the
loop's plan (which shares no code with the driver), in both modes where both apply, on one worker and several, with and
without a restore in between, and with block traces and spilling forced.
