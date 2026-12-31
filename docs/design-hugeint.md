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
  must, divided once by the count, in a double, as DuckDB divides on Windows ("AVG's last bit across platforms",
  below). (Feldera's integer AVG has no HUGEINT to follow.)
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

## DuckDB's hash (2026-12-20)

`hash(value, …)` is DuckDB 2.0.1's, bit for bit (`Expressions/DuckDbHash.cs`, from DuckDB's `src/common/types/hash.cpp`,
`src/common/vector_operations/vector_hash.cpp` and `DataChunk::Hash`). Logica's `Fingerprint` and `NaturalHash`, and
the `UniformHash` and `NormalHash` built on them, are `hash` of a value's text.

- **The result is a HUGEINT.** DuckDB's is a UBIGINT, which DbspNet does not have. A HUGEINT holds the same unsigned
  value, 0 to 2^64 - 1, so integer division, modulo, comparison and the text of it are DuckDB's. Logicanet prints
  `NaturalHash(x)` for DbspNet as `CAST(hash(cast(x as string)) // cast(2 as ubigint) AS BIGINT)`, and DbspNet gives
  DuckDB's value for it. A BIGINT with the same bits would be negative for half of the values, so `// 2` and `% n`
  would be wrong for them; a DECIMAL would divide as a DECIMAL. The result is never NULL.
- **Per type**, as DuckDB's physical type decides. An integer of 32 bits or fewer (INTEGER, and so SMALLINT and
  TINYINT, which DbspNet holds as INTEGER; BOOLEAN; a DATE's days) is `MurmurHash64` of its bits as an unsigned 32-bit
  integer; a BIGINT, a TIME and a TIMESTAMP (microseconds) of their 64 bits; a HUGEINT the hash of its low half XOR the
  hash of its high half. A negative INTEGER and the same BIGINT hash apart. A REAL or DOUBLE hashes by its bits, -0.0 as
  0.0 and every NaN as C++'s quiet NaN (`0x7FC00000`, `0x7FF8000000000000`; .NET's NaN constants have the sign bit
  set). A DECIMAL hashes its unscaled value in its storage width: 16 or 32 bits up to precision 9, 64 bits up to 18,
  else 128. A VARCHAR hashes its UTF-8 bytes, eight at a time. An INTERVAL is normalized (microseconds carried into
  days, days into months of 30, the remainders not negative), and the hashes of its days, months and microseconds are
  XORed. NULL is `0xbf58476d1ce4e5b9`.
- **Nested values.** A STRUCT is its first field's hash with each other field combined in (DuckDB's
  `CombineHashScalar`); a NULL struct hashes as one whose fields are NULL. A LIST is its first element's hash with
  each other element combined in; an empty or NULL list is the NULL hash.
- **Several arguments.** The first one's hash, each other one combined in. A STRUCT argument adds its fields one by
  one, a LIST its elements, and an empty or NULL list adds nothing: `hash(1, {'a': 2, 'b': 3})`, `hash(1, [2, 3])` and
  `hash(1, 2, 3)` are equal.
- **`ubigint` and `string`.** Logica's SQL casts to them. `UBIGINT` (and `UINT64`) is a HUGEINT, and a CAST to it is
  range-checked to 0 to 2^64 - 1 with DuckDB's message (`Type INT32 with value -1 can't be cast because the value is
  out of range for the destination type UINT64`; of a DECIMAL `Failed to cast decimal value -2 to type UINT64`), on
  both compile paths; `TRY_CAST` gives NULL. `STRING` is VARCHAR.
- `hash` compiles on the structural path only: a query that calls it falls back from the typed path.

## Types and values that hash shows (2026-12-21)

A hash is bit for bit DuckDB's for a value of DuckDB's type, so a function whose type or value differs from DuckDB's
shows in `hash` of it, and in Logica's `Fingerprint` of its text. A review of 964d651 found these, older than it;
under `SqlDialect.DuckDb` they are now DuckDB's (`EndToEnd/DuckDbTypesDuckDbTests`, every compile path against DuckDB
2.0.1, types by `DESCRIBE`):

- **DATE arithmetic.** `DATE - DATE` is the BIGINT number of days (`DATE '2024-01-01' - DATE '2024-01-05'` is -4;
  INTERVAL DAY before); `DATE ± INTEGER` the DATE that many days on (refused before); `DATE ± INTERVAL` a TIMESTAMP,
  which keeps the interval's hours (a DATE before, which dropped them: `DATE '2024-01-01' + INTERVAL '1' HOUR` gave
  the DATE).
- **DECIMAL without precision** (`CAST(x AS DECIMAL)`, `NUMERIC`, a column so declared) is DuckDB's `DECIMAL(18,3)`;
  it was `DECIMAL(38,0)`, which rounded -1.25 to -1.
- **Integer results.** `length`, `len` (of a string), `strpos` and `position` are BIGINTs (INTEGERs before);
  `list_position`, `list_indexof`, `array_position` and `array_indexof` INTEGERs (BIGINTs before). `len` of a list,
  `array_length`, `list_unique`, `date_diff` and `EXTRACT` were DuckDB's already (`list_unique` a BIGINT for DuckDB's
  UBIGINT). `instr`, `strlen`, `char_length` and `character_length` came with the review of d16a480 (below); DbspNet
  has no `bit_length`, `unicode`, `year`, `trunc` and the like.
- **ROUND, FLOOR, CEIL, SIGN** (DuckDB's `numeric.cpp`). Of a `DECIMAL(w, s)`: `FLOOR`, `CEIL` and `ROUND(x)` are a
  `DECIMAL(w, 0)`; `ROUND(x, n)` keeps the type for n at or past s, is a `DECIMAL(w, n)` for n from 0 below s, and a
  `DECIMAL(w, 0)` for a negative n, one digit wider where s is 0 and n reaches no further than w digits (the value
  may carry into a new digit there), 0 where it reaches past the w - s digits before the point; n must be a constant,
  as DuckDB requires. Before, each kept the argument's type, so `ROUND(999.99)` overflowed its `DECIMAL(5,2)`. Of an
  integer: `FLOOR` and `CEIL` are DOUBLEs, as DuckDB has them only of floating-point numbers and DECIMALs;
  `ROUND(x, n)` rounds to tens, hundreds for a negative n, half away from zero (`ROUND(15, -1)` is 20; before, `x`),
  raising DuckDB's `Overflow in ROUND of integer` past the type. `SIGN` is DuckDB's TINYINT, which DbspNet holds as
  an INTEGER, NaN 0 (the argument's type before, NaN NaN).
- **EXTRACT(SECOND …)** is DuckDB's BIGINT of whole seconds (a DOUBLE with the fraction before: 1.5 for DuckDB's 1).
- **The common type of two DECIMALs**, for a comparison, a CASE, a UNION, COALESCE and the like, has room for either:
  the larger scale and the wider whole part (`TypeInference.CombineDecimal`, DuckDB's `CombineEqualDecimal` and its
  comparison type), 38 digits at most. It took the larger precision and the larger scale, so 817.74, a
  `DECIMAL(5,2)`, overflowed the `DECIMAL(5,3)` that `m > CAST(0 AS DECIMAL(4,3))` cast it to; in every dialect.
  Under `SqlDialect.DuckDb` an integer counts as DuckDB counts it (INTEGER 10 digits, BIGINT 19, HUGEINT 38), so
  `COALESCE(m, i)` of a `DECIMAL(5,2)` and an INTEGER is a `DECIMAL(12,2)`; the other dialects count 38.
- **DuckDB's common type of values** (2026-12-21, from the reviews of 55fc1c3 and d16a480): under `SqlDialect.DuckDb`
  a COALESCE, a CASE, GREATEST and LEAST, a list's elements, a UNION's (INTERSECT's, EXCEPT's) column and a VALUES
  column of DECIMALs take DuckDB's `LogicalType::MaxLogicalType`, its values read as DuckDB types them (a decimal
  literal by its digits, `Resolver.DuckDbCommonType`): the most digits before the point and the largest scale, and
  where the two need more than 38 digits, 38 with the scale cut (`CombineEqualDecimal`), the values cast to it,
  rounded half away from zero as DuckDB's cast rounds. `COALESCE(f, g)` of a `DECIMAL(20,10)` and a `DECIMAL(30,1)` is
  a `DECIMAL(38,9)` (1.1234567896 becomes 1.123456790, so `COALESCE(f, g) * 2` is 2.246913580 and `COALESCE(f, g) - f`
  0.0000000004, as DuckDB's); `COALESCE(z, 0.5)` and `SELECT z … UNION ALL SELECT 0.5` of a `DECIMAL(38,0)` are a
  `DECIMAL(38,0)` and 1 (DbspNet kept the scale, gave 0.5, and failed with `The result does not fit NUMERIC(38,1).` for
  a 38-digit `z`); `COALESCE(SUM(y), 0.125)` of a `DECIMAL(10,2)` is a `DECIMAL(38,2)` and 0.13; `COALESCE(d, 0.5)` of a
  `DECIMAL(5,2)` is a `DECIMAL(5,2)` (a `DECIMAL(38,2)` before); `[0.5]` a `DECIMAL(2,1)[]`. NULLIF is its first
  argument's type, also as an operand of `+`, `-` and `*`. Where a value's DuckDB type cannot be told (a decimal literal
  inside something other than `+`, `-`, `*`, `%`, COALESCE, GREATEST, LEAST, NULLIF and CASE: a scalar subquery's, a
  view's or a CTE's column of one, a lambda's accumulator, a UNION branch that is a `*`, a DISTINCT or another set
  operation) DbspNet's type stays, which keeps every value's scale. The other dialects keep it in every case (SQL
  Server's rule). A state of such a type (a UNION's column in a view, a COALESCE grouped by) has another type than
  before, so a program's schema fingerprint changes and a snapshot written before is refused, as for any change of a
  type (docs/persistence.md). A comparison keeps the larger scale at 38 digits (DuckDB's `TryBindComparison`).
- **What DuckDB accepts** (the review of 55fc1c3, 2026-12-21), under `SqlDialect.DuckDb`, which DbspNet refused:
  `SUM`, `AVG`, `ABS` and a unary minus of an untyped NULL, a NULL of DuckDB's type (HUGEINT, DOUBLE, BIGINT,
  BIGINT); an untyped NULL in AND and OR (`x > 0 OR NULL`); the literals `.5` and `5.` (DuckDB's `DECIMAL(1,1)` and
  `DECIMAL(1,0)`, DbspNet's `DECIMAL(38, s)` as any decimal literal; not right after a name, a closing bracket or a
  quote, where the dot is a member access); a decimal literal of more than 38 digits, a DOUBLE as DuckDB types it (an
  integer literal past HUGEINT stays an error, as above); a TIMESTAMP's text of a date alone (its midnight) or with
  one-digit hours, minutes and seconds, white space around (`Timestamp.ParseDuckDb`); a DOUBLE's or REAL's text `inf`,
  `infinity` and `nan`, signed or not, in any case; NULLIF of LISTs and STRUCTs (in every dialect, compared as `=`
  compares them, a NULL inside equal to a NULL). The text of a division-by-zero error drops the integer operands
  DuckDB's `ArithmeticSimplificationRule` drops (`x // 1`, `x * 1`, `x + 0`, `x - 0`): `MOD(i // 1, z)` raises
  `Division by zero in expression mod(i, z).`, as DuckDB does. A COALESCE, CASE and the like take DuckDB's common type
  of DECIMALs (above).
- **From the review of d16a480** (2026-12-21), under `SqlDialect.DuckDb` (`Sql/DuckDbValuesTests`, and
  `EndToEnd/DuckDbTypesDuckDbTests` over random histories):
  - `TIMESTAMP - DATE` and `DATE - TIMESTAMP` are INTERVALs, the DATE cast to a TIMESTAMP at midnight as DuckDB's
    binder casts it (`(d + INTERVAL '1' DAY) - e` is `32 days`; refused since DATE + INTERVAL became a TIMESTAMP).
    `datediff` (and `date_diff`, its DuckDB name, now in every dialect) of a DATE and a TIMESTAMP casts the DATE the
    same way; its weeks are DuckDB's, whole weeks of days, `trunc(days / 7)` (`date_diff('week', DATE '2001-01-01',
    DATE '2000-12-31')` is 0), where DbspNet counted Monday crossings, as the other dialects still do.
  - `ROUND(x, n)`: n is DuckDB's INTEGER. DuckDB folds a constant expression before it binds the call, so for a
    DECIMAL `ROUND(x, 1 + 1)`, `ROUND(x, CAST(1 AS INTEGER))` and `ROUND(x, -2147483648)` take the folded n
    (`BuiltinScalarFunctions.DuckDbRoundDigits`; only a literal or a negated one before), and one that reads a column is
    DuckDB's `The "precision" argument in function "round" must be a constant expression`. A BIGINT, a HUGEINT or an
    integer literal past INTEGER matches no function: `No function matches the given name and argument types
    'round(INTEGER, INTEGER_LITERAL)'. You might need to add explicit type casts.` (DuckDB lists the candidates after
    it), where DbspNet cut a BIGINT to an INTEGER (`ROUND(k, 3000000000)` gave 0) and a DECIMAL's raised .NET's
    `OverflowException`. Of a DOUBLE or REAL, DuckDB's `RoundOperatorPrecision`: to a negative precision `x / 10^-n`
    rounded half away from zero times `10^-n`, else `x · 10^n` rounded and divided back, a product that lands on a half
    decided by its exact value (Dekker's product error), so `ROUND(2.675, 2)` is 2.67 (.NET's 2.68), and a precision
    below 0 or past 15 digits gives DuckDB's value where `Math.Round` failed the step (in every dialect; from 0 to 15
    digits the other dialects keep `Math.Round`). A REAL rounds as the DOUBLE it widens to, as DuckDB computes it. Of a
    SMALLINT or TINYINT, written as a cast to one, a result past that type raises `Overflow in ROUND of integer`
    (`ROUND(CAST(32767 AS SMALLINT), -1)`; 32770 before). A `DECIMAL(38,0)` rounded past 38 digits raises
    `Overflow in ROUND of DECIMAL(38)` (`The result does not fit NUMERIC(38).` before).
  - A cast to TINYINT, SMALLINT, INTEGER or BIGINT that fails raises DuckDB's message, which names the value before
    the cast: `Type INT64 with value 5000000000 can't be cast because the value is out of range for the destination
    type INT16`, a DOUBLE or REAL by DuckDB's text of it (`300.7`, `3000000000.0`, `inf`; the integer it rounded to
    before, or .NET's `Arithmetic operation resulted in an overflow.`), `Failed to cast decimal value 1001 to type INT8`
    (a DECIMAL rounded half away from zero), `Could not convert string '100000' to INT16` (a VARCHAR, also one that is
    no number), in a list's element and a struct's field too (`SqlCasts.DuckDbIntegerCastFailure`, both compile paths).
  - `DATE ± INTEGER` past DuckDB's 32-bit day count (`d - (-2147483647 - 1)`, `d + 2147483647`) raises DuckDB's `Date
    out of range` (.NET's overflow message before).
  - A STRUCT field written as an identifier keeps its case, as DuckDB keeps it: `struct_pack(Abc := x)`, `{Abc: x}`,
    `STRUCT(Abc INTEGER)` in a cast or a column. Its text shows it (`{'Abc': 1}`, so a `Fingerprint` of a record whose
    column is capitalised is DuckDB's), as does its type; lookup stays without regard to case (`s.abc`,
    `struct_extract(s, 'ABC')`). A cast to the same STRUCT type but for the case of a name casts nothing, as DuckDB's
    types are equal then, so the value keeps its names (`{'abc': 1}::STRUCT(ABC INTEGER)` is `{'abc': 1}`). The other
    dialects fold such a name to lower case, as every unquoted identifier. The parser reads the dialect in force while
    it parses (`Parser.ExpectStructFieldName`); a table's `ROW(…)` column keeps its folded leaf columns.
  - An aggregate written with `FILTER (WHERE p)` computes its argument only for the rows that pass the filter, in
    every dialect (the parser's `CASE WHEN p THEN x END`). DuckDB computes an aggregate's arguments in a projection
    below the aggregate, but only for the rows that reach that projection after its optimizer has pushed filters on the
    group's keys below the aggregate (`HAVING k > 1`, a `WHERE` on the key of a derived table, a join on it) and has
    dropped the aggregates nobody reads (`SELECT k FROM (… SUM(i // z) FILTER (WHERE z <> 0) …)`, `COUNT(*)` over it,
    `LIMIT 0`). So DuckDB may raise for a row the FILTER drops, `COUNT(i // z) FILTER (WHERE z <> 0)` read for every
    group raising its division by zero where z is 0, and in those other shapes it does not. DbspNet cannot mirror which
    rows reach DuckDB's projection, and a step that fails where DuckDB returns rows is worse than one that returns rows
    where DuckDB raises, so it does not raise for a row the filter drops (decided 2026-12-21; de325f2 computed the
    argument on every row under DuckDB's dialect, which failed the step in the shapes above).
  - DuckDB's `strlen` (UTF-8 bytes), `char_length` and `character_length` (`length`), `instr` (`strpos`), `left` and
    `right` (code points; a negative count all but that many, `left` past 2^32 - 1 DuckDB's `Substring length outside of
    supported range (> 4294967295)`) and `second` (of a TIMESTAMP, TIME, DATE (0) or INTERVAL) in every dialect, with
    DuckDB's types under its dialect (`strlen` an INTEGER elsewhere, as `length`).
  - A cast over a group's keys and aggregates goes through the resolver's checks as a row's cast does: outside DuckDB's
    dialect `CAST(list(s) AS VARCHAR)` is refused as documented, and `CAST(max(k) AS INTEGER[])` is `cannot cast
    INTEGER to INTEGER[]` (DuckDB: `Unimplemented type for cast (INTEGER -> INTEGER[])`), not a compile error.

- **From the review of de325f2** (2026-12-21), under `SqlDialect.DuckDb` unless said otherwise (`Sql/DuckDbValuesTests`,
  `Sql/JoinUsingTests`, `Sql/DecimalAggregateTests`; over random histories `EndToEnd/DuckDbTypesDuckDbTests`, now on a
  program and a parallel program too, `EndToEnd/OuterJoinFiltersDuckDbTests` and `EndToEnd/DecimalAggregatesDuckDbTests`):
  - An aggregate written with `FILTER` computes its argument only where the filter holds again, in every dialect
    (above; de325f2 failed the step where DuckDB returns rows).
  - DuckDB's common DECIMAL type of a set operation's column reads every form of branch, not only a plain SELECT list:
    a SELECT DISTINCT, a `*` over a table, a derived table or VALUES, a column of a derived table or of an ordinary CTE
    read through the query that makes it (so `SELECT q.c FROM (SELECT 0.5 AS c) q UNION ALL SELECT d FROM t` of a
    `DECIMAL(5,2)` d is DuckDB's `DECIMAL(5,2)` 0.50, where DbspNet took the literal's `DECIMAL(38,1)` and cut d to one
    digit), a join's side, a nested set operation and an `ORDER BY … LIMIT`'s query (`Resolver.BranchValue`). A
    `DECIMAL(38,0)` beside `0.5` is a `DECIMAL(38,0)` in each, so a 38-digit value fits. A view's column is taken at its
    type, as a column is everywhere in this analysis (a decimal literal inside a view stays DbspNet's width).
  - A CASE's STRUCT field names are its ELSE's (design-nested-types.md).
  - An untyped NULL argument is bound as DuckDB binds it: `ROUND(x, NULL)` is a NULL of x's type, of no type for a
    DECIMAL (DuckDB's `"NULL"`; a SMALLINT's or TINYINT's an INTEGER here, as DbspNet holds them); `ROUND(NULL, n)` a
    BIGINT; `left`, `right`, `instr`, `strpos` and `position` a VARCHAR and a BIGINT or two VARCHARs, so NULL. The
    other dialects refuse them as before. A string literal as ROUND's precision is cast to an INTEGER as DuckDB casts its
    STRING_LITERAL (`ROUND(d, '2.5')` rounds to 3 digits; `'x'` is `Failed to cast value: Could not convert string 'x'
    to INT32`; a VARCHAR column stays DuckDB's binder error).
  - `5.e1`, `5.E1`, `5.e-1` and `5.e+1` are DOUBLEs, as DuckDB lexes them; a letter after `5.` without digits after it
    is still a field (`5.e`).
  - A cast DuckDB has no function for, between numbers, BOOLEAN, DATE, TIME, TIMESTAMP and INTERVAL (an INTEGER to a
    DATE, a DATE to an INTEGER or a TIME, a number to a TIMESTAMP or an INTERVAL, a TIMESTAMP to a DECIMAL, an INTERVAL
    to a number), is the resolver's refusal with DuckDB's message (`Unimplemented type for cast (INTEGER -> DATE)`),
    over a row and over a group's aggregates alike (`CAST(max(i) AS DATE)` was a compile-time
    `InvalidOperationException`), and under `TRY_CAST` a NULL. DuckDB raises it only for a value that is not NULL (a
    NULL, or no row, gives NULL); DbspNet refuses the query, as for a cast to BOOLEAN. A number to a TIMESTAMP, which
    DuckDB refuses, stays DbspNet's microseconds (Feldera's milliseconds) in the other dialects. In every dialect a cast
    DbspNet's compilers cannot build is refused when resolved (`cannot cast INTEGER to DATE`), not when compiled; so is
    a TIMESTAMP to a TIME, which DuckDB has and DbspNet lacks (not built).
  - `JOIN … USING`'s `SELECT *` has DuckDB's columns in DuckDB's order (docs/skipped.md).

What still differs, and why:

- **Decimal literals.** DbspNet types a decimal literal `DECIMAL(38, s)` where DuckDB gives it its digits as written
  (above; a later item), and a DECIMAL hashes in the storage width of its type, so a negative value made from one
  hashes apart (a positive one hashes alike in every width): `hash(-1.5)`, `hash(-123456789.123)`,
  `hash([1.5, -22.25])`, `hash(floor(-1.5))` (a `DECIMAL(38,0)`, DuckDB's `DECIMAL(2,0)`); `hash(1.5)`,
  `hash([1.5, 2])` and `hash(-0.0)` are DuckDB's.
- **TINYINT, SMALLINT and UBIGINT** are INTEGER and HUGEINT (`SIGN`, a cast to `SMALLINT[]`): equal values and equal
  hashes (DuckDB hashes the narrow integers in 32 bits too, and UBIGINT as 64 bits), other type names.
- **INTERVAL.** DbspNet's interval holds months and microseconds; DuckDB's holds months, days and microseconds
  apart, so `CAST(INTERVAL '26' HOUR AS VARCHAR)` is `26:00:00` in DuckDB and `1 day 02:00:00` here, which a
  `Fingerprint` of its text shows (a hash of the interval itself is DuckDB's: DuckDB hashes it normalized). DuckDB
  also orders and compares intervals normalized (a month as 30 days), where DbspNet compares months first:
  `INTERVAL '1' MONTH < INTERVAL '31' DAY` is true in DuckDB, false here. Not built, as it is more than a day's work
  and touches stored state: a third field (days) in `Interval`; its parse, arithmetic (days added to a date or
  timestamp before the microseconds, as DuckDB does) and text; equality, order, the row hash and the partition hash
  on the normalized value (DuckDB's `Interval::Normalize`), so that equal intervals stay one value and the partition
  fingerprint does not change; the Arrow codec (Arrow's month-day-nano interval has the field); and a test of each
  against DuckDB, with a snapshot written before restored.
- **Years past 9999.** DbspNet's DATE and TIMESTAMP hold 0001-01-01 to 9999-12-31; DuckDB's DATE holds about 5.8
  million years either way (`DATE '2020-01-31' + 3000000` is 10233-10-21, `- 2147483647` a date BC). Past DbspNet's
  range a value raises `DATE out of range (0001-01-01 to 9999-12-31)` (or TIMESTAMP's) where DuckDB answers; past
  DuckDB's day count both raise (`Date out of range`). Not built: `Date32` and `Timestamp` parse, format and compute
  through .NET's `DateOnly` and `DateTime`, whose range this is.
- **Identifiers.** DuckDB keeps every identifier's case and matches it without regard to case; DbspNet folds an
  unquoted name to lower case and matches a quoted one by its case. A STRUCT field keeps its case (above), which is
  where it shows in a value. A column's name does not: an output column is named in lower case unless quoted
  (`SELECT 1 AS Abc` is `abc`, DuckDB's `Abc`), and a column declared quoted with capitals (`"Def"`) is found only so
  quoted (DuckDB finds it as `Def` or `def`). A struct of a table's row (`SELECT t FROM t`), where DuckDB would show
  the columns' names, is not supported.
- **SMALLINT and TINYINT in ROUND** are checked where ROUND's argument is the cast that makes one; a column so
  declared is an INTEGER, whose ROUND raises past INTEGER only. `ROUND(x, NULL)` is DuckDB's NULL (of no type) and
  DbspNet's refusal (`ROUND second argument must be an integer`).
- **`second` of an INTERVAL** reads its microseconds within a minute, as DuckDB's; DbspNet's INTERVAL holds its days
  in them (a multiple of a minute), so only an interval whose days and time have opposite signs, which DbspNet cannot
  write, would differ.
- **-0.0** is written `0.0` (DuckDB: `-0.0`), and NaN never `-nan`: equal rows give equal text (`FloatText`), so a
  `Fingerprint` of the text of a DOUBLE or REAL -0.0 differs. A hash of the number is DuckDB's. `printf`, `atan2`,
  `cot` and `power` take -0.0 as 0.0 for the same reason: which of the two a trace holds depends on what it met first.
- **COUNT of an argument that may raise** is evaluated on every path, as DuckDB evaluates it unless its statistics
  prove the argument never NULL: then DuckDB counts rows without evaluating it, so `COUNT(CAST(i * 1000000000 AS
  INTEGER))` is a count in DuckDB and the overflow here (docs/design-data-errors.md).
- **UBIGINT arithmetic** is a HUGEINT's (below): `CAST(1 AS UBIGINT) - 2` is -1, `-hash(k)` negative and
  `hash(k) * 1000` past 2^64 where DuckDB raises `Overflow in subtraction of UINT64`, `Overflow in multiplication of
  UINT64 (… * 1000)!`; the type of it is HUGEINT.
- **Messages.** `CAST('abc' AS UBIGINT)` is `invalid integer input` (DuckDB: `Could not convert string 'abc' to
  UINT64`); `CAST(hash(k) AS INTEGER)` names `INT128` where DuckDB names `UINT64`; a DECIMAL cast past its precision
  is `The result does not fit NUMERIC(18,0).` (DuckDB: `Could not cast value 4717996019076358352 to
  DECIMAL(18,0)`); `hash()` with no argument `HASH takes at least one value` (DuckDB's binder: no function
  `hash()`).

## Differences from DuckDB

- A `SUM` or `AVG` past the range raises iff the true total is past it; DuckDB raises when its running sum
  leaves the range, which can happen when the total fits (`MAX + 1 - 5`).
- Outside `SqlDialect.DuckDb`, `/` of two integers is the integer quotient, as DbspNet's BIGINT `/` is there, and
  `MIN % -1` of two HUGEINTs raises, as BIGINT's does; DuckDB's `/` gives a DOUBLE, its `//` is that quotient, and
  its `MIN % -1` is 0. Under `SqlDialect.DuckDb` all three are DuckDB's since 2026-12-20 (`SqlDialect`'s remarks).
- Outside `SqlDialect.DuckDb`, `SIGN` keeps the argument's type (DuckDB's is a TINYINT); `FLOOR` and `CEIL` keep
  it (DuckDB's are DOUBLEs); `ROUND(x, n)` of an integer returns `x`, also for a negative `n` (DuckDB rounds to
  tens, hundreds). These are BIGINT's rules in DbspNet; under `SqlDialect.DuckDb` all are DuckDB's since
  2026-12-21 ("Types and values that hash shows").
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
- Inherited from BIGINT and DECIMAL: DbspNet types a decimal literal `DECIMAL(38, s)`, where DuckDB gives it the
  precision of its digits as written (`0.5` is a `DECIMAL(2,1)`). Outside `SqlDialect.DuckDb` a decimal result whose
  precision passes 38 keeps 6 digits of scale (SQL Server's rule), so a literal of more than 6 decimals loses
  digits: `3::HUGEINT * 0.1234567` is `0.370370` (`DECIMAL(38,6)`), and a BIGINT's product the same. Under
  `SqlDialect.DuckDb` (since 2026-12-20, `SqlDialect`'s remarks) `+`, `-`, `*` and `%` read their operands as DuckDB
  types them, a literal by its digits, also inside `+`, `-`, `*`, `%`, `COALESCE` and `CASE`: `3::HUGEINT * 0.1234567`
  is `0.3703701`, a `DECIMAL(38,7)`, and `(d + 0.5) % 0.0001` of a `DECIMAL(9,3)` a `DECIMAL(11,4)`, as DuckDB's. What
  remains of the wider literal: the literal itself, and a value computed from one by anything but `+`, `-` and `*`
  (`GREATEST(d, 0.5)`, `COALESCE(d, 0.5)`, a CASE, a view's or a CTE's column of one, a lambda's accumulator started at
  `0.5`), keep DbspNet's wider type (a COALESCE, a CASE, GREATEST, LEAST, NULLIF, a list and a UNION of them take DuckDB's
  common type since 2026-12-21, above). Where that alone makes a remainder pass 38 digits, the remainder stays exact as a
  `DECIMAL(38, s)` (DuckDB's narrower type holds the same value); where such a column of a view is a remainder's
  operand, DbspNet's remainder can be a DOUBLE where DuckDB's is exact. A SMALLINT or TINYINT column is an INTEGER here, 10 digits where DuckDB counts 5 or 3: its
  remainder by a DECIMAL of scale 29 to 35 is a DOUBLE where DuckDB's is exact (a `CAST(x AS SMALLINT)` counts 5).
  Overflow messages of DECIMAL arithmetic are DbspNet's (`The result does not fit NUMERIC(18,17).`), not DuckDB's
  (`Overflow in multiplication of DECIMAL(18) (a * b). …`). The text reader takes no `0x10` or `1_000`, which DuckDB
  reads (BIGINT's reader neither).
- No literal is a `UHUGEINT` or a `BIGNUM`, and `-170141183460469231731687303715884105728` cannot be
  written as a literal (its digits are past the range); `-170141183460469231731687303715884105727 - 1` can.
- A UBIGINT (and so `hash`'s result) is a HUGEINT, and its arithmetic is a HUGEINT's: `hash(a) + hash(b)` past
  2^64 - 1 and `CAST(2 AS UBIGINT) - 3` give the HUGEINT's value where DuckDB raises `Overflow in addition of UINT64`
  and `Overflow in subtraction of UINT64`; a column of it is a HUGEINT column. Only a CAST to UBIGINT checks the range.
- A DECIMAL hashes in the storage width of DbspNet's type of it. DbspNet types a decimal literal `DECIMAL(38, s)`
  (above) where DuckDB gives it the precision of its digits, so a negative literal hashes apart (`hash(-1.5)`); a
  column's declared `DECIMAL(p, s)` hashes as DuckDB's.
- The message of a DOUBLE or VARCHAR cast to UBIGINT out of range names the integer the value became; DuckDB's names
  the value (`Type DOUBLE with value 1e+20`, `Could not convert string '-1'`), as DbspNet's casts to the signed integers
  do since 2026-12-21. DuckDB adds ` when casting from source column x` to a column's message; DbspNet's casts never add
  it.
- Where C++'s `long double` is wider than a double (DuckDB on Linux), DuckDB's AVG of an INTEGER, a BIGINT, a HUGEINT
  or a DECIMAL of 5 to 38 digits can differ from DbspNet's in the last bit; DbspNet's is DuckDB's on Windows (below).

## AVG's last bit across platforms (2026-12-21)

DuckDB 2.0.1 keeps the AVG of an INTEGER, a BIGINT, a HUGEINT and a DECIMAL of 5 to 38 digits as a HUGEINT sum and a
count, and finalizes it in C++'s `long double` (`IntegerAverageOperationHugeint` and `HugeintAverageOperation`,
`extension/core_functions/aggregate/algebraic/avg.cpp`): `Hugeint::Cast<long double>(sum) /
GetAverageDivident<long double>(count, bind_data)`, stored into a DOUBLE. Each step rounds to the `long double`'s
precision, half to even: the sum (`CastUhugeintToFloating`, `src/common/types/uhugeint.cpp`, one rounding of the exact
value), the count times the bind data's scale (`10^s` as a DOUBLE, exact up to 10^22), the quotient, and the store
into the DOUBLE, a second rounding where the `long double` is wider. A window's AVG and `list_avg` (DuckDB's macro for
`list_aggr(l, 'avg')`) finalize through the same function; `mean` is its alias. The other AVGs use no `long double`:
of a SMALLINT, a TINYINT and a DECIMAL of up to 4 digits (`IntegerAverageOperation`, a 64-bit sum divided in double),
of a DOUBLE or REAL, `favg`, and the AVG DuckDB's optimizer rewrites to `SUM(x) / COUNT(x)` (a DECIMAL sum cast to a
DOUBLE, rounded once to 53 bits).

`long double` is a double in MSVC's builds (DuckDB on Windows) and on Apple's arm64; x87's extended format, a 64-bit
mantissa, under GCC on x86-64 Linux; IEEE quad, 113 bits, under GCC on AArch64 Linux. So DuckDB's own AVG differs
between platforms in the last bit for some means: upstream's CI (2026-12-21) failed 15 tests on Linux x86-64 and
AArch64, all such means, e.g. the mean of 964851007360079.90968 and itself, a `DECIMAL(27,5)`: 964851007360079.9 on
Linux, 964851007360080 on Windows. Where the double's divisor is exact (a scale up to 22 and `n · 5^s` below 2^53),
the three widths give at most two values; a `DECIMAL(38,30)`'s mean can take three.

**DbspNet computes the double's steps on every platform** (decided with the user on 2026-12-21), which is DuckDB's
value on Windows and on macOS arm64: a program gives the same DOUBLEs from the same data on every machine, so its
snapshots and logs carry the same values from one platform to another, and a mean retracted after a restore on
another machine is the one emitted before it. Following DuckDB on Linux would make DbspNet's results depend on the
machine it runs on, and would need x87's or quad's arithmetic emulated per mean (.NET has no `long double`).

**The oracle tests** (`EndToEnd/PlatformAverages`, `EndToEnd/LongDoubleAverage`) compare with the DuckDB they run,
DuckDB.NET's native library for the platform, and accept for these AVGs exactly that platform's value, with no
tolerance. A DOUBLE that differs is accepted only if DbspNet's is the 53-bit result and DuckDB's the result of
DuckDB's steps at the platform's width, the two different, both computed exactly (rationals, each step rounded half
to even) from the cell's exact state. DuckDB gives the state: the query once more, each `AVG`, `mean`, `list_avg` and
`list_aggregate(l, 'avg')` replaced by its argument's type, the exact sum of its mantissas (a HUGEINT, from the
value's text without its point) and its count, under the same FILTER, OVER and DISTINCT. DuckDB's rows, DbspNet's and
the states' are paired by their other cells, which must be equal; any other difference fails, with the reason in the
message. The width is calibrated once per run, not read off the OS: six AVGs whose DOUBLEs tell 53, 64 and 113 bits
apart (two of a `DECIMAL(38,30)` give three different values), asked of that DuckDB; exactly one width must give all
six, else the tests fail. The emulation reproduces all 30 means of the CI failures, DuckDB's at 64 and 113 bits and
DbspNet's at 53. On Windows the calibration gives 53 and nothing is accepted: DuckDB's AVG is DbspNet's there, so
every AVG, DuckDB's function or its `SUM / COUNT`, is still compared bit for bit, and a wrong decision between the
two is caught there. (On Linux a cell where DbspNet chose the function and DuckDB the rewrite would pass if the
rewrite's DOUBLE happened to equal the wider mean.) The acceptance is in `DecimalAggregatesDuckDbTests`,
`HugeintDuckDbTests`, `ListFunctionsDuckDbTests`, `DivisionDuckDbTests` and `RecursionAgainstIteratedDuckDbTests`,
whose iterated oracle runs its loop once more with the states, the columns that hold one declared VARCHAR. (The means
of `ListFunctionsDuckDbTests` and `DivisionDuckDbTests` cannot differ with their data: exact sums below 2^53 and
divisors below 2^11, where every width gives the double's result.)

## Snapshots across a change of type (2026-12-21)

A program whose state holds a value whose type changed (in every dialect where the change is the dialect's) has
another schema fingerprint than before (`ISnapshotable.SchemaFingerprint`, the columns' names and `SqlType.Display`;
docs/persistence.md, "Format compatibility"), so a snapshot written before is refused with `InvalidDataException`,
not misread. The changes of 2026-12-20 and 2026-12-21 that do this: under `SqlDialect.DuckDb` a DECIMAL without
precision (`DECIMAL(18,3)`, was `DECIMAL(38,0)`), `DATE ± INTERVAL` (a TIMESTAMP, was a DATE), `DATE - DATE` (BIGINT,
was INTERVAL DAY), `length`, `strpos` and `position` (BIGINT), `list_position` (INTEGER), ROUND, FLOOR and CEIL of a
DECIMAL, SIGN, `EXTRACT(SECOND)`, DuckDB's common type of DECIMALs in a COALESCE, CASE or UNION, and a STRUCT field
written with capitals (`STRUCT(Abc …)`, was `STRUCT(abc …)`); in the Default dialect too the common type of two
DECIMALs (`SELECT DISTINCT COALESCE(CAST(x AS DECIMAL(5,2)), CAST(k AS DECIMAL(4,3)))` holds a `DECIMAL(6,3)`, was
`DECIMAL(5,3)`). A change of a value that keeps its type is not seen by any fingerprint: a state of `ROUND(f, 2)` of a
DOUBLE under DuckDB's dialect (2.68 written before, DuckDB's 2.67 now) or of `datediff('week', …)` holds the old values,
and the program run on from it retracts rows by the new ones, so such a program must start from empty state after the
upgrade (release notes say which). The partition fingerprint is unchanged by all of them: no partition hash changed
(docs/design-structural-parallel.md §11.2 for the nested one). The review of de325f2 (2026-12-21) adds, under
`SqlDialect.DuckDb`: a set operation's DECIMAL column whose branch is not a plain SELECT list (DuckDB's common type
now), a CASE's STRUCT field names (the ELSE's now), and the columns of a `JOIN … USING`'s `SELECT *` (DuckDB's order:
another column at a position, so another name and type there); a state of a program that held one has another
schema fingerprint, and its snapshot is refused as above. Its other changes give a value where DbspNet refused the
query or failed the step, refuse a query DbspNet compiled, or share fewer plan nodes (two branches that differ in a
name's case), which changes the program's operators; none changes a stored type.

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
- `EndToEnd/HashDuckDbTests` (2026-12-20): `hash` against DuckDB 2.0.1, bit for bit: constants of every type, NULL
  and the edges (NaN payloads, -0.0, the 8-byte boundaries of text, a DECIMAL in each storage width, an INTERVAL
  normalized, nested and several values); 480 random rows of 23 columns, one of each type and nesting (lists of
  lists, lists of structs, structs of lists and structs), each hashed alone and in 11 combinations; Logica's
  `Fingerprint` as Logicanet prints it, over 300 random rows of a table; and casts to UBIGINT and STRING on the
  structural and the typed path, values and messages.
- `EndToEnd/RecursionAgainstIteratedDuckDbTests`: walk counts past 2^63 and BIGINT sums into a HUGEINT, in
  rounds, under the DuckDB dialect.
- `EndToEnd/LongDoubleAverageTests` (2026-12-21): the emulation of DuckDB's AVG at 53, 64 and 113 bits against the 30
  means upstream's CI found differing on Linux x86-64 and AArch64 (DuckDB's value at its width, DbspNet's at 53);
  DbspNet's AVG of each type with a 128-bit state against the 53-bit emulation over random groups; the calibration
  (it finds each width, fails where none fits, gives this platform's); the state query of each form of AVG on DuckDB,
  with DuckDB's means the emulation's at this platform's width; and two of the CI failures accepted at 64 bits and at
  no other width, a value an ulp off, another cell, a copy fewer and a DECIMAL(4,2)'s mean not.
  `RecursionAgainstIteratedDuckDbTests.TheIteratedStates_OfTheDecimalMeans_GiveDuckDbsMeans`: the iterated oracle's
  states of a loop whose groups have 222 to 753 rows, one of them a mean x87's width changes, accepted at 64 bits only.
- `Arrow/HugeintArrowTests`, `Persistence/HugeintSnapshotTests`: the Arrow mapping, the export check, the
  input of a decimal of scale 0, a connector binding, IPC, and a circuit restored midway continuing as the
  uninterrupted one.
- `Sql/DuckDbDivisionTests` (2026-12-21): DuckDB's common type of DECIMALs in COALESCE, CASE, GREATEST, LEAST,
  NULLIF, a list, VALUES and a UNION, with the values rounded to it, and the other dialects' larger scale; what DuckDB
  accepts (above); the integer operands an error's text drops. `EndToEnd/DivisionDuckDbTests`: the common types over
  random histories against DuckDB 2.0.1.
- Mutants: the `hugeint-*` entries of `tests/mutants/sql.toml` and `tests/mutants/core.toml`; for the common types and
  what DuckDB accepts, the `common-decimal-type-*`, `nullif-*`, `untyped-null-*`, `lexer-*`, `timestamp-duckdb-*`,
  `double-text-inf-refused` and `duckdb-text-times-one-kept` entries.
