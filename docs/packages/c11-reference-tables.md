# Package C11 — declarative reference lookup tables

Status: active specification on `feat/analytics-customization-c11-reference-tables`.

## Goal

Support project-scoped, tenant-isolated declarative lookup tables (`TelemetryEngine:ReferenceTables`, backed by `nealytics_core.reference_attributes` on `ReplacingMergeTree(updated_at)`) with transactional batch upserts (`PUT /api/v1/telemetry/references/{table}` and CSV/NDJSON `?referenceTable=<table>` import bindings), instant `AnalyticsResultCache` project invalidation, and seamless filtering and grouping (`ref.<table>.<attribute>`) across core analytics queries.

## Scope

- Configuration, registry & schema reconciliation: `TelemetryEngineOptions` (`ReferenceTableOptions`, `ReferenceAttributeOptions`, `MaxReferenceTables` `1..64`, `MaxReferenceRowBatch` `1..50_000`), `ProjectSchemaOptions`, `ReferenceTableRegistry`, `StorageSchema`, `ProjectSchemaUnion`, `ClickHouseSchemaMigrator`, `ReloadCompatibilityGuard`, `ProjectContext`, `Program.cs`, `ConfigurationValidationRunner`, `ConfigurationReloadCoordinator`, `SchemaResponse`, `GetSchemaEndpoint`, and `TelemetryAotContext`.
- Reference ingestion: `PUT /api/v1/telemetry/references/{table}` (`UpsertReferenceTableEndpoint`, `IReferenceAttributeWriter`, `ClickHouseReferenceAttributeWriter`) + `?referenceTable=<table>` bindings on `POST /api/v1/telemetry/import/csv` and `POST /api/v1/telemetry/import/ndjson` with server-key auth, strict length/character/attribute bounds, and immediate `AnalyticsResultCache.InvalidateProject`.
- Query integration: `QueryColumns` (`ref.<table>.<attribute>` filter & groupBy resolution), `ReferenceLookupSql` (`argMax(value, updated_at)` / collision-free length-prefixed `(tenant_id, key_value)` lookup for `TenantSet`, unmatched key `''` semantics on `is_empty`/`!=`/`not_in`), `ScopeClause`, `GetBreakdownQuery`, `GetPivotQuery`, `GetSavedReportQuery`/`ReportShapeSql`, and rollup raw fences (`AnalyticsPlanner`, `RollupPlanner`, `PivotRollupPlanner`).
