# Package D15 Verification Ledger

## Build, Unit, Native & Multi-Version Integration Verification

- **Solution Build (`TreatWarningsAsErrors=true`)**: `Build succeeded. 0 Warning(s), 0 Error(s)` across all 7 projects (`Nealytics.slnx`).
- **Unit & Style Suites (`TreatWarningsAsErrors=true`)**:
  - `Nealytics.ClickHouse.Tests`: `48/48` passed (`0` skipped).
  - `Nealytics.Engine.Tests.Unit` (`Category!=PerformanceMeasurement`): `4,719/4,719` passed (`0` skipped), including `EmbeddedNativeAssetExtractorTests` (covering `ArgumentException` bounds, `AppContext.BaseDirectory` local resolution, `DOTNET_BUNDLE_EXTRACT_BASE_DIR` and default temp `.net` resolution, atomic `0700` extraction and reuse, concurrent extraction safety, `.tmp` cleanup on move failure, and idempotent resolver registration) and `EngineSourceStyleTests` / `DomainVocabularyTests` / `ArchitectureTests` (`876/876` focused pass).
- **Native `io_uring` Suite**:
  - `Nealytics.Engine.Tests.Native` (`LD_LIBRARY_PATH=/tmp/nealytics-native` using static-`liburing.a` `libnealytics_wal.so` built via `native/Dockerfile`): `24/24` passed (`0` skipped).
- **Live ClickHouse Integration (`23.8-alpine`, `25.3`, `26.11-alpine`)** *(run prior to adding `EmbeddedNativeAssetExtractorTests.cs`; zero `src/` changes occurred afterward)*:
  - `57/57` passed (`0` skipped) across `ClickHouseMultiVersionAndSparseIntegrationTests`, `NealyticsClickHouseClientIntegrationTests`, `ReplayDeliveryIntegrationTests`, `RollupReadinessIntegrationTests`, `AnalyticsOutputFormatIntegrationTests`, `McpServerIntegrationTests`, `ParquetImportIntegrationTests`, and `ClickHousePool` tests.
  - `SuiteOwnsOnlyItsOwnDataTests`: `0` new offenders (only pre-existing `AnalyticsOutputFormatIntegrationTests.cs: DROP TABLE`).
- **Cobertura Coverage (`Tests.Unit`)**:
  - Overall unit suite: `76.29%` line (`54,723/71,727`) / `64.99%` branch (`17,075/26,272`).
  - `EmbeddedNativeAssetExtractor.cs`: `84.61%` line (`44/52`) / `70.00%` branch (the remaining 8 lines in private `ResolveEngineLibrary` are the P/Invoke callback path exercised live by `Tests.Native` and `native/test_artifact.py`).
  - `ClickHouseServerCapabilities.cs`: `ClickHouseServerCapabilities` `100.00%` L (`46/46`) / `93.75%` B; `DetectAsync` `100.00%` L (`38/38`) / `80.00%` B; `ClickHouseServerVersion` `90.90%` L (`30/33`).
  - `ClickHouseBatchWriter.cs`: `ClickHouseBatchWriter` `96.00%` L (`72/75`), `WriteLegacyLedgerDeliveryAsync` `100.00%` L (`33/33`), `ResolveCapabilitiesAsync` `100.00%` L (`7/7`), `QuerySourceIdentityAsync` `100.00%` L (`15/15`), `StreamColumnsOnConnectionAsync` `100.00%` L (`5/5`).

## NativeAOT Publish, CLI, Smoke & Artifact Qualification

- **Host NativeAOT Publish (`linux-x64`, `TreatWarningsAsErrors=true`)**:
  - `0` ILC / trim / AOT warnings or errors; publish directory contained only `Nealytics.Engine` (`49,371,872` bytes = `47.08 MiB`, stripped PIE ELF) and `appsettings.json` (`815` bytes).
  - `Nealytics.Engine` runtime dynamic library dependencies (`ldd`): `linux-vdso.so.1`, `libm.so.6`, `libc.so.6`, `/lib64/ld-linux-x86-64.so.2`.
  - Embedded static-`liburing.a` `libnealytics_wal.so` (`ldd`): `linux-vdso.so.1`, `libc.so.6`, `/lib64/ld-linux-x86-64.so.2` (zero `liburing.so.2` dependency).
- **Container Build (`Dockerfile`, `nealytics-engine:d15-aot`)**:
  - Total image size: `251,614,737` bytes (`239.96 MiB` vs D14 `254 MB`).
  - Container `/app/Nealytics.Engine` stripped ELF: `49,367,712` bytes (`47.08 MiB` vs D14 `51,351,349` bytes, `-3.9%`).
- **NativeAOT CLI & Smoke Verification** *(run against unchanged `src/` build)*:
  - CLI modes `--validate-config`, `--diff-config`, `--generate-sdk --lang ts` & `--lang csharp`, and `--export-openapi`: all exited `0`.
  - `./scripts/smoke-test.sh` against ClickHouse `25.3`: **PASSED** end-to-end (`engine ready after 2s`).
- **`native/test_artifact.py` Qualification (`ClickHouse 25.3`, all 4 modes passed)**:
  - Container image `--backend io_uring --permit-native`: `"backend": "io_uring"`, `events: 3`, `single_binary_bytes: 49367712`, `clean_shutdown: true`.
  - Container image `--backend auto`: `"backend": "managed"`, `events: 3`, `single_binary_bytes: 49367712`, `clean_shutdown: true`.
  - Host NativeAOT ELF `--backend io_uring --permit-native`: `"backend": "io_uring"`, `events: 3`, `single_binary_bytes: 49371872`, `clean_shutdown: true`.
  - Host NativeAOT ELF `--backend auto`: `"backend": "managed"`, `events: 3`, `single_binary_bytes: 49371872`, `clean_shutdown: true`.

## Constrained `1 vCPU (CPUQuota=50%) / 128 MiB (MemoryMax=128M, MemorySwapMax=0)` Cgroup + OTLP + MCP Startup Verification

Executed under `systemd-run --user --scope -p CPUQuota=50% -p MemoryMax=128M -p MemorySwapMax=0` with `OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4318`, `TelemetryEngine__ResourceBracket=auto`, `TelemetryEngine__EnableMcpServer=true`, and single functional requests (no load sweeps or throughput timing):

- Auto-selected bracket: `"nano"` (`96 MiB` RAM / `1` CPU core). Startup to `"Application started"`: ~`0.34 s`; zero `TypeLoadException` or OTLP initialization errors.
- **Cold RSS (at `/ready` `200`)**: `VmRSS` `51,224 kB` (`50.02 MiB` vs D14 `70,508 kB`, `-27.3%`; vs D13 `75,392 kB`, `-32.1%`), `RssAnon` `26,296 kB`, `RssFile` `6,572 kB`, `Private_Dirty` `44,652 kB`, `Pss` `47,045 kB`.
- **Functional Probes**: `--healthcheck` exited `0`; `POST /api/v1/telemetry/beacon?k=cg-key` returned `204` and flushed event to ClickHouse; unauthenticated `POST /api/v1/mcp` returned `401`; valid JWT `POST /api/v1/mcp` (`tools/list`) returned `200` listing all `6` non-admin read-only tools.
- **Warm RSS (post functional probes)**: `VmRSS` `52,916 kB` (`51.68 MiB` vs D14 `78,924 kB`, `-33.0%`; vs D13 `88,564 kB`, `-40.3%`), `RssAnon` `27,092 kB`, `RssFile` `6,572 kB`, `Private_Dirty` `46,344 kB`, `Pss` `48,673 kB`, cgroup `memory.peak` `30,896,128` bytes (`29.46 MiB` — anon/private/cache charged directly to the user scope). Clean `SIGTERM` shutdown exit `0` with `0` residual `cg_proj` test rows.

## Explicit Disclosures & Exclusions

- **Stryker Mutation Checks**: skipped per explicit owner instruction (`"Do not run Stryker for them"`).
- **Throughput / Latency Load Sweeps**: not run per the owner's 2026-10-30 measurement freeze in `AGENTS.md`.
- **Architecture CLI (`archy`)**: unavailable in the current environment (`which: no archy`), so `archy` preflight/verify could not execute locally.
- **Linux `arm64`**: container/CI workflow updates target `linux-arm64`, but native `arm64` execution was not run locally on the `x86_64` host.
