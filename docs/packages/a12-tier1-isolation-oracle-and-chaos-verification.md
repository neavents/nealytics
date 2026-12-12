# Package A12 Verification Ledger

- **Branch**: `feat/correctness-and-safety-a12-tier1-isolation-oracle-and-chaos`
- **Date**: `2026-12-12`
- **Host**: Linux `x86_64` (CachyOS, Docker `29.9.2`, `.NET 10.0.10`, `liburing` `2.15`)

## Red-Phase Bug Reproductions (Pre-Fix)

1. `MultiTenantIsolationAndCacheOracleTests` against unfixed engine:
   - Duplicate `project_id`, `tenant_id`, and `tenant_set` JWT claims returned `200 OK` instead of `403 Forbidden`.
   - Admin `/api/v1/analytics/metrics/total_rev/explain` and `/reports/exec_summary/explain` returned `X-Nealytics-Cache` headers (cached).
2. `StreamingConnectorAndOsFaultChaosEndToEndTests` (`Kafka_Poison_Pill_Storm`) against standalone NativeAOT ELF:
   - Run 1 crashed on startup: `DllNotFoundException: Unable to load shared library 'libdl'`.
   - Run 2 (after `libdl` resolver) crashed on startup: `InvalidOperationException` in `Confluent.Kafka.Impl.Librdkafka.SetDelegates` (NativeAOT trimming).
   - Run 3 (after trimmer root) crashed on startup: `DllNotFoundException: Failed to load the librdkafka native library`.
   - Run 4 (after `librdkafka` DllImportResolver) connected, ingested offsets `0..2`, and crashed host (`StopHost`) on offset `3` (Kafka tombstone `null`) inside `QuarantineEntry.Validate`.

## Green-Phase Full Verification (Post-Fix)

| Gate | Command / Scope | Result |
| --- | --- | --- |
| **Zero-Comment Check (New A12 Files)** | `grep -nE "^\s*(//|/\*|\*)"` on all 3 new A12 test files + `EngineSourceStyleTests` | **Passed** (`ZERO_COMMENTS_OK`, `0` comments) |
| **Solution Release Build** | `dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so` | **Passed** (`0` warnings, `0` errors across all `9` projects) |
| **Standalone NativeAOT Publish** | `dotnet publish src/Nealytics.Engine/Nealytics.Engine.csproj -c Release -r linux-x64 --self-contained true -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so` | **Passed** (`0` warnings, `0` errors) |
| **Unit Suite (Full + Style/Vocab/Arch)** | `dotnet test tests/Nealytics.Engine.Tests.Unit/Nealytics.Engine.Tests.Unit.csproj -c Release -p:TreatWarningsAsErrors=true --no-build` | **`4,753 / 4,753` Passed** (`28 s`, `0` failed, `0` skipped) |
| **ClickHouse Torture Suite** | `dotnet test tests/Nealytics.ClickHouse.Tests/Nealytics.ClickHouse.Tests.csproj -c Release -p:TreatWarningsAsErrors=true --no-build` | **`3,263 / 3,263` Passed** (`3 s`, `0` failed, `0` skipped) |
| **Real-Kestrel API Suite (Contract + Breakers + Isolation/Oracle)** | `dotnet test tests/Nealytics.Engine.Tests.Api/Nealytics.Engine.Tests.Api.csproj -c Release -p:TreatWarningsAsErrors=true --no-build` | **`556 / 556` Passed** (`7 s`, `0` failed, `0` skipped) |
| **End-to-End Suite (Combinatorial + Unified + NativeAOT Chaos + Seccomp)** | `dotnet test tests/Nealytics.Engine.Tests.EndToEnd/Nealytics.Engine.Tests.EndToEnd.csproj -c Release -p:TreatWarningsAsErrors=true --no-build` | **`189 / 189` Passed** (`3 m 57 s`, `0` failed, `0` skipped) |
| **Stryker.NET Mutation Check** | `cd tests/Nealytics.Engine.Tests.Unit && dotnet stryker -p Nealytics.Engine.csproj -m "**/ReadClaims.cs" -m "**/ProjectScopeMiddleware.cs" -m "**/QuarantineEntry.cs"` | **`90.06%` mutation score** (`169` mutants tested, `2` `NoCoverage`) |
| **Container Hygiene** | `docker ps -a --filter "label=nealytics.scope"` | **`0` leaked containers** |
| **Archy Verification** | `which archy` | **`NO_ARCHY`** (not installed on host) |
| **Benchmarking / ARM64** | Stopped per `AGENTS.md` (2026-10-30) / host is `x86_64` | **Not run** |
