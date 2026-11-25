# Package C10 verification ledger — declarative behavioral actor cohorts

Package brief: [C10 behavioral cohorts](c10-behavioral-cohorts.md) on `feat/analytics-customization-c10-behavioral-cohorts`.

## Scope verified

- Implemented `TelemetryEngine:ActorCohorts` (`ActorCohortRegistry` enforcing `MaxActorCohorts` `1..128`, `^[a-z][a-z0-9_]{0,40}$`, `ActorKey` `user_id | session_id | object_id`, `1..8` combined `Include`/`Exclude` clauses, `WindowDays` `1..90`, `count | distinct_days | sum | avg | min | max`, finite thresholds, unit-safety pin enforcement, `0..16` event-field filters) plus `SavedReportOptions.Cohort`, `SchemaResponse.ActorCohorts`, `ProjectContext.ActorCohorts`, `ConfigurationValidationRunner`, `ConfigurationReloadCoordinator`, `Program.cs` live project scoping, and `TelemetryAotContext` AOT registration.
- Implemented `CohortClauseSql` + `QueryScope.Cohort` / `QueryScope.AliasEventType` integrated into `ScopeClause`, with deterministic `[to - WindowDays, to)` parameter binding, year `1900..2299` bounds validation (including comparison lookbacks), collision-free length-prefixed per-tenant keys (`concat(toString(length(tenant_id)), ':', tenant_id, ':', actor)`) preventing `TenantSet` cross-tenant actor leakage, 2-hop `AliasEventType` stitching via idempotent `IdentityStitching.AddParameter`, and strict rollup fences (`AnalyticsPlanner`, `RollupPlanner`, `PivotRollupPlanner`).
- Wired `?cohort=<name>` across `GetNamedMetric`, `GetSavedReport`, `GetAnalyticsPlan`, `GetEventTimeSeries`, `GetBreakdown`, `GetPivot`, `GetDistribution`, `GetActiveUsers`, `GetRetention`, and `GetFunnel`, plus `Tests/Stryker` byte-span synchronization for `Program.cs`.

## Checks run

- Release `-p:TreatWarningsAsErrors=true` build (`dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `BehavioralCohortParanoidTests`, `ArchitectureTests`, and `EngineSourceStyleTests`): **4,355/4,355 passed** (`0` failed, `0` skipped).
- Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **25,986/33,988 lines (`76.45%`)**, **8,694/10,959 branches (`79.33%`)**:
  - `IdentityStitching.cs` (`30/30 L`, `4/4 B`), `ScopeClause.cs` (`202/202 L`, `124/124 B`), `GetAnalyticsPlanEndpoint.cs` (`76/76 L`, `12/12 B`): **100.00% L & B**.
  - `ActorCohortRegistry.cs` (`142/142 L`, `100/110 B` `90.91%`), `CohortClauseSql.cs` (`165/165 L`, `61/64 B` `95.31%`), `SavedReportRegistry.cs` (`117/117 L`, `95/96 B` `98.96%`), `SavedReportRequestFactory.cs` (`64/64 L`, `84/85 B` `98.82%`): **100.00% Lines**.
- Real-dependency ClickHouse `25.3` integration run (`BehavioralCohortIntegrationTests|RichAnalyticsIntegrationTests|NamedMetricIntegrationTests|AnalyticsPlanningIntegrationTests`): **115/115 passed** (`0` failed, `0` skipped, `0` leaked containers), confirming 2-hop stitched include/exclude cohorts across all analytics endpoints, `?compare=previous_period` anchor shifting, saved-report inherited cohorts, rollup bypass (`source == "raw"`), and strict `(project_id, tenant_id)` and `TenantSet` actor isolation.

## Deferred / unavailable checks

- **Stryker.NET mutation testing**: deferred to the end of Wave 2 (`--since:wave2-base` after `C11`) per owner velocity instruction.
- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable (`ArchitectureTests` + `EngineSourceStyleTests` passed in `Tests.Unit`).
