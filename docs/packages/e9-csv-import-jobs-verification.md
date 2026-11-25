# E9 durable checkpointed CSV import jobs verification

Locally qualified on `feat/integrations-e9-csv-import-jobs`. Base includes Wave 1, D4, D5, D6,
and D7 synced into `feat/integrations`. Main remains untouched; measurements remain stopped. See
[E9 contract brief](e9-csv-import-jobs.md), [CSV guide](../csv-import.md), and
[import jobs guide](../import-jobs.md).

This delivers durable caller-driven checkpointed CSV chunk jobs (`POST
/api/v1/telemetry/import/jobs/{jobId:guid}/chunks/{chunkId:guid}` with `Content-Type: text/csv`),
CSV-only/NDJSON-only/dual job host enablement (`ImportJobLimits`), `Format` + `CsvHeader` manifest
validation (`ImportJobState`), `"import-contract-csv-v1"` fingerprints (`ImportJobContracts`),
zero-allocation multiline quote boundary validation & slicing (`CsvFramer`, `CsvChunkBoundary`),
resumed BOM-preserving `CsvRecordReader` / `CsvImporter.IngestChunkAsync`, cross-format conflict
fencing (`409 format_conflict`), and D4/D5 reconciliation/deletion compatibility.

## Verification evidence (Linux x86_64)

- **Build**: `Nealytics.slnx` and `Nealytics.Engine.Tests.Native.csproj` (`-warnaserror`) succeed
  with `0 Warning(s)` and `0 Error(s)`.
- **Native unit/integration suite (`Tests.Native`)**: `24 passed, 0 failed, 0 skipped` (`193 ms`).
- **Full unit suite (`Tests.Unit`)**: `4,275 passed, 0 failed, 0 skipped` (`1 m 26 s`), including
  `CsvImportJobTests` and all `ArchitectureTests` and `EngineSourceStyleTests` checks (zero comments
  and zero `var` in `src/`).
- **Cobertura coverage (`Tests.Native` + `Tests.Unit` post-final-edit)**:
  - Whole-engine Native+Unit Cobertura: `20,151 / 27,551` lines (`73.14%`), `6,811 / 8,774`
    branches (`77.63%`).
  - Changed / E9 maintained files (`100.00%` lines and `100.00%` branches across all 11 files):
    `CsvChunkBoundary.cs` (`31/31` L, `26/26` B), `CsvFramer.cs` (`58/58` L, `62/62` B),
    `CsvImporter.cs` (`54/54` L, `24/24` B), `CsvRecordReader.cs` (`54/54` L, `36/36` B),
    `GlobalTelemetryPayload.cs` (`20/20` L, `0/0` B), `ImportJobContracts.cs` (`39/39` L,
    `12/12` B), `ImportJobCoordinator.cs` (`150/150` L, `134/134` B), `ImportJobLimits.cs`
    (`6/6` L, `12/12` B), `ImportJobState.cs` (`80/80` L, `130/130` B), `ImportJobsEndpoint.cs`
    (`102/102` L, `46/46` B), and `NdjsonImportResponse.cs` (`9/9` L, `10/10` B).
- **Real ClickHouse integration (`ImportJobIntegrationTests`)**: `8 passed, 0 failed, 0 skipped`
  (`9 s`) against isolated ClickHouse `25.3`, proving dual-format and CSV-only multi-chunk BOM +
  quoted-multiline CSV jobs end-to-end with exact ClickHouse row and aggregate query totals.

## Boundaries and deferred checks

- Stryker.NET mutation runs are deferred per the owner's instruction on 2026-11-25.
- `archy` CLI is unavailable on this host (`command -v archy` not found); architecture and
  source-style constraints are enforced by `ArchitectureTests` and `EngineSourceStyleTests`.
- Object-store CSV imports (`S3`, `HTTP`, `GCS`) remain separate bounded package E10.
- `linux-arm64` native/container qualification was not run on this `x86_64` host.
