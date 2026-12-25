using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace TsubasaSharp.Obfs.Tests;

public sealed class ObfsCodecTests
{
    private static readonly byte[] Psk = Encoding.ASCII.GetBytes("m4-obfs-unit-test-psk");

    public static TheoryData<int> RoundTripSizes => new() { 0, 1, 16, 128, 1200, 65500 };

    [Fact]
    public void DeriveKey_MatchesDomainSeparatedSha256()
    {
        (string Name, byte[] Psk, string KeyHex)[] cases =
        [
            ("upstream-phrase", Encoding.ASCII.GetBytes("a sufficiently long pre-shared key for obfs"), "e85d18618369787ea9857fa380be0892080b551cd35f6d9c99715275842ad63a"),
            ("independent", Encoding.ASCII.GetBytes("m4-obfs-independent-check"), "032bc055fec63ff9af509dc3cfb60efb78a4d3164e5775ac8607cf83f3709740"),
            ("empty", [], "7ad2da9d886020dce6e90c65fb9a06c35798c9c60ffa3d3c02ec3f4ca1596940"),
            ("pattern32", Enumerable.Range(0, 32).Select(static i => (byte)i).ToArray(), "2cf090f39087d6cab9861e96112f534c53fee5c7c461b3c37a40662bdad27316"),
        ];
        byte[] domain = Encoding.ASCII.GetBytes("tsubasa-obfs-v1\0");

        foreach ((string name, byte[] psk, string keyHex) in cases)
        {
            byte[] key = ObfsCodec.DeriveKey(psk);
            Assert.Equal(32, key.Length);
            Assert.True(string.Equals(keyHex, Convert.ToHexStringLower(key), StringComparison.Ordinal), $"{name}: derived key differs");
            Assert.Equal(SHA256.HashData(Concat(domain, psk)), key);
        }
    }

    [Theory]
    [MemberData(nameof(RoundTripSizes))]
    public void RoundTrip_AllSizes_BothStyles(int size)
    {
        byte[] payload = Pattern(size);
        foreach (ObfsPrefixStyle style in Enum.GetValues<ObfsPrefixStyle>())
        {
            using var codec = new ObfsCodec(Psk, style);
            byte[] first = codec.Wrap(payload);
            byte[] second = codec.Wrap(payload);

            Assert.Equal(size + ObfsCodec.Overhead, first.Length);
            Assert.False(
                first.AsSpan(0, ObfsCodec.Overhead).SequenceEqual(second.AsSpan(0, ObfsCodec.Overhead)),
                $"size={size} style={style}: prefix/nonce must be fresh per wrap");
            if (size >= 16)
            {
                // A fresh 96-bit nonce is asserted above. Ciphertext body equality for a
                // one-byte payload is a legitimate 1/256 random-stream collision, so only
                // assert body difference where the collision probability is negligible.
                Assert.False(
                    first.AsSpan(ObfsCodec.Overhead).SequenceEqual(second.AsSpan(ObfsCodec.Overhead)),
                    $"size={size} style={style}: same payload must not produce the same body");
            }

            Assert.True(codec.TryUnwrap(first, out byte[] recovered));
            Assert.Equal(payload, recovered);
            Assert.Equal(payload, codec.Unwrap(first));

            byte[] destination = new byte[size];
            Assert.True(codec.TryUnwrap(first, destination, out int written));
            Assert.Equal(size, written);
            Assert.Equal(payload, destination);
        }
    }

    [Fact]
    public void TlsRecordStyle_WritesExactTlsApplicationDataHeader()
    {
        byte[] payload = Enumerable.Repeat((byte)0xA5, 200).ToArray();
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.TlsRecord);
        byte[] wrapped = codec.Wrap(payload);

        Assert.Equal(217, wrapped.Length);
        Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0x00, 0xD4 }, wrapped.AsSpan(0, 5).ToArray());
        Assert.Equal(212, BinaryPrimitives.ReadUInt16BigEndian(wrapped.AsSpan(3, 2)));
        Assert.Equal(wrapped.Length - ObfsCodec.PrefixLength, BinaryPrimitives.ReadUInt16BigEndian(wrapped.AsSpan(3, 2)));

        Assert.True(codec.TryUnwrap(wrapped, out byte[] recovered));
        Assert.Equal(payload, recovered);
    }

    [Fact]
    public void TlsRecordStyle_MaxPayload_UsesLargestValidRecordLength()
    {
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.TlsRecord);
        byte[] payload = Pattern(codec.MaxPayloadSize);
        byte[] wrapped = codec.Wrap(payload);

        Assert.Equal(ObfsCodec.DefaultMaxDatagramSize, codec.MaxPayloadSize + ObfsCodec.Overhead);
        Assert.Equal(ObfsCodec.DefaultMaxDatagramSize, wrapped.Length);
        Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0xFF, 0xFA }, wrapped.AsSpan(0, 5).ToArray());
        Assert.Equal(65530, BinaryPrimitives.ReadUInt16BigEndian(wrapped.AsSpan(3, 2)));

        Assert.True(codec.TryUnwrap(wrapped, out byte[] recovered));
        Assert.Equal(payload, recovered);
        Assert.Throws<ArgumentException>(() => codec.Wrap(new byte[codec.MaxPayloadSize + 1]));
    }

    [Fact]
    public void PrefixStyle_CanSwitchAtRuntime_AndUnwrapIsModeAgnostic()
    {
        byte[] payload = Pattern(300);
        using var sender = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        using var receiver = new ObfsCodec(Psk, ObfsPrefixStyle.TlsRecord);

        foreach (ObfsPrefixStyle style in new[] { ObfsPrefixStyle.Random, ObfsPrefixStyle.TlsRecord, ObfsPrefixStyle.Random, ObfsPrefixStyle.TlsRecord })
        {
            sender.PrefixStyle = style;
            Assert.Equal(style, sender.PrefixStyle);
            byte[] wrapped = sender.Wrap(payload);
            Assert.Equal(payload.Length + ObfsCodec.Overhead, wrapped.Length);
            if (style == ObfsPrefixStyle.TlsRecord)
            {
                // 300 + 12 = 312 = 0x0138
                Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0x01, 0x38 }, wrapped.AsSpan(0, 5).ToArray());
                Assert.Equal(wrapped.Length - ObfsCodec.PrefixLength, BinaryPrimitives.ReadUInt16BigEndian(wrapped.AsSpan(3, 2)));
            }
            Assert.True(receiver.TryUnwrap(wrapped, out byte[] recovered));
            Assert.Equal(payload, recovered);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => sender.PrefixStyle = (ObfsPrefixStyle)99);
    }

    [Fact]
    public void RandomPrefix_IsWrittenVerbatim_EvenWhenItLooksLikeTls()
    {
        byte[] prefix = [0x17, 0x03, 0x03, 0x00, 0x05];
        byte[] nonce = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.Random);

        byte[] wrapped = codec.WrapDeterministic(Pattern(40), ObfsPrefixStyle.Random, prefix, nonce);

        Assert.Equal(prefix, wrapped.AsSpan(0, ObfsCodec.PrefixLength).ToArray());
        Assert.Equal(nonce, wrapped.AsSpan(ObfsCodec.PrefixLength, ObfsCodec.NonceLength).ToArray());
        Assert.True(codec.TryUnwrap(wrapped, out byte[] recovered));
        Assert.Equal(Pattern(40), recovered);
    }

    [Fact]
    public void TryUnwrap_RejectsShortDatagrams_WithoutThrowing()
    {
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        byte[] wrapped = codec.Wrap(Pattern(32));

        for (int length = 0; length < ObfsCodec.Overhead; length++)
        {
            byte[] truncated = wrapped[..length];
            Assert.False(codec.TryUnwrap(truncated, out byte[] payload));
            Assert.Empty(payload);
            Assert.False(codec.TryUnwrap(truncated, new byte[32], out int written));
            Assert.Equal(0, written);
            Assert.Throws<FormatException>(() => codec.Unwrap(truncated));
        }

        Assert.True(codec.TryUnwrap(wrapped[..ObfsCodec.Overhead], out byte[] empty));
        Assert.Empty(empty);

        // CTR is a stream: a body cut short still decrypts to the matching plaintext prefix.
        Assert.True(codec.TryUnwrap(wrapped[..(ObfsCodec.Overhead + 5)], out byte[] five));
        Assert.Equal(Pattern(5), five);
    }

    [Fact]
    public void TryUnwrap_RejectsOversize_AndRespectsConfiguredMaximum()
    {
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        byte[] maxWrapped = codec.Wrap(Pattern(codec.MaxPayloadSize));
        Assert.Equal(ObfsCodec.DefaultMaxDatagramSize, maxWrapped.Length);
        Assert.True(codec.TryUnwrap(maxWrapped, out byte[] maxRecovered));
        Assert.Equal(Pattern(codec.MaxPayloadSize), maxRecovered);

        byte[] tooLong = [.. maxWrapped, 0x00];
        Assert.False(codec.TryUnwrap(tooLong, out byte[] payload));
        Assert.Empty(payload);
        Assert.False(codec.TryUnwrap(tooLong, new byte[70000], out int written));
        Assert.Equal(0, written);
        Assert.Throws<FormatException>(() => codec.Unwrap(tooLong));

        using var small = new ObfsCodec(Psk, ObfsPrefixStyle.Random, maxDatagramSize: 64);
        byte[] smallPayload = Pattern(64 - ObfsCodec.Overhead);
        byte[] smallWrapped = small.Wrap(smallPayload);
        Assert.Equal(64, smallWrapped.Length);
        Assert.True(small.TryUnwrap(smallWrapped, out byte[] smallRecovered));
        Assert.Equal(smallPayload, smallRecovered);
        Assert.False(small.TryUnwrap([.. smallWrapped, 0x00], out _));
        Assert.Throws<ArgumentException>(() => small.Wrap(new byte[65 - ObfsCodec.Overhead]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObfsCodec(Psk, ObfsPrefixStyle.Random, ObfsCodec.Overhead - 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObfsCodec(Psk, ObfsPrefixStyle.Random, ObfsCodec.DefaultMaxDatagramSize + 1));
    }

    [Fact]
    public void WrongKey_AndTampering_ReturnDataRatherThanErrors()
    {
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        using var wrongKey = new ObfsCodec(Encoding.ASCII.GetBytes("another pre-shared key entirely"), ObfsPrefixStyle.TlsRecord);
        byte[] payload = Pattern(64);
        byte[] wrapped = codec.Wrap(payload);

        Assert.True(wrongKey.TryUnwrap(wrapped, out byte[] garbage));
        Assert.False(payload.AsSpan().SequenceEqual(garbage));

        // AES-CTR is malleable: flipping one ciphertext bit flips the same plaintext bit.
        byte[] tampered = (byte[])wrapped.Clone();
        tampered[ObfsCodec.Overhead + 3] ^= 0x01;
        Assert.True(codec.TryUnwrap(tampered, out byte[] changed));
        byte[] expected = (byte[])payload.Clone();
        expected[3] ^= 0x01;
        Assert.Equal(expected, changed);

        byte[] nonceTampered = (byte[])wrapped.Clone();
        nonceTampered[ObfsCodec.PrefixLength] ^= 0x80;
        Assert.True(codec.TryUnwrap(nonceTampered, out byte[] nonceChanged));
        Assert.False(payload.AsSpan().SequenceEqual(nonceChanged));

        byte[] prefixTampered = (byte[])wrapped.Clone();
        prefixTampered[0] ^= 0xFF;
        Assert.True(codec.TryUnwrap(prefixTampered, out byte[] prefixIgnored));
        Assert.Equal(payload, prefixIgnored);
    }

    [Fact]
    public void TryPeekSessionId_ReadsFirstFourBytesLikeUpstream()
    {
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.TlsRecord);
        using var other = new ObfsCodec(Encoding.ASCII.GetBytes("other-psk"), ObfsPrefixStyle.Random);
        byte[] payload = [0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3, 4, 5, 6, 7, 8];
        byte[] wrapped = codec.Wrap(payload);

        Assert.True(codec.TryPeekSessionId(wrapped, out uint sid));
        Assert.Equal(0xDEADBEEFu, sid);
        Assert.True(other.TryPeekSessionId(wrapped, out uint otherSid));
        Assert.NotEqual(0xDEADBEEFu, otherSid);

        Assert.False(codec.TryPeekSessionId(wrapped[..(ObfsCodec.Overhead + 3)], out uint shortSid));
        Assert.Equal(0u, shortSid);
        Assert.False(codec.TryPeekSessionId(wrapped[..ObfsCodec.Overhead], out _));
        Assert.True(codec.TryPeekSessionId(wrapped[..(ObfsCodec.Overhead + 4)], out uint exactSid));
        Assert.Equal(0xDEADBEEFu, exactSid);
        Assert.False(codec.TryPeekSessionId(new byte[ObfsCodec.DefaultMaxDatagramSize + 1], out _));
    }

    [Fact]
    public void DeterministicWrap_MatchesIndependentAesCtrComputation()
    {
        byte[] psk = Encoding.ASCII.GetBytes("m4-obfs-independent-check");
        byte[] payload = Pattern(37);
        byte[] nonce = [0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB];
        byte[] prefix = [0xDE, 0xAD, 0xBE, 0xEF, 0x42];

        byte[] key = SHA256.HashData(Concat(Encoding.ASCII.GetBytes("tsubasa-obfs-v1\0"), psk));
        byte[] counters = new byte[48]; // ceil(37 / 16) = 3 blocks
        for (int block = 0; block < 3; block++)
        {
            nonce.CopyTo(counters, block * 16);
            BinaryPrimitives.WriteUInt32BigEndian(counters.AsSpan(block * 16 + 12, 4), (uint)block);
        }
        using Aes aes = Aes.Create();
        aes.Key = key;
        byte[] stream = new byte[48];
        aes.EncryptEcb(counters, stream, PaddingMode.None);
        byte[] expected = new byte[ObfsCodec.Overhead + payload.Length];
        prefix.CopyTo(expected, 0);
        nonce.CopyTo(expected, ObfsCodec.PrefixLength);
        for (int i = 0; i < payload.Length; i++)
            expected[ObfsCodec.Overhead + i] = (byte)(payload[i] ^ stream[i]);

        using var codec = new ObfsCodec(psk, ObfsPrefixStyle.Random);
        Assert.Equal(expected, codec.WrapDeterministic(payload, ObfsPrefixStyle.Random, prefix, nonce));

        byte[] tlsWrapped = codec.WrapDeterministic(payload, ObfsPrefixStyle.TlsRecord, prefix, nonce);
        // 37 + 12 = 49 = 0x0031; the passed prefix is ignored for TlsRecord.
        Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0x00, 0x31 }, tlsWrapped.AsSpan(0, 5).ToArray());
        Assert.Equal(nonce, tlsWrapped.AsSpan(ObfsCodec.PrefixLength, ObfsCodec.NonceLength).ToArray());
        Assert.Equal(expected[ObfsCodec.Overhead..], tlsWrapped[ObfsCodec.Overhead..]);
    }

    [Fact]
    public void SpanTryUnwrap_WritesPayloadAndRejectsSmallDestination()
    {
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        byte[] payload = Pattern(100);
        byte[] wrapped = codec.Wrap(payload);

        byte[] destination = new byte[100];
        Assert.True(codec.TryUnwrap(wrapped, destination, out int written));
        Assert.Equal(100, written);
        Assert.Equal(payload, destination);

        byte[] untouched = Enumerable.Repeat((byte)0xEE, 32).ToArray();
        Assert.False(codec.TryUnwrap(wrapped, untouched, out int shortWritten));
        Assert.Equal(0, shortWritten);
        Assert.All(untouched, static b => Assert.Equal(0xEE, b));

        byte[] larger = new byte[150];
        Assert.True(codec.TryUnwrap(wrapped, larger, out int largerWritten));
        Assert.Equal(100, largerWritten);
        Assert.Equal(payload, larger.AsSpan(0, 100).ToArray());
        Assert.All(larger.AsSpan(100).ToArray(), static b => Assert.Equal(0, b));

        byte[] emptyWrapped = codec.Wrap([]);
        Assert.True(codec.TryUnwrap(emptyWrapped, [], out int emptyWritten));
        Assert.Equal(0, emptyWritten);
        Assert.True(codec.TryUnwrap(emptyWrapped, out byte[] emptyPayload));
        Assert.Empty(emptyPayload);
    }

    [Fact]
    public void ConcurrentWrapAndUnwrap_AreThreadSafeAndUseFreshNonces()
    {
        const int count = 512;
        byte[] payload = Pattern(1200);
        byte[][] wrapped = new byte[count][];
        using var codec = new ObfsCodec(Psk, ObfsPrefixStyle.TlsRecord);

        Parallel.For(0, count, i =>
        {
            byte[] item = codec.Wrap(payload);
            // 1200 + 12 = 1212 = 0x04BC
            Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0x04, 0xBC }, item.AsSpan(0, 5).ToArray());
            Assert.True(codec.TryUnwrap(item, out byte[] recovered));
            Assert.Equal(payload, recovered);
            wrapped[i] = item;
        });

        string[] nonces = wrapped.Select(static w => Convert.ToHexString(w.AsSpan(ObfsCodec.PrefixLength, ObfsCodec.NonceLength))).ToArray();
        Assert.Equal(count, nonces.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void InvalidArguments_AndDisposedCodec_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObfsCodec(Psk, (ObfsPrefixStyle)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObfsCodec(Psk, ObfsPrefixStyle.Random, ObfsCodec.Overhead - 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObfsCodec(Psk, ObfsPrefixStyle.Random, ObfsCodec.DefaultMaxDatagramSize + 1));

        var codec = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        byte[] wrapped = codec.Wrap(Pattern(8));
        Assert.Throws<ArgumentOutOfRangeException>(() => codec.PrefixStyle = (ObfsPrefixStyle)(-1));
        Assert.Throws<ArgumentException>(() => codec.WrapDeterministic([], ObfsPrefixStyle.Random, new byte[4], new byte[12]));
        Assert.Throws<ArgumentException>(() => codec.WrapDeterministic([], ObfsPrefixStyle.Random, new byte[5], new byte[11]));

        codec.Dispose();
        codec.Dispose();
        Assert.Throws<ObjectDisposedException>(() => codec.Wrap(Pattern(8)));
        Assert.Throws<ObjectDisposedException>(() => { codec.TryUnwrap(wrapped, out _); });
        Assert.Throws<ObjectDisposedException>(() => codec.Unwrap(wrapped));
        Assert.Throws<ObjectDisposedException>(() => { codec.TryUnwrap(wrapped, new byte[8], out _); });
        Assert.Throws<ObjectDisposedException>(() => { codec.TryPeekSessionId(wrapped, out _); });
    }

    [Fact]
    public void EmptyPsk_IsAccepted_AndEmptyPayloadRoundTrips()
    {
        using var codec = new ObfsCodec([], ObfsPrefixStyle.TlsRecord);

        byte[] emptyWrapped = codec.Wrap([]);
        Assert.Equal(17, emptyWrapped.Length);
        Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0x00, 0x0C }, emptyWrapped.AsSpan(0, 5).ToArray());
        Assert.True(codec.TryUnwrap(emptyWrapped, out byte[] empty));
        Assert.Empty(empty);
        Assert.Equal(empty, codec.Unwrap(emptyWrapped));

        byte[] oneWrapped = codec.Wrap(Pattern(1));
        Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0x00, 0x0D }, oneWrapped.AsSpan(0, 5).ToArray());
        Assert.True(codec.TryUnwrap(oneWrapped, out byte[] one));
        Assert.Equal(Pattern(1), one);
    }

    [Fact]
    public void Unwrap_IgnoresPrefixContent_AndDoesNotValidateTlsLength()
    {
        byte[] nonce = [9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 0xAA, 0xBB];
        byte[] payload = Pattern(40);
        using var receiver = new ObfsCodec(Psk, ObfsPrefixStyle.Random);
        byte[] wrapped = receiver.WrapDeterministic(payload, ObfsPrefixStyle.TlsRecord, new byte[5], nonce);
        Assert.Equal(new byte[] { 0x17, 0x03, 0x03, 0x00, 0x34 }, wrapped.AsSpan(0, 5).ToArray());

        byte[] lyingHeader = (byte[])wrapped.Clone();
        lyingHeader[3] = 0xFF;
        lyingHeader[4] = 0xFF;
        Assert.True(receiver.TryUnwrap(lyingHeader, out byte[] recovered));
        Assert.Equal(payload, recovered);

        byte[] randomLooking = (byte[])wrapped.Clone();
        randomLooking[0] = 0x00;
        randomLooking[1] = 0x01;
        randomLooking[2] = 0x02;
        Assert.True(receiver.TryUnwrap(randomLooking, out byte[] recovered2));
        Assert.Equal(payload, recovered2);
    }

    private static byte[] Pattern(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
            bytes[i] = (byte)(i * 37 + 11);
        return bytes;
    }

    private static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        byte[] result = new byte[a.Length + b.Length];
        a.CopyTo(result);
        b.CopyTo(result.AsSpan(a.Length));
        return result;
    }
}
