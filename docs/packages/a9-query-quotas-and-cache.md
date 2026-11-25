# Package A9: Per-tenant read quotas, ClickHouse scan budgets & result cache

Branch: `feat/correctness-and-safety-a9-query-quotas-and-cache` (merges into `feat/correctness-and-safety` and syncs into `feat/developer-operator-tools` and `feat/integrations`).

## User-visible outcome & exclusions
- Bounds concurrent `/api/v1/analytics/*` queries per project and per tenant without leaking idle limiter state (`429 query_concurrency_exceeded`, `Retry-After: 1`).
- Enforces optional ClickHouse read-pool scan caps (`QueryMaxExecutionSeconds`, `QueryMaxRowsToRead`, `QueryMaxBytesToRead`) with `read_overflow_mode = 'throw'` while keeping ingestion writes, probes, and maintenance unconstrained; maps ClickHouse row/byte overflow errors (`158`, `307`, `396`) to `422 query_budget_exceeded`.
- Adds an opt-in, byte-bounded, tenant/scope/revision-isolated in-memory `AnalyticsResultCache` (`EnableQueryResultCache = false` by default) with LRU eviction, TTL expiration, `X-Nealytics-Cache` diagnostics (`HIT`, `MISS`, `BYPASS`), and instant project invalidation on `POST /api/v1/tenants/attributes`.
- Excludes distributed shared caches/quotas (remains single-instance process-local) and excludes write-path caching.

## Paranoid test requirements
- Boundary & `--validate-config` matrix across all 9 options.
- 10,000-tenant / 500-project concurrency stress proving zero retained idle gate entries (`ActiveProjectEntries == 0`, `ActiveTenantEntries == 0`) and isolated tenant contention.
- Cross-tenant, `tenant_set`, `readScopeClaim`, query-permutation, `Cache-Control: no-cache/no-store`, streaming `> MaxEntryBytes` bypass, LRU eviction, TTL expiration, and concurrent cache race fuzzing.
- Real ClickHouse `25.3` integration tests triggering genuine server row/byte budget exhaustion while write/read-other-tenant traffic continues cleanly, plus end-to-end cache HIT -> tenant attribute invalidation -> MISS flow.
