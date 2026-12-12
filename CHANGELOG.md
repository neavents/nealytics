# Changelog

All notable changes to Nealytics are documented in this file.

## [3.0.0] - 2026-12-12

### Highlights

- **Full NativeAOT Single-File Binary & Slim Container**:
  - `Nealytics.Engine` compiles with `PublishAot=true` into a single self-contained Linux executable (`~58 MiB`, `~344 ms` cold boot, `~29.5 MiB` cgroup peak RSS) with zero runtime JIT warmup and zero reflection on hot paths.
  - Embeds both the statically linked `libnealytics_wal.so` (`io_uring` + static `liburing.a`) and `librdkafka.so` inside the executable with automatic extraction and Linux `NativeLibrary.SetDllImportResolver` (`libdl.so.2`/`libc.so.6` and `librdkafka`), plus automatic fallback to managed WAL under restricted `seccomp` profiles (`WalIoBackend=auto`).
  - Slim host (`WebApplication.CreateSlimBuilder`), cgroup-aware resource brackets (`small`/`medium`/`large`), and built-in `--healthcheck` CLI probe.

- **Standalone `Nealytics.ClickHouse` Native Wire Client**:
  - Replaced `Octonica.ClickHouseClient` with a zero-reflection, NativeAOT-compatible native ClickHouse wire-protocol client.
  - Supports **LZ4**, **ZSTD**, **None**, sparse column wire decoding, and verified multi-version compatibility across **ClickHouse 23.8, 25.3, and 26.11**.
  - Full public OSS type support: all integer/float/decimal widths, `Int128`/`UInt128`, `IPv4`/`IPv6`, `Date`/`Date32`/`DateTime`/`DateTime64`, `Bool`, `UUID`, `Enum8`/`Enum16`, `LowCardinality`, `Nullable`, and zero-reflection `Array`/`Map`/`Tuple` composites, with leak-free `ArrayPool` buffer ownership across zero-length compressed frames and idempotent buffer disposal.

- **Streaming, Batch & Outbound Integrations**:
  - Multi-source Kafka ingestion with poison offset fences, durable quarantine (`PoisonPolicy=quarantine`, including tombstone handling), and health endpoints.
  - Self-contained PostgreSQL 17 snapshot + logical replication (`pgoutput`) CDC with LSN checkpointing, schema-drift (`ALTER TABLE`) resilience, and reference table sync.
  - Checkpointed object-store NDJSON, CSV, and Parquet import across S3, GCS, HTTP, and Azure with gzip/zstd streaming decompression, ETag/generation fencing, autonomous S3/GCS prefix sync, and explicit import-job reconciliation and retention.
  - Six declarative outbound export sinks (filesystem, webhook with HMAC-SHA256 signing, S3, GCS, Azure Blob, Kafka) with two-phase `_SUCCESS.json` commit semantics and reconciliation.

- **Analytics Engine, Governance & Operator Tooling**:
  - Declarative named metrics, typed formulas, compound event segments, behavioral actor cohorts with identity stitching, reference table joins, opt-in rollup planning, and period comparisons.
  - Multi-format streaming analytics output (`application/json`, `text/csv`, `application/x-ndjson`, `application/vnd.apache.parquet`).
  - Per-tenant read concurrency gates, ClickHouse scan budgets (`422`), tenant/format/scope-isolated result cache, and atomic live configuration reload (`SIGHUP` + `/api/v1/telemetry/admin/reload`).
  - Built-in scoped read-only MCP server (`/api/v1/mcp`, 7 tools), project-scoped OpenAPI 3.1 endpoint, typed SDK code generator CLI (`--generate-sdk`), pre-deployment config validator (`--validate-config`), config diff analyzer (`--diff-config`), and ClickHouse fixture runner CLI.

### Breaking / Strict Hardening Changes (`v2.0.0` -> `v3.0.0`)

All existing ingestion/query endpoints, payload shapes, credentials, and durability guarantees remain compatible. The following stricter protocol and security guards are now enforced by default:

- **Duplicate JSON keys rejected (`400` / JSON-RPC `-32700`)**: Duplicate properties in JSON payloads (e.g., repeated `tenantId`, `projectId`, measures, or MCP keys) are rejected via `AllowDuplicateProperties = false`.
- **Trailing tokens on `/api/v1/telemetry/track` rejected (`400`)**: Extra bytes or concatenated JSON objects after the root JSON object are rejected.
- **Non-finite IEEE 754 float measures rejected**: `"NaN"`, `"Infinity"`, and `"-Infinity"` are rejected by `MeasureValueRules` and written as `NULL` rather than poisoning ClickHouse `Float64`/`Float32` aggregates.
- **NUL and non-whitespace ASCII control characters rejected (`400` `invalid_control_character`)**: Core identifiers (`projectId`, `tenantId`, `sessionId`, `eventType`, `userId`, `objectId`) reject `\0` and non-whitespace control bytes while preserving RFC 4180 multiline CSV cells (`\n`/`\r`/`\t`).
- **Duplicate JWT identity/scope claims rejected (`403`)**: Tokens carrying multiple `project_id`, `tenant_id`, or `tenant_set` claims fail closed with `403 Forbidden`.
- **Decompression safety**: Corrupt compressed request bodies return `400 Bad Request` (never `500`), decompression bombs exceeding configured limits return `413 Payload Too Large` without triggering `503` storage-unavailable pool eviction, and malformed chunked framing on `/track` and `/beacon` returns `400` (not `413`).
- **Quarantine replay concurrency**: Concurrent `POST /quarantine/{id}/replay` or `DELETE /quarantine/{id}` against an active replay returns `409 quarantine_busy`.
- **Admin `/explain` routes uncached**: `/api/v1/analytics/metrics/{name}/explain` and `/api/v1/analytics/reports/{name}/explain` always bypass the analytics result cache.

### Verification

- `9,246` `.NET` test cases across 7 test projects + `24` native C `io_uring` tests (`0` warnings/errors under `TreatWarningsAsErrors=true` and `PublishAot=true`).
- Detailed engineering comparison against `v2.0.0`: [docs/v2-vs-v3-engineering-comparison.md](docs/v2-vs-v3-engineering-comparison.md).
