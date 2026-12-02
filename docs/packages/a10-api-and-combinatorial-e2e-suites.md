# Package A10: Real-Kestrel HTTP API Contract Suite & Combinatorial + NativeAOT End-to-End Suites

Date: 2026-12-02  
Category: **A (Correctness & resource safety)**  
Step Branch: `feat/correctness-and-safety-a10-api-and-combinatorial-e2e-suites`  
Supersedes: `B10` (`091a0a4`)

---

## 1. Objective & Outcome

Close the gap between unit/integration testing and full external black-box qualification across `Nealytics.Engine` by adding two dedicated test projects wired into `Nealytics.slnx`:

1. **`tests/Nealytics.Engine.Tests.Api/Nealytics.Engine.Tests.Api.csproj` (`460` Real-Kestrel API Contract Tests)**:
   - Boots a real out-of-process `Nealytics.Engine` Kestrel child process (`dotnet exec Nealytics.Engine.dll`) backed by an ephemeral isolated `Testcontainers.ClickHouse` (`25.3`, native TCP port `9000`) container—zero `TestServer`/`WebApplicationFactory` shortcuts and zero host port `127.0.0.1:9000` mutations.
   - Mounts all `55` HTTP endpoints simultaneously across `ApiEndpointInventoryAndAuthMatrixTests`, `ApiValidationProtocolAndInjectionMatrixTests`, and `ApiFormatCacheTenantAndMcpMatrixTests`:
     - Unauthenticated probes (`GET /health`, `GET /ready`, `GET /metrics` Prometheus).
     - Strict JWT auth & scope matrix across `17` protected endpoints × `8` failure modes (`MissingHeader`, `MalformedToken`, `WrongSigningKey`, `AlgNoneUnsigned`, `ExpiredToken`, `MissingTenantClaim`, `MissingProjectClaim`, `InsufficientScopeClaim` including MCP `-32003` JSON-RPC enforcement).
     - Strict `X-Project-Key` and `?k=` isolation across `34` key-protected routes × missing/unknown/public-scope/cross-project keys + `POST /api/v1/telemetry/admin/reload` (`X-Admin-Key`).
     - Protocol & policy validation: security response headers (`X-Content-Type-Options`, `X-Frame-Options`, `X-XSS-Protection`, `Referrer-Policy`), `Content-Encoding: gzip` request decompression, chunked transfers, oversized `413` recovery, `/validate` vs `/track` gate parity, query parameter bounds, and SQL-injection payload sweeps (`0` HTTP `500` responses).
     - Multi-format negotiation (`json`, `ndjson`, `csv`, `parquet` via `?format=` and weighted `Accept:` headers across `10` tabular analytics endpoints, `400`/`406` rejection, and `/sessions` JSON-only check), cross-tenant/cross-format `X-Nealytics-Cache` isolation, `TenantSet` (`tier:enterprise`), project-scoped OpenAPI 3.1, and all `7` MCP JSON-RPC 2.0 tools + `initialize` / `notifications/initialized` / `413` oversized rejection.

2. **`tests/Nealytics.Engine.Tests.EndToEnd/Nealytics.Engine.Tests.EndToEnd.csproj` (`180` Combinatorial & NativeAOT E2E Tests)**:
   - **`EngineCombinatorialMatrixEndToEndTests` (`120` `[Theory]` cases)**: runs `12` real `Nealytics.Engine` child processes (`IngestionExecutionPath`: `managed` | `custom` × `WalIoBackend`: `managed` | `io_uring` with startup `io_uring` verification × `ClickHouse`: `Compress=false` | `Lz4` | `Zstd`) against isolated ClickHouse `25.3`, executing `10` multi-subsystem E2E slices (`/track` + computed dimensions + formula metric, `/beacon` mixed microbatch, `gzip` NDJSON, RFC-4180 multiline CSV + quarantine, Parquet binary import -> `?format=parquet` roundtrip, `identify` stitching -> `/funnel` & `/retention`, `TenantSet`, `ReferenceTables` -> `SavedReport`, `ActorCohort` + `EventSegment` + `Rollup` `rollup`/`hybrid`/`raw` `/explain` & numerical parity, and filesystem `_SUCCESS.json` export with SHA-256 checksum).
   - **`UnifiedMultiSourceAndOutboundSinksEndToEndTests` (`50` cases)**: concurrently runs isolated `ClickHouse 25.3` + `apache/kafka:4.1.1` + `postgres:17-alpine` (`wal_level=logical`) + Kestrel mock S3/GCS/HTTP-Range/Azure-Blob/Webhook server, verifies all `12` ingestion routes/channels (`/track`, `/beacon`, NDJSON, CSV, Parquet, S3 chunk + duplicate retry + `PrefixSync`, GCS, HTTP `gzip` & `zstd`, Kafka default + mapped, PostgreSQL 17 `pgoutput` CDC events & reference tables), Quarantine -> `/admin/reload` -> replay recovery, all `4` wire formats, all `7` MCP tools, tenant isolation, and all `6` outbound sinks (`filesystem`, `s3`, `gcs`, `azure_blob`, `kafka`, and HMAC-SHA256 `webhook` + idempotent retry + `409` `/reconcile` state guard).
   - **`NativeAotBinaryCrashRecoveryReloadAndMultiVersionEndToEndTests` (`10` real NativeAOT ELF cases)**: compiles standalone `PublishAot=true` `Nealytics.Engine` binary (`0` `.dll`, `0` loose `.so`), checks ELF64 packaging + all CLI modes (`--validate-config` valid/invalid, `--export-openapi`, `--generate-sdk` across `csharp`/`ts`/`browser-js`, `--diff-config` exit codes `0`/`1`, `--healthcheck` up/down), proves `io_uring` WAL `SIGKILL` crash recovery (`50/50` exact zero-loss / zero-duplicate events with paused TCP proxy), verifies zero-downtime `SIGHUP` and HTTP `/admin/reload` schema evolution under live traffic, and executes full end-to-end workflows across ClickHouse `23.8-alpine`, `25.3`, and `26.11-alpine`.

---

## 2. Files Added / Modified

- `Nealytics.slnx` (added `tests/Nealytics.Engine.Tests.Api` and `tests/Nealytics.Engine.Tests.EndToEnd`)
- `tests/Nealytics.Engine.Tests.Api/Nealytics.Engine.Tests.Api.csproj` (new)
- `tests/Nealytics.Engine.Tests.Api/RealKestrelApiClusterFixture.cs` (new)
- `tests/Nealytics.Engine.Tests.Api/ApiEndpointInventoryAndAuthMatrixTests.cs` (new)
- `tests/Nealytics.Engine.Tests.Api/ApiValidationProtocolAndInjectionMatrixTests.cs` (new)
- `tests/Nealytics.Engine.Tests.Api/ApiFormatCacheTenantAndMcpMatrixTests.cs` (new)
- `tests/Nealytics.Engine.Tests.EndToEnd/Nealytics.Engine.Tests.EndToEnd.csproj` (new)
- `tests/Nealytics.Engine.Tests.EndToEnd/EngineCombinatorialMatrixEndToEndTests.cs` (new)
- `tests/Nealytics.Engine.Tests.EndToEnd/UnifiedMultiSourceAndOutboundSinksEndToEndTests.cs` (new)
- `tests/Nealytics.Engine.Tests.EndToEnd/NativeAotBinaryCrashRecoveryReloadAndMultiVersionEndToEndTests.cs` (new)
- `docs/packages/a10-api-and-combinatorial-e2e-suites.md` (new)
- `docs/packages/a10-api-and-combinatorial-e2e-suites-verification.md` (new)
- `docs/v2-vs-v3-engineering-comparison.md`
- `docs/work-packages.md`
