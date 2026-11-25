# D4 explicit uncertain import-job reconciliation

Selected from the operator durability/reconciliation group. Branch:
`feat/developer-operator-tools-d4-import-job-reconciliation`. Base includes Wave 1 x86_64
qualification (`52e5178` on `feat/developer-operator-tools`). Status: implementation in progress.
Main remains untouched; measurements remain stopped.

## Outcome and boundaries

A project-pinned server key can resolve an import job owned by that project when the job is in
`needs_reconciliation` state via:

`POST /api/v1/telemetry/import/jobs/{jobId:guid}/reconcile`

with a bounded `application/json` request (`{ "action": "discard" | "confirm" | "abort",
"acceptedRecords": <optional int32> }`) validated through `ObjectImportControl.ReadAsync` and
`TelemetryAotContext`. Missing/invalid keys return `401`; public/unpinned/disallowed keys `403`;
unknown or other-project jobs `404`; invalid media type `415`; oversized bodies `413`; malformed or
invalid reconcile requests `400 invalid_job_reconcile_request`; faulted job storage `503
job_storage_unavailable`; active in-flight chunk execution `429 job_busy`; and jobs not in
`needs_reconciliation` state (`ready`, `complete`, `rejected`) `409 job_not_reconcilable`.

- `"discard"` clears the uncertain attempt and moves the job back to `ready` with `receipt = null`
  and `nextByteOffset = chunkOffset` (`acceptedRecords` unchanged), allowing upload to resume from
  `chunkOffset` with a new `chunkId` while rejecting retries of the discarded `chunkId` as `409
  chunk_conflict`. Passing `acceptedRecords` with `"discard"` returns `400 invalid_job_reconcile_request`.
- `"confirm"` promotes the uncertain chunk `[chunkOffset, chunkOffset + chunkBytes)` to `ready`
  (or `complete` when `chunkOffset + chunkBytes == sourceBytes`), advancing `nextByteOffset` by
  `chunkBytes` and `acceptedRecords` by the confirmed count (`0` if omitted, or `0..min(10000,
  chunkBytes)`). Preserving the confirmed `chunkId` allows idempotent retries of that chunk.
- `"abort"` moves the job permanently to `rejected` with `nextByteOffset = chunkOffset`, `receipt =
  { acceptedRecords: 0, nextByteOffset: 0, error: "reconciliation_aborted" }`, blocking future
  uploads with `409 job_terminal`. Passing `acceptedRecords` with `"abort"` returns `400
  invalid_job_reconcile_request`.

No automatic background resolution, downstream probing, cross-project visibility, or WAL/journal
format migration is added. `processing` manifests on disk remain untouched cleanly (`Ready` with
`receipt = null` is valid when `nextByteOffset == chunkOffset`). Single-file AOT packaging and
zero-comment/zero-`var` style rules remain preserved.

## Failure modes and acceptance checks

Reconciliation reuses the existing per-job non-blocking semaphore and synchronized `ImportJobStore`,
fences against faulted storage, rejects concurrent active chunks with `429 job_busy`, and persists
changes atomically via `ImportJobJournal.Save` before releasing the gate. Restarting after
`"discard"`, `"confirm"`, or `"abort"` preserves the reconciled state without false uncertainty.
Verification covers unit tests, 100% changed-file line/branch Cobertura coverage, 100%
`stryker-config.jobs.json` (plus `stryker-config.http-import.json` span checks on `ImportJobState`),
real ClickHouse integration (`ImportJobIntegrationTests`), `ArchitectureTests`, and
`EngineSourceStyleTests`.
