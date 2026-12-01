# Package E16: Self-Contained PostgreSQL Snapshot & Logical Replication (CDC)

Status: locally verified on `feat/integrations-e16-postgres-cdc` (Linux `x86_64`, ClickHouse `25.3`, PostgreSQL `17`).

## User-visible outcome

- **Built-in Zero-SDK PostgreSQL Protocol & `pgoutput` Replication (`Infrastructure/Networking/PostgresWire/`)**:
  - Self-contained PostgreSQL v3.0 wire protocol client (`SSLRequest` + TLS `verify-full`/`require`/`disable`, Cleartext/MD5/RFC 5802 `SCRAM-SHA-256` with server signature verification, SimpleQuery snapshot scanning, and CopyBoth logical replication `IDENTIFY_SYSTEM` / `CREATE_REPLICATION_SLOT` / `START_REPLICATION ... LOGICAL pgoutput`).
  - Zero-allocation span-based `pgoutput` v1 decoder (`Begin`, `Relation`, `Insert`, `Update`, `Delete`, `Commit`, TOAST unchanged preservation, and safe skipping of `Truncate`/`Origin`/`Type`/`Message`).
- **Declarative PostgreSQL CDC Sources (`EnablePostgresCdc`, `PostgresCdcSources`, `max 16`)**:
  - Zero custom SQL in configuration: schema, table, publication, slot, and key columns are validated as strict ASCII PostgreSQL identifiers (`[a-zA-Z_][a-zA-Z0-9_]{0,62}`) and safely identifier-quoted.
  - Supports initial keyset pagination snapshot (`SnapshotMode = "initial" | "never"`) plus continuous logical replication routing declaratively to:
    1. `"events"`: maps changed rows through compiled `SourceRecordMapping` (`_cdc_op`, `_cdc_lsn`, `_cdc_schema`, `_cdc_table`), `IngestGate`, and sanitizers into `DurableIngestDispatcher` (with `QuarantinePolicy` support via `"postgres_cdc"`).
    2. `"reference_table"`: maps changes into declared `C11` `ReferenceTables` via `IReferenceAttributeWriter.WriteAsync` and invalidates `AnalyticsResultCache` for the owning project (supporting `"clear_attributes"` / `"ignore"` deletes).
  - Durable SHA-256 checksummed, exclusive-lease-locked `postgres-cdc` checkpoint store advances `ConfirmedFlushLsn` and sends PostgreSQL `StandbyStatusUpdate` strictly **after** downstream WAL/ClickHouse commit completes.
  - Project-scoped health inspection at `GET /api/v1/telemetry/sources/postgres` and `GET /api/v1/telemetry/sources/postgres/{name}/health`.

## Exclusions & safety guarantees

- Requires `EnablePostgresCdc = true`, server API key pinned to `ProjectId`, and TLS (`verify-full`/`require`) unless `AllowInsecurePlaintext = true` is explicitly configured.
- Refuses startup when `EnableAnalyticsRollupPlanning && AnalyticsRollupSourceIsAppendOnly` is combined with any `"events"` CDC table binding.
