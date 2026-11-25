# D3 Kafka source health verification

Locally qualified implementation commit: `e26a7f0fa231d3e9f2843b9550655c1707800ee7` on
`feat/developer-operator-tools-d3-kafka-source-health`. Base includes the `io_uring`/WAL and codebase
hygiene overhaul (`a87ecd8`) merged from `feat/ingestion-performance-v3-overhaul` on top of E8
(`5629470`). Main remains untouched; measurements remain stopped. See the
[D3 contract brief](d3-kafka-source-health.md) and [Kafka operator guide](../kafka-connector.md).

This delivers bounded read-only Kafka source visibility (`GET /api/v1/telemetry/sources/kafka/default`),
explicit `TelemetryAotContext.Default` metadata across all v3 ingestion/operator endpoints,
zero-allocation Kafka offset commits, zero-allocation UTC timestamp and header checks,
pre-classified `SourceRecordMapping` scalar extraction, decomposed validation helpers, and `CS0165`
Stryker SafeMode cleanups across maintained feature slices.

## Verification evidence (Linux x86_64)

- **Build**: `Nealytics.slnx` and `Nealytics.Engine.Tests.Native.csproj` (`-warnaserror`) succeed
  with `0 Warning(s)` and `0 Error(s)`.
- **Native unit/integration suite (`Tests.Native`)**: `24 passed, 0 failed, 0 skipped` (`108 ms`).
- **Full unit suite (`Tests.Unit`)**: `4,209 passed, 0 failed, 0 skipped` (`58 s`), including all
  `310` `ArchitectureTests` and `EngineSourceStyleTests` checks (zero comments and zero `var` in `src/`).
- **Kafka real-dependency integration (`Tests.Integration`, `--filter FullyQualifiedName~Kafka`)**:
  `40 passed, 0 failed, 0 skipped` (`2 m 14 s`) against real ClickHouse `25.3` and Apache Kafka `4.1.1`,
  spanning `KafkaConnectorIntegrationTests` and `KafkaSecurityIntegrationTests` (`ssl`, `plain`,
  `scram-sha-256`, `scram-sha-512`, `managed` and `custom` execution paths, canonical and mapped records,
  trust/hostname/password fault rejections, broker outage/recovery, and poison-prefix offset fencing).
  *(Non-Kafka integration tests were not re-run in this session.)*
- **Cobertura coverage (`Tests.Native` + `Tests.Unit` post-final-edit)**:
  - Whole-engine Native+Unit Cobertura: `23,569 / 32,276` lines (`73.02%`), `6,569 / 8,531` branches (`77.00%`).
    Remaining uncovered lines/branches are inherited query/integration/legacy code paths outside unit scope.
  - Modified / D3 maintained files (`100.00%` lines and `100.00%` branches):
    `KafkaSourceHealth.cs` (`87/87` L, `48/48` B), `KafkaSourceHealthEndpoint.cs` (`21/21` L, `10/10` B),
    `KafkaConnector.cs` (`57/57` L, `2/2` B), `KafkaConnectorSettings.cs` (`121/121` L, `84/84` B),
    `KafkaRecordParser.cs` (`62/62` L, `34/34` B), `SourceField.cs` (`27/27` L, `22/22` B),
    `SourceRecordMapping.cs` (`230/230` L, `179/179` B), `ImportJobsEndpoint.cs` (`83/83` L, `24/24` B),
    `ImportJobState.cs` (`70/70` L, `90/90` B), `HttpImportEndpoint.cs` (`79/79` L, `16/16` B),
    `HttpObjectClient.cs` (`159/159` L, `89/89` B), `HttpSources.cs` (`142/142` L, `139/139` B),
    `GcsImportEndpoint.cs` (`83/83` L, `16/16` B), `GcsObjectClient.cs` (`183/183` L, `109/109` B),
    `GcsSources.cs` (`138/138` L, `150/150` B), `S3ImportEndpoint.cs` (`83/83` L, `16/16` B),
    `S3ObjectClient.cs` (`162/162` L, `101/101` B), `ImportCsvEndpoint.cs` (`55/55` L, `26/26` B),
    `ImportNdjsonEndpoint.cs` (`38/38` L, `16/16` B), `ObjectSourceTransport.cs` (`48/48` L, `14/14` B),
    and `WalDirectory.cs` (`137/137` L, `40/40` B).
    `KafkaConnectorRegistration.cs` unit coverage is `25/28` lines and `12/16` branches; lines `37-39`
    are the native `librdkafka` assignment/revocation/loss callbacks exercised by the 40 real-broker
    integration tests and published container checks.
- **Stryker.NET mutation gates (`Complete`, zero `CS0165` SafeMode rollbacks)**:
  - `stryker-config.kafka.json`: `100.00%` (`277/277` killed)
  - `stryker-config.mapping.json`: `100.00%` (`230/230` killed)
  - `stryker-config.jobs.json`: `100.00%` (`525/525` killed)
  - `stryker-config.directory.json`: `100.00%` (`117/117` killed)
  - `stryker-config.http-import.json`: `100.00%` (`499/499` killed)
- **Published Linux `amd64` single-file container (`io_uring` + `custom`)**:
  - `scripts/qualify-kafka.py` (canonical and `--mapped`): both passed.
  - `scripts/qualify-kafka-security.py`: all `13` scenarios passed (`ssl`, `ssl-mapped`, `plain`,
    `plain-mapped`, `scram-sha-256`, `scram-sha-256-mapped`, `scram-sha-512`, `scram-sha-512-mapped`,
    `ssl-trust`, `ssl-hostname`, `plain-password`, `scram-sha-256-password`, `scram-sha-512-password`).

## Boundaries and unavailable checks

- `archy` CLI is unavailable on this host (`command -v archy` not found); architecture and source-style
  constraints are checked by `ArchitectureTests` and `EngineSourceStyleTests` instead.
- `linux-arm64` native/container qualification was not run on this `x86_64` host.
- Remaining category D/E roadmap items (uncertain import reconciliation, checkpoint retention, operator
  poison recovery, CSV checkpoints, multi-source Kafka declarations) remain separate bounded packages.
