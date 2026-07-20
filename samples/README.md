# SatsaviDB samples

- `SatsaviDB.Quickstart` demonstrates connection ownership, schema creation,
  a committed parameterized insert, and a forward-only typed query.
- `SatsaviDB.Operations` demonstrates integrity-on-open, a consistent backup,
  the health snapshot, and an explicit integrity check.

Run either sample with .NET 10:

```powershell
dotnet run --project samples/SatsaviDB.Quickstart -- sample.satsavi
dotnet run --project samples/SatsaviDB.Operations -- sample.satsavi sample.backup
```

The repository samples use a project reference so they always compile against
the checked-out engine. Applications should install the published `SatsaviDB`
NuGet package instead.
