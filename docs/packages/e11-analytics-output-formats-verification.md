# Package E11 verification ledger — streaming multi-format analytics output

Package brief: [E11 analytics output formats](e11-analytics-output-formats.md) on `feat/integrations-e11-analytics-output-formats`.

## Scope verified

- Referenced pure-managed `ZstdSharp.Port` `0.7.3` (embedded MIT license `licenses/ZstdSharp.LICENSES.txt`) and implemented a zero-reflection, pooled-buffer Apache Parquet v1 + Snappy/Zstd/Gzip codec (`ThriftCompactCodec`, `SnappyBlockCodec`, `ParquetSchema`, `ParquetRleCodec`, `ParquetStreamWriter`, `ParquetFileReader`) under `Infrastructure/Serialization/Parquet/`.
- Implemented `?format=json|ndjson|csv|parquet` and `Accept` `q`-weight negotiation in `AnalyticsOutputNegotiation` (`AnalyticsOutputFormat.cs`), `TabularOutputWriter`, and `AnalyticsTabularProjections` across all 10 tabular analytics endpoints (`GetEventTimeSeries`, `GetBreakdown`, `GetPivot`, `GetSavedReport`, `GetNamedMetric`, `GetTopEvents`, `GetActiveUsers`, `GetFunnel`, `GetRetention`, `GetDistribution`).
- Added output format token isolation (`\u0000accept_format`) into `AnalyticsQueryGovernanceMiddleware.BuildCacheKeyCore` so `Accept: text/csv` and `Accept: application/json` never collide in `AnalyticsResultCache`, and added `"format"` to `SavedReportRequestFactory.UnsupportedParameter`.

## Checks run

- Source style check (`0` comments, `0` `var` across maintained `src/Nealytics.Engine/**/*.cs`): **passed**.
- Release build (`dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true -m:1 /nr:false -p:UseSharedCompilation=false`): **0 Warning(s), 0 Error(s)**.
- Native suite (`Tests.Native` with `libnealytics_wal.so`): **24/24 passed** (`0` failed, `0` skipped).
- Full unit suite + Cobertura (`Tests.Unit --filter "Category!=PerformanceMeasurement"`, including `AnalyticsOutputFormatParanoidTests`, `ArchitectureTests`, and `EngineSourceStyleTests`): **4,406/4,406 passed** (`0` failed, `0` skipped).
- Cobertura coverage (`Nealytics.Engine` Unit run): whole-engine **28,562/37,203 lines (`76.77%`)**, **9,791/12,592 branches (`77.75%`)**, including **100.00% L / 100.00% B** on `AnalyticsQueryGovernanceMiddleware`, `TabularTable`, `TabularHttpResult`, and `WriteParquetAsync`; `91.41%` L on `AnalyticsTabularProjections`; `89.65%–100.00%` L on `ParquetStreamWriter`.
- Real-dependency ClickHouse `25.3` integration (`AnalyticsOutputFormatIntegrationTests|RichAnalyticsIntegrationTests|NamedMetricIntegrationTests`): **91/91 passed** (`0` failed, `0` skipped), confirming cache isolation between `Accept: application/json` and `Accept: text/csv`, NDJSON/CSV streaming on Saved Reports & TimeSeries, and binary interoperability feeding Nealytics-emitted `?format=parquet` output directly into ClickHouse `INSERT INTO ... FORMAT Parquet`.

## Deferred / unavailable checks

- **Wave 3 diff-mode Stryker**: batched once at Wave 3 completion (`E13`, `--since:487daae9`).
- **Benchmarks / performance measurements**: stopped per owner rule (`2026-10-30`).
- **Platform / CLI gaps**: `linux-arm64`, remote CI, and `archy` CLI remain unrun/unavailable.
