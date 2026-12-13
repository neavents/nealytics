# Nealytics

A self-hosted telemetry and analytics engine built on .NET 10 NativeAOT and ClickHouse. One native binary, one config file, one ClickHouse instance.

I built this because I wanted to show my own tenants their analytics without paying for a managed analytics pipeline or hauling in half a data stack. Tinybird came closest to what I wanted, so I built an open-source engine that covers the same job on hardware I control.

Nealytics compiles ahead of time into a single Linux executable with no runtime or SDK to install. It embeds its own ClickHouse wire client, an `io_uring` write-ahead log with automatic fallback, and Kafka ingestion support inside the binary, starts in under a second, and keeps memory usage tight and predictable.

See [CHANGELOG.md](CHANGELOG.md) for the `v3.0.0` release notes and [docs/v2-vs-v3-engineering-comparison.md](docs/v2-vs-v3-engineering-comparison.md) for the full comparison against `v2`.

---

## What it does

- **Ingest from anywhere:** HTTP `/track` and `/beacon`, multi-source Kafka with quarantine, PostgreSQL logical replication CDC, and checkpointed batch imports in NDJSON, CSV, and Parquet over HTTP, S3, GCS, or Azure.
- **Query per tenant safely:** Every read is scoped by a JWT carrying `project_id` and either `tenant_id` or a `tenant_set`. Built-in endpoints cover timelines, time series, sessions, active users, top lists, breakdowns, funnels, pivots, distributions, and retention.
- **Define your analytics in config:** Declare typed dimensions, bounded measures, [named metrics](docs/named-metrics.md), [event segments](docs/event-segments.md), [saved reports](docs/saved-reports.md), behavioral cohorts, reference tables, and opt-in rollups in one JSON file. See [docs/analytics-customization.md](docs/analytics-customization.md).
- **Export and integrate:** Stream query results as JSON, CSV, NDJSON, or Parquet, run scheduled outbound exports to webhooks, S3, GCS, Azure Blob, Kafka, or local storage, generate typed C# / TypeScript / browser SDKs, or expose a scoped read-only MCP endpoint for AI assistants.
- **Operate without restarts:** Validate configs before deploying with `--validate-config`, inspect schema diffs with `--diff-config`, and reload configuration live with `SIGHUP` or the admin reload endpoint.

---

## Get it running

### Docker (fastest way)

```bash
git clone https://github.com/neavents/nealytics.git
cd nealytics
```

Open [`docker-compose.yml`](docker-compose.yml) and change the JWT signing key to something real (at least 32 bytes):

```
TelemetryEngine__JwtSymmetricKey=replace_this_please_with_at_least_32_bytes
```

Then start the stack:

```bash
docker compose up -d
```

ClickHouse starts, creates the schema from [`clickhouse-init.sql`](clickhouse-init.sql), and the API is live on port `5000`.

The compose files default to ClickHouse 25.3, and the built-in wire client is tested across ClickHouse **23.8, 25.3, and 26.11** with LZ4 and ZSTD compression.

### Prebuilt binary (no SDK needed)

Download the latest Linux x64 or Linux ARM64 archive from the [Releases](../../releases) page. It is a single native binary with no .NET runtime required.

```bash
tar -xzf nealytics-engine-linux-x64.tar.gz
chmod +x Nealytics.Engine

export TelemetryEngine__ClickHouseConnectionString="Host=127.0.0.1;Port=9000;Database=nealytics_core;"
export TelemetryEngine__JwtSymmetricKey="replace_this_please_with_at_least_32_bytes"
export TelemetryEngine__AllowedProjectKeys="myapp:mykey123"

./Nealytics.Engine
```

You still need ClickHouse running somewhere. Run [`clickhouse-init.sql`](clickhouse-init.sql) against your ClickHouse instance, or start only the database from Compose:

```bash
docker compose up -d telemetry-db
```

### Build from source

You need the .NET 10 SDK and a running ClickHouse instance:

```bash
cd src/Nealytics.Engine
dotnet run
```

Settings live in [`appsettings.json`](src/Nealytics.Engine/appsettings.json), a JSON file pointed to by `TelemetryEngine__SchemaFile`, or `TelemetryEngine__`-prefixed environment variables. At minimum, set `TelemetryEngine__JwtSymmetricKey` and an ingestion key (`AllowedProjectKeys` or `IngestionKeys`).

### Health checks

```
GET http://localhost:5000/health   # liveness: process is up (no database check)
GET http://localhost:5000/ready    # readiness: ClickHouse responds to SELECT 1
```

Both are unauthenticated. Use `/health` for liveness probes so an orchestrator does not restart healthy pods during a brief ClickHouse blip, and `/ready` for traffic gating or alerting. The binary also ships with a built-in probe (`./Nealytics.Engine --healthcheck`), so container health checks do not need `curl`.

When ClickHouse cannot serve a read due to a transient failure (memory limit, too many concurrent queries, timeout, or a stale pooled socket), the engine answers `503` with `Retry-After: 5` and a `storage_unavailable` problem body rather than `500`, increments `nealytics_reads_storage_unavailable_total`, and clears idle pooled connections so the next attempt opens a fresh socket.

---

## Send your first event

```bash
curl -X POST http://localhost:5000/api/v1/telemetry/track \
  -H "Content-Type: application/json" \
  -H "X-Project-Key: myapp:mykey123" \
  -d '{
    "projectId": "my-app",
    "tenantId": "tenant-1",
    "sessionId": "abc-123",
    "eventType": "page_view",
    "objectId": "/home",
    "metadataJson": "{\"referrer\": \"google.com\"}"
  }'
```

You get `202 Accepted`. By the time that response leaves the server, the event has been written and synced to the local write-ahead log and queued for batch insertion into ClickHouse.

---

## Ingestion

### HTTP endpoints

There are two HTTP write endpoints because servers and browsers behave differently:

- **`POST /api/v1/telemetry/track`** accepts one JSON event per request, parsed directly from the request pipe without intermediate string allocations. Authenticate with `X-Project-Key` or `?k=`.
- **`POST /api/v1/telemetry/beacon`** is built for browser `navigator.sendBeacon()`. It streams a JSON array of events one by one without buffering the whole payload in memory. Authenticate with `?k=` (since `sendBeacon` cannot attach custom headers).
- **`POST /api/v1/telemetry/validate`** runs the exact same auth, key-scope, project-pin, and schema checks as `/track` without writing a row.

### What the engine rejects

Validation stays deliberately tight around fields that affect ClickHouse storage or query correctness:

| Rule | Why |
|---|---|
| `projectId`, `tenantId`, `sessionId` required (for `public` and unscoped keys) | A row without them cannot be isolated or attributed. |
| `eventType` required, ≤ 128 chars | `event_type` sits near the front of the primary sort key; unbounded values bloat the index. |
| `projectId`, `tenantId`, `sessionId`, `objectId`, `userId` ≤ 256 chars, no NUL or non-whitespace control chars | Protects primary keys and downstream CSV/Parquet exports. |
| `timestamp` at most 24 hours in the future | `timestamp` drives monthly partitioning; far-future dates create partitions TTL never drops. Past timestamps are always accepted for backfills and skewed device clocks. |
| No duplicate JSON keys or trailing garbage bytes | Prevents ambiguous payloads from slipping past validation. |

`/track` returns `400` with `X-Nealytics-Rejected: <reason>` on refusal, or `202` with `X-Nealytics-Dropped: key1,key2` when undeclared dimensions or measures were stripped. `/beacon` skips bad items while keeping the rest of the batch, logs the skip, and increments `nealytics_events_rejected_total{reason,transport}`.

### Project pinning and scoped keys

An unscoped key in `AllowedProjectKeys` can write to any `projectId`. For stricter isolation, pin keys to a project or declare scoped `public` and `server` keys under `IngestionKeys`:

```jsonc
"ServerEventTypes": "order.*,refund",
"Measures": [
  { "Name": "amount", "Type": "Decimal", "Aggregations": "sum,avg", "ServerOnly": true }
],
"IngestionKeys": [
  { "Key": "web:pk_123",    "Scope": "public", "ProjectId": "shop" },
  { "Key": "orders:sk_456", "Scope": "server", "ProjectId": "shop", "EventTypes": "order.*,refund" }
]
```

| Capability | `public` key | `server` key | Unscoped `AllowedProjectKeys` |
|---|---|---|---|
| Event types in `ServerEventTypes` | refused | allowed | refused |
| `ServerOnly` measures | refused | allowed | refused |
| `trafficClass` other than `normal` | refused | allowed | allowed |
| Skewed `timestamp` (> `PublicKeyTimestampToleranceSeconds`, default 300s) | replaced with arrival time (`X-Nealytics-Adjusted: timestamp`) | kept | kept |
| `sessionId` | required | optional (stored as `''`) | required |
| `EventTypes` allowlist on the key | enforced | enforced | n/a |

Nothing changes until you declare `IngestionKeys`, `ServerEventTypes`, or `ServerOnly` measures. You can also isolate multiple projects in one deployment with `ProjectSchemas`, giving each project its own dimensions, measures, metrics, reports, and rate limits.

### Streaming, CDC, batch imports, and outbound exports

Beyond HTTP, Nealytics ingests from and exports to external systems using the same validation and WAL pipeline:

- **Kafka:** One or more Kafka sources (`Kafka` / `KafkaSources`) with TLS, mTLS, SASL PLAIN, and SCRAM-SHA-256/512, configurable [source mapping](docs/source-mapping.md), poison-record offset fences, and durable quarantine with replay. See [docs/kafka-connector.md](docs/kafka-connector.md).
- **PostgreSQL CDC:** Self-contained snapshot + logical replication (`pgoutput`) connector with LSN checkpointing, schema-drift handling, and reference table syncing.
- **Batch and object-store imports:** Direct upload and checkpointed, resumable imports for [NDJSON](docs/ndjson-import.md), [CSV](docs/csv-import.md), and Parquet over [HTTP](docs/http-import.md), [S3](docs/s3-import.md), [GCS](docs/gcs-import.md), and Azure, with gzip/zstd streaming decompression, autonomous prefix sync, and [import job](docs/import-jobs.md) tracking.
- **Outbound sinks:** Declarative scheduled exports to filesystem, HMAC-SHA256 webhooks, S3, GCS, Azure Blob, or Kafka using two-phase `_SUCCESS.json` commits.

---

## Reading data back

Every read endpoint requires a JWT Bearer token carrying `project_id` and either `tenant_id` or `tenant_set`. Nealytics does not manage users or issue tokens; your auth service signs the JWT and Nealytics enforces its claims as mandatory filters on every SQL query.

### Core query endpoints

| Endpoint | What it answers |
|---|---|
| `GET /api/v1/telemetry/timeline` | Raw events newest first, with `before` cursor pagination, column/metadata filters, and optional `stitched=true` user history. |
| `GET /api/v1/analytics/timeseries` | Bucketed counts by `minute`, `hour`, or `day`, optionally split by `groupBy`. |
| `GET /api/v1/analytics/sessions` | Per-session first/last seen, duration, event count, and summary stats (routes to session rollups when aligned). |
| `GET /api/v1/analytics/active` | DAU / MAU distinct users or sessions (`exact` or HyperLogLog `approx`), timezone-aware via `tz`. |
| `GET /api/v1/analytics/top` | Top-N values for any core column or declared dimension. |
| `GET /api/v1/analytics/breakdown` | Ranked metrics (`events`, `sessions`, `users`, or measure aggregates like `avg(dwell_ms)` / `p95(dwell_ms)`) grouped by any allowed column. Reports `grain`, `source` (`raw` or `rollup:<name>`), and `truncated`. |
| `GET /api/v1/analytics/funnel` | 2 to 10 ordered steps within `windowSeconds`, ordered by per-session `seq` rather than client clock, with optional `breakdownBy` and `grain=sessions\|users\|identities`. |
| `GET /api/v1/analytics/pivot` | Up to 12 event-scoped metrics per group in one scan (`metric=events:impression&metric=avg(dwell_ms):dwell`). |
| `GET /api/v1/analytics/distribution` | Quantiles and custom-edge histograms of any measure, `session_duration`, or `session_events`. |
| `GET /api/v1/analytics/retention` | Day, week, or month cohort return counts and rates by `users`, `sessions`, or stitched `identities`. |
| `GET /api/v1/schema` | Declared schema plus a 30-day live census of arriving event types and populated columns so UIs and alerts can spot empty fields. |

### Shared query features

- **Filters:** Repeatable `filter=` across read endpoints: `filter=column:value`, `filter=measure>=number` (`=`, `!=`, `<`, `<=`, `>`, `>=`), or `filter=tenant.attribute:value`. Column names are strictly allowlisted; values are bound parameters.
- **Traffic filtering:** Every row carries `traffic_class` (`normal`, `bot`, or `internal`). Reads default to `traffic=normal` so crawlers and internal checks do not distort charts; pass `traffic=all`, `bot`, or `internal` whenever you need them.
- **Tenant sets:** Declare `TenantAttributes`, upsert them with a server key via `POST /api/v1/tenants/attributes`, and mint tokens with `"tenant_set": "parent:acme"` to query across a group of tenants, filter with `filter=tenant.region:north`, or group by `tenant_id` / `tenant.<attribute>`.
- **Identity stitching:** Set `AliasEventType` and emit alias events linking a `sessionId` to a `userId` or `objectId` (up to two hops, e.g. anonymous visit -> order -> customer). Funnels, retention, cohorts, and stitched timelines resolve links at query time so late aliases re-attribute history automatically.
- **Measures with units:** Set `"UnitDimension": "currency"` on a measure and any aggregation other than `count` refuses to mix currencies unless you group by or filter to one unit.
- **Named metrics, segments, reports, and cohorts:** Define reusable [named metrics](docs/named-metrics.md) (including formulas), [event segments](docs/event-segments.md), [saved reports](docs/saved-reports.md), behavioral actor cohorts, reference table joins, and period-over-period comparisons. Query them via `/api/v1/analytics/metrics/{name}` and `/api/v1/analytics/reports/{name}` (with `/explain` endpoints for query inspection).
- **Output formats and governance:** Request `application/json`, `text/csv`, `application/x-ndjson`, or `application/vnd.apache.parquet` via `Accept` or `?format=`. Protect ClickHouse with per-tenant concurrency limits, read scan budgets (`422`), and a tenant/scope/format-isolated result cache.

### Operator and developer tooling

- **Live reload:** Send `SIGHUP` or call `POST /api/v1/telemetry/admin/reload` to atomically validate and swap schema/config changes without dropping traffic.
- **CLI utilities:**
  - `./Nealytics.Engine --validate-config` validates config and schema files and exits `0` or `1` without binding ports.
  - `./Nealytics.Engine --diff-config` inspects schema and rollup changes between two configs before rollout.
  - `./Nealytics.Engine --generate-sdk --lang csharp|ts|browser-js --project <id>` generates typed clients from your declared schema (omitting `ServerOnly` fields from browser SDKs).
  - `./Nealytics.Engine --healthcheck` runs a lightweight HTTP probe against `/health`.
- **OpenAPI and MCP:** Project-scoped OpenAPI 3.1 schema at `/api/v1/openapi.json`, plus a scoped read-only MCP server at `POST /api/v1/mcp` exposing 7 analytics tools under the caller's JWT tenant scope.

---

## Authentication

Write and read paths use separate mechanisms on purpose:

- **Writes:** API keys via `X-Project-Key` header or `?k=` query parameter, checked in O(1) against a `FrozenSet<string>`.
- **Reads:** JWT Bearer tokens validated with `JwtSymmetricKey` (HS256), `JwtPublicKeyPem` (RS256/ES256), or `JwtJwksUrl` (auto-refreshed JWKS with unknown-`kid` refresh). Optional hardening includes `JwtIssuer`, `JwtAudience`, and `ReadScopeClaim` (space-separated scopes such as `timeline sessions timeseries active top breakdown funnel pivot distribution retention schema metrics reports mcp`, or `*`). Tokens carrying duplicate identity claims are rejected with `403`.

Example JWT payload:

```json
{
  "project_id": "my-app",
  "tenant_id": "tenant-1",
  "exp": 1750000000
}
```

---

# Technical Documentation

Reasoning behind the less obvious architectural trade-offs lives in [`docs/design-notes.md`](docs/design-notes.md).

## Configuration Reference

Every option can be set via `TelemetryEngine__`-prefixed environment variables, [`appsettings.json`](src/Nealytics.Engine/appsettings.json), or a dedicated schema file via `TelemetryEngine__SchemaFile=/etc/nealytics/schema.json` (see [`example-schema.json`](example-schema.json)). Environment variables always win. Full definitions are in [`TelemetryEngineOptions.cs`](src/Nealytics.Engine/Infrastructure/Configuration/TelemetryEngineOptions.cs).

### Declared schema and rollups

The engine ships with core columns only; deployments declare their own typed dimensions, measures, retention overrides, and rollups:

| Variable | Default | What it does |
|---|---|---|
| `Dimensions__N__Name` / `Type` / `Retired` | `String`, `false` | `snake_case` GROUP BY column (`String`, `LowCardinality`, `UInt64`, `Int64`, `DateTime`). Removing a populated column is refused at boot; set `Retired: true` to stop collecting while keeping historical rows. |
| `Measures__N__Name` / `Type` / `Aggregations` | `sum,avg,min,max,count` | Typed numeric column (`UInt8`..`UInt64`, `Int16`..`Int64`, `Float32`, `Float64`, `Decimal`). Allowed aggregations subset of `sum,avg,min,max,count,p50,p75,p90,p95,p99`. Optional `Minimum`, `Maximum`, `UnitDimension`, `ServerOnly`, `Retired`. |
| `MaxDimensions` / `MaxMeasures` | `64` | Hard ceilings on DDL column creation. |
| `RetentionDays` | `90` | Base table TTL applied on startup when changed. |
| `EventTypeRetention__N__EventType` / `Days` | _(none)_ | Shorter TTL for a noisy event type (must be `< RetentionDays`, because ClickHouse evaluates every TTL rule independently and the shortest match deletes). |
| `Rollups__N__Name` / `Grain` / `EventTypes` / `Dimensions` / `Measures` / `TenantAttributes` | `day` | Creates `rollup_<name>` (`AggregatingMergeTree`) and its materialized view for `hour`, `day`, or `session` grains, or group rollups keyed on tenant attributes. Automatically backfilled on creation unless `BackfillRollups=false`; session backfills slice partitions by `BackfillSessionsPerSlice` (default `50000`). |
| `ClusterName` | _(empty)_ | Appends `ON CLUSTER '<name>'` to all schema reconciler DDL. |

Rollups are keyed on `traffic_class`, automatically routed when query ranges align to bucket boundaries and all referenced columns/event types/measures match, and reported transparently in the response `source` field (`raw` or `rollup:<name>`). If a rollup's stored ClickHouse schema drifts from its config declaration, the engine logs the drift and serves safely from raw until you drop and recreate it.

### Storage, batching, ingestion, and queries

| Section | Key settings & defaults |
|---|---|
| **Storage** | `ClickHouseConnectionString` (`Host=127.0.0.1;Port=9000;Database=nealytics_core;`), `WriteAheadLogDirectory` (`/var/log/nealytics_engine/`), `WalIoBackend` (`auto` \| `io_uring` \| `managed`), `WalFileBufferBytes` (`65536`), `ConnectionPoolSize` (`16`), `ConnectionMaxIdleSeconds` (`300`), `EnableWireCompression` (`true`, LZ4/ZSTD) |
| **Batching** | `MemoryChannelCapacity` (`100000`), `DatabaseBatchCommitSize` (`10000`), `ForceFlushIntervalSeconds` (`3`), `MaxInsertRetries` (`5`), `RetryBackoffCeilingMs` (`30000`), `WalReplayRetryDelayMs` (`10000`), `EnableAsyncInsert` (`true`) |
| **Ingestion** | `AllowedProjectKeys`, `IngestionKeys`, `Projects`, `ServerEventTypes`, `PublicKeyTimestampToleranceSeconds` (`300`), `MaxRequestBodyBytes` (`1048576`), `MaxConcurrentConnections` (`20000`), `EnableRequestDecompression` (`true`), `RateLimitPermitCount` (`1000`), `RateLimitWindowSeconds` (`10`), `RateLimitQueueSize` (`500`), `CorsAllowedOrigins` |
| **Auth** | `JwtSymmetricKey` (≥ 32 bytes), `JwtPublicKeyPem`, `JwtJwksUrl`, `JwtJwksRefreshMinutes` (`60`), `JwtIssuer`, `JwtAudience`, `ReadScopeClaim`, `JwtClockSkewSeconds` (`30`) |
| **Queries & Ops** | `MaxQueryLimit` (`10000`), `DefaultSessionQueryRangeHours` (`24`), `AliasEventType`, `TenantAttributes`, `MaxTenantAttributeBatch` (`10000`), `EnablePrometheusScrape` (`false`), `ResourceBracket` (`auto` \| `micro` \| `small` \| `medium` \| `large`) |

---

## Architecture under the hood

### Write-ahead log (WAL)

Source: [`WriteAheadLogger.cs`](src/Nealytics.Engine/Infrastructure/Storage/WriteAheadLogger.cs) and [`native/`](native/)

Every accepted event is framed and written to disk before being queued in memory. Durability uses **group commit**: request threads serialize into thread-local buffers and hand pooled frames to a single writer that batches pending records into one write and one `fsync` before releasing waiters. Under light traffic a single event flushes right away; under heavy load groups grow automatically without timers.

On Linux, the binary embeds a statically linked C bridge (`libnealytics_wal.so` + static `liburing.a`) for `io_uring` WAL writes and syncs. With the default `WalIoBackend=auto`, Nealytics uses `io_uring` when the kernel permits it and falls back cleanly to managed file I/O under restrictive `seccomp` profiles (or fails fast when `WalIoBackend=io_uring` is explicitly requested).

Truncation is guarded by two invariants:
1. **Uncommitted record counter:** incremented when a group is flushed to disk and decremented only after ClickHouse commits the batch. The active segment truncates only when the count hits zero.
2. **Startup segment rotation:** on boot, any existing active WAL is rotated into a replay segment while fresh traffic writes to a new active segment. The replay segment is deleted only after every recovered event commits to ClickHouse.

### ClickHouse wire client and connection pooling

Source: [`src/Nealytics.ClickHouse/`](src/Nealytics.ClickHouse/) and [`ClickHouseConnectionFactory.cs`](src/Nealytics.Engine/Infrastructure/Storage/ClickHouseConnectionFactory.cs)

`v3` replaces the third-party Octonica driver with a standalone, zero-reflection native ClickHouse wire client (`Nealytics.ClickHouse`). It implements ClickHouse's binary TCP protocol directly with LZ4, ZSTD, and uncompressed framing, sparse column decoding, full OSS type support (`Int128`/`UInt128`, `IPv4`/`IPv6`, `Date`/`Date32`/`DateTime64`, `Decimal`, `UUID`, `Enum8`/`Enum16`, `LowCardinality`, `Nullable`, `Array`, `Map`, `Tuple`), and verified compatibility across ClickHouse 23.8, 25.3, and 26.11.

Connections are pooled in a self-healing `ConcurrentQueue` wrapped by a zero-allocation `PooledClickHouseConnection` struct. Stale sockets are discarded on acquire, idle connections older than `ConnectionMaxIdleSeconds` are recycled before ClickHouse closes them, and transport errors drain the idle pool so retries open fresh sockets.

### Batch processor

Source: [`TelemetryBatchProcessor.cs`](src/Nealytics.Engine/Features/BatchProcessor/TelemetryBatchProcessor.cs)

1. **Startup replay:** replays any rotated WAL segment into ClickHouse before processing new channel traffic, retrying indefinitely if ClickHouse is temporarily down.
2. **Columnar batching:** drains the bounded channel until `DatabaseBatchCommitSize` or `ForceFlushIntervalSeconds`, packs events into pooled columnar arrays, and sends a single bulk native insert.
3. **Retries and graceful drain:** retries transient insert errors with exponential backoff up to `RetryBackoffCeilingMs`, and drains remaining channel events on shutdown before exiting.

### ClickHouse schema

Source: [`clickhouse-init.sql`](clickhouse-init.sql)

`nealytics_core.global_events` uses `ReplacingMergeTree()`, partitioned monthly by `toYYYYMM(timestamp)` and ordered by `(project_id, tenant_id, event_type, timestamp, event_id)` with `TTL toDateTime(timestamp) + INTERVAL 90 DAY DELETE` and `ttl_only_drop_parts = 1`.

- Every read filters `project_id` and `tenant_id` first, matching the sort key prefix.
- `event_id` sits at the end of the sort key so at-least-once WAL replays collapse during background merges (pass `exact=true` on supported reads when you need exact deduplication before merges finish).
- `user_id` is nullable and kept out of the sort key so anonymous traffic (`NULL`) never inflates active-user counts or primary index size.

#### Scaling ClickHouse and partitioning existing tables

One ClickHouse node handles hundreds of thousands of events per second; add a rollup before adding a shard. When you do need a cluster, place a `Distributed` table named `nealytics_core.global_events` sharded by `sipHash64(tenant_id)` in front of local shards so every tenant-scoped query hits one shard, and set `ClusterName` so schema reconciler DDL runs `ON CLUSTER`.

If you upgraded an unpartitioned table from an early install, run [`./scripts/repartition.sh`](scripts/repartition.sh) to rebuild and swap it online with `EXCHANGE TABLES` while ingestion stays up.

---

## Observability and security headers

- **OpenTelemetry metrics and traces:** Exports over OTLP (`OTEL_EXPORTER_OTLP_ENDPOINT`, defaulting to `http/protobuf` on `:4318`) and optionally exposes Prometheus scraping at `GET /metrics` (`EnablePrometheusScrape=true`). Tracks ingestion, commits, read latency, queue depth, `503` storage-unavailable counts, dropped unknown dimensions/measures, rejected values, and rejected events.
- **Structured JSON logging:** Uses Serilog with source-generated `LoggerMessage` templates for zero-allocation hot-path logs. Controlled via `Logging__LogLevel__Default` and `Logging__LogLevel__Microsoft.AspNetCore` (default `Warning`).
- **Security headers:** Every response includes `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `X-XSS-Protection: 0`, and `Referrer-Policy: strict-origin-when-cross-origin`.

---

## Docker and the NativeAOT binary

`Nealytics.Engine` compiles with `PublishAot=true` into a single native Linux executable (`~58 MiB`, sub-second cold boot, ~30 MiB peak RSS). Earlier releases could not ship NativeAOT because the third-party ClickHouse client built column writers via runtime reflection, which silently broke inserts once trimmed. Writing `Nealytics.ClickHouse` without reflection closed that gap permanently, and [`scripts/smoke-test.sh`](scripts/smoke-test.sh) still compiles, boots the real native binary against a real ClickHouse instance, and verifies committed rows on every CI run and release.

The [`Dockerfile`](Dockerfile) builds in three stages:
1. **Native stage:** compiles `liburing` statically and builds `libnealytics_wal.so`.
2. **Build stage:** compiles `Nealytics.Engine` with `PublishAot=true` for `linux-x64` or `linux-arm64`, embedding both `libnealytics_wal.so` and a self-contained `librdkafka.so`.
3. **Runtime stage:** minimal `mcr.microsoft.com/dotnet/runtime-deps:10.0` running as non-root `nealytics` with built-in `--healthcheck`.

Every push to `main` publishes `ghcr.io/neavents/nealytics:main` and `:sha-<commit>`, and release tags publish `:<tag>` and `:latest` for both `linux/amd64` and `linux/arm64`:

```bash
docker run --rm -p 5000:5000 \
  -e TelemetryEngine__ClickHouseConnectionString="Host=clickhouse;Port=9000;Database=nealytics_core;" \
  -e TelemetryEngine__JwtSymmetricKey="replace_this_please_with_32_bytes_or_more" \
  -e TelemetryEngine__AllowedProjectKeys="myapp:mykey123" \
  -v nealytics-wal:/app/logs \
  ghcr.io/neavents/nealytics:latest
```

### Running on Kubernetes

- **Mount a persistent volume on `/app/logs`.** Without one, a pod restart loses events accepted since the last batch commit. Use a `StatefulSet` with a `volumeClaimTemplate` (`ReadWriteOnce`) when running more than one replica so two pods never share a WAL file.
- **Use `Recreate` or StatefulSet ordered updates** when using a `ReadWriteOnce` WAL claim so a replacement pod never stalls waiting to attach an in-use volume.
- **Wait for ClickHouse before boot** with an `initContainer` polling `http://<clickhouse>:8123/ping` so startup schema reconciliation runs cleanly without putting database health into the liveness probe.

---

## Project Structure

```
src/
  Nealytics.ClickHouse/            # Standalone NativeAOT ClickHouse native wire client
  Nealytics.Engine/
    Program.cs                     # Composition root & CLI entrypoint
    Features/
      IngestTelemetry/             # /track, /beacon, validation, bounded channel broker
      BatchProcessor/              # WAL replay, columnar batch writer, retries, graceful drain
      KafkaIngestion/              # Multi-source Kafka consumer, poison fences, health
      PostgresCdc/                 # PostgreSQL snapshot + pgoutput logical replication
      ImportNdjson/ ImportCsv/ ImportParquet/
      ImportJobs/ HttpImport/ S3Import/ GcsImport/ PrefixSync/
      OutboundSinks/               # Filesystem, webhook, S3, GCS, Azure Blob, Kafka exports
      Quarantine/                  # Durable dead-letter quarantine and replay
      GetProjectTimeline/ GetEventTimeSeries/ GetSessionAnalytics/ GetActiveUsers/
      GetTopEvents/ GetBreakdown/ GetFunnel/ GetPivot/ GetDistribution/ GetRetention/
      GetNamedMetric/ GetSavedReport/ GetAnalyticsPlan/ GetSchema/
      AnalyticsOutput/             # JSON, CSV, NDJSON, Parquet streaming formatters
      UpsertTenantAttributes/ UpsertReferenceTable/
      ReloadConfiguration/ ValidateConfiguration/ ConfigDiffAndFixtures/
      OpenApiAndSdk/ McpServer/ HealthCheckCli/ SourceMapping/ ValidateTelemetry/
    Infrastructure/
      Configuration/               # Strongly typed options, resource brackets, live reload
      Query/                       # Allowlisted SQL builders, filters, cohorts, stitching, caching
      Security/                    # API keys, scoped keys, JWT/JWKS, project scope
      Serialization/               # Source-generated JSON, CSV, Parquet codecs
      Storage/                     # Connection pool, schema migrator, WAL + io_uring bridge
      Networking/ Diagnostics/     # SSRF-safe outbound HTTP, OpenTelemetry, Serilog
native/                            # C io_uring WAL bridge, seccomp profile, qualification harness
tests/                             # Unit, ClickHouse, API, Native, Integration, E2E, Bench tests
```

---

## Benchmarks and Testing

Measured numbers live in [`bench/RESULTS.md`](bench/RESULTS.md) and [`docs/v2-vs-v3-engineering-comparison.md`](docs/v2-vs-v3-engineering-comparison.md) (including 318,448 events/s with zero loss on one 12-core host and 8-22x faster reads from rollups). Put `BENCH_WAL_DIR` on real disk rather than tmpfs before trusting write benchmarks.

```bash
dotnet test tests/Nealytics.Engine.Tests.Unit
dotnet test tests/Nealytics.ClickHouse.Tests -c Release
dotnet test tests/Nealytics.Engine.Tests.Api -c Release
./scripts/run-integration-tests.sh
```

See [CONTRIBUTING.md](CONTRIBUTING.md) for code style rules and test conventions.

---

## License

MIT
