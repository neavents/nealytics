# Package B9 Verification Ledger

## Build, NativeAOT, Style, Coverage & Live Integration Verification

- **Strict Solution Build (`dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true`)**: `Build succeeded. 0 Warning(s), 0 Error(s)` across all 7 projects.
- **Standalone NativeAOT Publish (`dotnet publish src/Nealytics.ClickHouse/Nealytics.ClickHouse.csproj -c Release -r linux-x64 -p:PublishAot=true -p:TreatWarningsAsErrors=true`)**: `Generating native code` completed with `0` ILC / trim / AOT warnings or errors.
- **`Nealytics.ClickHouse.Tests` (`-c Release -p:TreatWarningsAsErrors=true`)**:
  - **`325/325` Passed (`0` failed, `0` skipped, `495 ms`)** across `CompressionAndProtocolTests`, `ConnectionStringAndWireTests`, `SparseColumnWireTests`, `CompressionAndCodecParanoidTests`, `WirePrimitivesAndSqlParametersParanoidTests`, `TypeDescriptorAndTimeMathParanoidTests`, `ColumnEncoderAndReaderParanoidTests`, `AdoAndLoopbackSessionParanoidTests`, and `WireMatrixParanoidTests`.
- **Cobertura Coverage Across `src/Nealytics.ClickHouse/`**:
  - **Overall**: **`95.84%` lines (`3,251 / 3,392`)**, **`91.51%` branches (`2,147 / 2,346`)** (up from `59.87%` L / `49.41%` B in `B8`).
  - **14 files at `100.0%` line coverage**: `Ado/ClickHouseParameter.cs` (`84/84`), `ClickHouseConnectionStringBuilder.cs` (`197/197`), `Compression/CityHash102.cs` (`122/122`), `Compression/ClickHouseCompressedFrame.cs` (`111/111`), `Compression/Lz4BlockCodec.cs` (`167/167`), `Compression/ZstdBlockCodec.cs` (`22/22`), `Exceptions/ClickHouseException.cs` (`7/7`), `Exceptions/ClickHouseServerException.cs` (`10/10`), `Protocol/ClickHouseParameterFormatter.cs` (`58/58`), `Protocol/ClickHouseSqlParameters.cs` (`132/132`), `Protocol/ClickHouseWireWriter.cs` (`115/115`), `Types/ClickHouseBlock.cs` (`16/16`), `Types/ClickHouseNullableColumnSources.cs` (`127/127`), `Types/ClickHouseTypeDescriptor.cs` (`179/179`).
  - Remaining files: `Types/ClickHouseColumnWriter.cs` `98.9%` (`353/357`), `Ado/ClickHouseConnection.cs` `96.8%` (`90/93`), `IO/ClickHouseWireSession.cs` `92.9%` (`289/311`), `Types/ClickHouseColumnValues.cs` `92.6%` (`497/537`), `Protocol/ClickHouseWireReader.cs` `92.3%` (`144/156`), `Types/ClickHouseColumnReader.cs` `92.3%` (`275/298`), `Ado/ClickHouseDataReader.cs` `90.4%` (`132/146`), `Ado/ClickHouseCommand.cs` `88.0%` (`73/83`), `Ado/ClickHouseColumnWriter.cs` `79.7%` (`51/64`).
- **Engine Style, Domain Vocabulary, Architecture & Multi-Version Unit Checks**:
  - `Nealytics.Engine.Tests.Unit` (`EngineSourceStyleTests|DomainVocabularyTests|ArchitectureTests|MultiVersionClickHouseTests`): **`880/880` Passed (`0` skipped)**, confirming zero comments and zero `var` across all edited `src/Nealytics.ClickHouse/**` files.
- **Live ClickHouse Integration Sanity (`clickhouse/clickhouse-server:25.3`, `NEALYTICS_TEST_CLICKHOUSE_HTTP_PORT=8123`)**:
  - `NealyticsClickHouseClientIntegrationTests|ClickHouseMultiVersionAndSparseIntegrationTests`: **`15/15` Passed (`0` skipped)**.
- **Stryker Mutation Checks & `archy`**:
  - Stryker skipped per explicit owner instruction (`"Do not run Stryker for them"`).
  - `archy` CLI unavailable locally (`NO_ARCHY`).
