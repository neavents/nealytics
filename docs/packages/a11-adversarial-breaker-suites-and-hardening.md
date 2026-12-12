# Package A11: Adversarial Breaker Suites & Production Engine Hardening

## Goal

Move beyond happy-path and combinatorial verification by building genuinely adversarial, zero-duplication
"breaker" suites against live out-of-process Kestrel and standalone `PublishAot=true` NativeAOT engine
binaries backed by real ClickHouse `25.3` containers, actively hunting real production bugs and fixing
every discovered defect under strict `AGENTS.md` engineering guards (zero comments, zero `var`, zero
reflection, NativeAOT-clean, backward-compatible contracts).

## Real Production Bugs Uncovered & Hardened

1. **Client `BadHttpRequestException` misclassified as ClickHouse storage outage & connection pool eviction
   (`src/Nealytics.Engine/Infrastructure/Storage/ClickHouseFault.cs`)**:
   - `Microsoft.AspNetCore.Http.BadHttpRequestException` inherits from `System.IO.IOException`.
   - `ClickHouseFault.IsTransient` and `ClickHouseFault.IsConnectionFault` matched every `IOException`,
     causing `StorageUnavailableMiddleware` to return `503 Service Unavailable`, increment
     `nealytics_reads_refused_storage_unavailable`, and evict healthy idle ClickHouse connections via
     `connections.EvictIdle(workload)` whenever a client triggered a `413` or `400` request-body fault.
   - **Fix**: Explicitly return `false` for `BadHttpRequestException` before the `IOException` branch in
     both `IsTransient` and `IsConnectionFault`.

2. **Non-finite IEEE 754 float measures (`NaN`, `Infinity`, `-Infinity`) poisoning ClickHouse aggregates
   (`src/Nealytics.Engine/Infrastructure/Configuration/MeasureValueRules.cs`)**:
   - `T.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)` accepted `"NaN"`,
     `"Infinity"`, and `"-Infinity"`, passing unbounded measures directly into ClickHouse `Float64`/`Float32`
     columns and poisoning `sum()`/`avg()`/rollup states (`4/4` non-null rows confirmed in live ClickHouse
     `25.3` prior to hardening).
   - **Fix**: Guard `MeasureValueRules.TryParse<T>` with `T.IsFinite(parsed)`.

3. **Unhandled `InvalidDataException` (`500 Internal Server Error`) on corrupt/malformed compressed bodies
   (`src/Nealytics.Engine/Infrastructure/Networking/GuardedRequestDecompression.cs`, `src/Nealytics.Engine/Program.cs`,
   and `src/Nealytics.Engine/Features/ImportJobs/ObjectImportControl.cs`)**:
   - `UseRequestDecompression()` propagated raw `InvalidDataException` from `GZipStream`/`ZLibStream`/`BrotliStream`
     directly out of endpoints as HTTP `500`.
   - **Fix**: `PostConfigure<RequestDecompressionOptions>` wraps all registered `IDecompressionProvider`
     streams in `GuardedDecompressionStream`, translating only decompression-stream `InvalidDataException`
     into `MalformedCompressedBodyException` (a `BadHttpRequestException` with `400 Bad Request`) without
     masking internal domain `InvalidDataException`s (Parquet/WAL/config).

4. **Decompression bombs bypassing `MaxRequestBodyBytes` & inconsistent `BadHttpRequestException` status mapping across endpoints**:
   - `ValidateTelemetryEndpoint`, `UpsertTenantAttributesEndpoint`, `UpsertReferenceTableEndpoint`,
     `ImportNdjsonEndpoint` (`?referenceTable=` & main), `ImportCsvEndpoint` (`?referenceTable=` & main),
     `ImportParquetEndpoint`, `McpServerEndpoint`, and `OutboundSinksEndpoint.ReconcileAsync` either
     omitted `LengthLimitedStream` over decompressed streams or failed to map `413` vs `400`
     `BadHttpRequestException` cleanly.
   - `IngestTelemetryEndpoint` and `BeaconTelemetryEndpoint` caught bare `BadHttpRequestException` and
     unconditionally returned `413 Payload Too Large` even for `400` malformed chunked transfer framing.
   - **Fix**: Bounded decompressed reads with `LengthLimitedStream` and mapped `StatusCode == 413 ? 413 : 400`
     uniformly across all body-accepting endpoints while preserving existing unit contracts.

5. **Duplicate JSON key smuggling (`AllowDuplicateProperties = false`)**:
   - `TelemetryRequestJson`, `NdjsonRecordReader`, `McpToolDispatcher`, `ReferenceTableIngestion`,
     `KafkaRecordParser`, and `QuarantineReplayer` silently allowed duplicate JSON keys
     (e.g., `{"tenantId":"tenant-1","tenantId":"victim"}` or duplicate measures), enabling last-wins
     key smuggling.
   - **Fix**: Enabled `AllowDuplicateProperties = false` on `TelemetryRequestJson` (`JsonSerializerOptions`)
     and on `JsonDocumentOptions` across all JSON ingestion and MCP parsers.

6. **Trailing garbage / concatenated JSON object smuggling on `/api/v1/telemetry/track`
   (`src/Nealytics.Engine/Features/IngestTelemetry/TrackRequestReader.cs`)**:
   - `TrackRequestReader.ReadAsync` returned immediately after `JsonSerializer.Deserialize(ref json, ...)`
     without asserting EOF on `Utf8JsonReader`, accepting `{...} TRAILING_GARBAGE` and `{...}{...}` with `202`.
   - **Fix**: Assert `!json.Read()`, throwing `JsonException` on any trailing token.

7. **Concurrent Quarantine TOCTOU double-replay & replay-vs-delete race
   (`src/Nealytics.Engine/Features/Quarantine/QuarantineStore.cs`, `QuarantineReplayer.cs`, `QuarantineEndpoint.cs`)**:
   - `QuarantineReplayer.ReplayAsync` released the store lock between `Find`, `await dispatcher.AppendAsync`,
     and `Delete`, allowing concurrent `POST /quarantine/{id}/replay` storms to append duplicate events and
     return multiple `202 Accepted` responses (reproduced live: `2` concurrent `202` responses before fix).
   - **Fix**: Added atomic per-ID `_activeReplays` claiming (`TryBeginReplay` / `CompleteReplay` /
     `ReleaseReplay` / `TryDelete`), returning `409 quarantine_busy` on concurrent replay or delete while
     in progress.

8. **NUL (`\0`) and non-whitespace ASCII control-character injection in core identifiers
   (`src/Nealytics.Engine/Features/IngestTelemetry/IngestValidation.cs`, `ValidateTelemetryEndpoint.cs`)**:
   - Added `IngestRejection.InvalidControlCharacter` (`invalid_control_character`) rejecting `\0` and
     non-whitespace control characters across `projectId`, `tenantId`, `sessionId`, `eventType`, `userId`,
     and `objectId` while preserving RFC 4180 multiline `\n`/`\r`/`\t` CSV compatibility.

## New Adversarial Suites Added (Zero Duplication)

- `tests/Nealytics.Engine.Tests.Api/ApiAdversarialBreakerTests.cs` (`+79` live out-of-process Kestrel tests):
  gzip/deflate decompression bombs across 12 endpoints (`413`), corrupt/CRC-flipped compressed streams (`400`),
  raw TCP malformed chunked framing & truncated `Content-Length` (`400`, not `413`), invalid UTF-8 and 128-level
  nested JSON bombs, trailing-garbage smuggling, duplicate JSON key smuggling across `/track`, `/beacon`,
  `/validate`, `/import/ndjson`, `?referenceTable=`, and `/mcp`, live ClickHouse `NaN`/`Infinity` float
  poisoning checks, control-char/NUL injection, concurrent 24-way quarantine replay storm, and concurrent
  16-way outbound export conflict storm.
- `tests/Nealytics.Engine.Tests.EndToEnd/AdversarialChaosAndFaultInjectionEndToEndTests.cs` (`+5` standalone
  `PublishAot=true` NativeAOT ELF chaos tests):
  1. Ambiguous mid-commit TCP `RST` (after ClickHouse `INSERT` commit, before `EndOfStream`) + immediate `SIGKILL`
     + restart proving `10/10` exact rows and `1000.0` exact revenue across `global_events` and rollup.
  2. `SIGKILL` + torn half-JSON tail appended directly to live `io_uring` `telemetry_wal.log` proving zero
     crash loop and `12/12` + `3/3` recovery.
  3. Hostile S3 mid-import `ETag` drift (`409`/`412`), hostile HTTP lied `206 Content-Range`, S3 `503` on
     `_SUCCESS.json` -> `409 needs_reconciliation` -> blocked `DELETE` -> `reconcile confirm` -> `DELETE 204`,
     and Webhook `500` + TCP abort -> `reconcile abort` -> `DELETE 204`.
  4. Concurrent live traffic storm across corrupt JSON reload, semantically invalid schema reload, and valid
     live schema upgrade (`0` dropped requests).
  5. Standalone NativeAOT ELF decompression-bomb (`413`, no pool eviction), corrupt gzip (`400`), duplicate-key
     (`400`), and `NaN`/`Infinity` ClickHouse protection.
- `tests/Nealytics.Engine.Tests.Unit/AdversarialHardeningUnitTests.cs` (`+16` direct unit guards).
