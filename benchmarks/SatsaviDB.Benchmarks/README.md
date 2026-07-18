# Benchmark architecture

`SatsaviDB.Benchmarks` is the single maintained benchmark project.

| Directory | Ownership |
| --- | --- |
| `Harness` | Command-line SQL benchmark runner and production-gate measurements |
| `Qualification` | Large scale and release-qualification workloads |
| `Microbenchmarks` | BenchmarkDotNet component and allocation benchmarks |

Use the repository scripts as stable entry points:

- `tools/production-benchmark-gate.ps1` for release allocation and latency gates;
- `tools/scale-qualification.ps1` for smoke, million-row, and ten-million-row profiles;
- `tools/perf-summary.ps1` for repeatable reports;
- `dotnet run --project benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj -c Release -- --benchmarkdotnet`
  for BenchmarkDotNet filters.

Generated output belongs in `BenchmarkDotNet.Artifacts`, `perf-results`, `traces`,
or `artifacts`. These directories are intentionally ignored. Do not commit raw
traces, databases, test results, or generated benchmark reports; summarize stable
evidence in `docs` instead.
