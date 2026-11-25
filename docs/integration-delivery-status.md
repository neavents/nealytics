# Self-hosted integration delivery status

Snapshot: 2026-11-06. This checklist uses the capabilities in the owner's supplied Tinybird
screenshots as planning input. Each delivered entry has a bounded contract and its own evidence;
category E and the broader product roadmap remain open. Hosting is outside current scope.

## Delivered slices

| Capability | Qualified scope | Important boundary |
| --- | --- | --- |
| Events ingestion | Existing track/beacon contracts, WAL persistence, optional custom dispatcher and Linux io_uring | Backend defaults stay unchanged; no current speed claims |
| Kafka | One configured project/topic/group; manual durable offsets; real TLS and PLAIN/SCRAM over TLS qualification; read-only observed source health; one-shot operator poison offset fence (`D6`) | At-least-once replay; poison/failure stops host unless explicitly fenced; ACL/vendor and multi-source declarations remain |
| File upload | Streamed UTF-8 NDJSON and headered CSV, accepted-prefix receipts, durable CSV chunk jobs (`E9`), object-store CSV (`E10`), and bounded source mapping | Parquet and automatic source retry remain separate |
| Durable import progress | Caller-driven chunk jobs, persisted latest receipt, single-job status, project-scoped paginated discovery, explicit reconciliation (`discard`/`confirm`/`abort`), explicit terminal deletion (`204 No Content`) and contract fencing | No automatic reconciliation, scheduling or silent TTL eviction |
| S3 objects | Named project-pinned sources, signed inspection/ranges, version/ETag fencing, bounded NDJSON and CSV (`E10`) chunks, and checkpoint retries | No scans, notifications, credential discovery/refresh or Parquet |
| HTTP objects | Named fixed HTTP NDJSON and CSV (`E10`) sources, private keyed snapshots, exact strong-validator ranges and D1 receipts | No arbitrary request URLs, redirects, credential discovery, scans or schedules; remote CI deferred |
| GCS objects | Named XML HMAC sources, private descriptors, retained generations, metadata fences, bounded NDJSON and CSV (`E10`) checkpoint retries | Local protocol/storage/ARM64/x86_64 container qualification passed; live Google-service and remote CI remain unrun |
| Custom source declarations | Nested JSON bindings, defaults, dimensions/measures and existing policy validation | No arbitrary scripts, generated identities/times or externally supplied internal delivery identities |

Use the [delivery index](work-packages.md), [CSV guide](csv-import.md), [S3 guide](s3-import.md),
[Kafka guide](kafka-connector.md), [NDJSON guide](ndjson-import.md),
[mapping guide](source-mapping.md), [GCS guide](gcs-import.md), [HTTP guide](http-import.md)
and [job contract](import-jobs.md) for precise scopes.

E6 named HTTP NDJSON runtime is implemented with strong-validator ranges, private keyed snapshots
and persisted D1 receipts. Local unit/integration/coverage and all actual ARM64 checks pass;
HTTP/S3 mutation detects all executable mutants. Actual x64 and remote CI are deferred by the
owner on 2026-11-06; local development continues. See the [E6 ledger](packages/e6-http-import-verification.md)
and [HTTP guide](http-import.md). This is local qualification, with the platform deferral retained explicitly.

E8 secures the existing Kafka qualification with all four encrypted settings, explicit certificate/
credential rejection, committed-offset crash recovery and poison-prefix fencing. All 25 new
integration cases and thirteen actual ARM64 published scenarios pass; remote/x64 remain deferred.
See the [E8 ledger](packages/e8-kafka-security-verification.md).

## Remaining integration groups

| Group | Separate implementation slices | Acceptance boundary |
| --- | --- | --- |
| Additional file formats | CSV checkpoint/object-store framing; Parquet separately | Explicit schema mapping, bounded decoding and format-specific accepted-prefix/checkpoint rules |
| Object-source breadth | Live GCS-service qualification, alternate authentication, further formats; retain deferred HTTP/GCS platform checks | Credentials, immutable validators, exact range semantics, redirect/endpoint policy and real protocol qualification per adapter |
| Kafka operational breadth | Operator-controlled poison recovery, additional topic/group declarations and broader ACL/vendor/topology qualification | Resource/assignment limits and replay semantics must stay explicit |
| Database changes | One PostgreSQL or MySQL snapshot/CDC workflow; DynamoDB separately | Snapshot-to-stream boundary, offsets, deletes/schema changes and restart semantics |
| Exports and sinks | One bounded S3 export, then Kafka/GCS separately | Stable output manifests/identities, retry behavior and partial-publication handling |
| Client integrations | Optional query clients, BI protocol adapters and scoped read-only MCP | Authentication, parameter/schema discovery and query budgets; no mandatory client service |

CSV upload is qualified with an explicit header, strict UTF-8, quoted commas/quotes/newlines,
literal source bindings, bounded accepted-prefix ingestion, durable caller-driven CSV chunk jobs
([E9 evidence](packages/e9-csv-import-jobs-verification.md)), and object-store CSV framing across
`S3`, `HTTP`, and `GCS` (`E10`, [E10 evidence](packages/e10-object-csv-import-verification.md)).
Named HTTP and generation-pinned GCS imports are locally qualified. Credential discovery/refresh,
alternate authentication, Parquet, and provider/platform qualification remain distinct steps.

## Operator prerequisites that stay in D

Project-scoped paginated job discovery is locally qualified; see the
[D2 evidence](packages/d2-import-job-discovery-verification.md). Project-scoped observed Kafka source
health is locally qualified on Linux `x86_64`; see the
[D3 evidence](packages/d3-kafka-source-health-verification.md). Explicit uncertain job reconciliation
(`discard`, `confirm`, `abort`) is locally qualified on Linux `x86_64`; see the
[D4 evidence](packages/d4-import-job-reconciliation-verification.md). Explicit terminal job deletion
(`DELETE /api/v1/telemetry/import/jobs/{jobId:guid}`) is locally qualified on Linux `x86_64`; see the
[D5 evidence](packages/d5-import-job-retention-verification.md). Operator Kafka poison offset
fencing (`PoisonSkipPartition`/`PoisonSkipOffset`) is locally qualified on Linux `x86_64`; see the
[D6 evidence](packages/d6-kafka-poison-fence-verification.md). Offline deployment configuration
validation (`--validate-config`) is locally qualified on Linux `x86_64`; see the
[D7 evidence](packages/d7-config-validation-cli-verification.md). Durable ingestion quarantine
and scoped replay (`/api/v1/telemetry/quarantine`) is locally qualified on Linux `x86_64`; see the
[D8 evidence](packages/d8-ingestion-quarantine-verification.md). Atomic live configuration reload
(`POST /api/v1/telemetry/admin/reload`, `SIGHUP`, `ConfigRevision`) is locally qualified on Linux
`x86_64`; see the [D9 evidence](packages/d9-live-config-reload-verification.md). Token lifecycle,
RBAC/audit information, deployment validation, backup/restore and upgrade workflows are operator
features. Build them as bounded workflows alongside the connector that needs them. Import caps
must not imply silent eviction or automatic ambiguous replay. Data branches and general background
scheduling require their own persistent-storage design.

Cloud provisioning, billing, managed regions and seat/organization administration remain future F
work. Existing self-hosted deployments can consume external Kafka/object stores without a hosted
Nealytics control plane. Compliance attestations require organizational assurance work alongside
engine controls; they cannot be completed by adding an API option.

No package in this checklist authorizes benchmarks, changes existing producer contracts or merges
feature work into main. Keep one category branch and a separate bounded-step branch per delivery.
