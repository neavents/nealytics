# Package A13: Pre-Release Full-Surface Audit, `ArrayPool` Double-Return Fix & Closure

## Goal

Complete a repository-wide pre-PR audit across all 54 HTTP endpoints, `Nealytics.ClickHouse`, `Nealytics.Engine`, and native C `io_uring` WAL before pushing feature branches for the `v3.0.0` PR into `main`.

## Real Bugs Found & Fixed

1. **Critical `ArrayPool<byte>.Shared` Double-Return Data Corruption (`src/Nealytics.ClickHouse/Compression/ClickHouseCompressedFrame.cs`)**:
   - `ReadFrameAsync` returned `(outputBuffer, 0)` on `uncompressedSize == 0` without clearing `outputBuffer = null` before the `finally` block.
   - As a result, `finally` returned `outputBuffer` (`byte[16]`) to `ArrayPool<byte>.Shared` while the caller also returned it, placing two references to the same `byte[16]` into the shared pool and causing silent cross-thread overwrite corruption under concurrent ClickHouse reads (reproduced live during parallel test runs).
   - Fixed ownership transfer (`byte[] emptyResult = outputBuffer; outputBuffer = null; return (emptyResult, 0);`) and hardened `ClickHouseWireReader.Dispose()` and `ClickHouseWireWriter.Dispose()` to guard `buf.Length > 0` before returning to `ArrayPool<byte>.Shared`.
2. **Idempotent Batch Buffer Disposal (`src/Nealytics.Engine/Features/BatchProcessor/TelemetryColumnBuffers.cs`)**:
   - Added a `_disposed` guard so `TelemetryColumnBuffers.Dispose()` cannot double-return its 18+ rented `ArrayPool` buffers if invoked twice.
3. **JWKS Shutdown Disposal Race (`src/Nealytics.Engine/Infrastructure/Security/JwksKeyCache.cs`)**:
   - Caught `ObjectDisposedException` in `RequestRefresh()` so an on-demand refresh signal racing with host shutdown cannot leak an exception onto a read request.

## Surface Gaps Closed

- **`tests/Nealytics.ClickHouse.Tests/CompressionAndCodecParanoidTests.cs`**: Added concurrent 8-worker zero-length compressed frame (`None`/`LZ4`/`ZSTD`) `ArrayPool` aliasing stress test and `ClickHouseWireReader`/`ClickHouseWireWriter` double-dispose pool safety checks.
- **`tests/Nealytics.Engine.Tests.Unit/SecurityAndBufferSurfaceClosureTests.cs`**: Added unit coverage for `JwksKeyCache` (initial failure retry, on-demand wake + throttle, post-`Dispose` `RequestRefresh`), `LengthLimitedStream` (sync/async overloads, exact boundary, `413` overflow, unsupported members), and `TelemetryColumnBuffers` idempotent double-dispose.
- **`tests/Nealytics.Engine.Tests.Integration/`**: Closed the last 2 of 54 HTTP endpoints lacking direct live-dependency integration checks (`GET /api/v1/analytics/reports/{name}/explain` in `AnalyticsPlanningIntegrationTests.cs` and `GET /api/v1/telemetry/sources/kafka/{name}/health` + list in `KafkaSecurityIntegrationTests.cs`).
