# Package E15: Multi-Source Kafka & Autonomous S3/GCS Prefix Poller

Status: locally qualified on `feat/integrations-e15-multi-kafka-and-prefix-sync` (`2026-12-02`).

## User-visible outcome

- **Multi-Source Kafka (`KafkaSources`)**:
  - Supports up to `16` concurrent enabled Kafka ingestion sources across distinct projects, topics, consumer groups, and security protocols (`KafkaSources` list alongside legacy singleton `Kafka` mapped as `"default"`).
  - Enforces unique source names (`[a-z0-9_-]{1,64}`), unique `(BootstrapServers, Topic, GroupId)` tuples across enabled sources, strict per-source `ProjectKey` server pinning, and append-only rollup safety fences across all enabled Kafka sources.
  - Exposes project-scoped health inspection at `GET /api/v1/telemetry/sources/kafka` (listing all active Kafka sources belonging to the authenticated server key's project) and `GET /api/v1/telemetry/sources/kafka/{name}/health`, while preserving `GET /api/v1/telemetry/sources/kafka/default`.
- **Autonomous S3/GCS Prefix Sync (`AutoSyncIntervalSeconds`)**:
  - Adding `AutoSyncIntervalSeconds` (`0` disabled, or `5..3600`) and `AutoSyncMaxObjectsPerPoll` (`1..1000`) to `S3Sources` and `GcsSources` enables autonomous periodic XML `ListObjectsV2` discovery under each source's configured `Prefix`.
  - Uses DTD/XXE-prohibited XML parsing, strict object key and byte-limit filtering, and a durable lease-locked checksummed `prefix-sync` watermark store (`PrefixSyncWatermarkJournal` / `PrefixSyncWatermarkStore`).
  - Feeds discovered objects directly through the existing `S3ImportCoordinator` / `GcsImportCoordinator` and `D1` `ImportJobStore` pipelines across `ndjson`, `csv`, `parquet`, and `none`/`gzip`/`zstd` compression using deterministic `(JobId, ChunkId)` identities so completed `(Key, ETag)` pairs are never re-imported and interrupted objects resume without duplication.
  - Exposes project-scoped sync diagnostics at `GET /api/v1/telemetry/sources/object-sync`.

## Exclusions & safety guarantees

- Existing single-source `Kafka` configuration and `S3Sources` / `GcsSources` with `AutoSyncIntervalSeconds == 0` preserve identical runtime contracts and identity digests.
- Both Kafka health and object-sync status endpoints require a configured `server` API key (`IsServer`) pinned to the owning project and never leak sources across project boundaries.
