# E10 checkpointed object-store CSV import (S3, HTTP, GCS)

Selected from Category E object-store expansion. Branch: `feat/integrations-e10-object-csv-import`.
Base includes E9 durable CSV checkpoint jobs merged on `feat/integrations`. Status: implementation
in progress. Main remains untouched; measurements remain stopped.

## Outcome and boundaries

Existing named object-store sources (`S3Sources`, `HttpSources`, `GcsSources`) support an
optional `Format` property defaulting to `"ndjson"`:

```json
{ "Name": "...", "ProjectId": "...", "Format": "csv", ... }
```

- **Startup & declaration validation**:
  - `Format` must be `"ndjson"` or `"csv"` (else fails startup with the adapter's existing invalid
    declaration diagnostic).
  - `"ndjson"` sources require `EnableNdjsonImport && EnableImportJobs`.
  - `"csv"` sources require `EnableCsvImport && EnableImportJobs` AND a configured
    `CsvSourceMappings[ProjectId]` (enabling CSV-only, NDJSON-only, and dual-format object hosts).
  - Snapshot `SourceId` digests (`S3ObjectSnapshot.Identity`, `HttpSource._configuration`,
    `GcsSource._configuration`) keep `"ndjson"` digests bit-for-bit identical and fold `"csv"` into
    the canonical configuration/object digest when `Format == "csv"`.
- **Quoted-multiline CSV range framing**:
  - When `ReadChunkAsync` fetches an initial or unconfirmed chunk (`exactLength is null`), `"ndjson"`
    chunks continue using `NdjsonChunkBoundary.Length`, while `"csv"` chunks use
    `CsvChunkBoundary.Length(bytes, final: offset + count == snapshot.Bytes, includeHeaderRow: offset == 0, _input.LineBytes, _input.Records)`
    so chunks break strictly after completed data rows (never inside quoted newlines) and still
    return `413 source_record_too_large` when a bounded read holds zero complete records.
- **Checkpointed dispatch**:
  - S3, HTTP, and GCS endpoints resolve either `NdjsonImporter` (when `selected.Format == "ndjson"`)
    or `CsvImporter` + `CsvSourceMappings` + `ImportJobContracts` + `NdjsonImportLimits` (when
    `selected.Format == "csv"`), routing CSV chunks through E9 `ImportJobCoordinator.AppendCsvAsync`
    with persisted `CsvHeader`, `allowBom: false` resume, confirmed exact-length range retry, and
    E9/D4/D5 compatibility.

No bucket scans, notifications, alternate auth, or Parquet support are added here.

## Acceptance checks

Unit tests (`ObjectCsvImportTests`), real fixture + ClickHouse integration tests (`S3ImportIntegrationTests`,
`HttpImportIntegrationTests`, `GcsImportIntegrationTests`), `100.00%` line and branch Cobertura
coverage on all changed E10 maintained files, `ArchitectureTests`, and `EngineSourceStyleTests`.
Stryker runs remain deferred per owner instruction.
