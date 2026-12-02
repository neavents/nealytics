# Work package D13 — Footprint & container optimization

Status: Verified (see [D13 verification ledger](d13-footprint-optimization-verification.md))

Branch: `feat/developer-operator-tools-d13-footprint-optimization` (from `feat/developer-operator-tools` `0fc48cc`)

## Problem

Baseline footprint inspection of `Nealytics.Engine` (single self-contained executable with MCP and all features enabled, excluding ClickHouse) showed:

- Single-file binary: `64.3 MiB` (`EnableCompressionInSingleFile=true`)
- Extracted native bundle (`DOTNET_BUNDLE_EXTRACT_BASE_DIR`): `34.1 MiB` (`16 KiB` `libnealytics_wal.so` + three `~12 MiB` copies of `librdkafka`: `librdkafka.so`, `alpine-librdkafka.so`, `centos8-librdkafka.so`)
- `1 vCPU / 256 MiB` runtime container memory: `~205.8 MiB` cold / `~205.6 MiB` warmed `VmRSS` (`~88.5 MiB` `RssShmem` from compressed single-file assemblies decompressed into non-evictable Linux `memfd`, plus static multi-heap Server GC reserves)
- Runtime Docker stage installed `curl` + `libcurl` + `apt` solely for `HEALTHCHECK`

## Scope

1. Set `<EnableCompressionInSingleFile>false</EnableCompressionInSingleFile>` in `src/Nealytics.Engine/Nealytics.Engine.csproj` so Linux `mmap`s read-only IL/metadata directly from the executable (`RssFile`, kernel-reclaimable and page-shared) rather than anonymous `memfd` (`RssShmem`).
2. Enable `<PublishTrimmed>true</PublishTrimmed>` with `<TrimMode>partial</TrimMode>` and fix the 4 `IL2026` `Results.Json(parsed.Error, ...)` calls (`GetAnalyticsPlanEndpoint`, `GetNamedMetricEndpoint`, `GetSavedReportEndpoint`) to pass `TelemetryAotContext.Default.String`.
3. Enable adaptive Server GC (`<GarbageCollectionAdaptationMode>1</GarbageCollectionAdaptationMode>`) so small VMs/containers scale heap count and reserves down automatically while large hosts still scale up under load.
4. Exclude redundant `alpine-librdkafka` and `centos8-librdkafka` native assets from `linux-x64` / `linux-arm64` publishes via `ExcludeRedundantLibrdkafkaNativeAssets`, cutting extracted native bundle size from `34.1 MiB` to `~12.0 MiB` and trimming `~24 MiB` from the binary.
5. Add built-in `--healthcheck [--url <http-url>]` CLI (`HealthCheckCliRunner`), remove `curl` from the runtime `Dockerfile` stage, update `HEALTHCHECK` to `CMD ["/app/Nealytics.Engine", "--healthcheck"]`, and reject `X-Admin-Key` on MCP requests in `McpToolDispatcher.HasForbiddenCredential`.

## Non-goals

- Full `PublishAot=true` (blocked cleanly until v4 by `Octonica.ClickHouseClient` `IL3053`, static linking of `liburing`/`librdkafka`, `Serilog`/`OpenTelemetry` `IL2104`, and Minimal API Request Delegate Generator refactoring).
- Alpine musl `librdkafka` support in the Debian/glibc `runtime-deps:10.0` container image.
- Benchmark sweeps, throughput tests, or latency measurement (benchmarking freeze of `2026-10-30` remains active).

## Verification Plan

- Zero style violations (`EngineSourceStyleTests`, `DomainVocabularyTests`, zero comments, zero `var`).
- Release solution build with `-p:TreatWarningsAsErrors=true` (`0` warnings, `0` errors).
- `Tests.Native` (`24/24`) and full `Tests.Unit` (`Category!=PerformanceMeasurement`) + Cobertura coverage.
- Real ClickHouse `25.3` integration suite (`McpServerIntegrationTests`, `ConfigDiffAndFixturesIntegrationTests`, `OpenApiAndSdkIntegrationTests`).
- Diff-mode Stryker mutation testing (`tests/Stryker/stryker-config.d13-footprint.json` with `--since`).
- Single-file `linux-x64` publish verification: extracted native bundle contents (`librdkafka.so` + `libnealytics_wal.so` only), `native/test_artifact.py` (`--backend io_uring --permit-native` and `--backend auto`), live `--healthcheck` probe, and post-optimization `1 vCPU / 128 MiB` cgroup RSS measurement.
