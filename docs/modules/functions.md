# SQL functions

**Purpose.** Built-in SQL scalar and aggregate functions: core/string/math,
pattern (LIKE, GLOB, FTS helpers), date/time, JSON, and aggregates
(including DISTINCT and window inverse steps). Functions live in one
process-wide registry keyed by name and are called by the VDBE through
delegates over `Mem` registers. There are no user-defined functions through
the public API.

**Folder / namespace.** `src/SatsaviDB/Functions/**`, namespace
`SatsaviDB.Functions`. All types are `internal`.

**Depends on / used by.** Depends on execution value types (`Mem`,
`MemFlags`, `VdbeMem` in `src/SatsaviDB/Execution`), `SatsaviConnection`
(through `SatsaviContext.Db`), `System.Text.Json`. Used by
`Execution/Operations/VdbeExecutor.FunctionOps.cs`
(`ExecuteScalarFunction` and aggregate ops), `Execution/Core/VdbeExecutor.cs`,
`Execution/Aggregation/VdbeExecutor.GroupAgg.cs`, and
`Compiler/Statements/PragmaCompiler.cs` (`PRAGMA function_list` via
`FunctionRegistry.GetAllNames`).

## Invariants

- The registry keeps overloads per name, case-insensitive
  (`FunctionRegistry._funcs`, name -> `FuncDef[]`), like SQLite's
  name + argument-count key. `Register` replaces only an overload with the
  same `NArg` and kind (scalar or aggregate). `FuncDef.MinArgs`/`MaxArgs`
  come from `NArg` (`-1` = any) and are narrowed for variadic built-ins by
  `FunctionRegistry.s_variadicArgRanges` to SQLite's ranges (`substr` 2-3,
  `coalesce` 2+, scalar `max`/`min` 2+, `count` 0-1, ...).
- Registration order is fixed by the static constructor of `FunctionRegistry`:
  `BuiltinFunctions.RegisterAll`, `AggregateFunctions.RegisterAll`,
  `DateTimeFunctions.RegisterAll`, `JsonFunctions.RegisterAll`, then the
  argument ranges.
- Calls are validated at prepare time by `NameResolver.CheckFunctionCall`
  through `FunctionRegistry.CheckCall`: SQLite's "no such function: X",
  "wrong number of arguments to function X()" and "misuse of window function
  X()" (window-only functions are listed in `s_windowFunctions`).
- `max`/`min` with two or more arguments and no OVER are renamed by
  `NameResolver` to `__scalar_max`/`__scalar_min`, so the planner, which
  classifies aggregates by name (`SqlCompilerUtilities.AggNames`), does not
  treat them as aggregates. `StatementSerializer` prints them back as
  `MAX`/`MIN` (`FunctionRegistry.DisplayName`). Scalar min/max return NULL
  if any argument is NULL and keep the first of equal values.
- Scalar dispatch (`VdbeExecutor.ExecuteScalarFunction`) resolves
  `LookupScalar(name, argCount)` and caches it in `op.P4.FuncCache`;
  aggregate ops use `LookupAggregate`. A missing scalar at run time still
  writes NULL (the planner emits a few internal function ops that have no
  scalar implementation, e.g. window function names). Fast paths for
  `length`/`char_length`, `lower`, `upper` and some UTF-8 functions
  (`TryFastUnaryStringFunction`, `TryFastUtf8StringFunction`) run before the
  delegate and match on name.
- Scalar contract: `void (SatsaviContext ctx, Mem[] args)`. Write the result
  through `ctx.Set*` (or `ShallowCopyMem` into `ctx.Result`). `ctx.SetError`
  throws `SatsaviException` (code `Error`). `args` is a rented buffer that is
  usually longer than the call: read the count from `ctx.ArgCount`
  (aggregates: `SatsaviAggContext.ArgCount`), never `args.Length`, and do
  not keep the buffer.
- Aggregate contract: `Step(SatsaviAggContext, Mem[])`,
  `Final(SatsaviAggContext, SatsaviContext)`, optional `Inverse` for sliding
  windows (count, sum, total, avg). State lives in the scalar fields of
  `SatsaviAggContext` (`Long0`, `Long1`, `Double0`, `Bool0..2`) or in
  `UserData`. `Reset` disposes `UserData` if it is `IDisposable`.
- Compiler side: whether a call is treated as an aggregate is decided by name
  in `Compiler/SqlCompilerUtilities.AggNames`, not by the registry. DISTINCT
  aggregates are rewritten to `__count_distinct`, `__sum_distinct`,
  `__total_distinct`, `__avg_distinct`
  (`PhysicalSelectCompiler.AggregateShape.cs`).
- Connection-aware functions read `ctx.Db as SatsaviConnection`: `changes`,
  `total_changes`, `last_insert_rowid`, LIKE case sensitivity
  (`CaseSensitiveLike`), FTS helpers (`fts_match`, `highlight`, `snippet`,
  `bm25`), and JSON document caching (`TryGetCachedJsonDocument`).

## NULL and type conventions

- `DISTINCT` aggregates keep exact `Mem` values (`AggregateFunctions.DistinctValueSet`)
  so equality matches the engine's; hash buckets keep lookups O(1) and an
  equality check inside a bucket keeps hash collisions from dropping values.
- `printf`/`format` treat missing arguments as NULL (0 for `%d`, empty for `%s`).

- `like` and `glob` return NULL when the pattern, the subject or the ESCAPE
  argument is NULL (`LikeFunc`, `GlobFunc`).
- Most scalar functions return NULL when the first argument is NULL
  (`IsNull(args[0])` check at the top, for example `Abs`, `Sign`, `Math*`,
  `Length`, `Soundex`). Exceptions: `coalesce`, `ifnull`, `nullif`, `iif`,
  `typeof` (returns `"null"`), `concat` (skips NULLs), `concat_ws` (skips NULL
  values, but a NULL separator gives NULL), `randomblob`, `zeroblob`.
- Numeric coercion helpers in `BuiltinFunctions.cs`: `Dbl` and `Int64` parse
  text with `Utf8Parser` and fall back to `0`; `ParseDouble` uses invariant
  culture. `Str` formats integers and reals invariantly and decodes blobs as
  UTF-8.
- Integer vs real follows the storage flags: `MemFlags.Int`/`IntReal` give
  integer results where SQLite does (`abs`, `sign`, `sum`). Math functions
  (`ceil`, `floor`, `trunc`, `round`, ...) always return REAL.
- `MemCompare` orders NULL < numeric < text < blob, compares text as raw
  UTF-8 bytes (binary collation) and blobs bytewise. It is used by
  `nullif`, `min`/`max` and DISTINCT sets.
- `sum` keeps an exact `long` until overflow (`checked` add), then switches to
  the `double` accumulator. `total` always returns REAL. `avg` returns REAL.
  Aggregates over zero non-NULL rows: `sum` returns NULL, `total` 0.0,
  `count` 0.
- Date/time functions use UTC (`DateTime.UtcNow` for `now`,
  `current_date`, `current_time`, `current_timestamp`). The `localtime`
  modifier converts with the machine time zone.
- LIKE/GLOB patterns longer than `SatsaviLimits.MaxLikePatternLength`
  (50 000) fail with "LIKE or GLOB pattern too complex"
  (`EnsurePatternLength`).

## Key types

| Type | File | Role |
|---|---|---|
| `FunctionRegistry` | `FunctionRegistry.cs` | Static name to `FuncDef` map; `Register`, `Lookup`, `GetAllNames` |
| `FuncDef` | `FunctionRegistry.cs` | Name, `NArg`, scalar or step/final/inverse delegates, `AggFastKind` |
| `SatsaviContext` | `FunctionRegistry.cs` | Result slot plus `Db`; reused per frame (`_frame.FunctionContext`) |
| `SatsaviAggContext` | `FunctionRegistry.cs` | Aggregate accumulator |
| `BuiltinFunctions` (partial) | `BuiltinFunctions*.cs` | Core, string, math, utility, pattern and FTS scalars |
| `AggregateFunctions` | `AggregateFunctions.cs` | count/sum/total/avg/min/max, group_concat/string_agg, json_group_*, median/percentile*, first/last |
| `DateTimeFunctions` | `DateTimeFunctions.cs` | date, time, datetime, julianday, unixepoch, strftime, timediff, current_* |
| `JsonFunctions` | `JsonFunctions.cs` | json/jsonb families (jsonb names alias the text-JSON implementations) |
| `JsonValueWriter` | `JsonValueWriter.cs` | `Utf8JsonWriter`-based serialisation helpers |

## Flow

The compiler emits a function opcode with the function name in `P4.Z`. At
run time `ExecuteScalarFunction` resolves and caches the `FuncDef`, tries the
name-based fast paths, copies the argument registers into a rented `Mem[]`,
resets the frame's `SatsaviContext` to the result register and invokes the
delegate. Aggregates are resolved the same way in the aggregate and GroupAgg
ops (`fn.ResolvedFunction ??= FunctionRegistry.Lookup(...)`), with `AggFastKind`
enabling specialised count/sum/total/avg/min/max paths.

## Process-wide state

| State | File | Holds | Cleared | Crosses DBs? |
|---|---|---|---|---|
| `FunctionRegistry._funcs` | `FunctionRegistry.cs` | All `FuncDef` overloads (arg ranges set once in the static constructor) | never | yes; code only |
| `FunctionRegistry.s_windowFunctions`, `s_variadicArgRanges` | `FunctionRegistry.cs` | Window-only names and SQLite argument ranges | never | yes; read-only |
| `BuiltinFunctions._rng` | `BuiltinFunctions.cs` | Shared `System.Random` for `random()`/`randomblob()` | never | yes; not thread-safe (see risks) |
| `[ThreadStatic] _utilitySb`, `_ftsSnippetSb`, `_jsonObjSb`, `_jsonSb`, `_strftimeSb` | `BuiltinFunctions.Utility.cs`, `.Pattern.cs`, `AggregateFunctions.cs`, `JsonFunctions.cs`, `DateTimeFunctions.cs` | Scratch `StringBuilder`s | reused per call | per thread; may briefly hold text from any DB |
| `[ThreadStatic] _pathStringCache`, `_pathStringCacheNext` | `JsonFunctions.cs` | UTF-8 JSON path bytes to string | ring overwrite | per thread; path strings only |
| `JsonFunctions.s_pathCache` | `JsonFunctions.cs` | Parsed JSON paths, first 256 distinct paths only, never evicted | never | yes; paths only |
| `DateTimeFunctions._epoch` | `DateTimeFunctions.cs` | Constant | n/a | n/a |

Per-connection (not static): the last parsed `JsonDocument`
(`SatsaviConnection.TryGetCachedJsonDocument`) and the last FTS match set
(`CacheFtsMatch`), both cleared on dispose or data change.

## Tests

`tests/SatsaviDB.Tests/Sql/FunctionTests.cs`,
`Sql/JsonStreamingCursorTests.cs`, `Sql/WindowTests.cs`,
`Sql/SqliteDifferentialTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`,
`Sql/CoreGapProbeTests.cs`, `Sql/FtsIndexTests.cs`,
`Execution/PatternMatchCacheTests.cs`,
`Performance/SorterAndPatternPerformanceTests.cs`.

## How to change it

- **Add a scalar function.** Implement
  `private static void Foo(SatsaviContext ctx, Mem[] args)` in the matching
  `BuiltinFunctions.*.cs` (or `DateTimeFunctions`/`JsonFunctions`), start with
  the NULL check, and register it in that file's `RegisterAll` with
  `R("foo", nArg, Foo)`. Make sure the name is not already registered
  elsewhere, because the registry key is name-only. Validate `args.Length`
  yourself. Add cases to `Sql/FunctionTests.cs` and, if SQLite has the
  function, to the differential tests.
- **Add an aggregate.** Implement step/final (and inverse for window
  support) in `AggregateFunctions.cs`, register it with `A(...)`, **and** add
  the name to `SqlCompilerUtilities.AggNames`, or the compiler will treat it as
  a scalar call. For DISTINCT support, add a `__name_distinct` variant and
  the mapping in `PhysicalSelectCompiler.AggregateShape.cs`.
- **Add a connection-aware function.** Read state through
  `ctx.Db is SatsaviConnection c`; handle `Db == null` (constant folding or
  tests).
- **Make a function non-deterministic.** Unverified: there is no determinism
  flag on `FuncDef`. Check the compiler's constant folding before adding
  time- or random-based functions.

## Known issues and risks

- **Duplicate registration.** `sign` is registered twice with the same
  arity in `BuiltinFunctions.RegisterAll` (the second replaces the first).
- **Function-call syntax for keyword operators.** `like(a, b)`, `glob(a, b)`
  fail to parse (`LIKE`/`GLOB` are keyword tokens); SQLite accepts them.
- Functions that SQLite does not have (`first`, `last`, `char_length`,
  `soundex`, `charindex`, `lpad`, ...) are accepted as extensions.
- **SQLite divergences.** `Abs` maps `long.MinValue` to `long.MaxValue`
  instead of raising integer overflow. `SumStep` silently switches to REAL
  on overflow instead of raising. `Round` clamps digits to 0..30.
- **Shared `Random`.** `BuiltinFunctions._rng` is a static `System.Random`
  used from any thread (`FnRandom`, `RandomBlob`); `System.Random` instances
  are not thread-safe.
- **Culture.** `CurrentDate`/`CurrentTime`/`CurrentTimestamp` call
  `DateTime.ToString("yyyy-MM-dd...")` without `CultureInfo.InvariantCulture`.
  Unverified: output under cultures with non-Gregorian default calendars.
- **Dead helper.** `QueryResultCache.IsLikelyDeterministic` keeps its own
  volatile-function list (`s_volatileFunctions`) but the cache is never
  populated (see `docs/modules/api.md`).
