# Package D10: Project-Scoped OpenAPI 3.1 & SDK Generator CLI

Status: locally verified on `feat/developer-operator-tools-d10-openapi-and-sdk-codegen` (Linux `x86_64`, ClickHouse `25.3`).

## User-visible outcome

- **Authenticated Project-Scoped OpenAPI `3.1.0` (`GET /api/v1/openapi.json`)**:
  - Requires Bearer read JWT (`schema` scope) resolved via `ReadClaims.Resolve` with `Cache-Control: no-store`.
  - Generates deterministic OpenAPI `3.1.0` descriptions strictly scoped to the caller's resolved `ProjectContext`: declared dimensions (`String`, `LowCardinality`, `UInt64`, `Int64`, `DateTime`), measures (including `minimum`, `maximum`, and `x-server-only` metadata), tenant attributes, `C11` reference tables, named metrics, segments, actor cohorts, saved reports (including typed `param.<name>` parameters), breakdown/timeseries/funnel query contracts, and ingestion endpoints.
  - Never exposes schemas from sibling projects, internal storage settings, connection strings, signing secrets, or ingestion keys.
- **Offline OpenAPI Export & SDK Codegen CLI (`Program.cs`)**:
  - `--export-openapi [--project <id>] [--output <path>]`: validates full engine configuration via `ConfigurationValidationRunner.ValidateOptions` and emits deterministic OpenAPI `3.1.0` JSON atomically to `--output` or `stdout` (exit `0` on success, `1` on validation/CLI/IO failure with structured JSON on `stderr`).
  - `--generate-sdk --lang <ts|csharp|browser-js> [--project <id>] [--output <path>]`: generates zero-dependency, injection-safe typed SDKs scoped to the selected project:
    - `ts`: TypeScript strict union types, per-report parameter interfaces, and `NealyticsClient`.
    - `csharp`: Self-contained `Nealytics.GeneratedSdk` sealed DTOs + thread-safe `NealyticsSdkClient` (`System.Text.Json`, `HttpClient`, `CancellationToken`).
    - `browser-js`: Zero-dependency ESM `NealyticsBrowserTracker` with bounded queue (`fetch` + `sendBeacon`) excluding all `ServerOnly` measures.
