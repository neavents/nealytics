# Package B10: Public OSS Full Type Parity & Tier-4 Aerospace 3,262-Test Torture, Fuzz, Chaos & Differential Oracle Suite

Date: 2026-12-02  
Category: **B (Ingestion performance & standalone OSS driver extraction readiness)**  
Step Branch: `feat/ingestion-performance-b10-oss-types-and-torture-suite`  
Supersedes: `B9` (`f63335d`)

---

## 1. Objective & Outcome

Elevate `Nealytics.ClickHouse` to **public OSS flagship database driver readiness**:

1. **Full Public OSS Type Parity (Read + Write + Sparse + Query Parameters + NativeAOT)**:
   - First-class binary wire read, zero-reflection column write, sparse default/non-default decoding, typed array unboxing, `ClickHouseDataReader` typed accessors, and parameterized query formatting (`{name:Type}` both protocol wire >= `54_459` and legacy inline cast revisions) for:
     - `IPv4` / `IPv6` (`System.Net.IPAddress`, including IPv4-mapped IPv6 handling & exact little-endian UInt32 IPv4 / 16-byte network-order IPv6 layouts).
     - `Int128` / `UInt128` (`System.Int128`, `System.UInt128`, including `Nullable(...)` and checked cross-width numeric conversions).
     - `Date` / `Date32` (`System.DateOnly`, `DateTime`, `DateTimeOffset`, enforcing ClickHouse `Date` `[1970-01-01..2149-06-06]` and `Date32` `[1900-01-01..2299-12-31]` range checks).
     - `Bool` / `bool?`, `Int8` / `sbyte?`, `UInt16`, `Int16`, `Decimal` (non-null), `Nullable(Guid)`, `Nullable(DateTime)`.
     - `Enum8` / `Enum16` writes from both string labels (`StringColumnSource`, `NullableStringColumnSource`) and integer keys (`Int8ColumnSource`, `Int16ColumnSource`, `Int32ColumnSource`) with upfront schema enum-map validation.
   - Zero-reflection composite writers in `ClickHouseCompositeColumnSources`: `Array`, nested `Array(Array(T))`, `Map`, and `Tuple` (`ArrayColumnSource`, `MapColumnSource`, `TupleColumnSource`, `ClickHouseColumnSources.Array<T>`, `Map<TKey, TValue>`, `Tuple`), plus a critical bugfix in `ClickHouseColumnReader.ReadPrefixAsync` (`case ClickHouseTypeKind.Map`) so nested `Map(LowCardinality(...), LowCardinality(...))` columns read matching key/value dictionary version prefixes before map offsets.
   - Expanded CLR primitive array covariance guards in `ClickHouseBlockEncoder.WrapRawValue` (`when arr.GetType() == typeof(...)`) across `byte[]`/`sbyte[]`, `ushort[]`/`short[]`, `uint[]`/`int[]`, `ulong[]`/`long[]`, and `UInt128[]`/`Int128[]`.

2. **Tier-4 Aerospace Torture, Fuzz, Socket Chaos & Live Differential Oracle Suite (`3,262` Tests)**:
   - **`PublicOssTypesAndCompositesTests`**: full OSS scalar/composite roundtrips, sparse defaults, typed `DataReader` accessors, covariance distinctions, parameter formatting, and error-path bounds.
   - **`ProtocolAndCodecFuzzTortureTests`**: exhaustive `0 .. Length - 1` byte-cut prefix truncation sweep across plain, `Lz4`, `Zstd`, `MethodNone`, `Sparse`, `ServerHello`, and nested `ServerException` frames (`~1,400+` cut points), plus `200`-seed inner-payload mutation fuzzer with recomputed `CityHash128` checksums penetrating directly into `Lz4`/`Zstd`/`Sparse`/`VarUInt` decoders.
   - **`CartesianWireTortureMatrixTests`**: `1,221`-case Cartesian matrix (`37` column schemas × `3` compression modes × `4` row counts × `Full`/`1-byte Trickle`/`13-byte Prime` chunking streams) plus multi-frame `> 768 KiB` `Lz4` & `Zstd` `137`-byte prime-chunked stream decodes.
   - **`SocketChaosAndPoolSafetyTests`**: `72`-case parameterized loopback TCP `FIN` and `RST` (`LingerState(true, 0)`) fault injection across every handshake/SELECT/INSERT/drain phase, `CommandTimeout` & `CancellationToken` chaos, and a 50-turn single-socket persistent session reuse torture mixing full SELECTs, Row-0 early-dispose drains, server errors (`code 60`), pings, parameterized queries, and binary INSERTs.
   - **`ClickHouseDifferentialOracleIntegrationTests`** (`tests/Nealytics.Engine.Tests.Integration/`): live ClickHouse `25.3` end-to-end differential oracle inserting `1,000` seeded adversarial/boundary rows across `38` columns (`None`, `Lz4`, `Zstd`) over TCP, verifying server truth independently over HTTP `8123` (`FORMAT JSONEachRow` + `groupBitXor(cityHash64(...))`), verifying binary reads, `5,000`-row sparse `IPv4`/`IPv6`/`Int128`/`UInt128`/`Date32`/`Enum8`/`Tuple` columns, and live query parameters.

---

## 2. Files Added / Modified

- `src/Nealytics.ClickHouse/Ado/ClickHouseDbType.cs`
- `src/Nealytics.ClickHouse/Ado/ClickHouseDataReader.cs`
- `src/Nealytics.ClickHouse/Protocol/ClickHouseParameterFormatter.cs`
- `src/Nealytics.ClickHouse/Protocol/ClickHouseSqlParameters.cs`
- `src/Nealytics.ClickHouse/Types/ClickHouseTypeDescriptor.cs`
- `src/Nealytics.ClickHouse/Types/ClickHouseColumnReader.cs`
- `src/Nealytics.ClickHouse/Types/ClickHouseColumnValues.cs`
- `src/Nealytics.ClickHouse/Types/ClickHouseColumnWriter.cs`
- `src/Nealytics.ClickHouse/Types/ClickHouseNullableColumnSources.cs`
- `src/Nealytics.ClickHouse/Types/ClickHouseExtendedScalarSources.cs` (new)
- `src/Nealytics.ClickHouse/Types/ClickHouseCompositeColumnSources.cs` (new)
- `tests/Nealytics.ClickHouse.Tests/ColumnEncoderAndReaderParanoidTests.cs`
- `tests/Nealytics.ClickHouse.Tests/WirePrimitivesAndSqlParametersParanoidTests.cs`
- `tests/Nealytics.ClickHouse.Tests/SparseColumnWireTests.cs`
- `tests/Nealytics.ClickHouse.Tests/PublicOssTypesAndCompositesTests.cs` (new)
- `tests/Nealytics.ClickHouse.Tests/ProtocolAndCodecFuzzTortureTests.cs` (new)
- `tests/Nealytics.ClickHouse.Tests/CartesianWireTortureMatrixTests.cs` (new)
- `tests/Nealytics.ClickHouse.Tests/SocketChaosAndPoolSafetyTests.cs` (new)
- `tests/Nealytics.Engine.Tests.Integration/ClickHouseDifferentialOracleIntegrationTests.cs` (new)
