# Package E12 — Streaming Parquet Ingestion & Checkpointed Object-Store Parquet

Branch: `feat/integrations-e12-parquet-import` (from `feat/integrations`).

## Goal

Add declarative Apache Parquet ingestion across direct uploads and checkpointed object stores
without external native binaries or reflection:

1. Direct upload endpoint `POST /api/v1/telemetry/import/parquet` (`EnableParquetImport`,
   `MaxParquetImportBytes`, `ParquetSourceMappings`) supporting canonical telemetry events,
   custom dimensions/measures, `?referenceTable=<table>` (`C11`) upserts, and `?onError=quarantine` (`D8`).
2. `Format: "parquet"` across `S3Sources`, `GcsSources`, and `HttpSources`, fetching footer metadata via
   HTTP `Range` suffix requests (`ParquetObjectRangeReader`), executing one row group per `D1` chunk
   at deterministic byte-span offsets so interrupted multi-row-group imports resume without duplicating
   committed row groups.
3. Live reload (`D9`), quarantine replay (`QuarantineReplayer`), and `--validate-config` (`D7`) support.
