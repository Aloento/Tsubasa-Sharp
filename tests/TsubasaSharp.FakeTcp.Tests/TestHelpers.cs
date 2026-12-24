using System.Buffers.Binary;
using System.Text;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

internal static class TestHelpers
{
    public static readonly Ipv4Address ClientIp = Ipv4Address.Parse("10.0.0.1");
    public static readonly Ipv4Address ServerIp = Ipv4Address.Parse("10.0.0.2");

    public static byte[] Hex(string text) => Convert.FromHexString(text);
    public static string ToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
    public static string ToHex(byte[]? bytes) => bytes is null ? string.Empty : ToHex(bytes.AsSpan());

    public static (Endpoint Client, Endpoint Server) NewPair(uint clientIsn = 1000, uint serverIsn = 5000)
    {
        Endpoint client = new(ClientIp, 40000, ServerIp, 443, clientIsn, isServer: false);
        Endpoint server = new(ServerIp, 443, ClientIp, 40000, serverIsn, isServer: true);
        return (client, server);
    }

    public static void Handshake(Endpoint client, Endpoint server)
    {
        byte[]? syn = client.Open();
        Assert.NotNull(syn);
        EndpointResult synAck = server.OnPacket(syn);
        Assert.NotNull(synAck.Reply);
        EndpointResult ack = client.OnPacket(synAck.Reply);
        Assert.NotNull(ack.Reply);
        EndpointResult done = server.OnPacket(ack.Reply);
        Assert.Null(done.Reply);
        Assert.Null(done.Payload);
        Assert.True(client.Established);
        Assert.True(server.Established);
    }

    public static byte[] BuildPacket(
        TcpFlags flags,
        uint seq,
        uint ack,
        ReadOnlySpan<byte> payload = default,
        ReadOnlySpan<byte> options = default,
        ushort window = 0,
        ushort id = 0,
        byte ttl = 64,
        ushort srcPort = 40000,
        ushort dstPort = 443,
        bool fromClient = true,
        Ipv4Address? source = null,
        Ipv4Address? destination = null)
    {
        Ipv4Address src = source ?? (fromClient ? ClientIp : ServerIp);
        Ipv4Address dst = destination ?? (fromClient ? ServerIp : ClientIp);
        TcpPacketSpec spec = new()
        {
            SourceAddress = src,
            DestinationAddress = dst,
            SourcePort = srcPort,
            DestinationPort = dstPort,
            SequenceNumber = seq,
            AcknowledgmentNumber = ack,
            Flags = flags,
            Window = window,
            Identification = id,
            TimeToLive = ttl,
            Options = options,
            Payload = payload,
        };
        return Ipv4Tcp.Build(spec);
    }

    public static byte[] Seal(Endpoint endpoint, string text)
    {
        byte[]? packet = endpoint.Seal(Encoding.UTF8.GetBytes(text));
        Assert.NotNull(packet);
        return packet;
    }

    public static ushort WindowOf(Endpoint sender)
    {
        byte[]? packet = sender.Seal(new byte[] { 0x78 });
        Assert.NotNull(packet);
        Assert.True(Ipv4Tcp.TryParse(packet, out ParsedTcpPacket segment, out FakeTcpParseError error), error.ToString());
        return segment.Window;
    }

    public static string StateName(FakeTcpState state) => state switch
    {
        FakeTcpState.Init => "init",
        FakeTcpState.SynSent => "synSent",
        FakeTcpState.SynRcvd => "synRcvd",
        FakeTcpState.Established => "estab",
        FakeTcpState.Closed => "closed",
        _ => "unknown",
    };

    public static byte[] WithIpv4Options(ReadOnlySpan<byte> original)
    {
        // Insert four NOPs at the end of the fixed header, then fix IHL, total length and IP checksum.
        int newLength = original.Length + 4;
        byte[] packet = new byte[newLength];
        original[..20].CopyTo(packet);
        packet[0] = 0x46;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)newLength);
        packet[20] = 1;
        packet[21] = 1;
        packet[22] = 1;
        packet[23] = 1;
        original[20..].CopyTo(packet.AsSpan(24));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), 0);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), Ipv4Tcp.InternetChecksum(packet.AsSpan(0, 24)));
        return packet;
    }

    public static byte[] UdpDatagram(ushort srcPort, ushort dstPort, ReadOnlySpan<byte> payload)
    {
        byte[] datagram = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(0), srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), dstPort);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(4), (ushort)datagram.Length);
        payload.CopyTo(datagram.AsSpan(8));
        return datagram;
    }

    public static byte[] Pattern(int length, int seed = 0)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = unchecked((byte)(i * 37 + seed * 53 + 11));
        return data;
    }
}

