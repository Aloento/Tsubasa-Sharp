using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class L3VpnWireTests
{
    [Fact]
    public void WireHelpers_RoundTripHelloAckAndReject()
    {
        IPAddress ipv4 = IPAddress.Parse("10.0.0.2");
        IPAddress ipv6 = IPAddress.Parse("fd00::2");
        byte[] helloPayload = L3VpnWire.EncodeHello(ipv4, ipv6, 1400);
        Assert.Equal(L3VpnWire.HelloPayloadBytes, helloPayload.Length);
        Assert.True(L3VpnWire.TryDecodeHello(helloPayload, out L3VpnHello hello, out string? error));
        Assert.Null(error);
        Assert.Equal(ipv4, hello.IPv4);
        Assert.Equal(ipv6, hello.IPv6);
        Assert.Equal(1400, hello.Mtu);

        byte[] noIpv6Hello = L3VpnWire.EncodeHello(ipv4, null, 576);
        Assert.True(L3VpnWire.TryDecodeHello(noIpv6Hello, out L3VpnHello v4Only, out _));
        Assert.Null(v4Only.IPv6);
        Assert.Equal(576, v4Only.Mtu);
        byte[] dirtyAbsentField = noIpv6Hello.ToArray();
        dirtyAbsentField[^1] = 1;
        Assert.False(L3VpnWire.TryDecodeHello(dirtyAbsentField, out _, out string? absentError));
        Assert.NotNull(absentError);

        byte[] ackPayload = L3VpnWire.EncodeHelloAck(ipv4, ipv6, 1232, 65575);
        Assert.Equal(L3VpnWire.HelloAckPayloadBytes, ackPayload.Length);
        Assert.True(L3VpnWire.TryDecodeHelloAck(ackPayload, out L3VpnHelloAck ack, out error));
        Assert.Null(error);
        Assert.Equal(ipv4, ack.IPv4);
        Assert.Equal(ipv6, ack.IPv6);
        Assert.Equal(1232, ack.Mtu);
        Assert.Equal(65575, ack.MaxPacketBytes);

        byte[] rejectPayload = L3VpnWire.EncodeReject(L3VpnRejectCode.AddressInUse, "address already active");
        Assert.True(L3VpnWire.TryDecodeReject(rejectPayload, out L3VpnRejectCode code, out string message, out error));
        Assert.Null(error);
        Assert.Equal(L3VpnRejectCode.AddressInUse, code);
        Assert.Equal("address already active", message);

        byte[] badUtf8 = new byte[L3VpnWire.RejectHeaderBytes + 1];
        badUtf8[0] = L3VpnProtocol.Version;
        badUtf8[1] = (byte)L3VpnRejectCode.ProtocolError;
        badUtf8[^1] = 0xFF;
        Assert.False(L3VpnWire.TryDecodeReject(badUtf8, out _, out _, out string? utf8Error));
        Assert.NotNull(utf8Error);
        badUtf8[^1] = (byte)'x';
        badUtf8[1] = 200;
        Assert.False(L3VpnWire.TryDecodeReject(badUtf8, out _, out _, out _));
    }

    [Fact]
    public void Cidr_ClearsHostBitsAndContainsOnlySameFamilyAddresses()
    {
        L3VpnCidr cidr = L3VpnCidr.Parse(" 203.0.113.99/24 ");
        Assert.Equal("203.0.113.0/24", cidr.ToString());
        Assert.Equal(AddressFamily.InterNetwork, cidr.AddressFamily);
        Assert.True(cidr.Contains(IPAddress.Parse("203.0.113.1")));
        Assert.True(cidr.Contains(IPAddress.Parse("203.0.113.255")));
        Assert.False(cidr.Contains(IPAddress.Parse("203.0.114.1")));
        Assert.False(cidr.Contains(IPAddress.Parse("2001:db8::1")));

        L3VpnCidr v6 = L3VpnCidr.Parse("2001:db8::ff/32");
        Assert.Equal("2001:db8::/32", v6.ToString());
        Assert.True(v6.Contains(IPAddress.Parse("2001:db8:ffff::1")));
        Assert.False(v6.Contains(IPAddress.Parse("2001:db9::1")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("10.0.0.1")]
    [InlineData("10.0.0.1/33")]
    [InlineData("10.0.0.1/-1")]
    [InlineData("10.0.0.1/24/1")]
    [InlineData("10.0.0.1/ 24")]
    [InlineData("10.0.0.1/%24")]
    [InlineData("fd00::1/129")]
    [InlineData("fe80::1%4/64")]
    [InlineData("not-an-address/24")]
    public void Cidr_RejectsMalformedInput(string? text)
    {
        Assert.False(L3VpnCidr.TryParse(text, out L3VpnCidr? cidr));
        Assert.Null(cidr);
    }
}

public sealed class L3VpnFramingTests
{
    [Fact]
    public async Task FrameReader_ReassemblesPartialReads_AndReturnsNullAtCleanEof()
    {
        var bytes = new MemoryStream();
        var writer = new L3VpnFrameWriter(bytes);
        byte[] hello = L3VpnWire.EncodeHello(L3VpnTestPackets.ClientV4, null, 1400);
        await writer.WriteAsync(L3VpnFrameType.Hello, hello);
        byte[] packet = Enumerable.Range(0, 1500).Select(i => (byte)(i * 31)).ToArray();
        await writer.WriteAsync(L3VpnFrameType.Packet, packet);

        var reader = new L3VpnFrameReader(new ChunkedReadStream(bytes.ToArray(), 1));
        L3VpnFrame? first = await reader.ReadAsync(65575);
        L3VpnFrame? second = await reader.ReadAsync(1500);
        L3VpnFrame? end = await reader.ReadAsync(1500);
        Assert.NotNull(first);
        Assert.Equal(L3VpnFrameType.Hello, first.Value.Type);
        Assert.Equal(hello, first.Value.Payload);
        Assert.NotNull(second);
        Assert.Equal(L3VpnFrameType.Packet, second.Value.Type);
        Assert.Equal(packet, second.Value.Payload);
        Assert.Null(end);
    }

    [Fact]
    public async Task FrameReader_RejectsOversizePacket_BeforeReadingItsPayload()
    {
        var bytes = new MemoryStream();
        await new L3VpnFrameWriter(bytes).WriteAsync(L3VpnFrameType.Packet, new byte[1501]);
        var reader = new L3VpnFrameReader(new ChunkedReadStream(bytes.ToArray(), 1));
        L3VpnProtocolException error = await Assert.ThrowsAsync<L3VpnProtocolException>(async () => await reader.ReadAsync(1500));
        Assert.Equal(L3VpnRejectCode.PacketTooLarge, error.Code);
        Assert.Equal(L3VpnProtocol.HeaderBytes + 1501, bytes.Length);
    }

    [Fact]
    public async Task FrameReader_TruncatedPayload_ThrowsProtocolError()
    {
        var bytes = new MemoryStream();
        await new L3VpnFrameWriter(bytes).WriteAsync(L3VpnFrameType.Packet, new byte[100]);
        byte[] truncated = bytes.ToArray()[..^5];
        var reader = new L3VpnFrameReader(new ChunkedReadStream(truncated, 7));
        L3VpnProtocolException error = await Assert.ThrowsAsync<L3VpnProtocolException>(async () => await reader.ReadAsync(1500));
        Assert.Equal(L3VpnRejectCode.ProtocolError, error.Code);
    }

    [Fact]
    public async Task FrameReader_RejectsUnknownMagicAndReservedHeaderBits()
    {
        var bytes = new MemoryStream();
        await new L3VpnFrameWriter(bytes).WriteAsync(L3VpnFrameType.Bye, ReadOnlyMemory<byte>.Empty);
        byte[] badMagic = bytes.ToArray();
        badMagic[0] ^= 0x01;
        var reader = new L3VpnFrameReader(new MemoryStream(badMagic));
        L3VpnProtocolException error = await Assert.ThrowsAsync<L3VpnProtocolException>(async () => await reader.ReadAsync(1500));
        Assert.Equal(L3VpnRejectCode.ProtocolError, error.Code);

        byte[] badReserved = bytes.ToArray();
        badReserved[7] = 1;
        reader = new L3VpnFrameReader(new MemoryStream(badReserved));
        error = await Assert.ThrowsAsync<L3VpnProtocolException>(async () => await reader.ReadAsync(1500));
        Assert.Equal(L3VpnRejectCode.ProtocolError, error.Code);

        byte[] badType = bytes.ToArray();
        badType[5] = 99;
        reader = new L3VpnFrameReader(new MemoryStream(badType));
        error = await Assert.ThrowsAsync<L3VpnProtocolException>(async () => await reader.ReadAsync(1500));
        Assert.Equal(L3VpnRejectCode.ProtocolError, error.Code);

        byte[] badVersion = bytes.ToArray();
        badVersion[4] = 2;
        reader = new L3VpnFrameReader(new MemoryStream(badVersion));
        error = await Assert.ThrowsAsync<L3VpnProtocolException>(async () => await reader.ReadAsync(1500));
        Assert.Equal(L3VpnRejectCode.UnsupportedVersion, error.Code);
    }

    [Fact]
    public async Task FrameWriter_EnforcesPayloadBounds()
    {
        var writer = new L3VpnFrameWriter(new MemoryStream());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await writer.WriteAsync(L3VpnFrameType.Hello, new byte[L3VpnProtocol.MaxControlPayload + 1]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await writer.WriteAsync(L3VpnFrameType.Packet, ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await writer.WriteAsync(L3VpnFrameType.Packet, new byte[L3VpnProtocol.MaxPacketBytes + 1]));
        await writer.WriteAsync(L3VpnFrameType.Packet, new byte[L3VpnProtocol.MaxPacketBytes]);
    }

    [Fact]
    public void Protocol_HeaderIsTwelveBytes_WithBigEndianPayloadLength()
    {
        byte[] frame = new byte[L3VpnProtocol.HeaderBytes];
        Encoding.ASCII.GetBytes("TSLV").CopyTo(frame, 0);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), 123);
        Assert.Equal(12, L3VpnProtocol.HeaderBytes);
        Assert.Equal((uint)123, BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(8)));
        Assert.Equal("TSLV", Encoding.ASCII.GetString(frame, 0, 4));
    }
}
