# Package D11: Declarative Fixture Runner & Schema Diff CLI

Status: locally qualified on `feat/developer-operator-tools-d11-fixture-runner-and-diff` (see [verification ledger](d11-fixture-runner-and-diff-verification.md)).

## User-visible outcome

- **Configuration Compatibility Diff CLI (`--diff-config --baseline <path> --candidate <path>`)**:
  - Loads and validates both baseline and candidate `TelemetryEngine` configurations (supporting `{ "TelemetryEngine": { ... } }` and direct options JSON, plus relative `SchemaFile` overrides).
  - Combines `ReloadCompatibilityGuard.Check` and `ReloadCompatibilityGuard.RequiresStorageReconciliation` with granular diff entries across project definitions, dimensions, measures, tenant attributes, reference tables, computed dimensions, named metrics, segments, actor cohorts, saved reports, rollups, retention, source mappings, connectors, outbound sinks, and engine topology.
  - Categorizes each change as `safe_live_reload`, `additive_migration`, or `breaking_or_restart_required` and emits `ConfigDiffResponse` JSON to `stdout`:
    - Exit `0`: zero breaking/restart-required changes (`compatibleWithLiveReload = true`).
    - Exit `1`: one or more breaking or restart-required changes detected.
    - Exit `2`: missing flags, unreadable/malformed files, or invalid engine configuration (structured JSON error on `stderr`).
- **Declarative Ephemeral Fixture Test Runner (`--test-fixtures <path>`)**:
  - Validates bounded fixture suites (`<= 4` MiB file size, `<= 64` test cases, `<= 10,000` events, zero custom SQL).
  - Isolates each execution under a synthetic `__fx_<guid>_<projectId>` project scope against ClickHouse so concurrent or repeated fixture runs never pollute production data or collide.
  - Reconciles ClickHouse columns and Materialized View rollups, writes fixture tenant attributes, reference lookup rows, and telemetry events synchronously (`EnableAsyncInsert = false`), executes `metric`, `report`, `breakdown`, `timeseries`, `funnel`, `plan_metric`, and `plan_report` assertions through the production request factories and ClickHouse queries, and cleans up synthetic fixture state in `finally`.
  - Exit `0` when all cases pass, `1` when one or more fixture assertions fail, `2` on invalid input or ClickHouse unavailability.
