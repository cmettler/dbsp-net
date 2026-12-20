# HUGEINT: DuckDB's 128-bit integer

Status: **built** (2026-12-19). Decided with the user on 2026-12-19: Logicanet runs Logica's programs on
DbspNet under `SqlDialect.DuckDb`, and DuckDB sums integers into a HUGEINT where DbspNet summed them into a
BIGINT, which raised past 2^63. A loop that counts paths passes that easily. DbspNet now gives DuckDB
2.0.1's answer. Where it does not, the difference is listed below under "Differences from DuckDB".

## The type

- **Type.** `SqlHugeintType`, named `HUGEINT`, a signed 128-bit integer held as `System.Int128`. It is
  spelled `HUGEINT` or `INT128` in DDL, `CAST`, `::` and the column headers of `WITH MUTUALLY RECURSIVE`
  (contextual words, as `FLOAT` is), in every dialect.
- **Literals.** Under `SqlDialect.DuckDb` an integer literal past BIGINT is a HUGEINT, as in DuckDB:
  `9223372036854775807` is a BIGINT, `9223372036854775808` up to `170141183460469231731687303715884105727`
  is a HUGEINT. Minus signs before a literal belong to it, as in DuckDB, in any number and with parentheses
  between them, and the literal is typed by its signed value: `-9223372036854775808` and
  `-(-(-9223372036854775808))` are BIGINTs, `-(-9223372036854775808)` and `-9223372036854775809` HUGEINTs
  (not a BIGINT negation, which would overflow). A plus sign between them stops the folding, as DuckDB keeps
  it as an operator: `-(+9223372036854775808)` is the negation of a HUGEINT, a HUGEINT. Only values at the
  BIGINT range's ends change type that way; in the other dialects such a literal stays a `DECIMAL(38, 0)`, as
  before, and one of 39 digits is an error. A literal past 2^127 − 1 is an error in every dialect (DuckDB's
  `UHUGEINT` and `BIGNUM` are not built).
- **Common types.** HUGEINT ranks between BIGINT and DECIMAL. With INTEGER, BIGINT or HUGEINT it gives
  HUGEINT; with `DECIMAL(p, s)` a `DECIMAL(38, s)` (`1::HUGEINT + 1::DECIMAL(10,2)` is `DECIMAL(38,2)`,
  `1::HUGEINT * 2.5` is `DECIMAL(38,1)`); with REAL a REAL; with DOUBLE a DOUBLE. Comparisons, `CASE`,
  `COALESCE`, `GREATEST`/`LEAST`, `IN` lists, `UNION` columns and list elements unify the same way
  (`list_value(1::HUGEINT, 2::BIGINT)` is `HUGEINT[]`). A BIGINT widens to a HUGEINT without an error, so a
  `WITH MUTUALLY RECURSIVE` binding declared HUGEINT takes a BIGINT body.

## Arithmetic and functions

`HugeintRuntime` holds every operation; `Int128`'s own operators wrap, so none is used directly.

- `+`, `-`, `*` and unary `-` give a HUGEINT and raise an `OverflowException` with DuckDB's message
  (`Overflow in addition of INT128 (… + 1)!`, `Overflow in negation of numeric value!`).
- Division, as DbspNet's BIGINT divides in each dialect (`SqlDialect`'s remarks; DuckDB's under
  `SqlDialect.DuckDb` since 2026-12-20):
  - under `SqlDialect.DuckDb`, `/` is DuckDB's DOUBLE division (a REAL one with a REAL), the HUGEINT read as a
    DOUBLE (`7 / 2` is 3.5); `//` and `%` give a HUGEINT, truncating toward zero (`-7 // 2` is -3, `-7 % 2` is
    -1); a zero divisor raises DuckDB's `Division by zero in expression (h // 0).`, `MIN // -1` DuckDB's
    `Overflow in division of MIN / -1`, and `MIN % -1` is 0;
  - in the other dialects `/` and `%` give a HUGEINT, truncating toward zero; a zero divisor is a
    `DivideByZeroException`, `MIN / -1` and `MIN % -1` an `OverflowException`, and `//` is refused.
  - `DIV_NULL`, Feldera's, divides as the other dialects do in every dialect, NULL where that raises.
- With a DECIMAL operand, as DuckDB types it:
  - `+`, `-` and `*` give a `DECIMAL(38, s)`: the HUGEINT is a `DECIMAL(38, 0)` and the decimal kernels
    compute, the result checked (so `MAX * 0.00` is `0.00`, and a result past 38 digits raises);
  - `/` gives a DOUBLE, both operands read as DOUBLEs (in every dialect), as does `//` under
    `SqlDialect.DuckDb`;
  - `%` gives a `DECIMAL(38, 0)` when the decimal's scale is 0, exact in every HUGEINT, 39 digits included
    (`MAX % CAST(7 AS DECIMAL(10,0))` is 1; `MIN % -1` is 0 here, as in DuckDB), and a DOUBLE otherwise
    (DuckDB's exact remainder would need 38 + s digits): `h % 2.5` is IEEE's remainder of the two DOUBLEs, so
    `99999999999999999999999999999999999999 % 2.5` is 0.5, the remainder of the nearest double. Under
    `SqlDialect.DuckDb` a zero divisor of either raises DuckDB's error, as DuckDB's DECIMAL remainder does; in the
    other dialects the DOUBLE's is NaN.
- A HUGEINT scales an INTERVAL (`INTERVAL '1' DAY * SUM(i)`), as a BIGINT does: read as a DOUBLE, the result
  range-checked.
- `ABS` (an overflow at the least value, DuckDB's message), `SIGN`, `FLOOR`, `CEIL`, `ROUND` keep the type,
  as for BIGINT. `POWER`, `SQRT`, `LN`, `EXP`, `LOG` and the trigonometric functions read it as a DOUBLE.
  `NULLIF`, `GREATEST`, `LEAST`, `COALESCE` and `IN` compare it.
- `printf` formats it as fmt formats DuckDB's 128-bit integers: `%d`, `%i`, `%u`, `%x`, `%X`, `%o`, `%b`,
  `%c`; an unsigned type writes a negative value's 128-bit two's complement; `%s` of it is DuckDB's error.
  The length modifiers convert it as fmt does in DuckDB: `hh` and `h` narrow it to 8 and 16 bits; `ll`, `j`,
  `z` and `t` narrow a signed type (`d`, `i`) to 64 bits and leave an unsigned one 128 (`%lld` of 2^64 is 0,
  `%llu` of it 18446744073709551616); `L` converts nothing, so an unsigned type writes a negative value with
  its sign (`%Lx` of -1 is `-1`, for a BIGINT too, as in DuckDB). DbspNet reads `l` as `ll`, a 64-bit
  `long`, as DuckDB on Linux and macOS does (and as it has for BIGINT); DuckDB on Windows, whose `long` is 32
  bits, narrows `%ld` and `%lu` to 32 bits.

## Casts and text

- **To INTEGER, BIGINT, SMALLINT, TINYINT:** range-checked, DuckDB's message (`Type INT128 with value … can't
  be cast because the value is out of range for the destination type INT64`).
- **From DOUBLE and REAL:** rounded half to even (`2.5` is 2, `3.5` is 4, `-2.5` is -2, as DuckDB does for
  BIGINT too) and range-checked; NaN and the infinities are out of range. The value is the double's own:
  `1e30` is `1000000000000000019884624838656`.
- **From DECIMAL:** rounded half away from zero (`2.5` is 3, `-2.5` is -3); every `DECIMAL(38, s)` fits.
- **To DOUBLE and REAL:** the nearest value, ties to even, rounded once (a REAL is not made through a
  DOUBLE, which would round twice), as DuckDB's. **To DECIMAL(p, s):** range-checked.
- **BOOLEAN:** 1 and 0 each way, as for BIGINT.
- **Text:** a HUGEINT's text is its decimal digits, in every dialect. Text is read as BIGINT's is read in
  the dialect: under `DuckDb` and `Default` a number with a fraction or an exponent, rounded half away from
  zero (`'12.5'` is 13, `'1e3'` is 1000, whitespace around it allowed), under `Feldera` a sign and digits
  only; past the range an `OverflowException`, anything else a `FormatException`.
- `TRY_CAST` makes each of these errors NULL.

## Aggregates

- **SUM.** Under `SqlDialect.DuckDb`, `SUM` of an INTEGER, BIGINT or HUGEINT is a HUGEINT (the sum of two
  BIGINT maxima is 18446744073709551614). In `Default` and `Feldera`, `SUM` of an INTEGER or BIGINT stays a
  BIGINT, as before, and `SUM` of a HUGEINT is a HUGEINT. A HUGEINT sum adds each value times its row's
  weight exactly, in `Int256` (`HugeintSum`), and checks only the result: it raises
  `Overflow in HUGEINT addition` iff the true total is past the HUGEINT range, whatever order the rows
  come in, tick by tick or worker by worker. This is the rule BIGINT's sum follows
  (docs/design-data-errors.md); DuckDB's running sum raises as soon as a partial sum leaves the range. A
  window `SUM` follows the same rule.
- **AVG** of a HUGEINT is a DOUBLE in every dialect: the exact sum, which must fit a HUGEINT as DuckDB's
  must, divided once by the count. (Feldera's integer AVG has no HUGEINT to follow.)
- **STDDEV and VARIANCE** read the values as DOUBLEs, as for BIGINT.
- **MIN, MAX, COUNT, COUNT(DISTINCT), APPROX_COUNT_DISTINCT, APPROX_PERCENTILE, ARG_MIN, ARG_MAX, LIST,
  ARRAY_AGG, ANY_VALUE** take HUGEINT values, also over windows and in loops.

## Compile paths

- **Structural, spine, optimized, batch oracle, parallel.** Every one compiles HUGEINT, through the shared
  expression compiler and aggregators.
- **Typed path.** It has no HUGEINT: `TypedExpressionCompiler` refuses any expression of that type, and
  `TypedRowEmitter` any `Int128` column, so a plan with a HUGEINT anywhere falls back to the structural
  path, as plans with STRUCT and LIST columns do.
- **Loops.** The nested circuit's aggregates are the structural ones, so `WITH RECURSIVE` and
  `WITH MUTUALLY RECURSIVE` sum into a HUGEINT as a plain query does.

## Hashing, order and boundaries

- **Row hash.** `StructuralRowHash.Cell(Int128)` seeds a value by both halves, content-based and the same in
  every process (`Int128.GetHashCode` is seeded per process): the low half, and the high half less the low
  half's sign extension, multiplied. A value that fits a long, whose high half is that extension, so seeds as
  the long does, negative ones included.
- **Partition hash.** `StablePartitionHash` hashes a HUGEINT key by both halves (one that fits a long as
  the long does), so the parallel compile shards on it. The partition fingerprint is unchanged: no earlier
  snapshot holds a HUGEINT.
- **Order.** `Int128`'s own order, in `SqlValueOrder` and the spine's `StructuralRowComparer`.
- **Push.** An `object?[]` push takes an `Int128` in a HUGEINT column; any other CLR type is a wrong-type
  row error, as for every column. An `error_view` row writes it as a JSON number.
- **Arrow.** A HUGEINT is an Arrow `Decimal128(38, 0)`, as DuckDB exports it. An export
  (`ToArrowDelta`, `ToArrowView`, `ToArrowChangelog`, `ToArrowChanges`, and so the connectors' sinks)
  refuses a value past 38 digits with an `OverflowException`, as DuckDB does, inside a STRUCT or a LIST
  too. An input reads a `Decimal128`, `Decimal64` or `Decimal32` of scale 0, its mantissa the value; another
  scale is a batch error. A connector binds a HUGEINT column to a source decimal of scale 0.
- **Snapshots and logs.** The snapshot codecs, the nested circuit's codecs and the WAL write the same Arrow
  column without the check, so all 128 bits survive, 39 digits included.
- **Block storage.** HUGEINT has no block encoding (`CellKind`): a trace with a HUGEINT column stays
  managed, as one with a STRUCT or LIST column does.

## Differences from DuckDB

- A `SUM` or `AVG` past the range raises iff the true total is past it; DuckDB raises when its running sum
  leaves the range, which can happen when the total fits (`MAX + 1 - 5`).
- Outside `SqlDialect.DuckDb`, `/` of two integers is the integer quotient, as DbspNet's BIGINT `/` is there, and
  `MIN % -1` of two HUGEINTs raises, as BIGINT's does; DuckDB's `/` gives a DOUBLE, its `//` is that quotient, and
  its `MIN % -1` is 0. Under `SqlDialect.DuckDb` all three are DuckDB's since 2026-12-20 (`SqlDialect`'s remarks).
- `SIGN` keeps the argument's type (DuckDB's is a TINYINT); `FLOOR` and `CEIL` keep it (DuckDB's are
  DOUBLEs); `ROUND(x, n)` of an integer returns `x`, also for a negative `n` (DuckDB rounds to tens,
  hundreds). These are BIGINT's rules in DbspNet.
- `||` and `CONCAT` take VARCHAR operands only, as for BIGINT (DuckDB casts a number to text).
- A list index, `range`, `substring`, `split_part` and a `LATENESS` column take no HUGEINT, as DuckDB takes
  none in the first four. A list slice's bound may be one: it is cast to BIGINT, range-checked, as DuckDB
  casts it.
- An ordered window aggregate may be keyed by a HUGEINT (a SUM of integers under the DuckDB dialect), with
  every frame DbspNet has (running, `n PRECEDING`, `CURRENT ROW`): it orders by the key's value, but its frame
  arithmetic runs in BIGINT, so a key value past BIGINT is an `OverflowException` (a data error), where
  DuckDB answers. A `PRECEDING` offset must be within BIGINT.
- Outside `SqlDialect.DuckDb`, `%` by a zero DECIMAL of scale above 0 (read as a DOUBLE) is NaN, as DbspNet's DOUBLE
  `%` is (IEEE); DuckDB raises, as DbspNet does under `SqlDialect.DuckDb` since 2026-12-20. (`%` by a DOUBLE zero is
  NaN in both.)
- Inherited from BIGINT and DECIMAL, not changed here: DbspNet types a decimal literal `DECIMAL(38, s)`, and
  a decimal result whose precision passes 38 keeps 6 digits of scale (SQL Server's rule), so a literal of
  more than 6 decimals loses digits: `3::HUGEINT * 0.1234567` is `0.370370` (`DECIMAL(38,6)`) where DuckDB
  gives `0.3703701` (`DECIMAL(38,7)`), and a BIGINT's product the same. The text reader takes no `0x10` or
  `1_000`, which DuckDB reads (BIGINT's reader neither).
- No literal is a `UHUGEINT` or a `BIGNUM`, and `-170141183460469231731687303715884105728` cannot be
  written as a literal (its digits are past the range); `-170141183460469231731687303715884105727 - 1` can.

## Tests

- `Sql/HugeintTests`: the type and its spellings, literals and folded negations in each dialect, the common
  types, arithmetic and its errors, a HUGEINT with a DECIMAL, every cast with its rounding and errors, text
  in each dialect, the functions, `printf` and its length modifiers, the aggregates' types and values in
  each dialect, a sum that depends only on the total, a window ordered by a HUGEINT, an interval scaled by
  one, list slices, row and partition hashes, a parallel program keyed by a HUGEINT, a push, and a loop
  whose sum passes 2^63; every value computed on five engines (typed-first, structural, spine, optimized,
  batch oracle), which must agree.
- `EndToEnd/HugeintDuckDbTests`: seventeen queries against DuckDB 2.0.1 after every step of random
  histories, values near ±2^31, ±2^63 and ±2^127, on four compile paths, each column's type checked
  against DuckDB's `DESCRIBE`; a step DuckDB refuses with an overflow must be refused by every path.
- `EndToEnd/RecursionAgainstIteratedDuckDbTests`: walk counts past 2^63 and BIGINT sums into a HUGEINT, in
  rounds, under the DuckDB dialect.
- `Arrow/HugeintArrowTests`, `Persistence/HugeintSnapshotTests`: the Arrow mapping, the export check, the
  input of a decimal of scale 0, a connector binding, IPC, and a circuit restored midway continuing as the
  uninterrupted one.
- Mutants: the `hugeint-*` entries of `tests/mutants/sql.toml` and `tests/mutants/core.toml`.
