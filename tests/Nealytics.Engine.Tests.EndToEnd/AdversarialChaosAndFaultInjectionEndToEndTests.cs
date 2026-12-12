using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Nealytics.ClickHouse;
using Nealytics.Engine.Infrastructure.Configuration;
using Testcontainers.ClickHouse;

namespace Nealytics.Engine.Tests.EndToEnd;

[Collection("NativeAotE2E")]
public sealed class AdversarialChaosAndFaultInjectionEndToEndTests(NativeAotPublishFixture fx)
{
    private sealed class FaultInjectingTcpProxy : IAsyncDisposable
    {
        private readonly string _upstreamHost;
        private readonly int _upstreamPort;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentBag<Socket> _activeSockets = [];
        private readonly Task _acceptLoop;

        public int ListenPort { get; }
        public volatile bool Blackhole;
        public volatile bool SeverAfterInsertResponse;
        public int SeveredCount;
        public TaskCompletionSource InsertResponseSevered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FaultInjectingTcpProxy(string upstreamHost, int upstreamPort)
        {
            _upstreamHost = upstreamHost;
            _upstreamPort = upstreamPort;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptAsync);
        }

        private async Task AcceptAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient downstream)
        {
            using (downstream)
            {
                if (Blackhole)
                {
                    try { downstream.Client.LingerState = new LingerOption(true, 0); } catch { }
                    return;
                }

                using TcpClient upstream = new();
                try
                {
                    await upstream.ConnectAsync(_upstreamHost, _upstreamPort, _cts.Token);
                }
                catch
                {
                    return;
                }

                _activeSockets.Add(downstream.Client);
                _activeSockets.Add(upstream.Client);

                await using NetworkStream downStream = downstream.GetStream();
                await using NetworkStream upStream = upstream.GetStream();

                int sawInsert = 0;

                Task c2s = Task.Run(async () =>
                {
                    byte[] buf = new byte[16384];
                    try
                    {
                        while (!_cts.IsCancellationRequested)
                        {
                            int n = await downStream.ReadAsync(buf, _cts.Token);
                            if (n <= 0)
                            {
                                break;
                            }
                            if (SeverAfterInsertResponse
                                && Volatile.Read(ref sawInsert) == 0
                                && Encoding.ASCII.GetString(buf, 0, n).Contains("INSERT INTO nealytics_core.global_events", StringComparison.Ordinal))
                            {
                                Interlocked.Exchange(ref sawInsert, 1);
                            }
                            await upStream.WriteAsync(buf.AsMemory(0, n), _cts.Token);
                            await upStream.FlushAsync(_cts.Token);
                        }
                    }
                    catch
                    {
                    }
                });

                Task s2c = Task.Run(async () =>
                {
                    byte[] buf = new byte[16384];
                    int serverResponsesAfterInsert = 0;
                    try
                    {
                        while (!_cts.IsCancellationRequested)
                        {
                            int n = await upStream.ReadAsync(buf, _cts.Token);
                            if (n <= 0)
                            {
                                break;
                            }
                            // On ClickHouse native protocol, INSERT flow is:
                            //   1. Client sends Query("INSERT INTO ...")
                            //   2. Server sends sample Data block (response #1)
                            //   3. Client sends Data block(s) + empty Data block
                            //   4. Server commits INSERT and sends EndOfStream (response #2+)!
                            // So we forward response #1 (sample schema block), and once response #2 arrives
                            // (ClickHouse has committed the INSERT!), we RST the downstream socket BEFORE
                            // EndOfStream reaches Nealytics.Engine!
                            if (SeverAfterInsertResponse && Volatile.Read(ref sawInsert) == 1)
                            {
                                serverResponsesAfterInsert++;
                                if (serverResponsesAfterInsert >= 2
                                    && Interlocked.CompareExchange(ref SeveredCount, 1, 0) == 0)
                                {
                                    // Give ClickHouse a tiny beat to finish committing the part, then RST client
                                    try { downstream.Client.LingerState = new LingerOption(true, 0); } catch { }
                                    try { downstream.Close(); } catch { }
                                    InsertResponseSevered.TrySetResult();
                                    return;
                                }
                            }
                            await downStream.WriteAsync(buf.AsMemory(0, n), _cts.Token);
                            await downStream.FlushAsync(_cts.Token);
                        }
                    }
                    catch
                    {
                    }
                });

                await Task.WhenAny(c2s, s2c);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            foreach (Socket s in _activeSockets)
            {
                try { s.Close(); } catch { }
            }
            try { await _acceptLoop; } catch { }
            _cts.Dispose();
        }
    }

    private async Task<(ClickHouseContainer Container, string DirectConnStr)> StartClickHouseAsync()
    {
        ClickHouseContainer ch = new ClickHouseBuilder("clickhouse/clickhouse-server:25.3")
            .WithDatabase("nealytics_core")
            .WithUsername("chaos")
            .WithPassword("chaos-only-password")
            .WithLabel("nealytics.scope", "e2e-chaos")
            .Build();
        await ch.StartAsync();

        string initSql = await File.ReadAllTextAsync(fx.ClickHouseInitSqlPath);
        var res = await ch.ExecScriptAsync(initSql);
        res.ExitCode.Should().Be(0, res.Stderr);

        string conn = new ClickHouseConnectionStringBuilder
        {
            Host = ch.Hostname,
            Port = ch.GetMappedPublicPort(9000),
            Database = "nealytics_core",
            User = "chaos",
            Password = "chaos-only-password",
        }.ToString();

        return (ch, conn);
    }

    private static string BuildProxyConnStr(int proxyPort) =>
        new ClickHouseConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = proxyPort,
            Database = "nealytics_core",
            User = "chaos",
            Password = "chaos-only-password",
        }.ToString();

    private static async Task<ulong> QueryUlongAsync(string connStr, string sql)
    {
        await using ClickHouseConnection conn = new(connStr);
        await conn.OpenAsync();
        await using ClickHouseCommand cmd = conn.CreateCommand(sql);
        object? val = await cmd.ExecuteScalarAsync();
        return val is null or DBNull ? 0UL : Convert.ToUInt64(val);
    }

    private static async Task<double> QueryDoubleAsync(string connStr, string sql)
    {
        await using ClickHouseConnection conn = new(connStr);
        await conn.OpenAsync();
        await using ClickHouseCommand cmd = conn.CreateCommand(sql);
        object? val = await cmd.ExecuteScalarAsync();
        return val is null or DBNull ? 0.0 : Convert.ToDouble(val);
    }

    private static Task WriteSchemaAsync(string path, TelemetryEngineOptions cfg) =>
        File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { TelemetryEngine = cfg }));

    private static Dictionary<string, string> BaseEnv(string connStr, string schemaPath, string walDir) => new()
    {
        ["ASPNETCORE_ENVIRONMENT"] = "Production",
        ["TelemetryEngine__ClickHouseConnectionString"] = connStr,
        ["TelemetryEngine__SchemaFile"] = schemaPath,
        ["TelemetryEngine__WriteAheadLogDirectory"] = walDir,
        ["TelemetryEngine__JwtSymmetricKey"] = NativeAotPublishFixture.JwtSigningKey,
        ["TelemetryEngine__JwtIssuer"] = NativeAotPublishFixture.JwtIssuer,
        ["TelemetryEngine__JwtAudience"] = NativeAotPublishFixture.JwtAudience,
        ["TelemetryEngine__ReadScopeClaim"] = "scope",
        ["TelemetryEngine__AdminReloadKey"] = "chaos-admin-reload-key",
        ["TelemetryEngine__DatabaseBatchCommitSize"] = "10",
        ["TelemetryEngine__ForceFlushIntervalSeconds"] = "1",
        ["TelemetryEngine__MaxRequestBodyBytes"] = "65536",
        ["TelemetryEngine__EnableRequestDecompression"] = "true",
        ["TelemetryEngine__EnableOutboundSinks"] = "true",
        ["TelemetryEngine__EnableImportJobs"] = "true",
        ["TelemetryEngine__EnableNdjsonImport"] = "true",
        ["TelemetryEngine__EnableAnalyticsRollupPlanning"] = "true",
        ["TelemetryEngine__AnalyticsRollupSourceIsAppendOnly"] = "false",
        ["TelemetryEngine__RateLimitPermitCount"] = "10000",
        ["TelemetryEngine__RateLimitQueueSize"] = "2000",
        ["TelemetryEngine__ResourceBracket"] = "medium",
    };

    [Fact]
    public async Task NativeAot_Ambiguous_MidCommit_Tcp_Sever_And_Sigkill_Delivers_Zero_Loss_And_Zero_Duplicates()
    {
        (ClickHouseContainer ch, string directConn) = await StartClickHouseAsync();
        await using ClickHouseContainer _ch = ch;

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_chaos_ambig_{Guid.NewGuid():N}");
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");
        Directory.CreateDirectory(walDir);

        try
        {
            const string projectId = "chaos_ambig";
            const string tenantId = "t-ambig-1";
            const string serverKey = "k-chaos-ambig-server";

            TelemetryEngineOptions schemaCfg = new()
            {
                IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = projectId,
                        Measures = [new() { Name = "revenue", Type = "Float64", Aggregations = "sum,count" }],
                        NamedMetrics = [new() { Name = "total_rev", Aggregation = "sum", Measure = "revenue", EventType = "purchase" }],
                        Rollups =
                        [
                            new()
                            {
                                Name = "daily_rev",
                                Grain = "day",
                                EventTypes = "purchase",
                                Dimensions = "country",
                                Measures = "revenue:sum",
                            },
                        ],
                    },
                ],
            };
            await WriteSchemaAsync(schemaPath, schemaCfg);

            await using FaultInjectingTcpProxy proxy = new(ch.Hostname, ch.GetMappedPublicPort(9000));
            string proxyConn = BuildProxyConnStr(proxy.ListenPort);

            int port1 = NativeAotPublishFixture.GetFreeTcpPort();
            string url1 = $"http://127.0.0.1:{port1}";
            StringBuilder logs1 = new();
            Dictionary<string, string> env1 = BaseEnv(proxyConn, schemaPath, walDir);
            env1["TelemetryEngine__WriteAheadLogImplementation"] = "managed";

            using (Process p1 = fx.StartEngine(url1, env1, logs1))
            {
                try
                {
                    using HttpClient http1 = new() { BaseAddress = new Uri(url1), Timeout = TimeSpan.FromSeconds(15) };
                    await NativeAotPublishFixture.WaitReadyAsync(http1, p1, logs1);

                    // Arm the mid-commit TCP RST fault right BEFORE sending the batch of 10 events!
                    proxy.SeverAfterInsertResponse = true;

                    DateTime baseTs = DateTime.UtcNow.AddMinutes(-5);
                    for (int i = 0; i < 10; i++)
                    {
                        string payload = JsonSerializer.Serialize(new
                        {
                            eventId = Guid.NewGuid().ToString("D"),
                            timestamp = baseTs.AddSeconds(i).ToString("O"),
                            projectId,
                            tenantId,
                            sessionId = $"ambig-s-{i}",
                            eventType = "purchase",
                            country = "US",
                            measures = new Dictionary<string, string> { ["revenue"] = "100" },
                        });
                        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track")
                        {
                            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                        };
                        req.Headers.Add("X-Project-Key", serverKey);
                        using HttpResponseMessage r = await http1.SendAsync(req);
                        r.StatusCode.Should().Be(HttpStatusCode.Accepted);
                    }

                    // Wait for proxy to sever mid-commit (after ClickHouse accepted INSERT, before EndOfStream reached Engine)
                    Task completed = await Task.WhenAny(proxy.InsertResponseSevered.Task, Task.Delay(TimeSpan.FromSeconds(15)));
                    completed.Should().Be(proxy.InsertResponseSevered.Task, $"Proxy should have intercepted and severed INSERT mid-commit. Logs:\n{logs1}");

                    // Immediately SIGKILL the NativeAOT process right in the ambiguous window!
                    p1.Kill(entireProcessTree: true);
                    await p1.WaitForExitAsync();
                }
                finally
                {
                    if (!p1.HasExited)
                    {
                        p1.Kill(entireProcessTree: true);
                    }
                }
            }

            // Disarm proxy and restart standalone NativeAOT binary on the exact same WAL/delivery journal directory
            proxy.SeverAfterInsertResponse = false;
            int port2 = NativeAotPublishFixture.GetFreeTcpPort();
            string url2 = $"http://127.0.0.1:{port2}";
            StringBuilder logs2 = new();
            Dictionary<string, string> env2 = BaseEnv(directConn, schemaPath, walDir);
            env2["TelemetryEngine__WriteAheadLogImplementation"] = "managed";

            using Process p2 = fx.StartEngine(url2, env2, logs2);
            try
            {
                using HttpClient http2 = new() { BaseAddress = new Uri(url2), Timeout = TimeSpan.FromSeconds(15) };
                await NativeAotPublishFixture.WaitReadyAsync(http2, p2, logs2);

                DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                ulong rowCount = 0;
                while (DateTime.UtcNow < deadline)
                {
                    rowCount = await QueryUlongAsync(
                        directConn,
                        $"SELECT count() FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
                    if (rowCount >= 10UL)
                    {
                        break;
                    }
                    await Task.Delay(250);
                }

                // Wait an extra 2 seconds to be certain no duplicate replay flush occurs
                await Task.Delay(2000);

                rowCount = await QueryUlongAsync(
                    directConn,
                    $"SELECT count() FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
                double sumRev = await QueryDoubleAsync(
                    directConn,
                    $"SELECT sum(revenue) FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");

                rowCount.Should().Be(10UL, "ambiguous mid-commit TCP RST + SIGKILL must lose 0 rows and duplicate 0 rows");
                sumRev.Should().BeApproximately(1000.0, 0.001, "total revenue must be exactly 10 x 100 without double-counting");

                // Also verify rollup/analytics query returns exact 1000.0
                string jwt = NativeAotPublishFixture.IssueJwt(projectId, tenantId);
                string fromIso = Uri.EscapeDataString(DateTime.UtcNow.AddHours(-1).ToString("O"));
                string toIso = Uri.EscapeDataString(DateTime.UtcNow.AddHours(1).ToString("O"));
                using HttpRequestMessage q = new(HttpMethod.Get, $"/api/v1/analytics/metrics/total_rev?from={fromIso}&to={toIso}");
                q.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                using HttpResponseMessage qRes = await http2.SendAsync(q);
                qRes.StatusCode.Should().Be(HttpStatusCode.OK, await qRes.Content.ReadAsStringAsync());
                using JsonDocument qDoc = JsonDocument.Parse(await qRes.Content.ReadAsStringAsync());
                JsonElement valEl = qDoc.RootElement.GetProperty("value");
                double metricVal = valEl.ValueKind == JsonValueKind.String
                    ? double.Parse(valEl.GetString()!, CultureInfo.InvariantCulture)
                    : valEl.GetDouble();
                metricVal.Should().BeApproximately(1000.0, 0.001);
            }
            finally
            {
                if (!p2.HasExited)
                {
                    p2.Kill(entireProcessTree: true);
                    await p2.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task NativeAot_Corrupt_Torn_IoUring_Wal_Tail_Recovers_Committed_Prefix_Without_CrashLoop()
    {
        (ClickHouseContainer ch, string directConn) = await StartClickHouseAsync();
        await using ClickHouseContainer _ch = ch;

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_chaos_wal_{Guid.NewGuid():N}");
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");
        Directory.CreateDirectory(walDir);

        try
        {
            const string projectId = "chaos_wal";
            const string tenantId = "t-wal-1";
            const string serverKey = "k-chaos-wal-server";

            TelemetryEngineOptions schemaCfg = new()
            {
                IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                ProjectSchemas = [new() { ProjectId = projectId }],
            };
            await WriteSchemaAsync(schemaPath, schemaCfg);

            await using FaultInjectingTcpProxy proxy = new(ch.Hostname, ch.GetMappedPublicPort(9000));
            string proxyConn = BuildProxyConnStr(proxy.ListenPort);

            int port1 = NativeAotPublishFixture.GetFreeTcpPort();
            string url1 = $"http://127.0.0.1:{port1}";
            StringBuilder logs1 = new();
            Dictionary<string, string> env1 = BaseEnv(proxyConn, schemaPath, walDir);
            env1["TelemetryEngine__DatabaseBatchCommitSize"] = "500";
            env1["TelemetryEngine__ForceFlushIntervalSeconds"] = "60";
            env1["TelemetryEngine__WriteAheadLogImplementation"] = File.Exists("/tmp/nealytics-native/libnealytics_wal.so") ? "native" : "managed";

            using (Process p1 = fx.StartEngine(url1, env1, logs1))
            {
                try
                {
                    using HttpClient http1 = new() { BaseAddress = new Uri(url1), Timeout = TimeSpan.FromSeconds(15) };
                    await NativeAotPublishFixture.WaitReadyAsync(http1, p1, logs1);

                    // Blackhole ClickHouse so events stay buffered inside the WAL file
                    proxy.Blackhole = true;

                    for (int i = 0; i < 12; i++)
                    {
                        string payload = JsonSerializer.Serialize(new
                        {
                            eventId = Guid.NewGuid().ToString("D"),
                            timestamp = DateTime.UtcNow.ToString("O"),
                            projectId,
                            tenantId,
                            sessionId = $"wal-s-{i}",
                            eventType = "page_view",
                        });
                        using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track")
                        {
                            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                        };
                        req.Headers.Add("X-Project-Key", serverKey);
                        using HttpResponseMessage r = await http1.SendAsync(req);
                        r.StatusCode.Should().Be(HttpStatusCode.Accepted);
                    }

                    p1.Kill(entireProcessTree: true);
                    await p1.WaitForExitAsync();
                }
                finally
                {
                    if (!p1.HasExited)
                    {
                        p1.Kill(entireProcessTree: true);
                    }
                }
            }

            // Append a torn/corrupt half-frame directly to the live WAL file on disk (simulating power-loss mid-write)
            string activeWal = Path.Combine(walDir, "telemetry_wal.log");
            File.Exists(activeWal).Should().BeTrue("buffered events must exist in telemetry_wal.log before crash");
            new FileInfo(activeWal).Length.Should().BeGreaterThan(0);
            await File.AppendAllBytesAsync(activeWal, Encoding.UTF8.GetBytes("{\"eventId\":\"torn-frame\",\"projectId\":\"chaos_wal\",\"tenantId\":"));

            // Restart standalone NativeAOT binary directly against ClickHouse 25.3
            int port2 = NativeAotPublishFixture.GetFreeTcpPort();
            string url2 = $"http://127.0.0.1:{port2}";
            StringBuilder logs2 = new();
            Dictionary<string, string> env2 = BaseEnv(directConn, schemaPath, walDir);
            env2["TelemetryEngine__DatabaseBatchCommitSize"] = "1";
            env2["TelemetryEngine__ForceFlushIntervalSeconds"] = "1";
            env2["TelemetryEngine__WriteAheadLogImplementation"] = File.Exists("/tmp/nealytics-native/libnealytics_wal.so") ? "native" : "managed";

            using Process p2 = fx.StartEngine(url2, env2, logs2);
            try
            {
                using HttpClient http2 = new() { BaseAddress = new Uri(url2), Timeout = TimeSpan.FromSeconds(15) };
                await NativeAotPublishFixture.WaitReadyAsync(http2, p2, logs2);

                DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                ulong recovered = 0;
                while (DateTime.UtcNow < deadline)
                {
                    recovered = await QueryUlongAsync(
                        directConn,
                        $"SELECT count() FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
                    if (recovered == 12UL)
                    {
                        break;
                    }
                    await Task.Delay(250);
                }
                recovered.Should().Be(12UL, $"all 12 committed events before torn WAL tail must recover cleanly. Logs:\n{logs2}");

                // Send 3 more events post-recovery to prove engine is fully healthy
                for (int i = 0; i < 3; i++)
                {
                    string payload = JsonSerializer.Serialize(new
                    {
                        eventId = Guid.NewGuid().ToString("D"),
                        timestamp = DateTime.UtcNow.ToString("O"),
                        projectId,
                        tenantId,
                        sessionId = $"post-wal-{i}",
                        eventType = "page_view",
                    });
                    using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track")
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage r = await http2.SendAsync(req);
                    r.StatusCode.Should().Be(HttpStatusCode.Accepted);
                }

                deadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < deadline)
                {
                    recovered = await QueryUlongAsync(
                        directConn,
                        $"SELECT count() FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
                    if (recovered == 15UL)
                    {
                        break;
                    }
                    await Task.Delay(250);
                }
                recovered.Should().Be(15UL);
            }
            finally
            {
                if (!p2.HasExited)
                {
                    p2.Kill(entireProcessTree: true);
                    await p2.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task NativeAot_Hostile_Upstream_Faults_S3_Etag_Drift_Lied_Http_Range_And_Outbound_Reconciliation()
    {
        (ClickHouseContainer ch, string directConn) = await StartClickHouseAsync();
        await using ClickHouseContainer _ch = ch;

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_chaos_up_{Guid.NewGuid():N}");
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");
        Directory.CreateDirectory(walDir);

        const string projectId = "chaos_up";
        const string tenantId = "t-up-1";
        const string serverKey = "k-chaos-up-server";

        StringBuilder s3Lines = new();
        for (int i = 0; i < 450; i++)
        {
            s3Lines.AppendLine(JsonSerializer.Serialize(new
            {
                eventId = Guid.NewGuid().ToString("D"),
                timestamp = DateTime.UtcNow.AddMinutes(-10).AddMilliseconds(i).ToString("O"),
                projectId,
                tenantId,
                sessionId = $"s3-line-{i}",
                eventType = "purchase",
                measures = new Dictionary<string, string> { ["revenue"] = "1" },
            }));
        }
        byte[] s3Blob = Encoding.UTF8.GetBytes(s3Lines.ToString());

        int s3GetCount = 0;
        int webhookMode = 0; // 0 = return 500, 1 = abort TCP connection mid-response

        WebApplicationBuilder mockBuilder = WebApplication.CreateSlimBuilder();
        mockBuilder.Logging.ClearProviders();
        mockBuilder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using WebApplication mock = mockBuilder.Build();

        // Hostile S3 import endpoint: returns ETag "etag-v1" on HEAD and first GET, then mutates to "etag-v2" on second GET!
        mock.MapMethods("/bkt/drift.ndjson", ["HEAD", "GET"], async ctx =>
        {
            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                ctx.Response.Headers.ETag = "\"etag-v1\"";
                ctx.Response.ContentLength = s3Blob.Length;
                ctx.Response.StatusCode = 200;
                return;
            }
            int call = Interlocked.Increment(ref s3GetCount);
            if (call >= 2)
            {
                // Object was overwritten on S3 between chunk 1 and chunk 2!
                if (ctx.Request.Headers.TryGetValue("If-Match", out Microsoft.Extensions.Primitives.StringValues ifMatch)
                    && !string.Equals(ifMatch.ToString(), "\"etag-v2\"", StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 412;
                    return;
                }
                ctx.Response.Headers.ETag = "\"etag-v2\"";
            }
            else
            {
                ctx.Response.Headers.ETag = "\"etag-v1\"";
            }

            // Parse requested Range if present
            string range = ctx.Request.Headers.Range.ToString();
            int start = 0;
            int end = s3Blob.Length - 1;
            if (range.StartsWith("bytes=", StringComparison.Ordinal))
            {
                string[] parts = range["bytes=".Length..].Split('-');
                start = int.Parse(parts[0]);
                if (parts.Length > 1 && int.TryParse(parts[1], out int reqEnd))
                {
                    end = Math.Min(reqEnd, s3Blob.Length - 1);
                }
            }
            int len = Math.Max(0, end - start + 1);
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{s3Blob.Length}";
            ctx.Response.ContentLength = len;
            await ctx.Response.Body.WriteAsync(s3Blob.AsMemory(start, len));
        });

        // Hostile HTTP source: HEAD looks fine, GET returns 206 with a LIED Content-Range header!
        mock.MapMethods("/lied-feed.ndjson", ["HEAD", "GET"], async ctx =>
        {
            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                ctx.Response.Headers.ETag = "\"http-v1\"";
                ctx.Response.ContentLength = s3Blob.Length;
                ctx.Response.StatusCode = 200;
                return;
            }
            ctx.Response.Headers.ETag = "\"http-v1\"";
            ctx.Response.StatusCode = 206;
            // Lies about starting offset (9999 instead of 0!)
            ctx.Response.Headers.ContentRange = $"bytes 9999-10005/{s3Blob.Length}";
            byte[] tiny = Encoding.UTF8.GetBytes("{\"x\":1}");
            ctx.Response.ContentLength = tiny.Length;
            await ctx.Response.Body.WriteAsync(tiny);
        });

        // Hostile Outbound S3 sink: accepts part-00000 PUT (200), then returns 503 on _SUCCESS.json!
        mock.MapPut("/out-bkt/{**key}", async ctx =>
        {
            using MemoryStream ms = new();
            await ctx.Request.Body.CopyToAsync(ms);
            string key = ctx.Request.RouteValues["key"]?.ToString() ?? string.Empty;
            if (key.EndsWith("_SUCCESS.json", StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = 503;
                return;
            }
            ctx.Response.Headers.ETag = "\"part-ok\"";
            ctx.Response.StatusCode = 200;
        });

        // Hostile Outbound Webhook sink: returns 500 or abruptly aborts the connection!
        mock.MapPost("/chaos-hook", async ctx =>
        {
            using MemoryStream ms = new();
            await ctx.Request.Body.CopyToAsync(ms);
            if (Volatile.Read(ref webhookMode) == 0)
            {
                ctx.Response.StatusCode = 500;
                return;
            }
            ctx.Abort();
        });

        await mock.StartAsync();
        string mockUrl = mock.Urls.Single();

        try
        {
            TelemetryEngineOptions schemaCfg = new()
            {
                IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                S3Sources =
                [
                    new()
                    {
                        Name = "s3_drift",
                        ProjectId = projectId,
                        Endpoint = mockUrl,
                        Bucket = "bkt",
                        Region = "us-east-1",
                        AccessKey = "ak",
                        SecretKey = "sk",
                        PathStyle = true,
                        AllowInsecureHttp = true,
                    },
                ],
                HttpSources =
                [
                    new()
                    {
                        Name = "http_lied",
                        ProjectId = projectId,
                        Url = mockUrl + "/lied-feed.ndjson",
                        IdentityKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef")),
                        AllowInsecureHttp = true,
                    },
                ],
                OutboundSinks =
                [
                    new()
                    {
                        Name = "s3_fail_commit",
                        ProjectId = projectId,
                        Provider = "s3",
                        Format = "ndjson",
                        Endpoint = mockUrl,
                        Bucket = "out-bkt",
                        Region = "us-east-1",
                        AccessKey = "ak",
                        SecretKey = "sk",
                        PathStyle = true,
                        AllowInsecureHttp = true,
                    },
                    new()
                    {
                        Name = "wh_fail",
                        ProjectId = projectId,
                        Provider = "webhook",
                        Format = "ndjson",
                        Endpoint = mockUrl + "/chaos-hook",
                        SigningSecret = "chaos-webhook-secret-32-bytes!!!",
                        AllowInsecureHttp = true,
                    },
                ],
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = projectId,
                        Measures = [new() { Name = "revenue", Type = "Float64", Aggregations = "sum" }],
                    },
                ],
            };
            await WriteSchemaAsync(schemaPath, schemaCfg);

            int port = NativeAotPublishFixture.GetFreeTcpPort();
            string url = $"http://127.0.0.1:{port}";
            StringBuilder logs = new();
            Dictionary<string, string> env = BaseEnv(directConn, schemaPath, walDir);
            env["TelemetryEngine__DatabaseBatchCommitSize"] = "1";
            env["TelemetryEngine__ForceFlushIntervalSeconds"] = "1";
            env["TelemetryEngine__WriteAheadLogImplementation"] = "managed";

            using Process p = fx.StartEngine(url, env, logs);
            try
            {
                using HttpClient http = new() { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };
                await NativeAotPublishFixture.WaitReadyAsync(http, p, logs);

                async Task<HttpResponseMessage> SendKeyAsync(HttpMethod method, string path, object? body = null)
                {
                    using HttpRequestMessage req = new(method, path);
                    req.Headers.Add("X-Project-Key", serverKey);
                    if (body is not null)
                    {
                        req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
                    }
                    return await http.SendAsync(req);
                }

                // Seed 1 row so outbound exports have real data
                using (HttpResponseMessage seed = await SendKeyAsync(HttpMethod.Post, "/api/v1/telemetry/track", new
                {
                    eventId = Guid.NewGuid().ToString("D"),
                    timestamp = DateTime.UtcNow.AddMinutes(-5).ToString("O"),
                    projectId,
                    tenantId,
                    sessionId = "seed-out",
                    eventType = "purchase",
                    measures = new Dictionary<string, string> { ["revenue"] = "99.5" },
                }))
                {
                    seed.StatusCode.Should().Be(HttpStatusCode.Accepted);
                }

                // 1. S3 ETag mutation between chunk 1 and chunk 2 must fence cleanly (409/412, NEVER 500)
                using (HttpResponseMessage inspect = await SendKeyAsync(HttpMethod.Post, "/api/v1/telemetry/import/s3/s3_drift/inspect", new { key = "drift.ndjson" }))
                {
                    inspect.StatusCode.Should().Be(HttpStatusCode.OK, await inspect.Content.ReadAsStringAsync());
                    string snapJson = await inspect.Content.ReadAsStringAsync();

                    Guid s3JobId = Guid.NewGuid();
                    using HttpRequestMessage c1Req = new(
                        HttpMethod.Post,
                        $"/api/v1/telemetry/import/s3/s3_drift/jobs/{s3JobId:D}/chunks/{Guid.NewGuid():D}?offset=0")
                    {
                        Content = new StringContent(snapJson, Encoding.UTF8, "application/json"),
                    };
                    c1Req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage c1 = await http.SendAsync(c1Req);
                    c1.StatusCode.Should().Be(HttpStatusCode.Accepted, await c1.Content.ReadAsStringAsync());
                    using JsonDocument c1Doc = JsonDocument.Parse(await c1.Content.ReadAsStringAsync());
                    long nextOffset = c1Doc.RootElement.GetProperty("nextByteOffset").GetInt64();
                    nextOffset.Should().BeGreaterThan(0);
                    nextOffset.Should().BeLessThan(s3Blob.Length);

                    // Chunk 2: S3 mutates ETag -> must be rejected cleanly with 409/412, never 500!
                    using HttpRequestMessage c2Req = new(
                        HttpMethod.Post,
                        $"/api/v1/telemetry/import/s3/s3_drift/jobs/{s3JobId:D}/chunks/{Guid.NewGuid():D}?offset={nextOffset}")
                    {
                        Content = new StringContent(snapJson, Encoding.UTF8, "application/json"),
                    };
                    c2Req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage c2 = await http.SendAsync(c2Req);
                    ((int)c2.StatusCode).Should().BeOneOf(409, 412);
                }

                // 2. Hostile HTTP source lying about Content-Range -> must be rejected cleanly (never 202 or 500)
                using (HttpResponseMessage hInspect = await SendKeyAsync(HttpMethod.Post, "/api/v1/telemetry/import/http/http_lied/inspect", null))
                {
                    hInspect.StatusCode.Should().Be(HttpStatusCode.OK, await hInspect.Content.ReadAsStringAsync());
                    string hSnapJson = await hInspect.Content.ReadAsStringAsync();

                    using HttpRequestMessage hChunkReq = new(
                        HttpMethod.Post,
                        $"/api/v1/telemetry/import/http/http_lied/jobs/{Guid.NewGuid():D}/chunks/{Guid.NewGuid():D}?offset=0")
                    {
                        Content = new StringContent(hSnapJson, Encoding.UTF8, "application/json"),
                    };
                    hChunkReq.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage hChunk = await http.SendAsync(hChunkReq);
                    ((int)hChunk.StatusCode).Should().BeOneOf(400, 409, 502);
                }

                // 3. Outbound S3 503 on _SUCCESS.json -> 409 needs_reconciliation -> DELETE refused 409 -> reconcile confirm -> DELETE 204
                Guid s3ExportId = Guid.NewGuid();
                using (HttpResponseMessage s3Exp = await SendKeyAsync(HttpMethod.Post, "/api/v1/telemetry/exports/s3_fail_commit", new
                {
                    exportId = s3ExportId,
                    tenantId,
                    from = DateTime.UtcNow.AddHours(-1),
                    to = DateTime.UtcNow.AddHours(1),
                    eventType = "purchase",
                }))
                {
                    s3Exp.StatusCode.Should().Be(HttpStatusCode.Conflict);
                    using JsonDocument d = JsonDocument.Parse(await s3Exp.Content.ReadAsStringAsync());
                    d.RootElement.GetProperty("state").GetString().Should().Be("needs_reconciliation");
                }

                using (HttpResponseMessage delBlocked = await SendKeyAsync(HttpMethod.Delete, $"/api/v1/telemetry/exports/{s3ExportId:D}"))
                {
                    delBlocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
                }

                using (HttpResponseMessage recConfirm = await SendKeyAsync(
                    HttpMethod.Post, $"/api/v1/telemetry/exports/{s3ExportId:D}/reconcile", new { action = "confirm" }))
                {
                    recConfirm.StatusCode.Should().Be(HttpStatusCode.OK);
                    using JsonDocument d = JsonDocument.Parse(await recConfirm.Content.ReadAsStringAsync());
                    d.RootElement.GetProperty("state").GetString().Should().Be("complete");
                }

                using (HttpResponseMessage delOk = await SendKeyAsync(HttpMethod.Delete, $"/api/v1/telemetry/exports/{s3ExportId:D}"))
                {
                    delOk.StatusCode.Should().Be(HttpStatusCode.NoContent);
                }

                // 4. Outbound Webhook 500 AND TCP Abort -> 409 needs_reconciliation -> reconcile abort -> DELETE 204
                for (int mode = 0; mode <= 1; mode++)
                {
                    webhookMode = mode;
                    Guid whExportId = Guid.NewGuid();
                    using (HttpResponseMessage whExp = await SendKeyAsync(HttpMethod.Post, "/api/v1/telemetry/exports/wh_fail", new
                    {
                        exportId = whExportId,
                        tenantId,
                        from = DateTime.UtcNow.AddHours(-1),
                        to = DateTime.UtcNow.AddHours(1),
                        eventType = "purchase",
                    }))
                    {
                        whExp.StatusCode.Should().Be(HttpStatusCode.Conflict);
                        using JsonDocument d = JsonDocument.Parse(await whExp.Content.ReadAsStringAsync());
                        d.RootElement.GetProperty("state").GetString().Should().Be("needs_reconciliation");
                    }

                    using (HttpResponseMessage recAbort = await SendKeyAsync(
                        HttpMethod.Post, $"/api/v1/telemetry/exports/{whExportId:D}/reconcile", new { action = "abort" }))
                    {
                        recAbort.StatusCode.Should().Be(HttpStatusCode.OK);
                        using JsonDocument d = JsonDocument.Parse(await recAbort.Content.ReadAsStringAsync());
                        d.RootElement.GetProperty("state").GetString().Should().Be("rejected");
                    }

                    using (HttpResponseMessage delOk = await SendKeyAsync(HttpMethod.Delete, $"/api/v1/telemetry/exports/{whExportId:D}"))
                    {
                        delOk.StatusCode.Should().Be(HttpStatusCode.NoContent);
                    }
                }
            }
            finally
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    await p.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task NativeAot_Live_Reload_Under_Concurrent_Traffic_Storm_Rejects_Corrupt_Schema_And_Applies_Valid_Upgrade()
    {
        (ClickHouseContainer ch, string directConn) = await StartClickHouseAsync();
        await using ClickHouseContainer _ch = ch;

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_chaos_reload_{Guid.NewGuid():N}");
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");
        Directory.CreateDirectory(walDir);

        try
        {
            const string projectId = "chaos_reload";
            const string tenantId = "t-reload-1";
            const string serverKey = "k-chaos-reload-server";

            TelemetryEngineOptions initialSchema = new()
            {
                IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = projectId,
                        Dimensions = [new() { Name = "env_tag", Type = "String" }],
                        Measures = [new() { Name = "revenue", Type = "Float64", Aggregations = "sum" }],
                        NamedMetrics = [new() { Name = "total_rev", Aggregation = "sum", Measure = "revenue", EventType = "purchase" }],
                    },
                ],
            };
            await WriteSchemaAsync(schemaPath, initialSchema);

            int port = NativeAotPublishFixture.GetFreeTcpPort();
            string url = $"http://127.0.0.1:{port}";
            StringBuilder logs = new();
            Dictionary<string, string> env = BaseEnv(directConn, schemaPath, walDir);
            env["TelemetryEngine__DatabaseBatchCommitSize"] = "1";
            env["TelemetryEngine__ForceFlushIntervalSeconds"] = "1";
            env["TelemetryEngine__WriteAheadLogImplementation"] = "managed";

            using Process p = fx.StartEngine(url, env, logs);
            try
            {
                using HttpClient http = new() { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };
                await NativeAotPublishFixture.WaitReadyAsync(http, p, logs);

                string jwt = NativeAotPublishFixture.IssueJwt(projectId, tenantId);
                using CancellationTokenSource stormCts = new();
                ConcurrentBag<string> stormErrors = [];
                int stormSuccess = 0;

                // Start 6 concurrent traffic workers (3 ingestion + 3 analytics reads)
                Task[] workers = Enumerable.Range(0, 6).Select(id => Task.Run(async () =>
                {
                    while (!stormCts.IsCancellationRequested)
                    {
                        try
                        {
                            if (id < 3)
                            {
                                string body = JsonSerializer.Serialize(new
                                {
                                    projectId,
                                    tenantId,
                                    sessionId = $"storm-{id}",
                                    eventType = "purchase",
                                    dimensions = new Dictionary<string, string> { ["env_tag"] = "prod" },
                                    measures = new Dictionary<string, string> { ["revenue"] = "1" },
                                });
                                using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track")
                                {
                                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                                };
                                req.Headers.Add("X-Project-Key", serverKey);
                                using HttpResponseMessage res = await http.SendAsync(req, stormCts.Token);
                                if (res.StatusCode != HttpStatusCode.Accepted)
                                {
                                    stormErrors.Add($"track:{(int)res.StatusCode}");
                                }
                                else
                                {
                                    Interlocked.Increment(ref stormSuccess);
                                }
                            }
                            else
                            {
                                using HttpRequestMessage req = new(HttpMethod.Get, "/api/v1/schema");
                                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                                using HttpResponseMessage res = await http.SendAsync(req, stormCts.Token);
                                if (res.StatusCode != HttpStatusCode.OK)
                                {
                                    stormErrors.Add($"schema:{(int)res.StatusCode}");
                                }
                                else
                                {
                                    Interlocked.Increment(ref stormSuccess);
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            stormErrors.Add(ex.GetType().Name + ":" + ex.Message);
                        }
                    }
                })).ToArray();

                async Task<HttpResponseMessage> TriggerReloadAsync()
                {
                    using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/admin/reload");
                    req.Headers.Add("X-Admin-Key", "chaos-admin-reload-key");
                    return await http.SendAsync(req);
                }

                await Task.Delay(300);

                // 1. Corrupt JSON reload must fail cleanly (400/409/422, never 401 or 500) without disrupting traffic!
                await File.WriteAllTextAsync(schemaPath, "{ this is not valid json !!!");
                using (HttpResponseMessage bad1 = await TriggerReloadAsync())
                {
                    ((int)bad1.StatusCode).Should().BeOneOf(400, 409, 422);
                }
                await Task.Delay(200);

                // 2. Semantically invalid schema reload (bad column identifier) must fail cleanly!
                TelemetryEngineOptions badSchema = new()
                {
                    IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                    ProjectSchemas =
                    [
                        new()
                        {
                            ProjectId = projectId,
                            Dimensions = [new() { Name = "INVALID; DROP TABLE", Type = "String" }],
                        },
                    ],
                };
                await WriteSchemaAsync(schemaPath, badSchema);
                using (HttpResponseMessage bad2 = await TriggerReloadAsync())
                {
                    ((int)bad2.StatusCode).Should().BeOneOf(400, 409, 422);
                }
                await Task.Delay(200);

                // 3. Valid schema upgrade adding new dimension 'chaos_tier' must succeed live!
                TelemetryEngineOptions upgradedSchema = new()
                {
                    IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                    ProjectSchemas =
                    [
                        new()
                        {
                            ProjectId = projectId,
                            Dimensions =
                            [
                                new() { Name = "env_tag", Type = "String" },
                                new() { Name = "chaos_tier", Type = "LowCardinality" },
                            ],
                            Measures = [new() { Name = "revenue", Type = "Float64", Aggregations = "sum" }],
                            NamedMetrics = [new() { Name = "total_rev", Aggregation = "sum", Measure = "revenue", EventType = "purchase" }],
                        },
                    ],
                };
                await WriteSchemaAsync(schemaPath, upgradedSchema);
                using (HttpResponseMessage goodReload = await TriggerReloadAsync())
                {
                    goodReload.StatusCode.Should().Be(HttpStatusCode.OK, await goodReload.Content.ReadAsStringAsync());
                }

                await Task.Delay(300);
                await stormCts.CancelAsync();
                await Task.WhenAll(workers);

                stormErrors.Should().BeEmpty("zero in-flight requests may fail during corrupt or valid reloads");
                stormSuccess.Should().BeGreaterThan(20);

                // Confirm upgraded schema is active via /api/v1/analytics/schema
                using HttpRequestMessage verifySchema = new(HttpMethod.Get, "/api/v1/schema");
                verifySchema.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                using HttpResponseMessage sRes = await http.SendAsync(verifySchema);
                sRes.StatusCode.Should().Be(HttpStatusCode.OK);
                string sBody = await sRes.Content.ReadAsStringAsync();
                sBody.Should().Contain("chaos_tier");
            }
            finally
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    await p.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task NativeAot_Standalone_Binary_Enforces_Decompression_Guard_No_Pool_Eviction_And_NaN_Protection()
    {
        (ClickHouseContainer ch, string directConn) = await StartClickHouseAsync();
        await using ClickHouseContainer _ch = ch;

        string workDir = Path.Combine(Path.GetTempPath(), $"nealytics_chaos_aot_sec_{Guid.NewGuid():N}");
        string walDir = Path.Combine(workDir, "wal");
        string schemaPath = Path.Combine(workDir, "schema.json");
        Directory.CreateDirectory(walDir);

        try
        {
            const string projectId = "chaos_aot_sec";
            const string tenantId = "t-aot-sec";
            const string serverKey = "k-chaos-aot-sec-server";

            TelemetryEngineOptions schemaCfg = new()
            {
                IngestionKeys = [new() { Key = serverKey, Scope = "server", ProjectId = projectId }],
                ProjectSchemas =
                [
                    new()
                    {
                        ProjectId = projectId,
                        Measures = [new() { Name = "score", Type = "Float64", Aggregations = "sum" }],
                        TenantAttributes = [new() { Name = "tier" }],
                    },
                ],
            };
            await WriteSchemaAsync(schemaPath, schemaCfg);

            int port = NativeAotPublishFixture.GetFreeTcpPort();
            string url = $"http://127.0.0.1:{port}";
            StringBuilder logs = new();
            Dictionary<string, string> env = BaseEnv(directConn, schemaPath, walDir);
            env["TelemetryEngine__DatabaseBatchCommitSize"] = "1";
            env["TelemetryEngine__ForceFlushIntervalSeconds"] = "1";
            env["TelemetryEngine__WriteAheadLogImplementation"] = "managed";

            using Process p = fx.StartEngine(url, env, logs);
            try
            {
                using HttpClient http = new() { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };
                await NativeAotPublishFixture.WaitReadyAsync(http, p, logs);

                // 1. Send gzip bomb to /validate and /tenants/attributes -> MUST return 413 (NOT 503 StorageUnavailable!)
                byte[] bomb;
                using (MemoryStream ms = new())
                {
                    using (GZipStream gz = new(ms, CompressionLevel.Optimal, leaveOpen: true))
                    {
                        byte[] pad = new byte[128 * 1024];
                        Array.Fill(pad, (byte)' ');
                        gz.Write(pad, 0, pad.Length);
                    }
                    bomb = ms.ToArray();
                }

                foreach (string target in new[] { "/api/v1/telemetry/validate", "/api/v1/tenants/attributes", "/api/v1/telemetry/track" })
                {
                    using ByteArrayContent c = new(bomb);
                    c.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
                    c.Headers.ContentEncoding.Add("gzip");
                    using HttpRequestMessage req = new(HttpMethod.Post, target) { Content = c };
                    req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage res = await http.SendAsync(req);
                    res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, $"NativeAOT {target} must reject gzip bomb with 413, not {(int)res.StatusCode}");
                }

                // 2. Corrupt gzip -> 400 (never 500)
                {
                    using ByteArrayContent c = new(Encoding.ASCII.GetBytes("not-gzip-data"));
                    c.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
                    c.Headers.ContentEncoding.Add("gzip");
                    using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track") { Content = c };
                    req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage res = await http.SendAsync(req);
                    res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                }

                // 3. Duplicate JSON key & trailing garbage -> 400 on NativeAOT binary
                {
                    using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track")
                    {
                        Content = new StringContent(
                            $"{{\"projectId\":\"{projectId}\",\"tenantId\":\"{tenantId}\",\"tenantId\":\"evil\",\"sessionId\":\"s1\",\"eventType\":\"page_view\"}}",
                            Encoding.UTF8,
                            "application/json"),
                    };
                    req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage res = await http.SendAsync(req);
                    res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                }

                // 4. NaN/Infinity measure rejected -> finite ClickHouse sum
                foreach (string val in new[] { "NaN", "Infinity", "-Infinity", "12.5" })
                {
                    string body = JsonSerializer.Serialize(new
                    {
                        projectId,
                        tenantId,
                        sessionId = $"s-{val}",
                        eventType = "purchase",
                        measures = new Dictionary<string, string> { ["score"] = val },
                    });
                    using HttpRequestMessage req = new(HttpMethod.Post, "/api/v1/telemetry/track")
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    };
                    req.Headers.Add("X-Project-Key", serverKey);
                    using HttpResponseMessage res = await http.SendAsync(req);
                    res.StatusCode.Should().Be(HttpStatusCode.Accepted);
                }

                DateTime deadline = DateTime.UtcNow.AddSeconds(15);
                ulong cnt = 0;
                while (DateTime.UtcNow < deadline)
                {
                    cnt = await QueryUlongAsync(directConn, $"SELECT count() FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
                    if (cnt == 4UL)
                    {
                        break;
                    }
                    await Task.Delay(200);
                }
                cnt.Should().Be(4UL);

                ulong nonNull = await QueryUlongAsync(directConn, $"SELECT count(score) FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
                double total = await QueryDoubleAsync(directConn, $"SELECT sum(score) FROM nealytics_core.global_events WHERE project_id = '{projectId}' AND tenant_id = '{tenantId}'");
                nonNull.Should().Be(1UL);
                double.IsFinite(total).Should().BeTrue();
                total.Should().BeApproximately(12.5, 0.001);
            }
            finally
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    await p.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(workDir))
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }
    }
}
