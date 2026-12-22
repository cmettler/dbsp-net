# List functions: DuckDB's list aggregates and the functions that reshape lists

Status: **built** (2026-12-19). Decided with the user on 2026-12-19: DbspNet follows DuckDB 2.0.1's SQL under
`SqlDialect.DuckDb` (Logicanet runs Logica's programs on it), so it gets DuckDB's list functions it lacked, in two
groups: the list aggregates (`list_aggregate` and its macros) and the structural list functions (`list_zip` to
`generate_series`). Every function runs in every dialect. Each function's values, types, NULL rules and errors were
probed on DuckDB 2.0.1 and read in its source. Where DbspNet does not give DuckDB 2.0.1's answer, the difference is
listed under "Differences from DuckDB". The other LIST functions are in `docs/design-nested-types.md`, the lambda
functions in `docs/design-lambdas.md`.

## The list aggregates

`list_aggregate(list, name, extra…)` (also `list_aggr`, `array_aggregate`, `array_aggr`) folds one row's list with
the aggregate `name` names and gives its value. DuckDB's macros `list_x(l)` are `list_aggregate(l, 'x')`.

- **The name** is a string literal, in any case. Another expression is DuckDB's error, `The "function_name" argument
  in function "list_aggregate" must be a constant expression`. A name DuckDB does not know is DuckDB's error,
  `Aggregate Function with name nosuch does not exist!` (a NULL name is the name `NULL`). One of DuckDB's aggregates
  that DbspNet does not fold a list with (`quantile_cont`, `fsum`, `list`, `arg_max`, …) is refused with DbspNet's
  message, which lists the ones it does.
- **NULL and empty.** A NULL list gives NULL. An untyped NULL list (`list_sum(NULL)`) gives an untyped NULL, whatever
  the name, as in DuckDB. An empty list gives the aggregate over no values: `count` and `approx_count_distinct` 0,
  `entropy` 0, every other NULL. NULL elements are skipped, except by `first` and `last`.
- **Extra arguments.** Only `string_agg` takes one: the separator, a string literal or NULL. Any other is DuckDB's
  error `No matching aggregate function: … 'sum(INTEGER, INTEGER)'`; a separator that is no literal is DuckDB's `The
  "arg" argument in function "string_agg" must be a constant expression`.
- **An element type an aggregate does not take** is DuckDB's error, `No matching aggregate function: no function
  matches the given name and argument types 'bool_and(INTEGER)'`. A list of untyped NULLs (`[]`, `[NULL]`) is read as
  DuckDB binds it: as INTEGERs by `sum`, `avg`, `median`, `mad`, `entropy` and `approx_count_distinct` (`list_sum([])`
  is a NULL HUGEINT), as DOUBLEs by `product`, the variances and the online moments, as BIGINTs by the bit aggregates,
  BOOLEANs by the BOOLEAN ones, VARCHARs by `string_agg`, and as untyped NULLs by the others (`list_min([NULL])` is an
  untyped NULL).

| Aggregate (other names) | Macro | Elements | Result | Value |
|---|---|---|---|---|
| `sum` | `list_sum` | numbers, BOOLEAN | DbspNet's `SUM` type: of an integer a HUGEINT under `SqlDialect.DuckDb` (BIGINT in the other dialects), of a `DECIMAL(p, s)` a `DECIMAL(38, s)` under `SqlDialect.DuckDb` (its own type in the other dialects), REAL and DOUBLE a DOUBLE; a BOOLEAN sums as an INTEGER | DbspNet's `SUM` over the elements, a DOUBLE sum exact and rounded once; a HUGEINT or DECIMAL list added from the left as DuckDB adds it (below) |
| `avg` (`mean`) | `list_avg` | numbers | DbspNet's `AVG` type: DOUBLE; of a DECIMAL a DOUBLE under `SqlDialect.DuckDb` (its own type in the other dialects) | DbspNet's `AVG`, the sum exact; a DECIMAL's DOUBLE as DuckDB's `avg` function computes it, which `list_avg` calls (`SqlDialect`'s remarks); a HUGEINT or DECIMAL list's sum checked from the left as `sum`'s |
| `var_samp` (`variance`), `var_pop`, `stddev_samp` (`stddev`), `stddev_pop` | `list_var_samp`, … | numbers | DOUBLE | DbspNet's aggregates: the moments exact, the variance computed from them and rounded once |
| `approx_count_distinct` | `list_approx_count_distinct` | any but LIST and STRUCT | BIGINT | DbspNet's HyperLogLog (precision 12), exact for a few values |
| `count` | `list_count` | any | BIGINT | the non-NULL elements |
| `min`, `max` | `list_min`, `list_max` (also `array_min`, `array_max`) | any | the element | in SQL's order (a list or struct field by field) |
| `first` (`arbitrary`), `last` | `list_first`, `list_last` | any | the element | the first or last element, NULL or not |
| `any_value` | `list_any_value` | any | the element | the first non-NULL element |
| `bool_and`, `bool_or` | `list_bool_and`, `list_bool_or` | BOOLEAN | BOOLEAN | |
| `bit_and`, `bit_or`, `bit_xor` | `list_bit_and`, … | INTEGER, BIGINT, HUGEINT | the element | |
| `product` | `list_product` | numbers | DOUBLE | the elements as DOUBLEs multiplied in the list's order |
| `string_agg` (`group_concat`, `listagg`) | `list_string_agg` | any but LIST and STRUCT | VARCHAR | each element's text, as `CAST(x AS VARCHAR)` writes it in the dialect, joined by the separator (`,` where there is none or it is NULL), in the list's order |
| `median` | `list_median` | any but INTERVAL | an integer's a DOUBLE, a DATE's a TIMESTAMP, any other its own | exact, as DuckDB's (below) |
| `mad` | `list_mad` | numbers, DATE, TIMESTAMP, TIME | an integer's a DOUBLE, a time's an `INTERVAL DAY TO SECOND`, any other its own | the median of the distances from the median |
| `mode` | `list_mode` | any | the element | the most frequent value; of several, the one that occurs first |
| `entropy` | `list_entropy` | any | DOUBLE | Σ (c/n)·log2(n/c) over the distinct values, added in the order they first occur |
| `kurtosis`, `kurtosis_pop`, `skewness` | `list_kurtosis`, … | numbers | DOUBLE | DuckDB's online central moments (Terriberry, Pébay) in DuckDB's arithmetic: NULL for too few values (at most three for `kurtosis`, one for `kurtosis_pop`, two for `skewness`) or no variance; DuckDB's out-of-range error where the result is not finite |
| `sem` | `list_sem` | numbers | DOUBLE | √(M2/n)/√n, M2 by DuckDB's Welford update |
| `histogram` | `list_histogram` | — | — | refused: DuckDB's is a MAP, which DbspNet does not have |

**The median** is DuckDB's: the values in SQL's order; for an odd count the middle one, for an even count the two
middle ones interpolated at one half where the type interpolates. A DOUBLE interpolates as `lo·(1−d) + hi·d`; an
integer as DOUBLEs the same way; a REAL as `lo + (hi − lo)·d` in DOUBLE, rounded to REAL; a DECIMAL in DuckDB's
storage width for its precision (to 18 digits `trunc(lo + (hi − lo)·d)` through a DOUBLE, past them
`lo + trunc((hi − lo)·d)` in 128 bits, or, where `hi − lo` is past the 128-bit range, `trunc(lo·(1−d) + hi·d)` in
DOUBLEs, as DuckDB's `InterpolateOperator` falls back: `list_median([-9e37, 9e37]::DECIMAL(38,0)[])` is 0); a DATE,
TIMESTAMP or TIME in microseconds as `lo + round((hi − lo)·d)`, half away from zero. Any other type (VARCHAR, BOOLEAN, LIST, STRUCT) takes the lower middle value. `mad` takes the median
so, then each value's distance from it in the same representation (a DECIMAL past 18 digits saturating, as DuckDB's),
then their median.

**Why the aggregates DbspNet has are its own.** A list aggregate gives what DbspNet's aggregate gives over the same
values: `list_sum(list(x))` is `sum(x)`. The fold builds the aggregator (`SqlSumAggregator`, `SqlAvgAggregator`,
`SqlStddevAggregator`, `SqlApproxCountDistinctAggregator`) with its DOUBLE sums exact, the way
`CompileOptions.ExactDoubleSums` and a recursive loop build it, and computes it over the elements as rows of weight 1;
the result type is `Resolver.ComputeAggregateResultType`'s. Two exceptions. `median`: DbspNet's `MEDIAN` aggregate is
a DDSketch estimate, kept by an incremental group cheaply; a list has all its values at hand, so `list_median` is
DuckDB's exact one. And the overflow of a HUGEINT or DECIMAL sum: DbspNet's `SUM` checks only the total, as an
incremental sum, which rows enter and leave in any order, must; a list's order is part of its value, so `list_sum`
and `list_avg` add its HUGEINTs or DECIMAL mantissas from the left first, as DuckDB's sum does, and a partial sum past
the 128-bit range is DuckDB's error, `Overflow in HUGEINT addition: 170141183460469231731687303715884105727 + 1`, even
where the total fits (`list_sum([HUGEINT max, 1, -1])`; `[max, -1, 1]` gives the maximum). An INTEGER or BIGINT list's
partial sums cannot leave the range.

## The structural functions

| Function (other names) | Result | Rules |
|---|---|---|
| `list_zip(l1, …, [truncate])` (`array_zip`) | a list of TUPLEs, `TUPLE(INTEGER, VARCHAR)[]` | the i-th elements of the lists as the i-th TUPLE, to the longest list, or to the shortest where the last argument, a BOOLEAN (a column too; NULL is false), is true; a NULL or untyped NULL list counts as empty and gives NULL fields; never NULL itself. No argument, or only a BOOLEAN, is DuckDB's `Provide at least one (list) argument to list_zip`; another non-list is `Parameter type needs to be List` |
| `list_select(values, indexes)` (`array_select`) | the values' list | the element at each 1-based index; an index outside the list, 0 and negative ones included, gives NULL; the indexes are INTEGERs or BIGINTs |
| `list_where(values, mask)` (`array_where`) | the values' list | the elements whose mask is true; a true past the values' end gives NULL |
| `list_grade_up(l[, order[, nulls]])` (`array_grade_up`) | BIGINT[] | the 1-based positions that sort the list, equal elements in their list's order; the order and the NULL order are string literals in DuckDB's spellings (`ASC`, `ASCENDING`, `DESC`, `DESCENDING`, `DEFAULT`; `NULLS FIRST`, `NULLS_FIRST`, `NULLS LAST`, `NULLS_LAST`, `DEFAULT`), any case, ASC and NULLS LAST by default; a NULL option makes the result NULL; another word is DuckDB's `Enum value: unrecognized value "UP" for enum "OrderType"` |
| `list_resize(l, size[, value])` (`array_resize`) | the list's type | cut to `size` elements or padded with `value` (NULL by default), the value cast to the element type; a NULL size gives an empty list; the size is read as DuckDB casts it to UBIGINT: an integer as it is, a BOOLEAN as 1 or 0, a DOUBLE or REAL rounded half to even, a DECIMAL half away from zero; a negative one is DuckDB's error for its type (`Type DOUBLE with value -0.6 can't be cast …`, `Failed to cast decimal value -1 to type UINT64`) |
| `list_intersect(l1, l2)` (`array_intersect`) | a list of the type both share | DuckDB's order: the shorter list (the first of two as long) is the set, the other is walked in its order, each non-NULL element in both given once; NULL for a NULL first list, empty for a NULL second one |
| `list_unique(l)` (`array_unique`) | BIGINT | the distinct non-NULL elements |
| `list_has_all(l, sub)` (`array_has_all`) | BOOLEAN | whether every non-NULL element of `sub` is in `l`; NULL where either is NULL |
| `array_has(l, x)` | BOOLEAN | `list_contains` |
| `array_pop_back(l)`, `array_pop_front(l)` | the list's type | the list without its last or first element; an empty list stays empty |
| `array_value(x, …)` | a LIST, as `list_value` | at least one argument, DuckDB's `array_value requires at least one argument` |
| `repeat(list, n)`, `repeat(string, n)` | the list's type, VARCHAR | the elements or the string's UTF-8 bytes n times over; nothing for n below 1, nor for an empty list or string whatever n is (`repeat('', 3000000000)` is `''`); a result past the largest list or string DbspNet holds is DuckDB's error (`Cannot create a list of size: '2' * '2000000000', the result is too large`; a string's names DbspNet's maximum, 2147483591 bytes, where DuckDB's names its 4294967295); the count an INTEGER or BIGINT; a list with an untyped NULL count gives an untyped NULL, a string a NULL VARCHAR, as DuckDB binds them |
| `generate_series(stop)`, `(start, stop[, step])` | BIGINT[] | from `start` (0) by `step` (1) up to and including `stop`; empty for a step of 0 or one that points away; INTEGER or BIGINT arguments |
| `generate_series(start, stop, step)` over times | TIMESTAMP[] | from a TIMESTAMP or DATE (read as a TIMESTAMP) by an INTERVAL; a step of microseconds counted from the bounds as the BIGINT series is, a step of months walked, each next value the one before plus the step (month ends clamped, `2020-01-31` by a month gives `2020-02-29`, then `2020-03-29`), stopping where the next one would leave 0001–9999, which lies past any stop (`generate_series(DATE '9999-12-31', DATE '9999-12-31', INTERVAL '1' DAY)` is one value); a zero step is empty; a step with parts of both signs is DuckDB's error |
| `range(…)` | as `generate_series` | the same, but never reaching `stop` |

A NULL argument gives NULL unless the table says otherwise; an untyped NULL list (`list_select(NULL, [1])`,
`array_pop_back(NULL)`, `list_resize(NULL, 2)`) gives an untyped NULL, as in DuckDB. The errors at run time are
DuckDB's messages: a NULL among `list_select`'s indexes or `list_where`'s mask (`NULLs are not allowed as list elements
in the second input parameter.`, an `ArgumentException`), a negative `list_resize` size (`Type INT32 with value -1
can't be cast because the value is out of range for the destination type UINT64`, an `OverflowException`), a series
past 2^32 elements (`Lists larger than 2^32 elements are not supported`, an `ArgumentException`). A list past .NET's
largest array (about 2^31 elements) is an `OverflowException`. The series count their elements in 128 bits before
they make one, as DuckDB counts them first, so a series ending at BIGINT's ends does not overflow and one past 2^32
elements (a day by microseconds) is refused before any value is made, in constant memory; only a TIMESTAMP series by
months is walked, and at most 120,000 months fit in the range.

**A TUPLE's fields by position.** `list_zip` gives TUPLEs, DuckDB 2.0.1's structs without field names (DbspNet's
`SqlStructType` with empty names, also the value of `ROW(a, b)`). DuckDB reads one's fields by a 1-based position,
`t[1]` or `struct_extract(t, 1)`, and so does DbspNet now: the position is an integer literal; on a named STRUCT it is
DuckDB's error (`struct_extract with an integer key can only be used on unnamed structs, use a string key instead`),
outside the fields `Key index 3 for struct_extract out of range - expected an index between 1 and 2`. A string key
on a TUPLE is DuckDB's error, `struct_extract with a string key cannot be used on an unnamed struct, use a numeric
index instead` (an empty name named its first field before).

**Table functions.** DuckDB's `generate_series` and `range` are also table functions in FROM. DbspNet has no table
functions: the parser refuses any `name(…)` in FROM with a message that names it and points to `UNNEST(name(…))`,
which reads the list function's elements as rows. `LATERAL` before a subquery in FROM is refused with its own message.

## Changes to functions DbspNet had

- `range` is now `generate_series`'s code without the stop: a step of 0 gives an empty list (it was an error; DuckDB
  2.0.1 gives the empty list), a series near BIGINT's ends no longer overflows (it stepped past the end and wrapped),
  and it takes the TIMESTAMP form.
- `array_to_string(l, NULL)` joins with `,`, as DuckDB's macro hands the NULL to `string_agg` (it joined with nothing).
  A list of LISTs or STRUCTs is refused when the call is resolved (it failed when the call was compiled).
- `list_contains` (also `list_has`, `array_contains`, and now `array_has`) of an empty list is false, a NULL value
  included, as in DuckDB (it was NULL for a NULL value).
- `list_min` and `list_max` are the `min` and `max` list aggregates, so `list_aggregate(l, 'min')` is the same
  expression; their values are unchanged.
- **A DECIMAL cast to DOUBLE or REAL is rounded once**, to the nearest value, ties to even, as DuckDB 2.0.1's
  `TryCastDecimalToFloatingPoint` rounds it (an exact division where the mantissa and the power of ten are exact, else
  a correctly rounded conversion of the decimal digits). It divided the mantissa, rounded to a DOUBLE, by `10^s`,
  rounding twice (`53916259696419.7995::DECIMAL(18,4)` was `53916259696419.805`, now `53916259696419.8`), and made a
  REAL through a DOUBLE, rounding again. This is the cast of both compilers and of every reading of a DECIMAL as a
  DOUBLE (`list_product`, the moments, `APPROX_PERCENTILE`'s values, a percentile's fraction literal).
- `STDDEV`, `VARIANCE` and the other moments of a DECIMAL argument (as aggregates, over windows and over a list) read
  it as a DOUBLE, as DuckDB casts it; they failed the step with an `InvalidCastException`.
- **Text under `SqlDialect.DuckDb`** (as 5b2 did for DOUBLE and BOOLEAN), in `CAST(x AS VARCHAR)` on both compilers and
  in the concatenation buffer, and so in `list_string_agg` and `array_to_string`:
  - a TIME as DuckDB writes it: `HH:MM:SS`, the microseconds without their trailing zeros (`10:00:00`,
    `10:00:00.5`; it was `10:00:00.000000`);
  - an INTERVAL as DuckDB's `IntervalToStringCast`: years and months, days, then the time with its own sign
    (`1 year 2 months`, `1 day`, `1 day 01:00:00`, `-1 day -01:00:00`, `00:01:30`, `00:00:00`; it was ISO 8601,
    `P1D`);
  - a REAL with the digits DuckDB's fmt 6.1.2 writes (`RealDigits`): Grisu's shortest digits for the REAL, or, where
    Grisu cannot decide, fmt's fallback, which reads the value as a DOUBLE and gives the DOUBLE's shortest digits
    (`395609.125`, where the REAL's shortest are `395609.12`, which DbspNet wrote). The cached powers of ten are
    computed as fmt's table is.
  The other dialects keep DbspNet's text.

## Representation and costs

- **Resolved.** Every spelling of a list aggregate resolves to `list_aggregate(list, 'name', extras…)` with the
  aggregate's first name (`mean` is `avg`, `group_concat` is `string_agg`), so two spellings are one expression for
  `Resolver.ResolvedExprEqual` and `PlanCse`. `list_grade_up` carries its options as BOOLEAN literals, `list_zip` its
  truncate flag as a last argument (false where none is given), the series their defaults as literals.
- **Compiled.** Structurally only: the functions have no typed lowering, so a query with one falls back, as one with
  a LIST does. A list aggregate compiles once to a delegate over a list's elements (`ListAggregate.Build`), called for
  each row; the structural functions are `ListValues` methods over boxed values.
- **Costs.** A fold through DbspNet's aggregator allocates a one-cell row per element and the aggregator's state (an
  exact DOUBLE sum two accumulators of 288 bytes); `median`, `mad`, `mode`, `entropy`, `list_intersect`,
  `list_unique` and `list_has_all` copy or hash the elements (a one-cell row each, SQL equality: NaN equals NaN, -0.0
  equals 0.0), `list_grade_up` sorts positions. Each is linear in the list or n·log n; none keeps state between rows.
  A function of a row's list is a pointwise map, so it runs in any operator a scalar function runs in.

## Differences from DuckDB

- **DOUBLE sums are exact.** `list_sum` and `list_avg` of DOUBLEs add exactly and round once, as DbspNet's `SUM` and
  `AVG` do under `ExactDoubleSums` and in loops; DuckDB adds from the left. `list_sum([1e20, 1, -1e20])` is 1 (DuckDB
  0), `list_sum([0.1::DOUBLE, 0.2, 0.3])` 0.6 (DuckDB 0.6000000000000001). With values whose partial sums are exact
  they agree.
- **The variance is exact.** `list_var_samp`, `list_var_pop`, `list_stddev_samp`, `list_stddev_pop` (and `variance`,
  `stddev`) compute from exact moments, rounded once; DuckDB's Welford update can differ in the last digit:
  `list_var_samp([1, 2, 4])` is 2.3333333333333335 (DuckDB 2.333333333333333), `list_var_samp([1.5, 2.5, 4.0])`
  1.5833333333333333 (DuckDB 1.5833333333333335).
- **Types and values follow DbspNet's aggregates**, which differ from DuckDB's here (the regular aggregates' types and
  rules):
  - `list_sum` of an integer outside `SqlDialect.DuckDb` is a BIGINT, `list_avg` of one under `SqlDialect.Feldera` an
    integer; `list_sum` of a `DECIMAL(p, s)` outside `SqlDialect.DuckDb` is a `DECIMAL(p, s)`, `list_avg` of one a
    DECIMAL of its type. Under `SqlDialect.DuckDb` both are DuckDB's since 2026-12-20: `list_sum([9.9::DECIMAL(2,1),
    9.9::DECIMAL(2,1)])` is the `DECIMAL(38,1)` 19.8, `list_avg([1.5, 2.0])` the DOUBLE 1.75, `list_avg([1,
    2]::DECIMAL(10,0)[])` 1.5, and a sum of 39 digits DuckDB's `Overflow in SUM of DECIMAL: the result does not fit in
    DECIMAL(38)`.
  - `list_avg` of a DATE, TIMESTAMP, TIME or INTERVAL is refused (DbspNet's `AVG` takes numbers; DuckDB averages
    times).
  - `list_min` and `list_max` of values SQL holds equal (0.0 and -0.0) keep the first, as DbspNet's `MIN` and `MAX` do;
    DuckDB keeps the last (`list_min([0.0, -0.0])` is 0.0 here, -0.0 in DuckDB).
- **TINYINT and SMALLINT are INTEGERs** in DbspNet, so `list_bit_and` of a `TINYINT[]` is an INTEGER (DuckDB's a
  TINYINT).
- **`list_median` of an INTERVAL** is refused (DbspNet's intervals are year-month or day-time; DuckDB's mix months,
  days and microseconds). A decimal literal is a `DECIMAL(38, s)` here (`docs/design-hugeint.md`), so it interpolates
  in 128 bits: `list_median([-1.1, -1.2])` is -1.2, where DuckDB's `DECIMAL(2,1)` gives -1.1; with the precision
  written out they agree. A `list_mad` of times is an `INTERVAL DAY TO SECOND` (DuckDB's an INTERVAL of days and
  microseconds).
- **`list_entropy`** adds its terms in the order the values first occur; DuckDB adds them in its hash table's order,
  so with three or more distinct values the last digit can differ.
- **`list_approx_count_distinct`** is DbspNet's HyperLogLog. Both are exact for a few values; past a few dozen
  distinct values the estimates differ (DuckDB gives 102 for `range(100)`). A list of LISTs or STRUCTs is refused
  (DbspNet's sketch hashes none).
- **`list_string_agg` and `array_to_string` of LISTs or STRUCTs** are refused: DbspNet casts no LIST or STRUCT to
  VARCHAR (DuckDB writes `[1, 2]`).
- **The online moments** (`list_kurtosis`, `list_kurtosis_pop`, `list_skewness`, `list_sem`) and every median and
  `mad` give DuckDB 2.0.1's digits as its reference build computes them (the tests' expected values are its).
  DuckDB.NET's native build of 2.0.1 rounds differently in the moments, so it differs from both in the last digit for
  some inputs (`list_kurtosis([3, 2147483647, -2147483648, 3])` is 1.4999999999999973 here and in the reference,
  1.4999999999999982 there).
- **An INTERVAL's text** writes a day-time interval's whole days as days: DuckDB keeps a count of days apart from
  its microseconds and DbspNet does not, so `INTERVAL '25' HOUR` is `1 day 01:00:00` here (DuckDB `25:00:00`) and
  `INTERVAL '1' DAY - INTERVAL '1' HOUR` is `23:00:00` (DuckDB `1 day -01:00:00`). Days, differences of timestamps
  and spans under a day agree.
- **`list_unique`** is a BIGINT; DuckDB's is a UBIGINT, which DbspNet does not have.
- **`repeat(NULL, n)`** is an untyped NULL; DuckDB's is a BLOB, which DbspNet does not have.
- **Sizes.** A list or string holds at most .NET's largest array (2147483591 elements or bytes); DuckDB holds more,
  so a `repeat`, `list_resize` or series between that and DuckDB's own limit is refused here with an
  `OverflowException`.
- **`array_value`** gives a LIST, typed `INTEGER[]`; DuckDB's is a fixed-size ARRAY, `INTEGER[3]`. DbspNet has no
  ARRAY type. A LIST of the same elements gives the same value under every operation DbspNet has (comparison,
  indexing, slicing, `len`, `||`, the list functions, casts to a LIST), so it does not mislead; only the type's name
  differs, and DuckDB's refusals of ARRAYs of different sizes (in a comparison or a `UNION`) do not happen here.
- **`array_pop_back` and `array_pop_front`** take lists only; DuckDB's macros slice a string too.
- **Constants are literals.** `list_aggregate`'s name, `string_agg`'s separator, `list_grade_up`'s options and a
  TUPLE's position must be literals; DuckDB folds a constant expression (`'su' || 'm'`, `1 + 0`) first.
- **Argument types DuckDB casts implicitly** are refused here where DbspNet does not cast them: a string literal as
  `generate_series`'s, `range`'s or `list_resize`'s number (`generate_series('3')`, `list_resize(l, '3')`). The
  TIMESTAMP WITH TIME ZONE forms of the series are not built (DbspNet has no such type).
- **Errors.** DuckDB's Invalid Input errors raise an `ArgumentException`, its out-of-range errors an
  `OverflowException` (a data error, `docs/design-data-errors.md`), with DuckDB's messages. A `list_resize` past .NET's
  largest array is an `OverflowException` naming the size (DuckDB: `Cannot resize vector to 512.0 GiB`).
- **Division** in a lambda over a list, and so in the values a list function folds, is DuckDB's under
  `SqlDialect.DuckDb` since 2026-12-20 (`SqlDialect`'s remarks): `list_sum(list_transform(l, lambda x: x / 4))` sums
  DOUBLEs, `//` is the integer quotient, `%` of DECIMALs has DuckDB's width. In the other dialects `/` of two
  integers is their quotient (DuckDB's `//`), as everywhere there.
- **Grouping by another spelling.** A GROUP BY key matches a select item by its text, so `SELECT list_aggregate(l,
  'count') … GROUP BY list_count(l)` is refused, as DuckDB refuses it.

## Tests

- `Sql/ListFunctionTests`: every aggregate under each of its names with DuckDB 2.0.1's values (146 expressions;
  DuckDB's digits for the medians, the online moments and the HUGEINT conversions, near BIGINT's and HUGEINT's ends
  too), the answers DbspNet gives on purpose, every structural function with DuckDB's values (132 expressions), the
  types, fifty-nine refusals with DuckDB's messages, the run-time errors on every engine, and twenty-eight queries
  putting the functions where expressions are moved, renumbered and shared (WHERE, filters pushed below projections,
  GROUP BY keys and aggregates over a group's list, HAVING, join keys and conditions, lambdas and comprehensions,
  UNNEST in a select list and in FROM, ORDER BY with a LIMIT, DISTINCT, correlated scalar and IN subqueries, windows,
  the moments of a DECIMAL, `WITH RECURSIVE`), each computed on six engines (typed-first, structural, spine,
  optimized, batch oracle, program), which must agree; two loops over steps of inserts and deletes against the oracle;
  spellings deduplicated; a program on two workers sharded by keys the functions compute.
- `EndToEnd/ListFunctionsDuckDbTests`: twenty-five queries against DuckDB 2.0.1 (through DuckDB.NET) after every step
  of random histories of inserts and deletes on two tables (lists of INTEGERs and BIGINTs at their types' ends, of
  DOUBLEs, text, BOOLEANs, lists and structs; NULL, empty, NULL elements, duplicates), on four compile paths, each
  column's type checked against DuckDB's `DESCRIBE`; a step DuckDB refuses with its error for a NULL among
  `list_select`'s indexes or `list_where`'s mask must be refused by every path. The variance, the entropy and the
  online moments are compared to twelve digits (above); DuckDB's side casts `list_unique` to BIGINT and `array_value`
  to a LIST, and reads `list_zip`'s TUPLEs cast to named structs (DuckDB.NET reads a TUPLE's unnamed fields as one)
  while its types are checked as DuckDB gives them. Three of them read DECIMALs past 2^53 as DOUBLEs and take their
  medians in DuckDB's storage widths, and write REALs, TIMEs and INTERVALs (days, minutes under an hour, months) as
  text.
- `EndToEnd/CastsToFloatAndTextDuckDbTests`: random DECIMALs of every precision from 1 to 38, each with three scales,
  cast to DOUBLE and REAL and compared with DuckDB's bit for bit, and decimals just off the midpoint between two
  REALs, which only a single rounding gets right; random REAL bit patterns (subnormals among them),
  TIMEs, differences of timestamps and spans of days and months written as text; each on the typed and structural
  paths and the batch oracle.
- Mutants: the `listfn-*` entries of `tests/mutants/sql.toml`.
