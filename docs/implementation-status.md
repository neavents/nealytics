# Implementation evidence

Wave 3 columnar formats, archive compression, and multi-format output (`E11`, `E12`, `E13`) are locally qualified on Linux `x86_64` on `feat/integrations`: Release `-p:TreatWarningsAsErrors=true` build passes with `0` warnings/`0` errors, `24/24` native checks pass, post-hardening full unit suite passes `4,428/4,428` (`29,629/38,462` L `77.03%`, `10,374/13,280` B `78.11%` whole-engine Cobertura), ClickHouse `25.3` integration suites (`91/91` E11 output + `16/16` E12/E13 compressed & Parquet imports) pass, and Wave 3 diff-mode Stryker (`stryker-config.wave3-formats.json --since` `487daae9`) killed `1,734` of `2,585` tested diff mutants prior to follow-on `CS0165` pre-init and paranoid boundary hardening. See [E11 ledger](packages/e11-analytics-output-formats-verification.md), [E12 ledger](packages/e12-parquet-import-verification.md), and [E13 ledger](packages/e13-compressed-object-import-verification.md).

E12 Parquet import & checkpointed object-store Parquet (`POST /api/v1/telemetry/import/parquet`, `?onError=quarantine` + `QuarantineReplayer` `"parquet"` support, `?referenceTable=` C11 upserts, and row-group checkpointed S3/GCS/HTTP `Format: "parquet"` range imports) is locally qualified on Linux `x86_64` on `feat/integrations-e12-parquet-import`: Release `-p:TreatWarningsAsErrors=true` build passes with 0 warnings/errors, `24/24` native checks pass, `4,420/4,420` unit checks pass (`29,181/38,069` L `76.65%`, `10,113/13,052` B `77.48%` whole-engine Cobertura), and `16/16` real ClickHouse `25.3` integration checks pass (including ClickHouse C++ `FORMAT Parquet` roundtrip into `nealytics_core.global_events`). See [E12 ledger](packages/e12-parquet-import-verification.md).

E11 streaming multi-format analytics output (`?format=json|ndjson|csv|parquet`, `Accept` negotiation,
format-isolated `AnalyticsResultCache`, and zero-reflection Apache Parquet v1 + Snappy/Gzip/Zstd
codec via `ZstdSharp.Port` `0.7.3`) is locally qualified on Linux `x86_64` on
`feat/integrations-e11-analytics-output-formats`: Release `-p:TreatWarningsAsErrors=true` build
passes with 0 warnings/errors, `24/24` native checks pass, `4,406/4,406` unit checks pass
(`28,562/37,203` L `76.77%`, `9,791/12,592` B `77.75%` whole-engine Cobertura), and `91/91` real
ClickHouse `25.3` integration checks pass (including feeding Nealytics `?format=parquet` directly
into ClickHouse `INSERT INTO ... FORMAT Parquet`). See
[E11 ledger](packages/e11-analytics-output-formats-verification.md).

Wave 2 declarative analytics (`C9` compound segments, sketches & period comparisons; `C10` behavioral
actor cohorts; `C11` declarative reference lookup tables & `PUT /api/v1/telemetry/references/{table}`
+ CSV/NDJSON bindings) is locally qualified on Linux `x86_64` on `feat/analytics-customization`:
Release `-p:TreatWarningsAsErrors=true` build passes with 0 warnings/errors, `24/24` native checks
pass, `4,374/4,374` unit checks pass (`27,164/35,490` L `76.53%`, `9,147/11,543` B `79.24%`
whole-engine Cobertura; `100.00%` L on `UpsertReferenceTableEndpoint`, `ReferenceTablePayload`,
`ReferenceLookupSql`, `QueryColumns`, `CohortClauseSql`, `ActorCohortRegistry`, `FilterParser`,
and `ScopeClause`), real ClickHouse `25.3` integration suites (`12/12` C11/import/reload/rich/cohort
and `5/5` post-hardening) pass, and Wave 2 diff-mode Stryker (`--since` `bd1ad71` on
`stryker-config.wave2-analytics.json`) scored `629/985` prior to follow-on `CS0165` elimination and
paranoid unit hardening. See [C9 ledger](packages/c9-rich-expressions-and-sketches-verification.md),
[C10 ledger](packages/c10-behavioral-cohorts-verification.md), and
[C11 ledger](packages/c11-reference-tables-verification.md).

D9 atomic live configuration reload (`POST /api/v1/telemetry/admin/reload`, `SIGHUP`, `ConfigRevision`,
additive ClickHouse schema reconciliation) is locally qualified on Linux `x86_64` on
`feat/developer-operator-tools-d9-live-config-reload`: Release `-p:TreatWarningsAsErrors=true` build
passes with 0 warnings/errors, `24/24` native checks pass, `4,334/4,334` unit checks pass
(`100.00%` L & B across `ProjectCatalog.cs`, `AnalyticsResultCache.cs`, `JournaledTelemetryBatchWriter.cs`,
`CsvSourceMappings.cs`, `NdjsonSourceMappings.cs`, `ConfigurationValidationRunner.cs`,
`ReloadConfigurationEndpoint.cs`, `ReloadConfigurationModels.cs`, `ProjectScopeMiddleware.cs`;
`100.00%` L / `99.60%` B on `ReloadCompatibilityGuard.cs`; `96.65%` L / `94.44%` B on
`ConfigurationReloadCoordinator.cs`; whole-engine Unit `23,041/30,766` L `74.89%`, `7,887/9,982` B `79.01%`),
and `112/112` real ClickHouse `25.3` integration checks (`LiveReloadIntegrationTests`,
`NamedMetricIntegrationTests`, `AnalyticsPlanningIntegrationTests`) pass. Wave 1 diff-mode Stryker
(`--since` `dd14ac3`) scores `470/489` (`96.11%`) on `stryker-config.reload.json`, `291/341` (`85.34%`) on
`stryker-config.quarantine.json` (plus follow-on `CS0165` elimination and test hardening), and preliminary
`321/505` (`63.56%`) / `74/130` (`56.92%`) on `query-governance` / `config-validation` prior to filter
broadening (`4,334/4,334` Release Unit & `24/24` Native pass). See
[D9 ledger](packages/d9-live-config-reload-verification.md) and [5-wave roadmap](v3-gap-closure-plan.md).

D8 durable ingestion quarantine and scoped replay (`/api/v1/telemetry/quarantine`, `?onError=quarantine`,
`Kafka:PoisonPolicy = "quarantine"`) are locally qualified on Linux `x86_64` on
`feat/developer-operator-tools-d8-ingestion-quarantine`: Release `-p:TreatWarningsAsErrors=true` build
passes with 0 warnings/errors, `24/24` native checks pass, `4,313/4,313` unit checks pass
(`100.00%` line & branch Cobertura coverage across `QuarantineEndpoint.cs`, `QuarantineEntry.cs`,
`QuarantineJournal.cs`, `QuarantineStore.cs`, `CsvImporter.cs`, `ImportCsvEndpoint.cs`,
`NdjsonImporter.cs`, `NdjsonRecordReader.cs`, `ImportNdjsonEndpoint.cs`, `KafkaConnector.cs`,
`KafkaConnectorSettings.cs`, `KafkaRecordParser.cs`, `TelemetryEngineOptions.cs`, and
`ConfigurationValidationRunner.cs`, with `98.86%` L / `96.30%` B on `QuarantineReplayer.cs`;
whole-engine Unit `22,218/29,878` L `74.36%`, `7,551/9,624` B `78.46%`), and `12/12` real ClickHouse `25.3`
+ Apache Kafka `4.1.1` integration checks (`QuarantineIntegrationTests`, `KafkaConnectorIntegrationTests`,
`NdjsonImportIntegrationTests`, `CsvImportIntegrationTests`) pass. See
[D8 ledger](packages/d8-ingestion-quarantine-verification.md) and [5-wave roadmap](v3-gap-closure-plan.md).
Diff-mode Stryker (`--since:dd14ac3`) is scheduled at Wave 1 milestone completion after `D9`; benchmarks
remain stopped and `main` untouched.

A9 per-tenant read quotas, ClickHouse read-pool scan budgets, and tenant-isolated result caching are
locally qualified on Linux `x86_64` on `feat/correctness-and-safety-a9-query-quotas-and-cache`:
Release `-warnaserror` build passes cleanly, `24` native checks pass, `4,296` unit checks pass
(`100.00%` line & branch Cobertura coverage on `TenantQueryGate.cs`, `AnalyticsResultCache.cs`,
`AnalyticsQueryGovernanceMiddleware.cs`, `ClickHouseQueryBudgetFault.cs`, `TelemetryEngineOptions.cs`,
and `ConfigurationValidationRunner.cs`), and `99/99` real ClickHouse `25.3` integration checks
(`QueryGovernanceIntegrationTests`, `ClickHouseWorkloadCapacityTests`, `NamedMetricIntegrationTests`)
pass. See [A9 ledger](packages/a9-query-quotas-and-cache-verification.md) and
[5-wave roadmap](v3-gap-closure-plan.md). Stryker runs are batched at Wave 1 completion; benchmarks
remain stopped and `main` untouched.

E10 object-store CSV import framing (`Format: "csv"` across S3, HTTP, and GCS sources) is locally
qualified on Linux `x86_64` on `feat/integrations-e10-object-csv-import`: Release `-warnaserror`
build passes cleanly, `24` native checks pass, `4,281` unit checks pass, `100.00%` line Cobertura
coverage across all 18 changed files (`100.00%` branches on all E10 logic; `20,162/27,650` L,
`6,865/8,828` B whole-engine Unit), and `28/28` real ClickHouse `25.3` + MinIO S3 + HTTP + GCS
integration checks pass (including CSV-only hosts across restart). See
[E10 ledger](packages/e10-object-csv-import-verification.md) and
[work packages](work-packages.md). Stryker is deferred per owner instruction; `linux-arm64`, remote
CI, live Google-service GCS, and `archy` CLI remain unrun/unavailable; measurements remain stopped
and `main` untouched.

E9 durable checkpointed CSV import jobs (`Content-Type: text/csv` on `/api/v1/telemetry/import/jobs`)
are locally qualified on Linux `x86_64` on `feat/integrations-e9-csv-import-jobs`: `24` native checks,
`4,275` unit checks, `100.00%` line/branch Cobertura coverage across all 11 changed maintained files
(`20,151/27,551` L, `6,811/8,774` B whole-engine Native+Unit), and `8/8` real ClickHouse
`ImportJobIntegrationTests` pass. See [E9 ledger](packages/e9-csv-import-jobs-verification.md) and
[import jobs guide](import-jobs.md). Stryker is deferred per owner instruction; `linux-arm64`, remote
CI, and `archy` CLI remain unrun/unavailable; measurements remain stopped and `main` untouched.

D7 pre-deployment configuration validation (`--validate-config`) is locally qualified on Linux
`x86_64` on `feat/developer-operator-tools-d7-config-validation-cli`: `24` native checks, `4,266`
unit checks, and `100.00%` line/branch Cobertura coverage on `ConfigurationValidationResponse.cs`,
`ConfigurationValidationRunner.cs`, and `GlobalTelemetryPayload.cs` (`19,969/27,364` L,
`6,698/8,662` B whole-engine Native+Unit) pass. See
[D7 ledger](packages/d7-config-validation-cli-verification.md). Stryker is deferred per owner
instruction; `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable; measurements remain
stopped and `main` untouched.

D6 operator-controlled Kafka poison offset fence (`Kafka:PoisonSkipPartition` + `PoisonSkipOffset`)
is locally qualified on Linux `x86_64` on `feat/developer-operator-tools-d6-kafka-poison-fence`:
`24` native checks, `4,247` unit checks, `100.00%` Cobertura on `KafkaPoisonFence.cs`,
`KafkaConnector.cs`, and `KafkaConnectorOptions.cs` (`19,703/27,078` L, `6,638/8,600` B whole-engine
Native+Unit), and `5/5` real Apache Kafka `4.1.1` + ClickHouse `25.3`
`KafkaConnectorIntegrationTests` pass. See [D6 ledger](packages/d6-kafka-poison-fence-verification.md)
and [Kafka guide](kafka-connector.md). Stryker is deferred per owner instruction; `linux-arm64`,
remote CI, and `archy` CLI remain unrun/unavailable; measurements remain stopped and `main` untouched.

D5 explicit terminal import-job retention (`DELETE /api/v1/telemetry/import/jobs/{jobId:guid}`) is
locally qualified on Linux `x86_64` on `feat/developer-operator-tools-d5-import-job-retention`:
`24` native checks, `4,240` unit checks, `100.00%` changed-file Cobertura lines/branches
(`19,667/27,042` lines, `6,614/8,576` branches whole-engine Native+Unit), `100.00%` Stryker (`jobs`
`639/639` with zero `CS0165` rollbacks), and `6/6` real ClickHouse `ImportJobIntegrationTests`
pass. See [D5 ledger](packages/d5-import-job-retention-verification.md) and
[import jobs guide](import-jobs.md). `linux-arm64` host checks, remote CI, and `archy` CLI remain
unrun/unavailable; measurements remain stopped and `main` untouched.

D4 explicit uncertain import-job reconciliation (`POST /api/v1/telemetry/import/jobs/{jobId:guid}/reconcile`)
is locally qualified on Linux `x86_64` on `feat/developer-operator-tools-d4-import-job-reconciliation`:
`24` native checks, `4,228` unit checks, `100.00%` changed-file Cobertura lines/branches (`19,626/27,001`
lines, `6,592/8,554` branches whole-engine Native+Unit), `100.00%` Stryker (`jobs` `599/599`,
`http-import` `499/499` with zero `CS0165` rollbacks), and `5/5` real ClickHouse
`ImportJobIntegrationTests` pass. See [D4 ledger](packages/d4-import-job-reconciliation-verification.md)
and [import jobs guide](import-jobs.md). `linux-arm64` host checks, remote CI, and `archy` CLI
remain unrun/unavailable; measurements remain stopped and `main` untouched.

Full Linux `x86_64` integration (`359/359` excluding `PerformanceMeasurement`) and all 11
published `amd64` container/native connector qualifications (`ndjson`, `ndjson --mapped`,
`ndjson --jobs`, `csv`, `s3`, `s3 --mapped`, `http-import`, `http-import --mapped`, `gcs`,
`gcs --mapped`, `native/test_artifact.py` with `io_uring` + `custom`) pass on
`feat/developer-operator-tools` alongside D3. See
[x86_64 connector ledger](packages/x64-connector-qualification.md). Live Google-service GCS,
`linux-arm64` host checks, remote CI, and `archy` CLI remain unrun/unavailable; measurements
remain stopped and `main` untouched.

D3 project-scoped Kafka source health (alongside the `io_uring`/WAL overhaul and v3 endpoint/mapping
cleanups) is locally qualified on Linux `x86_64` at `e26a7f0` on
`feat/developer-operator-tools-d3-kafka-source-health` and merged into `feat/developer-operator-tools`.
`24` native checks, `4,209` unit cases, `40` real ClickHouse/Kafka 4.1.1 integration cases, `100%`
changed-file Cobertura lines/branches (`23,569/32,276` lines, `6,569/8,531` branches whole-engine
Native+Unit), all five Stryker mutation suites (`kafka` `277/277`, `mapping` `230/230`, `jobs` `525/525`,
`directory` `117/117`, `http-import` `499/499` at `100.00%` with zero `CS0165` rollbacks), and published
`amd64` container checks (`qualify-kafka.py` canonical/mapped + 13 `qualify-kafka-security.py` scenarios)
pass. See [D3 ledger](packages/d3-kafka-source-health-verification.md) and [Kafka guide](kafka-connector.md).
`linux-arm64` native/container checks and `archy` CLI remain unrun/unavailable; measurements remain stopped
and `main` untouched.

E8 real Kafka security is locally qualified: TLS plus PLAIN/SCRAM-SHA-256/SCRAM-SHA-512 over TLS,
explicit trust/hostname/password rejection and encrypted offset/crash/poison behavior. All 4,233
units, 348 real-dependency integrations, 185 Kafka mutants and thirteen published actual ARM64
scenarios pass, with a zero-warning/error build. E8 changes qualification tooling and evidence;
engine/native/packaging trees remain unchanged. Whole maintained coverage stays 15,185/15,707
lines and 6,179/6,553 branches, with inherited 522-line/374-branch gaps. See the
[E8 ledger](packages/e8-kafka-security-verification.md) and [Kafka guide](kafka-connector.md).
Remote/x64 remain owner-deferred, Archy unavailable, measurements stopped and main untouched.

D2 import-job discovery is locally qualified at production e44d9d1. Existing pinned server keys
can list only their own project through bounded UUID keyset pages; immutable public receipts,
fault fencing and restart uncertainty are preserved without provider calls or persistent-format
changes. All 4,233 unit cases and 323 real-dependency integrations pass, with complete changed
coverage (52 executable lines/34 branch outcomes), 123 killed mutants, canonical/mapped actual
ARM64 published NDJSON/job checks and a zero-warning/error build. See the
[D2 ledger](packages/d2-import-job-discovery-verification.md) and [job guide](import-jobs.md).
Remote CI/actual x64 remain owner-deferred; broader D/E and hosted F scopes remain open.

E7 generation-pinned GCS NDJSON imports are locally qualified at production ced3b09. Named,
project-pinned sources use explicit HMAC interoperability credentials, private keyed descriptors
and conditional generation/metageneration ranges through existing durable checkpoints. All 4,182
full unit cases, 323 real-dependency integration cases and eleven actual ARM64 published connector
checks pass. Same-source coverage reaches all 557 changed executable lines and 357 branch outcomes;
GCS/shared mutation kills all 567 executable mutants and preserved S3/shared mutation kills all 519.
The build has zero warnings/errors. Remote CI/actual x64 are owner-deferred; live Google-service
verification remains unrun. See the [adapter ledger](packages/e7-gcs-import-adapter-verification.md),
[operator guide](gcs-import.md) and [remaining integration groups](integration-delivery-status.md).
Category E remains open; main and stopped measurements remain untouched.

E6 named HTTP object import is implemented on feat/integrations-e6-http-import at 118da51.
Local qualification passes 3,933 unit cases, all 319 real-dependency integration cases and all nine
published actual ARM64 connector checks. Same-source coverage covers all 517 changed executable
lines and 303 branch outcomes. HTTP/S3 mutation detects all executable mutants. Actual x64 and remote CI are deferred by the
owner on 2026-11-06 because GitHub access could not be restored.
See the [E6 ledger](packages/e6-http-import-verification.md) and [operator guide](http-import.md).
Local implementation is qualified; deferred platform checks and category E remain open.
Main remains untouched and measurements remain stopped.

E5 headered CSV upload is implemented and functionally qualified. CSV-only or shared import hosts
support literal column mappings, strict UTF-8, quoted multiline fields and bounded accepted-prefix
receipts through existing policy/sanitization/WAL contracts. The milestone passes 3,723 local unit
cases, 315 integration cases, 329/329 changed executable lines and 176/176 branch outcomes.
CSV/shared-mapping mutation kills all 384 executable mutants; the separate shared NDJSON/startup
gate kills all 154. Actual Linux x64/ARM64 checks pass all 14 connector summaries with io_uring/custom.
See the [E5 ledger](packages/e5-csv-import-verification.md), [operator guide](csv-import.md) and
[remaining integration groups](integration-delivery-status.md). CSV checkpoints, S3 CSV and further
formats/adapters/sinks remain separate. Main stays untouched and measurements stay stopped.

E4 checkpointed S3 object import is implemented and functionally qualified. Optional named,
project-pinned sources use signed conditional ranges, version/ETag fencing and bounded NDJSON
framing through D1's persisted receipts. The milestone passes 3,589 unit and 313 real-dependency
integration cases, 527/527 changed executable lines, 375/375 branch outcomes and 518/518 killed
executable mutants. All 12 canonical/mapped Kafka, NDJSON and S3 published checks pass on actual
Linux x64/ARM64 with io_uring/custom. See the [E4 ledger](packages/e4-s3-import-verification.md),
[operator guide](s3-import.md) and [remaining integration groups](integration-delivery-status.md).
This completes the bounded S3 adapter, not category E or the remaining roadmap. Main stays
untouched, benchmarks stay stopped and hosted F remains outside current implementation scope.

D1 durable NDJSON import checkpoints are implemented and functionally qualified on
`feat/developer-operator-tools-d1-import-checkpoints`. Confirmed latest-chunk retries preserve
their receipt across restart; uncertain processing markers require reconciliation. The milestone
passes 3,372 local unit cases, 309 real-ClickHouse CI cases, 485/485 changed executable lines,
258/258 branch outcomes and 414/414 detected executable mutants. Published actual Linux x64/ARM64
checks pass with io_uring/custom. See the [D1 ledger](packages/d1-import-checkpoints-verification.md)
and [operator guide](import-jobs.md). This does not finish category D or the remaining roadmap.
The older package entries below describe their own qualified snapshots. Main stays untouched,
benchmarks stay stopped, and hosted F remains outside current implementation scope.

E3 declarative source mapping is implemented and functionally qualified. Kafka and pinned-project
NDJSON share bounded nested-field bindings, defaults and scalar conversion, followed by existing
authorization, schema validation and durable delivery. The milestone has 3,210 passing unit cases,
305 passing integration cases, 191/191 changed executable lines, 150/150 branch outcomes and
232/232 killed executable mutants. Published actual Linux x64/ARM64 checks pass with io_uring/custom
for canonical and mapped inputs. See the [E3 evidence ledger](packages/e3-source-mapping-verification.md)
and [configuration guide](source-mapping.md). Durable jobs, further sources/formats, sinks, expanded
Kafka support and hosted F remain separate packages. Benchmarks remain stopped; main is untouched.

E2 NDJSON import is implemented and functionally qualified. It adds an optional streamed,
project-pinned file route with durable accepted-prefix receipts and bounded pooled framing.
The milestone has 3,111 passing unit and 301 passing integration cases, 202/202 changed executable
lines, 112/112 branch outcomes and 149/149 killed executable mutants. Published actual Linux
x64/ARM64 checks pass with io_uring/custom ingestion, including Kafka regression. See the
[E2 evidence ledger](packages/e2-ndjson-verification.md) and [operator guide](ndjson-import.md).
E1 and E2 are delivered on integration feature branches. Further adapters are separate selections;
D and hosted F remain unstarted. Benchmarks remain stopped and main remains untouched.

E1 Kafka is implemented and functionally qualified on its feature branch. It adds one opt-in,
project-pinned Kafka source with manual offsets after durable handoff and explicit at-least-once
replay semantics. The milestone has 2,988 passing unit and 299 passing integration cases,
226/226 changed executable lines, 124/124 branch outcomes and 179/179 killed executable mutants.
Published actual Linux x64/ARM64 checks pass with io_uring/custom ingestion. See the
[E1 evidence ledger](packages/e1-kafka-verification.md) and [operator guide](kafka-connector.md).
This E3 record is historical. D1 and later E deliveries are recorded above; hosted F remains outside scope. Benchmarks
remain stopped and main remains untouched.

Category C's selected C1–C8 contract is implemented and functionally qualified. All C4–C8
managed/storage mutation gates pass at 100%. See the
[category ledger](packages/c-verification.md) and [operator guide](analytics-customization.md).
The final milestone has a warning-free build, 2,874 passing unit cases, 297 passing integration
cases and full coverage of changed maintained lines/recorded branch outcomes. The fresh packaged
Linux ARM64 executable passed C1–C8 functional checks using io_uring and custom ingestion.
The qualified work is integrated on `feat/analytics-customization`; main remains untouched.
The A/B counts below describe their historical qualified snapshot.

Objective: complete correctness/resource safety and ingestion performance, including native Linux
io_uring and custom ingestion, with existing callers unchanged. Main remains untouched.

Current functional source: e3d2599. The agreed A/B functional milestone is complete. The owner stopped all benchmarking and performance
measurement on 2026-10-30; those acceptance requirements and automatic default enablement are
deferred. Current tests and limits are recorded in the [functional qualification](a-b-functional-qualification.md).

| Requirement | Current status | Evidence / boundary |
| --- | --- | --- |
| A1 measurement baseline | Deferred by owner | Historical reports retained; no measurements are run or used for current performance claims |
| A2 compatibility and durability | Functional checks passed | Existing routes, credentials, compression/body limits, durable ACK, partial beacon and disconnect cases; four-mode published restart recovery |
| A3/A3b bounded WAL admission and encoding | Scoped checks passed | Pending bytes/records, flush groups and encoding ownership; full suites and existing 100% mutation gates |
| A4 streaming recovery | Scoped checks passed | Bounded reader/batch ownership, malformed/torn records and restart checks |
| A5 persisted rollup readiness | Scoped checks passed | Persisted readiness, storage identity fencing, raw fallback and real-server failure tests |
| A6 replay delivery | Scoped checks passed | Immutable manifests, stable membership/schema/source/time, explicit deduplication and expiry bounds; unit and real-server mutation scopes pass |
| A7/A7b/A7c capacity and ownership | Scoped checks passed | Separate workload pools, admission/channel/batch/backlog bounds; shutdown/failure cleanup; 100% pool and delivery/admission mutation gates |
| A8 startup segments and metadata | Scoped and actual-platform checks passed | Exclusive directory ownership, immutable recovery generations, durable publication, EINTR/error and descriptor ownership checks; 100% directory mutation gate |
| B1 managed WAL I/O boundary | Scoped checks passed | Shared framing/accounting and explicit durable barriers, failure propagation and physical-file tests |
| B2/B3 native backend/integration | Scoped and actual-platform checks passed | Packaged io_uring bridge, explicit operator selection/fallback and existing producer contract; actual x64/ARM64 qualification passed |
| B4 bounded beacon groups | Scoped checks passed | Valid-prefix/rejection parity, durable grouping and explicit record/byte bounds |
| B5 custom ingestion | Scoped checks passed | Direct bounded body reading and durable dispatch under unchanged HTTP contracts; current source fragments match passing B5 mutation scope |
| B6 combined functional qualification | Functional qualification passed; measurement/enablement deferred | Four-mode published crash/restart, full functional suites and same-source coverage; defaults remain managed |
| Build / unit / integration / artifact | Passed | Warning-free build, 2,110 portable units, 185 applicable pinned-server integrations, four crash/restart combinations; general CI at e3d2599 passed |
| Changed maintained-code coverage | Combined local and actual-platform gates passed | Directory and pool files now have complete line/branch coverage; three Linux-only files are covered by the passing actual native gate |
| Mutation | Scoped checks passed | Delivery/admission, pool, database delivery, directory and custom-ingestion configurations retain 100% thresholds and zero survivors/uncovered mutants |
| Architecture/style/domain guards | Passed; Archy unavailable | Executable guards pass; Archy lacks configured layer rules and an initialized workspace |

The agreed A8 scope is startup sealing and metadata ownership. Live rotation, online rebuild
orchestration and new product/integration/hosting capabilities remain separate future work.
Repository-wide inherited coverage gaps are reported, not described as 100% coverage.

## Historical checkpoints

The source-specific records below are retained for traceability. Their open findings and test
counts describe those older snapshots; the current qualification above supersedes their status.
Historical timing is quarantined by the owner's measurement stop.

Baseline snapshot: engine f1cfe3e0c4e69bbbafc6096c02659a68986d0836; planning commit 90babda.
Environment: macOS ARM64, .NET SDK 10.0.103; Docker provides a Linux ARM64 environment.
An isolated ClickHouse 25.3 container is used rather than touching existing developer services.

Known baseline observations:

- Unit tests passed with coverage collection. Overall collector totals are 9,347/17,363 lines and
  2,340/4,058 branches; these are not a claim about maintained-code-only or combined coverage.
- Integration restore reports vulnerable transitive SSH.NET 2025.1.0 dependencies. Resolve the
  dependency in the verification foundation. A2 now pins patched SSH.NET 2026.0.0 in the test
  project; restore no longer reports those advisories. No audit suppression was added.
- Archy deterministic checks are unavailable because configured layer rules are absent; the
  existing executable architecture/source guards remain required.

A1 evidence recorded 2026-10-29:

- The unchanged real-ClickHouse suite passed 144 cases with zero skips on ClickHouse 25.3.14.14.
- Measurement helper tests passed 61 cases. The four maintained measurement classes reached
  100% collector line and branch coverage. This does not certify the surrounding harness.
- Four additional integration cases passed against real Kestrel and ClickHouse: track and beacon,
  each at fixed-arrival and worker-driven load. They assert exact stored counts, manifest values,
  visibility observations, report output and a successful exit code.
- The helper mutation run detected all 116 executable mutants: 115 assertion failures and one
  timeout. Removing the histogram scan's index increment causes a nonterminating scan when its
  first bucket cannot satisfy the requested rank; the timeout is expected detection of that defect.
  Stryker also reported 51 compile-error mutants and 609 filtered/structural ignored mutants.
  Program.cs is outside this helper mutation scope and remains to be qualified.
- An initial 30-second, 100-request/second track check accepted and stored 3,000 events without
  errors. It was a local functional measurement before final instrumentation, not a performance
  comparison or final reference result. Repeat both modes at the committed revision for B6.

A2 contract fixtures now cover credential precedence, durable track acknowledgment, rejected
beacon elements, malformed streamed tails, accepted prefixes after disconnect and incomplete
track bodies. These run through real Kestrel with the database consumer disabled so the durable
WAL and broker can be asserted directly. Feature branches now trigger CI build, tests and helper
mutation checks; no image is published from a feature branch. Remote CI has not been run yet.

B1 now isolates append, durable flush, truncation and disposal behind an internal file boundary.
Gated tests establish no acknowledgment before the durability barrier and propagation of write,
flush and truncation failures. An instrumented FileStream verifies that the managed barrier waits
for buffered writes and requests a disk flush. Physical-file tests verify byte framing, reopening,
truncation and appending without gaps. Native I/O is not implemented by this extraction.
The warning-free build, all 1,327 unit cases and six real-ClickHouse/HTTP recovery and benchmark
cases passed after extraction, with zero skips. The full integration and published-artifact
qualification will also be repeated after the remaining A/B changes.

A3 component evidence:

- Pending records and framed bytes are reserved before renting a pending buffer. A bounded
  serializer scratch buffer is shared, and each flush group has explicit record/byte limits.
- Write, flush and truncation failures stop admission and fault queued work. Cancellation before
  queueing releases reservations; queued appends await durability. Shutdown and allocation-failure
  fixtures verify exact buffer return and no stranded reservations.
- One hundred focused cases passed, followed by all 1,401 unit cases with zero skips. The collector
  reports 100% line and branch coverage for the changed append/accounting/lifecycle code and new
  WAL helpers. The unchanged recovery reader still has inherited branch gaps. Repository-wide
  unit totals, including generated code, are 9,655/17,636 lines and 2,416/4,124 branches.
- The complete-level mutation run covers the changed WAL files and helpers with thresholds at
  100%. The final run detected all 228 executable mutants: 174 assertion kills, 54 timeout
  detections and zero survivors. The first broad run
  was interrupted after repeated HTTP-host initialization made mutation sessions expensive.
  The rerun selects the six WAL fixture classes while keeping the same mutated files and
  thresholds. Real-HTTP contracts continue to run in the full unit/integration qualification.

Final A3 follow-up checks: a warning-free solution build, 1,433 unit cases and all 148 integration
cases against ClickHouse 25.3.14.14 passed with zero skips. Changed maintained shared-WAL code
has 100% collector line and branch coverage. Raw whole-unit collector totals, including generated
source, are 9,678/17,659 lines and 2,416/4,124 branches; these are not repository-wide maintained
coverage totals. The unchanged recovery reader retains its inherited branch gaps.
See [A3 verification review](packages/a3-verification.md) for mutation/timeout interpretation.
Published-artifact and matched-load qualification remain part of the A/B aggregate gate.

The measurement-helper rerun after adding WAL budget fields detected all 121 executable mutants:
120 assertion kills and the same nonterminating histogram-scan timeout. There were no survivors.

Native preflight experiment, separate from production implementation: Docker's Linux ARM64 kernel
6.12.76-linuxkit accepts io_uring when the isolated test container permits it. A scratch .NET probe
submitted a linked write and fsync, observed completion results 22 and 0, and read the expected
22 bytes back from a temporary file. The default Docker profile returned EPERM at ring creation.
The permitted experiment used a network-disabled, capability-free, 512-MiB/one-CPU container with
seccomp disabled for that one container. Host and existing container policies were untouched.
This is not backend qualification, a crash test, x64 evidence, or a performance result.

B2 now contains the native file backend, statically linked pinned liburing bridge and embedded
native-library packaging configuration. It remains outside live ingestion until B3 selection.
After A3 integration, all 1,494 portable unit cases and thirteen real Linux ARM64 native cases
passed with zero skips. Combined same-source collectors cover all 229 maintained native-boundary
lines and branch outcomes. The native C bridge separately covers all 145 maintained statements
and 112 branch outcomes with clean address, undefined-behavior and leak sanitizer runs.
The native managed mutation rerun detects all 101 executable mutants: 87 assertion kills and
fourteen progress/lifecycle timeout detections, with no survivors or uncovered mutants. The
earlier 84.16% run drove stronger checks; no threshold was reduced. See the
[B2 review](packages/b2-native-backend.md) for timeout interpretation and open platform gates.

B3 current evidence: 1,578 full unit cases and eighteen native file/startup cases passed on actual
Linux ARM64 with zero skips. Nine existing real-Kestrel contract cases passed with io_uring.
Explicit native failure and auto-to-managed fallback passed under Docker's default denial.
Standalone and ordinary-container artifacts ingested track/beacon events, verified ClickHouse
visibility and shut down cleanly, with no SDK, installed .NET runtime or separate liburing.
The maintained startup/native coverage gate passed all 434 executable lines and 88 branch
outcomes. The separate unchanged C bridge gate passed 145 statements and 112 branch outcomes.
The broader mutation checks and final integration rerun are still in progress; remote native
jobs and crash/performance qualification remain open. This does not mark category A or B complete.
