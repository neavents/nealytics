# Package D10 Verification Ledger: Project-Scoped OpenAPI 3.1 & SDK Generator CLI

Date: 2026-12-02
Branch: `feat/developer-operator-tools-d10-openapi-and-sdk-codegen`
Environment: Linux `x86_64`, `libnealytics_wal.so` built with system `liburing`, `node v24.11.1`, ephemeral `clickhouse/clickhouse-server:25.3` (`1536m`).

## Verification Matrix & Results

1. **Source Style & Domain Vocabulary**:
   - Python zero-comment & zero-`var` check on `src/Nealytics.Engine` (excluding `obj/`/`bin/`): `STYLE_VIOLATIONS=0`.
   - `DomainVocabularyTests`, `ArchitectureTests`, `EngineSourceStyleTests`: `100%` pass.
2. **Release Build**:
   - `dotnet build Nealytics.slnx -c Release --no-restore -p:TreatWarningsAsErrors=true -m:1 /nr:false -p:UseSharedCompilation=false -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so`
   - Result: `0 Warning(s)`, `0 Error(s)`.
3. **Native WAL Suite (`Tests.Native`)**:
   - Result: `24/24` passed (`0` failed, `0` skipped).
4. **Full Unit Suite (`Tests.Unit --filter "Category!=PerformanceMeasurement"`)**:
   - Result: `4,529/4,529` passed (`0` failed, `0` skipped).
   - Whole-engine maintained source-only Cobertura: `89.14%` lines (`21,702/24,346`), `84.07%` branches (`11,106/13,210`).
   - `OpenApiAndSdkParanoidTests` verified CLI flag validation & exit codes (`0`/`1`), atomic file output, multi-project isolation, secret exclusion, hostile C#/JS keyword escaping compiled in-memory with Roslyn `CSharpCompilation` (`WarningLevel = 4`, `ReportDiagnostic.Error`, `0` diagnostics) + live `NealyticsSdkClient.TrackAsync` loopback execution, `node --check` validation of generated `browser-js` omitting `ServerOnly` measures, and full HTTP `GET /api/v1/openapi.json` auth/scope/tenant/project matrix (`401`/`403`/`400`/`200`, `Cache-Control: no-store`).
5. **Real ClickHouse `25.3` Integration (`Tests.Integration`)**:
   - Filter: `FullyQualifiedName~OpenApiAndSdkIntegrationTests`
   - Result: `1/1` passed (`0` failed, `0` skipped) — verified out-of-process CLI invocation of `--export-openapi` and `--generate-sdk` (`csharp`/`ts`/`browser-js`), live `GET /api/v1/openapi.json` project isolation, ingestion into ClickHouse `25.3`, and named-metric + parameterized saved-report execution matching OpenAPI routes.
6. **Combined Normalized D10 Cobertura (`1,024 / 1,038 = 98.65%` lines, `87.95%` branches)**:
   - `100.0%`: `OpenApiDocumentModels`, `OpenApiEndpoint`.
   - `99.5%`: `ProjectOpenApiBuilder`; `99.0%`: `OpenApiAndSdkCliRunner`; `97.7%`: `SdkCodeGenerator`.
   - Wave 5 diff-mode Stryker runs at the end of Wave 5 (`D12`).
