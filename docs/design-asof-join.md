# ASOF JOIN: DuckDB's semantics, maintained incrementally

Status: **built** (2026-12-22) on the branch `asof-join`. Decided with the user on 2026-12-21:
- INNER and LEFT ASOF joins are built. RIGHT and FULL ASOF are refused by name and left for later. SEMI and ANTI ASOF
  are out, because DbspNet has no SEMI or ANTI join.
- Feldera's spelling is a second syntax for DuckDB's semantics, in every dialect.
- Ties go to the greatest right row in DbspNet's row order.
- Bounded state under LATENESS is a later step.

Reviewed on 2026-12-22. Fixed after it: the monotone columns under LATENESS, MATCH_CONDITION with USING, a written-out
IS NOT DISTINCT FROM read as a key, the cost of a block of right rows and of a residual, the state per key, and USING's
right copies; the alias change and the known differences below are recorded.

The semantics were probed on DuckDB 2.0.1 (its CLI) and read in its source (`plan_joinref.cpp`, `bind_joinref.cpp`,
`plan_asof_join.cpp`, `physical_asof_join.cpp`, the PEG grammar). Feldera's operator (`asof_join.rs`,
`CalciteToDBSPCompiler.visitAsofJoin`, `LowerAsof`) and OpenIVM's limits were read for comparison.

## DuckDB 2.0.1's semantics

DuckDB's grammar is `Asof? JoinType? 'JOIN' TableRef (ON | USING)`, where the join type is FULL, LEFT, RIGHT, SEMI,
ANTI or INNER. DuckDB plans an ASOF join in one of two ways:
- **The loop join.** Used when ON has a predicate other than the keys and the inequality, or when the left side is
  estimated under `asof_loop_join_threshold` (64 rows). It is an NLJ followed by `GROUP BY row_number` with
  `arg_max_null` per right column.
- **The sort join (`PhysicalAsOfJoin`).** It partitions by the keys and sorts by time, ascending for `>` and `>=` and
  descending for `<` and `<=`, with NULLS LAST. It then takes the last right row that satisfies the inequality.

| Case | DuckDB 2.0.1 |
|---|---|
| `>=`, `>`, `<=`, `<` | the best right time is the greatest `r.t ≤ l.t`, the greatest `r.t < l.t`, the least `r.t ≥ l.t` or the least `r.t > l.t`; at most one output row per left row |
| `r.t <= l.t` | flipped to `l.t >= r.t` |
| `ASOF LEFT JOIN` | a left row without a match is padded with NULLs |
| `ASOF RIGHT` / `FULL JOIN` | supported: a right row that no left row chose is padded on the left. With an extra predicate in ON: `Unsupported ASOF JOIN type (RIGHT) with arbitrary predicate` |
| `ASOF SEMI` / `ANTI JOIN` | supported, planned as a plain semi or anti join with the inequality |
| spelling | `ASOF [INNER\|LEFT\|RIGHT\|FULL\|SEMI\|ANTI] [OUTER] JOIN`. These are syntax errors: `LEFT ASOF JOIN`, `MATCH_CONDITION`, `NATURAL ASOF`, `ASOF CROSS`, a missing ON. `asof` is a reserved word |
| `USING (k, t)` | every column but the last is an equality, the last is `>=`; the merged columns are merged as for a plain USING, in the left side's places |
| **several right rows at the best time** | exactly one is chosen, and **which one is unspecified**. The loop join takes the first it scans, the sort join the last in its sort order. Under threads, three runs of one tie-heavy query gave three different sums of the chosen values |
| identical right rows | counted once |
| identical left rows | each emitted, padded ones too |
| NULL time | never matches; a left row with one is padded under LEFT |
| NULL key with `=` | matches nothing, on either side |
| `l.k IS NOT DISTINCT FROM r.k` | a key on which NULL matches NULL; may be mixed with `=` keys |
| `<>`, `IS DISTINCT FROM`, `OR`, a function | not a key, but a predicate |
| ON conjunct of the right side alone | pushed down as a filter on the right (INNER and LEFT), so it filters the candidates |
| ON conjunct of the left side alone | INNER: pushed down to the left. LEFT: kept in the join; a left row failing it is padded |
| ON conjunct of both sides | **filter first, then pick the best**: with `r.v <> 'r4'`, a left row at 5 gets the right row at 2, not a padded row |
| constant conjunct | TRUE is dropped. FALSE gives nothing under INNER and pads every row under LEFT |
| errors | no inequality (only `=`, an `OR`, a left-only inequality, `5 >= r.t`, an inequality on outer columns): `Missing ASOF JOIN inequality`. Two inequalities, a `BETWEEN` included: `Multiple ASOF JOIN inequalities` |
| no key | the whole right side is one partition |
| expressions | a key or the inequality may compare an expression of each side (`l.k + 1 = r.k`, `l.t + 1 >= r.t`) |
| time types | any ordered type, compared in the common type: a DATE against a TIMESTAMP as TIMESTAMP, an INTEGER against a DOUBLE as DOUBLE. VARCHAR against INTEGER: `Cannot compare values of type VARCHAR and type INTEGER - an explicit cast is required`. An INTERVAL compares normalised (DbspNet's order differs, see below) |
| DOUBLE | DuckDB's order, as time and as key: `-inf < … < -0.0 = 0.0 < … < inf < NaN`, and NaN equals NaN |
| CTEs, derived tables, chains | like any table |
| recursive CTE | allowed, with the recursive table on either side |
| `ASOF JOIN LATERAL (…)` | accepted, but the result is not an ASOF join (one left row matched two rows): a DuckDB defect |
| errors inside conditions | a both-sides conjunct is evaluated on every candidate pair, so a division by zero raises even for a candidate below the match |

On random data whose right rows are unique per key and time (with exact duplicates and NULLs), DuckDB's ASOF equals
a LATERAL query (`ORDER BY r.t DESC LIMIT 1`). That holds for all four comparisons, INNER and LEFT, with and without
a both-sides predicate, on both of DuckDB's plans.

**Feldera** spells it `[LEFT] ASOF JOIN t MATCH_CONDITION(l.t >= r.t) ON …`, with these limits:
- only LEFT (`Currently only LEFT ASOF joins are supported.`);
- only `>=` (`Currently the only MATCH_CONDITION comparison supported by ASOF joins is 'leftCol >= rightCol'`);
- one column per side in the match condition;
- only equalities in ON.

Its output weight is `w_left × w_right`, so a duplicated right row duplicates the output, where DuckDB counts it once.
Its choice among tied rows is deterministic, the last in its trace order. Its incremental algorithm is the one here:
every left time in the left delta, plus, for each right time in the right delta, the left times in
`[t, next right time)`, recomputed from the delayed and the current traces. **OpenIVM** maintains an ASOF join only by
recomputing a partition (under a window) or a group (under an aggregate), and refreshes in full otherwise.

## What DbspNet does

### Spelling (`Parser.cs`, `JoinClause.Asof`, `JoinClause.MatchCondition`)

- DuckDB's `ASOF [INNER | LEFT [OUTER] | RIGHT [OUTER] | FULL [OUTER]] JOIN … ON | USING`.
- Feldera's `[LEFT] ASOF JOIN r MATCH_CONDITION(cond) ON …`. The MATCH_CONDITION is one more conjunct, and must be a
  `<`, `<=`, `>` or `>=` between an expression of each side. Calcite's grammar, which Feldera's parser extends, takes
  only ON after a MATCH_CONDITION (`[ <MATCH_CONDITION> … ] <ON> …` is one alternative of its join condition, USING
  another), so `MATCH_CONDITION(…) USING (…)` is a syntax error there. DbspNet refuses it by name, `MATCH_CONDITION
  takes an ON, not a USING`, rather than read the USING as DuckDB's, whose last column is an inequality of its own.
- `asof` and `match_condition` stay names everywhere else. Neither is taken as an implicit alias where it starts an
  ASOF join or a MATCH_CONDITION.
- `SEMI JOIN` and `ANTI JOIN`, with or without ASOF, are refused by name. `ASOF CROSS JOIN` and a MATCH_CONDITION
  without ASOF are syntax errors.
- **A change for implicit aliases.** Before ASOF joins, `FROM l semi JOIN r …` and `FROM l asof JOIN r …` read `semi`
  and `asof` as l's alias, in every dialect. Now the first is refused (`SEMI JOIN is not supported: … to name a table
  semi, write AS semi`) and the second is an ASOF join, as in DuckDB, which reserves `asof`. Nothing is misread
  silently: a reference to `asof.k` then fails with `unknown column 'asof.k': ASOF before JOIN starts an ASOF join; to
  name a table asof, write AS asof` (and `asof.*` likewise). With AS both are aliases as before.

### Plan (`AsofJoinPlan` in `LogicalPlan.cs`; `Resolver.Asof.cs`)

`AsofJoinPlan(Left, Right, JoinType, Keys, LeftTime, RightTime, TimeType, Comparison, LeftGate, Residual, Schema)`:
- `Keys` are `AsofKey(LeftIndex, RightIndex, KeyType, NullSafe)`.
- The times are column indices.
- `LeftGate` is a LEFT join's conjuncts of the left side alone. `Residual` is the conjuncts of both sides.
- The node is its own kind, not a `JoinPlan`, so no join rule matches it.

The resolver reads ON as DuckDB does:
- An equality of an expression of each side is a key.
- The parser's expansion of `IS NOT DISTINCT FROM`, `(a IS NULL AND b IS NULL) OR (a IS NOT NULL AND b IS NOT NULL
  AND a = b)`, is a NullSafe key (`TryMatchNotDistinct`) when its equality compares the operands its NULL tests test,
  in either order and perhaps under the cast that compares them. Written out with another equality, as in
  `(l.k IS NULL AND r.k IS NULL) OR (l.k IS NOT NULL AND r.k IS NOT NULL AND l.id = r.v)`, it is an ordinary
  conjunct, a residual.
- The single `<`, `<=`, `>` or `>=` of an expression of each side is the inequality.
- A conjunct of the right side alone filters the right.
- A conjunct of the left side alone, or a constant, filters the left under INNER and becomes the gate under LEFT.
- Anything else is the residual.

The keys and the times are hoisted to columns of their common type on each side (`HoistKeySide`, as `BuildJoin` does)
and stripped above. Refusals, with DuckDB's text where DuckDB has one:
- `Missing ASOF JOIN inequality`;
- `Multiple ASOF JOIN inequalities`;
- `ASOF RIGHT JOIN is not supported: DbspNet maintains INNER and LEFT ASOF joins`, and the same for FULL;
- `MATCH_CONDITION must compare an expression of each side with <, <=, > or >=`;
- `an ASOF join of UNNEST is not supported`;
- `a correlated subquery that reads an outer column below an ASOF join is not supported` (a correlation above the
  join decorrelates as usual);
- in a recursive body, `an ASOF join is not supported where it reads the recursion (in the recursive body of 'w')`.
  An ASOF join of relations the loop does not read enters it as an import.

In a trampoline's branch (design-trampoline.md) either side may read the rows in flight: the round is one more key.

`USING (k1, …, t)` is ON with `=` on each column but the last and `>=` on the last, merged by the shared
`ProjectUsing`: `*` and an unqualified `t` give the left copy. The right copies stay in their places under a hidden
name (`Schema.HiddenUsingName`), so `r.t` is the matched right row's time and `r.*` gives the right side's columns,
copies included, as in DuckDB, in every dialect. A plain join's USING still drops them (see the differences below).

The other plan walkers:
- The optimizer treats the node as a barrier on both sides.
- Column liveness keeps both sides whole: the right rows break ties, so narrowing the right side would change the
  pick. The left side could be narrowed, but is not yet.
- CSE interns the children but never shares the node.
- Weight positivity is the left side's.
- Monotonicity (LATENESS, `MonotonicityAnalyzer.ComputeAsofJoin`). The output changes where a left row changes, at
  its values, and where a right row turns present or absent: then the left rows whose match it was or becomes are
  emitted again, however old. So a column is monotone only where both kinds of change keep it above a frontier:
  - a key that is not NullSafe, monotone on both sides: with the union of both sides' sources, as a plain INNER
    join's key; under LEFT only the left copy, since the right one is NULL in a padded row;
  - the left time under `>=` and `>`, both times monotone: with the union of both times' sources, since a right row at
    s re-emits only left rows at or after s. Under `<=` and `<` a right row re-emits left rows before it;
  - nothing else, the right time included: a new left row matches an old right row.

  The first version passed the left columns through, so a right row at 1 that re-matched a left row at 1 after the
  left frontier had passed 98 was dropped by a GROUP BY downstream (review of 2026-12-22).
- The cardinality estimate is the left side's.
- The batch oracle (`BatchPlanEvaluator.BatchAsofJoin`) states the definition directly.

### Lowering (`PlanToCircuit.Asof.cs`, `TypedPlanCompiler.Asof.cs`)

**Structural path.**
- A left row with a NULL time, a NULL in a key that is not NullSafe, or a gate that is not TRUE goes around the
  operator. It is padded under LEFT and dropped under INNER, without state.
- A right row with a NULL time or a NULL non-NullSafe key is dropped.
- Both sides are indexed by the key. In parallel each side is exchanged by the key, or gathered onto worker 0 when
  there is no key; snapshot files are placed the same way.
- Ties are broken by `StructuralRowComparer`.

**Typed path.** The same operator on emitted rows, with ties broken by the rows' own `CompareTo`, which is the same
order. It falls back to the structural path where the structural compile would route rows around the operator: a
nullable key column or a gate.

### The operator (`AsofJoinOp`, `OrderedRun`)

**State.** Per key, each side's integrated rows sit in an `OrderedRun`: chunks of at most 512 entries, found by binary
search. They are ordered by (time in the direction D, row), where D is ascending for `>` and `>=` and descending for
`<` and `<=`. Times compare in SQL's order (`SqlValueOrder`), which is the order the expression compiler's `<` uses: NaN
is highest and `-0.0 = 0.0`.
- A left row's candidates are a prefix of the right run, and its match is the last present entry of that prefix: one
  floor lookup gives the best time and, among its rows, the greatest.
- A right row is present while its integrated weight is positive, and counts once.
- A left row's weight is its output's weight.
- Each left entry holds the match it was emitted with, so a retraction never recomputes it. A restore recomputes the
  matches, since they are derived.

**A tick, per touched key.**
1. Apply the right delta, recording the rows whose presence flipped: turned present or absent.
2. Each changed left row retracts its emitted output and is marked.
3. Re-match the left rows whose match can have changed.
   - Without a residual, for each flipped time s, the rows in `[s, N(s))`, or `(s, N(s)]` when strict, where N(s) is
     the next present right time after s in D. All of them take the last present right entry at or before s. The
     flipped times are taken in order, each once, and a walk starts where the last one stopped when that is further.
   - With a residual, each row at or after the first flipped entry: where its match M turned absent, it is matched
     again from its own time down; otherwise it takes the last row turned present between M and its own time that
     passes the residual, if there is one, and keeps M if not.
4. The marked rows are matched and emitted.

Why the range is enough, for `>=`: let s* be the greatest flipped time at or below a left time lt. If a present time
lies in `(s*, lt]`, the old and the new right runs agree there, so the best is unchanged. Otherwise lt lies in
`[s*, N(s*))`. The other comparisons are the mirror image.

Why one sweep is enough: for consecutive flipped times s < s', either s' lies at or past N(s), so R(s') starts after
every row of R(s), or s' lies inside R(s), before N(s). Then no right time in `(s, s']` is present, N(s') = N(s), and
R(s') is the tail of R(s), whose rows take what R(s)'s take. So no row needs a second visit, and each left row of the
key is passed at most once per tick. Walking each flipped time's range from its own start passed the rows of nested
ranges again and again: a block of consecutive right rows deleted in one tick was quadratic in the block.

Why the residual needs only the flipped rows: a left row's candidates are the present right rows of its prefix that
pass the residual with it, and M is the last of them. After the tick they are the old ones, less the rows turned
absent, plus the rows turned present that pass. Where M stayed present, every candidate turned absent lay before M and
every row M beat stays beaten, so the new match is M or a row turned present after M. Only where M itself turned
absent does the row scan the right run again.

**Cost.** In the table, L_k and R_k are the key's left and right row counts, and A is the number of left rows
re-matched.

| Change | Work | Output rows |
|---|---|---|
| a left row inserted, deleted or reweighted | O(log L_k), plus one floor lookup O(log R_k) for a row that needs a match | at most 2 |
| a right row reweighted without flipping presence | O(log R_k) | none |
| a right row whose presence flips | O(log R_k + log L_k + A), with A the left rows of its range; one lookup for the whole range | at most 2A |
| both sides appending in time | a new left row: one lookup, one output; a new right row past every left row: A = 0 | — |
| a backfill before every left row of a key | A = L_k: inherent, since every match changes | 2 L_k |
| with a residual | the flips walk the key's left rows after the first of them, each at two lookups among the flipped rows and one residual test per row turned present between its match and its time; a row whose match turned absent scans down until the residual holds | at most 2A |
| a block of B right rows flipping in one tick | O(B log B) to order them, a lookup per distinct time, and each left row of the ranges passed once | at most 2A |

Measured with the review's harnesses (Windows, Release, one key; the times vary by a factor of two between runs):
- 40,000 rows a side, a block of 20,000 consecutive right rows deleted in one step: 4.7 s before the sweep, 0.16 to
  0.2 s after; a block of 5,000: 0.39 s, then 0.07 s.
- 10,000 rows a side, `ON l.k = r.k AND l.t >= r.t AND l.a + r.b = -1` (a residual nothing passes): one right row
  inserted in the middle and deleted again, 3.3 s a step before, 2.5 ms after; one right row before every left row,
  3.8 s, then 3.4 ms. At 20,000 rows a side: 14.5 s and 1.7 ms a step.

**State size.** The state is managed. Where keys hold many rows, a structural row with 4 BIGINT columns costs about
220 bytes of state: about 64 bytes per left entry object (its row, time, weight, match and stamp), 24 bytes per right
slot, and the row objects themselves. That is roughly four times a block-held join trace. Each key costs about 420
bytes more: its dictionary entry and key, the `KeyState`, two `OrderedRun`s with their chunk and count arrays, and
each side's first chunk. Measured with one row a side per key (100,000 keys): 432 bytes per row structural and 330
typed, against 302 and 167 for an equi-join of the same rows. The first version held each run's chunks and counts in
two lists and started a chunk at four items: 580 and 514 bytes per row, some 700 bytes per key. A tick's scratch
lists (the rows that flipped, the left rows marked) are emptied after it, and one a burst grew past 1,024 entries is
released, so a large tick leaves no buffer behind. The state neither spills nor shrinks under LATENESS yet.

**Snapshots.**
- The two integrals are saved as indexed Z-set traces, `left.arrows` and `right.arrows`.
- `SchemaFingerprint` records the comparison, the join type, whether there is a residual and the tie rule beside the
  codecs.
- A parallel re-shard places both files by the key hash, or on worker 0 without a key.

## Differences from DuckDB

- **Ties.** DbspNet always picks the greatest right row in its row order. DuckDB's pick is arbitrary and varies
  between runs.
- **Errors in a both-sides conjunct.** DuckDB evaluates such a conjunct on every candidate pair, so a division by zero
  on a candidate below the match raises there. DbspNet evaluates it from the best candidate down and stops at the
  match, so it does not raise.
- **Not built:**
  - RIGHT, FULL, SEMI and ANTI ASOF;
  - an ASOF join that reads the recursion;
  - an ASOF join below a correlated subquery's outer columns;
  - DuckDB's `ASOF JOIN LATERAL`, which DbspNet refuses like any LATERAL.
- **-0.0 as text.** DbspNet's rows hold -0.0 and 0.0 as one value and write it `0.0` (docs/design-hugeint.md). This
  is not specific to ASOF; the tests compare times as `CAST(t + 0.0 AS VARCHAR)`.
- **Feldera's weight product is not followed.** A duplicated right row counts once, as in DuckDB.
- **Keys of different kinds.** DuckDB casts implicitly where a key compares an INTEGER with a VARCHAR; DbspNet refuses
  such a comparison, in any join, not only in an ASOF join.
- **`ASOF JOIN UNNEST(…)`** on the right is refused (`an ASOF join of UNNEST is not supported`); DuckDB runs it.
- **INTERVAL times.** DbspNet orders intervals by (months, micros); DuckDB compares them normalised (a month as 30
  days), so `INTERVAL 1 MONTH` and `INTERVAL 30 DAYS` are one time to DuckDB and two to DbspNet, and the match of a left
  row can differ.
- **A plain join's USING.** `r.k` of a plain `JOIN … USING (k)` is still `unknown column 'r.k'`, and `r.*` leaves the
  USING columns out, where DuckDB and PostgreSQL read the right copy. Under FULL, `l.*` gives the merged COALESCE
  where DuckDB gives the left copy, NULL in a row only the right side has. Giving plain joins the ASOF join's hidden
  copies would change `r.*` in every dialect and leave FULL's `l.*` to fix as well: that is its own change.

## Tests

| Test | What it checks | Time (Windows, Release) |
|---|---|---|
| `AsofJoinOpTests` | hand cases (ties and deleting the winner, backfills, each comparison, duplicates, NULL times, the residual, both sides in one tick, a key across chunks, blocks of right rows turned absent and present in one tick in a scrambled order), then every comparison × INNER/LEFT × residual against a recomputation after every tick of random histories; the work a block takes (time comparisons) and a residual takes (residual tests); `OrderedRunTests` against a sorted list | < 1 s |
| `AsofJoinTests` | DuckDB's rows for its probe data in every spelling, the plan the resolver builds, each refusal and its text, `asof` as a name and the alias hints, recursion and correlated subqueries; USING's right copies (`r.t`, `r.*`, GROUP BY) in the DuckDB, default and Feldera dialects; a written-out IS NOT DISTINCT FROM; LATENESS below a GROUP BY (the review's lat2) | < 1 s |
| `MonotonicityAnalyzerTests` | the ASOF join's monotone columns: the keys, the left time under `>=` and `>` only and with both times' sources, nothing else | < 1 s |
| `AsofJoinDuckDbTests` | after every step of random multiset histories with ties, duplicates and NULLs, DuckDB 2.0.1's rows on every path: as written, structural, spine, optimized, typed rows, parallel structural and parallel typed (W=2), program, parallel program, and the batch oracle. Each covers the four comparisons × INNER/LEFT over INTEGER, DOUBLE (NaN, -0.0, ±inf), DATE against TIMESTAMP, two DECIMALs and VARCHAR, with keys (nullable, NOT NULL, null-safe), without a key, with a residual and with one-side conjuncts. The tie-insensitive columns must equal DuckDB's ASOF; the whole rows must equal DuckDB's LATERAL statement of DbspNet's tie rule. Also USING, Feldera's spelling, expressions, an aggregate over the join, a chain over a CTE, and a join on the join's output | about 40 s |
| `RandomQueryPbtTests` | one more template: an ASOF join, either kind, any comparison, keyed or not, over the nullable table | — |
| `PersistenceConformanceTests` | `asof_left` (keyless) and `asof_inner` (keyed) in the flat, spine and blocks families | < 1 s |
| `ParallelReshardTests` | a keyed and a keyless ASOF join, re-sharded 2→3 and 3→2 | within the existing run |

Mutants (`tests/mutants/core.toml`, `tests/mutants/sql.toml`) undo the semantic rules one at a time:
- the tie order, strictness, the range end, presence, the stored match, the marked rows, the restored matches and a
  NULL left time's padding;
- the sweep over the flipped times (their order, a walk that goes back), the residual's re-match of a row whose
  match turned absent, its strictness and its order among the rows turned present;
- the resolver's LEFT gate, the operand flip, USING's inequality and its right copies, IS NOT DISTINCT FROM's
  operands, and MATCH_CONDITION with USING;
- the monotone columns under LATENESS (the right side's, the left time under `<=`, the left time's sources);
- the NullSafe keys of the lowering, and the residual of the pair.
