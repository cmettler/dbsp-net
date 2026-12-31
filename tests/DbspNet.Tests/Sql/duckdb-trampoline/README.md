# DuckDB's trampoline tests

The `*.test` files are DuckDB's own (`test/sql/cte/trampoline/`), unchanged, from pull request duckdb/duckdb#28461 at
commit `2a346497223fe6f370fb85cfc5e021828a03325f` (2026-12-18, not merged then), under DuckDB's MIT license (`LICENSE`).
They say what `WITH RECURSIVE … USING TRAMPOLINE` means in DuckDB.

`DuckDbTrampolineTests` runs every statement and query on DbspNet and compares each outcome with `outcomes.txt`, one line per
record: `pass`, or `skip` with what DbspNet does not have. With `WRITE_TRAMPOLINE_OUTCOMES` set to this directory
the test writes the file anew; a `FAIL` line in it is a wrong result.
