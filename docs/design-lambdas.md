# Lambdas: DuckDB's lambda functions on lists

Status: **built** (2026-12-19). Decided with the user on 2026-12-19: DbspNet follows DuckDB 2.0.1's SQL under
`SqlDialect.DuckDb` (Logicanet runs Logica's programs on it), and the LIST decision "no lambdas"
(`docs/design-nested-types.md`) is lifted. Closures matter: a lambda inside a lambda reads the parameters of the
lambdas around it and the columns of the current row. Lambdas parse and run in every dialect. Where DbspNet does not
give DuckDB 2.0.1's answer, the difference is listed under "Differences from DuckDB".

## Syntax

- **A lambda** is `lambda x: e` or `lambda x, i: e`. The body is a whole expression. A parameter's name is an
  identifier (a quoted one too); a word DbspNet reserves, such as `KEY` or `DATE`, must be quoted, as it must be for
  a column. A name used twice in one lambda is an error. `lambda` before a name always starts a lambda, as DuckDB
  reserves the word there.
- **The deprecated arrow**, `x -> e` and `(x, y) -> e`, is refused with DuckDB's message ("Deprecated lambda arrow
  (->) detected. …"). The lexer reads `->` as one token for that alone.
- **Where.** A lambda is an argument of a lambda function. Anywhere else it is DuckDB's error, "invalid lambda
  expression".
- **In a body**, a subquery (scalar, `IN (SELECT …)`, `EXISTS`) and `UNNEST` are refused with DuckDB's messages
  ("subqueries in lambda expressions are not supported", "UNNEST in lambda expressions is not supported").
- **A list comprehension**, `[e FOR x IN list]` or `[e FOR x, i IN list IF c]`, is the call
  `$list_comprehension(list, lambda x, i: e, lambda x, i: c)`; `$` starts no identifier, so no other spelling
  reaches it. The list is read where the comprehension stands. The element is parsed twice: once to find `FOR`, and
  once more with its names in scope.

## The functions

| Function (other names) | Parameters | Result |
|---|---|---|
| `list_transform(list, lambda x[, i]: e)` (`list_apply`, `array_transform`, `array_apply`, `apply`) | the element; its 1-based index, a BIGINT | the list of `e`; its type is a list of `e`'s |
| `list_filter(list, lambda x[, i]: c)` (`array_filter`, `filter`) | as above | the elements whose `c` is true; `c` is cast to BOOLEAN (a number is true where it is not zero, text by its words) and a NULL keeps nothing |
| `list_reduce(list, lambda a, b[, i]: e[, initial])` (`array_reduce`, `reduce`) | the accumulator; the next element; that element's 1-based index | the fold from the left; its type below |
| `invoke(lambda x, y: e, v, w)` | each of its value's type | `e` |
| `[e FOR x[, i] IN list [IF c]]` | as `list_transform` | `e` of each element whose `c` is true, computed only there; `i` is the index in `list` |

- A NULL list gives NULL, `list_reduce` with an initial value included. NULL elements are passed to the lambda. An
  untyped NULL list (`list_transform(NULL, lambda x: x + 1)`, `[x FOR x IN NULL]`) makes the result an untyped NULL,
  as in DuckDB.
- A condition (of `list_filter`, or a comprehension's `IF`) of a type that casts to no BOOLEAN (a date, a time, a
  timestamp, an interval, a LIST, a STRUCT) is DuckDB's error, "Unimplemented type for cast (DATE -> BOOLEAN)", when
  the call is resolved. An explicit `CAST` to BOOLEAN of such a value is refused the same way, and `TRY_CAST`
  of one is NULL, as in DuckDB. A DECIMAL now casts to BOOLEAN (true where it is not
  zero), as DuckDB casts it.
- `list_reduce` without an initial value starts from the first element, the next element's index 2; an empty list
  is DuckDB's error, "Cannot perform list_reduce on an empty input list" (an `ArgumentException`). With an initial
  value it starts there, the first element's index 1, and an empty list gives the initial value.
- A lambda with too many or too few parameters is refused with DuckDB's messages ("This lambda function only supports
  up to two lambda parameters!", "list_reduce expects a function with 2 or 3 arguments", and `invoke`'s count of its
  values). A list argument that is no list is "Invalid LIST argument during lambda function binding!"; a lambda
  missing or misplaced, or too many or too few arguments, "No function matches the given name and argument types
  'list_transform(INTEGER[], INTEGER)'. …", the arguments' types as DbspNet gives them (DuckDB writes a literal's as
  `INTEGER_LITERAL`, a lambda's as `LAMBDA`).

## Scopes and closures

- **Names.** The parser binds a bare name to the innermost lambda around it that has the parameter, ignoring case,
  as DuckDB does: a parameter hides a column, an inner parameter an outer one. In the AST such a name is a
  `LambdaParameterReference`, never a `ColumnReference`, so nothing that looks for columns (GROUP BY matching, the
  walkers below) can take it for one.
- **Dotted names** stay column references, because DuckDB reads one as a column of the query's own first: `x.a` is
  the column `a` of the query's table `x`, or the field `a` of the query's column `x`. Only where none answers to the
  name is it the field `a` of the parameter `x`, and only after that an enclosing query's column (in a correlated
  subquery's lambda, `e.a` is the parameter's field even where `e` is the enclosing query's table and has a column
  `a`). A parameter that is no STRUCT passes the name on to the enclosing queries, as in DuckDB, and is DuckDB's
  error where none answers to it either; a STRUCT parameter without the field is an error. A column of the query's
  own named as the parameter still wins, and fails if it has no such field.
- **Closures.** A body reads the row's columns, an enclosing query's columns (a correlated subquery's lambda), and
  the parameters of every lambda around it, at any depth.
- **After GROUP BY** a body reads the group's keys and aggregates, as any expression there does. A column that is
  not a key is DuckDB's error. A lambda is matched to a GROUP BY key by its text, its parameters' names included
  (`lambda x: x + 1` is not `lambda y: y + 1`), as DuckDB matches it.
- **Aggregates and window functions** in a body belong to the query: `list_transform(l, lambda x: x + count(*))`
  adds the group's count to each element. Their arguments are read for each row, outside the lambda, so a lambda's
  parameter there is refused: DuckDB's "aggregate functions cannot reference lambda parameters", and for a window
  function DbspNet's "window functions cannot reference lambda parameters" (DuckDB fails with an internal error). A
  lambda inside an aggregate's argument binds its own parameters there.

## list_reduce's type

DuckDB 2.0.1's rule (its `MaybeRebindListReduceLambda` and `ListReduceBind`):

1. The lambda is bound with `a` of the starting type, the initial value's or else the element's, and `b` of the
   element's. Its body's type is `R`.
2. The accumulator is the larger of the starting type and `R`, or DuckDB's error where there is none ("No common
   super type between list element type INTEGER and lambda return type VARCHAR", or "… initial value type …"). A
   body that does not resolve with `a` of the starting type gives its own error instead (`lambda a, b: a || b` over
   integers: DbspNet's `||` takes no number, where DuckDB's casts it to text and then finds no common type).
3. With an initial value, or where the accumulator is not the element's type, the lambda is bound again with `a`
   of the accumulator's type; where a DECIMAL is involved its body is cast to the accumulator.
4. The result's type is the larger of the starting type and the body's; the body, the initial value and, without
   one, the first element are cast to it.

DuckDB stops there and reads `a` with the type it bound, which is wrong where step 4 widened the type. DbspNet binds
again until the types settle, so the accumulator's values always have the type the body was bound with.

The larger of two types is DuckDB's `TryGetMaxLogicalType` (`ListReduceFunction.MaxType`): an integer with a
DECIMAL is a DECIMAL wide enough for both (an INTEGER as 10 digits, a BIGINT as 19, a HUGEINT as 38), two DECIMALs
keep the larger integral part and the larger scale (at most 38 digits), a REAL or DOUBLE takes any number, a BOOLEAN
widens to an integer type (not to a DECIMAL, REAL or DOUBLE: `list_reduce([1, 2, 3], lambda a, b: a > b)` is the
INTEGER 0), lists go element by element, and any other pair unifies as a comparison does.

## Representation

- **AST.** `LambdaExpression(Parameters, Body)` and `LambdaParameterReference(Name)`.
- **Resolved.** `ResolvedLambda(Parameters, Body, Type)`: the parameters' types, the body, and the body's type.
  `ResolvedLambdaParameter(Depth, Index, Type)`: `Depth` counts the lambdas between the reference and the one that
  binds it (0 for the innermost), `Index` is the parameter's position there. The numbering is relative, so a closed
  expression substituted into a body (a projection's expression, a decorrelated column) keeps its meaning, and two
  equal bodies mean the same wherever they stand. The lambda functions are `ResolvedFunctionCall`s whose arguments
  include their lambdas; `list_reduce` without an initial value carries the first element's cast as a third,
  one-parameter lambda where the element's type is not the accumulator's.
- **Resolver.** A call of a lambda function (`ScalarFunctionRegistry.Lambda`, an `ILambdaFunction`) resolves its
  other arguments first, then hands the function `LambdaArguments`, whose `Bind` resolves a lambda's body with the
  parameter types the function chooses, and may be called again (`list_reduce` binds up to five times). The body is
  resolved by the same resolver as the call (a row's, or a group's after GROUP BY), with the parameters in scope in
  `LambdaScope`: a thread-static stack of frames, left in a `finally`, like `SqlDialectMode`. An aggregate's
  arguments and the window functions are resolved behind a barrier frame, which gives the refusal above.
- **Structural compiler.** `ExpressionCompiler` builds against a `Scope`: the row and, for each lambda around, its
  parameters. A lambda compiles to a nested `Expression.Lambda` (`Func<object?, …, object?>`) over boxed
  parameters, which closes over the row and the outer parameters as any C# closure does. `LambdaValues` calls it for
  each element.
- **Typed path.** It has no lambda: `TypedExpressionCompiler` refuses the new nodes and the lambda functions have no
  typed lowering, so a plan with a lambda falls back to the structural path, as plans with STRUCT, LIST and
  HUGEINT do. The batch oracle, the spine, the optimizer's plans and programs compile through the structural
  compiler.

## Where an expression is walked

Each walker of resolved expressions descends into a lambda's body and passes its parameters by:

- `ExpressionRewriter`: `CollectColumnIndices` (column liveness, join sides, pruning), `CountColumnReferences`
  (projection composition: a column read in a body counts twice, as it is read once per element, so a computed
  column is not inlined there), `CollectCorrelationIndices` and `Rewrite` (decorrelation), `ShiftColumnIndices`
  (a filter pushed into a join's right side), `RemapColumnIndices` (narrowing projections), and
  `SubstituteViaProjection` (a filter pushed below a projection, projections composed). The last four now refuse a
  node they do not know instead of passing it by unchanged, which would have left its columns where they were.
- `Resolver.ResolvedExprEqual` (one aggregate for two spellings) and `PlanCse.ExprEqual` (shared subplans) compare
  lambdas by their parameters' types and bodies.

The resolver's walkers of the AST descend into a body where what they look for can be there:
`ExpressionReferencesName` (a CTE's references), `ExprReferencesRank`, `MentionsWindowFunction`,
`CollectWindowFunctions`, `CollectAggregatesInto`, `HasAggregate` and `AstEqual`; the parser's
`SubstituteNamedWindows` too. The subquery collectors and `FindUnnests` do not, as a body holds neither, and
`MentionsNow` does not: `NOW()` in a body is refused where it is resolved, as anywhere outside a temporal filter.
Unchanged, and right as they are: `PlanOptimizer.MayRaise` (a call may raise), `MonotonicityAnalyzer` (no lambda
function is monotone), the decorrelator's and the compilers' top-level patterns.

## Guards

DuckDB evaluates `AND` and `OR` from the left and reads the right operand only where the left does not decide, so a
guard keeps an error away: `len(l) > 0 AND list_reduce(l, lambda a, b: a + b) > 0` raises no "empty input list"
error. DbspNet now does the same on every path. Before, the structural compiler evaluated both operands, and the
typed one both where either was nullable, so a guard protected only some paths. And where the optimizer merges two
filters (`Filter(Filter(x, guard), p)`, a filter pushed below a projection onto another), the inner, earlier
predicate comes first: `guard AND p`. The rows are unchanged; only an error that a guard rules out is no longer
raised. The same holds without lambdas (`k <> 2 AND 10 % (k - 2) = 0`).

## Costs

- A lambda function allocates its result as any list function does: `list_transform` an `object?[]` and a
  `StructuralRow`, `list_filter` and the comprehension a `List` and then those, `list_reduce` nothing of its own.
- Each evaluation of the call builds the lambda's delegate once (a closure over the row and the outer parameters),
  then calls it once per element with boxed arguments; an index is boxed only where the lambda names it.
- No lambda function is linear in anything the engine exploits: each is a pointwise map of its row, so it runs in
  the operators any scalar function runs in.

## Differences from DuckDB

- DbspNet types a decimal literal `DECIMAL(38, s)` (`docs/design-hugeint.md`), and a lambda's parameter keeps the
  type of the value passed to it, so a lambda that computes in DECIMALs can have another precision than DuckDB's
  (`list_reduce([1, 2], lambda a, b: a + b, 0.5)` is a `DECIMAL(38,1)` here, a `DECIMAL(12,1)` in DuckDB); the values
  agree where they fit. Outside `SqlDialect.DuckDb` DECIMAL arithmetic follows SQL Server's precision rules, which cut
  the scale past 38 digits.
- TINYINT and SMALLINT are INTEGERs in DbspNet: `list_reduce([100::TINYINT, 100::TINYINT], lambda a, b: a + b)` is
  200, where DuckDB overflows INT8.
- Division in a body is DuckDB's under `SqlDialect.DuckDb` since 2026-12-20 (`SqlDialect`'s remarks):
  `list_transform(l, lambda x: x / 2)` is a `DOUBLE[]`, `lambda x: x // 2` the integer quotient, and a zero divisor
  of `//` or `%` DuckDB's error naming the body's expression (`(x // z)`). In the other dialects `/` of two integers
  is their quotient, as everywhere there.
- A window function over a lambda's parameter is refused with a message; DuckDB fails with an internal error. An
  aggregate in a body whose argument has a lambda of its own is computed; DuckDB fails with an internal error.
- Where DuckDB reads `list_reduce`'s accumulator with a type other than the one its body was bound with (step 4
  above), DbspNet's value is the one the settled types give.
- The empty `list_reduce` raises an `ArgumentException`, as DuckDB's other Invalid Input errors do in DbspNet
  (`docs/design-list-functions.md`); it is not among the recognized data errors (`ArithmeticException`,
  `FormatException`; `docs/design-data-errors.md`), so a join residual does not defer it.
- A parameter named by a word DbspNet reserves must be quoted (DuckDB takes `lambda key: key`).
- A parameter or an initial value that is an untyped NULL is refused by the functions that require a type
  (`list_reduce(['a', 'b'], lambda a, b: concat(a, b), NULL)` is "CONCAT requires a VARCHAR argument", where DuckDB
  gives a NULL VARCHAR), as `upper(NULL)` and `NULL || 'a'` are refused outside lambdas. Where a function takes one,
  `||` of an untyped NULL and a list is the list's type here and an untyped NULL in DuckDB, so
  `list_reduce([[1], [2]], lambda a, b: a || b, NULL)` is an `INTEGER[]` NULL, a `"NULL"` in DuckDB.
- A parallel program cannot read a table with a LIST column: `StablePartitionHash` hashes no LIST or STRUCT
  value, which predates lambdas. Lambdas over scalar columns run on several workers, sharded by the keys they
  compute.

## Tests

- `Sql/LambdaTests`: eighty-eight values (each function under each of its names, the comprehension, closures and
  the names that hide, struct fields of a parameter, BOOLEAN accumulators, DECIMAL conditions), the types
  (`list_reduce`'s accumulator, untyped NULL lists), thirty-nine refusals with DuckDB's messages, the empty reduce on
  every engine, and fifty queries putting lambdas where expressions are moved,
  renumbered and shared (filters pushed below projections and into joins, pruned and composed projections, GROUP BY
  keys, join keys and conditions, aggregates over and in lambdas, Logicanet's `list_reduce(list(x), lambda a, b:
  a || b)` over text and lists, HAVING, UNNEST, FILTER, VALUES, windows partitioned by and inside lambdas,
  correlated scalar, EXISTS and IN subqueries, ORDER BY with LIMIT, DISTINCT, UNION ALL, a shared CTE,
  `WITH RECURSIVE` and `WITH MUTUALLY RECURSIVE`, dotted names in correlated subqueries, guards), each expected
  value DuckDB's, each computed on six engines (typed-first, structural, spine, optimized, batch oracle, program),
  which must agree; loops also over steps of inserts and deletes against the oracle. Direct checks of the rewriter
  on nested lambdas, of aggregate deduplication and subplan sharing, and of a program on two workers sharded by keys
  lambdas compute.
- `EndToEnd/LambdasDuckDbTests`: twenty-six queries against DuckDB 2.0.1 after every step of random histories of
  inserts and deletes on two tables (lists of integers, of text, of lists and of structs; NULL, empty, NULL
  elements), on four compile paths, each column's type checked against DuckDB's `DESCRIBE`.
- Mutants: the `lambda-*` entries of `tests/mutants/sql.toml`.
