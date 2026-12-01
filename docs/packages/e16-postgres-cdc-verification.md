# Package E16 Verification Ledger: Self-Contained PostgreSQL Snapshot & Logical Replication (CDC)

Date: 2026-12-02
Branch: `feat/integrations-e16-postgres-cdc`
Environment: Linux `x86_64`, `libnealytics_wal.so` built with system `liburing`, ephemeral `clickhouse/clickhouse-server:25.3` (`1536m`) + `postgres:17-alpine` (`wal_level=logical`) via Testcontainers.

## Verification Matrix & Results

1. **Source Style & Domain Vocabulary**:
   - Python zero-comment & zero-`var` check on `src/Nealytics.Engine` (excluding `obj/`/`bin/`): `STYLE_VIOLATIONS=0`.
   - `DomainVocabularyTests`, `ArchitectureTests`, `EngineSourceStyleTests`: `100%` pass.
2. **Release Build**:
   - `dotnet build Nealytics.slnx -c Release --no-restore -p:TreatWarningsAsErrors=true -m:1 /nr:false -p:UseSharedCompilation=false -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so`
   - Result: `0 Warning(s)`, `0 Error(s)`.
3. **Native WAL Suite (`Tests.Native`)**:
   - Result: `24/24` passed (`0` failed, `0` skipped).
4. **Full Unit Suite (`Tests.Unit --filter "Category!=PerformanceMeasurement"`)**:
   - Result: `4,516/4,516` passed (`0` failed, `0` skipped).
   - Whole-engine unit Cobertura (measured prior to final boundary-test additions): `78.43%` lines (`36,045/45,959`), `76.34%` branches (`11,900/15,588`).
   - `PostgresCdcParanoidTests` verified custom-CA `verify-full` TLS SAN checks, 1-3 byte fragmented wire framing, RFC 5802 `SCRAM-SHA-256` downgrade/signature tamper refusal, composite tuple keyset pagination, `pgoutput` TOAST unchanged recovery + `1024`-relation cache bounds + `len = 0` text columns, transactional buffering (aborted transactions & premature keepalives never advance `ConfirmedFlushLsn`), downstream failure holdback, `"postgres_cdc"` quarantine replay, hosted backoff/recovery, and strict project isolation.
5. **Real PostgreSQL `17` + ClickHouse `25.3` Integration (`Tests.Integration`)**:
   - Filter: `FullyQualifiedName~PostgresCdcIntegrationTests|FullyQualifiedName~MultiKafkaAndPrefixSyncIntegrationTests|FullyQualifiedName~OutboundSinksIntegrationTests`
   - Result: `3/3` passed (`0` failed, `0` skipped) — verified initial snapshot + live `pgoutput` WAL `INSERT`/`UPDATE`/`DELETE` + `C11` `ReferenceTables` attribute clearing + `SCRAM-SHA-256` authentication + offline restart checkpoint resumption with zero duplicate events across shared WAL restart.
6. **Coverage & Wave 4 Diff-Mode Stryker**:
   - Combined normalized unit + integration Cobertura (prior to final `PgOutputDecoder` boundary additions): `E16` `90.55%` lines (`1,245/1,375`), `72.75%` branches (`582/800`), including `100.0%` on `PostgresCdcCoordinator`, `PostgresCdcModels`, `PostgresCdcOptions`, `PostgresLsn`, `97.1%` on `PostgresCdcClient`, `96.9%` on `PostgresCdcEndpoint`, `95.1%` on `PostgresCdcCheckpointStore`, `93.9%` on `PostgresCdcSourceRegistry`, `91.4%` on `PostgresCdcWorker`, `89.1%` on `PgOutputDecoder`, `83.6%` on `PostgresWireConnection`; Wave 4 combined (`E14` + `E15` + `E16`): `91.45%` lines (`3,250/3,554`), `76.76%` branches (`1,523/1,984`).
   - Wave 4 diff-mode Stryker (`stryker-config.wave4-integrations.json --since:wave4-base`, `Standard`, `perTest`, `concurrency: 2`): `2,481` diff mutants tested across `E14`–`E16` (`1,562` Killed, `23` Timeout, `896` Survived, `53.69%`; remaining survivors reflected excluded sibling signer unit tests and `CompileError` safe-mode `CS0165` out-locals, with `envelope` pre-initializers and `PgOutputDecoder`/`ListObjectsXmlParser` boundary assertions added and full suites re-verified afterwards).
