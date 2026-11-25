# D7 pre-deployment configuration validation CLI verification

Locally qualified on `feat/developer-operator-tools-d7-config-validation-cli`. Base includes Wave 1,
D4, D5, and D6 on `feat/developer-operator-tools`. Main remains untouched; measurements remain
stopped. See [D7 contract brief](d7-config-validation-cli.md).

This delivers `ConfigurationValidationRunner` and `ConfigurationValidationResponse` (registered on
`TelemetryAotContext`) hooked at entry in `Program.cs` before `WebApplication.CreateBuilder(args)`.
Invocations carrying `--validate-config` validate all security, schema, analytics, WAL, ClickHouse
connection/pool, import, object-source, and Kafka contracts purely in memory without binding ports,
acquiring `.lock` leases, or creating WAL directories, emitting deterministic JSON to `stdout` (`0`)
or `stderr` (`1`).

## Verification evidence (Linux x86_64)

- **Build**: `Nealytics.slnx` and `Nealytics.Engine.Tests.Native.csproj` (`-warnaserror`) succeed
  with `0 Warning(s)` and `0 Error(s)`.
- **Native unit/integration suite (`Tests.Native`)**: `24 passed, 0 failed, 0 skipped` (`197 ms`).
- **Full unit suite (`Tests.Unit`)**: `4,266 passed, 0 failed, 0 skipped` (`1 m 27 s`), including
  `ConfigurationValidationTests` (unit + real subprocess `dotnet Nealytics.Engine.dll --validate-config`
  valid/invalid invocations) and all `ArchitectureTests` and `EngineSourceStyleTests` checks (zero
  comments and zero `var` in `src/`).
- **Cobertura coverage (`Tests.Native` + `Tests.Unit` post-final-edit)**:
  - Whole-engine Native+Unit Cobertura: `19,969 / 27,364` lines (`72.98%`), `6,698 / 8,662`
    branches (`77.33%`).
  - Changed / D7 maintained files (`100.00%` lines and `100.00%` branches):
    `ConfigurationValidationResponse.cs` (`6/6` L, `0/0` B), `ConfigurationValidationRunner.cs`
    (`98/98` L, `50/50` B), and `GlobalTelemetryPayload.cs` (`20/20` L, `0/0` B).
- **Stryker byte spans**: All shifted `Program.cs{start..end}` spans across 17 `tests/Stryker/*.json`
  configs were verified byte-identical after inserting the `Program.cs` hook, and
  `tests/Stryker/stryker-config.config-validation.json` was added.

## Boundaries and deferred checks

- Stryker.NET mutation runs are deferred per the owner's instruction on 2026-11-25.
- `archy` CLI is unavailable on this host (`command -v archy` not found); architecture and
  source-style constraints are enforced by `ArchitectureTests` and `EngineSourceStyleTests`.
- `linux-arm64` native/container qualification was not run on this `x86_64` host.
