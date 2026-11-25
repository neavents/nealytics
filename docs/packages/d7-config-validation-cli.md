# D7 pre-deployment configuration validation CLI mode

Selected from the operator workflow group. Branch:
`feat/developer-operator-tools-d7-config-validation-cli`. Base includes Wave 1, D4, D5, and D6
on `feat/developer-operator-tools`. Status: implementation in progress. Main remains untouched;
measurements remain stopped.

## Outcome and boundaries

Operators and deployment tooling can validate full Nealytics configuration offline before starting
the host via:

```bash
./Nealytics.Engine --validate-config [--TelemetryEngine:SchemaFile=path] [--TelemetryEngine:...]
```

Properties and guarantees:

- Loads the standard configuration precedence: `appsettings.json` (optional),
  `appsettings.{DOTNET_ENVIRONMENT|ASPNETCORE_ENVIRONMENT}.json` (optional), environment variables,
  and command-line overrides (excluding `--validate-config`). When `TelemetryEngine:SchemaFile` is
  set, resolves relative paths against the application base path, fails if the file does not exist
  or contains malformed JSON, and preserves environment + CLI override precedence above the schema
  file.
- Validates every security, schema, analytics, WAL, ClickHouse pool/connection-string, import-limit,
  source-mapping, object-source (`HttpSources`, `GcsSources`, `S3Sources`), and Kafka contract
  (`KafkaPoisonFence`, `KafkaConnectorSettings`, append-only rollup conflict) purely in memory.
- Performs no network calls, opens no listening sockets, creates no WAL/job directories, and
  acquires no `.lock` leases.
- Writes a single compact AOT-serialized JSON line via `TelemetryAotContext.Default`:
  - Valid (`stdout`, exit code `0`): `{"valid":true,"projects":N,"kafkaEnabled":bool,"importJobsEnabled":bool}`.
  - Invalid (`stderr`, exit code `1`): `{"valid":false,"projects":0,"kafkaEnabled":false,"importJobsEnabled":false,"error":"..."}`
    without exposing credentials, connection passwords, or key secrets.
- Invocations without `--validate-config` bypass the runner untouched and launch the web host as before.

## Acceptance checks

Unit tests (`ConfigurationValidationTests`), subprocess CLI execution tests (`dotnet Nealytics.Engine.dll --validate-config`),
`100.00%` line and branch Cobertura coverage across `ConfigurationValidationResponse.cs` and
`ConfigurationValidationRunner.cs`, `ArchitectureTests`, and `EngineSourceStyleTests`.
Stryker runs remain deferred per owner instruction while shifted `Program.cs` byte spans across
`tests/Stryker/*.json` and a new `stryker-config.config-validation.json` remain synchronized.
