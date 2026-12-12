using System;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RequestDecompression;
using Nealytics.Engine.Features.IngestTelemetry;
using Nealytics.Engine.Features.Quarantine;
using Nealytics.Engine.Infrastructure.Configuration;
using Nealytics.Engine.Infrastructure.Networking;
using Nealytics.Engine.Infrastructure.Serialization;
using Nealytics.Engine.Infrastructure.Storage;

namespace Nealytics.Engine.Tests.Unit;

public sealed class AdversarialHardeningUnitTests
{
    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e309")]
    [InlineData("-1e309")]
    public void MeasureValueRules_Rejects_NonFinite_Floats_Even_Without_Bounds(string raw)
    {
        TelemetryEngineOptions options = new()
        {
            Measures =
            [
                new MeasureOptions { Name = "cost", Type = "Float64", Aggregations = "sum" },
                new MeasureOptions { Name = "ratio", Type = "Float32", Aggregations = "sum" },
            ],
        };
        MeasureRegistry registry = new(options, new DimensionRegistry(options));
        Measure f64 = registry.Active[0];
        Measure f32 = registry.Active[1];

        MeasureValueRules.TryParse(f64, raw, out double _).Should().BeFalse();
        MeasureValueRules.TryParse(f32, raw, out float _).Should().BeFalse();
        MeasureValueRules.Accepts(f64, raw).Should().BeFalse();
        MeasureValueRules.Accepts(f32, raw).Should().BeFalse();
    }

    [Fact]
    public void ClickHouseFault_Never_Classifies_BadHttpRequestException_As_Transient_Or_ConnectionFault()
    {
        BadHttpRequestException oversized = new("Too large", StatusCodes.Status413PayloadTooLarge);
        BadHttpRequestException malformed = new("Malformed", StatusCodes.Status400BadRequest);
        Exception wrapped = new InvalidOperationException("outer", oversized);

        ClickHouseFault.IsTransient(oversized).Should().BeFalse();
        ClickHouseFault.IsConnectionFault(oversized).Should().BeFalse();
        ClickHouseFault.IsTransient(malformed).Should().BeFalse();
        ClickHouseFault.IsConnectionFault(malformed).Should().BeFalse();
        ClickHouseFault.IsTransient(wrapped).Should().BeFalse();
        ClickHouseFault.IsConnectionFault(wrapped).Should().BeFalse();

        // Plain IOException (network/socket failure) must still be treated as transient connection fault
        IOException io = new("Socket reset");
        ClickHouseFault.IsTransient(io).Should().BeTrue();
        ClickHouseFault.IsConnectionFault(io).Should().BeTrue();
    }

    [Fact]
    public async Task GuardedRequestDecompression_Translates_InvalidDataException_Into_BadHttpRequestException_400()
    {
        RequestDecompressionOptions opts = new();
        opts.DecompressionProviders.Add("broken", new BrokenDecompressionProvider());

        GuardedRequestDecompression.WrapProviders(opts);
        // Calling twice is idempotent and does not double-wrap
        GuardedRequestDecompression.WrapProviders(opts);

        using Stream guarded = opts.DecompressionProviders["broken"].GetDecompressionStream(Stream.Null);
        byte[] buf = new byte[16];

        Action syncRead = () => { int n = guarded.Read(buf, 0, buf.Length); n.Should().BeGreaterThanOrEqualTo(0); };
        syncRead.Should().Throw<BadHttpRequestException>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        Action spanRead = () => { int n = guarded.Read(buf.AsSpan()); n.Should().BeGreaterThanOrEqualTo(0); };
        spanRead.Should().Throw<BadHttpRequestException>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        Func<Task> asyncRead = async () =>
        {
            int n = await guarded.ReadAsync(buf, 0, buf.Length, CancellationToken.None);
            n.Should().BeGreaterThanOrEqualTo(0);
        };
        (await asyncRead.Should().ThrowAsync<BadHttpRequestException>())
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        Func<Task> memRead = async () =>
        {
            int n = await guarded.ReadAsync(buf.AsMemory(), CancellationToken.None);
            n.Should().BeGreaterThanOrEqualTo(0);
        };
        (await memRead.Should().ThrowAsync<BadHttpRequestException>())
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Theory]
    [InlineData("{\"projectId\":\"p\",\"tenantId\":\"t\",\"sessionId\":\"s\",\"eventType\":\"e\"} trailing")]
    [InlineData("{\"projectId\":\"p\",\"tenantId\":\"t\",\"sessionId\":\"s\",\"eventType\":\"e\"}{\"projectId\":\"p2\"}")]
    public async Task TrackRequestReader_Rejects_Trailing_Data_After_Json_Object(string raw)
    {
        PipeReader reader = PipeReader.Create(new MemoryStream(Encoding.UTF8.GetBytes(raw)));
        Func<Task> act = async () => await TrackRequestReader.ReadAsync(reader, CancellationToken.None);
        await act.Should().ThrowAsync<JsonException>();
    }

    [Fact]
    public void TelemetryRequestJson_Rejects_Duplicate_Keys()
    {
        string dup = "{\"projectId\":\"p\",\"tenantId\":\"t1\",\"tenantId\":\"t2\",\"sessionId\":\"s\",\"eventType\":\"e\"}";
        Action act = () => JsonSerializer.Deserialize(dup, TelemetryRequestJson.Payload);
        act.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("p\0", "t", "s", "e", null, null)]
    [InlineData("p", "t\x1b", "s", "e", null, null)]
    [InlineData("p", "t", "s\x01", "e", null, null)]
    [InlineData("p", "t", "s", "e\0", null, null)]
    [InlineData("p", "t", "s", "e", "u\0", null)]
    [InlineData("p", "t", "s", "e", null, "o\x1f")]
    public void IngestValidation_Rejects_Control_Characters_In_All_Identifier_Fields(
        string projectId, string tenantId, string sessionId, string eventType, string? userId, string? objectId)
    {
        GlobalTelemetryPayload payload = new()
        {
            ProjectId = projectId,
            TenantId = tenantId,
            SessionId = sessionId,
            EventType = eventType,
            UserId = userId,
            ObjectId = objectId,
            Timestamp = DateTime.UtcNow,
        };

        IngestValidation.Validate(payload, DateTime.UtcNow)
            .Should().Be(IngestRejection.InvalidControlCharacter);
        IngestValidation.Tag(IngestRejection.InvalidControlCharacter)
            .Should().Be("invalid_control_character");
    }

    [Fact]
    public void QuarantineStore_InFlight_Replay_Claim_Prevents_Concurrent_Replay_And_Delete_Race()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nealytics_qclaim_{Guid.NewGuid():N}");
        try
        {
            QuarantineLimits limits = new(16, 4096);
            using QuarantineStore store = new(new QuarantineJournal(dir), limits);
            QuarantineRecordOutcome rec = store.TryRecord(
                "proj", "ndjson", "upload", 1, "bad", Encoding.UTF8.GetBytes("{}"), null, DateTime.UtcNow, out Guid id);
            rec.Should().Be(QuarantineRecordOutcome.Stored);

            // First claim succeeds
            store.TryBeginReplay(id, "proj", out QuarantineEntry? first).Should().Be(QuarantineClaimOutcome.Claimed);
            first.Should().NotBeNull();

            // Concurrent second claim & concurrent delete both receive Busy
            store.TryBeginReplay(id, "proj", out QuarantineEntry? second).Should().Be(QuarantineClaimOutcome.Busy);
            second.Should().BeNull();
            store.TryDelete(id, "proj").Should().Be(QuarantineDeleteOutcome.Busy);

            // Releasing claim (e.g. validation failure) restores eligibility
            store.ReleaseReplay(id);
            store.TryBeginReplay(id, "proj", out QuarantineEntry? retry).Should().Be(QuarantineClaimOutcome.Claimed);
            retry.Should().NotBeNull();

            // Completing replay atomically deletes the entry and clears in-flight state
            store.CompleteReplay(id, "proj");
            store.Find(id, "proj").Should().BeNull();
            store.TryBeginReplay(id, "proj", out _).Should().Be(QuarantineClaimOutcome.NotFound);
            store.TryDelete(id, "proj").Should().Be(QuarantineDeleteOutcome.NotFound);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }

    private sealed class BrokenDecompressionProvider : IDecompressionProvider
    {
        public Stream GetDecompressionStream(Stream stream) => new ThrowingStream();
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidDataException("corrupt gzip");
        public override int Read(Span<byte> buffer) => throw new InvalidDataException("corrupt gzip");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            throw new InvalidDataException("corrupt gzip");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new InvalidDataException("corrupt gzip");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
