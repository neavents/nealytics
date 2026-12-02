# Package C9 brief — compound segment combinators, approximate sketches & period comparisons

Branch: `feat/analytics-customization-c9-rich-expressions-and-sketches` (branched from Wave 1 baseline).

## 1. User-visible outcome and explicit exclusions
- **Compound segment combinators & string/set filter operators**:
  - `EventSegments` accept bounded recursive `All`, `Any`, and `None` boolean groups (depth `<= 4`, total leaf predicates `<= 32`, explicit `Filters` compatibility preserved).
  - `FilterParser` adds dimension/column operators: `col!=val`, `col:in(v1,...,v32)`, `col:not_in(v1,...,v32)`, `col:starts_with(prefix)`, `col:is_empty`, and `col:is_not_empty`.
- **Approximate sketches**:
  - `approx_distinct` (`uniqCombined64`) on active measures or groupable columns (`NamedMetric.Dimension` or `Measure`) and `tdigest_p50`/`tdigest_p75`/`tdigest_p90`/`tdigest_p95`/`tdigest_p99` (`quantilesTDigest`) across `MeasureRegistry`, `NamedMetricRegistry`, `RollupRegistry` (`DistinctDimensions` + `tdigest_p*` measure aggregations), `AnalyticsPlanner`, and `AnalyticsPlanSql`.
  - Requires explicit `accuracy=approximate` (and rejects `accuracy=exact`) matching existing C8 contracts.
- **Declarative period comparisons**:
  - `?compare=previous_period|previous_week|previous_year` on `/api/v1/analytics/metrics/{name}`, `/api/v1/analytics/timeseries`, and `/api/v1/analytics/reports/{name}` (scalar, table, and timeseries shapes), returning `previousFrom`, `previousTo`, `previousValue`/`previousTotalCount`, `delta`/`deltaCount`, and `deltaPercent` (null on zero baseline).
- **Exclusions**:
  - Zero user-supplied SQL expressions or regex arbitrary predicates (`like` / regex skipped for safety; only prefix `starts_with` via ClickHouse `startsWith`).
  - Behavioral actor cohorts (`C10`) and reference lookup tables (`C11`) remain separate packages.

## 2. Current behavior and compatibility requirements
- Existing flat `EventSegments.Filters` retain exact compilation order, validation messages, and `UnitSafety` semantics.
- Compound `Any`/`None` segment branches never satisfy `UnitSafety` single-unit pinning (`FiltersOneUnit` inspects only top-level `All` equality filters).
- Existing `p50..p99` exact (`quantileExactOrNull`) and approximate (`quantileOrNull`) raw queries stay byte-compatible.
- `compare` query parameter omits all comparison fields when unspecified (`JsonIgnoreCondition.WhenWritingNull`).

## 3. Affected code/data boundaries and dependencies
- `Infrastructure/Query`: `QueryFilter.cs`, `FilterParser.cs`, `FilterRejection.cs`, `FilterNode.cs`, `QueryScope` (`ScopeClause.cs`), `ComparisonWindow.cs`, `UnitSafety.cs`, `AnalyticsQueryBudget.cs`, `MetricAggregateSql.cs`, `AnalyticsPlanner.cs`, `AnalyticsPlanSql.cs`.
- `Infrastructure/Configuration`: `EventSegmentRegistry.cs`, `MeasureRegistry.cs`, `NamedMetricRegistry.cs`, `RollupRegistry.cs`, `TelemetryEngineOptions.cs` (only on `NamedMetricOptions` / `RollupOptions` / `EventSegmentOptions`), `ProjectSchemaUnion.cs`, `ClickHouseSchemaMigrator.cs`.
- `Features/GetNamedMetric`, `Features/GetEventTimeSeries`, `Features/GetSavedReport`, `Features/GetSchema`, `Features/GetAnalyticsPlan`, `Infrastructure/Serialization/GlobalTelemetryPayload.cs`.

## 4. Main failure modes
- Invalid filter syntax (`in()`, `>32` items, empty `starts_with()`, `>=1900` calendar underflow on `compare=previous_year`), invalid `compare` value, >4 nesting depth, or >32 leaf predicates -> deterministic `400 Bad Request` before ClickHouse acquires a connection.
- `Any` unit filter spoofing (`Any: ["currency:USD", "country:TR"]`) -> blocked by keeping `UnitSafety` strictly scoped to unambiguous top-level equality constraints.
- Zero/null baseline in `deltaPercent` -> returns `null` rather than dividing by zero or emitting `Infinity`/`NaN`.

## 5. Acceptance checks
- Release `-p:TreatWarningsAsErrors=true` build (`0W/0E`).
- Full `Tests.Unit` (`ArchitectureTests`, `EngineSourceStyleTests`, updated `SavedReport*`/`NamedMetric*` tests, new `RichAnalyticsParanoidTests.cs`), `Tests.Native` (`24/24`), and `100.00%` line/branch Cobertura coverage on changed `C9` files.
- Real `clickhouse/clickhouse-server:25.3` integration suite (`RichAnalyticsIntegrationTests` + `NamedMetricIntegrationTests` + `AnalyticsPlanningIntegrationTests`).

## 6. Rollout / disable path
- All `C9` features are additive per metric/segment/rollup declaration or per `?compare=` query parameter; existing schemas, rollups, and endpoints behave identically when unused.
