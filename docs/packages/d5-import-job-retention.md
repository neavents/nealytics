# D5 explicit terminal import-job retention and deletion

Selected from the operator durability/retention group. Branch:
`feat/developer-operator-tools-d5-import-job-retention`. Base includes D4 reconciliation on
`feat/developer-operator-tools`. Status: implementation in progress. Main remains untouched;
measurements remain stopped.

## Outcome and boundaries

A project-pinned server key can explicitly delete a terminal (`complete` or `rejected`) import job
owned by that project via:

`DELETE /api/v1/telemetry/import/jobs/{jobId:guid}`

returning `204 No Content` with an empty response body. Deleting removes the persisted manifest from
`WriteAheadLogDirectory/import-jobs`, synchronizes the directory, removes the job from in-memory
history/discovery pages, and reclaims one slot against `ImportJobMaxJobs`.

- Authentication and isolation match existing job routes: missing/invalid keys return `401`,
  public/unpinned/disallowed keys `403`, and missing or other-project jobs `404 job_not_found`.
- Non-terminal jobs (`processing`, `ready`, `needs_reconciliation`) are refused with `409
  job_not_terminal`; active chunk/reconcile execution returns `429 job_busy`; faulted storage
  returns `503 job_storage_unavailable`.
- No automatic TTL/FIFO eviction, ClickHouse data mutation, or WAL deletion occurs. Deleting a job
  retains previously ingested telemetry events in WAL/ClickHouse unchanged while releasing only the
  import checkpoint manifest. Reusing a deleted `jobId` starts fresh without restoring old receipts.

## Failure modes and acceptance checks

Deletion acquires the non-blocking per-job semaphore before reading or mutating `ImportJobStore`.
If `ImportJobJournal.Delete` encounters a missing manifest on disk or fails during unlink/dirsync,
`ImportJobStore` marks the journal faulted and fails closed with `503 job_storage_unavailable` until
operator recovery. Deleting an absent ID throws `InvalidOperationException` at store level without
faulting healthy history.

Verification covers unit tests (`ImportJobRetentionTests`), `100%` changed-file line and branch
Cobertura coverage, `100%` `stryker-config.jobs.json` (`--concurrency 1`), real ClickHouse
capacity-reclaim integration in `ImportJobIntegrationTests`, `ArchitectureTests`, and
`EngineSourceStyleTests`.
