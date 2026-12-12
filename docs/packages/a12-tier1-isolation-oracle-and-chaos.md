# Package A12: Tier-1 Multi-Tenant Isolation, Differential Rollup Oracle, Streaming Connector Chaos & OS Fault Suites

## Goal

Close the highest-risk gaps separating `Nealytics` from Tier-1 OSS infrastructure rigor using zero-comment,
DRY, cohesive test suites and surgical production hardening with zero architectural bloat:
1. Multi-tenant & cross-project isolation + cache-key poisoning attacks across REST & MCP.
2. Differential raw-vs-auto/rollup mathematical equivalence oracle across filters, traffic classes, compare periods, and `TenantSet` scopes.
3. Live streaming connector chaos against real Kafka `4.1.1` and PostgreSQL `17` logical CDC on the standalone `PublishAot=true` NativeAOT ELF binary.
4. Live OS/resource fault chaos: WAL backlog cap (`WalMaxBacklogBytes`) exhaustion (`503` + clean drain) and containerized Linux kernel `seccomp` `io_uring_setup` `EPERM` (`native/deny-io-uring.json`) fallback & strict fail-fast.
5. Seeded property-based security/planner invariants and adversarial byte-stream fuzzing (`CsvRecordReader`, `NdjsonRecordReader`, `PgOutputDecoder`).

## Real Production Bugs Uncovered & Hardened (6 Additional Bugs; 16 Total Across A11 + A12)

1. **Duplicate JWT scope claims (`project_id`, `tenant_id`, `tenant_set`) accepted first-claim-wins instead of failing closed (`403`)**
   - `src/Nealytics.Engine/Infrastructure/Security/ReadClaims.cs` & `ProjectScopeMiddleware.cs` called `FindFirst(...)`, allowing multi-claim tokens (e.g., `tenant_id: ["iso-gold-a", "iso-bronze-c"]`) to return `200 OK`.
   - **Fix**: Added `ReadClaims.TryGetSingleClaim` rejecting any principal carrying duplicate `project_id`, `tenant_id`, or `tenant_set` claims with `403 Forbidden`.

2. **Admin `/explain` analytics plan routes cached by `AnalyticsQueryGovernanceMiddleware`**
   - `src/Nealytics.Engine/Infrastructure/Query/AnalyticsQueryGovernanceMiddleware.cs` checked stale `PlanPath = "/api/v1/analytics/plan"` instead of the actual `/api/v1/analytics/metrics/{name}/explain` and `/api/v1/analytics/reports/{name}/explain` routes, serving cached planner diagnostics with `X-Nealytics-Cache` headers.
   - **Fix**: Excluded any path ending with `/explain` in `IsCacheableEndpoint`.

3. **NativeAOT Linux Kafka startup crash (`DllNotFoundException: libdl`)**
   - `Confluent.Kafka` P/Invokes `[DllImport("libdl")]`, which fails under NativeAOT on glibc 2.34+ Linux systems (no unversioned `libdl.so`).
   - **Fix**: Added Linux `NativeLibrary.SetDllImportResolver` in `src/Nealytics.Engine/Features/KafkaIngestion/KafkaConnectorRegistration.cs` mapping `"libdl"` to `"libdl.so.2"` / `"libc.so.6"`.

4. **NativeAOT Linux Kafka trimmer & embedded `librdkafka.so` P/Invoke resolution crashes**
   - Under `PublishAot=true`, trimming stripped `Confluent.Kafka.Impl.NativeMethods` (`InvalidOperationException` in `Librdkafka.SetDelegates`) and `[DllImport("librdkafka")]` could not locate the temp-extracted embedded `librdkafka.so`.
   - **Fix**: Added `<TrimmerRootAssembly Include="Confluent.Kafka" />` in `src/Nealytics.Engine/Nealytics.Engine.csproj` and resolved `"librdkafka"` / `"librdkafka.so"` in `ResolveKafkaNativeLibrary` directly to `_extractedLibrdkafkaPath`, restoring 100% single-file self-contained NativeAOT Kafka ingestion.

5. **Kafka tombstone (`null` value) crashing the entire engine host (`StopHost`) when `PoisonPolicy = "quarantine"`**
   - `KafkaConnector` passed `value ?? []` (`PayloadBase64 == ""`) to `QuarantineStore.TryRecord`, where `QuarantineEntry.Validate` threw `InvalidDataException`, terminating `KafkaConnector` and stopping the host.
   - **Fix**: Permitted empty `PayloadBase64` specifically for `SourceKind == "kafka"` in `src/Nealytics.Engine/Features/Quarantine/QuarantineEntry.cs` while preserving non-empty payload validation for `ndjson`/`csv`/`parquet`/`postgres_cdc`.

6. **Duplicate JSON key hardening in PostgreSQL CDC event parsing + transitive CVE patch**
   - Enabled `AllowDuplicateProperties = false` in `src/Nealytics.Engine/Features/PostgresCdc/PostgresCdcWorker.cs`.
   - Pinned `Microsoft.Bcl.Cryptography` to `10.0.16` across affected test projects to resolve transitive `NU1903` (`GHSA-jhxf-6qff-p2jg`).

## New Zero-Comment Suites Added

- `tests/Nealytics.Engine.Tests.Api/MultiTenantIsolationAndCacheOracleTests.cs` (`+17` tests): multi-tenant/cross-project/cohort/reference-table/MCP isolation matrix, duplicate JWT claim rejection (`403`), multi-tenant/TenantSet/4-format cache isolation + non-cached `/explain`, and differential raw-vs-auto/rollup mathematical oracle.
- `tests/Nealytics.Engine.Tests.EndToEnd/StreamingConnectorAndOsFaultChaosEndToEndTests.cs` (`+4` standalone NativeAOT ELF tests): Kafka `4.1.1` poison-pill/tombstone/duplicate-key storm + quarantine + restart offset resume; PostgreSQL `17` logical CDC `INSERT`/`UPDATE`/`DELETE`/`TRUNCATE`/`ALTER TABLE ADD COLUMN` schema drift + poison quarantine + LSN resume; WAL backlog cap (`WalMaxBacklogBytes=4096`) `503` backpressure + clean drain; real Docker `--security-opt seccomp=native/deny-io-uring.json` `EPERM` fallback (`auto`) and strict fail-fast (`io_uring`).
- `tests/Nealytics.Engine.Tests.Unit/SecurityAndPlannerPropertyTests.cs` (`+11` tests): seeded property-based `ReadClaims`, `ReadScopeFilter`, `AnalyticsResultCache`, `ScopeClause`, `RollupPlanner`, `QuarantineEntry`, and 200-iteration byte-fuzzing of `CsvRecordReader`, `NdjsonRecordReader`, and `PgOutputDecoder`.
