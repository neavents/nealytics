# Package B8 Verification Ledger

## Functional & Multi-Version Verification

- **Solution Build (`TreatWarningsAsErrors=true`)**: `0 Warning(s), 0 Error(s)` across all 7 projects.
- **`Nealytics.ClickHouse.Tests`**: `48/48` passed (`0` skipped), adding `SparseColumnWireTests` (all scalar/decimal/date/UUID/string/enum/nullable/LowCardinality/array/map/nested-tuple sparse types, 100%-default and 100%-dense regimes, 100,000-row forward/backward/random cursor stress, `None`/`Lz4`/`Zstd` blocks, malformed wire rejection, and `Progress` revisions `54_459–54_465`).
- **Focused `Nealytics.Engine.Tests.Unit` (`MultiVersionClickHouseTests|EngineSourceStyleTests|ArchitectureTests|DomainVocabularyTests`)**: passed (`MultiVersionClickHouseTests` `17/17` covering `ClickHouseServerVersion.Parse`, capability SQL builders, mock legacy `delivery_ledger` replay deduplication, capability probe fallback paths, and single-line/multi-line `TTL` AST parsing; full solution unit + Cobertura pass runs with D15 at Wave 7 completion).
- **Live ClickHouse Integration (`23.8-alpine`, `25.3`, `26.11-alpine`)**:
  - `ClickHouseMultiVersionAndSparseIntegrationTests` + `NealyticsClickHouseClientIntegrationTests` + `ReplayDeliveryIntegrationTests`: `20/20` passed (`0` skipped). Verified live `5,000`-row `serialization_kind = 'Sparse'` round-trips across `None`/`Lz4`/`Zstd` on ClickHouse `25.3`, and full engine schema migration + ambiguous-commit crash recovery + dependent Materialized View deduplication + `Zstd` sparse reads on both ClickHouse `23.8-alpine` and ClickHouse `26.11-alpine`.
  - `SuiteOwnsOnlyItsOwnDataTests`: confirmed zero new `DROP TABLE` / `TRUNCATE TABLE` offenders introduced (`ClickHouseMultiVersionAndSparseIntegrationTests` uses isolated temporary databases; only pre-existing `AnalyticsOutputFormatIntegrationTests.cs: DROP TABLE` fails that scan).
- **Stryker Mutation Checks**: skipped per explicit owner instruction for this wave.
