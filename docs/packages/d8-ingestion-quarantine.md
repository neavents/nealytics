# Package D8: Durable ingestion quarantine store & scoped replay API

Branch: `feat/developer-operator-tools-d8-ingestion-quarantine` (merges into `feat/developer-operator-tools`).

## User-visible outcome & exclusions
- Adds an opt-in durable quarantine journal and store (`EnableQuarantine = false` default) storing malformed or rejected records on disk (`<WriteAheadLogDirectory>/quarantine`) with SHA-256 framing and directory lease locking.
- Kafka (`Kafka:PoisonPolicy = "stop" | "quarantine"`, default `"stop"`) and bulk NDJSON/CSV uploads (`?onError=stop|quarantine`, default `"stop"`) record invalid data records to quarantine and continue ingesting remaining valid records—failing closed immediately without advancing offsets or dropping data if `QuarantineMaxRecords` or `QuarantineMaxPayloadBytes` or disk capacity is saturated.
- Exposes project-scoped quarantine inspection, single-record replay through the active project mapping/policy pipeline (`202` accepted or `422` retained untouched), and deletion endpoints under `/api/v1/telemetry/quarantine`.
- Preserves existing D6 `PoisonSkipPartition`/`PoisonSkipOffset` precedence and leaves default strict fail-closed ingestion unchanged when quarantine is disabled or `onError=stop`.
