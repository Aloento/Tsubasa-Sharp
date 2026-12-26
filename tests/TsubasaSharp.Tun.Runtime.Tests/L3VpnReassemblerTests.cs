using System.Buffers.Binary;
using System.Text;
using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class L3VpnReassemblerTests
{
    private static byte[] UdpDatagram(int sourcePort, int destinationPort, byte[] payload)
    {
        byte[] datagram = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(datagram, (ushort)sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), (ushort)destinationPort);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(4), (ushort)datagram.Length);
        payload.CopyTo(datagram, 8);
        return datagram;
    }

    private static L3VpnPacket Parse(byte[] packet)
    {
        Assert.True(L3VpnPacketCodec.TryParse(packet, out L3VpnPacket parsed, out string? error), error);
        return parsed;
    }

    [Fact]
    public void Ipv4Fragments_AreReassembled_AndUnfragmentedPacketsPassThrough()
    {
        byte[] datagram = UdpDatagram(41000, 5000, Encoding.ASCII.GetBytes("fragmented-ipv4-payload"));
        byte[] first = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x1111, 0, true, datagram.AsSpan(0, 16));
        byte[] second = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x1111, 16, false, datagram.AsSpan(16));
        var reassembler = new L3VpnReassembler();

        L3VpnReassemblyResult pending = reassembler.Process(first, Parse(first));
        Assert.Equal(L3VpnReassemblyStatus.Pending, pending.Status);
        Assert.Null(pending.Packet);
        Assert.Equal(1, reassembler.GetSnapshot().PendingDatagrams);

        L3VpnReassemblyResult completed = reassembler.Process(second, Parse(second));
        Assert.Equal(L3VpnReassemblyStatus.Completed, completed.Status);
        Assert.NotNull(completed.Packet);
        L3VpnPacket parsed = Parse(completed.Packet!);
        Assert.False(parsed.IsFragmented);
        Assert.Equal((byte)17, parsed.Protocol);
        Assert.Equal(20 + datagram.Length, parsed.TotalLength);
        Assert.Equal(L3VpnTunPackets.ClientV4, parsed.Source);
        Assert.Equal(L3VpnTunPackets.GatewayV4, parsed.Destination);
        Assert.True(completed.Packet!.AsSpan(parsed.TransportOffset).SequenceEqual(datagram));
        L3VpnReassemblySnapshot snapshot = reassembler.GetSnapshot();
        Assert.Equal(0, snapshot.PendingDatagrams);
        Assert.Equal(1, snapshot.CompletedDatagrams);

        byte[] whole = L3VpnTunPackets.RawIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, datagram);
        L3VpnReassemblyResult passThrough = reassembler.Process(whole, Parse(whole));
        Assert.Equal(L3VpnReassemblyStatus.NotFragmented, passThrough.Status);
        Assert.Null(passThrough.Packet);
        Assert.Equal(1, reassembler.GetSnapshot().CompletedDatagrams);
    }

    [Fact]
    public void Ipv6Fragments_AreReassembled_AndFragmentHeaderIsRemoved()
    {
        byte[] datagram = UdpDatagram(41000, 5000, Encoding.ASCII.GetBytes("fragmented-ipv6-payload"));
        byte[] first = L3VpnTunPackets.FragmentIpv6(L3VpnTunPackets.ClientV6, L3VpnTunPackets.GatewayV6, 17, 0x12345678, 0, true, datagram.AsSpan(0, 16));
        byte[] second = L3VpnTunPackets.FragmentIpv6(L3VpnTunPackets.ClientV6, L3VpnTunPackets.GatewayV6, 17, 0x12345678, 16, false, datagram.AsSpan(16));
        var reassembler = new L3VpnReassembler();

        L3VpnPacket firstParsed = Parse(first);
        Assert.True(firstParsed.IsFragmented);
        Assert.Equal(L3VpnReassemblyStatus.Pending, reassembler.Process(first, firstParsed).Status);

        L3VpnReassemblyResult completed = reassembler.Process(second, Parse(second));
        Assert.Equal(L3VpnReassemblyStatus.Completed, completed.Status);
        Assert.NotNull(completed.Packet);
        L3VpnPacket parsed = Parse(completed.Packet!);
        Assert.False(parsed.IsFragmented);
        Assert.Equal((byte)17, parsed.Protocol);
        Assert.Equal(40, parsed.TransportOffset);
        Assert.Equal(40 + datagram.Length, parsed.TotalLength);
        Assert.True(completed.Packet!.AsSpan(40).SequenceEqual(datagram));
        Assert.Equal(1, reassembler.GetSnapshot().CompletedDatagrams);
    }

    [Fact]
    public void OverlappingFragments_DropTheWholeDatagram()
    {
        byte[] datagram = UdpDatagram(1, 2, new byte[32]);
        byte[] first = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x2222, 0, true, datagram.AsSpan(0, 16));
        byte[] overlap = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x2222, 8, false, new byte[24]);
        var reassembler = new L3VpnReassembler();

        Assert.Equal(L3VpnReassemblyStatus.Pending, reassembler.Process(first, Parse(first)).Status);
        Assert.Equal(L3VpnReassemblyStatus.Dropped, reassembler.Process(overlap, Parse(overlap)).Status);
        L3VpnReassemblySnapshot snapshot = reassembler.GetSnapshot();
        Assert.Equal(0, snapshot.PendingDatagrams);
        Assert.Equal(1, snapshot.DuplicateOverlapDrops);
        Assert.Equal(1, snapshot.DroppedDatagrams);
        Assert.Equal(0, snapshot.CompletedDatagrams);
    }

    [Fact]
    public void ExpiredAssemblies_AreEvictedOnTheNextFragment()
    {
        var time = new ManualTimeProvider();
        var reassembler = new L3VpnReassembler(lifetime: TimeSpan.FromSeconds(30), time: time);
        byte[] first = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x3333, 0, true, new byte[16]);
        Assert.Equal(L3VpnReassemblyStatus.Pending, reassembler.Process(first, Parse(first)).Status);
        time.Advance(TimeSpan.FromSeconds(31));

        byte[] unrelated = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x4444, 0, true, new byte[16]);
        Assert.Equal(L3VpnReassemblyStatus.Pending, reassembler.Process(unrelated, Parse(unrelated)).Status);
        L3VpnReassemblySnapshot snapshot = reassembler.GetSnapshot();
        Assert.Equal(1, snapshot.PendingDatagrams);
        Assert.Equal(1, snapshot.ExpiredDatagrams);
        Assert.Equal(1, snapshot.DroppedDatagrams);

        // The expired datagram cannot be completed by its late second fragment.
        byte[] late = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x3333, 16, false, new byte[16]);
        Assert.Equal(L3VpnReassemblyStatus.Pending, reassembler.Process(late, Parse(late)).Status);
        Assert.Equal(0, reassembler.GetSnapshot().CompletedDatagrams);
    }

    [Fact]
    public void DatagramAndFragmentBudgets_AreBounded()
    {
        byte[] first = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x5555, 0, true, new byte[16]);
        byte[] second = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x6666, 0, true, new byte[16]);
        var limitedDatagrams = new L3VpnReassembler(maxDatagrams: 1);
        Assert.Equal(L3VpnReassemblyStatus.Pending, limitedDatagrams.Process(first, Parse(first)).Status);
        Assert.Equal(L3VpnReassemblyStatus.Dropped, limitedDatagrams.Process(second, Parse(second)).Status);
        Assert.Equal(1, limitedDatagrams.GetSnapshot().PendingDatagrams);
        Assert.Equal(1, limitedDatagrams.GetSnapshot().DroppedDatagrams);

        byte[] continuation = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x5555, 16, false, new byte[16]);
        var limitedFragments = new L3VpnReassembler(maxFragmentsPerDatagram: 1);
        Assert.Equal(L3VpnReassemblyStatus.Pending, limitedFragments.Process(first, Parse(first)).Status);
        Assert.Equal(L3VpnReassemblyStatus.Dropped, limitedFragments.Process(continuation, Parse(continuation)).Status);
        Assert.Equal(0, limitedFragments.GetSnapshot().PendingDatagrams);
        Assert.Equal(0, limitedFragments.GetSnapshot().CompletedDatagrams);
    }

    [Fact]
    public void ReassembledDatagramExceedingThePacketLimit_IsDropped()
    {
        int limit = L3VpnProtocol.MinPacketBytes + 64;
        byte[] datagram = UdpDatagram(41000, 5000, new byte[limit - 24]);
        byte[] first = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x7777, 0, true, datagram.AsSpan(0, 32));
        byte[] second = L3VpnTunPackets.FragmentIpv4(L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 17, 0x7777, 32, false, datagram.AsSpan(32));
        var reassembler = new L3VpnReassembler(maxPacketBytes: limit);
        Assert.Equal(L3VpnReassemblyStatus.Pending, reassembler.Process(first, Parse(first)).Status);
        Assert.Equal(L3VpnReassemblyStatus.Dropped, reassembler.Process(second, Parse(second)).Status);
        Assert.Equal(0, reassembler.GetSnapshot().PendingDatagrams);
        Assert.Equal(1, reassembler.GetSnapshot().DroppedDatagrams);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
