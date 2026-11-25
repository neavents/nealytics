# Package A9 verification ledger — per-tenant read quotas, ClickHouse scan budgets & result cache

Package brief: [A9 query quotas and cache](a9-query-quotas-and-cache.md) on `feat/correctness-and-safety-a9-query-quotas-and-cache`.

## Scope verified

- Bounded `TenantQueryGate` per-project (`MaxConcurrentQueriesPerProject`, default `64`, range `1..4096`) and per-tenant (`MaxConcurrentQueriesPerTenant`, default `32`, range `1..MaxConcurrentQueriesPerProject`) active query tracking with instant slot cleanup (`ActiveProjectEntries == 0`, `ActiveTenantEntries == 0` under idle/10,000-tenant stress) and `429 query_concurrency_exceeded` (`Retry-After: 1`).
- Read-pool ClickHouse session limits in `ClickHouseConnectionFactory` (`QueryMaxExecutionSeconds`, `QueryMaxRowsToRead`, `QueryMaxBytesToRead`, and `read_overflow_mode = 'throw'`), leaving write, probe, and maintenance pools unconstrained; mapped ClickHouse overflow codes (`158`, `307`, `396`) via `ClickHouseQueryBudgetFault` to `422 query_budget_exceeded`.
- Opt-in, byte-bounded `AnalyticsResultCache` (`EnableQueryResultCache = false` default, LRU eviction, deterministic TTL expiration, 256-bit `SHA-256` tenant/scope/epoch/query isolation, `X-Nealytics-Cache: HIT|MISS|BYPASS`, `Cache-Control: no-cache/no-store`, `/schema` & `/plan` bypass, streaming `> MaxEntryBytes` passthrough via `BoundedResponseCaptureStream`, and immediate project invalidation on `UpsertTenantAttributesEndpoint`).
- Offline CLI validation (`--validate-config`) updated cleanly in `ConfigurationValidationRunner`.
- Synchronized all 40 `Program.cs{s..e}` byte spans across `tests/Stryker/stryker-config.*.json` and added `tests/Stryker/stryker-config.query-governance.json`.

## Checks run

- Release build (`dotnet build Nealytics.slnx -c Release -warnaserror -m:1 /nr:false -p:UseSharedCompilation=false`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `QueryGovernanceParanoidTests`, `ArchitectureTests`, and `EngineSourceStyleTests`): **4,296/4,296 passed** (`0` failed, `0` skipped).
- Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **20,622/28,114 lines (`73.35%`)**, **7,074/9,038 branches (`78.27%`)**:
  - `TelemetryEngineOptions.cs`: **134/134 L (100.00%)**
  - `ClickHouseQueryBudgetFault.cs`: **7/7 L, 10/10 B (100.00% / 100.00%)**
  - `TenantQueryGate.cs`: **67/67 L, 30/30 B (100.00% / 100.00%)**
  - `AnalyticsResultCache.cs`: **141/141 L, 60/60 B (100.00% / 100.00%)**
  - `AnalyticsQueryGovernanceMiddleware.cs`: **199/199 L, 90/90 B (100.00% / 100.00%)**
  - `ConfigurationValidationRunner.cs`: **100/100 L, 50/50 B (100.00% / 100.00%)**
  - `ClickHouseConnectionFactory.cs`: `85/89` L, `25/26` B in Unit run; `OpenReadConnectionAsync` (`150–153`) executed against real ClickHouse in integration tests below.
- Real-dependency ClickHouse `25.3` integration run (`QueryGovernanceIntegrationTests|ClickHouseWorkloadCapacityTests|NamedMetricIntegrationTests`): **99/99 passed** (`0` failed, `0` skipped), confirming real `SET max_rows_to_read = 1, read_overflow_mode = 'throw'` -> `422 query_budget_exceeded` alongside unconstrained writes/`/ready`, plus `MISS` -> `HIT` -> attribute-upsert invalidation -> `MISS`.

## Deferred / unavailable checks

- **Diff-mode Stryker.NET (`--since` `dd14ac3`)**: preliminary diff run on `stryker-config.query-governance.json` scored `321/505` (`63.56%`) prior to broadening `test-case-filter` and aligning `thresholds.low = 100` (not re-run recursively per owner velocity instruction).
- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable (`ArchitectureTests` + `EngineSourceStyleTests` passed in `Tests.Unit`).
