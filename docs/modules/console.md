# Console shell (`satsavi`)

**Purpose.** An sqlite3-style command-line shell over the public API:
argument parsing, an interactive REPL, script and stdin execution, dot
commands, and result rendering in seven output modes. It is a thin client;
all SQL goes through `SatsaviConnection.CreateCommand` and `ExecuteReader`.

**Folder / namespace.** `src/SatsaviDB.Console/` (assembly name `satsavi`),
namespace `SatsaviDB.Cli`. Files: `Program.cs` (top-level
`return Shell.Run(args);`), `Cli/Shell.cs`, `Cli/Renderer.cs`,
`TrimmerRoots.xml`, `SatsaviDB.Console.csproj`.

**Depends on / used by.** Project reference to `src/SatsaviDB`, public
API only (`SatsaviConnection`, `SatsaviCommand`, `SatsaviDataReader`).
Included in `SatsaviDB.slnx`. No tests reference it (searched
`tests/` for `SatsaviDB.Cli` and `Shell`).

## Invariants

- One `SatsaviConnection` per shell (`Shell._conn`). `.open` and
  `OpenDatabase` dispose the old connection before opening the new one.
  `Shell.Dispose` closes the output file and the connection.
- Every statement runs through `Shell.ExecuteOne`: `CreateCommand(sql)` then
  `ExecuteReader()`, even for DDL/DML. When `FieldCount == 0` it prints
  `_conn.Changes` (interactive mode only, when > 0).
- Input is split into statements client-side by `Shell.SplitStatements`,
  which knows about `'...'`/`"..."` quotes and `--` comments only (not `/* */`
  or `CREATE TRIGGER ... BEGIN ...; END` bodies).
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
   `-cmd X`, `-b/--batch`, `--bail`, `--echo`, `--timer`,
   `--header/--no-header`, mode flags (`--box`, `--table`, `--csv`, `--json`,
   `--list`, `--column`, `--line`), `--separator`, `--nullvalue/--null`,
   `--version`, `-h/--help`. Unknown dash options are ignored silently.
2. Open the database; on failure print the error and exit 1.
3. Run each `--init`/`-cmd` value as a **file** (`RunFile`), then each exec
   SQL (`RunStatement`).
4. If there was exec SQL, `--batch`, or stdin is redirected: run stdin
   (`RunStream`) when redirected, then exit. Otherwise start `Repl`.
5. `Repl`: a line starting with `.` (outside a statement) is a dot command.
   SQL accumulates until a line ends with `;` or a blank line is entered.
6. `RunStream` (files, stdin): skips lines starting with `--`, runs dot
   commands, flushes SQL on a trailing `;`.
7. Errors print `Error: <message>`. `RunStatement` returns `!_bail`, so the
   process exits 1 on error only when `--bail`/`.bail on` is set.

Dot commands (`HandleDotCommand`): `.quit/.exit/.q`, `.open`, `.databases`,
`.tables [LIKE]`, `.schema [TABLE]`, `.indexes [TABLE]`, `.mode`, `.headers`,
`.separator`, `.nullvalue/.null`, `.width`, `.timer`, `.echo`, `.bail`,
`.output [FILE|stdout]`, `.once FILE`, `.read FILE`, `.import FILE TABLE`,
`.dump [TABLE]`, `.print`, `.show`, `.version`, `.help/.h`. `.tables`,
`.schema` and `.indexes` query `satsavi_master`.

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
process-wide state (see `docs/modules/api.md`) applies.

## Tests

None. `Shell` and `Renderer` have no automated tests. Manual check:
`dotnet run --project src/SatsaviDB.Console -- -e "SELECT 1"`.

## How to change it

- **Add a dot command:** add a `case` in `Shell.HandleDotCommand`, a line in
  `PrintDotHelp`, and quote any user value that goes into SQL (see risks).
- **Add a CLI option:** add a `case` in `Shell.Execute` and a line in
  `PrintHelp`.
- **Add an output mode:** extend `OutputMode`, add a `Render*` method and a
  `switch` arm in `Renderer.Render`, plus the `.mode` mapping and a
  `--flag` in `Shell`.

## Known issues and risks

- **`-cmd` runs a file, not a command.** `PrintHelp` documents
  `-cmd DOT_CMD  Run a dot command at startup`, but `Execute` adds it to
  `initCmds`, which is run with `RunFile`.
- **Unescaped identifiers in dot commands.** `.tables` (LIKE filter),
  `.schema` and `.indexes` put arguments into SQL string literals without
  doubling quotes. `.import` puts `TABLE` inside `"..."` without escaping.
  `.dump` escapes correctly.
- **`.dump` ordering.** Schema is emitted `ORDER BY type DESC, name`, which
  gives view, trigger, table, index. Views and triggers come before the
  tables they reference. Unverified: whether replaying the dump fails at
  `CREATE TRIGGER`/`CREATE VIEW` time in this engine.
- **SQL errors exit 0 by default.** Without `--bail`, `-e` with a failing
  statement still returns 0.
- **ASCII table mode is mixed.** `RenderAsciiTable` uses `Cells`, which
  always joins with the box character `│`.
- **CSV ignores `.separator` and `.nullvalue`** (`RenderCsv` uses `,` and an
  empty string). JSON writes `double` NaN/Infinity as bare tokens, which is
  invalid JSON (`RenderJson`, `G17` format).
- **Version strings differ.** `--version` prints `1.0.0-preview.1`
  (`ProductVersion`); `.version` prints `satsavi 1.0.0`.
- **Dead code.** `Shell.IsCompleteStatement` is never called.
- **Client-side splitting.** `SplitStatements` splits trigger bodies at the
  inner `;`. The REPL also treats any line ending in `;` as complete, so a
  multi-line `CREATE TRIGGER` cannot be entered interactively. Unverified:
  whether the engine's script path (`SatsaviCommand.TryExecuteScriptNonQuery`)
  would accept the unsplit text.
