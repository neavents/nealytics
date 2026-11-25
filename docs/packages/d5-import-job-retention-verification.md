# D5 explicit terminal import-job retention verification

Locally qualified on `feat/developer-operator-tools-d5-import-job-retention`. Base includes D4
reconciliation merged on `feat/developer-operator-tools`. Main remains untouched; measurements remain
stopped. See [D5 contract brief](d5-import-job-retention.md) and
[import jobs guide](../import-jobs.md).

This delivers `DELETE /api/v1/telemetry/import/jobs/{jobId:guid}` (`204 No Content`), explicit
manifest removal + directory synchronization in `ImportJobJournal.Delete`, synchronized history
reclamation in `ImportJobStore.Delete` with fail-closed fault propagation on unlink/I/O failures,
and terminal-only gating (`complete` or `rejected`) in `ImportJobCoordinator.Delete`.

## Verification evidence (Linux x86_64)

- **Build**: `Nealytics.slnx` and `Nealytics.Engine.Tests.Native.csproj` (`-warnaserror`) succeed
  with `0 Warning(s)` and `0 Error(s)`.
- **Native unit/integration suite (`Tests.Native`)**: `24 passed, 0 failed, 0 skipped` (`202 ms`).
- **Full unit suite (`Tests.Unit`)**: `4,240 passed, 0 failed, 0 skipped` (`1 m 27 s`), including
  all `ArchitectureTests` and `EngineSourceStyleTests` checks (zero comments and zero `var` in `src/`).
- **Cobertura coverage (`Tests.Native` + `Tests.Unit` post-final-edit)**:
  - Whole-engine Native+Unit Cobertura: `19,667 / 27,042` lines (`72.73%`), `6,614 / 8,576`
    branches (`77.12%`).
  - Changed / D5 maintained files (`100.00%` lines and `100.00%` branches):
    `ImportJobJournal.cs` (`81/81` L, `36/36` B), `ImportJobStore.cs` (`76/76` L, `22/22` B),
    `ImportJobCoordinator.cs` (`136/136` L, `126/126` B), and `ImportJobsEndpoint.cs`
    (`86/86` L, `30/30` B).
- **Stryker.NET mutation gate (`Complete`, `--concurrency 1`, zero `CS0165` rollbacks)**:
  - `stryker-config.jobs.json`: `100.00%` (`639/639` detected: `638` killed, `1` timeout, `0`
    survived, `0` uncovered).
- **Real ClickHouse integration (`ImportJobIntegrationTests`)**: `6 passed, 0 failed, 0 skipped`
  (`9 s`) against isolated ClickHouse `25.3`, proving `ImportJobMaxJobs` saturation (`409
  job_capacity`), explicit terminal `DELETE` returning `204`, capacity reclamation for a new job,
  and unchanged ClickHouse telemetry rows.

## Boundaries and unavailable checks

- `archy` CLI is unavailable on this host (`command -v archy` not found); architecture and
  source-style constraints are enforced by `ArchitectureTests` and `EngineSourceStyleTests`.
- `linux-arm64` native/container qualification was not run on this `x86_64` host.
- Kafka poison offset recovery (`D6`) and pre-deployment configuration validation (`D7`) remain
  separate bounded packages.
