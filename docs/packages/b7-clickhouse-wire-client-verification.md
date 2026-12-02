# Package B7 Verification Ledger

## Functional & Regression Verification

- **Solution Build (`TreatWarningsAsErrors=true`)**: `0 Warning(s), 0 Error(s)` across all managed projects including Roslyn AOT, SingleFile, Trim, RequestDelegateGenerator, and ConfigurationBindingGenerator analyzers.
- **`Nealytics.ClickHouse.Tests`**: `29/29` passed (`CompressionAndProtocolTests`, `ConnectionStringAndWireTests` covering `CityHash102`, `Lz4BlockCodec`, `ZstdBlockCodec`, `ClickHouseCompressedFrame`, `ClickHouseTypeDescriptor`, `ClickHouseParameterFormatter`, `ClickHouseSqlParameters`, `ClickHouseConnectionStringBuilder`, and loopback TCP multi-host failover).
- **`Nealytics.Engine.Tests.Integration` (against ClickHouse `25.3.14.14`)**:
  - `NealyticsClickHouseClientIntegrationTests`: `10/10` passed (`None`, `Lz4`, `Zstd`, complex nested `Array`/`Tuple`/`Map`/`FixedString`/`Enum8`, parameter aliasing for `{limit:Int32}` / `{offset:Int32}`, connection reuse after `Code 60`, multi-endpoint failover, and `IsUnsupportedNonReplicatedSetting` checks).
  - `ReplayDeliveryIntegrationTests`, `RollupReadinessIntegrationTests`, `AnalyticsOutputFormatIntegrationTests`, `McpServerIntegrationTests`, `ClickHousePoolTests`, `ClickHousePoolLifecycleIntegrationTests`, `IngestAndQueryIntegrationTests`, `ParquetImportIntegrationTests` (`NEALYTICS_TEST_CLICKHOUSE_HTTP_PORT=8123`): passed cleanly against `25.3.14.14`.
  - Note: pre-existing `SuiteOwnsOnlyItsOwnDataTests` flags `AnalyticsOutputFormatIntegrationTests.cs: DROP TABLE` (pre-existing E11 temp-table cleanup line unrelated to B7/D14).
- **Zero-Octonica Check**: `rg -n "Octonica" src/ tests/ bench/ Dockerfile Nealytics.slnx` returned `0` matches.

## Head-to-Head Benchmark (`Octonica.ClickHouseClient 4.1.3` vs `Nealytics.ClickHouse` on ClickHouse `25.3.14.14`)

| Workload | Octonica p50 | `Nealytics.ClickHouse` p50 | Octonica Alloc/op | `Nealytics.ClickHouse` Alloc/op | Alloc Delta | `Nealytics.ClickHouse` Throughput |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `select_1_lz4` | 1.069 ms | 1.065 ms | 30,618 B | 8,949 B | -70.8% | 907.0 ops/s |
| `insert_1k_lz4` | 48.036 ms | 3.429 ms | 164,320 B | 36,015 B | -78.1% | 266,919.2 rows/s |
| `insert_10k_lz4` | 26.527 ms | 10.477 ms | 649,816 B | 504,050 B | -22.4% | 812,272.9 rows/s |
| `select_analytics_100g_lz4` | 15.039 ms | 16.965 ms | 70,366 B | 16,847 B | -76.1% | 1,151.4 ops/s |
| `select_10k_rows_lz4` | 15.795 ms | 12.895 ms | 4,983,575 B | 3,254,822 B | -34.7% | 760,229.7 rows/s |
| `select_1_none` | 0.731 ms | 0.824 ms | 20,193 B | 8,431 B | -58.2% | 1,213.1 ops/s |
| `insert_1k_none` | 44.039 ms | 2.914 ms | 91,832 B | 23,407 B | -74.5% | 337,884.0 rows/s |
| `insert_10k_none` | 29.498 ms | 7.016 ms | 477,561 B | 23,708 B | -95.0% | 1,464,795.1 rows/s |
| `select_analytics_100g_none` | 17.115 ms | 18.325 ms | 48,088 B | 15,295 B | -68.2% | 1,090.7 ops/s |
| `select_10k_rows_none` | 9.597 ms | 10.210 ms | 5,164,123 B | 2,891,368 B | -44.0% | 935,265.9 rows/s |
| `select_1_zstd` | — | 0.823 ms | — | 8,676 B | — | 1,185.7 ops/s |
| `insert_1k_zstd` | — | 3.399 ms | — | 34,250 B | — | 280,815.3 rows/s |
| `insert_10k_zstd` | — | 9.108 ms | — | 233,965 B | — | 1,069,101.0 rows/s |
| `select_analytics_100g_zstd` | — | 14.079 ms | — | 15,100 B | — | 1,399.9 ops/s |
| `select_10k_rows_zstd` | — | 8.885 ms | — | 2,814,101 B | — | 1,110,898.0 rows/s |

## Mutation Checks (`dotnet-stryker`)

- `stryker-config.b7-clickhouse.json` (`ClickHouseSqlParameters`, `ClickHouseParameterFormatter`, `ClickHouseCompressedFrame`, `ZstdBlockCodec`): `68.63%` mutation score across 344 tested mutants (`ClickHouseParameterFormatter` `83.1%`, `ZstdBlockCodec` `66.7%`, `ClickHouseSqlParameters` `64.7%`, `ClickHouseCompressedFrame` `61.5%`).
- `Archy`: `archy` binary not present on PATH in this environment (architecture tool unavailable; manual SOLID/vertical-slice compliance verified).
