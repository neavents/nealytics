using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace Nealytics.Engine.Tests.Integration;

[Collection("ClickHouse")]
public sealed class ImportJobIntegrationTests
{
    [Theory]
    [InlineData("managed", false)]
    [InlineData("custom", false)]
    [InlineData("managed", true)]
    [InlineData("custom", true)]
    public async Task ConfirmedChunkRetriesPreserveTheStoredEventSetAndAggregate(string path, bool mapped)
    {
        string suffix = Guid.NewGuid().ToString("N")[..12];
        string project = "d1_" + suffix;
        string measure = "d1_amount_" + suffix;
        await using var factory = new NdjsonImportIntegrationTests.Factory(project, measure, path, mapped, jobs: true);
        using var client = factory.CreateClient();
        string Event(int value) => mapped ? JsonSerializer.Serialize(new
        {
            source = new { id = Guid.NewGuid(), time = DateTime.UtcNow.AddHours(-1), tenant = "t", amount = value }
        }) : JsonSerializer.Serialize(new
        {
            eventId = Guid.NewGuid(), timestamp = DateTime.UtcNow.AddHours(-1), projectId = project,
            tenantId = "t", eventType = "action", measures = new Dictionary<string, string> { [measure] = value.ToString() }
        });
        string first = Event(2) + "\r\n";
        string second = Event(4);
        long total = Encoding.UTF8.GetByteCount(first + second);
        string source = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(first + second)));
        Guid job = Guid.NewGuid();
        string route = "/api/v1/telemetry/import/jobs/" + job;
        HttpRequestMessage Chunk(Guid chunk, string body, long offset) {
            var request = new HttpRequestMessage(HttpMethod.Post, route + "/chunks/" + chunk + "?offset=" + offset + "&k=import-key")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson")
            };
            request.Headers.Add("X-Import-Source", source);
            request.Headers.Add("X-Import-Source-Bytes", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return request;
        }
        try
        {
            string? latest = null;
            foreach (var chunk in new[] { (Guid.NewGuid(), first, 0L, "ready"), (Guid.NewGuid(), second, (long)Encoding.UTF8.GetByteCount(first), "complete") })
            {
                using var request = Chunk(chunk.Item1, chunk.Item2, chunk.Item3);
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                latest = await response.Content.ReadAsStringAsync();
                using var result = JsonDocument.Parse(latest);
                Assert.Equal(chunk.Item4, result.RootElement.GetProperty("state").GetString());
                using var retry = Chunk(chunk.Item1, chunk.Item2, chunk.Item3);
                using var repeated = await client.SendAsync(retry);
                Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
                Assert.Equal(latest, await repeated.Content.ReadAsStringAsync());
                using var listing = await client.GetAsync("/api/v1/telemetry/import/jobs?k=import-key&limit=1");
                Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
                using var page = JsonDocument.Parse(await listing.Content.ReadAsStringAsync());
                Assert.Equal(latest,
                    Assert.Single(page.RootElement.GetProperty("jobs").EnumerateArray()).GetRawText());
                Assert.True(!page.RootElement.TryGetProperty("nextAfter", out var after) || after.ValueKind == JsonValueKind.Null);
            }
            using var status = await client.GetAsync(route + "?k=import-key");
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            Assert.Equal(latest, await status.Content.ReadAsStringAsync());
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
            while (await ClickHouseTestSupport.CountAsync(project) != 2) await Task.Delay(25, deadline.Token);
            var token = new JwtSecurityToken(claims: [new Claim("project_id", project), new Claim("tenant_id", "t")],
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!")), SecurityAlgorithms.HmacSha256));
            using var query = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/total");
            query.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
            using var aggregate = await client.SendAsync(query);
            Assert.Equal(HttpStatusCode.OK, aggregate.StatusCode);
            using var metric = JsonDocument.Parse(await aggregate.Content.ReadAsStringAsync());
            Assert.Equal("6", metric.RootElement.GetProperty("value").GetString());
            Assert.Equal("raw", metric.RootElement.GetProperty("source").GetString());
            Assert.Equal(2, await ClickHouseTestSupport.CountAsync(project));
        }
        finally
        {
            await factory.DisposeAsync();
            await ClickHouseTestSupport.DeleteProjectsAsync(project);
            await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {measure}");
        }
    }

    [Fact]
    public async Task UncertainJobsCanBeDiscardedConfirmedAndAbortedAgainstClickHouse()
    {
        string suffix = Guid.NewGuid().ToString("N")[..12];
        string project = "d4_" + suffix;
        string measure = "d4_amount_" + suffix;
        await using var factory = new NdjsonImportIntegrationTests.Factory(project, measure, "custom", false, jobs: true);
        using var client = factory.CreateClient();
        string Event(int value) => JsonSerializer.Serialize(new
        {
            eventId = Guid.NewGuid(),
            timestamp = DateTime.UtcNow.AddHours(-1),
            projectId = project,
            tenantId = "t",
            eventType = "action",
            measures = new Dictionary<string, string> { [measure] = value.ToString() }
        });

        string first = Event(2) + "\n";
        string second = Event(5);
        long total = Encoding.UTF8.GetByteCount(first + second);
        string source = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(first + second)));

        HttpRequestMessage Reconcile(Guid job, string json) =>
            new(HttpMethod.Post, $"/api/v1/telemetry/import/jobs/{job}/reconcile?k=import-key")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

        HttpRequestMessage Chunk(Guid job, Guid chunk, string body, long offset)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/telemetry/import/jobs/{job}/chunks/{chunk}?offset={offset}&k=import-key")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson")
            };
            request.Headers.Add("X-Import-Source", source);
            request.Headers.Add("X-Import-Source-Bytes", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return request;
        }

        try
        {
            // Job 1: confirm chunk 1 after restart-uncertain marker, discard chunk 2, then re-upload chunk 2 to completion.
            Guid job1 = Guid.NewGuid();
            Guid chunk1 = Guid.NewGuid();
            int firstBytes = Encoding.UTF8.GetByteCount(first);
            int secondBytes = Encoding.UTF8.GetByteCount(second);

            // Submit chunk 1 cleanly, then seed chunk 2 as uncertain in store/journal.
            using (var c1 = Chunk(job1, chunk1, first, 0))
            using (var r1 = await client.SendAsync(c1))
            {
                Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);
            }

            var store = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<Features.ImportJobs.ImportJobStore>(factory.Services);
            var contracts = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<Features.ImportJobs.ImportJobContracts>(factory.Services);
            Guid uncertainChunk = Guid.NewGuid();
            store.Save(new(1, job1, project, source, total, contracts.Find(project), "processing",
                firstBytes, 1, uncertainChunk, firstBytes, secondBytes,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(second))), null));
            store.MarkUncertain(job1);

            using (var discard = Reconcile(job1, "{\"action\":\"discard\"}"))
            using (var response = await client.SendAsync(discard))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal("ready", doc.RootElement.GetProperty("state").GetString());
                Assert.Equal(firstBytes, doc.RootElement.GetProperty("nextByteOffset").GetInt64());
            }

            using (var replacement = Chunk(job1, Guid.NewGuid(), second, firstBytes))
            using (var r2 = await client.SendAsync(replacement))
            {
                Assert.Equal(HttpStatusCode.Accepted, r2.StatusCode);
                using var doc = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
                Assert.Equal("complete", doc.RootElement.GetProperty("state").GetString());
            }

            // Job 2: confirm uncertain chunk directly.
            Guid job2 = Guid.NewGuid();
            Guid chunk2Confirm = Guid.NewGuid();
            store.Save(new(1, job2, project, source, total, contracts.Find(project), "processing",
                0, 0, chunk2Confirm, 0, firstBytes,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(first))), null));
            store.MarkUncertain(job2);

            using (var confirm = Reconcile(job2, "{\"action\":\"confirm\",\"acceptedRecords\":1}"))
            using (var response = await client.SendAsync(confirm))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal("ready", doc.RootElement.GetProperty("state").GetString());
                Assert.Equal(firstBytes, doc.RootElement.GetProperty("nextByteOffset").GetInt64());
            }

            // Job 3: abort uncertain chunk and prove subsequent upload is fenced as terminal.
            Guid job3 = Guid.NewGuid();
            store.Save(new(1, job3, project, source, total, contracts.Find(project), "processing",
                0, 0, Guid.NewGuid(), 0, firstBytes,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(first))), null));
            store.MarkUncertain(job3);

            using (var abort = Reconcile(job3, "{\"action\":\"abort\"}"))
            using (var response = await client.SendAsync(abort))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal("rejected", doc.RootElement.GetProperty("state").GetString());
            }

            using (var blocked = Chunk(job3, Guid.NewGuid(), first, 0))
            using (var response = await client.SendAsync(blocked))
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal("{\"error\":\"job_terminal\"}", await response.Content.ReadAsStringAsync());
            }

            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
            while (await ClickHouseTestSupport.CountAsync(project) != 2) await Task.Delay(25, deadline.Token);
            Assert.Equal(2, await ClickHouseTestSupport.CountAsync(project));
        }
        finally
        {
            await factory.DisposeAsync();
            await ClickHouseTestSupport.DeleteProjectsAsync(project);
            await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {measure}");
        }
    }

    [Fact]
    public async Task TerminalJobDeletionReclaimsCapacityWithoutAffectingClickHouseEvents()
    {
        string suffix = Guid.NewGuid().ToString("N")[..12];
        string project = "d5_" + suffix;
        string measure = "d5_amount_" + suffix;
        await using var factory = new NdjsonImportIntegrationTests.Factory(
            project, measure, "custom", false, jobs: true, configure: options => options.ImportJobMaxJobs = 1);
        using var client = factory.CreateClient();
        string Event(int value) => JsonSerializer.Serialize(new
        {
            eventId = Guid.NewGuid(),
            timestamp = DateTime.UtcNow.AddHours(-1),
            projectId = project,
            tenantId = "t",
            eventType = "action",
            measures = new Dictionary<string, string> { [measure] = value.ToString() }
        });

        string firstBody = Event(3);
        string secondBody = Event(7);
        int firstBytes = Encoding.UTF8.GetByteCount(firstBody);
        int secondBytes = Encoding.UTF8.GetByteCount(secondBody);
        string firstSource = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(firstBody)));
        string secondSource = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secondBody)));

        HttpRequestMessage Chunk(Guid job, string source, long total, string body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post,
                $"/api/v1/telemetry/import/jobs/{job}/chunks/{Guid.NewGuid()}?offset=0&k=import-key")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson")
            };
            request.Headers.Add("X-Import-Source", source);
            request.Headers.Add("X-Import-Source-Bytes", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return request;
        }

        try
        {
            Guid job1 = Guid.NewGuid();
            using (var r1 = await client.SendAsync(Chunk(job1, firstSource, firstBytes, firstBody)))
            {
                Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);
            }

            Guid job2 = Guid.NewGuid();
            using (var cap = await client.SendAsync(Chunk(job2, secondSource, secondBytes, secondBody)))
            {
                Assert.Equal(HttpStatusCode.Conflict, cap.StatusCode);
                Assert.Equal("{\"error\":\"job_capacity\"}", await cap.Content.ReadAsStringAsync());
            }

            using (var delete = await client.DeleteAsync($"/api/v1/telemetry/import/jobs/{job1}?k=import-key"))
            {
                Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            }

            using (var r2 = await client.SendAsync(Chunk(job2, secondSource, secondBytes, secondBody)))
            {
                Assert.Equal(HttpStatusCode.Accepted, r2.StatusCode);
                using var doc = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
                Assert.Equal("complete", doc.RootElement.GetProperty("state").GetString());
            }

            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
            while (await ClickHouseTestSupport.CountAsync(project) != 2) await Task.Delay(25, deadline.Token);
            Assert.Equal(2, await ClickHouseTestSupport.CountAsync(project));
        }
        finally
        {
            await factory.DisposeAsync();
            await ClickHouseTestSupport.DeleteProjectsAsync(project);
            await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {measure}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckpointedCsvImportJobsPersistMultilineQuotedChunksToClickHouse(bool csvOnly)
    {
        string suffix = Guid.NewGuid().ToString("N")[..12];
        string project = "e9_" + suffix;
        string measure = "e9_amount_" + suffix;
        await using var factory = new NdjsonImportIntegrationTests.Factory(
            project, measure, "custom", mapped: false, jobs: true, configure: options =>
            {
                options.EnableNdjsonImport = !csvOnly;
                options.EnableCsvImport = true;
                options.CsvSourceMappings[project] = new()
                {
                    Fields = new()
                    {
                        ["eventId"] = new() { Path = ["id"] },
                        ["timestamp"] = new() { Path = ["occurred_at"] },
                        ["projectId"] = new() { Default = project },
                        ["tenantId"] = new() { Path = ["tenant"] },
                        ["eventType"] = new() { Default = "action" },
                        ["measures." + measure] = new() { Path = ["amount"] }
                    }
                };
            });
        using var client = factory.CreateClient();

        byte[] bom = [0xEF, 0xBB, 0xBF];
        string chunk1 = $"id,occurred_at,tenant,amount\n{Guid.NewGuid():D},{DateTime.UtcNow.AddHours(-1):O},\"line\nbreak\",4\r\n";
        byte[] chunk1Bytes = bom.Concat(Encoding.UTF8.GetBytes(chunk1)).ToArray();
        byte[] chunk2Bytes = Encoding.UTF8.GetBytes($"{Guid.NewGuid():D},{DateTime.UtcNow.AddHours(-1):O},plain,6");
        long total = chunk1Bytes.Length + chunk2Bytes.Length;
        string source = Convert.ToHexString(SHA256.HashData(chunk1Bytes.Concat(chunk2Bytes).ToArray()));
        Guid job = Guid.NewGuid();

        HttpRequestMessage SendCsv(Guid chunk, byte[] payload, long offset)
        {
            var req = new HttpRequestMessage(HttpMethod.Post,
                $"/api/v1/telemetry/import/jobs/{job}/chunks/{chunk}?offset={offset}&k=import-key")
            {
                Content = new ByteArrayContent(payload)
            };
            req.Content.Headers.ContentType = new("text/csv");
            req.Headers.Add("X-Import-Source", source);
            req.Headers.Add("X-Import-Source-Bytes", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return req;
        }

        try
        {
            Guid c1 = Guid.NewGuid();
            using (var r1 = await client.SendAsync(SendCsv(c1, chunk1Bytes, 0)))
            {
                Assert.Equal(HttpStatusCode.Accepted, r1.StatusCode);
                using var doc = JsonDocument.Parse(await r1.Content.ReadAsStringAsync());
                Assert.Equal("ready", doc.RootElement.GetProperty("state").GetString());
            }

            using (var r2 = await client.SendAsync(SendCsv(Guid.NewGuid(), chunk2Bytes, chunk1Bytes.Length)))
            {
                Assert.Equal(HttpStatusCode.Accepted, r2.StatusCode);
                using var doc = JsonDocument.Parse(await r2.Content.ReadAsStringAsync());
                Assert.Equal("complete", doc.RootElement.GetProperty("state").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("acceptedRecords").GetInt64());
            }

            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
            while (await ClickHouseTestSupport.CountAsync(project) != 2) await Task.Delay(25, deadline.Token);

            var token = new JwtSecurityToken(claims: [new Claim("project_id", project), new Claim("tenant_id", "plain")],
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes("this-is-a-test-jwt-key-at-least-32-bytes-long!!")), SecurityAlgorithms.HmacSha256));
            using var query = new HttpRequestMessage(HttpMethod.Get, "/api/v1/analytics/metrics/total");
            query.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
            using var agg = await client.SendAsync(query);
            Assert.Equal(HttpStatusCode.OK, agg.StatusCode);
            using var metric = JsonDocument.Parse(await agg.Content.ReadAsStringAsync());
            Assert.Equal("6", metric.RootElement.GetProperty("value").GetString());
        }
        finally
        {
            await factory.DisposeAsync();
            await ClickHouseTestSupport.DeleteProjectsAsync(project);
            await ClickHouseTestSupport.ExecuteAsync($"ALTER TABLE nealytics_core.global_events DROP COLUMN IF EXISTS {measure}");
        }
    }
}
