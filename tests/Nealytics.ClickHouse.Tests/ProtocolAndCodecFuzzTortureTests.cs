using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse.Compression;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;
using Nealytics.ClickHouse.Types;

namespace Nealytics.ClickHouse.Tests;

public sealed class ProtocolAndCodecFuzzTortureTests
{
    public enum WireTargetKind
    {
        PlainDataBlock,
        Lz4CompressedBlock,
        ZstdCompressedBlock,
        NoneCompressedBlock,
        SparseBlock,
    }

    private sealed class TrickleAsyncStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkSize;
        private int _pos;

        public TrickleAsyncStream(byte[] data, int chunkSize)
        {
            _data = data;
            _chunkSize = Math.Max(1, chunkSize);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pos >= _data.Length)
            {
                return ValueTask.FromResult(0);
            }
            int take = Math.Min(buffer.Length, Math.Min(_chunkSize, _data.Length - _pos));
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

    private static readonly Lazy<byte[]> GoldenPlainBlock = new(BuildGoldenPlainBlock);
    private static readonly Lazy<byte[]> GoldenLz4Frame = new(() => BuildCompressedGoldenBlock(ClickHouseCompressionMethod.Lz4));
    private static readonly Lazy<byte[]> GoldenZstdFrame = new(() => BuildCompressedGoldenBlock(ClickHouseCompressionMethod.Zstd));
    private static readonly Lazy<byte[]> GoldenNoneFrame = new(() => BuildCompressedGoldenBlock(ClickHouseCompressionMethod.None));
    private static readonly Lazy<byte[]> GoldenSparseBlock = new(BuildGoldenSparseBlock);

    private static byte[] BuildGoldenPlainBlock()
    {
        ClickHouseColumnSchema[] schemas =
        [
            new("a", "Int32", ClickHouseTypeDescriptor.Parse("Int32")),
            new("b", "String", ClickHouseTypeDescriptor.Parse("String")),
            new("c", "LowCardinality(Nullable(String))", ClickHouseTypeDescriptor.Parse("LowCardinality(Nullable(String))")),
            new("d", "Array(Int64)", ClickHouseTypeDescriptor.Parse("Array(Int64)")),
            new("e", "Map(LowCardinality(String), Int64)", ClickHouseTypeDescriptor.Parse("Map(LowCardinality(String), Int64)")),
            new("f", "Tuple(IPv4, Int128)", ClickHouseTypeDescriptor.Parse("Tuple(IPv4, Int128)")),
        ];

        Dictionary<string, IClickHouseColumnSource> sources = new()
        {
            ["a"] = ClickHouseColumnSources.Int32("a", new[] { 42, -99 }),
            ["b"] = ClickHouseColumnSources.String("b", new[] { "hi", "w\u00f6rld" }),
            ["c"] = ClickHouseColumnSources.NullableString("c", new string?[] { null, "lc-val" }),
            ["d"] = ClickHouseColumnSources.Array("d", new[] { new[] { 1L, 2L }, new[] { 3L } }, ClickHouseColumnSources.Int64),
            ["e"] = ClickHouseColumnSources.Map("e", new Dictionary<string, long>[] { new() { ["k"] = 7L }, new() }, ClickHouseColumnSources.String, ClickHouseColumnSources.Int64),
            ["f"] = ClickHouseColumnSources.Tuple(
                "f",
                ClickHouseColumnSources.IpAddress("f0", new IPAddress?[] { IPAddress.Loopback, IPAddress.Parse("8.8.4.4") }),
                ClickHouseColumnSources.Int128("f1", new Int128[] { -1, Int128.MaxValue })),
        };

        using ClickHouseWireWriter w = new(4096);
        ClickHouseBlockEncoder.WriteDataBlock(w, schemas, sources, 2, ClickHouseProtocolRevision.ClientRevision);
        return w.WrittenSpan.ToArray();
    }

    private static byte[] BuildCompressedGoldenBlock(ClickHouseCompressionMethod method)
    {
        using ClickHouseWireWriter w = new(4096);
        w.WriteBytes(GoldenPlainBlock.Value);
        using MemoryStream ms = new();
        w.FlushCompressedAsync(ms, method, 1, CancellationToken.None).GetAwaiter().GetResult();
        return ms.ToArray();
    }

    private static byte[] BuildGoldenSparseBlock()
    {
        using ClickHouseWireWriter w = new(2048);
        ClickHouseBlockEncoder.WriteBlockInfo(w);
        w.WriteVarUInt(2);
        w.WriteVarUInt(4);

        w.WriteString("s_i64");
        w.WriteString("Int64");
        w.WriteByte(1);
        w.WriteByte(1);
        w.WriteVarUInt(1);
        w.WriteVarUInt((1UL << 62) | 2);
        w.WriteInt64LE(-12345L);

        w.WriteString("s_tup");
        w.WriteString("Tuple(IPv4, String)");
        w.WriteByte(1);
        w.WriteByte(1);
        w.WriteByte(0);
        w.WriteByte(0);
        w.WriteVarUInt(0);
        w.WriteVarUInt((1UL << 62) | 3);
        w.WriteUInt32LE(0x01020304u);
        w.WriteString("tag");
        return w.WrittenSpan.ToArray();
    }

    private static byte[] GetPayload(WireTargetKind kind) => kind switch
    {
        WireTargetKind.PlainDataBlock => GoldenPlainBlock.Value,
        WireTargetKind.Lz4CompressedBlock => GoldenLz4Frame.Value,
        WireTargetKind.ZstdCompressedBlock => GoldenZstdFrame.Value,
        WireTargetKind.NoneCompressedBlock => GoldenNoneFrame.Value,
        _ => GoldenSparseBlock.Value,
    };

    public static IEnumerable<object[]> ExhaustiveByteCutCases()
    {
        WireTargetKind[] kinds =
        [
            WireTargetKind.PlainDataBlock,
            WireTargetKind.Lz4CompressedBlock,
            WireTargetKind.ZstdCompressedBlock,
            WireTargetKind.NoneCompressedBlock,
            WireTargetKind.SparseBlock,
        ];

        foreach (WireTargetKind kind in kinds)
        {
            byte[] payload = GetPayload(kind);
            for (int cut = 0; cut < payload.Length; cut++)
            {
                yield return [kind, cut, cut % 2 == 0 ? 1024 : 7];
            }
        }
    }

    [Theory]
    [MemberData(nameof(ExhaustiveByteCutCases))]
    public async Task ExhaustiveByteCutSweep_EveryPrefixLengthThrowsStrictClickHouseException(
        WireTargetKind kind,
        int cutLength,
        int streamChunkSize)
    {
        byte[] source = GetPayload(kind);
        byte[] truncated = source.AsSpan(0, cutLength).ToArray();
        bool compressed = kind is WireTargetKind.Lz4CompressedBlock or WireTargetKind.ZstdCompressedBlock or WireTargetKind.NoneCompressedBlock;

        await using TrickleAsyncStream stream = new(truncated, streamChunkSize);
        using ClickHouseWireReader reader = new(stream, 4096);

        ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() =>
            ClickHouseColumnReader.ReadBlockAsync(reader, ClickHouseProtocolRevision.ClientRevision, compressed, CancellationToken.None).AsTask());

        ex.ErrorCode.Should().BeOneOf(
            ClickHouseErrorCodes.ConnectionClosed,
            ClickHouseErrorCodes.CompressionError,
            ClickHouseErrorCodes.ProtocolError);
    }

    public static IEnumerable<object[]> SeededFuzzSeeds()
    {
        for (int seed = 0; seed < 200; seed++)
        {
            yield return [seed];
        }
    }

    [Theory]
    [MemberData(nameof(SeededFuzzSeeds))]
    public async Task SeededWireAndChecksumResignedMutationFuzzer_NeverThrowsUnhandledExceptions(int seed)
    {
        Random rng = new(seed * 7919 + 17);
        int mode = seed % 5;

        if (mode == 0)
        {
            byte[] frame = (byte[])GoldenLz4Frame.Value.Clone();
            int mutations = 1 + (seed % 4);
            for (int m = 0; m < mutations; m++)
            {
                int idx = rng.Next(0, frame.Length);
                frame[idx] ^= (byte)(1 << rng.Next(0, 8));
            }
            await AssertDecodesOrThrowsClickHouseExceptionAsync(frame, compressed: true);
            return;
        }

        if (mode == 1)
        {
            byte[] frame = (byte[])GoldenLz4Frame.Value.Clone();
            if (frame.Length > 26)
            {
                int bodyStart = 25;
                int idx = rng.Next(bodyStart, frame.Length);
                frame[idx] ^= (byte)rng.Next(1, 255);
                ResignCompressedFrame(frame);
            }
            await AssertDecodesOrThrowsClickHouseExceptionAsync(frame, compressed: true);
            return;
        }

        if (mode == 2)
        {
            byte[] frame = (byte[])GoldenZstdFrame.Value.Clone();
            if (frame.Length > 26)
            {
                int idx = rng.Next(25, frame.Length);
                frame[idx] ^= (byte)rng.Next(1, 255);
                ResignCompressedFrame(frame);
            }
            await AssertDecodesOrThrowsClickHouseExceptionAsync(frame, compressed: true);
            return;
        }

        if (mode == 3)
        {
            byte[] plain = (byte[])GoldenPlainBlock.Value.Clone();
            int flips = 1 + (seed % 3);
            for (int f = 0; f < flips; f++)
            {
                int idx = rng.Next(0, plain.Length);
                plain[idx] = (byte)rng.Next(0, 256);
            }
            await AssertDecodesOrThrowsClickHouseExceptionAsync(plain, compressed: false);
            return;
        }

        byte[] sparse = (byte[])GoldenSparseBlock.Value.Clone();
        for (int f = 0; f < 2; f++)
        {
            int idx = rng.Next(0, sparse.Length);
            sparse[idx] ^= (byte)rng.Next(1, 255);
        }
        await AssertDecodesOrThrowsClickHouseExceptionAsync(sparse, compressed: false);
    }

    private static void ResignCompressedFrame(byte[] frame)
    {
        UInt128Hash hash = CityHash102.Hash128(frame.AsSpan(16));
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(0, 8), hash.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(8, 8), hash.High);
    }

    private static async Task AssertDecodesOrThrowsClickHouseExceptionAsync(byte[] bytes, bool compressed)
    {
        await using TrickleAsyncStream stream = new(bytes, 19);
        using ClickHouseWireReader reader = new(stream, 4096);
        try
        {
            using ClickHouseBlock block = await ClickHouseColumnReader.ReadBlockAsync(
                reader, ClickHouseProtocolRevision.ClientRevision, compressed, CancellationToken.None);
            _ = block.RowCount;
        }
        catch (ClickHouseException)
        {
        }
    }

    public static IEnumerable<object[]> ServerPacketCutOffsets()
    {
        using ClickHouseWireWriter w = new(2048);
        w.WriteVarUInt(0);
        w.WriteString("ClickHouse");
        w.WriteVarUInt(25);
        w.WriteVarUInt(3);
        w.WriteVarUInt(ClickHouseProtocolRevision.ClientRevision);
        w.WriteString("UTC");
        w.WriteString("srv");
        w.WriteVarUInt(14);
        w.WriteString("default");
        w.WriteVarUInt(100);
        w.WriteVarUInt(250);
        byte[] hello = w.WrittenSpan.ToArray();

        for (int cut = 0; cut < hello.Length; cut++)
        {
            yield return ["hello", hello, cut];
        }

        using ClickHouseWireWriter ew = new(2048);
        ew.WriteInt32LE(60);
        ew.WriteString("UNKNOWN_TABLE");
        ew.WriteString("Table default.missing does not exist");
        ew.WriteString("stack");
        ew.WriteByte(1);
        ew.WriteInt32LE(81);
        ew.WriteString("UNKNOWN_DATABASE");
        ew.WriteString("Inner db error");
        ew.WriteString("inner stack");
        ew.WriteByte(0);
        byte[] exceptionPayload = ew.WrittenSpan.ToArray();

        for (int cut = 0; cut < exceptionPayload.Length; cut++)
        {
            yield return ["exception", exceptionPayload, cut];
        }
    }

    [Theory]
    [MemberData(nameof(ServerPacketCutOffsets))]
    public async Task ServerControlPacketByteCuts_ThrowClickHouseExceptionNeverUnhandled(
        string packetKind,
        byte[] payload,
        int cut)
    {
        byte[] truncated = payload.AsSpan(0, cut).ToArray();
        await using TrickleAsyncStream stream = new(truncated, 5);
        using ClickHouseWireReader reader = new(stream, 1024);

        if (packetKind == "hello")
        {
            await Assert.ThrowsAsync<ClickHouseException>(async () =>
            {
                ulong packetId = await reader.ReadVarUIntAsync(CancellationToken.None);
                _ = packetId;
                _ = await reader.ReadStringAsync(CancellationToken.None);
                _ = await reader.ReadVarUIntAsync(CancellationToken.None);
                _ = await reader.ReadVarUIntAsync(CancellationToken.None);
                _ = await reader.ReadVarUIntAsync(CancellationToken.None);
                _ = await reader.ReadStringAsync(CancellationToken.None);
                _ = await reader.ReadStringAsync(CancellationToken.None);
                _ = await reader.ReadVarUIntAsync(CancellationToken.None);
                _ = await reader.ReadStringAsync(CancellationToken.None);
                _ = await reader.ReadVarUIntAsync(CancellationToken.None);
                _ = await reader.ReadVarUIntAsync(CancellationToken.None);
            });
            return;
        }

        await Assert.ThrowsAsync<ClickHouseException>(async () =>
        {
            while (true)
            {
                _ = await reader.ReadInt32LEAsync(CancellationToken.None);
                _ = await reader.ReadStringAsync(CancellationToken.None);
                _ = await reader.ReadStringAsync(CancellationToken.None);
                _ = await reader.ReadStringAsync(CancellationToken.None);
                if (await reader.ReadByteAsync(CancellationToken.None) == 0)
                {
                    break;
                }
            }
        });
    }

    [Fact]
    public void AdversarialSignedVarUIntHugeStringsAndMalformedCompressedFrames_AlwaysThrowClickHouseException()
    {
        byte[] maxVarintChain = new byte[12];
        Array.Fill(maxVarintChain, (byte)0x80);
        maxVarintChain[11] = 0x01;
        Assert.Throws<ClickHouseException>(() =>
        {
            using MemoryStream ms = new(maxVarintChain);
            using ClickHouseWireReader r = new(ms, 256);
            r.ReadVarUIntAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }).ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);

        using (ClickHouseWireWriter hugeStr = new(32))
        {
            hugeStr.WriteVarUInt((ulong)int.MaxValue + 1UL);
            Assert.Throws<ClickHouseException>(() =>
            {
                using MemoryStream ms = new(hugeStr.WrittenSpan.ToArray());
                using ClickHouseWireReader r = new(ms, 256);
                r.ReadStringAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
            }).ErrorCode.Should().Be(ClickHouseErrorCodes.ProtocolError);
        }

        byte[] badLz4LitLen = new byte[40];
        badLz4LitLen[16] = 0x82;
        BinaryPrimitives.WriteUInt32LittleEndian(badLz4LitLen.AsSpan(17, 4), 16u);
        BinaryPrimitives.WriteUInt32LittleEndian(badLz4LitLen.AsSpan(21, 4), 100u);
        badLz4LitLen[25] = 0xF0;
        badLz4LitLen[26] = 0xFF;
        ResignCompressedFrame(badLz4LitLen);

        Assert.Throws<ClickHouseException>(() =>
        {
            using MemoryStream ms = new(badLz4LitLen);
            using ClickHouseWireReader r = new(ms, 256);
            _ = ClickHouseColumnReader.ReadBlockAsync(r, ClickHouseProtocolRevision.ClientRevision, true, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        });
    }
}
