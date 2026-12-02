# Package B7: NativeAOT-Ready `Nealytics.ClickHouse` Client & Cluster/Cloud Support

## Goal

Replace `Octonica.ClickHouseClient` across `Nealytics.Engine`, benchmarks, container builds, and test suites with a standalone, zero-dependency, NativeAOT-compatible in-house TCP client (`Nealytics.ClickHouse`), while supporting clustered (`ReplicatedReplacingMergeTree`) and managed cloud (`SharedReplacingMergeTree`) ClickHouse deployments and higher ClickHouse server versions (`22.8–26.x+`).

## Delivered Scope

- **Standalone OSS-Ready Library (`src/Nealytics.ClickHouse/`)**:
  - Zero dependency on `Nealytics.Engine`, `<IsAotCompatible>true</IsAotCompatible>`, `<IsTrimmable>true</IsTrimmable>`, `<EnableAotAnalyzer>true</EnableAotAnalyzer>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, zero reflection, zero `MakeGenericType`.
  - Protocol & wire framing (`ClickHouseWireSession`, `ClickHouseWireWriter`, `ClickHouseWireReader`, `ClickHouseProtocolRevision`) supporting protocol revisions up to `54459` (`ClientRevision`) with capped `ServerHello` parsing (`effectiveRev = min(ClientRevision, serverRev)`), TLS (`SslStream` + custom CA PEM + SNI), multi-host failover (`Host=h1:9000,h2:9440`, IPv6), and uncompressed `Log`/`ProfileEvents` control packets.
  - Compression codecs: pure-managed `CityHash102` (ClickHouse v1.0.2 checksum), pooled block `Lz4BlockCodec`, `ZstdBlockCodec` (`ZstdSharp.Port`), and `ClickHouseCompressionMethod` (`None`, `Lz4`, `Zstd`) using 768 KiB flush chunks sized within `ArrayPool<byte>.Shared` buckets.
  - SQL-aware query parameter handling (`ClickHouseSqlParameters`, `ClickHouseParameterFormatter`): aliases query placeholders `{name:Type}` to `{__np_<name>:Type}` outside string literals, identifiers, and SQL comments so ClickHouse built-in setting names (`limit`, `offset`, etc.) never collide with `DB::Settings::toNameToNameMap()`, and falls back to `CAST(...)` literals when talking to pre-`54459` servers.
  - Strongly typed `IClickHouseColumnSource<T>` (`ClickHouseColumnSources`) eliminating boxing on batch writes (`TelemetryColumnBuffers`, `DimensionColumnBuffer`, `MeasureColumnBuffer`, `ClickHouseTenantAttributeWriter`, `ClickHouseReferenceAttributeWriter`).
- **Engine Cutover & Cluster/Cloud Support**:
  - Removed all `Octonica.ClickHouseClient` references across `src/`, `tests/`, `bench/`, and `Dockerfile`.
  - Enabled `EnableAotAnalyzer`, `EnableSingleFileAnalyzer`, `EnableRequestDelegateGenerator`, and `EnableConfigurationBindingGenerator` on `Nealytics.Engine.csproj`.
  - Updated `ClickHouseBatchWriter.GetSourceIdAsync` to accept `ReplicatedReplacingMergeTree` and `SharedReplacingMergeTree` alongside `ReplacingMergeTree`, and added `ClickHouseSchemaMigrator` tolerance for `MODIFY SETTING non_replicated_deduplication_window` / rollup `SETTINGS` error codes (`115`, `452`, `48`) on Cloud/Replicated databases.
