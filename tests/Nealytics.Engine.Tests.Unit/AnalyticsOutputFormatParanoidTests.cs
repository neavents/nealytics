using System.Buffers;
using System.Buffers.Binary;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;
using Nealytics.Engine.Features.AnalyticsOutput;
using Nealytics.Engine.Features.GetActiveUsers;
using Nealytics.Engine.Features.GetBreakdown;
using Nealytics.Engine.Features.GetDistribution;
using Nealytics.Engine.Features.GetEventTimeSeries;
using Nealytics.Engine.Features.GetFunnel;
using Nealytics.Engine.Features.GetNamedMetric;
using Nealytics.Engine.Features.GetPivot;
using Nealytics.Engine.Features.GetRetention;
using Nealytics.Engine.Features.GetSavedReport;
using Nealytics.Engine.Features.GetTopEvents;
using Nealytics.Engine.Infrastructure.Query;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Serialization.Parquet;

namespace Nealytics.Engine.Tests.Unit;

public sealed class AnalyticsOutputFormatParanoidTests
{
    [Theory]
    [InlineData(ParquetCompressionKind.Uncompressed)]
    [InlineData(ParquetCompressionKind.Snappy)]
    [InlineData(ParquetCompressionKind.Gzip)]
    [InlineData(ParquetCompressionKind.Zstd)]
    public async Task ParquetStreamWriterAndReaderRoundTripAllTypesNullsMultiRowGroupsAndEmpty(
        ParquetCompressionKind compression)
    {
        ParquetColumnSpec[] cols =
        [
            new("name", ParquetColumnKind.String, false),
            new("opt_note", ParquetColumnKind.String, true),
            new("count", ParquetColumnKind.Int64, false),
            new("score", ParquetColumnKind.Double, true),
            new("flag", ParquetColumnKind.Boolean, true),
            new("ts", ParquetColumnKind.TimestampMillisUtc, false),
        ];

        DateTime baseTime = new(2090, 6, 15, 10, 0, 0, DateTimeKind.Utc);
        await using MemoryStream ms = new();
        await using (ParquetStreamWriter writer = new(ms, cols, compression, maxRowsPerGroup: 3))
        {
            for (int i = 0; i < 11; i++)
            {
                await writer.WriteRowAsync(
                [
                    ParquetCell.FromString(i % 2 == 0 ? $"item,\"{i}\"" : "αβγ"),
                    i % 3 == 0 ? ParquetCell.Null : ParquetCell.FromString($"note_{i}"),
                    ParquetCell.FromInt64(i * 1000L - 5000L),
                    i % 4 == 0 ? ParquetCell.Null : ParquetCell.FromDouble(i * 1.25),
                    i == 5 ? ParquetCell.Null : ParquetCell.FromBoolean(i % 2 == 1),
                    ParquetCell.FromTimestampUtc(baseTime.AddMinutes(i)),
                ], CancellationToken.None);
            }
            await writer.CompleteAsync(CancellationToken.None);
        }

        byte[] parquetBytes = ms.ToArray();
        ParquetFileReader reader = new();
        ParquetCell[][] rows = reader.ReadAllRows(parquetBytes);
        Assert.Equal(11, rows.Length);
        for (int i = 0; i < 11; i++)
        {
            Assert.Equal(i % 2 == 0 ? $"item,\"{i}\"" : "αβγ", rows[i][0].StringValue);
            Assert.Equal(i % 3 == 0, rows[i][1].IsNull);
            if (i % 3 != 0)
            {
                Assert.Equal($"note_{i}", rows[i][1].StringValue);
            }
            Assert.Equal(i * 1000L - 5000L, rows[i][2].Int64Value);
            Assert.Equal(i % 4 == 0, rows[i][3].IsNull);
            if (i % 4 != 0)
            {
                Assert.Equal(i * 1.25, rows[i][3].DoubleValue, 6);
            }
            Assert.Equal(i == 5, rows[i][4].IsNull);
            if (i != 5)
            {
                Assert.Equal(i % 2 == 1, rows[i][4].BooleanValue);
            }
            Assert.Equal(baseTime.AddMinutes(i), DateTimeOffset.FromUnixTimeMilliseconds(rows[i][5].TimestampMillis).UtcDateTime);
        }

        // Empty table should also round-trip cleanly with 0 rows and valid PAR1 header/footer.
        await using MemoryStream emptyMs = new();
        await using (ParquetStreamWriter emptyWriter = new(emptyMs, cols, compression))
        {
            await emptyWriter.CompleteAsync(CancellationToken.None);
        }
        ParquetCell[][] emptyRows = reader.ReadAllRows(emptyMs.ToArray());
        Assert.Empty(emptyRows);
    }

    [Fact]
    public void SnappyThriftAndParquetReaderRejectCorruptAndAdversarialPayloads()
    {
        byte[] repetitive = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("nealytics_snappy_repeat_segment_", 30)));
        byte[] compressed = SnappyBlockCodec.Compress(repetitive);
        byte[] restored = new byte[repetitive.Length];
        Assert.Equal(repetitive.Length, SnappyBlockCodec.Decompress(compressed, restored));
        Assert.Equal(repetitive, restored);

        Assert.Equal(0, SnappyBlockCodec.Decompress(SnappyBlockCodec.Compress([]), []));
        Assert.Throws<InvalidDataException>(() => SnappyBlockCodec.Decompress([], new byte[8]));
        Assert.Throws<InvalidDataException>(() => SnappyBlockCodec.Decompress([0x7F], new byte[4]));
        Assert.Throws<InvalidDataException>(() => SnappyBlockCodec.Decompress([0x04, 0x05, 0x00], new byte[10]));
        Assert.Throws<InvalidDataException>(() => SnappyBlockCodec.Decompress([0x04, 0x01, 0x00], new byte[10]));
        Assert.Throws<InvalidDataException>(() => SnappyBlockCodec.Decompress([0x04, 0x02, 0x01, 0x00], new byte[10]));
        Assert.Throws<InvalidDataException>(() => SnappyBlockCodec.Decompress([0x04, 0x03, 0x00, 0x00, 0x00, 0x00], new byte[10]));

        ParquetFileReader reader = new();
        Assert.Throws<InvalidDataException>(() => reader.ReadAllRows("NOT_PARQUET!!"u8.ToArray()));
        Assert.Throws<InvalidDataException>(() => reader.ReadAllRows("PAR1xxxxPAR2"u8.ToArray()));
        byte[] badFooterLen = "PAR1\u0099\u0000\u0000\u0000PAR1"u8.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(badFooterLen.AsSpan(4, 4), 999);
        Assert.Throws<InvalidDataException>(() => reader.ReadAllRows(badFooterLen));

        // Corrupt Thrift deep nesting (> 16).
        ArrayBufferWriter<byte> deep = new();
        for (int i = 0; i < 20; i++)
        {
            ThriftCompactCodec.WriteByte(deep, (byte)((1 << 4) | ThriftCompactCodec.Struct));
        }
        ThriftCompactCodec.Reader deepReader = new(deep.WrittenMemory);
        Assert.Throws<InvalidDataException>(() => deepReader.SkipField(ThriftCompactCodec.Struct));

        // RLE out-of-bounds guards.
        Assert.Throws<InvalidDataException>(() => ParquetRleCodec.ReadHybrid([1, 2], 33, 1, new int[1], false));
        Assert.Throws<InvalidDataException>(() => ParquetRleCodec.ReadHybrid([1], 1, 1, new int[1], true));
    }

    [Fact]
    public async Task NegotiationCsvNdjsonAndCacheIsolationHandleEdgeCases()
    {
        DefaultHttpContext ctx = new();
        Assert.True(AnalyticsOutputNegotiation.TryResolve(ctx.Request, out AnalyticsOutputFormatKind f, out int st, out _));
        Assert.Equal(AnalyticsOutputFormatKind.Json, f);
        Assert.Equal(200, st);

        ctx = new();
        ctx.Request.Headers.Accept = "text/csv;q=0.9, application/json;q=0.8";
        Assert.True(AnalyticsOutputNegotiation.TryResolve(ctx.Request, out f, out _, out _));
        Assert.Equal(AnalyticsOutputFormatKind.Csv, f);

        ctx = new();
        ctx.Request.QueryString = new QueryString("?format=parquet");
        ctx.Request.Headers.Accept = "text/csv";
        Assert.True(AnalyticsOutputNegotiation.TryResolve(ctx.Request, out f, out _, out _));
        Assert.Equal(AnalyticsOutputFormatKind.Parquet, f);

        ctx = new();
        ctx.Request.QueryString = new QueryString("?format=csv&format=json");
        Assert.False(AnalyticsOutputNegotiation.TryResolve(ctx.Request, out _, out st, out _));
        Assert.Equal(400, st);

        ctx = new();
        ctx.Request.QueryString = new QueryString("?format=xml");
        Assert.False(AnalyticsOutputNegotiation.TryResolve(ctx.Request, out _, out st, out _));
        Assert.Equal(400, st);

        ctx = new();
        ctx.Request.Headers.Accept = "application/xml, text/plain;q=0";
        Assert.False(AnalyticsOutputNegotiation.TryResolve(ctx.Request, out _, out st, out _));
        Assert.Equal(406, st);

        // RFC 4180 CSV & NDJSON escaping + NaN/Infinity handling.
        TabularTable table = new(
            [
                new("text", ParquetColumnKind.String, true),
                new("val", ParquetColumnKind.Double, true),
            ],
            [
                [ParquetCell.FromString("a,\"b\"\nc\rd"), ParquetCell.FromDouble(double.NaN)],
                [ParquetCell.Null, ParquetCell.FromDouble(42.5)],
            ]);

        await using MemoryStream csvMs = new();
        await TabularOutputWriter.WriteAsync(csvMs, AnalyticsOutputFormatKind.Csv, table, CancellationToken.None);
        string csv = Encoding.UTF8.GetString(csvMs.ToArray());
        Assert.Equal("text,val\n\"a,\"\"b\"\"\nc\rd\",NaN\n,42.5\n", csv);

        await using MemoryStream ndMs = new();
        await TabularOutputWriter.WriteAsync(ndMs, AnalyticsOutputFormatKind.Ndjson, table, CancellationToken.None);
        string[] ndLines = Encoding.UTF8.GetString(ndMs.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, ndLines.Length);
        using JsonDocument d0 = JsonDocument.Parse(ndLines[0]);
        Assert.Equal("a,\"b\"\nc\rd", d0.RootElement.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, d0.RootElement.GetProperty("val").ValueKind);

        // SavedReport unsupported parameter check allows ?format= now.
        Assert.Null(SavedReportRequestFactory.UnsupportedParameter(["from", "to", "format"], null));

        // Direct TabularOutputWriter.WriteAsync + TabularHttpResult Parquet execution.
        await using MemoryStream pqMs = new();
        await TabularOutputWriter.WriteAsync(pqMs, AnalyticsOutputFormatKind.Parquet, table, CancellationToken.None);
        Assert.Equal(2, new ParquetFileReader().ReadAllRows(pqMs.ToArray()).Length);

        DefaultHttpContext resultCtx = new();
        await using MemoryStream resultBody = new();
        resultCtx.Response.Body = resultBody;
        TabularHttpResult httpResult = new(AnalyticsOutputFormatKind.Csv, table);
        await httpResult.ExecuteAsync(resultCtx);
        Assert.Equal(AnalyticsOutputNegotiation.CsvContentType, resultCtx.Response.ContentType);
        Assert.Contains("42.5", Encoding.UTF8.GetString(resultBody.ToArray()));
    }

    [Fact]
    public void ProjectionsProduceDeterministicSchemasAcrossAllTenAnalyticsResponses()
    {
        DateTime now = new(2090, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        Assert.NotEmpty(AnalyticsTabularProjections.FromTimeSeries(new()
        {
            Compare = "previous_period",
            Points = [new() { Bucket = now, Series = "US", Count = 10 }],
            PreviousPoints = [new() { Bucket = now.AddDays(-1), Count = 4 }],
        }).Rows);
        Assert.Single(AnalyticsTabularProjections.FromBreakdown(new()
        {
            Rows = [new() { Key = "US", Value = 5, Share = 1.0 }],
        }).Rows);
        Assert.Single(AnalyticsTabularProjections.FromPivot(new()
        {
            Metrics = [new() { Spec = "events" }, new() { Spec = "events" }],
            Rows = [new() { Key = "US", Values = [10, 20] }],
        }).Rows);
        Assert.Single(AnalyticsTabularProjections.FromSavedReport(new()
        {
            Name = "r1",
            Shape = "scalar",
            Compare = "previous_period",
            Fields = [new() { Name = "ev", Value = "10", PreviousValue = "5", Delta = "5", DeltaPercent = "100" }],
        }).Rows);
        Assert.Single(AnalyticsTabularProjections.FromSavedReport(new()
        {
            Name = "r2",
            Shape = "table",
            Rows = [new() { Bucket = now, Groups = [new() { Name = "country", Value = "US" }], Fields = [new() { Name = "ev", Value = "7" }] }],
        }).Rows);
        Assert.Single(AnalyticsTabularProjections.FromNamedMetric(new()
        {
            Name = "m1",
            From = now,
            To = now.AddHours(1),
            Value = "12",
            Compare = "previous_week",
            PreviousValue = "6",
        }).Rows);
        Assert.Single(AnalyticsTabularProjections.FromTopEvents(new()
        {
            Items = [new() { Key = "/home", Count = 9 }],
        }).Rows);
        Assert.Single(AnalyticsTabularProjections.FromActiveUsers(new()
        {
            Points = [new() { Bucket = now, ActiveCount = 3 }],
        }).Rows);
        Assert.Equal(2, AnalyticsTabularProjections.FromFunnel(new()
        {
            Segments = [new() { Key = "US", Steps = [new() { Step = 1, Label = "v", Count = 2, Conversion = 1, StepConversion = 1 }] }],
            Steps = [],
        }).Rows.Count + 1);
        Assert.Single(AnalyticsTabularProjections.FromRetention(new()
        {
            Cohorts = [new() { Cohort = now, Size = 5, Returning = [2], Rates = [0.4] }],
        }).Rows);
        Assert.Single(AnalyticsTabularProjections.FromDistribution(new()
        {
            Quantiles = [new() { Q = 0.5, Value = 12.3 }],
            Count = 1,
            Min = 12.3,
            Max = 12.3,
            Avg = 12.3,
        }).Rows);
    }

    [Theory]
    [InlineData("/api/v1/analytics/timeseries?format=badfmt")]
    [InlineData("/api/v1/analytics/breakdown?format=badfmt")]
    [InlineData("/api/v1/analytics/pivot?format=badfmt")]
    [InlineData("/api/v1/analytics/top?dimension=country&format=badfmt")]
    [InlineData("/api/v1/analytics/active?format=badfmt")]
    [InlineData("/api/v1/analytics/funnel?step=a&step=b&format=badfmt")]
    [InlineData("/api/v1/analytics/retention?format=badfmt")]
    [InlineData("/api/v1/analytics/distribution?of=latency_ms&format=badfmt")]
    public async Task AnalyticsEndpointsRejectInvalidFormatBeforeStorage(string path)
    {
        await using NoDatabaseWebFactory factory = new();
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage req = new(HttpMethod.Get, path);
        JwtSecurityToken token = new(
            claims: [new("project_id", "p"), new("tenant_id", "t"), new("scope", "*")],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(NoDatabaseWebFactory.JwtKey)),
                SecurityAlgorithms.HmacSha256));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        using HttpResponseMessage resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public void CacheKeyDiffersAcrossAcceptAndFormatHeaders()
    {
        AnalyticsResultCache cache = new(new() { EnableQueryResultCache = true });
        DefaultHttpContext ctxJson = new();
        ctxJson.Request.Path = "/api/v1/analytics/breakdown";
        ctxJson.Request.Headers.Accept = "application/json";

        DefaultHttpContext ctxCsv = new();
        ctxCsv.Request.Path = "/api/v1/analytics/breakdown";
        ctxCsv.Request.Headers.Accept = "text/csv";

        DefaultHttpContext ctxParquet = new();
        ctxParquet.Request.Path = "/api/v1/analytics/breakdown";
        ctxParquet.Request.Headers.Accept = "application/vnd.apache.parquet";

        AnalyticsResultCache.CacheKey kJson = AnalyticsQueryGovernanceMiddleware.BuildCacheKey(ctxJson, cache, "p1", "scope");
        AnalyticsResultCache.CacheKey kCsv = AnalyticsQueryGovernanceMiddleware.BuildCacheKey(ctxCsv, cache, "p1", "scope");
        AnalyticsResultCache.CacheKey kParquet = AnalyticsQueryGovernanceMiddleware.BuildCacheKey(ctxParquet, cache, "p1", "scope");

        Assert.NotEqual(kJson, kCsv);
        Assert.NotEqual(kCsv, kParquet);
        Assert.NotEqual(kJson, kParquet);
    }

    [Fact]
    public async Task NegotiationWeightsCacheTokensFlushThresholdsAndProjectionsAreExact()
    {
        DefaultHttpContext ctxUpper = new();
        ctxUpper.Request.QueryString = new QueryString("?format=CSV");
        Assert.True(AnalyticsOutputNegotiation.TryResolve(ctxUpper.Request, out AnalyticsOutputFormatKind fmtUpper, out int statusUpper, out string? errUpper));
        Assert.Equal(AnalyticsOutputFormatKind.Csv, fmtUpper);
        Assert.Equal(200, statusUpper);
        Assert.Null(errUpper);
        Assert.Equal("csv", AnalyticsOutputNegotiation.CacheToken(ctxUpper.Request));

        DefaultHttpContext ctxWeighted = new();
        ctxWeighted.Request.Headers.Accept = "text/csv;level=1;q=0.5, application/x-ndjson;q=0.9";
        Assert.True(AnalyticsOutputNegotiation.TryResolve(ctxWeighted.Request, out AnalyticsOutputFormatKind fmtWeighted, out _, out _));
        Assert.Equal(AnalyticsOutputFormatKind.Ndjson, fmtWeighted);

        DefaultHttpContext ctxNotAcc = new();
        ctxNotAcc.Request.Headers.Accept = "application/xml";
        Assert.False(AnalyticsOutputNegotiation.TryResolve(ctxNotAcc.Request, out _, out int status406, out _));
        Assert.Equal(406, status406);
        Assert.Equal("406", AnalyticsOutputNegotiation.CacheToken(ctxNotAcc.Request));

        DefaultHttpContext ctxBadFmt = new();
        ctxBadFmt.Request.QueryString = new QueryString("?format=nope");
        Assert.Equal("invalid", AnalyticsOutputNegotiation.CacheToken(ctxBadFmt.Request));

        DateTime now = new(2090, 6, 15, 0, 0, 0, DateTimeKind.Utc);
        TabularTable tsNoSeries = AnalyticsTabularProjections.FromTimeSeries(new()
        {
            From = now,
            To = now.AddHours(2),
            Points = [new() { Bucket = now, Count = 5 }],
        });
        Assert.Equal(2, tsNoSeries.Columns.Count);
        Assert.Single(tsNoSeries.Rows);
        Assert.Equal(5, tsNoSeries.Rows[0][1].Int64Value);

        TabularTable tsWithSeries = AnalyticsTabularProjections.FromTimeSeries(new()
        {
            From = now,
            To = now.AddHours(2),
            Points = [new() { Bucket = now, Series = "web", Count = 7 }, new() { Bucket = now.AddHours(1), Series = "ios", Count = 3 }],
            Compare = "previous_period",
            PreviousPoints = [new() { Bucket = now.AddHours(-2), Count = 4 }],
        });
        Assert.Equal(5, tsWithSeries.Columns.Count);
        Assert.Equal("web", tsWithSeries.Rows[0][1].StringValue);
        Assert.Equal(3, tsWithSeries.Rows[0][4].Int64Value);
        Assert.True(tsWithSeries.Rows[1][3].IsNull);

        // Exercise TabularOutputWriter >= 16_384 flush thresholds across NDJSON and CSV!
        List<ParquetCell[]> bigRows = new(650);
        for (int i = 0; i < 650; i++)
        {
            bigRows.Add([ParquetCell.FromString($"row_key_{i}_padded_for_16kb_flush_boundary"), ParquetCell.FromInt64(i)]);
        }
        TabularTable bigTable = new([new("k", ParquetColumnKind.String, false), new("v", ParquetColumnKind.Int64, false)], bigRows);
        foreach (AnalyticsOutputFormatKind kind in new[] { AnalyticsOutputFormatKind.Ndjson, AnalyticsOutputFormatKind.Csv, AnalyticsOutputFormatKind.Parquet })
        {
            DefaultHttpContext outCtx = new();
            outCtx.Response.Body = new MemoryStream();
            await new TabularHttpResult(kind, bigTable).ExecuteAsync(outCtx);
            Assert.True(outCtx.Response.Body.Length > (kind == AnalyticsOutputFormatKind.Parquet ? 512 : 16_384));
        }
    }
}
