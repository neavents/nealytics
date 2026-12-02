# Package D14: Slim Web Host & Cgroup-Aware Resource Brackets

## Goal

Lower baseline memory/CPU overhead for constrained single-vCPU / 128 MiB deployments by switching from `WebApplication.CreateBuilder` + `Serilog.AspNetCore` to `WebApplication.CreateSlimBuilder` + `Serilog.Extensions.Hosting`, capping Kestrel transport buffers, and introducing automatic cgroup-aware resource brackets with external YAML and configuration override precedence.

## Delivered Scope

- **Slim Host & Serilog Trimming (`Program.cs`, `Nealytics.Engine.csproj`)**:
  - Switched host creation to `WebApplication.CreateSlimBuilder(args)` paired with `builder.WebHost.UseKestrelHttpsConfiguration()` and explicit `GuidRouteConstraint` (`"guid"`) registration so inline `:guid` route constraints resolve without pulling full regex routing.
  - Replaced `Serilog.AspNetCore` and `Serilog.Formatting.Compact` with `Serilog.Extensions.Hosting` `10.0.0` and `Serilog.Sinks.Console` `6.1.1`.
  - Added configurable `KestrelMaxReadBufferBytes` and `KestrelMaxWriteBufferBytes` limits (defaulting to `64 KiB` in `large` and `32 KiB` in `nano`), safely clamping `MaxRequestHeadersTotalSize` if a custom bracket configures a smaller read buffer.
- **Embedded YAML & 4-Layer Precedence (`Infrastructure/Configuration/`)**:
  - Added embedded comment-free `resource-brackets.yaml` defining five monotonic brackets (`nano`, `micro`, `small`, `medium`, `large`).
  - Added zero-reflection `ResourceBracketSpec` / `ResourceBracketsParser`, Linux cgroup v2/v1 + host `HostResourceDetector`, and `ResourceBracketApplier` enforcing:
    1. Embedded `resource-brackets.yaml` defaults
    2. Optional `TelemetryEngine:ResourceBracketsFile` YAML overlay
    3. Bracket selection via `TelemetryEngine:ResourceBracket` (`"auto"` selects conservative `min(memoryMatch, cpuMatch)`)
    4. Explicit `TelemetryEngine:*` configuration keys
  - Integrated bracket resolution into `Program.cs` (`PostConfigure<TelemetryEngineOptions>`), `--validate-config` (`ConfigurationValidationResponse.ResourceBracket`, `MemoryMiB`, `CpuCores`), and `--diff-config` (`ConfigDiffAnalyzer`).
