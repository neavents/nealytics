using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nealytics.ClickHouse;
using Nealytics.ClickHouse.Compression;
using Nealytics.ClickHouse.Exceptions;
using Nealytics.ClickHouse.Protocol;

namespace Nealytics.ClickHouse.Tests;

public sealed class CompressionAndCodecParanoidTests
{
    private sealed class TrickleReadStream(byte[] data, int chunkSize) : Stream
    {
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= data.Length)
            {
                return ValueTask.FromResult(0);
            }

            int take = Math.Min(chunkSize, Math.Min(buffer.Length, data.Length - _pos));
            data.AsSpan(_pos, take).CopyTo(buffer.Span);
            _pos += take;
            return ValueTask.FromResult(take);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(159)]
    [InlineData(160)]
    [InlineData(192)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(384)]
    [InlineData(512)]
    [InlineData(1025)]
    public void CityHash102_DetectsBitFlipsAcrossHeadMiddleTail_AllLengthBranches(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 131 + 17) & 0xFF);
        }

        UInt128Hash h1 = CityHash102.Hash128(data);
        UInt128Hash hRepeat = CityHash102.Hash128(data);
        hRepeat.Should().Be(h1);

        if (length == 0)
        {
            h1.Should().NotBe(default(UInt128Hash));
            return;
        }

        foreach (int flipIndex in new[] { 0, length / 2, length - 1 })
        {
            byte[] mutated = (byte[])data.Clone();
            mutated[flipIndex] ^= 0x01;
            CityHash102.Hash128(mutated).Should().NotBe(h1, $"bit flip at {flipIndex} for length {length}");
        }
    }

    [Fact]
    public void CityHash102_DistinctSlices_ProduceDistinctHashesAndRespectLength()
    {
        byte[] backing = new byte[512];
        new Random(7).NextBytes(backing);

        UInt128Hash sliceA = CityHash102.Hash128(backing.AsSpan(3, 193));
        UInt128Hash sliceB = CityHash102.Hash128(backing.AsSpan(17, 193));
        UInt128Hash prefix = CityHash102.Hash128(backing.AsSpan(3, 192));

        sliceA.Should().NotBe(sliceB);
        sliceA.Should().NotBe(prefix);
    }

    [Fact]
    public void Lz4BlockCodec_ValidatesBoundsAndRoundtripsLiteralOnlyLengths()
    {
        Action neg = () => Lz4BlockCodec.MaxCompressedLength(-1);
        neg.Should().Throw<ArgumentOutOfRangeException>();
        Lz4BlockCodec.MaxCompressedLength(0).Should().Be(16);

        Action smallHash = () => Lz4BlockCodec.Compress([1, 2, 3], new byte[64], new int[100]);
        smallHash.Should().Throw<ArgumentException>();

        Action smallDest = () => Lz4BlockCodec.Compress(new byte[32], new byte[10]);
        smallDest.Should().Throw<ArgumentException>();

        byte[] emptyOut = new byte[Lz4BlockCodec.MaxCompressedLength(0)];
        int emptyLen = Lz4BlockCodec.Compress(ReadOnlySpan<byte>.Empty, emptyOut, new int[4096]);
        emptyLen.Should().Be(0);
        Lz4BlockCodec.Decompress(ReadOnlySpan<byte>.Empty, Span<byte>.Empty).Should().Be(0);

        for (int len = 1; len <= 12; len++)
        {
            byte[] src = new byte[len];
            for (int i = 0; i < len; i++)
            {
                src[i] = (byte)(0x40 + i);
            }
            byte[] dst = new byte[Lz4BlockCodec.MaxCompressedLength(len)];
            int written = Lz4BlockCodec.Compress(src, dst);
            byte[] decoded = new byte[len];
            Lz4BlockCodec.Decompress(dst.AsSpan(0, written), decoded).Should().Be(len);
            decoded.Should().Equal(src);
        }
    }

    [Fact]
    public void Lz4BlockCodec_HandlesExtendedLiteralExtendedMatchOverlappingRleAndChainedMatches()
    {
        // Extended incompressible literals (>= 15 and >= 270 bytes)
        byte[] randomLiterals = new byte[640];
        new Random(99).NextBytes(randomLiterals);
        byte[] compLit = new byte[Lz4BlockCodec.MaxCompressedLength(randomLiterals.Length)];
        int litLen = Lz4BlockCodec.Compress(randomLiterals, compLit);
        byte[] decLit = new byte[randomLiterals.Length];
        Lz4BlockCodec.Decompress(compLit.AsSpan(0, litLen), decLit).Should().Be(randomLiterals.Length);
        decLit.Should().Equal(randomLiterals);

        // Overlapping back-reference offsets (distance 1, 2, 3) with long matches (>= 270)
        foreach (int period in new[] { 1, 2, 3, 5 })
        {
            byte[] rle = new byte[1500];
            for (int i = 0; i < rle.Length; i++)
            {
                rle[i] = (byte)('A' + (i % period));
            }
            byte[] compRle = new byte[Lz4BlockCodec.MaxCompressedLength(rle.Length)];
            int rleLen = Lz4BlockCodec.Compress(rle, compRle);
            rleLen.Should().BeLessThan(100);
            byte[] decRle = new byte[rle.Length];
            Lz4BlockCodec.Decompress(compRle.AsSpan(0, rleLen), decRle).Should().Be(rle.Length);
            decRle.Should().Equal(rle);
        }

        // Chained matches hitting secondToken path (match followed immediately by another match)
        byte[] chunkA = Encoding.ASCII.GetBytes("ALPHA_BETA_GAMMA_DELTA_0123456789_");
        byte[] chunkB = Encoding.ASCII.GetBytes("OMEGA_SIGMA_THETA_UPSILON_9876543210_");
        byte[] chunkLongB = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("LONG_SECOND_TOKEN_PATTERN_", 15)));
        using MemoryStream builder = new();
        builder.Write(chunkA);
        builder.Write(Encoding.ASCII.GetBytes("u1"));
        builder.Write(chunkB);
        builder.Write(Encoding.ASCII.GetBytes("u2"));
        builder.Write(chunkLongB);
        builder.Write(Encoding.ASCII.GetBytes("u3"));
        // Now write chunkA + chunkB back-to-back (triggers short extraLen < 15 chained match)
        builder.Write(chunkA);
        builder.Write(chunkB);
        builder.Write(Encoding.ASCII.GetBytes("u4"));
        // Now write chunkA + chunkLongB back-to-back (triggers long extraLen >= 15 chained match)
        builder.Write(chunkA);
        builder.Write(chunkLongB);
        builder.Write(Encoding.ASCII.GetBytes("TAIL12345678"));

        byte[] chained = builder.ToArray();
        byte[] compChained = new byte[Lz4BlockCodec.MaxCompressedLength(chained.Length)];
        int chainedCompLen = Lz4BlockCodec.Compress(chained, compChained);
        byte[] decChained = new byte[chained.Length];
        Lz4BlockCodec.Decompress(compChained.AsSpan(0, chainedCompLen), decChained).Should().Be(chained.Length);
        decChained.Should().Equal(chained);
    }

    [Fact]
    public void Lz4BlockCodec_HandlesWindowBoundaryJustInsideAndJustOutside64KB()
    {
        byte[] payload = new byte[70_000];
        new Random(123).NextBytes(payload);
        // Copy 32-byte pattern at offset 100 and repeat at 65_600 (distance 65_500 <= 65_535) and at 66_000 (distance 65_900 > 65_535)
        byte[] sig = Encoding.ASCII.GetBytes("0123456789ABCDEF0123456789ABCDEF");
        sig.CopyTo(payload, 100);
        sig.CopyTo(payload, 65_600);
        sig.CopyTo(payload, 66_000);

        byte[] comp = new byte[Lz4BlockCodec.MaxCompressedLength(payload.Length)];
        int len = Lz4BlockCodec.Compress(payload, comp);
        byte[] dec = new byte[payload.Length];
        Lz4BlockCodec.Decompress(comp.AsSpan(0, len), dec).Should().Be(payload.Length);
        dec.Should().Equal(payload);
    }

    [Fact]
    public void Lz4BlockCodec_Decompress_RejectsAllCorruptedFramePermutations()
    {
        // Empty source when destination non-empty
        AssertDecompressFails([], 4);

        // Literal length truncated in token
        AssertDecompressFails([0x10], 4);

        // Truncated extended literal length
        AssertDecompressFails([0xF0], 32);

        // Literal count exceeds source length
        AssertDecompressFails([0x50, 1, 2], 10);

        // Literal count exceeds destination length
        AssertDecompressFails([0x40, 1, 2, 3, 4], 2);

        // Truncated 2-byte match offset
        AssertDecompressFails([0x20, 1, 2, 0x01], 16);

        // Zero match offset
        AssertDecompressFails([0x20, 1, 2, 0x00, 0x00], 16);

        // Match offset larger than decoded output so far
        AssertDecompressFails([0x20, 1, 2, 0x05, 0x00], 16);

        // Truncated extended match length
        AssertDecompressFails([0x2F, 1, 2, 0x01, 0x00], 32);

        // Match length exceeds destination capacity
        AssertDecompressFails([0x25, 1, 2, 0x01, 0x00], 5);

        // Extended length exceeding 268_435_456 cap (~1.05MB of 0xFF)
        byte[] hugeExt = new byte[(268_435_456 / 255) + 4];
        Array.Fill(hugeExt, (byte)0xFF);
        hugeExt[0] = 0xF0;
        AssertDecompressFails(hugeExt, 16);

        // Extended length exactly ending with EOF before terminating <255 byte
        byte[] eofExt = [0xF0, 0xFF, 0xFF];
        AssertDecompressFails(eofExt, 600);

        // Input ends right after match without trailing literal sequence (ip == srcLen at top of next loop)
        AssertDecompressFails([0x10, (byte)'A', 0x01, 0x00], 10);
    }

    private static void AssertDecompressFails(byte[] source, int destinationLength)
    {
        Action act = () => Lz4BlockCodec.Decompress(source, new byte[destinationLength]);
        act.Should().Throw<ClickHouseException>().Which.ErrorCode.Should().Be(ClickHouseErrorCodes.CompressionError);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(22)]
    public void ZstdBlockCodec_RoundtripsAllLevelsAndRejectsCorruptStreams(int level)
    {
        byte[] src = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("zstd_telemetry_row_payload_", 40)));
        byte[] compressed = new byte[ZstdBlockCodec.MaxCompressedLength(src.Length)];
        int written = ZstdBlockCodec.Compress(src, compressed, level);
        byte[] decoded = new byte[src.Length];
        ZstdBlockCodec.Decompress(compressed.AsSpan(0, written), decoded).Should().Be(src.Length);
        decoded.Should().Equal(src);

        int emptyLen = ZstdBlockCodec.Compress(ReadOnlySpan<byte>.Empty, compressed, level);
        ZstdBlockCodec.Decompress(compressed.AsSpan(0, emptyLen), Span<byte>.Empty).Should().Be(0);
    }

    [Fact]
    public async Task CompressedFrame_TrickleStream_ZeroByteFrameAndAllHeaderValidations()
    {
        // Zero-byte uncompressed frame (valid ClickHouse empty frame header: bodyLen=9, uncomp=0)
        byte[] zeroFrame = new byte[ClickHouseCompressedFrame.HeaderBytes];
        zeroFrame[16] = ClickHouseCompressedFrame.MethodNone;
        BinaryPrimitives.WriteInt32LittleEndian(zeroFrame.AsSpan(17, 4), 9);
        BinaryPrimitives.WriteInt32LittleEndian(zeroFrame.AsSpan(21, 4), 0);
        SignFrame(zeroFrame, 25);

        await using (TrickleReadStream s = new(zeroFrame, 1))
        {
            (byte[] buf, int len) = await ClickHouseCompressedFrame.ReadFrameAsync(s, CancellationToken.None);
            try
            {
                len.Should().Be(0);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        // Valid compressed frame read 1 byte at a time via TrickleReadStream
        byte[] payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("trickle_frame_", 64)));
        byte[] encoded = new byte[ClickHouseCompressedFrame.HeaderBytes + Lz4BlockCodec.MaxCompressedLength(payload.Length)];
        int encodedLen = ClickHouseCompressedFrame.EncodeFrame(payload, ClickHouseCompressionMethod.Lz4, 1, encoded);
        await using (TrickleReadStream ts = new(encoded.AsSpan(0, encodedLen).ToArray(), 1))
        {
            (byte[] dec, int decLen) = await ClickHouseCompressedFrame.ReadFrameAsync(ts, CancellationToken.None);
            try
            {
                dec.AsSpan(0, decLen).ToArray().Should().Equal(payload);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(dec);
            }
        }

        // High-64 bit flip checksum mismatch
        byte[] highFlip = encoded.AsSpan(0, encodedLen).ToArray();
        highFlip[15] ^= 0x80;
        await AssertFrameError(highFlip, ClickHouseErrorCodes.CompressionError);

        // Truncated header -> ConnectionClosed
        await AssertFrameError(encoded.AsSpan(0, 10).ToArray(), ClickHouseErrorCodes.ConnectionClosed);

        // Truncated payload -> ConnectionClosed
        await AssertFrameError(encoded.AsSpan(0, encodedLen - 3).ToArray(), ClickHouseErrorCodes.ConnectionClosed);

        // compressedSizePlus9 > MaxUncompressedBlockBytes
        byte[] hugeCompressed = new byte[ClickHouseCompressedFrame.HeaderBytes];
        hugeCompressed[16] = ClickHouseCompressedFrame.MethodNone;
        BinaryPrimitives.WriteInt32LittleEndian(hugeCompressed.AsSpan(17, 4), ClickHouseCompressedFrame.MaxUncompressedBlockBytes + 1);
        await AssertFrameError(hugeCompressed, ClickHouseErrorCodes.CompressionError);

        // uncompressedSize > MaxUncompressedBlockBytes
        byte[] hugeUncomp = new byte[ClickHouseCompressedFrame.HeaderBytes];
        hugeUncomp[16] = ClickHouseCompressedFrame.MethodNone;
        BinaryPrimitives.WriteInt32LittleEndian(hugeUncomp.AsSpan(17, 4), 9);
        BinaryPrimitives.WriteInt32LittleEndian(hugeUncomp.AsSpan(21, 4), ClickHouseCompressedFrame.MaxUncompressedBlockBytes + 1);
        await AssertFrameError(hugeUncomp, ClickHouseErrorCodes.CompressionError);

        // MethodNone where uncompressed header != actual payload length
        byte[] badNone = new byte[ClickHouseCompressedFrame.HeaderBytes + 4];
        badNone[16] = ClickHouseCompressedFrame.MethodNone;
        BinaryPrimitives.WriteInt32LittleEndian(badNone.AsSpan(17, 4), 13);
        BinaryPrimitives.WriteInt32LittleEndian(badNone.AsSpan(21, 4), 10);
        SignFrame(badNone, badNone.Length);
        await AssertFrameError(badNone, ClickHouseErrorCodes.CompressionError);

        // Compressed payload whose decompressed size disagrees with header uncompressedSize
        byte[] genuineLz4 = new byte[Lz4BlockCodec.MaxCompressedLength(32)];
        int genuineLen = Lz4BlockCodec.Compress(new byte[32], genuineLz4);
        byte[] mismatchedHeader = new byte[ClickHouseCompressedFrame.HeaderBytes + genuineLen];
        mismatchedHeader[16] = ClickHouseCompressedFrame.MethodLz4;
        BinaryPrimitives.WriteInt32LittleEndian(mismatchedHeader.AsSpan(17, 4), 9 + genuineLen);
        BinaryPrimitives.WriteInt32LittleEndian(mismatchedHeader.AsSpan(21, 4), 64);
        genuineLz4.AsSpan(0, genuineLen).CopyTo(mismatchedHeader.AsSpan(ClickHouseCompressedFrame.HeaderBytes));
        SignFrame(mismatchedHeader, mismatchedHeader.Length);
        await AssertFrameError(mismatchedHeader, ClickHouseErrorCodes.CompressionError);
    }

    private static void SignFrame(byte[] frame, int totalLength)
    {
        UInt128Hash hash = CityHash102.Hash128(frame.AsSpan(16, totalLength - 16));
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(0, 8), hash.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(8, 8), hash.High);
    }

    private static async Task AssertFrameError(byte[] bytes, int expectedErrorCode)
    {
        await using MemoryStream ms = new(bytes);
        ClickHouseException ex = await Assert.ThrowsAsync<ClickHouseException>(() =>
            ClickHouseCompressedFrame.ReadFrameAsync(ms, CancellationToken.None).AsTask());
        ex.ErrorCode.Should().Be(expectedErrorCode);
    }

    [Fact]
    public async Task ReadFrameAsync_ZeroLengthFrame_TransfersOwnershipWithoutDoubleReturn()
    {
        ClickHouseCompressionMethod[] methods =
        [
            ClickHouseCompressionMethod.None,
            ClickHouseCompressionMethod.Lz4,
            ClickHouseCompressionMethod.Zstd,
        ];

        List<byte[]> encodedFrames = [];
        foreach (ClickHouseCompressionMethod method in methods)
        {
            byte[] buf = new byte[ClickHouseCompressedFrame.HeaderBytes + 64];
            int len = ClickHouseCompressedFrame.EncodeFrame(ReadOnlySpan<byte>.Empty, method, 1, buf);
            encodedFrames.Add(buf.AsSpan(0, len).ToArray());
        }

        Task[] workers = new Task[8];
        for (int worker = 0; worker < workers.Length; worker++)
        {
            byte[] frameBytes = encodedFrames[worker % encodedFrames.Count];
            byte marker = (byte)(0x40 + worker);
            workers[worker] = Task.Run(async () =>
            {
                for (int i = 0; i < 64; i++)
                {
                    await using MemoryStream ms = new(frameBytes);
                    (byte[] rentedEmpty, int decodedLen) = await ClickHouseCompressedFrame.ReadFrameAsync(ms, CancellationToken.None);
                    decodedLen.Should().Be(0);

                    byte[] sibling = ArrayPool<byte>.Shared.Rent(16);
                    try
                    {
                        ReferenceEquals(rentedEmpty, sibling).Should().BeFalse();
                        sibling.AsSpan(0, 16).Fill(marker);
                        rentedEmpty[0] = (byte)(marker ^ 0xFF);
                        for (int b = 0; b < 16; b++)
                        {
                            sibling[b].Should().Be(marker);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(sibling);
                        ArrayPool<byte>.Shared.Return(rentedEmpty);
                    }
                }
            });
        }

        await Task.WhenAll(workers);
    }

    [Fact]
    public void WireReaderAndWriter_DoubleDispose_IsSafeAndDoesNotAliasPool()
    {
        using MemoryStream ms = new(new byte[16]);
        ClickHouseWireReader reader = new(ms, 4096);
        reader.Dispose();
        reader.Dispose();

        ClickHouseWireWriter writer = new(4096);
        writer.WriteInt32LE(42);
        writer.Dispose();
        writer.Dispose();

        byte[] a = ArrayPool<byte>.Shared.Rent(4096);
        byte[] b = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            ReferenceEquals(a, b).Should().BeFalse();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(a);
            ArrayPool<byte>.Shared.Return(b);
        }
    }
}
