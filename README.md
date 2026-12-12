# SatsaviDB

SatsaviDB is a pure-C# embedded transactional SQL database for modern .NET
applications. It provides a synchronous, allocation-conscious API, WAL and
rollback-journal durability, concurrent readers with coordinated writers,
backup/restore, integrity checking, custom virtual file systems, and built-in
operational diagnostics.

> **Preview status:** the engine is under active release qualification. Package
> and public API compatibility target `1.0.0-preview.1`; physical power-loss
> qualification remains pending unless separately documented.

## Quick start

After the preview package is published:

```powershell
dotnet add package SatsaviDB --prerelease
```

```csharp
using SatsaviDB;

using var connection = new SatsaviConnection("application.satsavi");
connection.Open();

connection.ExecuteNonQuery(
    "CREATE TABLE IF NOT EXISTS notes(id INTEGER PRIMARY KEY, body TEXT NOT NULL)");

using (var insert = connection.CreateCommand(
           "INSERT INTO notes(id, body) VALUES (?1, ?2)"))
{
    insert.Parameters.AddWithValue("?1", 1L);
    insert.Parameters.AddWithValue("?2", "Hello from SatsaviDB");
    insert.ExecuteNonQuery();
}

using var query = connection.CreateCommand(
    "SELECT id, body FROM notes WHERE id = ?1");
query.Parameters.AddWithValue("?1", 1L);
using var reader = query.ExecuteReader();

if (reader.Read())
    Console.WriteLine($"{reader.GetInt64(0)}: {reader.GetString(1)}");
```

Commands, readers, and transactions are caller-owned and should be disposed.
Use typed parameter setters and reader getters for repeated, allocation-aware
execution.

## Supported preview profile

- .NET 10 applications
- Local filesystems with reliable locking and durable flush support
- WAL or DELETE/TRUNCATE rollback-journal modes
- `Full` durability when acknowledged commits must survive qualified failures
- One active writer per database with concurrent readers
- One `SatsaviConnection` per concurrent operation
- Application-managed authentication, authorization, encryption, replication,
  and off-machine backup storage

Network filesystems and direct sharing of a database file across containers or
virtual machines are outside the preview support profile.

## Repository projects

- `src/SatsaviDB` — embedded engine and supported public API
- `src/SatsaviDB.Console` — `satsavi` command-line shell
- `src/SatsaviDB.Desktop` — Avalonia database Studio
- `samples` — supported quick-start and operational API examples
- `tests/SatsaviDB.Tests` — correctness, concurrency, durability, and performance tests
- `benchmarks/SatsaviDB.Benchmarks` — maintained benchmark and scale harness
- `tools` — release, soak, crash, power-loss, and qualification tooling

## Build and test

```powershell
dotnet restore SatsaviDB.slnx
dotnet build SatsaviDB.slnx -c Release --no-restore
dotnet test tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj -c Release --no-build
```

The complete release process is documented in
[`docs/qualification/release-gate.md`](docs/qualification/release-gate.md).
Operational guidance is in [`docs/operations.md`](docs/operations.md), and the
supported API contract is in [`docs/public-api/`](docs/public-api/README.md).
Contributor and agent rules are in [`CLAUDE.md`](CLAUDE.md); the documentation map is
[`docs/README.md`](docs/README.md).

## Licensing

Package publication is blocked until the repository owner chooses and adds an
explicit license. Do not assume permission to redistribute an unlicensed build.
