# Package D9: Atomic live configuration reload

Branch: `feat/developer-operator-tools-d9-live-config-reload` (merges into `feat/developer-operator-tools`).

## User-visible outcome & exclusions
- Adds an opt-in operator live configuration reload endpoint (`POST /api/v1/telemetry/admin/reload`) and `SIGHUP` handler gated by `TelemetryEngine:AdminReloadKey` (`16..256` printable non-whitespace ASCII characters, strictly separated from `AllowedProjectKeys` and `IngestionKeys`, `404` when unconfigured, constant-time `X-Admin-Key` authentication).
- Atomically hot-swaps projects, schemas, metrics, segments, saved reports, computed dimensions, rollup definitions, ingestion API keys, `AdminReloadKey`, and NDJSON/CSV source mappings via lock-free `Volatile` runtime snapshots while tracking monotonic `ConfigRevision` (`GET /api/v1/schema`) and clearing `AnalyticsResultCache`.
- Reconciles additive ClickHouse `ADD COLUMN IF NOT EXISTS` columns, retention updates, and new rollups fail-closed (`503 storage_unavailable` on storage error) before swapping live state and synchronized with `ClickHouseBatchWriter` / `JournaledTelemetryBatchWriter`.
- Refuses destructive schema removals, incompatible column type changes, and startup-bound topological mutations (`WAL` directory, ClickHouse connection string, pool limits, Kafka connector, cache limits, HTTP/S3/GCS sources, JWT signing config, feature toggles) with `409 restart_required` while keeping active serving untouched.
