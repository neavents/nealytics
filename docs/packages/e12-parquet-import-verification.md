# Package E12 verification ledger — Parquet import and checkpointed object-store Parquet

Package brief: [E12 parquet import](e12-parquet-import.md) on `feat/integrations-e12-parquet-import`.

## Scope verified

- Implemented direct Parquet upload (`POST /api/v1/telemetry/import/parquet` with `application/vnd.apache.parquet` / `application/parquet`), `?onError=quarantine` failure isolation and `QuarantineReplayer` replay support (`SourceKind = "parquet"` across `QuarantineEntry`, `QuarantineEndpoint`, and `ParquetImporter` passing `null` `CsvHeader`), and `?referenceTable=<table>` `C11` reference-table upserts with pre-trim control-character rejection (`ParquetImporter.ParseReferenceRows`).
- Added `EnableParquetImport`, `MaxParquetImportBytes`, and `ParquetSourceMappings` (`SourceRecordMapping` single-column bindings), `D9` reload classification (`ReloadCompatibilityGuard` / `ConfigurationReloadCoordinator`), and offline config validation (`ConfigurationValidationRunner`).
- Implemented row-group checkpointed object-store Parquet (`Format: "parquet"`) across `S3Sources`/`S3ImportCoordinator`/`S3ImportEndpoint`, `GcsSources`/`GcsImportCoordinator`/`GcsImportEndpoint`, `HttpSources`/`HttpImportCoordinator`/`HttpImportEndpoint`, and `ImportJobCoordinator.AppendParquetAsync` using suffix/range footer reads in `ParquetObjectRangeReader` (`Math.Min(DictionaryPageOffset ?? DataPageOffset, DataPageOffset)`).

## Checks run

- Source style check (`0` comments, `0` `var` across maintained `src/Nealytics.Engine/**/*.cs`): **passed**.
- Release build (`dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true -m:1 /nr:false -p:UseSharedCompilation=false`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `ParquetImportParanoidTests`, `QuarantineParanoidTests`, `ImportJobConfigurationTests`, `ImportJobHttpTests`, and `S3SourceTests`): **4,420/4,420 passed** (`0` failed, `0` skipped).
- Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **29,181/38,069 lines (`76.65%`)**, **10,113/13,052 branches (`77.48%`)**; E12 & Quarantine surface: `100.00%` L on `ParquetImportResponse.cs`, `ParquetSourceMappings.cs`, `QuarantineEndpoint.cs`, and `QuarantineEntry.cs`; `98.80%` L on `ImportJobState.cs`; `97.27%` L on `ImportJobCoordinator.cs`; `95.95%` L on `ImportParquetEndpoint.cs`; `95.69%` L on `QuarantineReplayer.cs`; `90.59%` L on `ParquetObjectRangeReader.cs`; `89.63%` L on `ParquetImporter.cs`.
- Real-dependency ClickHouse `25.3` integration (`ParquetImportIntegrationTests|HttpImportIntegrationTests|ImportJobIntegrationTests|QuarantineIntegrationTests`): **16/16 passed** (`0` failed, `0` skipped), proving ClickHouse C++ `SELECT ... FORMAT Parquet` multi-row-group files ingest cleanly via both direct `/import/parquet` upload and checkpointed `HttpImport` row-group range offsets into `nealytics_core.global_events`.

## Deferred / unavailable checks

- **Wave 3 diff-mode Stryker**: batched once at Wave 3 completion (`E13`, `--since:487daae9`).
- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable.
