# Package A11 Verification Ledger

- **Branch**: `feat/correctness-and-safety-a11-adversarial-breaker-suites`
- **Date**: `2026-12-12`
- **Host**: Linux `x86_64` (CachyOS, Docker `29.9.2`, `.NET 10.0.10`, `liburing` `2.15`)

## Red-Phase Bug Reproduction (Pre-Fix)

1. `ApiAdversarialBreakerTests` run against unfixed engine: **`53 / 79` Failed**, reproducing live:
   - `ClickHouseFault` returning `503 Service Unavailable` + evicting ClickHouse pool on gzip bombs (`/validate`, `/tenants/attributes`, `/references/accounts`, `/import/ndjson?referenceTable=`, `/import/csv?referenceTable=`).
   - `NaN`, `Infinity`, `-Infinity` landing as `4/4` non-null rows in real ClickHouse `25.3` `global_events.internal_cost`.
   - Corrupt gzip/deflate crashing endpoints with `500 Internal Server Error`.
   - Raw TCP malformed chunked framing on `/track` and `/beacon` returning `413 Payload Too Large` instead of `400`.
   - Duplicate JSON keys (`tenantId`, `revenue`, MCP `method`) and trailing garbage on `/track` returning `202 Accepted`.
   - NUL/control characters in identifiers accepted (`202 Accepted`).
2. `Concurrent_Quarantine_Replay_Storm` run against unfixed engine: **Failed** (`Expected acceptedCount to be 1, but found 2`), confirming live concurrent double-replay TOCTOU race.

## Green-Phase Full Verification (Post-Fix)

| Gate | Command / Scope | Result |
| --- | --- | --- |
| **Native WAL Build** | `cc -std=c11 -O3 -fPIC -Wall -Wextra -Werror ... native/wal/nea_wal.c -luring -o /tmp/nealytics-native/libnealytics_wal.so` | **Passed** (`16 KiB`, `0` warnings) |
| **Solution Release Build** | `dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so` | **Passed** (`0` warnings, `0` errors across all `9` projects) |
| **NativeAOT Publish** | `dotnet publish src/Nealytics.Engine/Nealytics.Engine.csproj -c Release -r linux-x64 --self-contained true -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so` (invoked by `NativeAotPublishFixture`) | **Passed** (`0` warnings, `0` errors) |
| **Unit Suite (Full + Style/Vocab/Arch)** | `dotnet test tests/Nealytics.Engine.Tests.Unit/Nealytics.Engine.Tests.Unit.csproj -c Release -p:TreatWarningsAsErrors=true --no-build` | **`4,742 / 4,742` Passed** (`29 s`, `0` failed, `0` skipped) |
| **ClickHouse Torture Suite** | `dotnet test tests/Nealytics.ClickHouse.Tests/Nealytics.ClickHouse.Tests.csproj -c Release -p:TreatWarningsAsErrors=true --no-build` | **`3,263 / 3,263` Passed** (`3 s`, `0` failed, `0` skipped) |
| **Real-Kestrel API Suite (incl. 79 Breakers)** | `dotnet test tests/Nealytics.Engine.Tests.Api/Nealytics.Engine.Tests.Api.csproj -c Release -p:TreatWarningsAsErrors=true --no-build` | **`539 / 539` Passed** (`6 s`, `0` failed, `0` skipped) |
| **End-to-End Suite (Combinatorial + NativeAOT Chaos)** | `dotnet test tests/Nealytics.Engine.Tests.EndToEnd/Nealytics.Engine.Tests.EndToEnd.csproj -c Release -p:TreatWarningsAsErrors=true --no-build` | **`185 / 185` Passed** (`2 m 4 s`, `0` failed, `0` skipped) |
| **Stryker.NET Mutation Check** | `cd tests/Nealytics.Engine.Tests.Unit && dotnet stryker -p Nealytics.Engine.csproj -m "**/MeasureValueRules.cs" -m "**/ClickHouseFault.cs" -m "**/TrackRequestReader.cs" -m "**/GuardedRequestDecompression.cs" -m "**/IngestValidation.cs" -m "**/QuarantineStore.cs"` | **`87.70%` mutation score** (`236` mutants tested, `8` `NoCoverage` on `NotSupportedException` `Stream` boilerplate overrides in `GuardedDecompressionStream`) |
| **Container Hygiene** | `docker ps -a --filter "label=nealytics.scope"` | **`0` leaked containers** |
| **Archy Verification** | `which archy` | **`NO_ARCHY`** (tool not installed on host; reported accurately) |
| **Benchmarking / Profiling** | Stopped per `AGENTS.md` (2026-10-30 owner directive) | **Not run** |
| **ARM64 Native Check** | Host is Linux `x86_64` | **Not run on ARM64 hardware** |
