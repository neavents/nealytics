# Package C9 verification ledger — compound segments, approximate sketches & period comparisons

Package brief: [C9 rich expressions and sketches](c9-rich-expressions-and-sketches.md) on `feat/analytics-customization-c9-rich-expressions-and-sketches`.

## Scope verified

- Extended `FilterParser` / `QueryFilter` / `FilterNode` / `ScopeClause` / `EventSegmentRegistry` with bounded inequality (`!=`), set membership (`in(...)`, `not_in(...)`), prefix (`starts_with(...)`), and emptiness (`is_empty`, `is_not_empty`) operators plus recursive `All` / `Any` / `None` segment combinator trees (maximum `16` leaf filters and depth `4`, rejecting measure/unit leaks and cross-tenant exposure).
- Added HyperLogLog sketch cardinality (`approx_distinct` via `uniqCombined64`) and T-Digest streaming percentiles (`tdigest_p50`, `tdigest_p75`, `tdigest_p90`, `tdigest_p95`, `tdigest_p99` via `quantilesTDigest` / `quantileTDigestOrNull`) across `MeasureRegistry`, `NamedMetricRegistry`, `RollupRegistry`, `MetricAggregateSql`, `AnalyticsPlanner`, `AnalyticsPlanSql`, `GetPivotQuery`, `PivotRollupPlanner`, `GetBreakdownQuery`, `GetSchemaEndpoint`, and `ConfigurationValidationRunner`. Fixed conditional `approx_distinct` raw-vs-rollup `UNION ALL` state parity (`uniqCombined64State(if(..., target, NULL))`) and non-nullable conditional dimension fallback to raw.
- Added `ComparisonWindow` (`previous_period`, `previous_week`, `previous_year` within years `1900..2299`, exact `FormulaNumber` `delta` / `deltaPercent` with clean `null` on zero baselines) across `GetNamedMetricEndpoint`, `GetEventTimeSeriesEndpoint`, and `GetSavedReportEndpoint`, isolating `AnalyticsResultCache` keys by `compare` and invalidating cleanly.
- Synchronized shifted `Program.cs` byte spans across 17 `tests/Stryker/stryker-config.*.json` files.

## Checks run

- Release `-p:TreatWarningsAsErrors=true` build (`dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `RichAnalyticsParanoidTests`, `ArchitectureTests`, and `EngineSourceStyleTests`): **4,347/4,347 passed** (`0` failed, `0` skipped).
- Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **24,854/32,438 lines (`76.62%`)**, **8,431/10,599 branches (`79.54%`)**:
  - `ScopeClause.cs` (`197/197 L`, `124/124 B`), `FilterParser.cs` (`122/122 L`, `86/86 B`), `FilterNode.cs` (`19/19 L`, `8/8 B`), `FilterRejection.cs` (`13/13 L`, `9/9 B`), `QueryFilter.cs` (`27/27 L`, `12/12 B`), `NamedMetricRegistry.cs` (`116/116 L`, `110/110 B`), `SavedReportRequestFactory.cs` (`61/61 L`, `79/79 B`), `SavedReportRequest.cs` (`32/32 L`), `NamedMetricRequest.cs` (`23/23 L`), `GetAnalyticsPlanEndpoint.cs` (`73/73 L`, `12/12 B`), `GetNamedMetricEndpoint.cs` (`31/31 L`), `GetSavedReportEndpoint.cs` (`39/39 L`), `EventTimeSeriesRequest.cs` (`26/26 L`), `EventTimeSeriesResponse.cs` (`14/14 L`), `AnalyticsQueryBudget.cs` (`12/12 L`, `12/12 B`): **100.00% L & B**.
  - `AnalyticsPlanSql.cs` (`123/123 L`, `113/116 B` `97.41%`), `AnalyticsPlanner.cs` (`119/119 L`, `165/172 B` `95.93%`), `MetricAggregateSql.cs` (`47/47 L`, `41/42 B` `97.62%`), `EventSegmentRegistry.cs` (`142/142 L`, `109/124 B` `87.90%`): **100.00% Lines**.
  - `ComparisonWindow.cs`: **76/79 L (`96.20%`), 41/48 B (`85.42%`)** (`FormulaNumber` bit-overflow defensive null guards lines `124`, `137`, `156`).
- Real-dependency ClickHouse `25.3` integration run (`RichAnalyticsIntegrationTests|NamedMetricIntegrationTests|AnalyticsPlanningIntegrationTests`): **114/114 passed** (`0` failed, `0` skipped, `0` leaked containers), confirming compound segments, new filter operators, hybrid `approx_distinct` & `tdigest_p50..p95` execution over raw/rollup/hybrid windows, exact period comparisons, zero-baseline handling, and comparison cache isolation.

## Deferred / unavailable checks

- **Stryker.NET mutation testing**: deferred to the end of Wave 2 (`--since:wave2-base` after `C11`) per owner velocity instruction.
- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable (`ArchitectureTests` + `EngineSourceStyleTests` passed in `Tests.Unit`).
