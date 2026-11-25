# D6 operator-controlled Kafka poison offset fence

Selected from the Kafka operational recovery group. Branch:
`feat/developer-operator-tools-d6-kafka-poison-fence`. Base includes Wave 1, D4, and D5 on
`feat/developer-operator-tools`. Status: implementation in progress. Main remains untouched;
measurements remain stopped.

## Outcome and boundaries

When an invalid telemetry message in the configured single Kafka topic stops consumption at a
known `(partition, offset)`, an operator can explicitly arm a one-shot skip fence via configuration:

- `TelemetryEngine:Kafka:PoisonSkipPartition` (`int?`)
- `TelemetryEngine:Kafka:PoisonSkipOffset` (`long?`)

Behavior and fail-closed guarantees:

- Both fields unset (`null`): disabled; every validation/deserialization error stops the connector
  and host fail-closed without committing the failing offset.
- Exactly one field set, or `PoisonSkipPartition < 0`, `PoisonSkipOffset < 0`, or
  `PoisonSkipOffset == long.MaxValue`: fails eagerly at registration/startup with
  `InvalidOperationException` before consuming records.
- Armed (`partition >= 0`, `0 <= offset < long.MaxValue`): if parsing/validation of the record at
  the exact `(partition, offset)` throws `InvalidDataException`, the fence consumes itself atomically
  once for the lifetime of the host (`Interlocked.CompareExchange`), skips durable WAL dispatch for
  that message only, commits `offset + 1`, marks `KafkaSourceHealth` confirmed, and continues
  consuming subsequent messages.
- If the message at `(partition, offset)` is valid, it is persisted and committed normally; if any
  other partition or offset fails validation, if the same `(partition, offset)` fails a second time
  in the same process, or if WAL/ClickHouse dispatch (`IOException` / cancellation) fails at the
  fenced offset, the connector fails closed without committing the unacknowledged record.

No multi-offset skip ranges, automatic dead-letter topics, retry queues, or multi-source Kafka
declarations are added. Existing at-least-once semantics, source-generated serialization, and
zero-comment/zero-`var` rules remain preserved.

## Acceptance checks

Unit tests (`KafkaPoisonFenceTests`), real Kafka `4.1.1` + ClickHouse `25.3` integration tests
(`KafkaConnectorIntegrationTests`), `100.00%` line and branch Cobertura coverage across all changed
D6 files, `100.00%` `stryker-config.kafka.json` (`--concurrency 1`), `100.00%`
`stryker-config.mapping.json` (`--concurrency 1`), `ArchitectureTests`, and
`EngineSourceStyleTests`.
