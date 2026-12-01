# Package E14: Bulletproof Declarative Outbound Sinks (6 Providers)

Status: locally qualified on `feat/integrations-e14-outbound-sinks` (`2026-12-02`).

- Recovery marks interrupted exports `"interrupted_while_active"` under `needs_reconciliation`.

## User-visible outcome

- Declarative `OutboundSinks` configuration (`EnableOutboundSinks`, `OutboundSinkMaxJobs`, `OutboundSinkMaxRows`, `OutboundSinkMaxPartBytes`) supporting **six built-in zero-SDK providers**:
  1. `s3` (AWS S3 & S3-compatible stores via SigV4 payload-hashed `PUT` + `If-None-Match: *`)
  2. `gcs` (Google Cloud Storage XML AWS4-HMAC-SHA256 + `x-goog-if-generation-match: 0`)
  3. `azure_blob` (Azure Blob Storage REST `2023-11-03` `SharedKey` `Put Block` + `Put Block List` with `If-None-Match: *`)
  4. `kafka` (`Confluent.Kafka` idempotent `EnableIdempotence = true`, `Acks = Acks.All` producer with deterministic export headers + `_SUCCESS` manifest)
  5. `webhook` (redirect/cookie/proxy-free HTTPS `POST` with `X-Nealytics-Timestamp`, `X-Nealytics-Signature-256`, `Idempotency-Key`, and `Content-Digest`)
  6. `filesystem` (atomic temp write -> `FlushToDisk` -> `File.Move` + directory `fsync`)
- Exports either a declared `SavedReport` or a strictly `(project_id, tenant_id)`-scoped time slice in `ndjson`, `csv`, or `parquet` (with optional `gzip`/`zstd` compression on `ndjson`/`csv`) alongside a `_SUCCESS.json` manifest containing exact row counts, byte size, and lowercase `SHA-256`.
- Two-phase lease-locked disk journal (`pending` -> `writing` -> `committing` -> `complete` | `needs_reconciliation` | `rejected`) with project-pinned `/api/v1/telemetry/exports/...` trigger, inspection, reconciliation, and terminal cleanup endpoints.

## Exclusions & safety guarantees

- Requires a configured server key (`IsServer`) pinned to the owning project and explicit non-empty `tenantId`; no cross-project or cross-tenant reads or exports.
- Custom SQL remains prohibited; row slices read strictly through parameterized ClickHouse queries under the `Read` workload pool and crash recovery marks interrupted in-flight exports `needs_reconciliation`.
