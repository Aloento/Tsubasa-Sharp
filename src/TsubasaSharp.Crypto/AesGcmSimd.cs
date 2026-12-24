using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using Aes = System.Runtime.Intrinsics.X86.Aes;

namespace TsubasaSharp.Crypto;

/// <summary>
/// AES-256-GCM on the x64 hot path: AES-NI for the block cipher, PCLMULQDQ
/// for GHASH and GFNI for converting GCM's bit-reflected blocks into the
/// ordinary polynomial basis. The implementation is selected only after
/// runtime feature checks and is checked byte-for-byte against AesGcm.
/// This file implements the standard NIST GCM algorithm; it invents no
/// cryptography.
/// </summary>
internal sealed class AesGcmSimd
{
    public static bool IsSupported =>
        Aes.IsSupported && Pclmulqdq.IsSupported && Ssse3.IsSupported && Gfni.IsSupported;

    private readonly Vector128<byte>[] _roundKeys;
    private readonly Vector128<ulong> _h1, _h2, _h3, _h4;

    // GFNI affine matrices are stored with reversed row order (see FecStripeEncoder).
    // The identity matrix in that order reverses the eight bits of every byte.
    private static readonly Vector128<byte> BitReverseMatrix =
        Vector128.Create(0x8040201008040201UL).AsByte();
    private static readonly Vector128<byte> SwapHalvesMask = Vector128.Create(
        (byte)8, 9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 3, 4, 5, 6, 7);
    private static readonly Vector128<byte> ShiftLeft64Mask = Vector128.Create(
        (byte)0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 6, 7);
    private static readonly Vector128<byte> ShiftRight64Mask = Vector128.Create(
        (byte)8, 9, 10, 11, 12, 13, 14, 15, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
    private static readonly byte[] Sbox = CreateSbox();

    public AesGcmSimd(ReadOnlySpan<byte> key)
    {
        _roundKeys = ExpandKey(key);
        var h = ToField(EncryptBlock(Vector128<byte>.Zero));
        _h1 = h;
        _h2 = Multiply(h, h);
        _h3 = Multiply(_h2, h);
        _h4 = Multiply(_h3, h);
    }

    /// <summary>Seals standard AES-256-GCM; callers validate lengths.</summary>
    public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext,
        Span<byte> tag, ReadOnlySpan<byte> associatedData)
    {
        var (n0, n1, n2) = ReadNonce(nonce);
        var tagMask = EncryptBlock(MakeCounter(n0, n1, n2, 1));
        ApplyCtr(plaintext, ciphertext[..plaintext.Length], n0, n1, n2);
        var computed = ComputeTag(tagMask, associatedData, ciphertext[..plaintext.Length]);
        WriteVector(tag, computed);
    }

    /// <summary>Authenticates first; plaintext is written only after the tag matches.</summary>
    public void Open(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag,
        Span<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var (n0, n1, n2) = ReadNonce(nonce);
        var tagMask = EncryptBlock(MakeCounter(n0, n1, n2, 1));
        var expected = ComputeTag(tagMask, associatedData, ciphertext);
        Span<byte> expectedBytes = stackalloc byte[16];
        WriteVector(expectedBytes, expected);
        if (!CryptographicOperations.FixedTimeEquals(expectedBytes, tag[..16]))
            throw new AuthenticationTagMismatchException();
        ApplyCtr(ciphertext, plaintext[..ciphertext.Length], n0, n1, n2);
    }

    private static (uint N0, uint N1, uint N2) ReadNonce(ReadOnlySpan<byte> nonce) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(nonce),
         BinaryPrimitives.ReadUInt32LittleEndian(nonce[4..]),
         BinaryPrimitives.ReadUInt32LittleEndian(nonce[8..]));

    // A GCM counter block is nonce || incremented-32-bits big-endian. Reading
    // the nonce into native-order words keeps its byte sequence intact; only
    // the counter word is byte-swapped so its encoded bytes are big-endian.
    private static Vector128<byte> MakeCounter(uint n0, uint n1, uint n2, uint counter) =>
        Vector128.Create(n0, n1, n2, BinaryPrimitives.ReverseEndianness(counter)).AsByte();

    private static unsafe void WriteVector(Span<byte> destination, Vector128<byte> value)
    {
        fixed (byte* p = destination) Unsafe.WriteUnaligned(p, value);
    }

    private static unsafe Vector128<byte> ReadVector(ReadOnlySpan<byte> source)
    {
        fixed (byte* p = source) return Unsafe.ReadUnaligned<Vector128<byte>>(p);
    }

    private static byte[] CreateSbox()
    {
        var sbox = new byte[256];
        for (var x = 0; x < 256; x++)
        {
            byte inverse = 0;
            if (x != 0)
            {
                for (var y = 1; y < 256; y++)
                {
                    if (GfMulAes((byte)x, (byte)y) == 1)
                    {
                        inverse = (byte)y;
                        break;
                    }
                }
            }
            sbox[x] = (byte)(inverse ^ RotateLeft8(inverse, 1) ^ RotateLeft8(inverse, 2)
                ^ RotateLeft8(inverse, 3) ^ RotateLeft8(inverse, 4) ^ 0x63);
        }
        return sbox;
    }

    private static byte RotateLeft8(byte value, int count) => (byte)((value << count) | (value >> (8 - count)));

    private static byte GfMulAes(byte a, byte b)
    {
        byte p = 0;
        for (var i = 0; i < 8; i++)
        {
            if ((b & 1) != 0) p ^= a;
            var high = (a & 0x80) != 0;
            a <<= 1;
            if (high) a ^= 0x1B;
            b >>= 1;
        }
        return p;
    }

    private static byte XTime(byte value) => (byte)((value << 1) ^ ((value & 0x80) != 0 ? 0x1B : 0));

    private static Vector128<byte>[] ExpandKey(ReadOnlySpan<byte> key)
    {
        // AES-256 has Nk=8 words, Nr=14 rounds, 60 words (240 bytes).
        Span<byte> w = stackalloc byte[240];
        key[..32].CopyTo(w);
        Span<byte> temp = stackalloc byte[4];
        var generated = 32;
        byte rcon = 1;
        while (generated < 240)
        {
            w.Slice(generated - 4, 4).CopyTo(temp);
            if (generated % 32 == 0)
            {
                var first = temp[0];
                temp[0] = temp[1];
                temp[1] = temp[2];
                temp[2] = temp[3];
                temp[3] = first;
                for (var i = 0; i < 4; i++) temp[i] = Sbox[temp[i]];
                temp[0] ^= rcon;
                rcon = XTime(rcon);
            }
            else if (generated % 32 == 16)
            {
                for (var i = 0; i < 4; i++) temp[i] = Sbox[temp[i]];
            }
            for (var i = 0; i < 4; i++)
            {
                w[generated] = (byte)(w[generated - 32] ^ temp[i]);
                generated++;
            }
        }
        var roundKeys = new Vector128<byte>[15];
        for (var r = 0; r < 15; r++)
        {
            roundKeys[r] = Unsafe.ReadUnaligned<Vector128<byte>>(ref w[r * 16]);
        }
        return roundKeys;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Vector128<byte> EncryptBlock(Vector128<byte> block)
    {
        var keys = _roundKeys;
        var state = block ^ keys[0];
        for (var round = 1; round < 14; round++) state = Aes.Encrypt(state, keys[round]);
        return Aes.EncryptLast(state, keys[14]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private unsafe void ApplyCtr(ReadOnlySpan<byte> input, Span<byte> output, uint n0, uint n1, uint n2)
    {
        var fullBlocks = input.Length >> 4;
        var remainder = input.Length & 15;
        var keys = _roundKeys;
        fixed (byte* source = input)
        fixed (byte* destination = output)
        {
            var block = 0;
            // Eight independent AES chains per iteration hide the AESENC latency.
            for (; block + 8 <= fullBlocks; block += 8)
            {
                var baseCounter = (uint)(2 + block);
                var key0 = keys[0];
                var s0 = MakeCounter(n0, n1, n2, baseCounter) ^ key0;
                var s1 = MakeCounter(n0, n1, n2, baseCounter + 1) ^ key0;
                var s2 = MakeCounter(n0, n1, n2, baseCounter + 2) ^ key0;
                var s3 = MakeCounter(n0, n1, n2, baseCounter + 3) ^ key0;
                var s4 = MakeCounter(n0, n1, n2, baseCounter + 4) ^ key0;
                var s5 = MakeCounter(n0, n1, n2, baseCounter + 5) ^ key0;
                var s6 = MakeCounter(n0, n1, n2, baseCounter + 6) ^ key0;
                var s7 = MakeCounter(n0, n1, n2, baseCounter + 7) ^ key0;
                for (var round = 1; round < 14; round++)
                {
                    var rk = keys[round];
                    s0 = Aes.Encrypt(s0, rk);
                    s1 = Aes.Encrypt(s1, rk);
                    s2 = Aes.Encrypt(s2, rk);
                    s3 = Aes.Encrypt(s3, rk);
                    s4 = Aes.Encrypt(s4, rk);
                    s5 = Aes.Encrypt(s5, rk);
                    s6 = Aes.Encrypt(s6, rk);
                    s7 = Aes.Encrypt(s7, rk);
                }
                var lastKey = keys[14];
                s0 = Aes.EncryptLast(s0, lastKey);
                s1 = Aes.EncryptLast(s1, lastKey);
                s2 = Aes.EncryptLast(s2, lastKey);
                s3 = Aes.EncryptLast(s3, lastKey);
                s4 = Aes.EncryptLast(s4, lastKey);
                s5 = Aes.EncryptLast(s5, lastKey);
                s6 = Aes.EncryptLast(s6, lastKey);
                s7 = Aes.EncryptLast(s7, lastKey);
                var offset = (nint)block * 16;
                Unsafe.WriteUnaligned(destination + offset, s0 ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset));
                Unsafe.WriteUnaligned(destination + offset + 16, s1 ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset + 16));
                Unsafe.WriteUnaligned(destination + offset + 32, s2 ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset + 32));
                Unsafe.WriteUnaligned(destination + offset + 48, s3 ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset + 48));
                Unsafe.WriteUnaligned(destination + offset + 64, s4 ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset + 64));
                Unsafe.WriteUnaligned(destination + offset + 80, s5 ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset + 80));
                Unsafe.WriteUnaligned(destination + offset + 96, s6 ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset + 96));
                Unsafe.WriteUnaligned(destination + offset + 112, s7 ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset + 112));
            }
            for (; block < fullBlocks; block++)
            {
                var keystream = EncryptBlock(MakeCounter(n0, n1, n2, (uint)(2 + block)));
                var offset = (nint)block * 16;
                Unsafe.WriteUnaligned(destination + offset,
                    keystream ^ Unsafe.ReadUnaligned<Vector128<byte>>(source + offset));
            }
            if (remainder > 0)
            {
                var keystream = EncryptBlock(MakeCounter(n0, n1, n2, (uint)(2 + fullBlocks)));
                Span<byte> tail = stackalloc byte[16];
                WriteVector(tail, keystream);
                var offset = (nint)fullBlocks * 16;
                for (var i = 0; i < remainder; i++) destination[offset + i] = (byte)(source[offset + i] ^ tail[i]);
            }
        }
    }

    // Convert a 16-byte GCM block into the little-endian polynomial basis:
    // GCM numbers bit 0 at the MSB of byte 0, so reversing the bits in each
    // byte makes integer bit k the coefficient of u^k. In that basis a
    // PCLMUL product reduces with u^128 = u^7 + u^2 + u + 1.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ToField(Vector128<byte> block) =>
        Gfni.GaloisFieldAffineTransform(block, BitReverseMatrix, 0).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> FromField(Vector128<ulong> value) =>
        Gfni.GaloisFieldAffineTransform(value.AsByte(), BitReverseMatrix, 0);

    // 128x128 carryless product via Karatsuba (three PCLMULQDQ operations).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<ulong> Low, Vector128<ulong> High) MultiplyRaw(Vector128<ulong> a, Vector128<ulong> b)
    {
        var aSwapped = Ssse3.Shuffle(a.AsByte(), SwapHalvesMask).AsUInt64();
        var bSwapped = Ssse3.Shuffle(b.AsByte(), SwapHalvesMask).AsUInt64();
        var lowLow = Pclmulqdq.CarrylessMultiply(a, b, 0x00);
        var highHigh = Pclmulqdq.CarrylessMultiply(a, b, 0x11);
        var middle = Pclmulqdq.CarrylessMultiply(a ^ aSwapped, b ^ bSwapped, 0x00) ^ lowLow ^ highHigh;
        var low = lowLow ^ Ssse3.Shuffle(middle.AsByte(), ShiftLeft64Mask).AsUInt64();
        var high = highHigh ^ Ssse3.Shuffle(middle.AsByte(), ShiftRight64Mask).AsUInt64();
        return (low, high);
    }

    // Fold bits 128..255 using u^128 = u^7 + u^2 + u + 1. The low part of
    // high*(u^7+u^2+u+1) stays in 128 bits; its 7 overflow bits fold once more.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Reduce(Vector128<ulong> low, Vector128<ulong> high)
    {
        var l0 = low.GetElement(0);
        var l1 = low.GetElement(1);
        var h0 = high.GetElement(0);
        var h1 = high.GetElement(1);
        var r0 = l0 ^ h0 ^ (h0 << 1) ^ (h0 << 2) ^ (h0 << 7);
        var r1 = l1 ^ h1 ^ ((h1 << 1) | (h0 >> 63)) ^ ((h1 << 2) | (h0 >> 62)) ^ ((h1 << 7) | (h0 >> 57));
        // Top 7 bits beyond bit 127 from hi*(1 + u + u^2 + u^7):
        // the u, u^2 and u^7 terms can all land in the overflow word.
        var overflow = (h1 >> 57) ^ (h1 >> 62) ^ (h1 >> 63);
        r0 ^= overflow ^ (overflow << 1) ^ (overflow << 2) ^ (overflow << 7);
        return Vector128.Create(r0, r1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Reduce((Vector128<ulong> Low, Vector128<ulong> High) product) =>
        Reduce(product.Low, product.High);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> Multiply(Vector128<ulong> a, Vector128<ulong> b)
    {
        var product = MultiplyRaw(a, b);
        return Reduce(product.Low, product.High);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private unsafe void GHashUpdate(ref Vector128<ulong> accumulator, ReadOnlySpan<byte> data)
    {
        var length = data.Length;
        var offset = 0;
        fixed (byte* p = data)
        {
            // Four blocks in parallel:
            // (acc^X0)H^4 ^ X1*H^3 ^ X2*H^2 ^ X3*H, reduced once.
            for (; offset + 64 <= length; offset += 64)
            {
                var x0 = ToField(Unsafe.ReadUnaligned<Vector128<byte>>(p + offset));
                var x1 = ToField(Unsafe.ReadUnaligned<Vector128<byte>>(p + offset + 16));
                var x2 = ToField(Unsafe.ReadUnaligned<Vector128<byte>>(p + offset + 32));
                var x3 = ToField(Unsafe.ReadUnaligned<Vector128<byte>>(p + offset + 48));
                var p0 = MultiplyRaw(accumulator ^ x0, _h4);
                var p1 = MultiplyRaw(x1, _h3);
                var p2 = MultiplyRaw(x2, _h2);
                var p3 = MultiplyRaw(x3, _h1);
                accumulator = Reduce(
                    p0.Low ^ p1.Low ^ p2.Low ^ p3.Low,
                    p0.High ^ p1.High ^ p2.High ^ p3.High);
            }
            for (; offset + 16 <= length; offset += 16)
            {
                var x = ToField(Unsafe.ReadUnaligned<Vector128<byte>>(p + offset));
                accumulator = Reduce(MultiplyRaw(accumulator ^ x, _h1));
            }
            var remaining = length - offset;
            if (remaining > 0)
            {
                Span<byte> last = stackalloc byte[16];
                last.Clear();
                data[offset..].CopyTo(last);
                var x = ToField(ReadVector(last));
                accumulator = Reduce(MultiplyRaw(accumulator ^ x, _h1));
            }
        }
    }

    private Vector128<byte> ComputeTag(Vector128<byte> tagMask, ReadOnlySpan<byte> associatedData,
        ReadOnlySpan<byte> ciphertext)
    {
        var accumulator = Vector128<ulong>.Zero;
        if (!associatedData.IsEmpty) GHashUpdate(ref accumulator, associatedData);
        if (!ciphertext.IsEmpty) GHashUpdate(ref accumulator, ciphertext);
        Span<byte> lengthBlock = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(lengthBlock, (ulong)associatedData.Length * 8);
        BinaryPrimitives.WriteUInt64BigEndian(lengthBlock[8..], (ulong)ciphertext.Length * 8);
        var lengths = ToField(ReadVector(lengthBlock));
        accumulator = Reduce(MultiplyRaw(accumulator ^ lengths, _h1));
        return FromField(accumulator) ^ tagMask;
    }
}
