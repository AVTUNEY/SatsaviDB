# SatsaviDB production hardening

This document defines the release gates for the embedded database engine. Passing
the normal unit suite is necessary but is not sufficient for a production claim.

## Supported production profile

- .NET 10 application using one `SatsaviConnection` per concurrent operation.
- Local filesystems with reliable file locking and durable flush support.
- WAL or DELETE/TRUNCATE rollback-journal mode.
- `FULL` durability when acknowledged commits must survive operating-system or
  power failure. `NORMAL` may lose the newest acknowledged commits after power
  loss; `OFF` provides no durability guarantee.
- One active writer per database with concurrent readers. Busy handling must be
  configured explicitly for contended workloads.
- Application-managed authentication, authorization, encryption, replication,
  and off-machine backup. These are not engine responsibilities in the v1
  embedded profile.

Network filesystems, removable media with unknown flush semantics, and direct
sharing of a database file between containers or virtual machines are not part of
the supported v1 profile until separately qualified.

## Required automated gates

1. Release build and complete test suite with no skipped tests.
2. `tools/durability-gate.ps1` for deterministic VFS and crash-point coverage.
3. `tools/hardening-campaign.ps1` for SQLite differential and transaction-model
   testing. Scheduled qualification uses at least one million iterations of each.
4. `tools/storage-soak.ps1` for at least 60 minutes on scheduled CI and at least
   24 hours before a stable release.
5. `tools/production-benchmark-gate.ps1` for latency, allocation, I/O,
   durability, WAL-size, group-commit, exact query-result counts, compound-query
   allocation, JSON/FTS execution allocation, text-sort allocation, and
   secondary-index reads per changed row.
6. File-format compatibility against every immutable fixture.
7. ext4 and XFS device-loss campaigns for every durable journal mode.

Device-loss runs record the source commit and probe hash in each run directory.
After collecting a matrix, generate and validate its aggregate manifest with:

```powershell
./tools/new-device-loss-manifest.ps1 -EvidenceDirectory artifacts/powercut/campaign
./tools/validate-powerloss-evidence.ps1 `
    -Manifest artifacts/powercut/campaign/manifest.json -MinimumCuts 100
```

`tools/release-candidate-gate.ps1` composes the build, complete suite,
durability, randomized correctness, performance, optional soak, and optional
physical-evidence validation into one release command.

All randomized failures must report a replay seed. Every confirmed defect must
become a deterministic regression test before the campaign resumes.

## Physical power-loss evidence

Device-mapper and process-kill tests are qualification tools, not physical
power-loss proof. A release may only claim physical power-loss qualification when
`tools/validate-powerloss-evidence.ps1 -RequirePhysical` accepts evidence from at
least ext4/WAL/FULL and XFS/WAL/FULL campaigns with 10,000 cuts per configuration.
The acknowledged-commit ledger must live and be synchronously persisted on a
separate controller.

If this evidence is absent, release notes must say: **simulated crash and
device-loss qualified; physical power-loss qualification pending**.

## Release blockers

- Any integrity-check failure or unexplained differential mismatch.
- Any partial transaction after recovery.
- Loss of an externally recorded `FULL` commit.
- Unbounded WAL, memory, handle, or temporary-file growth.
- A file-format fixture that cannot be opened, backed up, and restored.
- An unexplained performance or allocation gate regression.
- A reproducible deadlock, writer starvation, or checkpoint starvation.

## Current qualification status

The engine has deterministic fault injection, WAL and rollback recovery tests,
multi-process hard-kill tests, scheduled soak coverage, immutable v1 format
coverage, and device-loss tooling. Physical hardware power-loss evidence is not
stored in this repository and remains an external release blocker for any claim
that includes physical power-loss qualification.
