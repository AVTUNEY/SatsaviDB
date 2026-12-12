# Power-loss gates

Power-loss qualification checks that every commit acknowledged to the caller
survives an abrupt cut. All variants share one protocol built on
`tools/SatsaviDB.MultiProcessProbe/Program.cs`.

## Shared protocol

1. `powercut-workload <db> <journal> <seed>` opens the database with
   `PRAGMA journal_mode=<journal>`, `synchronous=FULL`, `wal_autocheckpoint=0`,
   prints `READY`, then loops (in WAL mode a PASSIVE, RESTART or TRUNCATE checkpoint runs every 3 to 8 commits): `BEGIN IMMEDIATE`, one `powercut_commits` row and
   eight 700-character `powercut_rows`, `COMMIT`, then prints
   `ACK|<commitId>|<token>|8`.
2. The controller appends each `ACK|` line to a ledger and fsyncs it outside the
   database's storage, waits a seeded delay, and cuts.
3. `powercut-verify <db> <ledger>` reopens, checks every acknowledged token and
   row count (exit 5 on a missing commit), runs `PRAGMA integrity_check`
   (exit 6 if not `ok`), and prints `VERIFIED|<count>`.

## `tools/powercut-campaign.ps1` (local protocol smoke)

Kills the writer process with `Process.Kill`; this is not power-loss evidence and
the script prints a warning saying so.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-JournalMode` | `wal` | `delete`, `truncate`, or `wal` |
| `-Iterations` | `5` | Cuts (>= 1) |
| `-Seed` | `913733` | Base seed; iteration `i` uses `Seed + i` |
| `-Configuration` | `Release` | Probe build configuration |
| `-WorkingDirectory` | temp `SatsaviDB_PowerCut_<guid>` | Holds `powercut.satsavi` and `acknowledged.log` |
| `-NoBuild` | off | Skip building the probe |

- The probe path is
  `tools/SatsaviDB.MultiProcessProbe/bin/<Configuration>/net10.0/SatsaviDB.MultiProcessProbe.dll`.
- The database and ledger persist across iterations, so later iterations also
  verify earlier commits.
- Pass: every `powercut-verify` exits 0; prints
  `Local power-cut protocol smoke passed ...` and the evidence directory.
- CI: `durability` job on all three OSes, `-Iterations 2 -NoBuild` for each of
  `delete`, `truncate`, `wal`.

## `tools/docker-powercut-campaign.ps1` (simulated device loss)

Runs the protocol in a privileged Linux container that replaces the block device
under the database with a device-mapper `error` target.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-JournalMode` | `wal` | `delete`, `truncate`, `wal` |
| `-Filesystem` | `ext4` | `ext4` or `xfs` |
| `-Iterations` | `5` | Cuts (>= 1) |
| `-Seed` | `913733` | Base seed |
| `-Image` | `satsavidb-powercut:local` | Docker image tag |
| `-EvidenceDirectory` | `<repo>/artifacts/powercut` | Bind-mounted to `/evidence` |
| `-PreservePassingImages` | off | Keep `device.img` for passing cases |
| `-NoBuild` | off | Skip `docker build` |

- Requires Docker with `--privileged`, loop devices, and device-mapper. Records
  `git rev-parse HEAD` as `SATSAVI_ENGINE_COMMIT`.
- Image: `tools/powercut-docker/Dockerfile` (base `mcr.microsoft.com/dotnet/sdk:10.0`,
  installs `dmsetup e2fsprogs util-linux xfsprogs`, publishes the probe to
  `/opt/satsavi-probe`, entrypoint `run-ext4-device-loss.sh`). Build context is
  the repo root.
- `tools/powercut-docker/run-ext4-device-loss.sh <mode> <iterations> <seed> <fs> <preserve>`
  per iteration: sparse image (256M ext4, 512M xfs) on a loop device behind a
  `linear` mapping; ext4 mounted `data=ordered,barrier=1`; workload until a
  seeded number of ACKs (1 to 60); seeded 0 to 11 ms delay; `dmsetup suspend --noflush`, swap to
  `error`, resume, `kill -KILL`; reattach; `e2fsck -pf` (exit > 1 fails) or XFS
  log replay plus `xfs_repair -n` (non-zero fails); `powercut-verify`.

### Evidence layout

`<EvidenceDirectory>/<utc>-<fs>-<mode>-<seed>/`:

- `metadata.txt`: `utc_started`, `journal_mode`, `iterations`, `seed`, `kernel`,
  `filesystem`, `cut=device-mapper-error-target`, `engine_commit`, `probe_sha256`.
- `case-NNNN/`: `acknowledged.log`, `workload.stdout.log`,
  `workload.stderr.log`, `filesystem-check.log`, `verify.log`, `result.txt`
  (`PASS iteration=... acknowledged=... delay_ms=... fsck_exit=...`), and `device.img` only when
  preserved.

Pass: the container exits 0 after all iterations. The script prints that this is
simulation, not physical evidence.

CI: `ext4-device-loss` job (scheduled or manual, 100 cuts for each of ext4 and
xfs times delete, truncate, wal) and the manual `power-loss-qualification`
workflow (default 10000 cuts per matrix cell). Both build a manifest, validate
it, and upload the evidence. See [ci.md](ci.md).

Local run: Docker Desktop on macOS (linux/arm64) provides loop devices and
device-mapper; 3-cut campaigns for ext4/wal and xfs/delete passed, and the
generated manifest validated with `-MinimumCuts 3` (2026-12-12).

## `tools/new-device-loss-manifest.ps1`

Builds a manifest from Docker evidence.

| Parameter | Default |
| --- | --- |
| `-EvidenceDirectory` | required |
| `-Output` | `<EvidenceDirectory>/manifest.json` |
| `-CampaignId` | `device-loss-<commit8>-<yyyyMMdd>` |
| `-EngineCommit` | taken from metadata; required for legacy evidence without it |
| `-ControllerHost` | machine name |
| `-OracleStorage` | `host-bind-mounted-fsynced-ledger` |

It requires every `metadata.txt` to have `kernel`, `filesystem`, `journal_mode`,
`iterations`, `cut`, exactly one engine commit, and exactly one cut method. It
writes `evidence_class = "simulated-device-loss"`,
`cut_method = "docker-<cut>"`, and one configuration per run directory with
`storage = "loop-device-over-sparse-image"` and `durability = "FULL"`.

## `tools/validate-powerloss-evidence.ps1`

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Manifest` | required | Manifest JSON path; `evidence_directory` entries resolve relative to it |
| `-MinimumCuts` | `10000` | Required cuts per configuration |
| `-RequirePhysical` | off | Enforce physical-evidence rules |

Pass criteria:

- Required top-level fields: `campaign_id`, `engine_commit`, `evidence_class`,
  `cut_method`, `controller_host`, `oracle_storage`; at least one configuration.
- Each configuration has all eight fields, `durability = FULL`, declared
  `iterations >= MinimumCuts`, at least `MinimumCuts` `result.txt` files each
  starting with `PASS`, and as many `verify.log` files each containing
  `VERIFIED|`.
- With `-RequirePhysical`: `evidence_class = physical`; `cut_method` must not
  match `docker|process|device-mapper|simulat|virtual`; configurations
  `ext4:wal` and `xfs:wal` must both be present.

Template: `docs/powerloss-evidence-manifest.example.json` (network-controlled PDU,
ext4 and xfs WAL, 10000 iterations). `release-candidate-gate.ps1
-PhysicalEvidenceManifest <path>` runs this with `-RequirePhysical`; without
it the release gate warns that physical qualification is pending.

## Gaps

- Docker evidence can never pass `-RequirePhysical` by design. No physical
  evidence or manifest is in the repository.
- CI validates only simulated evidence (`-MinimumCuts 100` nightly, the
  requested cut count in the manual workflow). `-RequirePhysical` runs only
  through `release-candidate-gate.ps1 -PhysicalEvidenceManifest`.
