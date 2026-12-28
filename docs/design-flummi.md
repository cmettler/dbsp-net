# Flummi: imperative programs as trampolines

Status: built (`src/DbspNet.Sql/Flummi/`). `FlummiCompiler.Compile(source, catalog, target, dialect)` makes one SQL query of
a program; the query is an ordinary one from there on, incremental, with checkpoints and on several workers.

Flummi is a small imperative language with embedded SQL, by the database group in Tübingen (Fischer, Hirn, Grust). Their
compiler shows that a database engine runs such programs well once they are one query. Two reasons to have it here:
a trampoline is a target, not something to write by hand once it has more than two branches, and programs made by a
compiler are the test a trampoline needs: many small branches, wide rows, ways that part and meet.

**An implementation of its own.** The authors' compiler is GPL-3.0-or-later, DbspNet is MIT. This one was written from the
description of the language and from what programs give when the authors' compiler is run as a program beside it (§ Testing).
No code, SQL template or example program of theirs is in this repository; keep it so.

## The language

```
statement ::= { statement; … }                         a block; no semicolon behind the last
            | DECLARE v, … : §type§
            | LET v = value, …                         all at once: the values see the old variables
            | EMIT v, …                                give a row of the result, and go on
            | STOP | NOOP
            | IF value THEN statement [ELSE statement]
            | LOOP statement | BREAK | CONTINUE
            | FORK v, … = §query§                      become a sibling for each row of the query
            | GATHER [v = §aggregate§, …] [BY v, …]    the siblings that are here now become one per group
            | SYNC [BY v, …]                           wait here until every other sibling of the group is here
value     ::= §expression§ | v
```

`§…§` is SQL; `{v}` in it is a variable, and so is `{0}` with a list behind the box, `§{0} + 1§[v]`. Any other brace is
SQL. `--` begins a comment. Keywords are read in any case, variables as they are written.

A program begins as one sibling without variables. A sibling that reaches the end, a STOP, a FORK over no rows, ends.

```
{ FORK id, n = §SELECT id, x FROM t§;
  LET k = §0§;
  LOOP {
    IF §{n} <= 1§ THEN BREAK;
    LET n = §{n} - {k}§, k = §{k} + 1§ };
  EMIT id, k }
```

**When siblings are at the same place at the same time.** Only GATHER and SYNC can tell. Time is the number of ways back
taken, the ends of loops and CONTINUEs: entering a loop costs nothing, and neither does leaving one. GATHER groups the
siblings that come to it at the same time, on whatever way; nobody there is no group, so no row. A variable that some way
behind the GATHER reads before it is written, and that the GATHER gives no value, is a key as if it were named in BY; one that
nobody reads is gone. A sibling goes on behind a
SYNC in the round after the last of its group arrived. Siblings that wait for one another at two different SYNCs wait for
ever, as in the authors' compiler; a recursion limit makes that an error.

**Types.** A variable has the type it is declared with, else that of its first value in the text; later values are cast to
it. NULL has no type, nor has an empty list or a tuple with a NULL in it: such a variable is to be declared. Any other type
goes round, structs and tuples included.

**Checks**, each an error with its line and column: a variable read before it is written on some way there, a BREAK outside a
loop, EMITs that differ in number or type, and a value or condition with an aggregate, a window function or an `unnest` in it.
Such a value is one sibling's, but the siblings are rows of one query, so it would be computed over all of them: GATHER is the
statement for that, and `(SELECT …)` the way to aggregate a table for each sibling.

**The result** has the variables of the first EMIT as its columns; a name that comes again gets `_1`, `_2`.

## The translation

The program becomes a **list of instructions** in the order of the text (`FlummiListing`). All control is a jump:

| instruction | from |
|---|---|
| `Assign`, `Emit`, `Fork`, `Gather` | the statements of these names |
| `Unless c → i` | IF: go to `i` unless `c` holds |
| `Jump → i` | the way over an ELSE, BREAK, STOP; the end of a LOOP and CONTINUE, which *end the round* |
| `Wait` | SYNC, behind a jump to it that ends the round |

**A round is one pass over the list.** Every forward jump goes further down the same list, so the pass meets every
instruction once, with all siblings that are there in this round. That is the whole of the semantics of GATHER: no
bookkeeping aligns siblings that come on different ways, because they are in the same relation when the pass is there.

A sibling is a row: its variables, and in `@pc` the instruction it is to do next. An instruction is a CTE over the one before:
it works on the rows with `@pc <= k` and lets the others by. A jump sets `@pc` to its target; one that leaves the pass sets it
to `End + target`, behind everything in the list. What a step computes from the row alone is a `CASE` in a projection.
A step that reads a relation is done for the rows whose turn it is only, and the others go around it in a `UNION ALL`, so a
lookup sees no row that does not need it.

At the end of a pass, the siblings that go on are the rows of the next round, and each EMIT is a query over the rows where it
stands. A variable is in the row only where it is read further on (liveness, over the list), and a result that is the same
variable in every EMIT stays in that variable's column.

**Pieces.** Without GATHER and SYNC nobody sees the rounds, so the list may be cut: wherever a sibling can come in, a
piece begins, and each piece is a branch of the trampoline of its own, labelled with the number of its first instruction,
with no `@pc` between rounds. A piece ends where the next begins; where a jump would pass over the beginning of one, its
target begins another. The first instruction begins the start query; if a loop begins there too, it is a branch as well.
So a row that is in the inner loop does not run through the outer one, and the trampoline is linear: it runs in runs if
nothing is looked up (docs/design-trampoline.md, Runs). With GATHER or SYNC there is one branch, `BRANCH 1 MERGE`, over
the siblings of the round, and `@pc` is a column.

**SYNC** is a jump to the `Wait` that ends the round, and `Wait` lets a sibling on unless another one in flight, of the same
keys, is elsewhere: `NOT EXISTS (… WHERE o.@pc <> k AND o.key IS NOT DISTINCT FROM key)`.

### Targets

| `FlummiTarget` | the query | the round |
|---|---|---|
| `Trampoline` | `WITH RECURSIVE … USING TRAMPOLINE` | the engine's |
| `MutuallyRecursive` | `WITH MUTUALLY RECURSIVE`, Materialize's, on the nested circuit | a column `@round` where siblings notice one another, for the relation holds the rows of all rounds |
| `WorkingTable` | `WITH RECURSIVE … UNION ALL` as DuckDB and PostgreSQL run it | the working table's |

The rounds are the same text in all three but for what they read. The last is not for DbspNet, where a recursive CTE is a set: it
is what the tests ask DuckDB. The column names (`@pc`, `@next`, `@siblings`, …) are none a program can write.

## Differences from the authors' compiler

As of Flummi 0.2.8:

1. **SYNC BY and NULL.** Here a NULL is a key like any other, as it is to GROUP BY and so to GATHER BY. There a sibling with a
   NULL key waits for nobody.
2. **SYNC in a program without a loop** works here; there the SQL does not bind.
3. The number of rounds a program takes can differ where nobody can notice (the pieces above).

## Measurements

`DbspNet.Benchmarks trampoline 20000 f-climb linear` and so on, Release, net10.0, one worker; a program each as a
trampoline and as mutual recursion on the nested circuit, the median of three processes. First step over 20,000 rows, then one changed
row:

| program | target | first step | one changed row | held |
|---|---|---|---|---|
| `f-collatz`: each number's steps to 1 | trampoline, runs | 45 ms | 13 µs | the results |
| | mutual recursion | 3,484 ms | 404 µs | |
| `f-climb`: each node to its root, a FORK over the parents | trampoline, linear | 305 ms | 82 µs | 39 MB |
| | mutual recursion | 525 ms | 2,701 µs | 45 MB |
| `f-let`: the same climb, the parent by `LET at = (SELECT …)` | trampoline, linear | 265 ms | 72 µs | 51 MB |
| | mutual recursion | 599 ms | 4,744 µs | 77 MB |
| `f-gather`: siblings that meet at a node are added up | trampoline, rounds | 197 ms | 170 µs | 47 MB |
| | mutual recursion | 303 ms | 251 µs | 56 MB |

Much the same loops written as trampolines by hand (`collatz`, `climb`) take 42 ms and 187 ms. How much the mutual
recursion loses depends on how many rows are in flight and for how many rounds; where siblings meet and become one in
every round, as in the last program, it loses least. It is not the round column that makes it so there: `f-collatz` and
`f-climb` with such a column added take as long as without.

## Testing

- `FlummiDuckDbTests`: thirteen programs, one for each kind of thing the language has, and programs written at random, over
  random steps of the tables they read. After every step the result is what DuckDB 2.0.1 gives for the program as a
  `WorkingTable` query. Each program runs in seven ways: as a trampoline (as it is; optimized with ticks of two rows and
  bursts of three rounds; without runs over spines; on the nested circuit; on three workers) and as mutual recursion.
  Four more fork over a recursion, which runs on worker 0. Where it reads the sibling that forks it is a loop in a loop, which the
  trampoline runs and the nested circuit, and so mutual recursion, does not.
- `FlummiByDefinition`: all of the above are queries of this one compiler, and a mistake in it would be in all of them. So
  the last step's result of every program, the random ones too, is compared with an interpreter as well. It takes the
  siblings of a round from statement to statement as the language says, and shares only the parser.
- `FlummiCompilerTests`: errors and their places, names, types, dialects, pieces.
- Against the authors' compiler, by hand and not in the repository: 1,200 random programs, both compilers' SQL on DuckDB
  2.0.1. No difference but 1 and 2 above; the few programs that took too long in both are not compared.

## Not done

- A statement for it in DbspNet's own SQL. `Compile` gives a query, and `CREATE VIEW v AS` before it makes the view.
- Straight pieces joined: a piece that only one other leads to could be done in the same round.
