# Package D14 Verification Ledger

## Functional, Coverage & Mutation Verification

- **Unit Suites (`TreatWarningsAsErrors=true`)**:
  - `Nealytics.ClickHouse.Tests`: `29/29` passed (`0` skipped).
  - `Nealytics.Engine.Tests.Unit` (`Category!=PerformanceMeasurement`): `4,685/4,685` passed (`0` skipped), including `ResourceBracketsTests`, `EngineSourceStyleTests` (extended to all `src/**/*.cs`, `.csproj`, and `.yaml`), and `DomainVocabularyTests` (extended to all `src/**`).
- **Native Suite**:
  - `Nealytics.Engine.Tests.Native` (`LD_LIBRARY_PATH=/tmp/nealytics-native`): `24/24` passed (`0` skipped).
- **Container & Native Artifact Qualification (`Dockerfile` + `native/test_artifact.py`)**:
  - Built self-contained single-file production image `nealytics-engine:d14-verify` (`254 MB`; single ELF binary `51,351,349` bytes vs `52,579,579` bytes D13 baseline).
  - `python3 native/test_artifact.py --engine-image nealytics-engine:d14-verify --backend io_uring --permit-native`: passed (`3` events ingested into ClickHouse `25.3`, clean shutdown, auto-selected `nano` inside container).
  - `python3 native/test_artifact.py --engine-image nealytics-engine:d14-verify --backend auto`: passed (`3` events, clean shutdown).
- **Cobertura Coverage (`Tests.Unit`)**:
  - Overall combined run: `75.09%` line / `63.72%` branch (`Nealytics.Engine`: `78.08%` L / `68.53%` B in prior uncached unit capture).
  - `ResourceBracketApplier.cs`: `100.00%` (`150/150` lines).
  - `ResourceBracketSpec.cs`: `99.21%` (`500/504` lines).
  - `HostResourceDetector.cs`: `95.59%` (`130/136` lines).
  - `TelemetryColumnBuffers.cs`: `100%` lines covered.
- **Stryker Mutation Checks (`stryker-config.wave6-b7-d14.json`)**:
  - `66.08%` overall across 498 tested mutants (`ResourceBracketApplier.cs` `100.0%` `23/23`; `MeasureColumnBuffer.cs` `85.7%` `12/14`; `HostResourceDetector.cs` `75.5%` `74/98`; `ResourceBracketSpec.cs` `68.6%` `175/255`).
- **1 Saturated Shared vCPU (`CPUQuota=50%`) / `128 MiB` No-Swap Cgroup Check (`MemoryMax=128M`, `MemorySwapMax=0`)**:
  - Auto-selected bracket: `"nano"` (`96 MiB` available / `1 CPU core`).
  - Cold `VmRSS`: `70,508 kB` (`68.86 MiB`) vs D13 baseline `75,392 kB` (`-6.5%`), cold `RssAnon`: `13,176 kB` (`-42.6%` vs `22,948 kB`).
  - Warm post-burst (`20x100` `/api/v1/telemetry/beacon` + `10` `/api/v1/mcp` calls) `VmRSS`: `78,924 kB` (`77.07 MiB`) vs D13 baseline `88,564 kB` (`-10.9%`), `Private_Dirty`: `43,456 kB` (`-16.5%` vs `52,020 kB`), cgroup `memory.peak`: `91,308,032` bytes (`87.08 MiB`, ~`41 MiB` below `128 MiB` ceiling).
  - `/api/v1/telemetry/beacon`: `1.62 ms` p50 (`258.18 ms` max) vs D13 baseline `4.71 ms` p50 (`2.91x` faster).
  - `/api/v1/mcp`: `0.83 ms` p50 (`315.00 ms` max) vs D13 baseline `20.65 ms` p50.
