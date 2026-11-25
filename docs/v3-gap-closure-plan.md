# Nealytics v3 Gap-Closure Master Execution Plan (5 Waves, 15 Packages)

Status: Owner-approved execution roadmap recorded 2026-11-25 on `feat/integrations`, starting from delivered v3 baselines (`A8`, `B6`, `C8`, `D7`, `E10`).

## Core Product Constraints
- **Zero custom SQL** anywhere in configuration or requests: all customization stays declarative, typed, validated before activation, and structurally `(project_id, tenant_id)` isolated.
- **Single self-contained executable/container** plus ClickHouse: all codecs, protocols, and connectors ship in `Nealytics.Engine` with bounded pooled buffers and explicit ownership.
- **Production code discipline**: zero comments and zero `var` in `src/**`, explicit local types, `sealed` infrastructure/response/payload classes, no `Infrastructure -> Features` dependencies, source-generated `TelemetryAotContext` JSON, and `-warnaserror` Release builds.
- **Verification**: every package includes paranoid unit/component tests, real-container integration tests (`clickhouse/clickhouse-server:25.3` + protocol fixtures), `100.00%` line/branch Cobertura coverage on changed maintained files, and milestone Stryker checks (synchronized `Program.cs` byte spans throughout).

## Mandatory Paranoid Test Matrix (Required on Every Package)
1. **Boundary & Invalid Config**: min, min-1, max, max+1, zero/negative/null/whitespace/oversized tokens validated offline via `--validate-config` and constructor guards.
2. **Adversarial & Malformed Input**: truncated streams, invalid UTF-8/JSON, compression bombs, clock skew, header injection, out-of-range offsets/parameters, oversized payloads (`> MaxEntryBytes` / `> MaxPayloadBytes`).
3. **Cross-Tenant & Cross-Project Isolation**: zero cache, quota, queue, quarantine, reference-table, cohort, sink, or MCP leakage across `project_id`, `tenant_id`, and `tenant_set` scopes.
4. **Concurrency & Stampede Fuzzing**: multi-task enter/exit, cache read/write/invalidate races, zero retained gate/pool/buffer entries (`ActiveProjectEntries == 0`, `ActiveTenantEntries == 0`, all `ArrayPool` buffers returned).
5. **Cancellation, Disconnect & Fault Injection**: aborted HTTP requests never poison connection pools, cache state, WAL state, or lease counts; ClickHouse/network faults map cleanly without leaking secrets.
6. **Restart & Durability Parity**: real ClickHouse `25.3` and protocol container restarts with preserved state and zero lost acknowledged events or duplicate sink commits.

## Wave 1 — Read Fairness, Quarantine & Zero-Downtime Reload
- **`A9` Per-Tenant Read Quotas, ClickHouse Scan Budgets & Result Cache** (`feat/correctness-and-safety-a9-query-quotas-and-cache`):
  - Bounded `TenantQueryGate` per-project & per-tenant read concurrency limits (`429 query_concurrency_exceeded`, zero retained idle entries).
  - Read-pool ClickHouse session settings (`max_execution_time`, `max_rows_to_read`, `max_bytes_to_read`, `read_overflow_mode = 'throw'`) mapping server codes `158`/`307`/`396` to `422 query_budget_exceeded` while keeping writes/probes unconstrained.
  - Lock-sharded, byte-bounded `AnalyticsResultCache` with 256-bit `SHA-256` tenant/scope/epoch/query keys, LRU eviction, TTL expiration, `no-cache`/`no-store` `BYPASS`, oversized streaming `BYPASS`, and instant invalidation on `UpsertTenantAttributesEndpoint`.
- **`D8` Ingestion Quarantine Store & Scoped Replay API** (`feat/developer-operator-tools-d8-ingestion-quarantine`):
  - Opt-in per-project/connector `QuarantinePolicyOptions` (`Mode = "none" | "quarantine"`) writing malformed Kafka/NDJSON/CSV payloads with error diagnostics into `nealytics_core.quarantine_events` with bounded backlog and fail-closed saturation fallback.
  - Project-pinned `GET /api/v1/telemetry/quarantine`, `POST /api/v1/telemetry/quarantine/{id}/replay`, and `DELETE /api/v1/telemetry/quarantine/{id}`.
- **`D9` Atomic Live Configuration Reload** (`feat/developer-operator-tools-d9-live-config-reload`):
  - `EngineRuntimeSnapshot` atomic holder + `POST /api/v1/telemetry/admin/reload` / `SIGHUP` validating candidate configs, running additive ClickHouse `ADD COLUMN IF NOT EXISTS` migrations, rejecting destructive changes with `409 restart_required`, and swapping schemas/metrics/reports/mappings/keys with zero dropped requests.

## Wave 2 — Richer Declarative Analytics (Zero Custom SQL)
- **`C9` Compound Segment Combinators, Approximate Sketches & Period Comparisons** (`feat/analytics-customization-c9-rich-expressions-and-sketches`):
  - Recursive bounded `All`/`Any`/`None` segment groups + `in`/`not_in`/`starts_with`/`is_empty`/`is_not_empty`, `approx_distinct` (`uniqCombined64`) and `p50`/`p90`/`p95`/`p99` (`quantilesTDigest`) metrics + mergeable rollups, and single-scan `?compare=previous_period|previous_week|previous_year`.
- **`C10` Declarative Behavioral Actor Cohorts** (`feat/analytics-customization-c10-behavioral-cohorts`):
  - Compiled `ActorCohorts` (`Include`/`Exclude` behavioral frequency/sum/distinct-days clauses up to 90-day windows, honoring `AliasEventType` stitching and strict `(project_id, tenant_id)` isolation).
- **`C11` Declarative Reference Lookup Tables** (`feat/analytics-customization-c11-reference-tables`):
  - `ReferenceTables` backed by `nealytics_core.reference_attributes` (`ReplacingMergeTree`), `PUT /api/v1/telemetry/references/{table}` + CSV/NDJSON target bindings, and `ref.<table>.<attr>` filter/grouping join planning.

## Wave 3 — Columnar Formats, Archive Compression & Multi-Format Output
- **`E11` Streaming Multi-Format Analytics Output** (`feat/integrations-e11-analytics-output-formats`):
  - `?format=json|ndjson|csv|parquet` (and `Accept` negotiation) streaming directly into Kestrel `PipeWriter` in bounded chunks across core analytics read endpoints.
- **`E12` Streaming Parquet Ingestion & Checkpointed Object-Store Parquet** (`feat/integrations-e12-parquet-import`):
  - Direct Parquet ingestion + `D1` jobs + `Format: "parquet"` across S3/HTTP/GCS using conditional suffix/range footer reads and row-group bounding.
- **`E13` Compressed Object-Store Streaming** (`feat/integrations-e13-compressed-object-import`):
  - `Compression = "none" | "gzip" | "zstd"` on S3/HTTP/GCS object sources with strict compressed byte caps and `MaxDecompressionRatio` zip-bomb circuit breakers.

## Wave 4 — Bulletproof Outbound Sinks, Multi-Source Kafka & Operational CDC
- **`E14` Bulletproof Declarative Outbound Sinks (6 Providers)** (`feat/integrations-e14-outbound-sinks`):
  - Two-phase atomic export-job journal (`pending` -> `writing` -> `committing` -> `complete` | `needs_reconciliation` | `rejected`), part-level row/byte/SHA-256 verification, bounded backpressure, and `_SUCCESS.json` final commit across **six built-in providers**:
    1. **S3 & S3-Compatible** (AWS S3, R2, MinIO, Ceph, B2 — SigV4 conditional PUT/multipart + `x-amz-content-sha256` + server checksums)
    2. **Google Cloud Storage (GCS)** (XML HMAC AWS4-HMAC-SHA256 + `x-goog-if-generation-match: 0` create-only idempotency fence)
    3. **Azure Blob Storage** (REST `2023-11-03` SharedKey HMAC-SHA256 `Put Block` + `Put Block List` with `If-None-Match: *`)
    4. **Apache Kafka** (TLS + SASL PLAIN/SCRAM-SHA-256/512 idempotent producer `enable.idempotence=true`, `acks=all`, deterministic export headers)
    5. **Signed HTTPS Webhooks** (`X-Nealytics-Signature-256` HMAC-SHA256 over `timestamp.body`, `Idempotency-Key`, strict redirect/proxy/cookie refusal, bounded batches, fail-closed `needs_reconciliation` on ambiguous timeout)
    6. **Local / NAS Durable Directory Drop** (atomic temp write -> `fsync` -> `rename` -> `dirsync`)
- **`E15` Multi-Source Kafka & Autonomous S3/GCS Prefix Poller** (`feat/integrations-e15-multi-kafka-and-prefix-sync`):
  - Up to 16 named `KafkaSources` with per-source health endpoints and lexically watermarked `AutoSyncIntervalSeconds` S3/GCS prefix polling into durable `D1` jobs.
- **`E16` Self-Contained PostgreSQL Snapshot & Logical Replication (CDC)** (`feat/integrations-e16-postgres-cdc`):
  - Built-in TLS `pgoutput` replication + keyset snapshot watermark syncing changes into events or `C11` `ReferenceTables` with LSN advance gated strictly on WAL/ClickHouse flush.

## Wave 5 — Developer Ecosystem (OpenAPI, SDKs, Fixture Testing & Scoped MCP)
- **`D10` Project-Scoped OpenAPI 3.1 & SDK Generator CLI (`ts` / `csharp` / `browser-js`)** (`feat/developer-operator-tools-d10-openapi-and-sdk-codegen`)
- **`D11` Declarative Fixture Runner & Schema Diff CLI (`--test-fixtures` / `--diff-config`)** (`feat/developer-operator-tools-d11-fixture-runner-and-diff`)
- **`D12` Built-In Scoped Read-Only MCP Server (`POST /api/v1/mcp`)** (`feat/developer-operator-tools-d12-readonly-mcp`)
