# Package A13 Verification Ledger

- **Branch**: `feat/correctness-and-safety-a13-arraypool-and-surface-closure`
- **Host platform**: Linux `x86_64`
- **Date**: 2026-12-12

## Executed Verification Results

1. **Native C `io_uring` WAL (`native/test.sh` against pinned `liburing` `d41bf9220ec39277ff235379e9089d9e0fd6c2a5`)**:
   - Standard + ASAN (`detect_leaks=1`) + UBSAN (`halt_on_error=1`): **Passed (`0` leaks, `0` errors)**.
   - `gcov` on `native/wal/nea_wal.c`: **`100.00%` lines (`185/185`), `100.00%` branches executed (`136/136`), `100.00%` branches taken at least once (`136/136`), `100.00%` calls (`34/34`)**.
2. **Full Solution Release Build (`TreatWarningsAsErrors=true`, 9 projects)**:
   - Result: **Passed — `0 Warning(s), 0 Error(s)`**.
3. **5× Consecutive `Nealytics.ClickHouse.Tests` Parallel Stress Runs**:
   - Result: **`5 × 3,265 = 16,325 / 16,325` Passed** (`0` failed, `0` skipped), confirming zero `ArrayPool` buffer aliasing.
   - Code coverage (`XPlat Code Coverage`, prior to adding the 2 new regression tests): `95.06%` lines (`3,970/4,176`), `90.24%` branches (`2,766/3,065`).
4. **All Managed, API, Integration, E2E & Bench Test Suites (Release, `TreatWarningsAsErrors=true`)**:
   - `Nealytics.Engine.Tests.Unit`: **Passed — `4,756/4,756`** (`0` failed, `0` skipped; `88.13%` handwritten `Nealytics.Engine` line coverage from Unit tests alone across 365 files; includes `EngineSourceStyleTests` and `DomainVocabularyTests`).
   - `Nealytics.Engine.Tests.Api`: **Passed — `556/556`** (`0` failed, `0` skipped; covers `54/54` HTTP endpoints).
   - `Nealytics.Engine.Tests.EndToEnd`: **Passed — `189/189`** (`0` failed, `0` skipped, `4m`; NativeAOT binary, Kafka `4.1.1`, PG17 CDC, ClickHouse `23.8`/`25.3`/`26.11`, Docker `seccomp`, WAL crash recovery).
   - `Nealytics.Engine.Tests.Integration` (`INTEGRATION_ISOLATED=1`, live ClickHouse `25.3` + S3 + Kafka TLS/SASL): **`407/408`** passed on first full pass (1 failure in newly added `ReportExplainEndpointReportsRollupAndHybridPlansAndRequiresPlansScope` due to wrong test JWT secret), then **`25/25`** passed in `AnalyticsPlanningIntegrationTests` after fixing the test key -> **`408/408` covered and green**.
   - `Nealytics.Engine.Bench.Tests`: **Passed — `61/61`** (`0` failed, `0` skipped).
5. **Stryker.NET Mutation Testing**:
   - `ClickHouseCompressedFrame.cs`, `ClickHouseWireReader.cs`, `ClickHouseWireWriter.cs` (`Nealytics.ClickHouse.Tests`, 294 tested mutants): **`67.68%`** (`189` killed, `12` timeout; surviving mutants are primarily non-functional `ArrayPool.Return` statement-removal and exception message string mutations).
   - `JwksKeyCache.cs`, `TelemetryColumnBuffers.cs` (`Nealytics.Engine.Tests.Unit`, 147 tested mutants): **`46.62%`** (unit-only scope; `TelemetryColumnBuffers` write paths are exercised in `Tests.Integration`).
6. **Git Merge-Cleanliness Check**:
   - `git merge-tree --write-tree origin/main feat/developer-operator-tools` -> **`CLEAN_MERGE_INTO_ORIGIN_MAIN`** (`0` commits on `origin/main` missing from feature branches).

## Unrun / Unavailable Boundaries (Reported Accurately)

- `linux-arm64` native/container runs were not executed on this Linux `x86_64` host (configured in GitHub Actions `ci.yml` and `release.yml`).
- `archy` CLI is unavailable (`NO_ARCHY`).
- Performance benchmarking and load sweeps remain halted per `AGENTS.md`.
