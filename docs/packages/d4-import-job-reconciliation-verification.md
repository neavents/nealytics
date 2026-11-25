# D4 uncertain import-job reconciliation verification

Locally qualified on `feat/developer-operator-tools-d4-import-job-reconciliation`. Base includes
Wave 1 x86_64 connector qualification (`52e5178` on `feat/developer-operator-tools`). Main remains
untouched; measurements remain stopped. See [D4 contract brief](d4-import-job-reconciliation.md)
and [import jobs guide](../import-jobs.md).

This delivers `POST /api/v1/telemetry/import/jobs/{jobId:guid}/reconcile` (`"discard"`,
`"confirm"`, `"abort"`) via `ImportJobReconcileRequest`, `ImportJobCoordinator.Reconcile`,
`ImportJobState.ValidateReceipt` support for discarded `ready` jobs with `receipt = null`, and
`409 chunk_conflict` protection when retrying discarded chunks.

## Verification evidence (Linux x86_64)

- **Build**: `Nealytics.slnx` and `Nealytics.Engine.Tests.Native.csproj` (`-warnaserror`) succeed
  with `0 Warning(s)` and `0 Error(s)`.
- **Native unit/integration suite (`Tests.Native`)**: `24 passed, 0 failed, 0 skipped` (`213 ms`).
- **Full unit suite (`Tests.Unit`)**: `4,228 passed, 0 failed, 0 skipped` (`1 m 27 s`), including
  all `ArchitectureTests` and `EngineSourceStyleTests` checks (zero comments and zero `var` in `src/`).
- **Cobertura coverage (`Tests.Native` + `Tests.Unit` post-final-edit)**:
  - Whole-engine Native+Unit Cobertura: `19,626 / 27,001` lines (`72.69%`), `6,592 / 8,554`
    branches (`77.06%`).
  - Changed / D4 maintained files (`100.00%` lines and `100.00%` branches):
    `ImportJobReconcileRequest.cs` (`1/1` L, `0/0` B), `ImportJobState.cs` (`54/54` L, `96/96` B),
    `ImportJobCoordinator.cs` (`124/124` L, `114/114` B), `ImportJobsEndpoint.cs` (`76/76` L,
    `26/26` B), and `GlobalTelemetryPayload.cs` (`20/20` L, `0/0` B).
- **Stryker.NET mutation gates (`Complete`, `--concurrency 1`, zero `CS0165` rollbacks)**:
  - `stryker-config.jobs.json`: `100.00%` (`599/599` detected: `598` killed, `1` timeout, `0`
    survived, `0` uncovered).
  - `stryker-config.http-import.json`: `100.00%` (`499/499` killed, preserving
    `ImportJobState.cs{568..868}`).
- **Real ClickHouse integration (`ImportJobIntegrationTests`)**: `5 passed, 0 failed, 0 skipped`
  (`6 s`) against isolated ClickHouse `25.3`, proving `discard`, `confirm`, and `abort` flows
  alongside existing chunk/discovery persistence with exact ClickHouse row totals.

## Boundaries and unavailable checks

- `archy` CLI is unavailable on this host (`command -v archy` not found); architecture and
  source-style constraints are enforced by `ArchitectureTests` and `EngineSourceStyleTests`.
- `linux-arm64` native/container qualification was not run on this `x86_64` host.
- Terminal job retention (`DELETE /api/v1/telemetry/import/jobs/{jobId}`) remains separate D5 work.
