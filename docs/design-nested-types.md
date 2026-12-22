# Nested types: flattening now, first-class types later

Status: **ROW/struct flattening shipped.** First-class composite types (struct + array)
**deferred** — this note is the reminder of why, and what to build when the time comes.

**Update (2026-12): a first-class STRUCT and LIST are built** (§ STRUCT as a value, § LIST as a
value, below), beside the flattening, which stays for `ROW(...)` column declarations.

## LIST as a value

DuckDB's `LIST`, written `T[]` (Feldera's ARRAY), is one column holding one sequence:

- **Type and value.** `SqlListType(Element)`, elements always nullable; the value is a
  `StructuralRow` of the elements, as a struct's is of its fields, so equality, hashing and order
  are the same: element by element, a NULL element equal to a NULL element and above every value,
  a prefix first (DuckDB's list order). An empty or all-NULL literal has elements of
  `SqlNullType`, `NULL[]`, which unifies with any list.
- **Spellings.** `T[]` in DDL, casts and bindings; `[a, b]`, `ARRAY[a, b]`, `list_value`; `x[i]`
  (1-based, negative from the end, NULL outside), `x[a:b]` (both ends included, clamped);
  `x::T[]` and `CAST` element by element.
- **Functions** (`ListFunctions.cs`, DuckDB's names and NULL rules, Feldera's names as aliases):
  `len`/`length`/`array_length`, `list_contains`/`array_contains`/`list_has`, `list_position`,
  `list_concat`/`array_concat` (a NULL list reads as empty) and `||` (NULL if either is),
  `list_append`, `list_prepend`, `list_sort`/`array_sort`/`sort_array` (NULLs last by default),
  `list_reverse_sort`, `list_distinct` (no NULLs, first occurrence order), `list_reverse`,
  `array_to_string`/`array_join` (an empty list `''`, all NULLs NULL), `flatten`, `range`,
  `list_has_any`/`arrays_overlap`, `list_min`/`list_max`.
- **List aggregates and structural functions** (decided with the user 2026-12-19;
  `docs/design-list-functions.md`): `list_aggregate` and its macros (`list_sum`, `list_avg`,
  `list_median`, `list_mode`, `list_string_agg`, the moments, …), the aggregates DbspNet has
  computed as its aggregates compute them; `list_zip` (TUPLEs, read by position), `list_select`,
  `list_where`, `list_grade_up`, `list_resize`, `list_intersect`, `list_unique`, `list_has_all`,
  `array_has`, `array_pop_back`, `array_pop_front`, `array_value`, `repeat`, and
  `generate_series` and `range` as lists (BIGINTs, or TIMESTAMPs by an INTERVAL).
- **Lambdas** (decided with the user 2026-12-19, lifting the first decision of no lambdas;
  `docs/design-lambdas.md`): `list_transform`, `list_filter`, `list_reduce` and `invoke` under
  DuckDB's names, and the list comprehension `[e FOR x IN l IF c]`, with DuckDB 2.0.1's types,
  NULL rules and refusals. A lambda's body reads the row's columns and the parameters of the
  lambdas around it.
- **Aggregates.** `LIST(x [ORDER BY …])` / `ARRAY_AGG` keep NULLs, as DuckDB does, `DISTINCT`
  once each; `ARG_MIN(a, v, n)` / `ARG_MAX` give the list of the first n. Without an order they
  order by value (DuckDB takes the order it reads). `FILTER` is refused for `LIST`, which keeps
  NULLs, so a filter cannot be read as a NULL value.
- **UNNEST** (`UnnestPlan`, a flat-map, linear): `unnest(x)` in a select list, `UNNEST(x) [AS]
  t[(c)]` in FROM, and DuckDB's `(SELECT unnest(x) AS c) AS t` (Logicanet's spelling of `x in l`),
  each lateral over the FROM items before it; a NULL or empty list gives no row. In a recursive
  loop too.
- **Boundaries.** Pushed as a `StructuralRow` of the elements, checked and encoded like a struct;
  Arrow list columns (offsets, child, validity) both ways.
- **Casts with range checks inside** (2026-12-21). A cast to a list or a struct whose element or field is a
  SMALLINT, TINYINT or UBIGINT (`CAST([k] AS UBIGINT[])`, `CAST({'a': k} AS STRUCT(a UBIGINT))`, `SMALLINT[][]`)
  range-checks each part as the scalar cast does, with DuckDB's message (`Type INT32 with value -1 can't be cast
  because the value is out of range for the destination type UINT64`; `INT16`, `INT8`); a `TRY_CAST` makes the
  failing part NULL (`[NULL, 5]`), as DuckDB does. DbspNet holds those types as INTEGER and HUGEINT, so the check
  rides on the cast (`ResolvedCast.NestedNarrowing`), which before gave `[-1]` and `[100000]`. Under
  `SqlDialect.DuckDb` a scalar cast to SMALLINT or TINYINT gives DuckDB's message too.
- **To VARCHAR** (2026-12-21, under `SqlDialect.DuckDb`). A list or a struct cast to VARCHAR is DuckDB's text of it
  (`NestedToText`): `[1, 2]`, `{'a': 1, 'b': x y}`, `(1, a)` of a tuple and `(a,)` of one of one field, `NULL` for a
  NULL part; each scalar part its own cast to VARCHAR, quoted with `'` where it is empty, starts or ends with a
  blank, is `null` in any case, or holds one of `" ' ( ) , : = [ \ ] { }`, a `'` and a `\` in it escaped with a
  backslash (`'it\'s'`, `'2024-01-01 10:00:00'`); a struct's name always quoted. So `hash` of such a text, Logica's
  `Fingerprint` of a record, is DuckDB's. What differs is a part's own text where it differs from DuckDB's: -0.0
  is `0.0`, an INTERVAL past 24 hours `1 day 02:00:00` ([design-hugeint.md](design-hugeint.md), "Types and
  values that hash shows"). The other dialects still refuse the cast.
- **Parallel programs** (2026-12-20). A list or struct has a partition hash by its content
  (`StablePartitionHash.OfNested`), so a parallel program reads tables with such columns and shards on them
  (GROUP BY, join keys, DISTINCT); a program with a nested key records a partition fingerprint of its own, one
  whose lists and structs are no key the fingerprint of every other program
  ([design-structural-parallel.md](design-structural-parallel.md) §11.2). DuckDB's `hash` of a list or struct is
  DuckDB's bits ([design-hugeint.md](design-hugeint.md), "DuckDB's hash").
- **Tests.** `ListTests` (the type, every function with DuckDB's results, refusals, aggregates),
  `UnnestTests`, `ListsDuckDbTests` (fourteen queries against DuckDB 2.0.1 after every step of
  random histories on four compile paths), `ListSnapshotTests`, and list loops in
  `RecursionAgainstIteratedDuckDbTests`; the list aggregates and structural functions in
  `ListFunctionTests` and `ListFunctionsDuckDbTests`.

## STRUCT as a value

DuckDB's `STRUCT(name type, …)` is one column holding one value (Logica's records, which
Logicanet prints as DuckDB structs):

- **Type.** `SqlStructType` (field names as written, matched without regard to case; every field
  nullable). Under `SqlDialect.DuckDb` a name written as an identifier keeps its case too (`struct_pack(Abc := x)`,
  `{Abc: x}`, `STRUCT(Abc INT)`), as DuckDB keeps it, which its text shows (`{'Abc': 1}`); the other dialects fold
  it to lower case, as every unquoted identifier (2026-12-21, design-hugeint.md). Two struct types that differ only
  in a name's case are equal, as in DuckDB: a cast between them casts nothing and keeps the value's names, and a
  common type takes the names of the first type folded into it, as DuckDB's (`CombineStructTypes`, the left one's):
  COALESCE, GREATEST, LEAST and a list's elements fold from their first value, a UNION's columns from its first
  branch, and a CASE, under `SqlDialect.DuckDb`, from its ELSE, then each WHEN in order, as DuckDB's binder does
  (`CASE WHEN k > 1 THEN {abc: i} ELSE {Abc: k} END` is `{'Abc': …}`; without an ELSE, or with an untyped NULL
  there, the first WHEN's; the other dialects fold from the first WHEN). The names live in the type, not in the
  value, so a plan node or an expression stands for another only where their types are equal with every name spelled
  alike (`SqlType.EqualsExactly`, which `PlanCse` and the resolver's aggregate dedupe use: two branches `{Abc: i}` and
  `{abc: i}` were shared and the second printed the first's names; 2026-12-21). Where DuckDB differs, not followed
  (documented 2026-12-21): a UNION's branch keeps its own names below its top level in DuckDB, a struct inside a LIST
  or a STRUCT (`[{Abc: i}] UNION ALL [{abc: k}]` prints `[{'abc': …}]` for the second branch, `{o: {Abc: i}}` and
  `{O: {abc: k}}` `{'o': {'abc': …}}`; at the top level the union's names), where DbspNet gives every row the union's
  names, as the names live in the column's type; a join on struct equality (`ON a.x = b.y`, x `{abc}`, y `{Abc}`) prints b.y with a.x's names in
  DuckDB, its own here; and within one SELECT DuckDB's optimizer shares expressions that are equal but for a name's
  case (its common-subexpression pass in a projection, its binder's one aggregate for equal aggregates), so
  `CAST({Abc: i} AS VARCHAR), CAST({abc: i} AS VARCHAR)` prints `{'Abc': …}` twice there, and each its own here.
  Its value is a `StructuralRow` of the field values, so equality and hashing are a
  row's, by content: a NULL field equals a NULL field, as in DuckDB, for join keys, `GROUP BY`,
  `DISTINCT`. Ordering (`SqlValueOrder`): field by field, a NULL field above every value, as in
  DuckDB; the spine traces' storage order (`StructuralRowComparer`) recurses into a struct.
- **Spellings.** The type `STRUCT(a INT, b VARCHAR)` in DDL, casts and `WITH MUTUALLY RECURSIVE`
  bindings; constructors `{a: x, 'b': y}` and `struct_pack(a := x)`; field access `s.a`, `t.s.a`
  (a dotted name that names no column, read as a struct column and its fields), `(expr).a`,
  `expr['a']`, `struct_extract(expr, 'a')`; `x::TYPE` casts. The parser maps them onto existing
  nodes (the constructor and the accesses are calls of `$struct`, `struct_extract`,
  `array_extract`), so every walker of expressions sees them as calls; the function registry
  resolves them (`StructFunctions.cs`).
- **Casts and comparisons.** A struct casts to a struct with the same field names, field by
  field; two such structs unify field by field (`TypeInference.CommonComparableType`).
  Comparisons follow the order above; a NULL struct compares NULL.
- **Boundaries.** A pushed value is a `StructuralRow` of the fields (text fields as strings or
  `Utf8String`); the input contract checks its shape and field types. Arrow (snapshots, batches)
  maps it to an Arrow struct of its fields, validity kept (`ArrowSchemaBridge`, `ArrowColumns`);
  `FromArrowType` still rejects Arrow structs, so connectors keep flattening.
- **Not yet.** The typed path (a query with a struct compiles structurally), `row(…)` (DuckDB's
  unnamed tuple), a struct cast to text outside `SqlDialect.DuckDb`, struct functions beyond construction and
  access.
- **Tests.** `StructTests` (types, spellings, refusals, results on both paths and in the oracle,
  the input check), `StructsDuckDbTests` (twelve queries against DuckDB 2.0.1 after every step
  of random histories on four compile paths), `StructSnapshotTests` (restored midway equals
  uninterrupted, a loop included), and struct loops in `RecursionAgainstIteratedDuckDbTests`.

## What ships today

`ROW(field TYPE [NULL|NOT NULL], …)` column declarations (arbitrarily nested) and
multi-level dotted field access (`cm.Customer.ContactInfo.C_PHONE_1.C_CTRY_CODE`). Driven
by ivm-bench's `batch1_customer_mgmt` / `crm_customer_mgmt` (the only nested-data models in
that benchmark), whose every use of a struct bottoms out at a scalar leaf.

## How: flatten at DDL, no runtime struct value

A `ROW` column is expanded at `CREATE TABLE` into one scalar `SchemaColumn` per leaf,
named by its dotted path. `Customer ROW(Account ROW(CA_B_ID BIGINT, …), …)` registers as
scalar columns literally named `customer.account.ca_b_id`, `customer.account.ca_name`, …
Dotted access resolves to those leaves by ordinary name lookup. **The runtime never sees a
struct value** — a table with N leaves is byte-for-byte indistinguishable from one declared
with N scalar columns.

Change sites (all in the parser + resolver front end):

- `Parser/Ast/SqlStatements.cs` — `SqlTypeSpec.Fields` (a `RowFieldSpec` list; null for
  scalars).
- `Parser/Parser.cs` — `ParseRowTypeSpec` (recursive `ROW(...)`); the dotted-path loop in
  `ParseIdentifierExpression` (first segment → qualifier, rest joined by `.` → name);
  `ExpectFieldName` (accepts a keyword as a member name — struct fields like `Value`/`Name`
  legitimately collide with reserved words, and the position is unambiguous).
- `Parser/Lexer.cs` — `Lexer.IsKeywordKind`.
- `Plan/Resolver.cs` — `ExpandRowColumn` (recursive leaf expansion; dedup on full path;
  `TypeInference.FromSpec` called only on scalar leaves).

Everything downstream — `Schema`, `SchemaColumn`, column resolution, the `SqlType`
hierarchy, `TypeInference`, `SchemaFingerprint`, `StructuralRow`, the typed codec, the
expression compiler — is **unchanged**, because a dotted leaf name is an opaque
ordinal-compared string and each leaf is an existing scalar type.

NULL semantics: a leaf is nullable if declared nullable or under any nullable ancestor
struct. A wholly-NULL struct therefore yields a null cell at each leaf, which for a
leaf-access-only workload is indistinguishable from a per-field NULL. Nothing tracks
struct presence separately (nothing needs to).

## What this deliberately does NOT support

- **Selecting or emitting a whole struct** (`SELECT cm.Customer`, or a struct-typed output
  column). A whole-struct reference resolves to no leaf column and errors cleanly — never a
  silent wrong answer. `SELECT *` on a nested table returns the flattened leaves, not
  nested structs (a divergence from Spark, unexercised by ivm-bench).
- **`ROW(...)` value constructors**, struct comparison, struct-returning functions.
- **Arrays / `LIST` of anything.** See below — this is the load-bearing reason the
  first-class path exists.

## Why flattening does not generalize to arrays

A struct is a **product** type: a fixed, statically-known set of fields, so its leaf set is
known at DDL time and can be expanded into fixed columns. An array is a **collection**
type: variable length per row. There is no static leaf set to flatten into. The flattening
trick is specific to product types and does not stretch to arrays — neither a fixed-max
hack nor child-table normalization is a clean generalization.

So arrays force a **genuine runtime collection value in the cell**, which is exactly the
machinery flattening avoids. In Arrow terms: a `StructArray` can be flattened into leaf
child columns, but a `ListArray` cannot — an Arrow-native engine ingesting arbitrary nested
Parquet eventually needs runtime nested values regardless.

**Consequence for sequencing:** if/when arrays (or whole-struct values, or Arrow struct
round-trip) become real requirements, the flattening DDL-expansion is thrown away — but the
parser work (ROW-spec + dotted/element parsing) is reused. Roughly ~80% of today's change
survives; only `ExpandRowColumn` is replaced by keeping a composite type.

## The first-class alternative (build this when arrays or whole-struct values are needed)

Add composite `SqlType`s carried as runtime values. `SqlRowType` and `SqlArrayType` are
siblings on shared scaffolding — build them together rather than one then the other. The
scaffolding, per the scoping done for this note:

| Layer | File | What a composite type needs |
|---|---|---|
| Type system | `TypeSystem/SqlType.cs` | new composite records with a CLR representation + `Name`/`WithNullable`; struct carries an ordered field list, array an element type |
| Inference | `TypeSystem/TypeInference.cs` | `FromSpec` recursion; `CommonComparableType`/`CommonNumericType` either handle or explicitly reject composites |
| Fingerprint | `Plan/SchemaFingerprint.cs` | render fields/element in `Display` so drift detection stays sound |
| Row storage | `Core/Collections/StructuralRow.cs` | a cell may hold a composite value (nested `StructuralRow` for struct, a list for array) |
| Typed codec | `Compiler/TypedRowEmitter.cs` | extend the scalar `IsSupportedClrType` allowlist; emit IL for nested equality/hash |
| Expressions | `Compiler/TypedExpressionCompiler.cs` + a new `FieldAccessExpression` / element-access node | compile member and element access against a runtime value |
| Arrow bridge | `DbspNet.Arrow` | `StructArray` ↔ struct value and `ListArray` ↔ array value, both directions |
| Array-only | — | `UNNEST`, `array_length`, indexing, and the **incremental semantics** of array ops (an element change is a whole-row retract+insert unless normalized) |

The struct half of this is a moderate, contained project; the array half adds the genuinely
hard part (variable cardinality and its IVM implications). Flattening buys the time to defer
all of it until a workload actually needs a composite value, not just leaf access.

## Tests

- `tests/DbspNet.Tests/Sql/ResolverTests.cs` — `RowColumn_*`: flattening to dotted leaves,
  3-level access, whole-struct reference rejected, same-leaf-name-different-path (the
  benchmark's `_VALUE`-in-two-structs) not a false duplicate, true duplicate rejected,
  keyword field names, LATENESS on ROW rejected.
- `tests/DbspNet.Tests/Sql/CompilerTests.cs` — `RowColumn_EndToEnd_*`: push flat data over
  leaf columns, read nested leaves back; NULL-struct yields NULL leaves. Proves the runtime
  is untouched.
