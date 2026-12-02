using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public sealed class CartesianWireTortureMatrixTests
{
    public enum CompressionMode
    {
        Uncompressed,
        Lz4,
        Zstd,
    }

    private sealed class ChunkedReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxChunk;
        private int _pos;

        public ChunkedReadStream(byte[] data, int maxChunk)
        {
            _data = data;
            _maxChunk = maxChunk;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= _data.Length)
            {
                return ValueTask.FromResult(0);
            }
            int take = Math.Min(buffer.Length, Math.Min(_maxChunk, _data.Length - _pos));
            _data.AsSpan(_pos, take).CopyTo(buffer.Span);
            _pos += take;
            return ValueTask.FromResult(take);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static readonly string[] MatrixSchemas =
    [
        "Bool",
        "UInt8",
        "Int8",
        "UInt16",
        "Int16",
        "UInt32",
        "Int32",
        "UInt64",
        "Int64",
        "Int128",
        "UInt128",
        "Float32",
        "Float64",
        "Decimal32(4)",
        "Decimal64(8)",
        "Decimal128(18)",
        "UUID",
        "IPv4",
        "IPv6",
        "Date",
        "Date32",
        "DateTime",
        "DateTime64(0)",
        "DateTime64(3)",
        "DateTime64(6)",
        "DateTime64(9)",
        "String",
        "FixedString(16)",
        "Enum8('neg' = -5, 'zero' = 0, 'pos' = 7)",
        "Enum16('alpha' = -1000, 'beta' = 0, 'gamma' = 2000)",
        "LowCardinality(String)",
        "LowCardinality(Nullable(String))",
        "Nullable(Int128)",
        "Nullable(IPv6)",
        "Array(Int64)",
        "Map(LowCardinality(String), Int64)",
        "Tuple(IPv4, UInt128, LowCardinality(String))",
    ];

    public static IEnumerable<object[]> MatrixCases()
    {
        CompressionMode[] compressions =
        [
            CompressionMode.Uncompressed,
            CompressionMode.Lz4,
            CompressionMode.Zstd,
        ];
        int[] rowCounts = [0, 1, 17, 129];

        foreach (string schema in MatrixSchemas)
        {
            foreach (CompressionMode compression in compressions)
            {
                foreach (int rows in rowCounts)
                {
                    yield return [schema, compression, rows, 65_536];
                    yield return [schema, compression, rows, 13];
                    if (rows <= 17)
                    {
                        yield return [schema, compression, rows, 1];
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(MatrixCases))]
    public async Task CartesianMatrix_EncodesStreamsAndDecodesBitExact(
        string rawType,
        CompressionMode compression,
        int rowCount,
        int streamChunkSize)
    {
        ClickHouseTypeDescriptor descriptor = ClickHouseTypeDescriptor.Parse(rawType);
        ClickHouseColumnSchema[] schemas = [new("col", rawType, descriptor)];
        (IClickHouseColumnSource source, Func<IClickHouseColumn, int, object?> verifier) = BuildSourceAndExpected(descriptor, rowCount);

        using ClickHouseWireWriter w = new(16 * 1024);
        ClickHouseBlockEncoder.WriteDataBlock(
            w,
            schemas,
            new Dictionary<string, IClickHouseColumnSource> { ["col"] = source },
            rowCount,
            ClickHouseProtocolRevision.ClientRevision);

        byte[] wireBytes;
        bool compressedFlag;
        if (compression == CompressionMode.Uncompressed)
        {
            wireBytes = w.WrittenSpan.ToArray();
            compressedFlag = false;
        }
        else
        {
            await using MemoryStream compressedMs = new();
            ClickHouseCompressionMethod method = compression == CompressionMode.Lz4
                ? ClickHouseCompressionMethod.Lz4
                : ClickHouseCompressionMethod.Zstd;
            await w.FlushCompressedAsync(compressedMs, method, 1, CancellationToken.None);
            wireBytes = compressedMs.ToArray();
            compressedFlag = true;
        }

        await using ChunkedReadStream rx = new(wireBytes, streamChunkSize);
        using ClickHouseWireReader reader = new(rx, 4096);
        using ClickHouseBlock decoded = await ClickHouseColumnReader.ReadBlockAsync(
            reader,
            ClickHouseProtocolRevision.ClientRevision,
            compressedFlag,
            CancellationToken.None);

        decoded.RowCount.Should().Be(rowCount);
        if (rowCount == 0)
        {
            decoded.Columns.Should().BeEmpty();
            return;
        }

        decoded.Columns.Should().HaveCount(1);
        IClickHouseColumn col = decoded.Columns[0];
        for (int r = 0; r < rowCount; r++)
        {
            verifier(col, r);
        }
    }

    [Theory]
    [InlineData(ClickHouseCompressionMethod.Lz4)]
    [InlineData(ClickHouseCompressionMethod.Zstd)]
    public async Task MultiFrameCompressedStream_Exceeding768KiB_DecodesCleanlyAcross137BytePrimeReads(
        ClickHouseCompressionMethod method)
    {
        const int rows = 30_000;
        long[] ids = new long[rows];
        string[] payloads = new string[rows];
        for (int i = 0; i < rows; i++)
        {
            ids[i] = i * 17L - 50_000L;
            payloads[i] = $"payload-row-{i:D5}-{(i % 3 == 0 ? "alpha-beta-gamma-delta" : "omega-sigma-tau-upsilon")}-{i * 31}";
        }

        ClickHouseColumnSchema[] schemas =
        [
            new("id", "Int64", ClickHouseTypeDescriptor.Parse("Int64")),
            new("msg", "String", ClickHouseTypeDescriptor.Parse("String")),
        ];

        using ClickHouseWireWriter w = new(65_536);
        ClickHouseBlockEncoder.WriteDataBlock(
            w,
            schemas,
            new Dictionary<string, IClickHouseColumnSource>
            {
                ["id"] = ClickHouseColumnSources.Int64("id", ids),
                ["msg"] = ClickHouseColumnSources.String("msg", payloads),
            },
            rows,
            ClickHouseProtocolRevision.ClientRevision);

        await using MemoryStream compressedMs = new();
        await w.FlushCompressedAsync(compressedMs, method, 1, CancellationToken.None);
        byte[] wire = compressedMs.ToArray();
        wire.Length.Should().BeGreaterThan(8 * 1024);

        await using ChunkedReadStream rx = new(wire, 137);
        using ClickHouseWireReader reader = new(rx, 4096);
        using ClickHouseBlock decoded = await ClickHouseColumnReader.ReadBlockAsync(
            reader, ClickHouseProtocolRevision.ClientRevision, compressed: true, CancellationToken.None);

        decoded.RowCount.Should().Be(rows);
        for (int r = 0; r < rows; r++)
        {
            decoded.Columns[0].GetInt64(r).Should().Be(ids[r]);
            decoded.Columns[1].GetString(r).Should().Be(payloads[r]);
        }
    }

    private static (IClickHouseColumnSource, Func<IClickHouseColumn, int, object?>) BuildSourceAndExpected(
        ClickHouseTypeDescriptor desc,
        int rows)
    {
        switch (desc.Kind)
        {
            case ClickHouseTypeKind.Bool:
            {
                bool[] vals = new bool[rows];
                for (int i = 0; i < rows; i++) vals[i] = (i & 1) == 0;
                return (ClickHouseColumnSources.Boolean("col", vals), (c, r) => c.GetBoolean(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.UInt8:
            {
                byte[] vals = new byte[rows];
                for (int i = 0; i < rows; i++) vals[i] = (byte)(i == 0 ? byte.MaxValue : i * 7);
                return (ClickHouseColumnSources.UInt8("col", vals), (c, r) => ((byte)c.GetUInt64(r)).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Int8:
            {
                sbyte[] vals = new sbyte[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? sbyte.MinValue : (sbyte)(i - 40);
                return (ClickHouseColumnSources.Int8("col", vals), (c, r) => ((sbyte)c.GetInt64(r)).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.UInt16:
            {
                ushort[] vals = new ushort[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? ushort.MaxValue : (ushort)(i * 113);
                return (ClickHouseColumnSources.UInt16("col", vals), (c, r) => ((ushort)c.GetUInt64(r)).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Int16:
            {
                short[] vals = new short[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? short.MinValue : (short)(i * -211);
                return (ClickHouseColumnSources.Int16("col", vals), (c, r) => ((short)c.GetInt64(r)).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.UInt32:
            {
                uint[] vals = new uint[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? uint.MaxValue : (uint)(i * 99991);
                return (ClickHouseColumnSources.UInt32("col", vals), (c, r) => ((uint)c.GetUInt64(r)).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Int32:
            {
                int[] vals = new int[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? int.MinValue : (i * 131 - 5000);
                return (ClickHouseColumnSources.Int32("col", vals), (c, r) => ((int)c.GetInt64(r)).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.UInt64:
            {
                ulong[] vals = new ulong[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? ulong.MaxValue : (ulong)i * 1_000_000_007UL;
                return (ClickHouseColumnSources.UInt64("col", vals), (c, r) => c.GetUInt64(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Int64:
            {
                long[] vals = new long[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? long.MinValue : (long)i * -987654321L;
                return (ClickHouseColumnSources.Int64("col", vals), (c, r) => c.GetInt64(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Int128:
            {
                Int128[] vals = new Int128[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? Int128.MinValue : (Int128)long.MaxValue * (i + 1) * (i % 2 == 0 ? 1 : -1);
                return (ClickHouseColumnSources.Int128("col", vals), (c, r) => c.GetInt128(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.UInt128:
            {
                UInt128[] vals = new UInt128[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? UInt128.MaxValue : (UInt128)ulong.MaxValue * (uint)(i + 1);
                return (ClickHouseColumnSources.UInt128("col", vals), (c, r) => c.GetUInt128(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Float32:
            {
                float[] vals = new float[rows];
                for (int i = 0; i < rows; i++) vals[i] = i * 1.25f - 10.5f;
                return (ClickHouseColumnSources.Float32("col", vals), (c, r) => ((float)c.GetDouble(r)).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Float64:
            {
                double[] vals = new double[rows];
                for (int i = 0; i < rows; i++) vals[i] = i * 3.1415926535d - 100.0d;
                return (ClickHouseColumnSources.Float64("col", vals), (c, r) => c.GetDouble(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Decimal32:
            case ClickHouseTypeKind.Decimal64:
            case ClickHouseTypeKind.Decimal128:
            {
                decimal step = desc.Scale switch { 4 => 0.0001m, 8 => 0.00000001m, _ => 0.000000000000000001m };
                decimal[] vals = new decimal[rows];
                for (int i = 0; i < rows; i++) vals[i] = (i % 2 == 0 ? 1 : -1) * (i + step * (i + 1));
                return (ClickHouseColumnSources.Decimal("col", vals), (c, r) => c.GetDecimal(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Uuid:
            {
                Guid[] vals = new Guid[rows];
                for (int i = 0; i < rows; i++) vals[i] = Guid.Parse($"00112233-4455-6677-8899-{i:X12}");
                return (ClickHouseColumnSources.Uuid("col", vals), (c, r) => c.GetGuid(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.IPv4:
            {
                IPAddress?[] vals = new IPAddress?[rows];
                for (int i = 0; i < rows; i++) vals[i] = IPAddress.Parse($"10.{(i >> 8) & 0xFF}.{i & 0xFF}.{(i * 3) & 0xFF}");
                return (ClickHouseColumnSources.IpAddress("col", vals), (c, r) => c.GetIpAddress(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.IPv6:
            {
                IPAddress?[] vals = new IPAddress?[rows];
                for (int i = 0; i < rows; i++) vals[i] = IPAddress.Parse($"2001:db8::{i:x}:1");
                return (ClickHouseColumnSources.IpAddress("col", vals), (c, r) => c.GetIpAddress(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Date:
            {
                DateOnly[] vals = new DateOnly[rows];
                DateOnly baseDate = new(1970, 1, 1);
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? new DateOnly(2149, 6, 6) : baseDate.AddDays(i * 19);
                return (ClickHouseColumnSources.DateOnly("col", vals), (c, r) => c.GetDateOnly(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Date32:
            {
                DateOnly[] vals = new DateOnly[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? new DateOnly(1900, 1, 1) : new DateOnly(1950, 1, 1).AddDays(i * 250);
                return (ClickHouseColumnSources.DateOnly("col", vals), (c, r) => c.GetDateOnly(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.DateTime:
            {
                DateTime[] vals = new DateTime[rows];
                for (int i = 0; i < rows; i++) vals[i] = ClickHouseTimeMath.UnixEpochUtc.AddSeconds(1_700_000_000L + i * 37);
                return (ClickHouseColumnSources.DateTime("col", vals), (c, r) => c.GetDateTime(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.DateTime64:
            {
                DateTimeOffset[] vals = new DateTimeOffset[rows];
                DateTimeOffset b = new(2026, 6, 15, 12, 30, 45, TimeSpan.Zero);
                long step = desc.SizeOrPrecision == 0 ? TimeSpan.TicksPerSecond : desc.SizeOrPrecision == 3 ? TimeSpan.TicksPerMillisecond : 10L;
                for (int i = 0; i < rows; i++) vals[i] = b.AddTicks((i + 1) * step);
                return (ClickHouseColumnSources.DateTimeOffset("col", vals), (c, r) => c.GetDateTimeOffset(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.String:
            {
                string[] vals = new string[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? string.Empty : $"row-{i}-emoji-\U0001F680-quote'\\";
                return (ClickHouseColumnSources.String("col", vals), (c, r) => c.GetString(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.FixedString:
            {
                string[] vals = new string[rows];
                for (int i = 0; i < rows; i++) vals[i] = i == 0 ? string.Empty : $"fx-{i:D4}";
                return (ClickHouseColumnSources.String("col", vals), (c, r) => c.GetString(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Enum8:
            {
                string[] labels = ["neg", "zero", "pos"];
                string[] vals = new string[rows];
                for (int i = 0; i < rows; i++) vals[i] = labels[i % labels.Length];
                return (ClickHouseColumnSources.String("col", vals), (c, r) => c.GetString(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.Enum16:
            {
                string[] labels = ["alpha", "beta", "gamma"];
                string[] vals = new string[rows];
                for (int i = 0; i < rows; i++) vals[i] = labels[i % labels.Length];
                return (ClickHouseColumnSources.String("col", vals), (c, r) => c.GetString(r).Should().Be(vals[r]));
            }
            case ClickHouseTypeKind.LowCardinality:
            {
                if (desc.Children[0].Kind == ClickHouseTypeKind.Nullable)
                {
                    string?[] vals = new string?[rows];
                    for (int i = 0; i < rows; i++) vals[i] = i % 3 == 0 ? null : $"lc-{i % 5}";
                    return (ClickHouseColumnSources.NullableString("col", vals), (c, r) =>
                    {
                        if (vals[r] is null) c.IsNull(r).Should().BeTrue();
                        else c.GetString(r).Should().Be(vals[r]);
                        return null;
                    });
                }
                else
                {
                    string[] vals = new string[rows];
                    for (int i = 0; i < rows; i++) vals[i] = $"lc-{i % 4}";
                    return (ClickHouseColumnSources.String("col", vals), (c, r) => c.GetString(r).Should().Be(vals[r]));
                }
            }
            case ClickHouseTypeKind.Nullable:
            {
                if (desc.Children[0].Kind == ClickHouseTypeKind.Int128)
                {
                    Int128?[] vals = new Int128?[rows];
                    for (int i = 0; i < rows; i++) vals[i] = i % 2 == 0 ? null : Int128.MaxValue - i;
                    return (ClickHouseColumnSources.NullableInt128("col", vals), (c, r) =>
                    {
                        if (vals[r] is null) c.IsNull(r).Should().BeTrue();
                        else c.GetInt128(r).Should().Be(vals[r]!.Value);
                        return null;
                    });
                }
                else
                {
                    IPAddress?[] vals = new IPAddress?[rows];
                    for (int i = 0; i < rows; i++) vals[i] = i % 2 == 0 ? null : IPAddress.Parse($"2001:db8::{i:x}");
                    return (ClickHouseColumnSources.IpAddress("col", vals), (c, r) =>
                    {
                        if (vals[r] is null) c.IsNull(r).Should().BeTrue();
                        else c.GetIpAddress(r).Should().Be(vals[r]);
                        return null;
                    });
                }
            }
            case ClickHouseTypeKind.Array:
            {
                long[][] vals = new long[rows][];
                for (int i = 0; i < rows; i++) vals[i] = i % 2 == 0 ? Array.Empty<long>() : new[] { i * 10L, -i };
                return (ClickHouseColumnSources.Array("col", vals, ClickHouseColumnSources.Int64), (c, r) => c.GetValue(r).Should().BeEquivalentTo(vals[r]));
            }
            case ClickHouseTypeKind.Map:
            {
                Dictionary<string, long>[] vals = new Dictionary<string, long>[rows];
                for (int i = 0; i < rows; i++) vals[i] = i % 2 == 0 ? new() : new() { [$"k{i % 3}"] = i * 5L };
                return (ClickHouseColumnSources.Map("col", vals, ClickHouseColumnSources.String, ClickHouseColumnSources.Int64), (c, r) =>
                {
                    object[] pairs = (object[])c.GetValue(r);
                    pairs.Length.Should().Be(vals[r].Count);
                    if (vals[r].Count == 1)
                    {
                        ((object[])pairs[0]).Should().Equal($"k{r % 3}", r * 5L);
                    }
                    return null;
                });
            }
            case ClickHouseTypeKind.Tuple:
            {
                IPAddress?[] ips = new IPAddress?[rows];
                UInt128[] u128s = new UInt128[rows];
                string[] tags = new string[rows];
                for (int i = 0; i < rows; i++)
                {
                    ips[i] = IPAddress.Parse($"192.168.0.{i & 0xFF}");
                    u128s[i] = (UInt128)ulong.MaxValue + (uint)i;
                    tags[i] = $"tag-{i % 3}";
                }
                return (
                    ClickHouseColumnSources.Tuple(
                        "col",
                        ClickHouseColumnSources.IpAddress("f0", ips),
                        ClickHouseColumnSources.UInt128("f1", u128s),
                        ClickHouseColumnSources.String("f2", tags)),
                    (c, r) =>
                    {
                        object[] tup = (object[])c.GetValue(r);
                        tup[0].Should().Be(ips[r]);
                        tup[1].Should().Be(u128s[r]);
                        tup[2].Should().Be(tags[r]);
                        return null;
                    });
            }
            default:
                throw new NotSupportedException(desc.FullTypeName);
        }
    }
}
