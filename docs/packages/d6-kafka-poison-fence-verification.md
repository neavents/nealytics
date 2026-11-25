# D6 operator-controlled Kafka poison offset fence verification

Locally qualified on `feat/developer-operator-tools-d6-kafka-poison-fence`. Base includes Wave 1,
D4, and D5 on `feat/developer-operator-tools`. Main remains untouched; measurements remain
stopped. See [D6 contract brief](d6-kafka-poison-fence.md) and
[Kafka guide](../kafka-connector.md).

This delivers `KafkaPoisonFence` with optional `TelemetryEngine:Kafka:PoisonSkipPartition` and
`PoisonSkipOffset`, eager validation in `KafkaConnectorRegistration`, and one-shot atomic validation
exception fencing in `KafkaConnector.TryParseRecord` while keeping WAL/dispatch errors, valid
records, other partitions/offsets, and second deliveries fail-closed.

## Verification evidence (Linux x86_64)

- **Build**: `Nealytics.slnx` and `Nealytics.Engine.Tests.Native.csproj` (`-warnaserror`) succeed
  with `0 Warning(s)` and `0 Error(s)`.
- **Native unit/integration suite (`Tests.Native`)**: `24 passed, 0 failed, 0 skipped` (`200 ms`).
- **Full unit suite (`Tests.Unit`)**: `4,247 passed, 0 failed, 0 skipped` (`1 m 27 s`), including
  all `ArchitectureTests` and `EngineSourceStyleTests` checks (zero comments and zero `var` in `src/`).
- **Cobertura coverage (`Tests.Native` + `Tests.Unit` post-final-edit)**:
  - Whole-engine Native+Unit Cobertura: `19,703 / 27,078` lines (`72.76%`), `6,638 / 8,600`
    branches (`77.19%`).
  - Changed / D6 maintained files: `KafkaPoisonFence.cs` (`25/25` L, `20/20` B — `100.00%`),
    `KafkaConnector.cs` (`53/53` L, `6/6` B — `100.00%`), `KafkaConnectorOptions.cs` (`17/17` L,
    `0/0` B — `100.00%`), and `KafkaConnectorRegistration.cs` (`24/27` L, `12/16` B; lines `39–41`
    are native `librdkafka` callbacks exercised by the real-broker integration tests).
- **Real Kafka + ClickHouse integration (`KafkaConnectorIntegrationTests`)**: `5 passed, 0 failed,
  0 skipped` (`1 m 4 s`) against Apache Kafka `4.1.1` and isolated ClickHouse `25.3`, proving
  un-fenced poison failure stop at partition `0` / offset `1`, armed restart skip advancing past
  the poison offset, committed offset progression, and ClickHouse persistence of valid surrounding
  events (`CountAsync == 2`).

## Boundaries and deferred checks

- Stryker.NET mutation runs (`stryker-config.kafka.json`, `stryker-config.mapping.json`) are
  deferred for later execution per the owner's instruction on 2026-11-25.
- `archy` CLI is unavailable on this host (`command -v archy` not found); architecture and
  source-style constraints are checked by `ArchitectureTests` and `EngineSourceStyleTests`.
- `linux-arm64` native/container qualification was not run on this `x86_64` host.
