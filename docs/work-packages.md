# Nealytics delivery categories and work packages

Status: Implementation index 0.3

Owner update, 2026-10-30: all benchmarking and performance measurement are stopped. Continue
implementation and functional qualification using the engineering rules. Measurement
requirements in the original package descriptions are deferred by this instruction. Do not
resume them or switch defaults automatically.

Date: 2026-11-04

Purpose: A short execution index for the [detailed roadmap](product-strategy-and-roadmap.md).
The A/B functional milestone and selected C1–C8 scope are qualified; consult the
[evidence ledger](implementation-status.md) for passed and remaining gates. Categories organize scope; they are not single
implementation tasks, delivery estimates, or a commitment to implement every possible integration.

Implementation must follow the owner's [engineering rules and branch policy](engineering-rules.md):
domain-agnostic SOLID code, one executable, low memory, comment-free production source, short
comments allowed in tests, extensive coverage/mutation/integration/end-to-end checks, and separate
category/step branches with no integration into main. Creating branches does not start a package.

## 1. Six categories

| Category | What belongs here | Boundary | Priority |
| --- | --- | --- | --- |
| A. Correctness and resource safety | HTTP/WAL contracts, replay and rollup correctness, bounded queues/recovery, read/write capacity | Establish guarantees and contain failures; no new product APIs in the same change | Required foundation, with targeted fixes alongside B |
| B. Ingestion performance | Native Linux io_uring WAL, managed fallback, custom ingestion dispatcher, microbatching, body-reader/tracing tuning | Existing producers send the same requests and receive the same durable acknowledgment contract | Immediate product priority |
| C. Analytics customization | Named metrics, event segments, saved reports, typed transforms, project schemas, query planning, rollup accuracy modes | Define and execute analytics; separate definition changes from physical data migrations | Selected C1–C8 scope qualified; extensions remain separate |
| D. Developer and operator tools | Schema/deployment APIs, jobs/progress, SDKs, local workflows, quarantine, scoped deletion, usage/audit information, RBAC/token lifecycle, optional admin UI/SSO | Management and background work use explicit budgets outside the hot path | Incremental; build only the piece needed by the next capability |
| E. Optional integrations | File/URL imports, Kafka, S3/GCS, database/DynamoDB adapters, exports/sinks, MCP, BI adapters | One adapter per package; optional runtime components and separately tested delivery semantics | Select from concrete customer needs |
| F. Future hosted platform | Provisioning, billing, organization/seat management, managed regions, coordinated multi-region operations | No mandatory hosted dependency in the engine | Outside current implementation scope |

Some features span categories: the jobs machinery belongs in D, while an S3 export job is an E
adapter. Shared reference sources and controlled table functions belong in C; their external
source adapters belong in E. Data branches belong in D but require their own storage design.
Self-hosted installation, backup/restore, and upgrade work remain current operator responsibilities
in D; they are not postponed with F. SOC 2 examinations and HIPAA deployment obligations are
organizational assurance work, with supporting controls in A/D, rather than an engine feature ticket.

The older P0-P5 labels are broad milestones, not executable tickets. The H/W/C/T identifiers in
the technical roadmap identify proposals. Use the packages below when selecting actual work.

## 2. First delivery track: transparent native ingestion

| Package | One outcome | Depends on | Completion evidence |
| --- | --- | --- | --- |
| A1. Latency baseline | A repeatable track/beacon workload measuring acknowledgment p95/p99, offered load, errors, CPU, and visibility | Current engine | Saved run manifest and repeatable reference results |
| A2. Compatibility and durability fixtures | Encode the existing HTTP contract and WAL persistence/dispatch behavior | Current engine | Tests exercise unchanged requests, partial beacon input, disconnects, restart, and failed flushes |
| B1. WAL I/O boundary | Separate write/flush mechanics from shared WAL serialization/accounting using the existing managed backend | A2 | Existing behavior and WAL files work unchanged; no default/backend switch |
| A3. Bounded WAL admission | Bound pending bytes/records and flush groups before raising producer capacity | A2 | Saturation stays within configured bounds and preserves acknowledged records |
| B2. Native backend | Implement Linux io_uring writes/completions behind the I/O boundary, initially outside live ingestion | B1 | Linux x64/ARM64 packaging and file-level completion/flush/error tests pass |
| B3. Native WAL integration | Use the native backend through the existing ingestion handlers with operator selection | A2, A3, B2 | Same WAL/accounting/recovery suite passes for native and managed modes; unsupported-host behavior is explicit |
| B4. Beacon microbatches | Submit bounded groups of valid beacon records through one WAL durability barrier | A2, A3, B1 | Existing accepted-prefix/rejection behavior survives; low-concurrency latency and memory bounds are measured |
| B5. Custom ingestion path | Introduce the custom dispatcher behind the existing HTTP routes, first on managed I/O | A2, A3, B4 | Captured request/response and stored-event parity; independent latency results |
| B6. Qualify and enable | Combine the custom path with native WAL and qualify default selection on supported hosts | A1, B3, B5 | Four-combination benchmark, crash parity, bounded resources, and measured p95/p99 improvement for named workloads |

Queue order: A1/A2, B1, A3, B2, B3, B4, B5, B6. A1 and A2 are separate packages. B4 can be
developed independently after its dependencies, but do not combine its implementation with the
B3 native-WAL change in one review. Likewise, keep the B5 dispatcher separate from B3/B4.

No package in this track includes new connectors, changed event schemas, arbitrary SQL, cloud
hosting, or weakened durability. Native I/O remains required; measurements qualify behavior and
default enablement rather than remove the requirement. SQPOLL and other native tuning get separate
follow-up packages after the base backend works.

Replay/rollup defects discovered by A2 require their own A-category fixes before a release relies
on the affected totals. They must not be hidden inside a throughput patch. Likewise, reserved
database capacity and streaming recovery are separate A packages, not extra scope attached to B3.

A4 now has a separate [bounded streaming-recovery brief](packages/a4-streaming-recovery.md).
It bounds the recovery reader and batch owner while retaining the current record format. Durable
segment rotation/delivery identities and reserved capacity remain separate A requirements.

A3b has an [encoding reservation brief](packages/a3b-encoding-reservations.md) after B4 exposed a
valid-record rejection at tight byte limits. It keeps actual output bounded while separating the
JSON writer's scratch reservation from committed bytes.

A5 has a [rollup readiness brief](packages/a5-rollup-readiness.md) after a real memory-pressure
failure exposed routing to partial backfill results. It establishes persisted completion before
routing; stable delivery identity and resumable rebuild semantics remain separate A6 work.

B5 has a [custom ingestion brief](packages/b5-custom-ingestion.md). Implementation retains managed
execution as the default and adds direct bounded pipe reading and caller-independent durable
handoff in custom mode. Broad qualification is consolidated at implementation milestones.

## 3. How to split the later work

The owner selected [C completion](packages/c-completion-plan.md) on 2026-11-03. C4–C8 are
implemented on separate step branches: [formulas](packages/c4-formulas.md),
[report shapes/parameters](packages/c5-report-shapes.md),
[computed dimensions](packages/c6-computed-dimensions.md),
[project contexts](packages/c7-project-contexts.md) and
[planning/accuracy](packages/c8-query-planning.md). All C4–C8 mutation gates pass at 100%; the
qualified steps are integrated on `feat/analytics-customization`, with main untouched. See the [category evidence](packages/c-verification.md) and
[operator guide](analytics-customization.md).

C1 is functionally qualified on `feat/analytics-customization-c1-named-metrics`; see the
[named metrics brief](packages/c1-named-metrics.md) and
[verification evidence](packages/c1-verification.md). The category branch includes the qualified
A/B prerequisites through a normal feature merge. The owner authorized continuing beyond A/B;
The selected C1–C8 track is qualified, with D/E following bounded customer workflows.

C2 is functionally qualified on `feat/analytics-customization-c2-event-segments`; see the
[reusable event-segment brief](packages/c2-event-segments.md) and
[verification evidence](packages/c2-verification.md). It adds one bounded AND selection
to named metrics without changing ingestion or introducing user/session cohort semantics.

The selected C implementation includes named metrics/formulas, event segments, scalar/grouped/
time-series reports, typed parameters, deterministic read-time transforms, logical project
schemas and opt-in hybrid planning. Qualification includes 2,874 unit cases, 297 integration
cases, changed-code coverage, scoped mutation and a published native/custom executable check.
Broader scripts, historical cohorts, external enrichment, automatic rollups,
result caching and live definition deployment are deferred in the completion contract.
D1 import checkpoints are qualified; delivered E scopes are listed below.
Hosted-platform work remains outside current scope.

C3 is functionally qualified on `feat/analytics-customization-c3-saved-reports`; see the
[saved scalar-report brief](packages/c3-saved-reports.md) and
[verification evidence](packages/c3-verification.md). It combines up to 16 named metrics
and one shared optional segment in one scoped query. C4 and C5 deliver formulas and grouped
reports as separate bounded packages.

The [C1 timestamp review](packages/c1-time-boundary-review.md) records an inherited DateTime
parameter-inference limitation in legacy reads. The new metric slice binds timestamps explicitly;
broader legacy corrections remain a separate compatibility review.

Deliver an end-to-end slice per package, rather than a whole subsystem:

- C: one named metric through declaration, validation, execution, and schema discovery. Add formula
  composition, reusable segments, project overrides, and hybrid plans in separate follow-ups.
- D: one resumable backfill job with persisted status. Add scheduling, exports, deletion, and
  general job APIs only as distinct workflows become necessary.
- E: the selected Kafka baseline leads, followed by one bounded NDJSON import. Treat each
  connector's credentials, checkpointing, retries, and compatibility as its own delivery scope.

Each package needs a named owner/selected scope when work starts, but categories do not imply
separate services, teams, or permanent plugin frameworks. Preserve the simple self-hosted topology.

## 4. Package rules

Before implementation, write a short package brief containing:

1. User-visible outcome and explicit exclusions.
2. Current behavior and compatibility requirements.
3. Affected code/data boundaries and dependencies.
4. Main failure modes, including data/authorization effects where applicable.
5. Acceptance checks appropriate to the changed behavior and a focused performance check if needed.
6. Rollout/disable path and whether persistent data can safely be read by the previous version.

Keep changes independent: backend extraction, a new backend, a new dispatcher, and default
enablement are different changes. If a package introduces an unrelated failure mode, split it.
An operator switch is useful rollout control, but it does not reverse DDL or guarantee rollback
of changed persistent formats. Do not promise a fixed duration before the brief is understood.

Work proceeds sequentially through bounded packages. C-E are not simultaneous projects.
Review one package's evidence before building on its changed contract; retain the longer roadmap
as design context rather than a checklist to execute in one turn.

## E1: Kafka first

Owner selection, 2026-11-04: category E leads with the [Kafka connector](packages/e1-kafka-connector.md)
before category D. The first adapter is one optional topic/group pinned to one project, with
explicit at-least-once delivery and bounded resource settings. NDJSON work is preserved unfinished
on `feat/integrations-e1-ndjson-import` and is not a prerequisite or part of this branch.
Other imports, sinks, connectors and hosting remain separately selected future packages.

E1's bounded implementation is now functionally qualified; see the [evidence ledger](packages/e1-kafka-verification.md)
and [operator guide](kafka-connector.md). This does not complete category E or select its next adapter.

## E2: bounded file import

On the owner's continuation, proceed with the [bounded NDJSON import](packages/e2-ndjson-import.md)
from the roadmap and the preserved unfinished implementation. Keep Kafka qualified and optional.
One streamed request returns the accepted-prefix receipt; URL fetching, automatic retry, durable
jobs, additional formats and other connectors remain separate packages.

E2 is now functionally qualified; see the [evidence ledger](packages/e2-ndjson-verification.md)
and [operator guide](ndjson-import.md). E1 Kafka and E2 file import are the delivered integration
baselines. No next connector, general job service or hosted platform is selected by this milestone.

## E3: declarative source mapping

The owner's continuation after the integration-gap review selects [source mapping](packages/e3-source-mapping.md)
as the next bounded delivery. Kafka and project-pinned NDJSON share compiled nested-object field
bindings, string defaults and custom scalar conversion, while preserving policy checks and source
receipts. The bounded implementation is qualified on `feat/integrations-e3-source-mapping`;
see the [evidence ledger](packages/e3-source-mapping-verification.md).
Custom time formats, scripts, durable jobs, storage sources, sinks and connector expansion remain
separate packages. See the [configuration contract](source-mapping.md).

## D1: durable import checkpoints

The owner's continuation after E3 selects the [import-checkpoint foundation](packages/d1-import-checkpoints.md).
It adds persisted caller-driven NDJSON chunk progress and confirmed retry receipts, with fail-closed
reconciliation for ambiguous admissions. The bounded D1 step is functionally qualified; see the
[evidence ledger](packages/d1-import-checkpoints-verification.md) and [operator contract](import-jobs.md).
Scheduling, retention, reconciliation
resolution and external storage adapters remain separate workflows.

## E4: S3 object import

The continuing roadmap goal selects [checkpointed S3 object import](packages/e4-s3-import.md) after
D1. Named operator-configured sources inspect and conditionally read one object into bounded
NDJSON chunks, reusing project policy and D1 receipts. The bounded E4 step is functionally
qualified on feat/integrations-e4-s3-import; see the [evidence ledger](packages/e4-s3-import-verification.md)
and [remaining integration groups](integration-delivery-status.md). Scans, notifications, scheduling, formats beyond NDJSON,
other storage adapters and sinks remain distinct packages.

## E5: bounded headered CSV import

After qualified E4, continue the integration roadmap with [headered CSV uploads](packages/e5-csv-import.md)
on feat/integrations-e5-csv-import. This adds a second explicit file format with compiled field
bindings, bounded multiline-record parsing and accepted-prefix delivery through existing policy/WAL
contracts. The bounded implementation is functionally qualified; see the
[evidence ledger](packages/e5-csv-import-verification.md) and [operator contract](csv-import.md).
Durable CSV jobs, S3 CSV framing, Parquet, additional sources and sinks remain distinct steps.

## E6: checkpointed named HTTP sources

After qualified E5, continue the source-expansion group with [named HTTP NDJSON objects](packages/e6-http-import.md)
on feat/integrations-e6-http-import. The prepared contract uses operator-selected URLs, strong
conditional ranges and D1 receipts with bounded transport and secret-safe source identities.
Identity uses a configured per-source 32-byte secret key, with explicit restart/rotation fences.
Local runtime implementation is qualified; remote/x64 checks are deferred by the owner. GCS,
further formats, database adapters and sinks remain separate steps.

E6 runtime is implemented at 118da51. All 3,933 local units, 319 real-dependency integrations,
517 changed executable lines/303 branch outcomes and nine actual ARM64 published connector
checks pass. HTTP/S3 mutation detects all executable mutants; the deadline assertion recheck also
passes without timeout. See the [E6 ledger](packages/e6-http-import-verification.md). Actual x64 and
remote CI are deferred by the owner on 2026-11-06; development continues locally. No main integration.

## E7: generation-pinned GCS objects

Continue the object-source group locally with [GCS NDJSON imports](packages/e7-gcs-import.md) on
feat/integrations-e7-gcs-import, based on local E6 merge 2278bf4. Start with the shared concrete
request signer and provider protocol boundaries, then add declarations, conditional generation
reads and D1 composition. No GCS route or provider qualification is claimed by the foundation.
Remote/x64 gates remain deferred; actual local tests, coverage and mutation continue normally.

E7's signing foundation is locally verified at 83113c9: 847 focused cases, four real-dependency
S3 regressions, complete 49-line/six-branch changed coverage, 519 killed mutants and canonical/
mapped published ARM64 S3 checks. See the [foundation ledger](packages/e7-gcs-import-verification.md).
The adapter milestone below now adds named declarations, conditional ranges and checkpoint composition.

The GCS adapter is locally qualified at production ced3b09: 4,182 full unit cases, 323 full
real-dependency integrations, all eleven actual ARM64 published connector checks, all 557 changed
executable lines/357 branch outcomes, 567 killed GCS/shared mutants and 519 killed S3/shared mutants.
See the [adapter ledger](packages/e7-gcs-import-adapter-verification.md) and [operator guide](gcs-import.md).
Remote CI/actual x64 remain owner-deferred; live Google-service verification is unrun. Neither
full category E nor live-provider qualification is claimed.

## D2: bounded import-job discovery

After locally qualified E7, add [project-scoped job discovery](packages/d2-import-job-discovery.md)
on feat/developer-operator-tools-d2-import-job-discovery. This read-only operator workflow reuses
persisted states with bounded keyset pages, existing pinned server authorization and fault fencing.
Local qualification passes 4,233 units, 323 integrations, all 52 changed executable lines/34
branch outcomes, 123 killed mutants and canonical/mapped actual ARM64 NDJSON/job checks. See the
[evidence ledger](packages/d2-import-job-discovery-verification.md). Retention, deletion, scheduling
and reconciliation actions remain separate steps. Remote/x64 checks remain owner-deferred, measurements stopped and main untouched.

## E8: Kafka TLS and SASL qualification

Continue the Kafka operational group with [real encrypted broker qualification](packages/e8-kafka-security.md)
on feat/integrations-e8-kafka-security after D2. Exercise existing TLS/SASL settings and rejection
behavior with ephemeral secured broker fixtures, preserving mapping, durable offsets and packaged
io_uring/custom execution. Local qualification passes 4,233 units, 348 real-dependency integrations,
185 killed Kafka mutants and thirteen published actual ARM64 scenarios. Engine/native/packaging
sources remain unchanged; whole-engine coverage and inherited gaps remain explicit in the
[evidence ledger](packages/e8-kafka-security-verification.md). Independent source health, poison
recovery and broader topology remain separate steps. Remote/x64 checks remain owner-deferred.

## D3: project-scoped Kafka source health

After qualified E8, [observed connector health](packages/d3-kafka-source-health.md) is locally
qualified on `feat/developer-operator-tools-d3-kafka-source-health` at `e26a7f0` and merged into
`feat/developer-operator-tools`. A bounded read-only snapshot (`GET /api/v1/telemetry/sources/kafka/default`)
distinguishes assignment, transport/security failure and lifecycle state without probing the broker or
changing offsets/retries. Local Linux x64 qualification passes `24` native checks, `4,209` unit checks,
`40` real-broker Kafka integration checks, `100.00%` line/branch coverage on modified files, `100.00%`
across five Stryker suites (`kafka`, `mapping`, `jobs`, `directory`, `http-import`), and canonical/mapped/
13-scenario encrypted published `amd64` container checks. Follow-on x86_64 qualification on
`feat/developer-operator-tools` passes all `359/359` `Tests.Integration` cases (excluding stopped
`PerformanceMeasurement`) plus all 11 published `amd64` container/native connector checks (`ndjson`,
`ndjson --mapped`, `ndjson --jobs`, `csv`, `s3`, `s3 --mapped`, `http-import`, `http-import --mapped`,
`gcs`, `gcs --mapped`, and `native/test_artifact.py`). See the
[D3 verification ledger](packages/d3-kafka-source-health-verification.md),
[x86_64 connector ledger](packages/x64-connector-qualification.md), and
[Kafka guide](kafka-connector.md). Source repair, additional declarations, active lag probes,
live Google-service GCS checks, `linux-arm64` host runs, remote CI, and `archy` CLI checks remain
separate, unrun, or unavailable; benchmarks remain stopped and main untouched.

## D4: explicit uncertain import-job reconciliation

[Explicit reconciliation](packages/d4-import-job-reconciliation.md) is locally qualified on
`feat/developer-operator-tools-d4-import-job-reconciliation`. Project-pinned server keys can
resolve `needs_reconciliation` jobs via `POST /api/v1/telemetry/import/jobs/{jobId:guid}/reconcile`
using `"discard"`, `"confirm"`, or `"abort"`, preserving tenant isolation, AOT JSON bounds, and
atomic manifest commits without changing disk manifest format or running background probes.
Local Linux `x86_64` verification passes `24` native checks, `4,228` unit checks, `100.00%` line
and branch Cobertura coverage across all 5 changed D4 files (`19,626/27,001` L, `6,592/8,554` B
whole-engine Native+Unit), `100.00%` across `stryker-config.jobs.json` (`599/599`) and
`stryker-config.http-import.json` (`499/499`), and `5/5` real ClickHouse `ImportJobIntegrationTests`.
See the [D4 ledger](packages/d4-import-job-reconciliation-verification.md) and
[import jobs guide](import-jobs.md). Terminal retention/deletion (`D5`), Kafka poison offset
recovery (`D6`), and config validation (`D7`) remain separate bounded packages.

## D5: explicit terminal import-job retention and deletion

[Explicit terminal retention](packages/d5-import-job-retention.md) is locally qualified on
`feat/developer-operator-tools-d5-import-job-retention`. Project-pinned server keys can explicitly
delete terminal (`complete` or `rejected`) jobs via `DELETE /api/v1/telemetry/import/jobs/{jobId:guid}`
(`204 No Content`), unlinking and dirsyncing manifests to reclaim `ImportJobMaxJobs` capacity without
silent eviction or WAL/ClickHouse mutation. Local Linux `x86_64` verification passes `24` native
checks, `4,240` unit checks, `100.00%` line and branch Cobertura coverage across all 4 modified
D5 files (`19,667/27,042` L, `6,614/8,576` B whole-engine Native+Unit), `100.00%` Stryker across
`stryker-config.jobs.json` (`639/639`), and `6/6` real ClickHouse `ImportJobIntegrationTests`.
See the [D5 ledger](packages/d5-import-job-retention-verification.md) and
[import jobs guide](import-jobs.md). Kafka poison offset recovery (`D6`) and config validation
(`D7`) remain separate bounded packages; benchmarks remain stopped and `main` untouched.

## D6: operator-controlled Kafka poison offset fence

[Operator poison offset fencing](packages/d6-kafka-poison-fence.md) is locally qualified on
`feat/developer-operator-tools-d6-kafka-poison-fence`. Explicitly configuring
`Kafka:PoisonSkipPartition` + `Kafka:PoisonSkipOffset` skips a single matching malformed message
during validation once per host lifetime and commits `offset + 1` while leaving valid records,
other partitions/offsets, and WAL/dispatch failures strictly fail-closed. Local Linux `x86_64`
verification passes `24` native checks, `4,247` unit checks, `100.00%` line and branch Cobertura
coverage on `KafkaPoisonFence.cs`, `KafkaConnector.cs`, and `KafkaConnectorOptions.cs` (`24/27` L,
`12/16` B on `KafkaConnectorRegistration.cs` with `39–41` native `librdkafka` callbacks covered by
real-broker tests; whole-engine Native+Unit `19,703/27,078` L, `6,638/8,600` B), and `5/5` real
Apache Kafka `4.1.1` + ClickHouse `25.3` `KafkaConnectorIntegrationTests`. See the
[D6 ledger](packages/d6-kafka-poison-fence-verification.md) and [Kafka guide](kafka-connector.md).
Stryker runs are deferred per the owner's 2026-11-25 velocity instruction; `D7` config validation
remains separate; benchmarks remain stopped and `main` untouched.

## D7: pre-deployment configuration validation CLI mode

[Offline CLI configuration validation](packages/d7-config-validation-cli.md) is locally qualified
on `feat/developer-operator-tools-d7-config-validation-cli`. Running `--validate-config` validates
schema, security, analytics, WAL, ClickHouse pool, import, object-source, and Kafka contracts purely
in memory before starting Kestrel or creating WAL directories/leases, reporting structured JSON to
`stdout` (`0`) or `stderr` (`1`). Local Linux `x86_64` verification passes `24` native checks,
`4,266` unit checks (including subprocess `dotnet Nealytics.Engine.dll --validate-config`), `100.00%`
line and branch Cobertura coverage across `ConfigurationValidationResponse.cs` (`6/6` L),
`ConfigurationValidationRunner.cs` (`98/98` L, `50/50` B), and `GlobalTelemetryPayload.cs` (`20/20` L)
(whole-engine Native+Unit `19,969/27,364` L, `6,698/8,662` B), and synchronized `Program.cs` byte
spans across all Stryker configs plus `stryker-config.config-validation.json`. See the
[D7 ledger](packages/d7-config-validation-cli-verification.md). Stryker runs remain deferred; Category E
CSV checkpoints (`E9`/`E10`) remain separate bounded packages; benchmarks remain stopped and `main`
untouched.

## E9: durable checkpointed CSV import jobs

[Durable CSV checkpoint jobs](packages/e9-csv-import-jobs.md) are locally qualified on
`feat/integrations-e9-csv-import-jobs`. CSV-only, NDJSON-only, and dual job hosts support
`Content-Type: text/csv` on `/api/v1/telemetry/import/jobs/{jobId}/chunks/{chunkId}` with persisted
`Format`/`CsvHeader` manifests, `"import-contract-csv-v1"` contract fencing, zero-allocation
multiline quote boundary checks, resumed `allowBom: false` row ingestion, `409 format_conflict`
isolation, and D4/D5 compatibility. Local Linux `x86_64` verification passes `24` native checks,
`4,275` unit checks, `100.00%` line and branch Cobertura coverage across all 11 changed maintained
files (`20,151/27,551` L, `6,811/8,774` B whole-engine Native+Unit), and `8/8` real ClickHouse
`ImportJobIntegrationTests`. See the [E9 ledger](packages/e9-csv-import-jobs-verification.md).
Stryker runs remain deferred; benchmarks remain stopped and `main` untouched.

## E10: object-store CSV import framing

[Object-store CSV import](packages/e10-object-csv-import.md) is locally qualified on
`feat/integrations-e10-object-csv-import` and merged into `feat/integrations`. S3, HTTP, and GCS
sources accept `Format: "csv"` (when `EnableCsvImport = true` and `CsvSourceMappings[projectId]` is
configured), fold non-NDJSON format into source/snapshot identity digests, frame chunk ranges with
`CsvChunkBoundary.Length`, and persist chunk-`0` headers through E9 `ImportJobCoordinator.AppendCsvAsync`
(supporting CSV-only hosts where `EnableNdjsonImport = false`). Local Linux `x86_64` verification
passes `24` native checks, `4,281` unit checks, `100.00%` line coverage across all 18 changed
files (`20,162/27,650` L, `6,865/8,828` B whole-engine Unit), and `28/28` real ClickHouse `25.3` +
MinIO S3 + HTTP + GCS integration checks. See the
[E10 ledger](packages/e10-object-csv-import-verification.md). Stryker runs remain deferred per owner
instruction; benchmarks remain stopped and `main` untouched.

## Next v3 gap-closure track (Waves 1–5: A9, D8–D12, C9–C11, E11–E16)

See the [5-wave v3 gap-closure roadmap](v3-gap-closure-plan.md) for the bounded zero-SQL packages,
6-provider bulletproof outbound sink plan (`E14`), and mandatory paranoid test matrix.

### A9: per-tenant read quotas, ClickHouse scan budgets & result cache

[Package A9](packages/a9-query-quotas-and-cache.md) is locally qualified on Linux `x86_64`
(`feat/correctness-and-safety-a9-query-quotas-and-cache`) with `24/24` native checks, `4,296/4,296`
unit checks (`100.00%` line & branch coverage across `TenantQueryGate.cs`, `AnalyticsResultCache.cs`,
`AnalyticsQueryGovernanceMiddleware.cs`, `ClickHouseQueryBudgetFault.cs`, `TelemetryEngineOptions.cs`,
and `ConfigurationValidationRunner.cs`), and `99/99` real ClickHouse `25.3` integration checks.
See the [A9 verification ledger](packages/a9-query-quotas-and-cache-verification.md).

### D8: durable ingestion quarantine store & scoped replay API

[Package D8](packages/d8-ingestion-quarantine.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d8-ingestion-quarantine`) with `24/24` native checks, `4,313/4,313`
unit checks (`100.00%` line & branch Cobertura across `Quarantine{Endpoint,Entry,Journal,Store}.cs`,
`ImportCsv/*` importers, `ImportNdjson/*` importers, `KafkaConnector{,Settings}` / `KafkaRecordParser`,
`TelemetryEngineOptions`, and `ConfigurationValidationRunner`; `98.86%` L / `96.30%` B on
`QuarantineReplayer.cs`), and `12/12` real ClickHouse `25.3` + Apache Kafka `4.1.1` integration
checks. See the [D8 verification ledger](packages/d8-ingestion-quarantine-verification.md).

### D9: atomic live configuration reload

[Package D9](packages/d9-live-config-reload.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d9-live-config-reload`) with `24/24` native checks, `4,334/4,334`
unit checks (`100.00%` L & B across `ProjectCatalog`, `AnalyticsResultCache`, `JournaledTelemetryBatchWriter`,
`CsvSourceMappings`, `NdjsonSourceMappings`, `ConfigurationValidationRunner`, `ReloadConfigurationEndpoint`,
`ReloadConfigurationModels`, `ProjectScopeMiddleware`; `100.00%` L / `99.60%` B on `ReloadCompatibilityGuard`),
and `112/112` real ClickHouse `25.3` integration checks (`LiveReloadIntegrationTests`,
`NamedMetricIntegrationTests`, `AnalyticsPlanningIntegrationTests`). See the
[D9 verification ledger](packages/d9-live-config-reload-verification.md).

### C9: compound segments, approximate sketches & period comparisons

[Package C9](packages/c9-rich-expressions-and-sketches.md) is locally qualified on Linux `x86_64`
(`feat/analytics-customization-c9-rich-expressions-and-sketches`) and merged into
`feat/analytics-customization` with `0` warnings / `0` errors Release build, `24/24` native checks,
`4,347/4,347` unit checks (`76.62%` L / `79.54%` B whole-engine Cobertura; `100.00%` L & B across
`ScopeClause`, `FilterParser`, `FilterNode`, `FilterRejection`, `QueryFilter`, `NamedMetricRegistry`,
`SavedReportRequestFactory`, `SavedReportRequest`, `NamedMetricRequest`, `GetAnalyticsPlanEndpoint`,
`GetNamedMetricEndpoint`, `GetSavedReportEndpoint`, `EventTimeSeriesRequest`, `EventTimeSeriesResponse`,
and `AnalyticsQueryBudget`), and `114/114` real ClickHouse `25.3` integration checks
(`RichAnalyticsIntegrationTests`, `NamedMetricIntegrationTests`, `AnalyticsPlanningIntegrationTests`).
See the [C9 verification ledger](packages/c9-rich-expressions-and-sketches-verification.md).
Wave 2 diff-mode Stryker checks remain deferred to end of Wave 2 (`C11`).

### C10: declarative behavioral actor cohorts

[Package C10](packages/c10-behavioral-cohorts.md) is locally qualified on Linux `x86_64`
(`feat/analytics-customization-c10-behavioral-cohorts`) and merged into
`feat/analytics-customization` with `0` warnings / `0` errors Release build, `24/24` native checks,
`4,355/4,355` unit checks (`76.45%` L / `79.33%` B whole-engine Cobertura; `100.00%` L across
`ActorCohortRegistry`, `CohortClauseSql`, `IdentityStitching`, `ScopeClause`, `GetAnalyticsPlanEndpoint`,
`SavedReportRegistry`, and `SavedReportRequestFactory`), and `115/115` real ClickHouse `25.3`
integration checks (`BehavioralCohortIntegrationTests`, `RichAnalyticsIntegrationTests`,
`NamedMetricIntegrationTests`, `AnalyticsPlanningIntegrationTests`).
See the [C10 verification ledger](packages/c10-behavioral-cohorts-verification.md).

### C11: declarative reference lookup tables

[Package C11](packages/c11-reference-tables.md) is locally qualified on Linux `x86_64`
(`feat/analytics-customization-c11-reference-tables`) and merged into `feat/analytics-customization`,
completing **Wave 2** (`C9` + `C10` + `C11`): `0` warnings / `0` errors Release build, `24/24` native
checks, `4,374/4,374` unit checks (`76.53%` L / `79.24%` B whole-engine Cobertura; `100.00%` L across
`UpsertReferenceTableEndpoint`, `ReferenceTablePayload`, `ReferenceLookupSql`, `QueryColumns`,
`CohortClauseSql`, and `ActorCohortRegistry`), ClickHouse `25.3` integration suites (`12/12` broad,
`5/5` post-hardening), and Wave 2 diff-mode Stryker (`stryker-config.wave2-analytics.json --since`
`bd1ad71`: `629/985` killed + follow-on `CS0165` fix and paranoid boundary/HTTP hardening). See the
[C11 verification ledger](packages/c11-reference-tables-verification.md).

### E11: streaming multi-format analytics output

[Package E11](packages/e11-analytics-output-formats.md) is locally qualified on Linux `x86_64`
(`feat/integrations-e11-analytics-output-formats`) and merged into `feat/integrations`: `0` warnings /
`0` errors Release build, `24/24` native checks, `4,406/4,406` unit checks (`76.77%` L / `77.75%` B
whole-engine Cobertura; `100.00%` L/B across `AnalyticsQueryGovernanceMiddleware`, `TabularTable`,
and `TabularHttpResult`), and `91/91` real ClickHouse `25.3` integration checks (including loading
Nealytics-emitted `?format=parquet` output via ClickHouse `INSERT INTO ... FORMAT Parquet`). See the
[E11 verification ledger](packages/e11-analytics-output-formats-verification.md). Wave 3 diff-mode
Stryker runs at the end of Wave 3 (`E13`).

### E12: Parquet import & checkpointed object-store Parquet

[Package E12](packages/e12-parquet-import.md) is locally qualified on Linux `x86_64`
(`feat/integrations-e12-parquet-import`) and merged into `feat/integrations`: `0` warnings / `0` errors
Release build, `24/24` native checks, `4,420/4,420` unit checks (`76.65%` L / `77.48%` B whole-engine
Cobertura; `100.00%` L on `ParquetImportResponse`, `ParquetSourceMappings`, `QuarantineEndpoint`, and
`QuarantineEntry`; `95.69%–98.80%` L on `ImportJobState`, `ImportJobCoordinator`, `ImportParquetEndpoint`,
and `QuarantineReplayer`; `90.59%` L on `ParquetObjectRangeReader`; `89.63%` L on `ParquetImporter`), and
`16/16` real ClickHouse `25.3` integration checks (`ParquetImportIntegrationTests`,
`HttpImportIntegrationTests`, `ImportJobIntegrationTests`, `QuarantineIntegrationTests`). See the
[E12 verification ledger](packages/e12-parquet-import-verification.md). Wave 3 diff-mode Stryker runs at
the end of Wave 3 (`E13`).

### E13: compressed object-store streaming

[Package E13](packages/e13-compressed-object-import.md) is locally qualified on Linux `x86_64`
(`feat/integrations-e13-compressed-object-import`) and merged into `feat/integrations`, completing
**Wave 3** (`E11` + `E12` + `E13`): `0` warnings / `0` errors Release build, `24/24` native checks,
`4,428/4,428` unit checks (`77.03%` L / `78.11%` B whole-engine Cobertura; `100.00%` L on
`ImportJobLimits`; `98.88%` L on `ImportJobState`; `96.50%` L on `ImportJobCoordinator`; `90.29%` L on
`BoundedDecompressionStream`), `16/16` real ClickHouse `25.3` integration checks
(`CompressedObjectImportIntegrationTests`, `ParquetImportIntegrationTests`,
`HttpImportIntegrationTests`, `ImportJobIntegrationTests`), and Wave 3 diff-mode Stryker
(`stryker-config.wave3-formats.json --since` `487daae9`: `1,734` killed of `2,585` tested diff mutants
prior to `CS0165` pre-init fix and paranoid test hardening). See the
[E13 verification ledger](packages/e13-compressed-object-import-verification.md).

### E14: bulletproof declarative outbound sinks

[Package E14](packages/e14-outbound-sinks.md) is locally qualified on Linux `x86_64`
(`feat/integrations-e14-outbound-sinks`) and merged into `feat/integrations`: `0` warnings /
`0` errors Release build, `24/24` native checks, `4,470/4,470` unit checks (`77.79%` L / `77.56%` B
whole-engine Cobertura; `100.00%` L across `AzureBlobOutboundTransport`,
`S3AndGcsOutboundTransports`, `WebhookOutboundTransport`, `OutboundSinkModels`,
`IOutboundSinkTransport`, `OutboundSinkOptions`, `AwsV4RequestSigner`, and `AzureSharedKeySigner`;
`97.00%` L on `ClickHouseOutboundDataReader`; `92.63%` combined L across E14 files), and `2/2`
real ClickHouse `25.3` integration checks (`OutboundSinksIntegrationTests` and
`AnalyticsOutputFormatIntegrationTests`). See the
[E14 verification ledger](packages/e14-outbound-sinks-verification.md). Wave 4 diff-mode
Stryker runs at the end of Wave 4 (`E16`).

### E15: multi-source Kafka & autonomous S3/GCS prefix poller

[Package E15](packages/e15-multi-kafka-and-prefix-sync.md) is locally qualified on Linux `x86_64`
(`feat/integrations-e15-multi-kafka-and-prefix-sync`) and merged into `feat/integrations`: `0` warnings /
`0` errors Release build, `24/24` native checks, `4,489/4,489` unit checks (`78.08%` L / `77.06%` B
whole-engine Cobertura), `2/2` real ClickHouse `25.3` integration checks
(`MultiKafkaAndPrefixSyncIntegrationTests` and `OutboundSinksIntegrationTests`), and `93.35%`
combined L coverage across E15 files (`100.00%` L across `GcsObjectAddress`, `S3ObjectAddress`,
`PrefixSyncEndpoint`, `KafkaConnector`, `KafkaConnectorSettings`, `KafkaPoisonFence`,
`KafkaRecordParser`, and `KafkaSourceHealth`; `92.3%` on `PrefixSyncCoordinator`). See the
[E15 verification ledger](packages/e15-multi-kafka-and-prefix-sync-verification.md). Wave 4 diff-mode
Stryker runs at the end of Wave 4 (`E16`).

### E16: self-contained PostgreSQL snapshot & logical replication (CDC)

[Package E16](packages/e16-postgres-cdc.md) is locally qualified on Linux `x86_64`
(`feat/integrations-e16-postgres-cdc`) and merged into `feat/integrations`, completing **Wave 4**
(`E14` + `E15` + `E16`): `0` warnings / `0` errors Release build, `24/24` native checks,
`4,516/4,516` unit checks, `3/3` real ClickHouse `25.3` + `postgres:17-alpine` integration checks
(`PostgresCdcIntegrationTests`, `MultiKafkaAndPrefixSyncIntegrationTests`,
`OutboundSinksIntegrationTests`), `90.55%` L `E16` / `91.45%` L Wave 4 combined Cobertura coverage,
and Wave 4 diff-mode Stryker (`stryker-config.wave4-integrations.json --since:wave4-base`). See the
[E16 verification ledger](packages/e16-postgres-cdc-verification.md).

### D10: project-scoped OpenAPI 3.1 & SDK generator CLI

[Package D10](packages/d10-openapi-and-sdk-codegen.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d10-openapi-and-sdk-codegen`) and merged into
`feat/developer-operator-tools`: `0` warnings / `0` errors Release build, `24/24` native checks,
`4,529/4,529` unit checks (including in-memory Roslyn zero-diagnostic C# SDK compilation, `node --check`
JS verification, secret/cross-project isolation, and `GET /api/v1/openapi.json` auth checks), `1/1`
real ClickHouse `25.3` integration check (`OpenApiAndSdkIntegrationTests`), and `98.65%` combined L /
`87.95%` B Cobertura coverage across `Features/OpenApiAndSdk/*.cs`. See the
[D10 verification ledger](packages/d10-openapi-and-sdk-codegen-verification.md). Wave 5 diff-mode
Stryker runs at the end of Wave 5 (`D12`).

### D11: declarative fixture runner & config diff CLI

[Package D11](packages/d11-fixture-runner-and-diff.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d11-fixture-runner-and-diff`) and merged into
`feat/developer-operator-tools`: `0` warnings / `0` errors Release build, `24/24` native checks,
`4,541/4,541` unit checks (`87.97%` L / `82.66%` B whole-engine source-only unit Cobertura), `1/1`
real ClickHouse `25.3` integration check (`ConfigDiffAndFixturesIntegrationTests` verifying all 7
declarative fixture modes, identity stitching, reference joins, rollup planning, and back-to-back
isolated execution), and `86.89%` combined L / `68.72%` B Cobertura coverage across
`Features/ConfigDiffAndFixtures/*.cs`. See the
[D11 verification ledger](packages/d11-fixture-runner-and-diff-verification.md). Wave 5 diff-mode
Stryker runs at the end of Wave 5 (`D12`).

### D12: built-in scoped read-only MCP server (`POST /api/v1/mcp`)

[Package D12](packages/d12-readonly-mcp.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d12-readonly-mcp`) and merged into
`feat/developer-operator-tools`, completing **Wave 5** (`D10` + `D11` + `D12`) and all v3 gap-closure
waves: `0` warnings / `0` errors Release build, `24/24` native checks, `4,556/4,556` unit checks
(`87.90%` L / `82.06%` B whole-engine source-only unit Cobertura), `3/3` real ClickHouse `25.3`
Wave 5 integration checks (`OpenApiAndSdkIntegrationTests`, `ConfigDiffAndFixturesIntegrationTests`,
and `McpServerIntegrationTests`), `98.27%` combined L / `83.66%` B Cobertura across
`Features/McpServer/*.cs`, and Wave 5 diff-mode Stryker (`stryker-config.wave5-devtools.json
--since:wave5-base`). See the [D12 verification ledger](packages/d12-readonly-mcp-verification.md).

### D13: footprint & container optimization

[Package D13](packages/d13-footprint-optimization.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d13-footprint-optimization`) and merged into
`feat/developer-operator-tools`: disables compressed single-file `memfd` extraction
(`<EnableCompressionInSingleFile>false</EnableCompressionInSingleFile>`), enables partial framework
trimming with `<TrimmerRootAssembly Include="Nealytics.Engine" />` and Roslyn trim analysis,
enables DATAS adaptive GC (`<GarbageCollectionAdaptationMode>1</GarbageCollectionAdaptationMode>`),
strips redundant `alpine-librdkafka`/`centos8-librdkafka` native assets, hardens
`McpToolDispatcher.HasForbiddenCredential` for `X-Admin-Key`, and replaces runtime container
`curl` with built-in `HealthCheckCliRunner` (`--healthcheck`). Verified with `0` warnings / `0`
errors Release solution build and publish (`-p:TreatWarningsAsErrors=true`), `24/24` native checks,
`4,593/4,593` unit checks (`100.00%` L / `100.00%` B Cobertura on `HealthCheckCliRunner.cs`),
`95.50%` diff-mode Stryker (`99.07%` on `HealthCheckCliRunner.cs`, `100%` on edited lines), `3/3`
ClickHouse `25.3` Wave 5 integration checks, `native/test_artifact.py` (`io_uring` + `auto` + full
`Dockerfile` image), and a live `1 vCPU / 128 MiB` no-swap cgroup check (`73.9 MiB` cold / `77.5 MiB`
warmed `VmRSS`, `60.14 MiB` cgroup peak, `50.16 MiB` single binary, `11.43 MiB` extracted native
bundle, `243.9 MiB` Docker image). See the
[D13 verification ledger](packages/d13-footprint-optimization-verification.md).

### B7: standalone NativeAOT `Nealytics.ClickHouse` client & cluster/cloud support

[Package B7](packages/b7-clickhouse-wire-client.md) is locally qualified on Linux `x86_64`
(`feat/ingestion-performance-b7-clickhouse-wire-client`): replaces `Octonica.ClickHouseClient` across
all engine, benchmark, Docker, and test projects with standalone zero-reflection `Nealytics.ClickHouse`
(`None` / `Lz4` / `Zstd`, SQL-aware `__np_` parameter aliasing for ClickHouse built-in setting
collisions and `<54459` `CAST(...)` fallback, multi-host failover, TLS + custom PEM CA), adds
`ReplicatedReplacingMergeTree` / `SharedReplacingMergeTree` + Cloud setting reconciliation support,
and enables engine AOT/SingleFile/RequestDelegate/ConfigBinding Roslyn analyzers (`0` warnings / errors).
Verified with `29/29` `Nealytics.ClickHouse.Tests`, `10/10` `NealyticsClickHouseClientIntegrationTests`,
`68.63%` ClickHouse Stryker mutation score, and head-to-head ClickHouse `25.3` benchmarks (`insert_1k_lz4`
`3.43 ms` p50 vs `48.04 ms`, `-78.1%` allocations; `insert_10k_none` `1.46M rows/s` with `-95.0%`
allocations; `insert_10k_zstd` `1.07M rows/s`). See the
[B7 verification ledger](packages/b7-clickhouse-wire-client-verification.md).

### D14: slim web host & cgroup-aware resource brackets

[Package D14](packages/d14-slim-host-and-resource-brackets.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d14-slim-host-and-resource-brackets`): switches `Program.cs` to
`WebApplication.CreateSlimBuilder` (+ `UseKestrelHttpsConfiguration` and explicit `GuidRouteConstraint`),
replaces `Serilog.AspNetCore` / `Formatting.Compact` with `Serilog.Extensions.Hosting` +
`Serilog.Sinks.Console`, caps Kestrel read/write buffer limits, and adds embedded
`resource-brackets.yaml` (`nano`, `micro`, `small`, `medium`, `large`) with Linux cgroup v2/v1
detection and 4-layer configuration override precedence. Verified with `4,685/4,685` `Tests.Unit`
(`100.00%` L on `ResourceBracketApplier.cs`, `99.21%` L on `ResourceBracketSpec.cs`), `24/24`
`Tests.Native`, `66.08%` D14/B7 Stryker score (`100.0%` on `ResourceBracketApplier.cs`),
`native/test_artifact.py` (`io_uring` + `auto` on `254 MB` image / `48.97 MiB` single binary), and
live `50% CPUQuota / 128 MiB` no-swap cgroup execution (`70.5 MiB` cold / `78.9 MiB` warm `VmRSS`,
`87.1 MiB` cgroup peak, `1.62 ms` `/beacon` p50, `0.83 ms` `/api/v1/mcp` p50). See the
[D14 verification ledger](packages/d14-slim-host-and-resource-brackets-verification.md).

### B8: native sparse wire columns & multi-version ClickHouse compatibility

[Package B8](packages/b8-sparse-wire-and-multiversion-clickhouse.md) is locally qualified on
`feat/ingestion-performance-b8-sparse-wire-and-multiversion-clickhouse` (`945a8ae`): upgrades
`Nealytics.ClickHouse` client revision to `54_465` (`WithSparseSerialization`) with recursive
`ClickHouseSerializationNode` preorder tree parsing, `EndOfGranuleFlag` (`1UL << 62`) sparse
offset-group decoding, and `ClickHouseSparseColumn` O(1) cursor / `Array.BinarySearch` reads
across scalar, `Decimal`, `Date*`, `UUID`, `String`, `FixedString`, `Enum`, `Nullable`,
`LowCardinality`, `Array`, `Map`, and nested `Tuple` columns. Adds `ClickHouseServerCapabilities`
negotiation and `nealytics_core.delivery_ledger` legacy deduplication fallback alongside
AST-layout-independent `ReadRetentionRules` and parameterized `23.8-alpine` / `25.3` /
`26.11-alpine` CI integration matrices. Verified with `48/48` `Nealytics.ClickHouse.Tests`
(`SparseColumnWireTests`), `17/17` `MultiVersionClickHouseTests`, and `20/20` live ClickHouse
multi-version & sparse round-trip integration tests (`23.8-alpine`, `25.3`, `26.11-alpine`). See the
[B8 verification ledger](packages/b8-sparse-wire-and-multiversion-clickhouse-verification.md).

### D15: full NativeAOT (`PublishAot=true`) engine cutover

[Package D15](packages/d15-native-aot-engine.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d15-native-aot-engine`), completing **Wave 7** (`B8` + `D15`):
switches RID publishes of `Nealytics.Engine` to full NativeAOT (`PublishAot=true`,
`StripSymbols=true`, `KnownILCompilerPack 10.0.15`) while retaining JIT `dotnet test` execution,
aligns OpenTelemetry packages to `1.17.0` (eliminating `OtlpExporterOptions` `TypeLoadException`s),
embeds `libnealytics_wal.so` and `librdkafka.so` as manifest resources extracted on demand by
`EmbeddedNativeAssetExtractor` into a strict single-binary output, moves `PrepareColumnBuffers`
ahead of connection acquisition in `ClickHouseBatchWriter`, and updates `Dockerfile` /
`native/Dockerfile` / `release.yml`. Verified with `0` build/ILC warnings, `48/48`
`Nealytics.ClickHouse.Tests`, `4,719/4,719` `Tests.Unit` (`76.29%` L / `64.99%` B Cobertura;
`84.61%` L on `EmbeddedNativeAssetExtractor.cs`), `24/24` `Tests.Native`, `57/57` live ClickHouse
integration checks across `23.8-alpine` / `25.3` / `26.11-alpine`, `./scripts/smoke-test.sh`, all 4
`native/test_artifact.py` modes (`49,367,712`-byte container ELF, `239.96 MiB` image), and a
`50% CPUQuota / 128 MiB` no-swap cgroup OTLP+MCP check (`50.02 MiB` cold / `51.68 MiB` warm
`VmRSS`, `29.46 MiB` cgroup `memory.peak`; Stryker skipped per explicit owner instruction). See the
[D15 verification ledger](packages/d15-native-aot-engine-verification.md).

### B9: `Nealytics.ClickHouse` paranoid test suite, wire hardening & `v2` vs `v3` comparison reference

[Package B9](packages/b9-clickhouse-paranoid-tests.md) is locally qualified on Linux `x86_64`
(`feat/ingestion-performance-b9-clickhouse-paranoid-tests`): guards `ClickHouseBlockEncoder.WrapRawValue`
against CLR array covariance across signed/unsigned arrays (`int[]`/`uint[]`, `long[]`/`ulong[]`,
`byte[]`/`sbyte[]`), adds UTF-8 byte-length checks and `NullableStringColumnSource` `FixedString`
support, extends `ClickHouseTimeMath` to full `DateTime64(0..9)` nanosecond/10ns units, hardens
`ClickHouseTypeDescriptor`, `ClickHouseConnectionStringBuilder`, and `ClickHouseColumnReader`
bounds validation, adds six comprehensive paranoid test suites (`325/325` tests passing in `495 ms`;
**`95.84%` L / `91.51%` B** Cobertura coverage across `src/Nealytics.ClickHouse/` with `14` files
at `100.0%`), and saves the unified [v2 vs v3 engineering comparison](v2-vs-v3-engineering-comparison.md)
across architecture, ELF/container/cgroup RAM, `Octonica` vs `Nealytics.ClickHouse` benchmarks,
and test progression. Verified with `0` build/PublishAOT warnings, `880/880` style/multi-version unit
checks, and `15/15` live ClickHouse `25.3` integration sanity checks (Stryker skipped per explicit
owner instruction). See the
[B9 verification ledger](packages/b9-clickhouse-paranoid-tests-verification.md).

### B10: public OSS full type parity & 3,263-test torture, fuzz, chaos & differential oracle suite

[Package B10](packages/b10-oss-types-and-torture-suite.md) is locally qualified on Linux `x86_64`
(`feat/ingestion-performance-b10-oss-types-and-torture-suite`): extends `Nealytics.ClickHouse` to full
public OSS type parity (`IPv4`, `IPv6`, `Int128`, `UInt128`, `Date`/`Date32`, `Bool`/`bool?`,
`Int8`/`sbyte?`, `UInt16`, `Int16`, `Decimal`, `Nullable(Guid)`, `Nullable(DateTime)`, string-label
and integer-key `Enum8`/`Enum16`, and zero-reflection `Array`/`Map`/`Tuple` composite writers) while
fixing `Map(LowCardinality(...), LowCardinality(...))` prefix deserialization in `ClickHouseColumnReader`,
expanding CLR array covariance guards across all signed/unsigned/128-bit primitive arrays, and
delivering a Tier-4 `3,263`-test unit/torture suite (`95.43%` L / `90.47%` B Cobertura coverage,
`14` files at `100.0%` line coverage) spanning exhaustive `0..N-1` byte-cut sweeps, `CityHash128`
re-signed inner codec/wire fuzzers, a `1,221`-case Cartesian schema×compression×rows×chunking matrix,
and loopback TCP `FIN`/`RST`/timeout + `50`-turn persistent session reuse tests, plus a live ClickHouse
`25.3` HTTP `8123` `JSONEachRow` + `groupBitXor(cityHash64(...))` differential oracle suite (`20/20`
integration tests passing, `0` build/`PublishAot=true` warnings, `884/884` style/multi-version checks;
Stryker skipped per explicit owner instruction). See the
[B10 verification ledger](packages/b10-oss-types-and-torture-suite-verification.md).

### A10: dedicated real-Kestrel HTTP API contract suite & combinatorial/NativeAOT end-to-end suites

[Package A10](packages/a10-api-and-combinatorial-e2e-suites.md) is locally qualified on Linux `x86_64`
(`feat/correctness-and-safety-a10-api-and-combinatorial-e2e-suites`): adds two standalone black-box
verification projects in `Nealytics.slnx`—`Nealytics.Engine.Tests.Api` (**`460/460` Passed**, `2 s`,
booting an out-of-process real Kestrel engine across all `55` HTTP routes, JWT/`X-Project-Key`/`?k=`
auth matrices, security headers, gzip/chunked/`413` handling, SQL-injection resilience, `4`-format
content negotiation + cache isolation, `TenantSet`, OpenAPI 3.1, and all `7` MCP tools against an
isolated ClickHouse `25.3` container) and `Nealytics.Engine.Tests.EndToEnd` (**`180/180` Passed**,
`3 m 41 s`), combining a `120`-case `12`-configuration (`managed`/`custom` × `managed`/`io_uring` ×
`None`/`Lz4`/`Zstd`) × `10`-slice matrix, a `50`-case unified ClickHouse + Kafka `4.1.1` +
PostgreSQL `17` logical CDC + mock S3/GCS/HTTP/Azure/Webhook multi-source & `6`-sink E2E suite, and a
`10`-case standalone `PublishAot=true` ELF64 CLI (`--validate-config`/`--export-openapi`/
`--generate-sdk`/`--diff-config`/`--healthcheck`), `io_uring` `SIGKILL` WAL crash recovery (`50/50`
events), `SIGHUP`/HTTP schema reload under load, and ClickHouse `23.8`/`25.3`/`26.11` verification.
Verified with `0` build warnings across `9` projects, `867/867` style/vocab/arch checks, `0` leaked
Docker containers, and `NO_ARCHY` / Stryker skipped per plan. See the
[A10 verification ledger](packages/a10-api-and-combinatorial-e2e-suites-verification.md).

### A11: adversarial breaker suites & real production engine hardening

[Package A11](packages/a11-adversarial-breaker-suites-and-hardening.md) is locally qualified on Linux `x86_64`
(`feat/correctness-and-safety-a11-adversarial-breaker-suites`): adds `+100` genuinely adversarial breaker,
NativeAOT chaos, and unit hardening tests (`+79` in `Nealytics.Engine.Tests.Api`, `+5` in
`Nealytics.Engine.Tests.EndToEnd`, `+16` in `Nealytics.Engine.Tests.Unit`, bringing repository `.NET`
coverage to **`9,214`** test cases) that reproduced live and drove surgical hardening of **10 real
production bugs** in `src/Nealytics.Engine/`: `ClickHouseFault` misclassifying ASP.NET Core
`BadHttpRequestException` as ClickHouse storage outages and evicting healthy connection pools; non-finite
`NaN`/`Infinity`/`-Infinity` float measures poisoning ClickHouse `Float64` aggregates; unhandled
`InvalidDataException` (`500`) on corrupt compressed streams (fixed via `GuardedRequestDecompression`);
decompression bombs bypassing `MaxRequestBodyBytes` across 7 endpoints; `/track` and `/beacon` misreporting
`400` malformed chunked framing as `413`; duplicate JSON key smuggling (`AllowDuplicateProperties = false`);
trailing-garbage smuggling on `TrackRequestReader`; concurrent `QuarantineReplayer` TOCTOU double-replay
race (fixed via atomic `_activeReplays` claiming returning `409 quarantine_busy`); and NUL/non-whitespace
control-character injection in identifiers. Verified with `0` build/`PublishAot=true` warnings,
`4,742/4,742` Unit (incl. style/vocab/arch), `3,263/3,263` ClickHouse, `539/539` API, `185/185` E2E,
`87.70%` targeted Stryker.NET mutation score across 6 hardened core files (`236` mutants), `0` leaked
Docker containers, and `NO_ARCHY`. See the
[A11 verification ledger](packages/a11-adversarial-breaker-suites-and-hardening-verification.md).

### A12: Tier-1 multi-tenant isolation, differential rollup oracle, streaming connector & OS fault chaos

[Package A12](packages/a12-tier1-isolation-oracle-and-chaos.md) is locally qualified on Linux `x86_64`
(`feat/correctness-and-safety-a12-tier1-isolation-oracle-and-chaos`): adds `+32` zero-comment Tier-1
adversarial/oracle/chaos/property tests (`+17` in `Nealytics.Engine.Tests.Api`, `+4` in
`Nealytics.Engine.Tests.EndToEnd`, `+11` in `Nealytics.Engine.Tests.Unit`, bringing repository `.NET`
coverage to **`9,246`** test cases) that reproduced live and drove fixes for **6 additional real
production bugs**: duplicate JWT scope claims (`project_id`/`tenant_id`/`tenant_set`) returning `200`
instead of `403` (`ReadClaims.TryGetSingleClaim` + `ProjectScopeMiddleware`); admin `/explain` routes
cached by `AnalyticsQueryGovernanceMiddleware`; NativeAOT Linux Kafka crashes (`libdl` resolver,
`Confluent.Kafka` trimmer root, and embedded `librdkafka.so` `DllImportResolver` in
`KafkaConnectorRegistration` + `Nealytics.Engine.csproj`); Kafka tombstone (`null` value) crashing the
host under `PoisonPolicy = "quarantine"` (`QuarantineEntry.Validate`); and `PostgresCdcWorker`
`AllowDuplicateProperties = false`, plus transitive `Microsoft.Bcl.Cryptography` `10.0.16` CVE pin.
Verified with `0` build/`PublishAot=true` warnings, `4,753/4,753` Unit, `3,263/3,263` ClickHouse,
`556/556` API, `189/189` E2E (including real Kafka `4.1.1` poison-pill/tombstone/restart, PG17 logical
CDC schema-drift/LSN-resume, WAL backlog cap `503` + drain, and real Docker `seccomp` `deny-io-uring.json`
fallback/fail-fast), `90.06%` targeted Stryker.NET mutation score (`169` mutants), `0` leaked containers,
and `NO_ARCHY`. See the
[A12 verification ledger](packages/a12-tier1-isolation-oracle-and-chaos-verification.md).

### D16: v3.0.0 global release readiness

[Package D16](packages/d16-v3-release-readiness.md) is locally qualified on Linux `x86_64`
(`feat/developer-operator-tools-d16-v3-release-readiness`): completes the release-engineering gates
for `v3.0.0` by wiring `Nealytics.ClickHouse.Tests`, `Nealytics.Engine.Tests.Api`,
`Nealytics.Engine.Tests.EndToEnd`, and static `liburing`/`libnealytics_wal.so` builds into
`.github/workflows/ci.yml`, `.github/workflows/release.yml` (both `linux-x64` and `linux-arm64`
plus `SHA256SUMS.txt`), and `scripts/smoke-test.sh`; stamping `<Version>3.0.0</Version>` and
domain-agnostic `Nealytics.ClickHouse` package metadata; authoring `CHANGELOG.md` (with
`v2 -> v3` strict hardening migration notes) and updating `README.md`; and fixing
`scripts/run-integration-tests.sh` (`NEALYTICS_TEST_CLICKHOUSE_HTTP_PORT`),
`AnalyticsOutputFormatIntegrationTests` (shared-table drop guard compliance), and
`ParquetImportIntegrationTests` (culture-invariant fallback timestamps). Verified with `0` build
warnings across all `9` projects, `4,753/4,753` Unit (incl. `EngineSourceStyleTests` and
`DomainVocabularyTests`), `3,263/3,263` ClickHouse, `556/556` API, `407/407` isolated live
ClickHouse/S3/Parquet Integration, `61/61` Bench.Tests, a live production `Dockerfile` build and
container smoke check (`254MB` image, `49MB` NativeAOT binary, `HEALTHCHECK` exit `0`, ClickHouse
commit, and adversarial `400` rejections), `0` leaked Docker containers, and `NO_ARCHY`
(`linux-arm64` host unrun; `Tests.EndToEnd` `189/189` inherited from `A12` with unchanged C# engine
source). See the [D16 verification ledger](packages/d16-v3-release-readiness-verification.md).

### A13: pre-release full-surface audit, `ArrayPool` double-return fix & closure

[Package A13](packages/a13-arraypool-and-surface-closure.md) is locally qualified on Linux `x86_64`
(`feat/correctness-and-safety-a13-arraypool-and-surface-closure`): caught and fixed a live
concurrent `ArrayPool<byte>.Shared` double-return data-corruption bug in
`ClickHouseCompressedFrame.ReadFrameAsync` (`uncompressedSize == 0` returning `outputBuffer`
without clearing ownership before `finally`), hardened `ClickHouseWireReader`/`ClickHouseWireWriter`
and `TelemetryColumnBuffers` against double-`Dispose`, guarded `JwksKeyCache.RequestRefresh`
against post-`Dispose` `ObjectDisposedException`, added concurrent `ArrayPool` aliasing and unit
surface-closure tests, and closed live Integration coverage for the final 2 of 54 HTTP endpoints
(`/api/v1/analytics/reports/{name}/explain` and `/api/v1/telemetry/sources/kafka/{name}/health`).
Verified with native C WAL `native/test.sh` (ASAN + UBSAN, `100.00%` lines/branches/calls on
`nea_wal.c`), `0` build warnings across `9` projects, `5 × 3,265 = 16,325` consecutive
`ClickHouse.Tests` passes, `4,756/4,756` Unit, `556/556` API (`54/54` endpoints), `189/189` E2E,
`408/408` live isolated Integration (`407/408` full run + `25/25` `AnalyticsPlanningIntegrationTests`
re-run), `61/61` Bench.Tests, Stryker.NET (`67.68%` on modified ClickHouse files; `46.62%` unit-only
on Engine files), clean `merge-tree` against `origin/main`, `0` leaked containers, and `NO_ARCHY`.
See the [A13 verification ledger](packages/a13-arraypool-and-surface-closure-verification.md).
