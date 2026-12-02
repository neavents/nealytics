# Package D12 Verification Ledger: Built-In Scoped Read-Only MCP Server (`POST /api/v1/mcp`)

Date: 2026-12-02
Branch: `feat/developer-operator-tools-d12-readonly-mcp`
Environment: Linux `x86_64`, `libnealytics_wal.so` built with system `liburing`, ephemeral `clickhouse/clickhouse-server:25.3` (`1536m`).

## Verification Matrix & Results

1. **Source Style, Vocabulary & Architecture**:
   - Python zero-comment / zero-`var` / invalid-preprocessor check on `src/Nealytics.Engine` (excluding `obj/`/`bin/`): `STYLE_VIOLATIONS=0`.
   - `EngineSourceStyleTests`, `DomainVocabularyTests`, `ArchitectureTests`: `100%` pass inside full unit run.
2. **Release Build**:
   - `dotnet build Nealytics.slnx -c Release -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so`
   - Result: `0 Warning(s)`, `0 Error(s)`.
3. **Native WAL Suite (`Tests.Native`)**:
   - Result: `24/24` passed (`0` failed, `0` skipped).
4. **Full Unit Suite (`Tests.Unit --filter "Category!=PerformanceMeasurement"`)**:
   - Result: `4,556/4,556` passed (`0` failed, `0` skipped).
   - Whole-engine maintained source-only unit Cobertura (collected immediately prior to adding boundary assertions in unit test files only; `src/` unchanged): `87.90%` lines (`23,001/26,166`), `82.06%` branches (`11,826/14,412`).
   - `McpServerParanoidTests` verified opt-in default (`404`), `McpMaxRequestBytes` bounds (`4096..262144`), `ReloadCompatibilityGuard` & `ConfigDiffAnalyzer` topology diffs, strict `403 write_credential_rejected` across `X-Project-Key` / `?k=` / `X-Admin-Reload-Key` (alone and combined with valid Bearer JWT), `401`/`403`/`400`/`415`/`413` (both `Content-Length` and chunked non-seekable streams), JSON-RPC 2.0 envelope torture (`-32700`/`-32600`/`-32601`/`-32602`, notifications `202`), scope + `role=admin` `tools/list` filtering & `-32003` enforcement, single-tenant `arguments.tenant` anti-spoofing, `TenantQueryGate` `429 Retry-After: 1`, offline `describe_schema`, `explain_plan`, and argument/factory validation errors across all 7 tools.
5. **Real ClickHouse `25.3` Integration (`Tests.Integration` — Wave 5 Suite)**:
   - Filter: `FullyQualifiedName~OpenApiAndSdkIntegrationTests|FullyQualifiedName~ConfigDiffAndFixturesIntegrationTests|FullyQualifiedName~McpServerIntegrationTests`
   - Result: `3/3` passed (`0` failed, `0` skipped).
   - `McpServerIntegrationTests` exercised all 7 MCP tools end-to-end (`describe_schema` live counts, `query_saved_report` with reference join & params, `query_named_metric` with rollup & `previous_period`, `query_breakdown` with `tenant_set` + stitched cohort + `arguments.tenant` narrowing, `query_timeseries` including invalid IANA `tz` handling, `query_funnel` with `identities` stitching, and `explain_plan` selecting `hourly` rollup), cross-project isolation (`projA` vs `projB`), `AnalyticsResultCache` (`MISS` -> `HIT` -> `BYPASS` + instant eviction after `POST /api/v1/tenants/attributes` and `PUT /api/v1/telemetry/references/accounts`), and `QueryMaxRowsToRead = 1` returning `isError: true` (`query_budget_exceeded`).
6. **Combined Normalized D12 Cobertura (`965 / 982 = 98.27%` lines, `548 / 655 = 83.66%` branches)**:
   - `McpModels`: `100.00%` L (`24/24`).
   - `McpServerEndpoint`: `100.00%` L (`81/81`).
   - `McpToolDispatcher`: `98.06%` L (`860/877`), `83.66%` B (`548/655`).
7. **Wave 5 Diff-Mode Stryker (`stryker-config.wave5-devtools.json --since:wave5-base`)**:
   - Scope: `Features/OpenApiAndSdk/*.cs`, `Features/ConfigDiffAndFixtures/*.cs`, `Features/McpServer/*.cs` (`Standard`, `perTest`, `concurrency: 2`; unit filter `OpenApiAndSdkParanoidTests|ConfigDiffAndFixturesParanoidTests|McpServerParanoidTests`; `0` Wave 5 Safe Mode compile errors).
   - Diff totals: `2,730` tested (`1,073` Killed + `6` Timeout = `1,079` detected, `39.52%` of covered; `34.76%` of `3,104` valid including `374` `NoCoverage` live ClickHouse DDL/seed/query mutants exercised by Wave 5 integration suites rather than unit-only Stryker).
   - Component breakdown: `OpenApiEndpoint` `94.44%` (`17` Killed, `0` non-string survivors); `McpServerEndpoint` `87.10%` (`27` Killed, `0` non-string survivors); `OpenApiAndSdkCliRunner` `83.33%` (`89` Killed + `1` Timeout); `ConfigDiffAndFixturesCliRunner` `76.06%` covered (`52` Killed + `2` Timeout); `FixtureSuiteRunner` `61.29%` covered (`114` Killed / `186` covered, `216` ClickHouse `NoCoverage`); `SdkCodeGenerator` `41.42%` covered (`390` Killed + `1` Timeout); `McpToolDispatcher` `38.12%` covered (`304` Killed + `1` Timeout, `89` ClickHouse `NoCoverage`); `ConfigDiffAnalyzer` `31.89%` covered (`59` Killed); `ProjectOpenApiBuilder` `6.27%` covered (`21` Killed + `1` Timeout).
   - Survivor investigation: `986 / 1,651` (`59.7%`) of all unit survivors are `String mutation`s on OpenAPI descriptions, JSON-Schema prose, diagnostic messages, and emitted SDK source templates; remaining CLI missing-flag, inclusive `4096..262144` byte-cap boundary, exact `4096`-byte chunked/content-length boundary, and JSON-RPC notification `id` survivors were closed in `ConfigDiffAndFixturesParanoidTests` and `McpServerParanoidTests` (with full `4,556/4,556` unit + `3/3` integration re-verified afterward).
8. **Archy CLI Check**:
   - `archy verify` was unavailable in this environment (`command -v archy` returned non-zero / not installed).
