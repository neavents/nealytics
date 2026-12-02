# Package A10 Verification Ledger

## Build, Real-Kestrel API Suite, Combinatorial + NativeAOT E2E & Governance Checks

- **Strict Full-Solution Build (`dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true`)**:
  - **`Build succeeded. 0 Warning(s), 0 Error(s)`** across all `9` MSBuild projects in the solution graph (`Nealytics.ClickHouse`, `Nealytics.Engine`, `Nealytics.Engine.Bench` transitive, `Nealytics.ClickHouse.Tests`, `Nealytics.Engine.Bench.Tests`, `Nealytics.Engine.Tests.Api`, `Nealytics.Engine.Tests.EndToEnd`, `Nealytics.Engine.Tests.Integration`, and `Nealytics.Engine.Tests.Unit`).
- **`Nealytics.Engine.Tests.Api` (`dotnet test tests/Nealytics.Engine.Tests.Api/Nealytics.Engine.Tests.Api.csproj -c Release -p:TreatWarningsAsErrors=true --no-build`)**:
  - **`460 / 460` Passed (`0` failed, `0` skipped, `2 s`)** against a live out-of-process `Nealytics.Engine` Kestrel child process and isolated `clickhouse/clickhouse-server:25.3` container (`55`-endpoint auth/scope matrix, security headers, gzip/chunked/413 HTTP protocol handling, injection matrix, format/cache/TenantSet negotiation, and all `7` MCP tools).
- **`Nealytics.Engine.Tests.EndToEnd` (`dotnet test tests/Nealytics.Engine.Tests.EndToEnd/Nealytics.Engine.Tests.EndToEnd.csproj -c Release -p:TreatWarningsAsErrors=true --no-build`)**:
  - **`180 / 180` Passed (`0` failed, `0` skipped, `3 m 41 s`)**:
    - `EngineCombinatorialMatrixEndToEndTests`: **`120 / 120`** across all `12` Engine execution configurations (`managed`/`custom` × `managed`/`io_uring` × `None`/`Lz4`/`Zstd`) × `10` E2E slices.
    - `UnifiedMultiSourceAndOutboundSinksEndToEndTests`: **`50 / 50`** across ClickHouse `25.3` + Apache Kafka `4.1.1` + PostgreSQL `17-alpine` (`wal_level=logical`) + S3/GCS/HTTP/Azure/Webhook mock server, verifying `12` ingestion paths, Quarantine -> `/admin/reload` -> replay, `PrefixSync`, MCP, `4` formats, and all `6` outbound sinks.
    - `NativeAotBinaryCrashRecoveryReloadAndMultiVersionEndToEndTests`: **`10 / 10`** publishing standalone `PublishAot=true` `Nealytics.Engine` ELF64 binary (`0` `.dll`, `0` loose `.so`), testing CLI modes (`csharp`/`ts`/`browser-js` SDKs, `--validate-config`, `--export-openapi`, `--diff-config`, `--healthcheck`), `io_uring` `SIGKILL` WAL crash recovery (`50/50` exact zero-loss / zero-duplicate events), `SIGHUP` + `/admin/reload` under concurrent load, and full E2E across `clickhouse/clickhouse-server:23.8-alpine`, `25.3`, and `26.11-alpine`.
- **Engine Source Style, Domain Vocabulary & Architecture Checks (`dotnet test tests/Nealytics.Engine.Tests.Unit/Nealytics.Engine.Tests.Unit.csproj -c Release -p:TreatWarningsAsErrors=true --no-build --filter "FullyQualifiedName~EngineSourceStyleTests|FullyQualifiedName~DomainVocabularyTests|FullyQualifiedName~ArchitectureTests"`)**:
  - **`867 / 867` Passed (`0` failed, `0` skipped, `1 s`)**.
- **Container & Host Cleanliness Audit**:
  - `docker ps -a --filter "label=nealytics.scope"`: empty (`0` leftover Testcontainers containers).
  - Host ClickHouse `127.0.0.1:9000` untouched (`tests/Nealytics.Engine.Tests.Api` and `tests/Nealytics.Engine.Tests.EndToEnd` exclusively use isolated ephemeral Testcontainers instances).
- **Stryker Mutation Checks, Benchmarking & `archy`**:
  - Benchmarking/load sweeps remain halted per owner rule (`AGENTS.md` 2026-10-30).
  - Stryker skipped (`Tests.Api` / `Tests.EndToEnd` contain zero `src/**` production code edits and Stryker was excluded per earlier owner instruction).
  - `archy` CLI unavailable locally (`NO_ARCHY`).
