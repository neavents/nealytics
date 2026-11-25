# Checkpointed NDJSON imports

D1 adds an optional caller-driven chunk protocol to the existing executable. It persists confirmed
progress and the latest receipt so callers can repeat a confirmed chunk after a lost response or
restart. It reuses NDJSON parsing, source mapping, policy, WAL and durable handoff. Existing track,
beacon and standalone NDJSON contracts stay compatible.

## Enable

```json
{
  "TelemetryEngine": {
    "EnableNdjsonImport": true,
    "EnableImportJobs": true,
    "ImportJobMaxJobs": 256
  }
}
```

Use an existing server ingestion key pinned to one permitted project, following the
[NDJSON guide](ndjson-import.md). X-Project-Key takes precedence over k. Public, legacy/unscoped
and unpinned keys cannot use the import-job routes. Another project's job returns 404 for reads and writes.

## Submit and inspect

Choose stable nonzero job/chunk UUIDs. Start at decoded byte offset zero. Retain the original bytes,
identities and receipts. Send UTF-8 application/x-ndjson:

```sh
curl -i "http://localhost:5000/api/v1/telemetry/import/jobs/$JOB_ID/chunks/$CHUNK_ID?offset=0" \
  -H "X-Project-Key: $NEALYTICS_SERVER_KEY" \
  -H "X-Import-Source: $SOURCE_SHA256" \
  -H "X-Import-Source-Bytes: $DECODED_FILE_BYTES" \
  -H 'Content-Type: application/x-ndjson' \
  --data-binary @chunk.ndjson

curl "http://localhost:5000/api/v1/telemetry/import/jobs/$JOB_ID" \
  -H "X-Project-Key: $NEALYTICS_SERVER_KEY"
```

X-Import-Source is a caller-asserted immutable source identity of exactly 64 ASCII hex digits.
Using a full-file SHA-256 is recommended; the server cannot verify that claim without the whole
file. It hashes each bounded decoded chunk before admitting records. X-Import-Source-Bytes is
the total decoded source length, a nonnegative signed 64-bit integer. Compression follows the
existing decompression setting. Lengths, offsets and hashes use decoded bytes.

Nonfinal chunks must end at LF, including CRLF. Final chunks may omit their last newline. Empty
bodies are accepted only for empty sources. Respect NDJSON's line and per-request record limits
when splitting files. A record rejection stops processing, persists the accepted prefix and makes
the job terminal `rejected`.

```json
{
  "jobId": "11111111-1111-4111-8111-111111111111",
  "sourceId": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
  "sourceBytes": 768,
  "state": "ready",
  "nextByteOffset": 384,
  "acceptedRecords": 2,
  "lastChunkId": "22222222-2222-4222-8222-222222222222",
  "receipt": {
    "acceptedRecords": 2,
    "nextByteOffset": 384,
    "nextLine": 3,
    "complete": true
  }
}
```

Byte lengths above are illustrative. Outer counters are cumulative; the receipt is chunk-relative.
`ready` permits a new chunk UUID at exactly nextByteOffset. `complete` confirms the declared source
length; query visibility can follow durable engine ownership. `lastChunkId` is the latest attempted
chunk. Processing/uncertain states return a null receipt.

Repeat the latest confirmed chunk with identical UUIDs, offset, source identity/length and decoded
bytes to receive the same HTTP status and stored response without another WAL append. Terminal
rejection receipts also support this retry. Older chunks are not a replay ledger. Changed bytes,
identities, offsets, terminal jobs and out-of-order chunks reject with 409. This is not general
event deduplication or an exactly-once ingestion guarantee.

## Discover existing jobs

GET /api/v1/telemetry/import/jobs lists only the authenticated key's pinned project. Use the same
server key as single-job reads. Optional limit defaults to 50 and accepts 1–100 decimal records;
optional after is one nonzero UUID in its hyphenated D format. Blank, duplicated, malformed or
out-of-range parameters return 400 invalid_job_list_request. A query project cannot override the
key's project. The listing does not fetch a remote object or write a WAL record/manifest.

```sh
curl "http://localhost:5000/api/v1/telemetry/import/jobs?limit=50" \
  -H "X-Project-Key: $NEALYTICS_SERVER_KEY"
```

The response contains jobs, an array of the existing public job/receipt records, in ascending UUID
order. When more matching jobs exist, nextAfter is the last returned job ID. Pass it as after for
the next page. Otherwise nextAfter is null or omitted. No total count or foreign-project cursor
lookup is performed. A cursor is only an exclusive ordering hint and grants no access.

Each page copies immutable states under the existing store lock, then serializes after releasing
it. Pages are live views: progress may change between reads, and newly created random UUIDs below
a previous cursor require restarting discovery from the first page. This is not a historical
snapshot. Storage history remains bounded by ImportJobMaxJobs (at most 4,096), and a page returns
at most 100 records. Discovery preserves processing, ready, complete, rejected and recovered
needs_reconciliation states without resolving or retrying them. A faulted journal returns 503
job_storage_unavailable with no partial list. Disabling jobs also disables the list route.

## Recovery and failures

A synchronized processing marker precedes admission. An atomic, synchronized receipt follows WAL
persistence and handoff. A storage fault latches job operations unavailable until restart, returning
503 `job_storage_unavailable`; ordinary ingestion remains independent of that latch.

A crash, disconnect, cancellation or checkpoint failure can leave durable but unconfirmed records.
Such a marker recovers as `needs_reconciliation`, preserving only previously confirmed counters.
Retries return 409 rather than replaying an ambiguous chunk. Preserve the source and reconcile
operationally. D1 has no reconciliation-resolution API. Deleting manifests or changing job UUIDs
to bypass uncertainty can duplicate aggregates.

Confirmed `ready` progress survives restart. A fingerprint binds new chunks to startup schema,
mapping, relevant ingestion settings and import limits. Known receipts remain readable/repeatable
after contract changes; new chunks return `contract_changed`. Restore the original contract or
reconcile and plan another import instead of silently reinterpreting the source.

## Bounds and operations

| Resource | Bound |
| --- | --- |
| Retained history | ImportJobMaxJobs, default 256, allowed 1–4096, including terminal jobs |
| Concurrent chunks | One across jobs, no waiting queue |
| Decoded chunk | min(MaxRequestBodyBytes, 1 MiB) |
| Manifest | 8 KiB per job plus one temporary replacement |

Existing global write and NDJSON admission also apply. Busy jobs return 429; input/media/size
failures return 400/415/413 before job record admission. Confirmed record errors retain NDJSON's
400/413 status. Authentication retains 401/403. Buffers are bounded and cleared on return.

Metadata lives under WriteAheadLogDirectory/import-jobs with checksums, an exclusive process lease
and synchronized replacements. It holds source identities/counters and contract fingerprints,
never credentials or payload bodies. Back it up with durable deployment state. Corrupt, oversized,
incompatible or excessive history fails startup. Terminal history is not evicted; capacity requires
an explicit future retention policy, not deleting receipts to reuse identifiers.

## Uncertain job reconciliation

When a job enters `needs_reconciliation` after an interrupted or faulted chunk attempt, a
project-pinned server key can resolve it explicitly via:

```http
POST /api/v1/telemetry/import/jobs/{jobId}/reconcile?k={serverKey}
Content-Type: application/json
```

Allowed actions:

- `{"action":"discard"}`: Clears the uncertain attempt (`receipt: null`, `nextByteOffset` at
  `chunkOffset`, state `ready`) so ingestion can resume from `nextByteOffset` with a fresh `chunkId`.
  Retrying the discarded `chunkId` returns `409 chunk_conflict`.
- `{"action":"confirm","acceptedRecords":N}`: Commits the uncertain range
  `[chunkOffset, chunkOffset + chunkBytes)` as `ready` (or `complete` when all `sourceBytes` are
  covered). `acceptedRecords` is optional (`0` when omitted, up to `min(10000, chunkBytes)`).
- `{"action":"abort"}`: Marks the job terminal `rejected` at `chunkOffset` with receipt error
  `"reconciliation_aborted"`, blocking further chunks with `409 job_terminal`.

Reconcile returns `200 OK` with `ImportJobResponse`, or `400 invalid_job_reconcile_request`,
`401`/`403` auth errors, `404 job_not_found`, `409 job_not_reconcilable`, `413
control_body_too_large`, `415 unsupported_content_type`, `429 job_busy`, or `503
job_storage_unavailable`.

## Terminal job retention and deletion

When a job has reached a terminal state (`complete` or `rejected`), a project-pinned server key can
explicitly delete its persisted checkpoint manifest to reclaim `ImportJobMaxJobs` capacity:

```http
DELETE /api/v1/telemetry/import/jobs/{jobId}?k={serverKey}
```

Successful deletion unlinks `{jobId}.json`, synchronizes the `import-jobs` directory, removes the
entry from discovery pages, and returns `204 No Content` with an empty body without modifying
already-ingested WAL or ClickHouse telemetry rows. Non-terminal jobs (`processing`, `ready`,
`needs_reconciliation`) return `409 job_not_terminal`; active execution returns `429 job_busy`;
unknown or cross-project IDs return `404 job_not_found`; storage failures return `503
job_storage_unavailable`. Automatic TTL or silent FIFO eviction remain intentionally absent.

Disable EnableImportJobs to remove routes/services and retain manifests. Older binaries ignore
the folder and recover ordinary WAL records but cannot serve this protocol.

## Checkpointed CSV import jobs (E9)

When `EnableCsvImport = true` alongside `EnableImportJobs = true`, chunk endpoints accept
`Content-Type: text/csv` (and optional `charset=utf-8; header=present`):

- Chunk `0` (`offset = 0`) validates and stores the CSV header column array in `ImportJobState.CsvHeader`
  (`<= 4096` bytes, `1..256` unique names `1..128` chars) and locks `Format = "csv"` with the
  per-project `"import-contract-csv-v1"` digest (`ImportJobContracts.FindCsv`). Missing CSV project
  mappings return `404 csv_mapping_not_found`.
- Subsequent chunks (`offset > 0`) reuse the saved header without stripping mid-file BOM bytes and
  reject format switches (`application/x-ndjson` vs `text/csv`) with `409 format_conflict`.
- Non-final CSV chunks must end at a complete record newline outside quoted fields (or after a
  framing error); partial trailing quotes fail closed with `400 invalid_chunk_boundary`.

No WAL format, DDL, backend default or mandatory service changes. Scheduling, staging, and E10
object-store CSV remain separate packages. Benchmarks remain disabled.
