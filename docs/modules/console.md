# Console shell (`satsavi`)

**Purpose.** An sqlite3-style command-line shell over the public API:
argument parsing, an interactive REPL, script and stdin execution, dot
commands, and result rendering in seven output modes. It is a thin client;
all SQL goes through `SatsaviConnection.CreateCommand` and `ExecuteReader`.

**Folder / namespace.** `src/SatsaviDB.Console/` (assembly name `satsavi`),
namespace `SatsaviDB.Cli`. Files: `Program.cs` (top-level
`return Shell.Run(args);`), `Cli/Shell.cs`, `Cli/SqlStatementSplitter.cs`,
`Cli/Renderer.cs`, `TrimmerRoots.xml`, `SatsaviDB.Console.csproj`.

**Depends on / used by.** Project reference to `src/SatsaviDB`, public
API only (`SatsaviConnection`, `SatsaviCommand`, `SatsaviDataReader`).
Included in `SatsaviDB.slnx`. `tests/SatsaviDB.Tests` references the project
with `ReferenceOutputAssembly="false"` so `satsavi.dll` is built for
`CliShellContractTests`.

## Invariants

- One `SatsaviConnection` per shell (`Shell._conn`). `.open` and
  `OpenDatabase` dispose the old connection before opening the new one.
  `Shell.Dispose` closes the output file and the connection.
- Every statement runs through `Shell.ExecuteOne`: `CreateCommand(sql)` then
  `ExecuteReader()`, even for DDL/DML. When `FieldCount == 0` it prints
  `_conn.Changes` (interactive mode only, when > 0).
- Input is split into statements client-side by `SqlStatementSplitter.Split`.
  It skips `'...'`, `"..."`, `` `...` `` and `[...]` quoting, `--` and `/* */`
  comments, and inside `CREATE [TEMP|TEMPORARY] TRIGGER` only a `;` right after
  `END` ends the statement (the same rule as `sqlite3_complete`, so a
  `CASE ... END;` inside a trigger body also ends it). `IsComplete` drives
  when the REPL and `RunStream` execute accumulated lines.
- Every value placed into generated SQL goes through `Shell.QuoteLiteral`
  (single quotes doubled) or `Shell.QuoteIdentifier` (double quotes doubled).
- Default database is `:memory:`. The first non-option argument is the
  database path; later non-option arguments are run as SQL.

## Key types

| Type | File | Role |
|---|---|---|
| `Shell` (public, `IDisposable`) | `Cli/Shell.cs` | Options, REPL, `RunStream`, dot commands, `.dump`, `.import` |
| `Renderer` (public static) | `Cli/Renderer.cs` | `Render(reader, mode, separator, nullValue, headers, widths, writer)` |
| `OutputMode` (public enum) | `Cli/Renderer.cs` | `Box` (default), `Table`, `Column`, `Csv`, `Json`, `List`, `Line` |

## Flow

1. `Shell.Execute` parses options: `-e/--exec SQL`, `--init FILE`,
   `-cmd/--cmd COMMAND`, `-b/--batch`, `--bail`, `--echo`, `--timer`,
   `--header/--no-header`, mode flags (`--box`, `--table`, `--csv`, `--json`,
   `--list`, `--column`, `--line`), `--separator`, `--nullvalue/--null`,
   `--version`, `-h/--help`. Unknown dash options are ignored silently.
2. Open the database; on failure print the error and exit 1.
3. Run each `--init` file (`RunFile`), then each `-cmd` value as one command
   (`RunCommand`: a dot command if it starts with `.`, otherwise SQL).
4. If there are exec arguments (`-e` values and extra positional arguments),
   run each through `RunCommand` and stop at the first error; stdin is not
   read. Otherwise, with `--batch` or redirected stdin, run stdin
   (`RunStream`) and exit. Otherwise start `Repl`.
5. `Repl`: a line starting with `.` (outside a statement) is a dot command.
   SQL accumulates until it is complete or a blank line is entered.
6. `RunStream` (files, stdin): skips lines starting with `--`, runs a `.` line
   as a dot command only when no SQL is pending, and executes SQL once a line
   ends with `;` and the accumulated text is complete.
7. Errors go to stderr through `Shell.ReportError`, which counts them. SQL
   errors, unknown dot commands, failed `.open`/`.output`/`.once`/`.import`
   and unreadable files all count. Exit codes follow sqlite3: exec arguments
   stop at the first error and exit 1; stdin and `--init`/`.read` input
   continue after an error unless `--bail`/`.bail on` is set, and the process
   exits 1 if any error occurred. The interactive REPL always exits 0.

Dot commands (`HandleDotCommand`): `.quit/.exit/.q`, `.open`, `.databases`,
`.tables [LIKE]`, `.schema [TABLE]`, `.indexes [TABLE]`, `.mode`, `.headers`,
`.separator`, `.nullvalue/.null`, `.width`, `.timer`, `.echo`, `.bail`,
`.output [FILE|stdout]`, `.once FILE`, `.read FILE`, `.import FILE TABLE`,
`.dump [TABLE]`, `.print`, `.show`, `.version`, `.help/.h`. `.tables`,
`.schema` and `.indexes` query `satsavi_master` with the argument as a quoted
literal; `.import` creates and fills the table through a quoted identifier.

`.dump` (`Shell.DumpDatabase`) writes `BEGIN TRANSACTION;`, then each table's
`CREATE` statement followed by its rows as `INSERT INTO "t" VALUES(...)`, then
indexes, views and triggers, each group in `satsavi_master` rowid (creation)
order, then `COMMIT;`. `.dump TABLE` restricts every group to
`tbl_name = TABLE`. Stored SQL is written without its trailing `;`. Values use
`Shell.FormatSqlLiteral`: integers as is, reals with `R` formatting and a `.0`
when needed (infinities as `1e999`/`-1e999`, NaN as `NULL`), blobs as `X'..'`,
text quoted. sqlite3 orders the last three groups view, trigger, index; this
order lets triggers on views replay after the views exist.

Rendering: box/table/column buffer every row before printing (column widths
are computed from the data); CSV, JSON, list and line stream rows. Colour
(ANSI) is on unless output is redirected, `NO_COLOR` is set, or `TERM=dumb`.

## Trimming and AOT

- `SatsaviDB.Console.csproj` sets `PublishAot=true`,
  `InvariantGlobalization=true` and `TrimmerRootDescriptor=TrimmerRoots.xml`.
  Trim warnings are suppressed only when `PublishAot` is not `true`.
- `TrimmerRoots.xml` keeps the whole `SatsaviDB` assembly
  (`preserve="all"`). Its comment says this is so "user-registered functions
  survive trimming", but there is no public function-registration API
  (`FunctionRegistry` is internal). Unverified: whether the engine still
  needs whole-assembly rooting; the engine itself is marked
  `IsAotCompatible` (`src/SatsaviDB/SatsaviDB.csproj`).
- The shell never calls `SatsaviDataReader.GetSchemaTable` (the only
  `RequiresDynamicCode` member), so it stays AOT-safe.

## Process-wide state

None in the shell beyond `Console.Out`/`Console.In`. The engine's
process-wide state (see `docs/modules/api/README.md`) applies.

## Tests

`tests/SatsaviDB.Tests/Infrastructure/CliShellContractTests.cs` runs the built
`src/SatsaviDB.Console/bin/<Configuration>/net10.0/satsavi.dll` as a child
process (stdin always redirected, `NO_COLOR=1`) and checks `-cmd`, exit codes
with and without `--bail`, quoting in `.tables/.schema/.indexes/.import`,
`.dump` order and replay, and multi-line trigger input. `tools/native-cli-smoke.ps1`
also checks `-cmd` and the exit code of a failing statement on the NativeAOT
binary. `Renderer` output modes have no tests.

## How to change it

- **Add a dot command:** add a `case` in `Shell.HandleDotCommand`, a line in
  `PrintDotHelp`, and quote any user value that goes into SQL (see risks).
- **Add a CLI option:** add a `case` in `Shell.Execute` and a line in
  `PrintHelp`.
- **Add an output mode:** extend `OutputMode`, add a `Render*` method and a
  `switch` arm in `Renderer.Render`, plus the `.mode` mapping and a
  `--flag` in `Shell`.

## Known issues and risks

- **Engine gaps visible through `.dump`.** Triggers are not stored in
  `satsavi_master` (W0.2), so `.dump` cannot emit them; views are stored but
  not loaded on reopen, so a replayed view exists only in the catalog.
  Stored SQL keeps the original text, including `IF NOT EXISTS`.
- **ASCII table mode is mixed.** `RenderAsciiTable` uses `Cells`, which
  always joins with the box character `│`.
- **CSV ignores `.separator` and `.nullvalue`** (`RenderCsv` uses `,` and an
  empty string). JSON writes `double` NaN/Infinity as bare tokens, which is
  invalid JSON (`RenderJson`, `G17` format).
- **Blobs render as `System.Byte[]`** in every mode (`Renderer` formats values
  with `GetValue(i)?.ToString()`), and headers are on by default in every mode
  (sqlite3 turns them off in list mode).
