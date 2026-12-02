# Package D11 Verification Ledger: Declarative Fixture Runner & Schema Diff CLI

Date: 2026-12-02
Branch: `feat/developer-operator-tools-d11-fixture-runner-and-diff`
Environment: Linux `x86_64`, `libnealytics_wal.so` built with system `liburing`, ephemeral `clickhouse/clickhouse-server:25.3` (`1536m`).

## Verification Matrix & Results

1. **Source Style & Domain Vocabulary**:
   - `EngineSourceStyleTests`, `DomainVocabularyTests`, `ArchitectureTests` (+ full unit guard subset `788/788`): `100%` pass (`0` style/vocabulary/architecture violations).
2. **Release Build**:
   - `dotnet build Nealytics.slnx -c Release -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so`
   - Result: `0 Warning(s)`, `0 Error(s)`.
3. **Native WAL Suite (`Tests.Native`)**:
   - Result: `24/24` passed (`0` failed, `0` skipped).
4. **Full Unit Suite (`Tests.Unit --filter "Category!=PerformanceMeasurement"`)**:
   - Result: `4,541/4,541` passed (`0` failed, `0` skipped).
   - Whole-engine maintained source-only unit Cobertura: `87.97%` lines (`22,145/25,174`), `82.66%` branches (`11,365/13,749`).
   - `ConfigDiffAndFixturesParanoidTests` verified `--diff-config` categorization (`safe_live_reload`, `additive_migration`, `breaking_or_restart_required`, exit codes `0`/`1`/`2`), `SchemaFile` relative overrides, project-catalog add/remove detection, bounded fixture validation (`> 4` MiB, `> 64` cases, `> 10,000` events, unsupported kind, undeclared project/cohort/table/attribute), offline `plan_metric`/`plan_report` assertions, numeric tolerance & row-matching verifiers, and `Program.cs` CLI wiring.
5. **Real ClickHouse `25.3` Integration (`Tests.Integration`)**:
   - Filter: `FullyQualifiedName~ConfigDiffAndFixturesIntegrationTests`
   - Result: `1/1` passed (`0` failed, `0` skipped) — verified out-of-process CLI `--test-fixtures` execution against ClickHouse `25.3` across all 7 fixture kinds (`metric` with `hourly_purchase` rollup + `previous_period` delta, `plan_metric`, parameterized `report` with `ref.accounts.tier` LEFT JOIN, `breakdown` with stitched `big_buyers` cohort + `tenant_set`, hourly `timeseries`, stitched `identities` funnel, and unknown metric `404`), back-to-back idempotent `__fx_<guid>_*` isolation without count doubling, and exit `1` assertion failure diagnostics.
6. **Combined Normalized D11 Cobertura (`716 / 824 = 86.89%` lines, `369 / 537 = 68.72%` branches)**:
   - `FixtureModels`: `100.00%` L (`74/74`).
   - `ConfigDiffAndFixturesCliRunner`: `98.46%` L (`64/65`), `93.33%` B (`28/30`).
   - `ConfigDiffModels`: `90.00%` L (`9/10`).
   - `FixtureSuiteRunner`: `84.76%` L (`356/420`), `67.90%` B (`256/377`).
   - `ConfigDiffAnalyzer`: `83.53%` L (`213/255`), `65.38%` B (`85/130`).
   - Wave 5 diff-mode Stryker runs at the end of Wave 5 (`D12`).
