# Linux x86_64 connector and native qualification

Source: `5841ffe59090e9fefaf5dcdc01666b57cd4591f0` (`feat/developer-operator-tools`) plus the
`native/mutate.sh` `--concurrency` forwarding adjustment in this commit. Measurements remain
stopped by the owner's 2026-10-30 instruction; `main` remains untouched.

## Scope and environment

- Host: Linux `x86_64`, isolated ClickHouse `25.3`, local S3 MinIO fixture
  (`nealytics-s3-fixture:9e49d5e`), local HTTP origin fixture (`nealytics-http-fixture:local`),
  local GCS XML protocol fixture (`nealytics-gcs-fixture:local`), and Apache Kafka `4.1.1`.
- Container under test: fresh published self-contained `linux-x64` single-file artifact
  (`neavents/nealytics:x64-qualify`, `66,907,600` bytes) packaging `libnealytics_wal.so` and
  running with `io_uring` + `custom` ingestion.

## Full integration suite

- Command: `dotnet test tests/Nealytics.Engine.Tests.Integration/Nealytics.Engine.Tests.Integration.csproj -c Release --no-build --settings tests/Nealytics.Engine.Tests.Integration/integration.runsettings --filter "Category!=PerformanceMeasurement" -- xUnit.MaxParallelThreads=1`
- Result: `359 passed, 0 failed, 0 skipped` (`6 m 55 s`) against isolated ClickHouse `25.3`
  with zero leaked containers afterward.

## Published Linux `amd64` qualification summaries

All 11 published container checks passed cleanly against `io_uring` + `custom` with
`measurements: "disabled"`:

1. `scripts/qualify-ndjson.py` (canonical): passed (`custom-io_uring`, `authentication`,
   `streamed-utf8-prefix-receipt`, `pinned-project-schema`, `sanitization`,
   `exact-record-limit`, `final-line`, `line-body-limits`, `compression`, `restart-visibility`).
2. `scripts/qualify-ndjson.py --mapped`: passed (all 10 checks with source mapping enabled).
3. `scripts/qualify-ndjson.py --jobs`: passed (all 17 checks including `job-checkpoint-restart`,
   `confirmed-chunk-retry`, `job-terminal-retry`, `job-prefix-rejection`,
   `processing-manifest-recovery-fixture`, `project-job-discovery-pagination`, and
   `discovery-restart-and-uncertain-state`).
4. `scripts/qualify-csv.py`: passed (all 16 checks including `csv-only-startup`, `custom-io_uring`,
   `literal-header-mapping`, `quoted-multiline-utf8`, `bom-wire-offset`, `chunked-prefix-receipt`,
   `exact-record-limit`, `compressed-input`, `final-unterminated-record`, `invalid-row-prefix`,
   `record-body-limits`, `header-only`, `confirmed-checkpoint` / `confirmed-receipt-kill-restart`,
   `exact-query-total`, `payload-log-redaction`).
5. `scripts/qualify-s3.py` (canonical): passed (`11` checks including `sigv4-s3-read`,
   `unicode-object-key`, `version-overwrite-isolation`, `confirmed-checkpoint-kill-restart`,
   `confirmed-retry`, `exact-query-total`, `source-conflict`, `credential-log-redaction`).
6. `scripts/qualify-s3.py --mapped`: passed (all 11 checks with source mapping enabled).
7. `scripts/qualify-http-import.py` (canonical): passed (`11` checks including
   `fixed-url-header-selection`, `keyed-private-snapshot`, `changed-object-fence`,
   `bounded-source-framing`, `confirmed-checkpoint-kill-restart`, `confirmed-retry`,
   `exact-query-total`, `source-conflict`, `credential-log-redaction`).
8. `scripts/qualify-http-import.py --mapped`: passed (all 11 checks with source mapping enabled).
9. `scripts/qualify-gcs.py` (canonical): passed (`13` checks including
   `independent-v4-request-verification`, `keyed-private-snapshot`,
   `retained-generation-after-replacement`, `confirmed-checkpoint-kill-restart`, `confirmed-retry`,
   `exact-query-total`, `source-conflict`, `metadata-fence`, `deleted-generation-fence`,
   `credential-log-redaction`; `provider: "local-independent-protocol-fixture"`,
   `liveGoogleService: "unrun"`).
10. `scripts/qualify-gcs.py --mapped`: passed (all 13 checks with source mapping enabled;
    `liveGoogleService: "unrun"`).
11. `native/test_artifact.py --backend io_uring --permit-native`: passed
    (`{"backend": "io_uring", "requested": "io_uring", "events": 3, "single_binary_bytes": 66907600, "clean_shutdown": true}`).

## Boundaries and unavailable checks

- Live Google Cloud Storage service verification remains `unrun` (verified locally against the
  independent XML protocol fixture).
- `linux-arm64` native/container qualification is not run on this `x86_64` host, and remote CI
  remains deferred.
- `archy` CLI is unavailable (`command -v archy` not found).
