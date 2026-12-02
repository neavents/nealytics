# Package B8: Native Sparse Wire Columns & Multi-Version ClickHouse (`22.8–26.11+`) Compatibility

## Goal

Eliminate ClickHouse custom-serialization wire errors on sparse MergeTree columns (`ISerialization::Kind::SPARSE`) and make storage schema migration, replay-safe batch delivery, and CI verification portable across ClickHouse `22.8` through `26.11+`.

## Delivered Scope

- **Native Sparse Wire Decoding (`src/Nealytics.ClickHouse/`)**:
  - Raised `ClickHouseProtocolRevision.ClientRevision` to `54_465` (`WithSparseSerialization`) alongside explicit constants `WithServerQueryTimeInProgress` (`54_460`), `WithTotalBytesInProgress` (`54_463`), and `WithSparseSerialization` (`54_465`), while continuing to negotiate `effectiveRev = min(ClientRevision, serverRev)` with older servers.
  - Updated `ClickHouseWireSession.SkipProgressPacketAsync` for `54_463+` (`total_bytes_to_read`) + `54_460+` (`elapsed_ns`) and added `ClickHouseConnection.NegotiatedRevision`.
  - Implemented recursive `ClickHouseSerializationNode` preorder tree parsing (`SerializationInfoTuple`), `END_OF_GRANULE_FLAG` (`1UL << 62`) `VarUInt` offset-group decoding in `ClickHouseColumnReader`, and `ClickHouseSparseColumn` in `ClickHouseColumnValues.cs` with an O(1) forward sequential cursor + `Array.BinarySearch` random-access fallback across all scalar numeric/bool types, `Decimal32/64/128`, `Date/Date32/DateTime/DateTime64`, `UUID`, `String`, `FixedString`, `Enum8/16`, `Nullable`, `LowCardinality`, `Array`, `Map`, and nested `Tuple` compositions.
- **Capability-Negotiated Multi-Version Engine & Replay-Safe Delivery (`src/Nealytics.Engine/`)**:
  - Added `ClickHouseServerVersion` and `ClickHouseServerCapabilities` probing `system.settings` (`insert_deduplication_token`, `deduplicate_blocks_in_dependent_materialized_views`, `async_insert`, `wait_for_async_insert`) and `system.merge_tree_settings` (`non_replicated_deduplication_window`) with server-version fallback.
  - Updated `ClickHouseBatchWriter` to cache server capabilities lazily per writer instance, tolerate whitespace variations in `create_table_query` (`non_replicated_deduplication_window\s*=\s*([0-9]+)`), emit atomic token settings on capable servers (`23.8–26.11+`), and fall back on legacy servers lacking atomic MV/token deduplication to an explicit idempotency ledger (`nealytics_core.delivery_ledger`).
  - Made `ClickHouseSchemaMigrator.ReadRetentionRules` AST-layout independent across versions (`RetentionClausePattern`) and generalized `JournaledTelemetryBatchWriter`'s async-insert guard message.
  - Parameterized `ClickHouseTestSupport.ContainerImage` (`NEALYTICS_TEST_CLICKHOUSE_IMAGE`), `native/test_artifact.py --clickhouse-image`, and `.github/workflows/ci.yml` `integration-tests` matrix across `clickhouse/clickhouse-server:23.8-alpine`, `clickhouse/clickhouse-server:25.3`, and `clickhouse/clickhouse-server:26.11-alpine`.
