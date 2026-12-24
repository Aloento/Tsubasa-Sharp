using System.Buffers.Binary;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class PacketCodecTests
{
    [Fact]
    public void InternetChecksum_MatchesRfc1071Example()
    {
        byte[] data = { 0x00, 0x01, 0xF2, 0x03, 0xF4, 0xF5, 0xF6, 0xF7 };
        Assert.Equal((ushort)0x220D, Ipv4Tcp.InternetChecksum(data));
        Assert.Equal((ushort)0xFFFF, Ipv4Tcp.InternetChecksum(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void InternetChecksum_MatchesBytewiseReferenceForManyLengths()
    {
        for (int length = 0; length <= 300; length++)
        {
            byte[] random = TestHelpers.Pattern(length);
            byte[] allOnes = new byte[length];
            Array.Fill(allOnes, (byte)0xFF);
            foreach (byte[] data in new[] { random, allOnes })
            {
                Assert.Equal(ReferenceChecksum(data), Ipv4Tcp.InternetChecksum(data));
                int pad = data.Length & 1; // checksum covers an odd trailing byte as if zero-padded
                byte[] withChecksum = new byte[data.Length + pad + 2];
                data.CopyTo(withChecksum, 0);
                BinaryPrimitives.WriteUInt16BigEndian(withChecksum.AsSpan(data.Length + pad), Ipv4Tcp.InternetChecksum(data));
                Assert.Equal((ushort)0, Ipv4Tcp.InternetChecksum(withChecksum));
            }
        }
    }

    [Fact]
    public void TcpChecksum_MatchesPseudoHeaderReferenceAndVerifies()
    {
        Ipv4Address source = Ipv4Address.Parse("192.0.2.1");
        Ipv4Address destination = Ipv4Address.Parse("198.51.100.2");
        foreach (int length in new[] { 0, 1, 2, 7, 8, 17, 64, 257, 1460 })
        {
            byte[] payload = TestHelpers.Pattern(length, 3);
            byte[] tcp = new byte[20 + length];
            BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(0), 40000);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(2), 443);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.AsSpan(4), 0x11223344);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.AsSpan(8), 0x55667788);
            tcp[12] = 5 << 4;
            tcp[13] = (byte)(TcpFlags.Psh | TcpFlags.Ack);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(14), 64240);
            payload.CopyTo(tcp.AsSpan(20));

            byte[] pseudo = new byte[12];
            source.WriteTo(pseudo.AsSpan(0));
            destination.WriteTo(pseudo.AsSpan(4));
            pseudo[9] = 6;
            BinaryPrimitives.WriteUInt16BigEndian(pseudo.AsSpan(10), (ushort)tcp.Length);
            ushort expected = ReferenceChecksum([.. pseudo, .. tcp]);
            Assert.Equal(expected, Ipv4Tcp.TcpChecksum(source, destination, tcp));
            BinaryPrimitives.WriteUInt16BigEndian(tcp.AsSpan(16), expected);
            Assert.True(Ipv4Tcp.VerifyTcpChecksum(source, destination, tcp));
            if (length > 0)
            {
                tcp[20 + length - 1] ^= 1;
                Assert.False(Ipv4Tcp.VerifyTcpChecksum(source, destination, tcp));
                tcp[20 + length - 1] ^= 1;
                Assert.True(Ipv4Tcp.VerifyTcpChecksum(source, destination, tcp));
            }
            tcp[0] ^= 1;
            Assert.False(Ipv4Tcp.VerifyTcpChecksum(source, destination, tcp));
        }
    }

    [Fact]
    public void UdpChecksum_MatchesReferenceAndZeroFieldRule()
    {
        Ipv4Address source = Ipv4Address.Parse("192.0.2.1");
        Ipv4Address destination = Ipv4Address.Parse("198.51.100.2");
        foreach (int length in new[] { 0, 1, 5, 7, 8, 17, 64, 200, 1472 })
        {
            byte[] datagram = TestHelpers.UdpDatagram(40000, 443, TestHelpers.Pattern(length));
            byte[] pseudo = new byte[12];
            source.WriteTo(pseudo.AsSpan(0));
            destination.WriteTo(pseudo.AsSpan(4));
            pseudo[9] = 17;
            BinaryPrimitives.WriteUInt16BigEndian(pseudo.AsSpan(10), (ushort)datagram.Length);
            ushort raw = ReferenceChecksum([.. pseudo, .. datagram]);
            ushort expected = raw == 0 ? (ushort)0xFFFF : raw;
            ushort computed = Ipv4Tcp.UdpChecksum(source, destination, datagram);
            Assert.NotEqual((ushort)0, computed);
            Assert.Equal(expected, computed);
            Assert.True(Ipv4Tcp.VerifyUdpChecksum(source, destination, datagram)); // zero field is accepted

            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(6), computed);
            Assert.True(Ipv4Tcp.VerifyUdpChecksum(source, destination, datagram));
            datagram[8 + length - 1] ^= 0x80;
            if (length > 0)
                Assert.False(Ipv4Tcp.VerifyUdpChecksum(source, destination, datagram));
        }
    }

    [Fact]
    public void UdpChecksum_ZeroBecomesAllOnes()
    {
        Ipv4Address source = Ipv4Address.Parse("192.0.2.1");
        Ipv4Address destination = Ipv4Address.Parse("198.51.100.2");
        bool found = false;
        for (int value = 0; value <= ushort.MaxValue && !found; value++)
        {
            byte[] payload = { (byte)(value >> 8), (byte)value };
            byte[] datagram = TestHelpers.UdpDatagram(40000, 443, payload);
            byte[] pseudo = new byte[12];
            source.WriteTo(pseudo.AsSpan(0));
            destination.WriteTo(pseudo.AsSpan(4));
            pseudo[9] = 17;
            BinaryPrimitives.WriteUInt16BigEndian(pseudo.AsSpan(10), (ushort)datagram.Length);
            if (ReferenceChecksum([.. pseudo, .. datagram]) != 0)
                continue;
            found = true;
            Assert.Equal((ushort)0xFFFF, Ipv4Tcp.UdpChecksum(source, destination, datagram));
            BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(6), 0xFFFF);
            Assert.True(Ipv4Tcp.VerifyUdpChecksum(source, destination, datagram));
        }
        Assert.True(found, "expected one two-byte payload with a zero raw UDP checksum");
    }

    [Fact]
    public void BuildParse_RoundTripsAllFields()
    {
        byte[] options = { 2, 4, 5, 0xB4, 1, 3, 3, 8, 1, 1, 4, 2 };
        byte[] payload = TestHelpers.Pattern(37, 2);
        Ipv4Address source = Ipv4Address.Parse("10.1.2.3");
        Ipv4Address destination = Ipv4Address.Parse("10.4.5.6");
        byte[] raw = TestHelpers.BuildPacket(
            TcpFlags.Psh | TcpFlags.Ack | TcpFlags.Fin, 0x11223344, 0x55667788, payload, options,
            window: 0x1234, id: 0xBEEF, ttl: 77, srcPort: 40001, dstPort: 8443, source: source, destination: destination);

        Assert.Equal(20 + 20 + options.Length + payload.Length, raw.Length);
        Assert.Equal((byte)0x45, raw[0]);
        Assert.Equal((ushort)raw.Length, BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(2)));
        Assert.Equal((ushort)0xBEEF, BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(4)));
        Assert.Equal((byte)0x40, raw[6]);
        Assert.Equal((byte)77, raw[8]);
        Assert.Equal((byte)6, raw[9]);
        Assert.Equal((ushort)0, Ipv4Tcp.InternetChecksum(raw.AsSpan(0, 20)));

        Assert.True(Ipv4Tcp.TryParse(raw, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
        Assert.Equal(source, parsed.SourceAddress);
        Assert.Equal(destination, parsed.DestinationAddress);
        Assert.Equal((ushort)40001, parsed.SourcePort);
        Assert.Equal((ushort)8443, parsed.DestinationPort);
        Assert.Equal(0x11223344u, parsed.SequenceNumber);
        Assert.Equal(0x55667788u, parsed.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack | TcpFlags.Fin, parsed.Flags);
        Assert.Equal((ushort)0x1234, parsed.Window);
        Assert.Equal((ushort)0xBEEF, parsed.Identification);
        Assert.Equal((byte)77, parsed.TimeToLive);
        Assert.Equal(20, parsed.IpHeaderLength);
        Assert.Equal(32, parsed.TcpHeaderLength);
        Assert.Equal(raw.Length, parsed.TotalLength);
        Assert.Equal(options, parsed.Options.ToArray());
        Assert.Equal(payload, parsed.Payload.ToArray());
        Assert.True(parsed.HasFlag(TcpFlags.Psh));
        Assert.True(parsed.HasFlag(TcpFlags.Ack));
        Assert.False(parsed.HasFlag(TcpFlags.Syn));
        Assert.Equal(0, Ipv4Tcp.TcpChecksum(parsed.SourceAddress, parsed.DestinationAddress, raw.AsSpan(20)));
        Assert.True(Ipv4Tcp.VerifyTcpChecksum(parsed.SourceAddress, parsed.DestinationAddress, raw.AsSpan(20)));
    }

    [Fact]
    public void BuildParse_BoundaryPayloadLengths()
    {
        foreach (int length in new[] { 0, 1, 2, 3, 4, 5, 255, 256, 1460, Ipv4Tcp.MaxPayload - 1, Ipv4Tcp.MaxPayload })
        {
            byte[] payload = TestHelpers.Pattern(length);
            byte[] raw = TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, 1, 2, payload, window: 1000, id: 7, ttl: 64);
            Assert.Equal(40 + length, raw.Length);
            Assert.True(Ipv4Tcp.TryParse(raw, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
            Assert.Equal(payload, parsed.Payload.ToArray());
            Assert.Equal(raw.Length, parsed.TotalLength);
        }

        byte[] tooBig = new byte[Ipv4Tcp.MaxPayload + 1];
        Assert.Throws<ArgumentException>(() => TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, 1, 2, tooBig, window: 1, ttl: 64));
        Assert.Throws<ArgumentException>(() => TestHelpers.BuildPacket(TcpFlags.Syn, 1, 0, options: new byte[] { 2, 4, 5 }, window: 1, ttl: 64));
    }

    [Fact]
    public void TryBuild_ReportsTypedErrors()
    {
        TcpPacketSpec spec = new()
        {
            SourceAddress = TestHelpers.ClientIp, DestinationAddress = TestHelpers.ServerIp,
            SourcePort = 40000, DestinationPort = 443, Flags = TcpFlags.Ack,
            SequenceNumber = 1, AcknowledgmentNumber = 2, Window = 3, Identification = 4, TimeToLive = 64,
        };
        byte[] tiny = new byte[10];
        Assert.False(Ipv4Tcp.TryBuild(spec, tiny, out int written, out FakeTcpBuildError error));
        Assert.Equal(FakeTcpBuildError.DestinationTooSmall, error);
        Assert.Equal(0, written);

        TcpPacketSpec misaligned = spec;
        misaligned.Options = new byte[] { 1, 1, 1 };
        Assert.False(Ipv4Tcp.TryBuild(misaligned, new byte[100], out _, out error));
        Assert.Equal(FakeTcpBuildError.OptionsLengthNotAligned, error);

        TcpPacketSpec huge = spec;
        huge.Payload = new byte[Ipv4Tcp.MaxPayload + 1];
        Assert.False(Ipv4Tcp.TryBuild(huge, new byte[65535], out _, out error));
        Assert.Equal(FakeTcpBuildError.PacketTooLarge, error);

        Assert.False(Ipv4Tcp.TryBuild(spec, new byte[39], out written, out error));
        Assert.Equal(FakeTcpBuildError.DestinationTooSmall, error);
        Assert.Equal(0, written);
        Assert.True(Ipv4Tcp.TryBuild(spec, new byte[40], out written, out error));
        Assert.Equal(FakeTcpBuildError.None, error);
        Assert.Equal(40, written);

        TcpPacketSpec fit = spec;
        fit.Options = new byte[] { 2, 4, 5, 0xB4 };
        fit.Payload = new byte[4];
        byte[] buffer = new byte[48];
        Assert.True(Ipv4Tcp.TryBuild(fit, buffer, out written, out error));
        Assert.Equal(FakeTcpBuildError.None, error);
        Assert.Equal(48, written);
        Assert.True(Ipv4Tcp.TryParse(buffer, out _, out _));
    }

    [Fact]
    public void Parse_RejectsMalformedPacketsWithTypedErrors()
    {
        byte[] valid = TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, 10, 20, "abcd"u8, window: 100, id: 9, ttl: 64);

        Assert.Equal(FakeTcpParseError.PacketTooShort, ParseError(ReadOnlySpan<byte>.Empty));
        Assert.Equal(FakeTcpParseError.PacketTooShort, ParseError(valid.AsSpan(0, 19)));
        Assert.Equal(FakeTcpParseError.NotIpv4, ParseError(Mutate(valid, p => p[0] = 0x65)));
        Assert.Equal(FakeTcpParseError.NotTcp, ParseError(Mutate(valid, p => p[9] = 17)));
        Assert.Equal(FakeTcpParseError.InvalidIpv4HeaderLength, ParseError(Mutate(valid, p => p[0] = 0x44)));
        Assert.Equal(FakeTcpParseError.InvalidTotalLength, ParseError(Mutate(valid, p => BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), 0))));
        Assert.Equal(FakeTcpParseError.InvalidTotalLength, ParseError(Mutate(valid, p => BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), 39))));
        Assert.Equal(FakeTcpParseError.InvalidTotalLength, ParseError(Mutate(valid, p => BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)(p.Length + 1)))));
        Assert.Equal(FakeTcpParseError.InvalidTotalLength, ParseError(valid.AsSpan(0, valid.Length - 1)));
        Assert.Equal(FakeTcpParseError.InvalidTcpHeaderLength, ParseError(Mutate(valid, p => p[20 + 12] = 0x40)));
        Assert.Equal(FakeTcpParseError.InvalidTcpHeaderLength, ParseError(Mutate(valid, p => p[20 + 12] = 0xF0)));
        Assert.Equal(FakeTcpParseError.BadIpv4Checksum, ParseError(Mutate(valid, p => p[8] = 32)));
        Assert.Equal(FakeTcpParseError.BadTcpChecksum, ParseError(Mutate(valid, p => p[^1] ^= 0x40)));
        Assert.Equal(FakeTcpParseError.BadTcpChecksum, ParseError(Mutate(valid, p => p[20 + 16] = 0, p => p[20 + 17] = 0)));
        Assert.Equal(FakeTcpParseError.BadTcpChecksum, ParseError(Mutate(valid, p => p[24] ^= 1)));

        // Trailing bytes after the IPv4 total length are ignored, as upstream does.
        byte[] padded = new byte[valid.Length + 10];
        valid.CopyTo(padded, 0);
        Assert.True(Ipv4Tcp.TryParse(padded, out ParsedTcpPacket parsed, out _));
        Assert.Equal(valid.Length, parsed.TotalLength);
        Assert.Equal("abcd"u8.ToArray(), parsed.Payload.ToArray());
    }

    [Fact]
    public void Parse_AcceptsIpv4OptionsInHeader()
    {
        byte[] payload = TestHelpers.Pattern(33, 1);
        byte[] valid = TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, 123, 456, payload, window: 4096, id: 77, ttl: 64);
        byte[] withOptions = TestHelpers.WithIpv4Options(valid);
        Assert.True(Ipv4Tcp.TryParse(withOptions, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
        Assert.Equal(24, parsed.IpHeaderLength);
        Assert.Equal(20, parsed.TcpHeaderLength);
        Assert.Equal(valid.Length + 4, parsed.TotalLength);
        Assert.Equal(payload, parsed.Payload.ToArray());
        Assert.Equal(123u, parsed.SequenceNumber);
        Assert.Equal(456u, parsed.AcknowledgmentNumber);
        Assert.Equal((ushort)4096, parsed.Window);
        Assert.Equal((ushort)77, parsed.Identification);
        Assert.Equal((byte)64, parsed.TimeToLive);
    }

    [Fact]
    public void IpTcpChecksum_IndependentOddLengthsAndAllOnes()
    {
        // An independent, deliberately slow reference over every byte pair.
        foreach (int length in new[] { 0, 1, 3, 63, 64, 65, 255, 256, 257, 1460 })
        {
            byte[] data = TestHelpers.Pattern(length, 5);
            Assert.Equal(ReferenceChecksum(data), Ipv4Tcp.InternetChecksum(data));
            byte[] ones = new byte[length];
            Array.Fill(ones, (byte)0xFF);
            Assert.Equal(ReferenceChecksum(ones), Ipv4Tcp.InternetChecksum(ones));
        }
    }

    [Fact]
    public void Parse_RejectsUdpPacketWithoutDoubleCountingChecksum()
    {
        // Build a UDP packet manually with a valid IPv4 header checksum; protocol 17 is not TCP.
        byte[] packet = new byte[28];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 28);
        packet[6] = 0x40;
        packet[8] = 64;
        packet[9] = 17;
        TestHelpers.ClientIp.WriteTo(packet.AsSpan(12));
        TestHelpers.ServerIp.WriteTo(packet.AsSpan(16));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), Ipv4Tcp.InternetChecksum(packet.AsSpan(0, 20)));
        Assert.Equal(FakeTcpParseError.NotTcp, ParseError(packet));
    }

    [Fact]
    public void Ipv4Address_AndEndPointParsing()
    {
        Ipv4Address address = Ipv4Address.Parse("192.168.1.2");
        Assert.Equal((byte)192, address.A);
        Assert.Equal((byte)168, address.B);
        Assert.Equal((byte)1, address.C);
        Assert.Equal((byte)2, address.D);
        Assert.Equal("192.168.1.2", address.ToString());
        Assert.Equal(address, Ipv4Address.FromIPAddress(address.ToIPAddress()));
        Assert.True(Ipv4Address.TryParse("10.0.0.9", out Ipv4Address parsed));
        Assert.False(Ipv4Address.TryParse("::1", out _));
        Assert.False(Ipv4Address.TryParse("not-an-ip", out _));
        Ipv4EndPoint endpoint = Ipv4EndPoint.Parse("127.0.0.1:45555");
        Assert.Equal((ushort)45555, endpoint.Port);
        Assert.Equal("127.0.0.1:45555", endpoint.ToString());
        Assert.Throws<FormatException>(() => Ipv4EndPoint.Parse("127.0.0.1"));
        Assert.Throws<FormatException>(() => Ipv4EndPoint.Parse("127.0.0.1:99999"));
    }

    private static FakeTcpParseError ParseError(ReadOnlySpan<byte> packet)
    {
        Assert.False(Ipv4Tcp.TryParse(packet, out _, out FakeTcpParseError error));
        return error;
    }

    private static byte[] Mutate(byte[] original, params Action<byte[]>[] mutations)
    {
        byte[] copy = (byte[])original.Clone();
        foreach (Action<byte[]> mutation in mutations)
            mutation(copy);
        return copy;
    }

    private static ushort ReferenceChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i++)
        {
            sum += (uint)data[i] << (8 * (1 - (i & 1)));
            sum = (sum & 0xFFFF) + (sum >> 16);
        }
        return (ushort)~sum;
    }
}

