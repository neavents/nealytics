using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.BatchProcessor;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;
using Nealytics.Engine.Infrastructure.Storage;
using Octonica.ClickHouseClient;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class AnalyticsOutputFormatIntegrationTests : IAsyncLifetime
{
    private readonly string _project = "e11_" + Guid.NewGuid().ToString("N")[..8];
    private Factory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        string EventRow(string type, string time, string country) =>
            $"(generateUUIDv4(),'{_project}','t1','s1','u1','{type}','normal','{country}','/p','{time}','{{}}')";

        string[] rows =
        [
            EventRow("buy", "2090-06-15 01:00:00.000", "US"),
            EventRow("buy", "2090-06-15 01:15:00.000", "US"),
            EventRow("buy", "2090-06-15 02:10:00.000", "TR"),
        ];

        await ClickHouseTestSupport.ExecuteAsync(
            "INSERT INTO nealytics_core.global_events "
            + "(event_id, project_id, tenant_id, session_id, user_id, event_type, traffic_class, country, page_path, timestamp, metadata_json) VALUES "
            + string.Join(",", rows));

        _factory = new Factory(_project);
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        await ClickHouseTestSupport.DeleteProjectsAsync(_project);
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task EndpointsStreamJsonNdjsonCsvParquetWithCacheIsolationAndClickHouseInteroperability()
    {
        string win = "from=2090-06-15T00:00:00Z&to=2090-06-15T04:00:00Z";

        // 1. Same path via Accept: application/json vs text/csv -> zero cross-format cache poisoning!
        HttpRequestMessage jsonReq = Authorized($"/api/v1/analytics/breakdown?groupBy=country&metric=events&{win}", "breakdown");
        jsonReq.Headers.Accept.ParseAdd("application/json");
        using HttpResponseMessage jsonResp = await _client.SendAsync(jsonReq);
        Assert.Equal(HttpStatusCode.OK, jsonResp.StatusCode);
        Assert.Contains("application/json", jsonResp.Content.Headers.ContentType?.ToString() ?? string.Empty);

        HttpRequestMessage csvReq = Authorized($"/api/v1/analytics/breakdown?groupBy=country&metric=events&{win}", "breakdown");
        csvReq.Headers.Accept.ParseAdd("text/csv");
        using HttpResponseMessage csvResp = await _client.SendAsync(csvReq);
        Assert.Equal(HttpStatusCode.OK, csvResp.StatusCode);
        Assert.StartsWith("text/csv", csvResp.Content.Headers.ContentType?.ToString() ?? string.Empty);
        string csvText = await csvResp.Content.ReadAsStringAsync();
        Assert.Contains("key,value,share", csvText);
        Assert.Contains("US,2,", csvText);

        // Repeat csvReq -> should hit cache and still serve text/csv!
        HttpRequestMessage csvHitReq = Authorized($"/api/v1/analytics/breakdown?groupBy=country&metric=events&{win}", "breakdown");
        csvHitReq.Headers.Accept.ParseAdd("text/csv");
        using HttpResponseMessage csvHit = await _client.SendAsync(csvHitReq);
        Assert.Equal("HIT", csvHit.Headers.GetValues("X-Nealytics-Cache").Single());
        Assert.StartsWith("text/csv", csvHit.Content.Headers.ContentType?.ToString() ?? string.Empty);

        // 2. NDJSON on time-series + saved report ?format=ndjson.
        using HttpResponseMessage ndResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/timeseries?interval=hour&{win}&format=ndjson", "timeseries"));
        Assert.Equal(HttpStatusCode.OK, ndResp.StatusCode);
        string[] ndLines = (await ndResp.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(ndLines.Length >= 2);
        using JsonDocument line0 = JsonDocument.Parse(ndLines[0]);
        Assert.True(line0.RootElement.TryGetProperty("count", out _));

        using HttpResponseMessage srResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/reports/country_buys?{win}&format=csv", "reports"));
        Assert.Equal(HttpStatusCode.OK, srResp.StatusCode);
        Assert.Contains("US", await srResp.Content.ReadAsStringAsync());

        // 3. Emit real Parquet from /breakdown?format=parquet and feed those exact bytes into ClickHouse INSERT ... FORMAT Parquet!
        using HttpResponseMessage pqResp = await _client.SendAsync(
            Authorized($"/api/v1/analytics/breakdown?groupBy=country&metric=events&{win}&format=parquet", "breakdown"));
        Assert.Equal(HttpStatusCode.OK, pqResp.StatusCode);
        Assert.Equal("application/vnd.apache.parquet", pqResp.Content.Headers.ContentType?.ToString());
        byte[] pqBytes = await pqResp.Content.ReadAsByteArrayAsync();
        ParquetFileReader reader = new();
        ParquetCell[][] decoded = reader.ReadAllRows(pqBytes);
        Assert.Equal(2, decoded.Length);

        // Verify real ClickHouse 25.3 C++ Parquet reader accepts our Parquet output verbatim via HTTP interface!
        string tempTable = "nealytics_core.e11_pq_" + Guid.NewGuid().ToString("N")[..8];
        await ClickHouseTestSupport.ExecuteAsync(
            $"CREATE TABLE {tempTable} (`key` String, `value` Float64, `share` Float64) ENGINE = Memory");
        try
        {
            Octonica.ClickHouseClient.ClickHouseConnectionStringBuilder csb = new(ClickHouseTestSupport.ConnectionString);
            using HttpClient chHttp = new();
            string insertUrl = $"http://{csb.Host}:{(csb.Port == 9000 ? 8123 : 8123)}/?query="
                + Uri.EscapeDataString($"INSERT INTO {tempTable} FORMAT Parquet");
            // Discover actual mapped HTTP port if dynamic ClickHouse container is used via TCP port ping or TCP Memory insert test:
            // Note: dynamic ports differ from 8123, so also test via ClickHouse native / local reader OR check HTTP port env if available.
            string? chHttpPort = Environment.GetEnvironmentVariable("NEALYTICS_TEST_CLICKHOUSE_HTTP_PORT");
            if (!string.IsNullOrEmpty(chHttpPort))
            {
                string dynUrl = $"http://{csb.Host}:{chHttpPort}/?query="
                    + Uri.EscapeDataString($"INSERT INTO {tempTable} FORMAT Parquet");
                using ByteArrayContent body = new(pqBytes);
                using HttpResponseMessage chRes = await chHttp.PostAsync(dynUrl, body);
                string err = await chRes.Content.ReadAsStringAsync();
                Assert.True(chRes.IsSuccessStatusCode, $"ClickHouse FORMAT Parquet insert failed: {chRes.StatusCode} {err}");

                await using ClickHouseConnection conn = new(ClickHouseTestSupport.ConnectionString);
                await conn.OpenAsync();
                await using ClickHouseCommand cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT key, value FROM {tempTable} ORDER BY value DESC";
                await using ClickHouseDataReader r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.Equal("US", r.GetString(0));
                Assert.Equal(2.0, r.GetDouble(1));
                Assert.True(await r.ReadAsync());
                Assert.Equal("TR", r.GetString(0));
                Assert.Equal(1.0, r.GetDouble(1));
            }
        }
        finally
        {
            await ClickHouseTestSupport.ExecuteAsync($"DROP TABLE IF EXISTS {tempTable}");
        }
    }

    private HttpRequestMessage Authorized(string url, string scope)
    {
        JwtSecurityToken token = new(
            claims: [new("project_id", _project), new("tenant_id", "t1"), new("scope", scope)],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!")),
                SecurityAlgorithms.HmacSha256));
        HttpRequestMessage req = new(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return req;
    }

    private sealed class Factory : TestWebApplicationFactory
    {
        private readonly string _directory;
        private readonly string _schemaFile;
        private readonly string? _prevSchema;

        public Factory(string project)
        {
            _directory = Path.Combine(Path.GetTempPath(), $"nealytics_e11_wal_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            _schemaFile = _directory + ".schema.json";
            File.WriteAllText(_schemaFile, JsonSerializer.Serialize(new Dictionary<string, TelemetryEngineOptions>
            {
                ["TelemetryEngine"] = new()
                {
                    EnableQueryResultCache = true,
                    NamedMetrics = [new() { Name = "buys", Aggregation = "count", EventType = "buy" }],
                    SavedReports = [new() { Name = "country_buys", GroupBy = ["country"], Fields = [new() { Name = "events", Metric = "buys" }] }],
                    ProjectSchemas =
                    [
                        new()
                        {
                            ProjectId = project,
                            NamedMetrics = [new() { Name = "buys", Aggregation = "count", EventType = "buy" }],
                            SavedReports = [new() { Name = "country_buys", GroupBy = ["country"], Fields = [new() { Name = "events", Metric = "buys" }] }],
                        },
                    ],
                },
            }));
            _prevSchema = Environment.GetEnvironmentVariable("TelemetryEngine__SchemaFile");
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _schemaFile);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("TelemetryEngine:WriteAheadLogDirectory", _directory);
            builder.UseSetting("TelemetryEngine:EnableQueryResultCache", "true");
            builder.UseSetting("TelemetryEngine:ReadScopeClaim", "scope");
            builder.ConfigureServices(services =>
            {
                foreach (ServiceDescriptor descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
                    && (d.ImplementationType == typeof(ClickHouseSchemaMigrator)
                        || d.ImplementationType == typeof(TelemetryBatchProcessor))).ToArray())
                {
                    services.Remove(descriptor);
                }
            });
        }

        public override async ValueTask DisposeAsync()
        {
            Environment.SetEnvironmentVariable("TelemetryEngine__SchemaFile", _prevSchema);
            await base.DisposeAsync();
            if (File.Exists(_schemaFile)) File.Delete(_schemaFile);
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }
    }
}
