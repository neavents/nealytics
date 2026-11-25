# E9 durable checkpointed CSV import jobs

Selected from Category E file-format expansion. Branch: `feat/integrations-e9-csv-import-jobs`.
Base includes Wave 1, D4, D5, D6, and D7 synced from `feat/developer-operator-tools` into
`feat/integrations`. Status: implementation in progress. Main remains untouched; measurements
remain stopped.

## Outcome and boundaries

Existing caller-driven durable chunked import jobs (`POST /api/v1/telemetry/import/jobs/{jobId}/chunks/{chunkId}`)
now support `Content-Type: text/csv` (with optional `charset=utf-8; header=present` parity with
`ImportCsvEndpoint`) alongside `application/x-ndjson`, enabling CSV-only, NDJSON-only, and
dual-format job hosts (`EnableImportJobs` requires `EnableNdjsonImport || EnableCsvImport`).

- **Format binding & cross-format fencing**: Chunk 0 determines the job format (`"ndjson"` or
  `"csv"`). Appending a mismatched format to an existing job fails with `409 format_conflict`.
- **CSV header state & contract**: Chunk 0 (`offset == 0`) reads and binds the first CSV record as
  the column header (`CsvSourceMappings`), serializes the canonical column-name array in
  `ImportJobState.CsvHeader` (`<= 4096` chars, `1..256` unique non-empty names `1..128` chars),
  validates the checksummed manifest cleanly, and tracks `ImportJobContracts.FindCsv(project)`
  using `"import-contract-csv-v1"` + `CsvSourceMappings`. Resumed chunks (`offset > 0`) reuse
  the persisted `CsvHeader` without reading another header or stripping a mid-file BOM (`allowBom:
  false`). Unmapped projects return `404 csv_mapping_not_found`.
- **Quoted multiline chunk boundary**: Non-final CSV chunks must end cleanly at a completed record
  (`\n` outside quoted fields and `\r` pairs). A non-final chunk truncated inside a quoted field
  fails closed with `400 invalid_chunk_boundary` before modifying storage, while a non-final chunk
  ending after a framing/record-limit error (`CsvFramer.Error != null`) is admitted so `CsvImporter`
  persists its durable accepted-prefix receipt and `400`/`413` status.
- **Reconciliation & retention compatibility**: Uncertain CSV chunks support D4 `"discard"`,
  `"confirm"`, and `"abort"` reconciliation, and terminal CSV jobs support D5 `DELETE` retention.
- **Public response compatibility**: `ImportJobResponse`, `ImportJobPage`, `GET`, `/reconcile`, and
  `DELETE` responses remain backward compatible without leaking schema, header column arrays, or
  contract hashes.

No automatic background chunking, headerless CSV, or Parquet support is added here; object-store
CSV (`S3`, `HTTP`, `GCS`) is separate package E10.

## Acceptance checks

Unit tests (`CsvImportJobTests`, `ImportJobConfigurationTests`, `ImportJobHttpTests`), real
ClickHouse integration tests (`ImportJobIntegrationTests`), `100.00%` line and branch Cobertura
coverage on all changed E9 maintained files, `ArchitectureTests`, and `EngineSourceStyleTests`.
Stryker runs remain deferred per owner instruction.
