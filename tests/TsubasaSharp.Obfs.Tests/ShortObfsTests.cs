using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace TsubasaSharp.Obfs.Tests;

public sealed class ShortObfsTests
{
    private static readonly byte[] Psk = Encoding.ASCII.GetBytes("short-obfs-independent-test-psk");

    public static TheoryData<int> PacketSizes => new() { 24, 25, 40, 128, 512, 1400, 8000 };

    [Theory]
    [MemberData(nameof(PacketSizes))]
    public void WrapShort_RoundTrips_BareAndTlsRecord(int size)
    {
        byte[] packet = Pattern(size);
        foreach (ObfsPrefixStyle style in Enum.GetValues<ObfsPrefixStyle>())
        {
            using var codec = new ObfsCodec(Psk, style);
            byte[] wrapped = codec.WrapShort(packet);
            int prefix = style == ObfsPrefixStyle.TlsRecord ? ObfsCodec.PrefixLength : 0;

            Assert.Equal(size + prefix, wrapped.Length);
            if (prefix != 0)
            {
                Assert.Equal(0x17, wrapped[0]);
                Assert.Equal(0x03, wrapped[1]);
                Assert.Equal(0x03, wrapped[2]);
                Assert.Equal(size, BinaryPrimitives.ReadUInt16BigEndian(wrapped.AsSpan(3, 2)));
            }
            Assert.NotEqual(packet.AsSpan(0, 8).ToArray(), wrapped.AsSpan(prefix, 8).ToArray());
            // Only the header is obfuscated; ciphertext and tag travel verbatim.
            Assert.Equal(packet.AsSpan(8).ToArray(), wrapped.AsSpan(prefix + 8).ToArray());

            Assert.True(codec.TryUnwrapShort(wrapped, out byte[] recovered));
            Assert.Equal(packet, recovered);
            Assert.True(codec.TryPeekSessionIdShort(wrapped, out uint sid));
            Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(packet), sid);
        }
    }

    [Fact]
    public void WrapShort_HeaderMask_IsAesEcbOfNonceWithZeroCounterBlock()
    {
        byte[] packet = Pattern(61);
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        byte[] wrapped = codec.WrapShort(packet);
        Assert.Equal(packet.Length, wrapped.Length);

        byte[] key = SHA256.HashData([.. Encoding.ASCII.GetBytes("tsubasa-obfs-v1\0"), .. Psk]);
        byte[] block = new byte[16];
        packet.AsSpan(8, 12).CopyTo(block);
        using Aes aes = Aes.Create();
        aes.Key = key;
        byte[] mask = new byte[16];
        aes.EncryptEcb(block, mask, PaddingMode.None);
        for (int i = 0; i < 8; i++)
            Assert.Equal((byte)(packet[i] ^ mask[i]), wrapped[i]);
        Assert.Equal(packet.AsSpan(8).ToArray(), wrapped.AsSpan(8).ToArray());
    }

    [Fact]
    public void WrapShort_TlsPrefix_IsDetectedAndStrippedOnlyWhenLengthMatches()
    {
        byte[] packet = Pattern(80);
        using var tls = new ObfsCodec(Psk, ObfsPrefixStyle.TlsRecord);
        byte[] wrapped = tls.WrapShort(packet);
        Assert.Equal(85, wrapped.Length);
        Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0x00, 0x50 }, wrapped.AsSpan(0, 5).ToArray());

        using var plain = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        Assert.True(plain.TryUnwrapShort(wrapped, out byte[] recovered));
        Assert.Equal(packet, recovered);
        Assert.True(plain.TryPeekSessionIdShort(wrapped, out uint sid));
        Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(packet), sid);

        // A record header whose declared length does not match is treated as bare bytes.
        byte[] wrongLength = wrapped.ToArray();
        wrongLength[4] ^= 1;
        Assert.True(plain.TryUnwrapShort(wrongLength, out byte[] bare));
        Assert.NotEqual(packet, bare);
        Assert.Equal(wrongLength.Length, bare.Length);
        // Peeking changes nothing and gives the masked session id for that bare reading.
        byte[] copy = wrongLength.ToArray();
        Assert.True(plain.TryPeekSessionIdShort(wrongLength, out uint bareSid));
        Assert.Equal(copy, wrongLength);
        Assert.NotEqual(BinaryPrimitives.ReadUInt32BigEndian(packet), bareSid);
    }

    [Fact]
    public void ShortMinimum_Is24AndTlsMinimumIs29()
    {
        using var plain = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        using var tls = new ObfsCodec(Psk, ObfsPrefixStyle.TlsRecord);
        Assert.Throws<ArgumentException>(() => plain.WrapShort(new byte[23]));
        Assert.Throws<ArgumentException>(() => tls.WrapShort(new byte[23]));
        Assert.Equal(24, plain.WrapShort(new byte[24]).Length);
        Assert.Equal(29, tls.WrapShort(new byte[24]).Length);
        Assert.False(plain.TryUnwrapShort(new byte[23], out _));
        Assert.False(plain.TryPeekSessionIdShort(new byte[23], out _));
        Assert.True(plain.TryUnwrapShort(new byte[24], out _));
        Assert.True(plain.TryUnwrapShort(new byte[24], out _));
    }

    [Fact]
    public void WrapShort_EnforcesMaximumDatagramSize()
    {
        using var plain = new ObfsCodec(Psk, ObfsPrefixStyle.Random, maxDatagramSize: 100);
        using var tls = new ObfsCodec(Psk, ObfsPrefixStyle.TlsRecord, maxDatagramSize: 100);
        Assert.Equal(100, plain.WrapShort(new byte[100]).Length);
        Assert.Equal(100, tls.WrapShort(new byte[95]).Length);
        Assert.Throws<ArgumentException>(() => plain.WrapShort(new byte[101]));
        Assert.Throws<ArgumentException>(() => tls.WrapShort(new byte[96]));
        Assert.False(plain.TryUnwrapShort(new byte[101], out _));
    }

    [Fact]
    public void WrapShort_DoesNotAuthenticate_AndPeekDoesNotMutate()
    {
        byte[] packet = Pattern(96);
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        byte[] wrapped = codec.WrapShort(packet);
        byte[] copy = wrapped.ToArray();
        Assert.True(codec.TryPeekSessionIdShort(wrapped, out _));
        Assert.Equal(copy, wrapped);

        wrapped[^1] ^= 0x40;
        Assert.True(codec.TryUnwrapShort(wrapped, out byte[] tampered));
        byte[] expected = packet.ToArray();
        expected[^1] ^= 0x40;
        Assert.Equal(expected, tampered);

        byte[] headerTampered = copy.ToArray();
        headerTampered[0] ^= 1;
        Assert.True(codec.TryUnwrapShort(headerTampered, out byte[] wrongHeader));
        Assert.Equal(packet.AsSpan(1).ToArray(), wrongHeader.AsSpan(1).ToArray());
    }

    private static byte[] Pattern(int length)
    {
        var result = new byte[length];
        for (int i = 0; i < length; i++) result[i] = (byte)(i * 37 + 11);
        return result;
    }
}
