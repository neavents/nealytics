# Package D15: Full NativeAOT (`PublishAot=true`) Engine Cutover

## Goal

Compile and ship `Nealytics.Engine` as a true full NativeAOT (`PublishAot=true`) stripped Linux ELF executable on RID-targeted publishes (`-r linux-x64` / `-r linux-arm64`) while preserving JIT `dotnet test` execution, zero-reflection ingestion/query/OTLP behavior, and single-binary self-contained deployment with embedded native assets.

## Delivered Scope

- **NativeAOT Project & ILCompiler Packaging (`src/Nealytics.Engine/Nealytics.Engine.csproj`, `src/Nealytics.ClickHouse/Nealytics.ClickHouse.csproj`)**:
  - Enabled `<IsAotCompatible>true</IsAotCompatible>` and `<PublishAot Condition="('$(RuntimeIdentifier)' != '' or '$(RuntimeIdentifiers)' != '') and '$(PublishAot)' == ''">true</PublishAot>` on RID builds/publishes (evaluating both `RuntimeIdentifier` and `RuntimeIdentifiers` so `dotnet restore -r <rid>` always restores the ILC compiler pack).
  - Pinned `<KnownILCompilerPack Update="Microsoft.DotNet.ILCompiler" ILCompilerPackVersion="10.0.15" />` across both `Nealytics.ClickHouse` and `Nealytics.Engine`.
  - Enabled `<StripSymbols Condition="'$(PublishAot)' == 'true'">true</StripSymbols>`, `<CopyOutputSymbolsToPublishDirectory Condition="'$(PublishAot)' == 'true'">false</CopyOutputSymbolsToPublishDirectory>`, and `CleanupNativeAotPublishOutputs` (`AfterTargets="Publish;CopyNativeBinary;_CopyAotSymbols"`) to strip loose `.so`/`.dbg`/`.pdb`/staticwebassets files and `librdkafka/` directories so publish output contains only `Nealytics.Engine` and `appsettings.json`.
  - Aligned `OpenTelemetry.Extensions.Hosting` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` to `1.17.0` (matching `OpenTelemetry 1.17.0` pulled by `OpenTelemetry.Exporter.Prometheus.AspNetCore 1.17.0-beta.1`), eliminating NativeAOT `OtlpExporterOptions..ctor` `TypeLoadException` failures at startup.
- **Embedded Native Asset Extraction (`EmbeddedNativeAssetExtractor`, `NativeWalMethods`, `KafkaConnectorRegistration`)**:
  - Embedded `libnealytics_wal.so` (when `NealyticsNativeLibrary` is supplied) and `librdkafka.redist 2.15.1` (`librdkafka.so` for `linux-x64` / `linux-arm64`) as manifest resources under `PublishAot=true`.
  - Added `EmbeddedNativeAssetExtractor` with atomic `0700` extraction keyed by `SHA256[..16]` under `<DOTNET_BUNDLE_EXTRACT_BASE_DIR ?? <temp>/.net>/Nealytics.Engine/<hash>/<fileName>` (falling back to local `AppContext.BaseDirectory/<fileName>` when present without override), hooked into `static NativeWalMethods()` (`NativeLibrary.SetDllImportResolver`) and `KafkaConnectorRegistration.EnsureNativeKafkaLoaded()` (`Confluent.Kafka.Library.Load`).
- **Batch Buffer Preparation Before Lease Acquisition (`src/Nealytics.Engine/Features/BatchProcessor/ClickHouseBatchWriter.cs`)**:
  - Extracted `PrepareColumnBuffers` ahead of `_connectionFactory.AcquireAsync` in `WriteDeliveryAsync` and `WriteRegularAsyncInsertAsync` so rejected column diagnostics execute before storage acquisition.
- **Container & Release Pipeline Updates (`Dockerfile`, `native/Dockerfile`, `.github/workflows/release.yml`)**:
  - Added `clang`, `zlib1g-dev`, and `binutils` (`strip`) prerequisites to build/release stages, removed `--platform=$BUILDPLATFORM` on the cross-compile `Dockerfile` build stage so NativeAOT runs natively on the target architecture, and passed `-p:PublishAot=true` to `Dockerfile` restore/publish steps.
