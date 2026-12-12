# Commands, parameters and readers

Part of the [public API contract](README.md). Ownership and threading rules
are in [connection.md](connection.md).

## Commands

- A `SatsaviCommand` is reusable and executes synchronously. Reusing a command
  and its typed parameters avoids repeated setup allocations.
- `Prepare()` compiles the current `CommandText` for repeated execution. A
  command never re-executes a program compiled against an older schema.
- `ExecuteNonQuery()` returns the number of affected rows. Called with a
  multi-statement script it rejects parameters (`InvalidOperationException`).
- `ExecuteScalar()` returns the first column of the first row, or `null`
  when the statement produces no value.
- `ExecuteReader()` returns a forward-only streaming reader that the caller
  owns and must dispose (see [Reading results](#reading-results)).
- `Transaction` is optional; see
  [transactions-and-durability.md](transactions-and-durability.md#transactions-and-isolation).

## Parameters

- Slots are numbered as in SQLite: `?` takes the next slot, `?NNN` slot NNN,
  each distinct `@name`/`:name`/`$name`/`#name` the next slot at first use; a
  repeated name reuses its slot. Names include the prefix and are
  case-sensitive (`@a`, `:a`, `@A` are three slots).
- A parameter binds to: its `SatsaviParameter(int index, ...)` slot; slot NNN
  for a `?NNN` name; the slot of its exact name; or, unprefixed, the `@`/`$`/`:`
  slot with that name (`InvalidOperationException` if several match, like
  Microsoft.Data.Sqlite). Insertion order does not matter.
- Other parameters fill the lowest unbound slots in insertion order; one with
  a name absent from the SQL only fills anonymous `?` slots. Unbound slots are
  NULL; bindings never carry over between executions.
- Typed setters avoid boxing: `SetInt64`, `SetInt32`, `SetDouble`, `SetText`,
  `SetBlob`, `SetNull` (binds NULL without allocating a value object);
  `SetText(null)`/`SetBlob(null)` bind NULL. Prefer them over the boxed
  `Value` for repeated, performance-sensitive bindings.
- `Value`/`AddWithValue` conversions: `null`/`DBNull` to NULL; `bool`, `byte`,
  `short`, `int`, `long` to INTEGER; `float`, `double`, `decimal` to REAL
  (decimal via `double`); `string` to TEXT; `byte[]` to BLOB. At bind time
  `DateTime`/`DateTimeOffset` become ISO-8601 `"o"` text, `Guid` and anything
  else become `ToString()` text.
- `AddWithValue` allocates and returns a new caller-owned parameter. For
  repeated execution keep that parameter and update it with a typed setter.
- Text and blob values are not copied and stay owned by the caller; do not
  mutate them while the command runs.
- `Parameters.Clear()` and removal never mutate parameters you hold.
  `Parameters[name]` is case-insensitive and returns the first match.

## Reading results

`ExecuteReader()` runs the statement up to the first row, so errors in the
first step surface from `ExecuteReader()`. Call `Read()` before accessing
values: a current row exists only after `Read()` returns `true` and ends at
the next `Read()`. Access without a current row, or `Read()` on a closed
reader, throws `InvalidOperationException`. Dispose the reader before reusing
its command or connection for another operation.

| Getter | Behaviour |
|---|---|
| `GetInt64`, `GetInt32` | Integer as is; real truncated; text parsed; otherwise `0`. `GetInt32` truncates the 64-bit value |
| `GetDouble`, `GetFloat` | Real; integer widened; text parsed; otherwise `0.0` |
| `GetBoolean` | `GetInt64(i) != 0` |
| `GetString` | `null` for NULL; numbers formatted invariantly; cached per row |
| `GetValue`, indexers | `null`, boxed `long`, `double`, `string` or `byte[]`; cached per row; allocates. Prefer typed getters for repeated reads |
| `GetBlob` | New `byte[]` (allocates); `null` for NULL |
| `GetBlobLength`, `GetBytes(i, dest)`, `GetBytes(i, offset, dest)` | Copy into caller storage; the steady state does not allocate |
| `GetColumnType`, `GetDataTypeName`, `IsDBNull` | Storage class of the current value |
| `GetName`, `GetOrdinal`, `FieldCount` | Metadata. `GetName` returns the name with SQLite's spelling (as written for aliases and expressions, declared spelling for columns). `GetOrdinal` returns the first exact match, else the first case-insensitive match (like Microsoft.Data.Sqlite) |
| `Rows()`, `GetValues`, `GetSchemaTable` | Materialising helpers. `Rows()` allocates a dictionary per remaining row and may box values. `GetSchemaTable` allocates a `DataTable` and is marked `RequiresUnreferencedCode`/`RequiresDynamicCode` (not for trimmed or NativeAOT apps) |

Typed getters and span-based reads are the allocation-conscious path.

**Zero-copy UTF-8.** `GetUtf8Span(i)` returns a `ReadOnlySpan<byte>` over
the engine's row buffer. It is empty for NULL and is valid only until the next
`Read()`, reader disposal, or re-execution of the command. Copy it if it must
live longer. `GetUtf8ByteCount(i)` gives its length and
`GetUtf8Bytes(i, [offset,] dest)` copies it into caller storage. For a
non-text value the cell is converted to text in place first
(`VdbeMem.Stringify`). Unverified: whether later typed getters on that cell
still see the original type.

`HasRows` becomes `false` once the reader has been read to the end.
