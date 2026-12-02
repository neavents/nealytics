# Package B9: `Nealytics.ClickHouse` Paranoid Wire Test Suite & Edge Hardening

## Goal

Elevate `Nealytics.ClickHouse` test qualification to space-engineering depth across every compression frame, binary primitive, parameter rewriter rule, type descriptor, `DateTime64` precision, column encoder/reader path, TLS/TCP loopback lifecycle, and ADO.NET API contract, while fixing subtle edge bugs exposed under adversarial and matrix testing.

## Delivered Scope

- **Wire & Type Hardening (`src/Nealytics.ClickHouse/`)**:
  - Fixed CLR array covariance hazards in `ClickHouseBlockEncoder.WrapRawValue` ([ClickHouseColumnWriter.cs](../../src/Nealytics.ClickHouse/Types/ClickHouseColumnWriter.cs)) by guarding `uint[]`, `int[]`, `long[]`, `ulong[]`, and `byte[]` with exact `arr.GetType() == typeof(...)` runtime checks (preventing `int[]` from matching `uint[]`, `ulong[]` from matching `long[]`, and `sbyte[]` from matching `byte[]`).
  - Added UTF-8 byte-length overflow enforcement (`Encoding.UTF8.GetByteCount`) and `FixedString`/`Nullable(FixedString)` support to `StringColumnSource` and `NullableStringColumnSource`.
  - Extended `ClickHouseTimeMath` ([ClickHouseColumnValues.cs](../../src/Nealytics.ClickHouse/Types/ClickHouseColumnValues.cs)) to full `DateTime64(0..9)` support (`10ns` and `1ns` scales alongside `0..7`).
  - Hardened `ClickHouseTypeDescriptor` ([ClickHouseTypeDescriptor.cs](../../src/Nealytics.ClickHouse/Types/ClickHouseTypeDescriptor.cs)) with consecutive-backslash quote detection, unclosed quote/parenthesis rejection, backticked tuple element names, `FixedString > 0`, non-empty `Tuple`, `DateTime64(0..9)`, `Decimal` precision/scale bounds, and `Enum8`/`Enum16` integer range validation.
  - Hardened `ClickHouseConnectionStringBuilder` (strict `AllowInvalidServerCertificate` boolean parsing, malformed IPv6 bracket/port validation, lossless `ToString()` serialization) and `ClickHouseColumnReader` (`LowCardinality` dictionary size/index bounds checks and monotonic `Array` cumulative offset checks).
- **Space-Grade Paranoid Test Suites (`tests/Nealytics.ClickHouse.Tests/`)**:
  - [CompressionAndCodecParanoidTests.cs](../../tests/Nealytics.ClickHouse.Tests/CompressionAndCodecParanoidTests.cs): `CityHash102` bit-avalanche across all length regimes, `Lz4BlockCodec` extended literals/matches, overlapping RLE, chained `secondToken` matches, 64 KiB window boundaries, and 13 corrupt decompression/compressed-frame checks over 1-byte `TrickleReadStream`.
  - [WirePrimitivesAndSqlParametersParanoidTests.cs](../../tests/Nealytics.ClickHouse.Tests/WirePrimitivesAndSqlParametersParanoidTests.cs): `ClickHouseWireWriter`/`Reader` growth, `> 768 KiB` multi-frame compressed splitting/reading, `> 64 KiB` UTF-8 strings, malformed `VarUInt`/`string` lengths, all 17 parameter types, and SQL lexer/quote/comment escaping.
  - [TypeDescriptorAndTimeMathParanoidTests.cs](../../tests/Nealytics.ClickHouse.Tests/TypeDescriptorAndTimeMathParanoidTests.cs): complete scalar/complex descriptor matrix, 35 malformed descriptor rejections, and `DateTime64(0..9)` pre/post-epoch math checks.
  - [ColumnEncoderAndReaderParanoidTests.cs](../../tests/Nealytics.ClickHouse.Tests/ColumnEncoderAndReaderParanoidTests.cs): all 23 `ClickHouseColumnSources`, `WrapRawValue` array/segment/covariance checks, all 11 nullable sources, `LowCardinality` >256 `UInt16` dictionary transition, nested `Tuple`/`Array`/`Map`/`Sparse`, and wire corruption rejection.
  - [AdoAndLoopbackSessionParanoidTests.cs](../../tests/Nealytics.ClickHouse.Tests/AdoAndLoopbackSessionParanoidTests.cs): in-process loopback TCP & ephemeral CA/SAN TLS (`SslStream`), legacy vs modern revisions, nested `ServerHello` exceptions, interleaved `Progress`/`ProfileInfo`/`TableColumns`/`Log`/`Totals`/multi-block streaming, early reader drain, fatal error `26` vs non-fatal `60`, and `ClickHouseColumnWriter` lifecycle.
  - [WireMatrixParanoidTests.cs](../../tests/Nealytics.ClickHouse.Tests/WireMatrixParanoidTests.cs): systematic parameter matrices across `SslMode`, compression aliases, reserved SQL setting names, `ClickHouseDbType`, integer/float narrowing overflows, `Decimal` scales, `Sparse` `DateTime64(0..7)` & enums, and historical protocol revisions `54_058..54_465`.
- **Engineering Reference Document**:
  - Saved [v2-vs-v3-engineering-comparison.md](../v2-vs-v3-engineering-comparison.md) comparing `v2` (`main`) through `D13` / `D14` / `D15 NativeAOT` / `B9`.
