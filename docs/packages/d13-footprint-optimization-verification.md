# D13 Verification Ledger — Footprint & Container Optimization

Branch: `feat/developer-operator-tools-d13-footprint-optimization` (branched from `feat/developer-operator-tools` at `0fc48cc`)

## Architecture / Preflight Check

- `command -v archy`: `ARCHY_UNAVAILABLE` (recorded accurately).

## Test, Build & Mutation Verification

1. **Style & Domain Vocabulary Checks**:
   - `EngineSourceStyleTests` and `DomainVocabularyTests` passed (`0` violations; zero comments and zero `var` in engine C#, zero comments in `.csproj` and `Dockerfile`).
2. **Strict Solution Build & Publish**:
   - `dotnet build Nealytics.slnx -c Release --no-incremental -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/tmp/nealytics-native/libnealytics_wal.so` -> `0 Warning(s)`, `0 Error(s)`.
   - `dotnet publish src/Nealytics.Engine/Nealytics.Engine.csproj -c Release -r linux-x64 --self-contained true -p:TreatWarningsAsErrors=true -p:NealyticsNativeLibrary=/var/tmp/d13-native/libnealytics_wal.so -o /var/tmp/d13-pub` -> `0 Error(s)` (partial framework trimming + `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>` + `<SuppressTrimAnalysisWarnings>true</SuppressTrimAnalysisWarnings>` + `<TrimmerRootAssembly Include="Nealytics.Engine" />`).
3. **Native WAL Suite**:
   - `LD_LIBRARY_PATH=/tmp/nealytics-native dotnet test tests/Nealytics.Engine.Tests.Native/Nealytics.Engine.Tests.Native.csproj -c Release --no-build` -> **`24/24` Passed**.
4. **Full Unit Suite + Cobertura Coverage**:
   - `LD_LIBRARY_PATH=/tmp/nealytics-native dotnet test tests/Nealytics.Engine.Tests.Unit/Nealytics.Engine.Tests.Unit.csproj -c Release --filter "Category!=PerformanceMeasurement" --collect:"XPlat Code Coverage"` -> **`4,593/4,593` Passed** (`0` failed, `0` skipped).
   - Targeted post-edit invariant rerun (`FootprintAndHealthCheckParanoidTests|EngineSourceStyleTests|DomainVocabularyTests`): **`825/825` Passed**.
   - Cobertura coverage (`coverage.cobertura.xml`):
     - Whole-engine assembly aggregate: `77.94%` line (`52,670/67,570`), `68.22%` branch (`16,002/23,454`).
     - `HealthCheckCliRunner.cs`: **`100.00%` line / `100.00%` branch** (`0` uncovered lines).
     - `GetAnalyticsPlanEndpoint.cs`: **`100.00%` line / `100.00%` branch**.
     - `GetNamedMetricEndpoint.cs`: `94.87%` outer / `100.00%` async handler (`100%` branch in outer, `83.33%` branch in handler).
     - `GetSavedReportEndpoint.cs`: `95.65%` outer / `100.00%` async handler (`100%` branch in outer, `87.50%` branch in handler).
5. **Diff-Mode Stryker (`tests/Stryker/stryker-config.d13-footprint.json --since:d13-base`)**:
   - Score: **`95.50%`** (`191` killed, `7` survived, `2` NoCoverage out of `200` scoped mutants).
   - `HealthCheckCliRunner.cs`: **`107` killed, `1` survived (`99.07%`)**, `0` NoCoverage (the single survivor is `SocketsHttpHandler.UseCookies = false -> true`, equivalent for stateless `/health` HTTP probes).
   - `McpToolDispatcher.HasForbiddenCredential` (lines 56–62): **`8/8` killed (`100.00%`)**.
   - Edited `Results.Json(..., TelemetryAotContext.RelaxedString, ...)` lines in `GetAnalyticsPlanEndpoint.cs`, `GetNamedMetricEndpoint.cs`, and `GetSavedReportEndpoint.cs`: `0` survivors (the `6` survived string mutations and `2` NoCoverage format blocks in those endpoint files are pre-existing unchanged lines).
6. **Real ClickHouse `25.3` Integration Tests**:
   - `McpServerIntegrationTests`, `ConfigDiffAndFixturesIntegrationTests`, and `OpenApiAndSdkIntegrationTests` against `clickhouse/clickhouse-server:25.3` -> **`3/3` Passed**.
7. **Single-File Binary, Native Bundle, `Dockerfile`, and `native/test_artifact.py`**:
   - Published single-file binary (`/var/tmp/d13-pub/Nealytics.Engine`): **`52,600,059` B (`50.16 MiB`)** locally (`52,588,159` B / `50.15 MiB` inside Docker build).
   - Extracted native assets (`DOTNET_BUNDLE_EXTRACT_BASE_DIR`): **`11,988,640` B (`11.43 MiB`)** total (`36,880` B `libnealytics_wal.so` + `11,951,760` B `librdkafka.so` — `alpine-librdkafka.so` and `centos8-librdkafka.so` eliminated).
   - `native/test_artifact.py` (`--backend io_uring --permit-native`): Passed (`events: 3`, `clean_shutdown: true`).
   - `native/test_artifact.py` (`--backend auto`): Passed (`events: 3`, `clean_shutdown: true`).
   - Full `Dockerfile` build (`nealytics-d13:check`):
     - Image unpacked size: **`255,708,109` B (`243.9 MiB`)** vs `288,915,440` B (`275.5 MiB`, `ghcr.io/neavents/nealytics:main`) and `289,654,916` B (`276.2 MiB`, `neavents/nealytics:local`).
     - `command -v curl` inside runtime image: absent.
     - `native/test_artifact.py --engine-image nealytics-d13:check --backend auto`: Passed (`clean_shutdown: true`).

## Live Footprint Before vs. After (1 vCPU, MCP + All Features Enabled, ClickHouse Excluded)

| Metric | Baseline | Post-D13 | Delta |
| --- | --- | --- | --- |
| Single-file binary (disk) | `64.3 MiB` (`67,449,906` B) | `50.16 MiB` (`52,600,059` B) | `-14.1 MiB` (`-22.0%`) |
| Extracted native bundle | `34.1 MiB` (`35,771,512` B) | `11.43 MiB` (`11,988,640` B) | `-22.7 MiB` (`-66.5%`) |
| Docker image size | `276.2 MiB` (`neavents/nealytics:local`) | `243.9 MiB` (`255,708,109` B) | `-32.3 MiB` (`-11.7%`) |
| Cgroup limit used for runtime probe | `1 vCPU / 256 MiB` | `1 vCPU / 128 MiB` (`MemorySwapMax=0`) | Half RAM ceiling |
| Cold `VmRSS` | `205.8 MiB` | `73.9 MiB` (`75,684` kB) | `-131.9 MiB` (`-64.1%`) |
| Warmed `VmRSS` | `205.6 MiB` | `77.5 MiB` (`79,380` kB) | `-128.1 MiB` (`-62.3%`) |
| Warmed `RssAnon` | `106.1 MiB` | `15.9 MiB` (`16,260` kB) | `-90.2 MiB` (`-85.0%`) |
| Warmed `RssFile` | `11.0 MiB` | `35.5 MiB` (`36,368` kB, reclaimable) | Kernel-evictable page cache |
| Warmed `RssShmem` | `88.5 MiB` | `26.1 MiB` (`26,752` kB) | `-62.4 MiB` (`-70.5%`) |
| Warmed `Private_Dirty` | `180.4 MiB` | `41.9 MiB` (`42,928` kB) | `-138.5 MiB` (`-76.8%`) |
| Cgroup `memory.peak` / `current` | Not recorded (`256 MiB` cap) | `60.14 MiB` peak / `58.25 MiB` current | Fits cleanly in `128 MiB` |
