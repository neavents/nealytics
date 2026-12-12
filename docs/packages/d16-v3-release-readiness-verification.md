# Package D16 Verification Ledger

- **Branch**: `feat/developer-operator-tools-d16-v3-release-readiness`
- **Host platform**: Linux `x86_64`
- **Date**: 2026-12-12

## Executed Verification Commands & Results

1. **Full Real-Dependency Integration Suite (`INTEGRATION_ISOLATED=1`)**:
   - Command: `INTEGRATION_ISOLATED=1 ./scripts/run-integration-tests.sh -c Release -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so --logger "console;verbosity=minimal"`
   - Result: **Passed — `407/407`** (`0` failed, `0` skipped, `7m 38s`), exercising isolated ClickHouse `25.3`, S3 fixture `nealytics-s3-fixture:9e49d5e`, ClickHouse HTTP differential oracle (`None`/`LZ4`/`ZSTD`), ClickHouse C++ Arrow Parquet export/import round-trips, and `SuiteOwnsOnlyItsOwnDataTests`.
2. **Production Multi-Stage `Dockerfile` Build (`PublishAot=true` + Static `liburing`)**:
   - Command: `docker build -t nealytics:v3-rc-verify .`
   - Result: **Passed** (`106.0s`, `25/25` stages), producing a `254MB` `runtime-deps:10.0` OCI image with non-root user `nealytics` (`uid=999`) and a `49MB` self-contained NativeAOT ELF binary (`/app/Nealytics.Engine`).
3. **Live Production Container Verification (`nealytics:v3-rc-verify` vs ClickHouse `25.3`)**:
   - Exact `Dockerfile` `HEALTHCHECK`: `docker exec nealytics-d16-engine /app/Nealytics.Engine --healthcheck` -> printed `healthy`, exit `0`.
   - Probes: `GET /health` (`200`), `GET /ready` (`200`) in `2s`.
   - Ingestion & commit: `POST /api/v1/telemetry/track` -> `202 Accepted` -> WAL -> ClickHouse `SELECT count() FROM nealytics_core.global_events WHERE project_id = 'd16-live'` == `1`.
   - Adversarial v3.0.0 hardening live checks: duplicate JSON key -> `400`, corrupt gzip body -> `400`, NUL control character in `eventType` -> `400`.
   - Teardown: temporary containers, network, and `nealytics:v3-rc-verify` image removed cleanly (`0` leaked `nealytics.scope` containers).
4. **Full Solution Release Build (`TreatWarningsAsErrors=true`)**:
   - Command: `dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so --nologo`
   - Result: **Passed — `0 Warning(s), 0 Error(s)`** across all `9` projects.
5. **Managed & Wire-Protocol Test Suites (`--no-build`, Release)**:
   - `Nealytics.Engine.Tests.Unit`: **Passed — `4,753/4,753`** (`0` failed, `0` skipped, `28s`), including `EngineSourceStyleTests` (zero comments in `.github/workflows/*.yml`, `Dockerfile`, `*.csproj`) and `DomainVocabularyTests` (zero deployment vocabulary in `src/**`).
   - `Nealytics.ClickHouse.Tests`: **Passed — `3,263/3,263`** (`0` failed, `0` skipped, `3s`).
   - `Nealytics.Engine.Tests.Api`: **Passed — `556/556`** (`0` failed, `0` skipped, `7s`).
   - `Nealytics.Engine.Bench.Tests`: **Passed — `61/61`** (`0` failed, `0` skipped, `72ms`).

## Unrun / Unavailable / Inherited Boundaries (Reported Accurately)

- **`Nealytics.Engine.Tests.EndToEnd`**: Not re-run in `D16` because no engine runtime C# sources changed since Package `A12`, where `189/189` passed on the identical engine source (`b935fbc`). Production `Dockerfile` NativeAOT container smoke verification was executed directly in `D16`.
- **Stryker.NET mutation testing**: Not run in `D16` because no managed production `.cs` files were modified (last run in `A12`: `90.06%` on `169` mutants).
- **`linux-arm64` native/container execution**: Unavailable on this local Linux `x86_64` host; `release.yml` and `ci.yml` configure native `ubuntu-24.04-arm` / `linux/arm64` runners for tag and CI verification.
- **`archy` CLI verification**: Unavailable in this environment (`NO_ARCHY`).
- **Benchmarking / load sweeps**: Halted per `AGENTS.md`.
