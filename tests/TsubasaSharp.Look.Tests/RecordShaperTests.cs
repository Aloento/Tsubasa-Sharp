using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace TsubasaSharp.Look.Tests;

public sealed class RecordShaperTests
{
    private static readonly byte[] Psk = Encoding.ASCII.GetBytes("record-shaper-independent-psk-00");

    public static TheoryData<int> InnerSizes => new() { 28, 32, 64, 512, 1400, 8000 };

    [Theory]
    [MemberData(nameof(InnerSizes))]
    public void NormalRecord_RoundTrips_WithFiveByteOverhead(int size)
    {
        byte[] inner = Pattern(size);
        var shaper = new RecordShaper(Psk);
        Assert.False(shaper.ShortHeaders);
        Assert.Equal(12, shaper.HeaderMaskLength);
        Assert.Equal(28, shaper.MinimumInnerLength);
        byte[] record = shaper.Wrap(inner);
        Assert.Equal(size + 5, record.Length);
        Assert.Equal(new byte[] { 0x17, 0x03, 0x03, (byte)(size >> 8), (byte)size }, record.AsSpan(0, 5).ToArray());
        Assert.NotEqual(inner.AsSpan(0, 12).ToArray(), record.AsSpan(5, 12).ToArray());
        Assert.Equal(inner.AsSpan(12).ToArray(), record.AsSpan(17).ToArray());

        Assert.True(shaper.TryUnwrap(record, out byte[] recovered));
        Assert.Equal(inner, recovered);
        Assert.True(shaper.TryPeekSessionId(record, out uint sid));
        Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(inner), sid);
    }

    [Fact]
    public void HeaderMask_MatchesIndependentHs256HkdfAndAesEcb()
    {
        byte[] inner = Pattern(51);
        var shaper = new RecordShaper(Psk);
        byte[] record = shaper.Wrap(inner);
        byte[] hpKey = HKDF.Expand(HashAlgorithmName.SHA256, Psk, 16, Encoding.ASCII.GetBytes("tsubasa tls record hp v1"));
        using Aes aes = Aes.Create();
        aes.Key = hpKey;
        byte[] mask = new byte[16];
        aes.EncryptEcb(inner.AsSpan(12, 16), mask, PaddingMode.None);
        for (int i = 0; i < 12; i++)
            Assert.Equal((byte)(inner[i] ^ mask[i]), record[5 + i]);
        Assert.Equal(inner.AsSpan(12).ToArray(), record.AsSpan(17).ToArray());
    }

    [Fact]
    public void ShortRecord_RoundTrips_AndRejectsShortBodies()
    {
        byte[] inner = Pattern(55);
        var shortShaper = new RecordShaper(Psk).Short();
        var normalShaper = new RecordShaper(Psk);
        Assert.True(shortShaper.ShortHeaders);
        Assert.Equal(8, shortShaper.HeaderMaskLength);
        Assert.Equal(24, shortShaper.MinimumInnerLength);
        byte[] record = shortShaper.Wrap(inner);
        Assert.Equal(60, record.Length);
        Assert.True(shortShaper.TryUnwrap(record, out byte[] recovered));
        Assert.Equal(inner, recovered);
        Assert.True(shortShaper.TryPeekSessionId(record, out uint sid));
        Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(inner), sid);

        Assert.Throws<ArgumentException>(() => shortShaper.Wrap(new byte[23]));
        Assert.Equal(29, shortShaper.Wrap(new byte[24]).Length);
        Assert.Throws<ArgumentException>(() => normalShaper.Wrap(new byte[27]));
        Assert.Equal(33, normalShaper.Wrap(new byte[28]).Length);
        byte[] undersized = new byte[28];
        undersized[0] = 0x17; undersized[1] = 0x03; undersized[2] = 0x03; undersized[4] = 23;
        Assert.False(shortShaper.TryUnwrap(undersized, out _));

        // Both shapers derive the same key; tables differ only by masked header length.
        byte[] shortBody = Pattern(40);
        Assert.Equal(shortShaper.Wrap(shortBody).AsSpan(5).ToArray(), shortShaper.Short().Wrap(shortBody).AsSpan(5).ToArray());
    }

    [Fact]
    public void Unwrap_RequiresExactlyOneCompleteApplicationDataRecord()
    {
        byte[] inner = Pattern(64);
        var shaper = new RecordShaper(Psk);
        byte[] record = shaper.Wrap(inner);

        Assert.False(shaper.TryUnwrap([.. record, .. new byte[] { 0x17, 0x03, 0x03, 0x00, 0x1c }, .. new byte[28]], out _));
        Assert.False(shaper.TryUnwrap(record[..^1], out _));
        Assert.False(shaper.TryUnwrap(record[..4], out _));

        byte[] wrongType = record.ToArray();
        wrongType[0] = 0x16;
        Assert.False(shaper.TryUnwrap(wrongType, out _));
        Assert.False(shaper.TryPeekSessionId(wrongType, out _));

        byte[] wrongMajor = record.ToArray();
        wrongMajor[1] = 2;
        Assert.False(shaper.TryUnwrap(wrongMajor, out _));

        byte[] zeroLength = record.ToArray();
        zeroLength[3] = zeroLength[4] = 0;
        Assert.False(shaper.TryUnwrap(zeroLength, out _));

    }

    [Fact]
    public void Wrap_EnforcesTlsRecordLengthLimit()
    {
        var shaper = new RecordShaper(Psk);
        Assert.Throws<ArgumentException>(() => shaper.Wrap(new byte[ushort.MaxValue + 1]));
        byte[] max = new byte[ushort.MaxValue];
        byte[] record = shaper.Wrap(max);
        Assert.Equal(ushort.MaxValue + 5, record.Length);
        Assert.Equal(new byte[] { 0xFF, 0xFF }, record.AsSpan(3, 2).ToArray());
    }

    private static byte[] Pattern(int length)
    {
        var result = new byte[length];
        for (int i = 0; i < length; i++) result[i] = (byte)(i * 29 + 3);
        return result;
    }
}
