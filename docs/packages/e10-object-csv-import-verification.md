# E10 object-store CSV import verification ledger

Package brief: [E10 object-store CSV import](e10-object-csv-import.md) on branch `feat/integrations-e10-object-csv-import`.

## Scope verified

- Added `Format` (`"ndjson"` default or `"csv"`) to `S3SourceOptions`, `HttpSourceOptions`, and `GcsSourceOptions` with compile-time checks requiring `EnableImportJobs = true`, `EnableNdjsonImport = true` for `"ndjson"`, or `EnableCsvImport = true` plus a matching `CsvSourceMappings[projectId]` for `"csv"`.
- Folded non-NDJSON `Format` into `S3ObjectSnapshot.Identity`, `HttpSource.Identity`, and `GcsSource.Identity` configuration digests so `"ndjson"` snapshots keep exact backward compatibility while `"csv"` snapshots stay isolated from NDJSON jobs.
- Added shared `CsvChunkBoundary.Length(bytes, final, offset == 0, _input.LineBytes, _input.Records)` range framing in `S3ObjectClient`, `HttpObjectClient`, and `GcsObjectClient` (respecting confirmed `exactLength` retries and returning `413 source_record_too_large` when zero CSV records fit a chunk read).
- Refactored `S3ImportCoordinator`, `HttpImportCoordinator`, and `GcsImportCoordinator` around `AppendCoreAsync` with `AppendCsvAsync` forwarding to `ImportJobCoordinator.AppendCsvAsync` (E9 `Format`/`CsvHeader` persistence, `"import-contract-csv-v1"` contract fence, and `409 format_conflict` isolation).
- Removed the hard `NdjsonImporter` DI parameter from `S3ImportEndpoint.AppendAsync`, `HttpImportEndpoint.AppendAsync`, and `GcsImportEndpoint.AppendAsync`, resolving `CsvImporter` + `CsvSourceMappings` + `ImportJobContracts` + `NdjsonImportLimits` on `"csv"` sources so CSV-only hosts (`EnableNdjsonImport = false`) operate end to end.

## Checks run

- Release build (`dotnet build Nealytics.slnx -c Release -warnaserror -m:1 /nr:false -p:UseSharedCompilation=false`): **0 Warning(s), 0 Error(s)**.
- Native suite (`dotnet test tests/Nealytics.Engine.Tests.Native/Nealytics.Engine.Tests.Native.csproj -c Release --no-build -m:1 /nr:false -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so -- xUnit.MaxParallelThreads=1`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`dotnet test tests/Nealytics.Engine.Tests.Unit/Nealytics.Engine.Tests.Unit.csproj -c Release --no-build -m:1 /nr:false --filter "Category!=PerformanceMeasurement" --collect:"XPlat Code Coverage" -- xUnit.MaxParallelThreads=1`): **4,281/4,281 passed** (`0` failed, `0` skipped), including `ObjectCsvImportTests`, `ArchitectureTests`, and `EngineSourceStyleTests`.
- Whole-engine Unit Cobertura (`Nealytics.Engine`): **20,162/27,650 lines (`72.92%`)**, **6,865/8,828 branches (`77.76%`)** (`line-rate=72.91%`, `branch-rate=77.66%`).
- Changed-file Cobertura coverage (`18/18` files at `100.00%` lines, `100.00%` branches on all E10 logic):
  - `S3SourceOptions.cs`: `14/14` L, `0/0` B
  - `HttpSourceOptions.cs`: `9/9` L, `0/0` B
  - `GcsSourceOptions.cs`: `12/12` L, `0/0` B
  - `S3Sources.cs`: `93/93` L, `136/136` B
  - `S3ObjectSnapshot.cs`: `31/31` L, `34/34` B
  - `S3ObjectClient.cs`: `128/128` L, `100/101` B (`line 56`: inherited `bytes is < 0` in `InspectAsync`)
  - `S3ImportCoordinator.cs`: `33/33` L, `16/16` B
  - `S3ImportEndpoint.cs`: `74/74` L, `18/18` B
  - `HttpSources.cs`: `106/106` L, `151/151` B
  - `HttpSource.cs`: `54/54` L, `4/4` B
  - `HttpObjectClient.cs`: `122/122` L, `87/89` B (`line 50`: inherited `bytes is < 0`; `line 113`: inherited `ValidateChunkRequest`)
  - `HttpImportCoordinator.cs`: `33/33` L, `16/16` B
  - `HttpImportEndpoint.cs`: `71/71` L, `18/18` B
  - `GcsSources.cs`: `106/106` L, `162/162` B
  - `GcsSource.cs`: `60/60` L, `2/2` B
  - `GcsObjectClient.cs`: `142/142` L, `106/107` B (`line 123`: inherited `ValidateChunkRequest`)
  - `GcsImportCoordinator.cs`: `33/33` L, `16/16` B
  - `GcsImportEndpoint.cs`: `74/74` L, `18/18` B
- Real-dependency ClickHouse (`clickhouse/clickhouse-server:25.3`) + MinIO (`nealytics-s3-fixture:9e49d5e`) + HTTP + GCS integration run (`--filter "FullyQualifiedName~S3ImportIntegrationTests|FullyQualifiedName~HttpImportIntegrationTests|FullyQualifiedName~GcsImportIntegrationTests|FullyQualifiedName~ImportJobIntegrationTests|FullyQualifiedName~CsvImportIntegrationTests"`): **28/28 passed** (`0` failed, `0` skipped, including `managed` + `custom` CSV-only object-import tests across restart).

## Deferred / unavailable checks

- **Stryker.NET mutation testing**: deferred per owner velocity instruction (`2026-11-25`).
- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, live Google-service GCS, and `archy` CLI remain unrun/unavailable (`ArchitectureTests` + `EngineSourceStyleTests` passed in `Tests.Unit`).
