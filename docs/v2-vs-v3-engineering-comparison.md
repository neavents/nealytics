# Nealytics `v2` vs. `v3` (`Wave 7 + B10 + A10`) — Engineering Architecture, Footprint & Verification Comparison

Purpose: A consolidated, citation-ready engineering reference comparing `v2` (`main` at `334bf98`), the `v3` feature-complete Compressed-JIT baseline (pre-`D13`), `D13` (`ff7a1ed`), `D14` / `B7` (`0bea960`), and `v3` **Wave 7 + `B10` + `A10`** (`PublishAot=true` Full NativeAOT + `Nealytics.ClickHouse` Multi-Version/Sparse + Public OSS Full Type Parity + `3,263`-Test Torture Suite + `460`-Test Real-Kestrel HTTP API Contract Suite + `180`-Test Combinatorial & NativeAOT E2E Suite). All figures below come strictly from direct repository inspection, build/test outputs, and recorded verification ledgers; throughput sweeps remain halted under the owner's 2026-10-30 freeze (`AGENTS.md`) and are cited only from recorded historical runs (`B7`).

---

## 1. Executive Architectural Comparison (`v2` vs. `v3`)

| Dimension | `v2` (`main` @ `334bf98`) | `v3` (`Wave 7 + B10`, Post-`D15` & `B10`) | Engineering Shift |
| --- | --- | --- | --- |
| **Compilation & Runtime** | CoreCLR JIT (`<PublishAot>false</PublishAot>`), single-file compressed bundle (`<EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>` -> `memfd` decompression) | **Full NativeAOT (`PublishAot=true`, `StripSymbols=true`, `KnownILCompilerPack 10.0.15`)**, zero JIT, zero IL, atomic `SHA256[..16]` on-demand native asset extraction (`EmbeddedNativeAssetExtractor`) | Eliminates JIT warmup, reflection metadata, `RssShmem` bundle decompression, and external `.so` files |
| **Web Host & Hosting Stack** | `WebApplication.CreateBuilder`, `Serilog.AspNetCore 10.0.0`, `Serilog.Formatting.Compact`, unconstrained Kestrel buffers | `WebApplication.CreateSlimBuilder` (+ explicit `GuidRouteConstraint`), `Serilog.Extensions.Hosting` + `Serilog.Sinks.Console`, OpenTelemetry `1.17.0`, `resource-brackets.yaml` cgroup v2/v1 auto-sizing (`nano..large`) | Cuts base framework footprint and adapts pool/WAL/channel/Kestrel limits to host limits |
| **ClickHouse TCP Wire Client** | `Octonica.ClickHouseClient 4.1.3` (reflection/expression trees blocking NativeAOT; `None`/`Lz4` only) | In-house zero-reflection **`Nealytics.ClickHouse`** (`None`/`Lz4`/`Zstd`, protocol `54_465` auto-negotiation, recursive `SPARSE` `ClickHouseSerializationNode` wire trees, full public OSS type parity `IPv4`/`IPv6`/`Int128`/`UInt128`/`Date`/`Date32`/`Bool`/`Int8`/`UInt16`/`Int16`/`Decimal`/`DateTime64(0..9)`/`Enum8`/`Enum16`/`Array`/`Map`/`Tuple`, `__np_` setting-collision aliasing, multi-host failover + TLS CA pinning) | Unblocks full `PublishAot=true`, adds `Zstd`, cuts insert allocations up to `-95.0%` |
| **ClickHouse Multi-Version Compatibility** | Fixed server assumptions | Runtime capability probe (`ClickHouseServerCapabilities`: `system.settings` & `system.merge_tree_settings`), `nealytics_core.delivery_ledger` fallback when atomic MV/token deduplication is absent, `ReplicatedReplacingMergeTree` / `SharedReplacingMergeTree` + Cloud setting reconciliation, AST-tolerant TTL reader | Single engine artifact portable across ClickHouse `22.8–26.11+` and ClickHouse Cloud |
| **Write-Ahead Log (WAL) & Ingestion** | Managed file I/O | Pluggable WAL boundary (`io_uring` static `liburing.a` `libnealytics_wal.so` + managed fallback), custom ingestion path, bounded microbatches, replay-safe delivery journal | Zero external `liburing.so` dependency; verified in seccomp-confined & `io_uring` containers |
| **Declarative Analytics (`C1–C11`)** | Fixed metrics & basic reads | Named metrics (`C1`), event segments (`C2`), saved scalar/grouped/timeseries reports (`C3–C5`), formulas (`C4`), computed dimensions (`C6`), multi-project schemas (`C7`), hybrid rollup planning (`C8`), compound AST segments/`uniqCombined64`/t-digest/period compare (`C9`), behavioral actor cohorts (`C10`), `ReplacingMergeTree` reference tables (`C11`) | Domain-agnostic declarative schema model with zero custom SQL |
| **Connectors, Formats & CDC (`E1–E16`)** | HTTP `/track` & `/beacon` only | Single & multi-source Kafka (`E1`, `E3`, `E8`, `E15`), NDJSON/CSV/Parquet HTTP & S3/HTTP/GCS checkpointed range imports (`E2`, `E4–E7`, `E9–E13`), compressed streams (`gzip`/`zstd` bomb circuit breakers), 6 atomic two-phase outbound sinks (`S3`, `GCS`, `Azure Blob`, `Kafka`, `HMAC Webhook`, `Filesystem` `E14`), built-in PostgreSQL `pgoutput` logical replication CDC (`E16`) | End-to-end self-contained ingestion & egress pipeline |
| **Developer & Operator Ecosystem (`D1–D15`)** | Manual startup & external `curl` | Durable import checkpoints/discovery/reconciliation/retention (`D1–D5`), Kafka poison offset fence & disk quarantine/replay (`D6`, `D8`), `--validate-config` (`D7`), live reload/`SIGHUP` (`D9`), OpenAPI 3.1 + TS/C#/Browser-JS SDK codegen (`D10`), config diff + ephemeral fixture runner (`D11`), scoped read-only MCP server `POST /api/v1/mcp` (`D12`), built-in `--healthcheck` (`D13`) | Complete self-contained operator CLI, runtime diagnostics, and agentic read surface |

---

## 2. Binary, Container & Constrained-VM RAM Footprint Progression

Measured on Linux `x86_64` with ClickHouse excluded, MCP enabled (`EnableMcpServer=true`), and `ResourceBracket=auto`. Note: `v2` (`ghcr.io/neavents/nealytics:main`) Docker size was `275.5 MiB` (`288,915,440 B`); the full-feature pre-`D13` JIT baseline shared the same `<PublishAot>false</PublishAot>` + `<EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>` packaging model.

| Metric | Pre-`D13` Baseline *(Compressed JIT)* | Post-`D13` *(Uncompressed Mmap + Trim)* | Post-`D14` *(`CreateSlimBuilder` + `Brackets` + `B7`)* | **Post-`D15` *(`PublishAot=true` Full NativeAOT)* | Baseline -> `D15` Delta | `D14` -> `D15` Delta |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **Single ELF Binary (Disk)** | `64.33 MiB` (`67,449,906 B`) | `50.16 MiB` (`52,600,059 B`) | `48.97 MiB` (`51,351,349 B`) | **`47.08 MiB` (`49,367,712 B`)** | **`-17.25 MiB` (`-26.8%`)** | **`-1.89 MiB` (`-3.9%`)** |
| **Extracted `.so` Footprint at Boot** | `34.11 MiB` (`35,771,512 B`, eager) | `11.43 MiB` (`11,988,640 B`, eager) | `11.43 MiB` (eager) | **`0 B` at boot** *(lazy on-demand `0700` extract)* | **`-100%` boot extract** | Lazy `SHA256[..16]` extract |
| **Docker Image (Unpacked)** | `276.2 MiB` (`289,654,916 B`)* | `243.9 MiB` (`255,708,109 B`) | `~242.2 MiB` (`254 MB`) | **`239.96 MiB` (`251,614,737 B`)** | **`-36.2 MiB` (`-13.1%`)** | **`-2.4 MB`** |
| **Cgroup Confinement** | `1 vCPU / 256 MiB` | `1 vCPU / 128 MiB` (no swap) | `0.5 vCPU / 128 MiB` (no swap) | **`0.5 vCPU / 128 MiB` (no swap + OTLP)** | Half RAM & CPU | Adds OTLP active |
| **Cold `VmRSS` (`/ready`)** | `205.8 MiB` | `73.91 MiB` (`75,684 kB`) | `68.86 MiB` (`70,508 kB`) | **`50.02 MiB` (`51,224 kB`)** | **`-155.8 MiB` (`-75.7%`)** | **`-18.84 MiB` (`-27.3%`)** |
| **Warm `VmRSS`** | `205.6 MiB` | `77.52 MiB` (`79,380 kB`) | `77.07 MiB` (`78,924 kB`) | **`51.68 MiB` (`52,916 kB`)** | **`-153.9 MiB` (`-74.9%`)** | **`-25.40 MiB` (`-33.0%`)** |
| **Headroom Below `128 MiB`** | Exceeds (`+77.6 MiB`) | `50.48 MiB` free | `50.93 MiB` free | **`76.32 MiB` free (`59.6%` free)** | Comfortably sub-`64 MiB` | **`+25.40 MiB` headroom** |
| **Warm `Private_Dirty`** | `180.4 MiB` | `41.92 MiB` (`42,928 kB`) | `42.44 MiB` (`43,456 kB`) | **`45.26 MiB` (`46,344 kB`)** | **`-135.1 MiB` (`-74.9%`)** | `+2.82 MiB` |
| **Warm `RssAnon`** | `106.1 MiB` | `15.88 MiB` (`16,260 kB`) | `12.87 MiB` *(cold)* | **`26.46 MiB` (`27,092 kB`)** | **`-79.6 MiB` (`-75.1%`)** | Zero JIT codegen pages |
| **Warm `RssFile`** | `11.0 MiB` | `35.52 MiB` (`36,368 kB`) | — | **`6.42 MiB` (`6,572 kB`)** | No CoreCLR/IL page set | — |
| **Warm `Pss`** | — | — | — | **`47.53 MiB` (`48,673 kB`)** | — | — |
| **Cgroup `memory.peak`** | Not recorded (`256 MiB` cap) | `60.14 MiB` | `87.08 MiB` *(post-burst)* | **`29.46 MiB` (`30,896,128 B`)** | Well below `128 MiB` | — |
| **Startup (`CPUQuota=50%`)** | JIT warmup | JIT warmup | JIT warmup | **`~0.34 s` (`344 ms` to ready)** | Zero JIT warmup | Sub-second cold boot |

*\*`ghcr.io/neavents/nealytics:main` (`v2`) was `275.5 MiB` (`288,915,440 B`). `D14` warm RSS/peak included a `20×100` `/beacon` + `10` `/mcp` burst captured prior to halting performance runs; `D15` warm RSS/peak was captured per `AGENTS.md` without load sweeps after `/ready`, `--healthcheck`, `/beacon` (`204`), and `/mcp` (`401` + `200` `tools/list`) with `OTEL_EXPORTER_OTLP_ENDPOINT` active.*

---

## 3. Head-to-Head ClickHouse Wire Client Performance & Allocation Comparison (`B7` Historical Evidence)

Captured in [b7-clickhouse-wire-client-verification.md](packages/b7-clickhouse-wire-client-verification.md) against `clickhouse/clickhouse-server:25.3.14.14` (`Octonica.ClickHouseClient 4.1.3` vs `Nealytics.ClickHouse`):

| Workload | `Octonica` p50 | `Nealytics.ClickHouse` p50 | `Octonica` Alloc/op | `Nealytics.ClickHouse` Alloc/op | Alloc Reduction | `Nealytics.ClickHouse` Rate |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `select_1_lz4` | `1.069 ms` | `1.065 ms` | `30,618 B` | `8,949 B` | `-70.8%` | `907.0 ops/s` |
| `insert_1k_lz4` | `48.036 ms` | **`3.429 ms`** (`14.0x` faster) | `164,320 B` | **`36,015 B`** | **`-78.1%`** | `266,919.2 rows/s` |
| `insert_10k_lz4` | `26.527 ms` | **`10.477 ms`** (`2.53x` faster) | `649,816 B` | **`504,050 B`** | **`-22.4%`** | `812,272.9 rows/s` |
| `select_analytics_100g_lz4` | `15.039 ms` | `16.965 ms` | `70,366 B` | **`16,847 B`** | **`-76.1%`** | `1,151.4 ops/s` |
| `select_10k_rows_lz4` | `15.795 ms` | **`12.895 ms`** | `4,983,575 B` | **`3,254,822 B`** | **`-34.7%`** | `760,229.7 rows/s` |
| `select_1_none` | `0.731 ms` | `0.824 ms` | `20,193 B` | `8,431 B` | `-58.2%` | `1,213.1 ops/s` |
| `insert_1k_none` | `44.039 ms` | **`2.914 ms`** (`15.1x` faster) | `91,832 B` | **`23,407 B`** | **`-74.5%`** | `337,884.0 rows/s` |
| `insert_10k_none` | `29.498 ms` | **`7.016 ms`** (`4.20x` faster) | `477,561 B` | **`23,708 B`** | **`-95.0%`** | **`1,464,795.1 rows/s`** |
| `select_analytics_100g_none` | `17.115 ms` | `18.325 ms` | `48,088 B` | **`15,295 B`** | **`-68.2%`** | `1,090.7 ops/s` |
| `select_10k_rows_none` | `9.597 ms` | `10.210 ms` | `5,164,123 B` | **`2,891,368 B`** | **`-44.0%`** | `935,265.9 rows/s` |
| `select_1_zstd` | Unsupported | `0.823 ms` | — | `8,676 B` | — | `1,185.7 ops/s` |
| `insert_1k_zstd` | Unsupported | `3.399 ms` | — | `34,250 B` | — | `280,815.3 rows/s` |
| `insert_10k_zstd` | Unsupported | `9.108 ms` | — | `233,965 B` | — | **`1,069,101.0 rows/s`** |
| `select_analytics_100g_zstd` | Unsupported | `14.079 ms` | — | `15,100 B` | — | `1,399.9 ops/s` |
| `select_10k_rows_zstd` | Unsupported | `8.885 ms` | — | `2,814,101 B` | — | **`1,110,898.0 rows/s`** |

---

## 4. Codebase Scale, Test Rigor & Coverage Evolution (`v2` -> `v3 Wave 7 + B10 + A10 + A11 + A12`)

| Metric | `v2` (`main` @ `334bf98`) | `v3` (`D13` / `D14`) | **`v3` (`Wave 7 + B10 + A10 + A11 + A12`)** |
| --- | ---: | ---: | ---: |
| **Production C# files (`src/**/*.cs`)** | `94` | `~395` | **`403`** |
| **Test C# files (`tests/**/*.cs`)** | `88` | `~265` | **`294`** |
| **`[Fact]` / `[Theory]` declarations** | `712` | `~2,090` | **`2,282`** |
| **`Nealytics.Engine.Tests.Unit` executed** | — | `4,593` -> `4,685` | **`4,753 / 4,753`** (`28 s`, incl. style/vocab/arch + `A11`/`A12` hardening & property/fuzz guards; `87.70%` A11 & `90.06%` A12 targeted Stryker.NET scores) |
| **`Nealytics.ClickHouse.Tests` executed** | — | `29` (`B7`) -> `48` (`B8`) -> `325` (`B9`) | **`3,263 / 3,263`** (`3 s`; exhaustive `0..N-1` byte-cut & CityHash128 re-signed fuzzers, `1,221`-case Cartesian matrix, `72`-case FIN/RST socket chaos, `50`-turn persistent session) |
| **`Nealytics.ClickHouse` Cobertura Line / Branch** | — | `59.87%` L / `49.41%` B (`B8`) | **`95.43%` L (`3,985/4,176`) / `90.47%` B (`2,773/3,065`)** (`14` files at `100.0%`) |
| **`Nealytics.Engine.Tests.Api` (Real Kestrel HTTP + Breakers + Oracle)** | `0` | `0` | **`556 / 556`** (`7 s`; `460` contract + `79` adversarial breakers + `17` multi-tenant/cross-project/cache isolation & differential raw-vs-rollup oracle tests) |
| **`Nealytics.Engine.Tests.EndToEnd` (Combinatorial + NativeAOT Chaos)** | `0` | `0` | **`189 / 189`** (`3 m 57 s`; `120` × 12-profile matrix + `50` unified multi-source + `10` standalone ELF CLI/`SIGKILL`/reload/`23.8`–`26.11` + `9` NativeAOT chaos E2E: mid-commit TCP `RST` + `SIGKILL`, torn `io_uring` WAL, hostile S3/HTTP/Webhook, reload storm, Kafka `4.1.1` poison/tombstone/restart, PG17 CDC schema-drift/LSN-resume, WAL cap `503`/drain, Docker `seccomp` `deny-io-uring`) |
| **`Nealytics.Engine.Tests.Integration` (discovered)** | — | — | **`407`** (including `20/20` live differential oracle & sparse tests + `57/57` multi-version checks) |
| **`Nealytics.Engine.Tests.Native` (`io_uring`)** | — | `24 / 24` | **`24 / 24`** (static `liburing.a`) |
| **`Nealytics.Engine.Bench.Tests` (discovered)** | — | — | **`61`** |
| **Total `.NET` Test Cases** | `712` attributes | `~5,000+` | **`9,246`** executed/indexed across `7` `.NET` test projects (`+132` across `A11` + `A12`; `16` real production bugs exposed & fixed) |
| **Compiler / AOT / Style Gates** | Standard build | Trim + AOT analyzers | **`0` warnings/errors across `9` projects (`TreatWarningsAsErrors=true`) + `PublishAot=true`, zero comments & zero `var` in `src/**`** |
