# Package C10 — declarative behavioral actor cohorts

Status: active specification on `feat/analytics-customization-c10-behavioral-cohorts`.

## Goal

Compile bounded, declarative `TelemetryEngine:ActorCohorts` behavioral definitions at startup and live-reload time with zero custom SQL, supporting frequency (`count`), active-day (`distinct_days`), and measure (`sum`, `avg`, `min`, `max`) thresholds across `1..90`-day rolling lookbacks, optional 2-hop `AliasEventType` identity stitching (`user_id`), and strict `(project_id, tenant_id)` / `tenant_set` isolation across all analytics query endpoints and `?compare=` comparisons.

## Scope

- Configuration & compilation: `TelemetryEngineOptions` (`ActorCohortOptions`, `ActorCohortClauseOptions`, max `32` cohorts per project, `1..8` combined `Include`/`Exclude` clauses, `WindowDays` `1..90`, `^[a-z][a-z0-9_]{0,40}$`, finite thresholds, unit-safety enforcement on unit-carrying measures), `ProjectSchemaOptions`, `ActorCohortRegistry`, `SavedReportOptions.Cohort`, `ProjectContext`, `Program.cs`, `ConfigurationValidationRunner`, and `SchemaResponse` (`TelemetryAotContext`).
- SQL planning & rollup fences: `CohortClauseSql` + `QueryScope.Cohort` / `QueryScope.AliasEventType` integrated into `ScopeClause`, forcing `AnalyticsPlanner`, `RollupPlanner`, and `PivotRollupPlanner` cleanly onto raw paths when a cohort is active.
- Endpoints: optional `?cohort=<name>` across `GetNamedMetric`, `GetEventTimeSeries`, `GetBreakdown`, `GetPivot`, `GetFunnel`, `GetRetention`, `GetActiveUsers`, `GetDistribution`, `GetSavedReport`, and `GetAnalyticsPlan`, with strict `400` validation and point-in-time window shifting during `?compare=previous_period|previous_week|previous_year`.
