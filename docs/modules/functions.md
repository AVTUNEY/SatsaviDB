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
  X()" (window-only functions are listed in `s_windowFunctions`). A scalar
  function with OVER is "X() may not be used as a window function"; FILTER on a
  window-only function is rejected.
  `NameResolver.CheckFunctionCall` also rejects `likelihood(X, Y)` unless Y is
  a REAL literal in [0.0, 1.0] (not an integer, a negative, a parameter or an
  expression): "second argument to likelihood() must be a constant between 0.0
  and 1.0", as SQLite's `exprProbability`.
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
  `__total_distinct`, `__avg_distinct`, and `group_concat`, `json_group_array`,
  `median`, `first` and `last` to the wrappers `__distinct_<name>`
  (`AggregateFunctions.Distinct.cs`), which keep a `DistinctValueSet` (NULL counts
  as one value, as SQLite's distinct index does) and step the inner aggregate on a
  private `SatsaviAggContext`; `min`/`max` ignore DISTINCT
  (`PhysicalSelectCompiler.AggregateShape.cs`, `DistinctImplementationName`). Every
  variant has `__nocase`/`__rtrim` forms chosen from the argument's collation.
  `NameResolver.CheckFunctionCall` rejects DISTINCT with other than one argument
  ("DISTINCT aggregates must have exactly one argument") and with OVER ("DISTINCT is
  not supported for window functions"); `count(DISTINCT *)` is a
  syntax error (`Sql/AggregateDistinctDifferentialTests.cs`).
- Connection-aware functions read `ctx.Db as SatsaviConnection`: `changes`,
  `total_changes`, `last_insert_rowid`, LIKE case sensitivity
  (`CaseSensitiveLike`), FTS helpers (`fts_match`, `highlight`, `snippet`,
  `bm25`), and JSON document caching (`TryGetCachedJsonDocument`).

## NULL and type conventions

- `DISTINCT` aggregates keep exact `Mem` values (`AggregateFunctions.DistinctValueSet`)
  so equality matches the engine's; hash buckets keep lookups O(1) and an
  equality check inside a bucket keeps hash collisions from dropping values.
- `printf`/`format` are `SqlPrintf` (`SqlPrintf.cs`), a port of SQLite's
  `sqlite3_str_vappendf` for SQL arguments: flags `- + space # ! 0 ,`, width,
  precision, `*`, conversions `d i u x X o p r c s z q Q w e E f g G % n`; an
  unknown conversion stops the output; missing arguments read as NULL. Reals
  are decoded the way `sqlite3FpDecode` does (Dekker double-double scaling to a
  19-digit integer, at most 16 significant digits, 26 with `!`). The format
  text ends at its first NUL byte; an empty result with nothing appended is NULL.

- `like` and `glob` (operators and `like(Y, X[, Z])`/`glob(Y, X)` calls, which
  `Parser.IsPatternFunctionCall` parses although LIKE/GLOB/REGEXP are keywords)
  return 0 when the pattern or the subject is a BLOB (SQLite's
  `SQLITE_LIKE_DOESNT_MATCH_BLOBS` build, as in the reference library), then fail
  with "ESCAPE expression must be a single character" for an ESCAPE that is not
  one UTF-8 character, then return NULL when the pattern, the subject or the
  ESCAPE argument is NULL (`LikeFunc`, `GlobFunc`).
- JSON lookup paths (`json_extract`, `json_type`, `json_array_length`, `->`, `->>`)
  follow SQLite's grammar (`JsonFunctions.ParseLookupPath`): `$` then `.key`,
  `."quoted key"`, `[N]`, `[#]` or `[#-N]` (parts with `index < 0` count from the
  end: `-(N + 1)`). Anything else fails with "bad JSON path: 'P'"; a NULL JSON
  argument returns NULL before paths are checked and a NULL path returns NULL.
  Only valid paths enter `s_pathCache`. `->` and `->>` are the functions `"->"`
  and `"->>"` (`JsonArrow`), which first expand SQLite's abbreviated paths
  (`AbbreviatedPath`: integer `N` to `$[N]` or `$[#N]`, an alphanumeric label to
  `$.label`, `[N]` to `$[N]`, any other text to `$."text"`). `json_array_length`
  returns 0 for JSON that is not an array (numbers included) and NULL when the
  path finds nothing. `json_set`/`json_insert`/`json_replace`/`json_remove`/
  `json_array_insert` still use the older lenient `ParsePath`.
- Most scalar functions return NULL when the first argument is NULL
  (`IsNull(args[0])` check at the top, for example `Abs`, `Sign`, `Math*`,
  `Length`, `Soundex`). Exceptions: `coalesce`, `ifnull`, `nullif`, `iif`,
  `typeof` (returns `"null"`), `concat` (skips NULLs), `concat_ws` (skips NULL
  values, but a NULL separator gives NULL), `randomblob`, `zeroblob`.
- Numeric coercion follows `sqlite3_value_double`/`_int64`/`_numeric_type`
  (`SqlNumericText.cs`): `Dbl`, `Int64` and `ParseDouble` read the longest
  numeric prefix of text or blob bytes after leading spaces (`'-7x'` is -7,
  `'abc'` is 0), reals convert to integers with saturation, and `NumericType`
  classifies text as INTEGER/REAL only when the whole value (spaces allowed)
  is a number. `Str` formats reals with `VdbeMem.FormatDouble`, SQLite's
  `%!.15g` (`2.0`, `1.0e+15`, `-0.0` as `0.0`).
- Math functions (`Math1`, `Math2`, `MathLogOf`) return NULL unless every
  argument has a numeric type, and NULL for a NaN result or a logarithm of a
  value <= 0 (`log(B, X)` also needs `ln(B) > 0`). `ceil`/`floor`/`trunc`
  return an INTEGER argument unchanged; `sign` returns an INTEGER; `mod`
  returns REAL. `abs(-9223372036854775808)` fails with "integer overflow".
  `round` returns NULL for a NULL digit count, rounds through `%.Nf` text like
  SQLite and leaves values beyond 2^52 untouched.
- String functions follow SQLite's byte rules: `substr` counts UTF-8
  characters for text and bytes for blobs and uses SQLite's start/length
  arithmetic (`SubstrRange`, shared with the executor's ASCII fast path);
  `lower`/`upper` fold ASCII only; one-argument `trim` removes spaces only;
  `replace` and the trim functions return NULL for a NULL argument; `char`
  maps out-of-range code points to U+FFFD; `unhex` returns NULL for an odd
  digit pair or a character not in the pass set; `hex(NULL)` is `''`;
  `quote(real)` is `%!0.15g`, or `%!0.20e` when that does not round-trip;
  `unistr_quote` quotes like `quote` and wraps text with control characters in
  `unistr('...')`; scalar `min` keeps the last of equal values, `max` the first.
- `MemCompare` orders NULL < numeric < text < blob, compares text as raw
  UTF-8 bytes (binary collation) and blobs bytewise. It is used by
  `nullif`, `min`/`max` and DISTINCT sets.
- `sum`, `total` and `avg` share `SumAccumulator` (`SumAccumulator.cs`, the
  `SatsaviAggContext.Sum` field, also used by every executor fast path:
  fused, rowid-join and group aggregates), a port of SQLite 3.43+ `SumCtx`:
  an exact `long` while every value is an integer (text that is an integer
  counts as one), then Kahan-Babuska-Neumaier compensated summation
  (`Step`; integers of magnitude 2^52 or more are added in two parts, as
  `kahanBabuskaNeumaierStepInt64` does). An integer overflow switches to the
  compensated sum and sets `Overflow`; a later non-integer value clears it.
  `sum` fails with "integer overflow" while it is set (`SumIntegerOverflow` in
  the fast paths), otherwise returns the integer or `RealSum + Error` (the error
  term is dropped when it is not finite). `total` and `avg` never fail and use
  the same value as a REAL; `avg` divides by the non-NULL count. `Remove` is the
  window inverse (`sumInverse`).
  Aggregates over zero non-NULL rows: `sum` returns NULL, `total` 0.0,
  `count` 0.
- Date/time functions are a port of SQLite's `date.c` (`SqliteDateTime`):
  the value is `IJD`, milliseconds since Julian day 0, valid from
  -4713-11-24 to 9999-12-31 23:59:59.999. A numeric argument (INTEGER, REAL or
  text that is a whole number) is a Julian day number when it is in
  [0, 5373484.5), otherwise only `unixepoch`/`auto` (first modifier only) can
  give it a meaning; `julianday` keeps it a Julian day. Text follows
  `parseYyyyMmDd`/`parseHhMmSs` (out-of-range days such as 2023-02-31 are
  normalised, `T`, `Z` and `+HH:MM` accepted; `today` is not a value), and the
  modifiers are SQLite's: `NNN unit[s]`, `+/-HH:MM[:SS.SSS]`,
  `+/-YYYY-MM-DD[ HH:MM]`, `start of day|month|year`, `weekday N`, `floor`,
  `ceiling`, `subsec`, `localtime`, `utc`. An unknown modifier makes the result
  NULL. `now` is `DateTimeOffset.UtcNow` at each call (SQLite fixes it per
  statement). `localtime`/`utc` use `TimeZoneInfo.Local` for years 1-9999
  (`TryLocalOffset`); SQLite maps other years onto a nearby one.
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
| `DateTimeFunctions`, `SqliteDateTime` | `DateTimeFunctions.cs`, `SqliteDateTime.cs` | date, time, datetime, julianday, unixepoch, strftime, timediff, current_* over SQLite's date.c algorithms |
| `JsonFunctions` | `JsonFunctions.cs` | json/jsonb families (jsonb names alias the text-JSON implementations) |
| `JsonValueWriter` | `JsonValueWriter.cs` | Writes the closed set of CLR values the JSON functions produce (null, bool, integers, reals as round-trip text, strings, lists, string-keyed maps) without reflection metadata (trim/AOT safe). Strings are escaped like SQLite's `jsonAppendString`: `\"`, `\\`, `\b \f \n \r \t`, other controls as lower-case `\u00xx`, everything else verbatim |
| `SqlNumericText` | `SqlNumericText.cs` | SQLite text-to-number rules for function arguments |
| `SqlPrintf` | `SqlPrintf.cs` | SQLite `printf` formatter over UTF-8 bytes |
| `SumAccumulator` | `SumAccumulator.cs` | sum/total/avg state: exact integer sum, then compensated REAL sum |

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
| `[ThreadStatic] _utilitySb`, `_ftsSnippetSb`, `_jsonObjSb`, `_jsonSb` | `BuiltinFunctions.Utility.cs`, `.Pattern.cs`, `AggregateFunctions.cs`, `JsonFunctions.cs` | Scratch `StringBuilder`s | reused per call | per thread; may briefly hold text from any DB |
| `[ThreadStatic] _pathStringCache`, `_pathStringCacheNext` | `JsonFunctions.cs` | UTF-8 JSON path bytes to string | ring overwrite | per thread; path strings only |
| `JsonFunctions.s_pathCache` | `JsonFunctions.cs` | Parsed JSON paths, first 256 distinct paths only, never evicted | never | yes; paths only |
| `SqliteDateTime.s_digitLimits`, `s_units` | `SqliteDateTime.cs` | Read-only parse tables | never | yes; constants |

Per-connection (not static): the last parsed `JsonDocument`
(`SatsaviConnection.TryGetCachedJsonDocument`) and the last FTS match set
(`CacheFtsMatch`), both cleared on dispose or data change.

## Tests

`tests/SatsaviDB.Tests/Sql/FunctionTests.cs`,
`Sql/JsonStreamingCursorTests.cs`, `Sql/WindowTests.cs`,
`Sql/SqliteDifferentialTests.cs`, `Sql/SqliteSemanticDifferentialTests.cs`,
`Sql/CoreGapProbeTests.cs`, `Sql/FtsIndexTests.cs`,
`Sql/ScalarFunctionDifferentialTests.cs` (function x value matrix against SQLite),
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
- Functions that SQLite does not have (`first`, `last`, `char_length`,
  `soundex`, `charindex`, `lpad`, ...) are accepted as extensions.
- **JSON input.** Text that `System.Text.Json` cannot parse is converted from JSON5 to RFC 8259 text by
  `Json5Text.TryConvert` (comments, unquoted and single-quoted keys/strings, trailing commas, hex, `+`, leading
  or trailing `.`, Infinity/NaN, JSON5 escapes, written the way SQLite normalizes them: `\v` becomes `\u0009`
  like SQLite); input that is neither fails with `malformed JSON` (`TryParseJson`, `ParseJsonInput`,
  `TryGetStrictJson` before the reader fast paths, `SatsaviConnection.TryGetCachedJsonDocument`,
  `OpenJsonTableCursor`). Strict JSON is still parsed directly, so the conversion costs nothing for it. JSON
  text results are minified outside strings (`MinifyJson`), as SQLite returns them.
- `json_valid(X, FLAGS)` follows SQLite: NULL gives NULL, FLAGS must be 1..15, 0x01 accepts RFC 8259 text,
  0x02 JSON5 text, 0x04/0x08 check a BLOB superficially/strictly as JSONB (`JsonbValidity`, a port of
  SQLite's `jsonFuncArgMightBeBinary`/`jsonbValidityCheck`); a BLOB that is not JSONB is read as text.
- `json_each`/`json_tree`: a scalar root (or a path to a scalar) gives one row (key NULL, fullkey and path the
  root path); `json_tree` always starts with the root row, whose key/path follow SQLite's
  `jsonEachPathLength` (the last path step only when the root is the first child of its parent, otherwise
  everything after `$`). `id` and `parent` are byte offsets in SQLite's JSONB form of the input
  (`JsonbLayout`; an object member's id is the offset of its key). `fullkey`/`path` quote a key unless it is an
  ASCII letter followed by letters and digits, keeping the key's escapes. Path keys are compared after decoding
  escapes (`JsonPathKey`), and the first of duplicate keys wins.
- Window SUM/TOTAL/AVG use `SumAccumulator` like the plain aggregates
  (planning/windows.md); the streaming window fast paths still add naively.
- `round` clamps digits to 0..30 (as SQLite does).
- **Shared `Random`.** `BuiltinFunctions._rng` is a static `System.Random`
  used from any thread (`FnRandom`, `RandomBlob`); `System.Random` instances
  are not thread-safe.
