# Package D16: v3.0.0 Global Release Readiness

## Goal

Complete the final release-engineering gates required to ship Nealytics `v3.0.0` cleanly as a single self-contained `.NET 10` NativeAOT executable and OCI container image:

1. **CI & Release Workflow Hardening**:
   - Wire `Nealytics.ClickHouse.Tests`, `Nealytics.Engine.Tests.Api`, and `Nealytics.Engine.Tests.EndToEnd` into `.github/workflows/ci.yml` alongside existing `unit-tests`, `integration-tests`, `native-wal-tests`, and `smoke-test`, and gate `publish-image` on all 7 jobs.
   - Build pinned static `liburing` (`d41bf9220ec39277ff235379e9089d9e0fd6c2a5`, SHA-256 verified) and `libnealytics_wal.so` inside CI `smoke-test`, CI `e2e-tests`, and `.github/workflows/release.yml` for both `linux-x64` and `linux-arm64` release tarballs.
   - Forward `NEALYTICS_NATIVE_LIBRARY` through `scripts/smoke-test.sh` to `dotnet publish`.
   - Generate and attach `SHA256SUMS.txt` alongside release tarballs in `.github/workflows/release.yml`.
2. **Release Metadata & Public Documentation**:
   - Stamp `<Version>3.0.0</Version>` in `src/Nealytics.Engine/Nealytics.Engine.csproj` and `src/Nealytics.ClickHouse/Nealytics.ClickHouse.csproj` (with domain-agnostic NuGet package metadata on `Nealytics.ClickHouse`).
   - Author `CHANGELOG.md` documenting `v3.0.0` capabilities and explicit `v2.0.0 -> v3.0.0` breaking/hardening migration notes.
   - Update `README.md` to reflect `.NET 10` NativeAOT and the `v3.0.0` `Nealytics.ClickHouse` driver (replacing outdated v2 `Octonica` ClickHouse 26.9 limitations).
3. **Full Real-Dependency Integration Suite & Production Docker Qualification**:
   - Fix `scripts/run-integration-tests.sh` to export `NEALYTICS_TEST_CLICKHOUSE_HTTP_PORT="${CH_HTTP_PORT}"` so ClickHouse HTTP differential oracle and ClickHouse-generated Parquet integration tests target the isolated ClickHouse container rather than host port `8123`.
   - Align `AnalyticsOutputFormatIntegrationTests` temporary table cleanup with `SuiteOwnsOnlyItsOwnDataTests` (`nealytics_core.rollup_` prefix) without relaxing the shared-table guard, and make `ParquetImportIntegrationTests` fallback timestamp generation culture-invariant ISO-8601.
   - Execute the full `407`-test `Nealytics.Engine.Tests.Integration` suite under `INTEGRATION_ISOLATED=1` and verify live production `Dockerfile` build, container `HEALTHCHECK`, ingestion commit, and v3.0.0 adversarial rejection behavior.

## Scope Boundaries

- No production engine C# behavior changed (`src/Nealytics.Engine/**` and `src/Nealytics.ClickHouse/**` C# sources untouched).
- `main` remains untouched per `AGENTS.md`; owner merges via PR and tags `v3.0.0-rc.1` / `v3.0.0` after review.
- Performance benchmarking and load sweeps remain halted per `AGENTS.md`.
