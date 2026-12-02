namespace Nealytics.ClickHouse;

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

internal readonly record struct UInt128Hash(ulong Low, ulong High);

internal static class CityHash102
{
    private const ulong K0 = 0xc3a5c85c97cb3127UL;
    private const ulong K1 = 0xb492b66fbe98f273UL;
    private const ulong K2 = 0x9ae16a3b2f90404fUL;
    private const ulong K3 = 0xc949d7c7509e6557UL;
    private const ulong KMul = 0x9ddfea08eb382d69UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Fetch64(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Fetch32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Rotate(ulong value, int shift) =>
        BitOperations.RotateRight(value, shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShiftMix(ulong value) => value ^ (value >> 47);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashLen16(ulong u, ulong v)
    {
        ulong a = (u ^ v) * KMul;
        a ^= a >> 47;
        ulong b = (v ^ a) * KMul;
        b ^= b >> 47;
        b *= KMul;
        return b;
    }

    private static ulong HashLen0To16(ReadOnlySpan<byte> data)
    {
        int len = data.Length;
        if (len > 8)
        {
            ulong a = Fetch64(data, 0);
            ulong b = Fetch64(data, len - 8);
            return HashLen16(a, Rotate(b + (ulong)len, len)) ^ b;
        }
        if (len >= 4)
        {
            ulong a = Fetch32(data, 0);
            return HashLen16((ulong)len + (a << 3), Fetch32(data, len - 4));
        }
        if (len > 0)
        {
            byte a = data[0];
            byte b = data[len >> 1];
            byte c = data[len - 1];
            uint y = a + ((uint)b << 8);
            uint z = (uint)len + ((uint)c << 2);
            return ShiftMix((y * K2) ^ (z * K3)) * K2;
        }
        return K2;
    }

    private static (ulong First, ulong Second) WeakHashLen32WithSeeds(
        ulong w, ulong x, ulong y, ulong z, ulong a, ulong b)
    {
        a += w;
        b = Rotate(b + a + z, 21);
        ulong c = a;
        a += x;
        a += y;
        b += Rotate(a, 44);
        return (a + z, b + c);
    }

    private static (ulong First, ulong Second) WeakHashLen32WithSeeds(
        ReadOnlySpan<byte> data, int offset, ulong a, ulong b) =>
        WeakHashLen32WithSeeds(
            Fetch64(data, offset),
            Fetch64(data, offset + 8),
            Fetch64(data, offset + 16),
            Fetch64(data, offset + 24),
            a,
            b);

    private static UInt128Hash CityMurmur(ReadOnlySpan<byte> data, UInt128Hash seed)
    {
        ulong a = seed.Low;
        ulong b = seed.High;
        ulong c;
        ulong d;
        int len = data.Length;
        int l = len - 16;
        if (l <= 0)
        {
            a = ShiftMix(a * K1) * K1;
            c = b * K1 + HashLen0To16(data);
            d = ShiftMix(a + (len >= 8 ? Fetch64(data, 0) : c));
        }
        else
        {
            c = HashLen16(Fetch64(data, len - 8) + K1, a);
            d = HashLen16(b + (ulong)len, c + Fetch64(data, len - 16));
            a += d;
            int offset = 0;
            do
            {
                a ^= ShiftMix(Fetch64(data, offset) * K1) * K1;
                a *= K1;
                b ^= a;
                c ^= ShiftMix(Fetch64(data, offset + 8) * K1) * K1;
                c *= K1;
                d ^= c;
                offset += 16;
                l -= 16;
            }
            while (l > 0);
        }
        a = HashLen16(a, c);
        b = HashLen16(d, b);
        return new UInt128Hash(a ^ b, HashLen16(b, a));
    }

    public static UInt128Hash Hash128WithSeed(ReadOnlySpan<byte> data, UInt128Hash seed)
    {
        if (data.Length < 128)
        {
            return CityMurmur(data, seed);
        }

        int len = data.Length;
        (ulong First, ulong Second) v;
        (ulong First, ulong Second) w;
        ulong x = seed.Low;
        ulong y = seed.High;
        ulong z = (ulong)len * K1;

        v.First = Rotate(y ^ K1, 49) * K1 + Fetch64(data, 0);
        v.Second = Rotate(v.First, 42) * K1 + Fetch64(data, 8);
        w.First = Rotate(y + z, 35) * K1 + x;
        w.Second = Rotate(x + Fetch64(data, 88), 53) * K1;

        int offset = 0;
        do
        {
            x = Rotate(x + y + v.First + Fetch64(data, offset + 16), 37) * K1;
            y = Rotate(y + v.Second + Fetch64(data, offset + 48), 42) * K1;
            x ^= w.Second;
            y ^= v.First;
            z = Rotate(z ^ w.First, 33);
            v = WeakHashLen32WithSeeds(data, offset, v.Second * K1, x + w.First);
            w = WeakHashLen32WithSeeds(data, offset + 32, z + w.Second, y);
            (z, x) = (x, z);
            offset += 64;

            x = Rotate(x + y + v.First + Fetch64(data, offset + 16), 37) * K1;
            y = Rotate(y + v.Second + Fetch64(data, offset + 48), 42) * K1;
            x ^= w.Second;
            y ^= v.First;
            z = Rotate(z ^ w.First, 33);
            v = WeakHashLen32WithSeeds(data, offset, v.Second * K1, x + w.First);
            w = WeakHashLen32WithSeeds(data, offset + 32, z + w.Second, y);
            (z, x) = (x, z);
            offset += 64;
            len -= 128;
        }
        while (len >= 128);

        y += Rotate(w.First, 37) * K0 + z;
        x += Rotate(v.First + z, 49) * K0;

        int tailDone = 0;
        while (tailDone < len)
        {
            tailDone += 32;
            y = Rotate(y - x, 42) * K0 + v.Second;
            w.First += Fetch64(data, offset + len - tailDone + 16);
            x = Rotate(x, 49) * K0 + w.First;
            w.First += v.First;
            v = WeakHashLen32WithSeeds(data, offset + len - tailDone, v.First, v.Second);
        }

        x = HashLen16(x, v.First);
        y = HashLen16(y, w.First);
        return new UInt128Hash(
            HashLen16(x + v.Second, w.Second) + y,
            HashLen16(x + w.Second, y + v.Second));
    }

    public static UInt128Hash Hash128(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 16)
        {
            return Hash128WithSeed(
                data.Slice(16),
                new UInt128Hash(Fetch64(data, 0) ^ K3, Fetch64(data, 8)));
        }

        if (data.Length >= 8)
        {
            return Hash128WithSeed(
                ReadOnlySpan<byte>.Empty,
                new UInt128Hash(
                    Fetch64(data, 0) ^ ((ulong)data.Length * K0),
                    Fetch64(data, data.Length - 8) ^ K1));
        }

        return Hash128WithSeed(data, new UInt128Hash(K0, K1));
    }
}
