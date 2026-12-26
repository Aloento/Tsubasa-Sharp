using Xunit;

namespace TsubasaSharp.RelayPaths.Tests;

public sealed class CarryTests
{
    [Fact]
    public void OpenChannelAllocatesIncrementingNonZeroAndWrapsReusingClosedNumbers()
    {
        using var port = new CarryPort();
        CarryChannel first = port.OpenChannel();
        CarryChannel second = port.OpenChannel();
        Assert.Equal(1, first.Channel);
        Assert.Equal(2, second.Channel);
        Assert.Equal(2, port.OpenChannels);
        Assert.True(port.CloseChannel(first));
        Assert.False(port.CloseChannel(first));
        Assert.True(first.IsClosed);
        Assert.Equal(1, port.OpenChannels);
        CarryChannel third = port.OpenChannel();
        Assert.Equal(3, third.Channel);
        Assert.False(first.Send([0x01]));
        second.Close();
        third.Close();
        for (int expected = 4; expected <= ushort.MaxValue; expected++)
        {
            CarryChannel channel = port.OpenChannel();
            Assert.Equal(expected, channel.Channel);
            channel.Close();
        }

        Assert.Equal(1, port.OpenChannel().Channel); // zero is skipped after uint16 wrap
    }

    [Fact]
    public void DatagramPrefixRoutesBetweenChannelsAndDropUnknownZeroOrShort()
    {
        using var port = new CarryPort();
        CarryChannel first = port.OpenChannel();
        CarryChannel second = port.OpenChannel();
        Assert.True(first.Send([0x01, 0x02, 0x03]));
        Assert.True(port.TryDequeueOutbound(out CarriedPacket? packet));
        Assert.NotNull(packet);
        Assert.Equal(1, packet!.Channel);
        Assert.False(packet.Bare);
        Assert.Equal([0x01, 0x02, 0x03], packet.Payload);
        byte[] datagram = packet.ToDatagram();
        Assert.Equal([0x00, 0x01, 0x01, 0x02, 0x03], datagram);
        Assert.False(port.TryDequeueOutbound(out _));

        port.WritePacket(datagram);
        Assert.True(first.TryRead(out byte[] received));
        Assert.Equal([0x01, 0x02, 0x03], received);
        Assert.False(first.TryRead(out _));
        Assert.False(second.TryRead(out _));
        port.WritePacket([0x00, 0x02, 0xAA]);
        Assert.True(second.TryRead(out received));
        Assert.Equal([0xAA], received);

        port.WritePacket([0x00, 0x01, 0xAA]); // a two-byte channel prefix and one byte of data
        Assert.True(first.TryRead(out received));
        Assert.Equal([0xAA], received);
        port.WritePacket([0x00]);
        port.WritePacket([0x00, 0x00, 0xAA]);
        port.WritePacket([0x00, 0x09, 0xAA]);
        Assert.Equal(3, port.DroppedInbound);
        Assert.False(first.TryRead(out _));
        Assert.False(second.TryRead(out _));
        Assert.Equal(2, port.OpenChannels);
    }

    [Fact]
    public void TryReadPacketUsesDatagramFormForBareAndNonBarePackets()
    {
        using var port = new CarryPort();
        CarryChannel channel = port.OpenChannel();
        Assert.True(channel.Send([0x10], bare: true));
        Assert.True(port.TryReadPacket(out byte[] datagram));
        Assert.Equal([0x00, 0x01, 0x10], datagram);
        Assert.False(channel.TryRead(out _)); // not delivered until routed in
        port.WritePacket(datagram);
        Assert.True(channel.TryRead(out byte[] received));
        Assert.Equal([0x10], received);
        Assert.False(port.TryReadPacket(out _));
    }

    [Fact]
    public void BareDeliveryUsesSidebandChannelAndDropsZeroOverflowAndUnknown()
    {
        using var port = new CarryPort();
        CarryChannel channel = port.OpenChannel();
        Assert.True(channel.Send([0xAB, 0xCD], bare: true));
        Assert.True(port.TryDequeueOutbound(out CarriedPacket? packet));
        Assert.True(packet!.Bare);
        Assert.Equal(1, packet.Channel);
        Assert.Equal([0xAB, 0xCD], packet.Payload);

        port.DeliverBare(1, [0x01, 0x02]);
        Assert.True(channel.TryRead(out byte[] received));
        Assert.Equal([0x01, 0x02], received);
        port.DeliverBare(2, [0x03]);
        port.DeliverBare(0, [0x04]);
        port.DeliverBare(0x10000, [0x05]);
        Assert.Equal(3, port.DroppedInbound);
        Assert.Equal(4UL, port.BareReceived);
        Assert.False(channel.TryRead(out _));
    }

    [Fact]
    public void OutboundQueueShedsBeyond1024ButStillReportsSent()
    {
        using var port = new CarryPort();
        CarryChannel channel = port.OpenChannel();
        for (int i = 0; i < CarryPort.QueueCapacity; i++) Assert.True(channel.Send([(byte)i]));
        Assert.Equal(CarryPort.QueueCapacity, port.PendingOutbound);
        Assert.True(channel.Send([0xFF])); // shed like a full socket buffer, not a closed write
        Assert.Equal(CarryPort.QueueCapacity, port.PendingOutbound);
        Assert.Equal(1, port.DroppedOutbound);
        for (int i = 0; i < CarryPort.QueueCapacity; i++)
        {
            Assert.True(port.TryDequeueOutbound(out CarriedPacket? packet));
            Assert.Equal([(byte)i], packet!.Payload);
        }

        Assert.False(port.TryDequeueOutbound(out _));
    }

    [Fact]
    public void InboundQueuesAreBoundedPerChannelAndCloseDropsThem()
    {
        using var port = new CarryPort();
        CarryChannel channel = port.OpenChannel();
        byte[] datagram = CarryCodec.PrependChannel(1, [0xAA]);
        for (int i = 0; i < CarryPort.QueueCapacity; i++) port.WritePacket(datagram);
        Assert.Equal(CarryPort.QueueCapacity, channel.PendingInbound);
        port.WritePacket(datagram);
        Assert.Equal(CarryPort.QueueCapacity, channel.PendingInbound);
        Assert.Equal(1, port.DroppedInbound);
        Assert.True(channel.TryRead(out byte[] received));
        Assert.Equal([0xAA], received);
        Assert.Equal(CarryPort.QueueCapacity - 1, channel.PendingInbound);
        Assert.True(port.CloseChannel(channel));
        Assert.False(channel.TryRead(out _));
        Assert.Equal(0, channel.PendingInbound);
        Assert.Equal(0, port.OpenChannels);
    }

    [Fact]
    public void ClosingPortClosesChannelsRejectsWritesAndShedsPendingOutbound()
    {
        var port = new CarryPort();
        CarryChannel channel = port.OpenChannel();
        Assert.True(channel.Send([0x01]));
        port.Close();
        Assert.True(port.IsClosed);
        Assert.True(channel.IsClosed);
        Assert.Equal(0, port.PendingOutbound);
        Assert.Equal(1, port.DroppedOutbound);
        Assert.False(channel.Send([0x02]));
        Assert.False(port.TryReadPacket(out _));
        Assert.Throws<ObjectDisposedException>(() => port.OpenChannel());
        port.WritePacket([0x00, 0x01, 0x01]);
        Assert.Equal(1, port.DroppedInbound);
        port.Close();
        port.Dispose();
        Assert.Equal(0, port.OpenChannels);
    }

    [Fact]
    public void CarryCodecRejectsZeroChannelAndShortDatagram()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CarryCodec.PrependChannel(0, [1]));
        Assert.False(CarryCodec.TryReadChannel([0x01], out _, out _));
        Assert.False(CarryCodec.TryReadChannel([0x00, 0x00, 0x01], out _, out _));
        Assert.True(CarryCodec.TryReadChannel([0xFF, 0xFF], out ushort channel, out byte[] payload));
        Assert.Equal(65535, channel);
        Assert.Empty(payload);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CarriedPacket(0, [1], false));
    }
}