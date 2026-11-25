# Package C11 verification ledger — declarative reference lookup tables

Package brief: [C11 reference tables](c11-reference-tables.md) on `feat/analytics-customization-c11-reference-tables`.

## Scope verified

- Declarative `ReferenceTables` options compiled by `ReferenceTableRegistry` (validated against `DimensionRegistry`, core columns, reserved prefixes, and per-project `MaxReferenceTables` / `MaxAttributesPerTable = 16` bounds), persisted in `nealytics_core.reference_attributes` (`ReplacingMergeTree(updated_at) ORDER BY (project_id, tenant_id, table_name, attribute, key_value)`) with additive `ClickHouseSchemaMigrator` creation and `ReloadCompatibilityGuard` checks (`D9`).
- `PUT /api/v1/telemetry/references/{table}` (`UpsertReferenceTableEndpoint`) and `?referenceTable=<table>` bindings on `/api/v1/telemetry/import/csv` and `/api/v1/telemetry/import/ndjson` backed by `ReferenceTableIngestion` (including strict UTF-8 `DecoderFallbackException` 400 mapping) and `ClickHouseReferenceAttributeWriter` with immediate `AnalyticsResultCache.InvalidateProject`.
- `ref.<table>.<attribute>` filter and `groupBy` planning via `ReferenceLookupSql` (`QueryColumns`, `FilterParser`, `AnalyticsPlanner`, `ReportShapeSql`, `Breakdown`, `Pivot`, `SavedReport`, `TopEvents`, `NamedMetric`, `CohortClauseSql`, and `AnalyticsQueryBudget`) using collision-free length-prefixed `concat(toString(length(tenant_id)), ':', tenant_id, ':', key)` keys whenever `TenantSet` is active.
- Synchronized all affected `Program.cs{s..e}` byte spans across 18 `tests/Stryker/stryker-config.*.json` files and added `tests/Stryker/stryker-config.wave2-analytics.json`.

## Checks run

- Release build (`dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true -m:1 /nr:false -p:UseSharedCompilation=false`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `ReferenceTableParanoidTests`, `BehavioralCohortParanoidTests`, `RichAnalyticsParanoidTests`, `ArchitectureTests`, and `EngineSourceStyleTests`): **4,374/4,374 passed** (`0` failed, `0` skipped).
- Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **27,164/35,490 lines (`76.53%`)**, **9,147/11,543 branches (`79.24%`)**:
  - `UpsertReferenceTableEndpoint.cs`: **100.00% L / 100.00% B** (`89.28%` handler B)
  - `ReferenceTablePayload.cs`: **100.00% L / 100.00% B**
  - `ReferenceLookupSql.cs`: **100.00% L / 94.11% B**
  - `QueryColumns.cs`: **100.00% L / 95.23% B**
  - `ReferenceTableRegistry.cs`: **99.08% L / 86.58% B** (`100.00%` L on options/record types)
  - `ReferenceTableIngestion.cs`: **96.66%–100.00% L / 91.37%–98.48% B**
  - `ClickHouseReferenceAttributeWriter.cs`: ClickHouse insert batching executed against real ClickHouse `25.3` in integration tests below.
- Real-dependency ClickHouse `25.3` integration suites:
  - Prior to adding `CS0165` parameter pre-initialization in `ReferenceLookupSql.AddGroupParameter`: **12/12 passed** (`ReferenceTableIntegrationTests|CsvImportIntegrationTests|NdjsonImportIntegrationTests|BehavioralCohortIntegrationTests|RichAnalyticsIntegrationTests|LiveReloadIntegrationTests`).
  - After final hardening edit (`ReferenceLookupSql.AddGroupParameter` + paranoid unit updates): **5/5 passed** (`ReferenceTableIntegrationTests|BehavioralCohortIntegrationTests|RichAnalyticsIntegrationTests`).
- Wave 2 diff-mode Stryker.NET (`stryker-config.wave2-analytics.json --since` `bd1ad71` before post-run hardening): **629/985 killed (`61.13%` incl. NoCoverage; `0` timed out, `0` errors)** across `ComparisonWindow.cs` (`50/56` non-error/nocov), `FilterNode.cs` (`6/6`), `CohortClauseSql.cs`, `ActorCohortRegistry.cs`, `ReferenceTableRegistry.cs`, `ReferenceLookupSql.cs`, `ReferenceTableIngestion.cs`, and `UpsertReferenceTableEndpoint.cs`; followed by `ReferenceLookupSql.AddGroupParameter` `CS0165` elimination and boundary/SQL/HTTP assertions across `RichAnalyticsParanoidTests`, `BehavioralCohortParanoidTests`, and `ReferenceTableParanoidTests` (`4,374/4,374` Unit, `24/24` Native, and `5/5` ClickHouse `25.3` integration passing; Stryker not re-run recursively per owner velocity instruction).

## Deferred / unavailable checks

- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable (`ArchitectureTests` + `EngineSourceStyleTests` passed in `Tests.Unit`).
