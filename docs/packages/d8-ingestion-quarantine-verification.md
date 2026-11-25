# Package D8 verification ledger — durable ingestion quarantine store & scoped replay API

Package brief: [D8 ingestion quarantine](d8-ingestion-quarantine.md) on `feat/developer-operator-tools-d8-ingestion-quarantine`.

## Scope verified

- Opt-in disk-backed quarantine journal and store (`EnableQuarantine = false` default, `QuarantineMaxRecords`, `QuarantineMaxPayloadBytes`) in `<WriteAheadLogDirectory>/quarantine` with `.lock` directory leases, atomic `.tmp` write + `fsync` + `rename` + `dirsync`, SHA-256 manifest checksums, startup recovery/mismatch guards, and fail-closed I/O fault latching.
- Kafka (`Kafka:PoisonPolicy = "stop" | "quarantine"`, default `"stop"`) preserves D6 `PoisonSkipPartition`/`PoisonSkipOffset` fence precedence before quarantine, captures invalid payloads with `topic:partition` metadata, and stops fail-closed without committing offsets if `QuarantineStore` saturates or faults.
- Streamed NDJSON (`ImportNdjsonEndpoint`, `NdjsonRecordReader`, `NdjsonImporter`) and CSV (`ImportCsvEndpoint`, `CsvRecordReader`, `CsvImporter`) support `?onError=stop|quarantine` (default `"stop"`), retaining raw row wire bytes (`CsvHeader` snapshot preserved across CSV quarantine rows, malformed headers always fail fast at row `0`) and mapping `quarantine_payload_too_large` (`413`), `quarantine_full` (`429`), and `quarantine_unavailable` (`503`).
- Project-scoped HTTP management API under `/api/v1/telemetry/quarantine` (`GET` paginated list with `limit`/`after`/`sourceKind`, `GET/{id}`, `POST/{id}/replay` re-parsing & validating through active project mappings/gate before atomic delete on `202` or untouched `422`, and `DELETE/{id}`), wired into `TelemetryAotContext` and `ConfigurationValidationRunner` (`--validate-config`).
- Fixed fragmented multi-flush `PipeReader` tail-copy bug in `NdjsonRecordReader`, restored `AddHostedService<KafkaConnector>()` DI type registration, and synchronized all 40 `Program.cs{s..e}` byte spans across `tests/Stryker/stryker-config.*.json` plus added `tests/Stryker/stryker-config.quarantine.json`.

## Checks run

- Release `-p:TreatWarningsAsErrors=true` build (`dotnet build -c Release -p:TreatWarningsAsErrors=true`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `QuarantineParanoidTests`, `KafkaConnectorRegistrationTests`, `ArchitectureTests`, and `EngineSourceStyleTests`): **4,313/4,313 passed** (`0` failed, `0` skipped).
- Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **22,218/29,878 lines (`74.36%`)**, **7,551/9,624 branches (`78.46%`)**:
  - `QuarantineEndpoint.cs`: **144/144 L, 76/76 B (100.00% / 100.00%)**
  - `QuarantineEntry.cs`: **140/140 L, 104/104 B (100.00% / 100.00%)**
  - `QuarantineJournal.cs`: **162/162 L, 56/56 B (100.00% / 100.00%)**
  - `QuarantineStore.cs`: **192/192 L, 68/68 B (100.00% / 100.00%)**
  - `QuarantineReplayer.cs`: **174/176 L (98.86%), 104/108 B (96.30%)** (line `115` post-`await foreach` fallback unreachable on non-empty payloads validated by `QuarantineEntry`; line `61` null vs non-null `kafkaSettings?.SourceMapping`)
  - `CsvImporter.cs`, `CsvImportResponse.cs`, `ImportCsvEndpoint.cs`, `NdjsonImporter.cs`, `NdjsonImportResponse.cs`, `NdjsonRecordReader.cs`, `ImportNdjsonEndpoint.cs`, `KafkaConnector.cs`, `KafkaConnectorSettings.cs`, `KafkaRecordParser.cs`, `ConfigurationValidationRunner.cs`, `KafkaConnectorOptions.cs`, `TelemetryEngineOptions.cs`: **100.00% L & B**
- Real-dependency ClickHouse `25.3` + Apache Kafka `4.1.1` integration run (`QuarantineIntegrationTests|KafkaConnectorIntegrationTests|NdjsonImportIntegrationTests|CsvImportIntegrationTests`): **12/12 passed** (`0` failed, `0` skipped), verifying Kafka poison quarantine + CSV `?onError=quarantine` + valid ingest restart survival + quarantine delete + ClickHouse row count parity, with `0` leaked containers.
- Wave 1 diff-mode Stryker (`stryker-config.quarantine.json --since` `dd14ac3`): **291/341 (`85.34%`)** (`291` killed, `49` survived, `1` uncovered), plus follow-on post-run hardening in `QuarantineEntry.cs` (`byte[] decoded = [];` eliminating `CS0165` safe-mode rollback) and `QuarantineParanoidTests.cs` (`4,334/4,334` full Unit & `24/24` Native pass).

## Deferred / unavailable checks

- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable (`ArchitectureTests` + `EngineSourceStyleTests` passed in `Tests.Unit`).
