# Package D9 verification ledger — atomic live configuration reload

Package brief: [D9 live configuration reload](d9-live-config-reload.md) on `feat/developer-operator-tools-d9-live-config-reload`.

## Scope verified

- Opt-in operator reload credential `TelemetryEngine:AdminReloadKey` validated in `ConfigurationValidationRunner.ValidateOptions` (`16..256` printable non-whitespace ASCII chars, disjoint from `AllowedProjectKeys` and `IngestionKeys`), exposed via `POST /api/v1/telemetry/admin/reload` (`404` when unconfigured) with length-invariant SHA-256 + `CryptographicOperations.FixedTimeEquals` authentication and `ConfigurationReloadSignalService` (`PosixSignal.SIGHUP`).
- Lock-free `Volatile` atomic snapshots across `ProjectCatalog` (`ConfigRevision` exposed in `GET /api/v1/schema` incrementing atomically from `1`), `ApiKeyValidator`, `NdjsonSourceMappings`, and `CsvSourceMappings`; full `AnalyticsResultCache.ClearAll()` global-epoch invalidation on reload; `liveProjectScope` request-scoped DI resolution when multi-project or live reload is active while preserving legacy singleton lifetimes when disabled; `ProjectScopeMiddleware` exclusion for `/api/v1/telemetry/admin`.
- Strict `ReloadCompatibilityGuard` rejecting topological mutations and destructive schema removals/type changes with `409 restart_required` (`Reasons[]`), plus fail-closed `422 invalid_configuration` and `503 storage_unavailable` preservation of live serving state.
- Synchronized additive ClickHouse reconciliation (`ADD COLUMN IF NOT EXISTS`, retention TTL, additive rollups via `ClickHouseSchemaMigrator.ReconcileAsync`) guarded inside `JournaledTelemetryBatchWriter.ExecuteExclusiveAsync` and atomically updating `ClickHouseBatchWriter`'s `WriterSnapshot` (`TelemetryColumnLayout` + `InsertCommand` + `SchemaFingerprint`).
- Registered `ReloadConfigurationResponse` and `ReloadErrorResponse` in `TelemetryAotContext`, added `tests/Stryker/stryker-config.reload.json`, and synchronized shifted byte spans across all affected `tests/Stryker/stryker-config.*.json` configs.

## Checks run

- Release `-p:TreatWarningsAsErrors=true` build (`dotnet build -c Release -p:TreatWarningsAsErrors=true`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `LiveReloadParanoidTests`, `ProjectContextProgramTests`, `NamedMetricStartupTests`, `ArchitectureTests`, and `EngineSourceStyleTests`): **4,334/4,334 passed** (`0` failed, `0` skipped).
- Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **23,041/30,766 lines (`74.89%`)**, **7,887/9,982 branches (`79.01%`)**:
  - `ProjectCatalog.cs` (`118/118 L`, `76/76 B`), `AnalyticsResultCache.cs` (`308/308 L`, `120/120 B`), `JournaledTelemetryBatchWriter.cs` (`168/168 L`, `84/84 B`), `CsvSourceMappings.cs` (`58/58 L`, `56/56 B`), `NdjsonSourceMappings.cs` (`30/30 L`, `28/28 B`), `ConfigurationValidationRunner.cs` (`236/236 L`, `144/144 B`), `ReloadConfigurationEndpoint.cs` (`44/44 L`, `8/8 B`), `ReloadConfigurationModels.cs` (`20/20 L`), `ProjectScopeMiddleware.cs` (`94/94 L`): **100.00% L & B**.
  - `ReloadCompatibilityGuard.cs`: **480/480 L (100.00%)**, **502/504 B (99.60%)**.
  - `ConfigurationReloadCoordinator.cs`: **346/358 L (96.65%)**, **68/72 B (94.44%)** (`SIGHUP` OS signal handler lines covered cleanly outside process-killing signal delivery).
- Real-dependency ClickHouse `25.3` integration run (`LiveReloadIntegrationTests|NamedMetricIntegrationTests|AnalyticsPlanningIntegrationTests`): **112/112 passed** (`0` failed, `0` skipped, `0` leaked containers), confirming live `ADD COLUMN IF NOT EXISTS` for new `LowCardinality(String)` and `Nullable(Int64)` columns, cache invalidation (`HIT -> reload -> MISS`), rotated key ingestion, new named metric query, and breakdown grouping over the newly added dimension without host restart.
- Wave 1 diff-mode Stryker (`stryker-config.reload.json --since` `dd14ac3`): **470/489 (`96.11%`)** (`469` killed, `1` timeout, `16` survived, `3` uncovered); preliminary diff run on `stryker-config.config-validation.json` scored `74/130` (`56.92%`) prior to broadening its `test-case-filter` and aligning `thresholds.low = 100`. Post-Stryker full Release verification passes (`0` warnings/errors, `24/24` Native, `4,334/4,334` Unit).

## Deferred / unavailable checks

- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable (`ArchitectureTests` + `EngineSourceStyleTests` passed in `Tests.Unit`).
