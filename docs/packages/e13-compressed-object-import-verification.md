# Package E13 verification ledger — compressed object-store streaming & Wave 3 Stryker

Package brief: [E13 compressed object import](e13-compressed-object-import.md) on `feat/integrations-e13-compressed-object-import`.

## Scope verified

- Added `Compression` (`"none"` default, `"gzip"`, `"zstd"`) across `S3SourceOptions`, `GcsSourceOptions`, `HttpSourceOptions`, `S3Sources`, `GcsSources`, `HttpSources`, `ImportJobState`, and `ReloadCompatibilityGuard`, keeping `Compression == "none"` identity digests byte-identical while rejecting compressed outer wrappers on `Format: "parquet"`.
- Added `ImportMaxCompressedBytes` (`16_777_216`, range `1_024..67_108_864`), `ImportMaxDecompressedBytes` (`67_108_864`, range `1_024..268_435_456`, `>= ImportMaxCompressedBytes`), and `ImportMaxDecompressionRatio` (`32`, range `2..256`) enforced at startup, `--validate-config`, and live-reload topology classification.
- Implemented `BoundedDecompressionStream` (`DecompressionLimitException`, `CompressedStreamPump`) using bounded 64 KiB `Pipe` backpressure, `ArrayPool<byte>.Shared` buffers, ratio/byte zip-bomb circuit breakers (`RatioGraceBytes = 65_536`), and RFC 1952 `CRC32` + `ISIZE` trailer verification across single- and multi-member gzip streams alongside `ZstdSharp.Port`.
- Wired `ImportJobCoordinator.AppendCompressedNdjsonAsync` / `AppendCompressedCsvAsync` with SHA-256 effective contract digests, `offset == 0` enforcement (`400 invalid_object_request`), `0`-byte & corrupt archive rejection (`422 invalid_compressed_stream`), compressed-byte cap (`413 compressed_object_too_large`), zip/zstd bomb rejection (`422 decompression_limit_exceeded`), and S3/GCS/HTTP compressed coordinators.

## Checks run

- Source style check (`0` comments, `0` `var` across maintained `src/Nealytics.Engine/**/*.cs`): **passed**.
- Release build (`dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true -m:1 /nr:false -p:UseSharedCompilation=false`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full post-hardening unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `CompressedObjectImportParanoidTests`, `ParquetImportParanoidTests`, and `AnalyticsOutputFormatParanoidTests`): **4,428/4,428 passed** (`0` failed, `0` skipped).
- Post-hardening Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **29,629/38,462 lines (`77.03%`)**, **10,374/13,280 branches (`78.11%`)**; E13 & Wave 3 files: `100.00%` L on `ImportJobLimits.cs` (`24/24`), `98.88%` L on `ImportJobState.cs` (`88/89`), `96.50%` L on `ImportJobCoordinator.cs` (`248/257`), `92.19%` L on `TabularOutputWriter.cs` (`118/128`), `91.46%` L on `ParquetImporter.cs` (`150/164`), `90.29%` L on `BoundedDecompressionStream.cs` (`158/175`), `88.78%` L on `AnalyticsOutputFormat.cs` (`87/98`).
- Real-dependency ClickHouse `25.3` integration (`CompressedObjectImportIntegrationTests|ParquetImportIntegrationTests|HttpImportIntegrationTests|ImportJobIntegrationTests`): **16/16 passed** (`0` failed, `0` skipped), proving `.ndjson.gz`, `.ndjson.zst`, `.csv.gz`, and `.csv.zst` ingestion, idempotent retries, and fail-closed gzip-bomb rejection (`422 decompression_limit_exceeded`).
- Wave 3 diff-mode Stryker (`tests/Stryker/stryker-config.wave3-formats.json --since:wave3-base` anchored at `487daae9`): **1,734 killed** across 2,585 tested diff mutants (`524` NoCoverage, `840` survived, `11` timeout, `320` compile errors including `CS0165` in `ImportJobState.ValidateFormat`; `56.13%` diff score prior to follow-on `CS0165` pre-init fix and paranoid Wave 3 hardening).

## Deferred / unavailable checks

- **Post-hardening Stryker re-run**: avoided redundant re-run from scratch per owner development-velocity rule.
- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable.
