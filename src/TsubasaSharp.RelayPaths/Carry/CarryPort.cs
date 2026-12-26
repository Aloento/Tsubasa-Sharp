using System.Buffers.Binary;

namespace TsubasaSharp.RelayPaths;

/// <summary>One carried wire datagram: an inner session's bytes and their channel.</summary>
public sealed class CarriedPacket
{
    public CarriedPacket(ushort channel, ReadOnlySpan<byte> payload, bool bare)
    {
        if (channel == 0) throw new ArgumentOutOfRangeException(nameof(channel), "Channel zero is not allocated.");
        Channel = channel;
        Payload = payload.ToArray();
        Bare = bare;
    }

    public ushort Channel { get; }
    public byte[] Payload { get; }
    /// <summary>True when this was sent as a bare, classed packet; the chain carries the channel beside it.</summary>
    public bool Bare { get; }

    /// <summary>The datagram form: two-byte channel prefix followed by the inner payload.</summary>
    public byte[] ToDatagram() => CarryCodec.PrependChannel(Channel, Payload);
}

public static class CarryCodec
{
    public static byte[] PrependChannel(ushort channel, ReadOnlySpan<byte> payload)
    {
        if (channel == 0) throw new ArgumentOutOfRangeException(nameof(channel), "Channel zero is not allocated.");
        byte[] datagram = new byte[RelayWireConstants.CarriedChannelPrefixLength + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(0, 2), channel);
        payload.CopyTo(datagram.AsSpan(2));
        return datagram;
    }

    public static bool TryReadChannel(ReadOnlySpan<byte> datagram, out ushort channel, out byte[] payload)
    {
        if (datagram.Length < RelayWireConstants.CarriedChannelPrefixLength)
        {
            channel = 0;
            payload = [];
            return false;
        }

        channel = BinaryPrimitives.ReadUInt16BigEndian(datagram[..2]);
        if (channel == 0)
        {
            payload = [];
            return false;
        }

        payload = datagram[2..].ToArray();
        return true;
    }
}

/// <summary>One dialled channel of a carried-session port. It owns its bounded inbound queue.</summary>
public sealed class CarryChannel
{
    private readonly CarryPort _port;
    private readonly Queue<byte[]> _incoming = new();
    private bool _closed;

    internal CarryChannel(CarryPort port, ushort channel)
    {
        _port = port;
        Channel = channel;
    }

    public ushort Channel { get; }
    public bool IsClosed => _closed;
    public int PendingInbound => _incoming.Count;

    /// <summary>Queues one packet towards the chain. False after close; a full queue sheds but returns true.</summary>
    public bool Send(ReadOnlySpan<byte> payload, bool bare = false) => _port.Send(this, payload, bare);

    public bool TryRead(out byte[] payload)
    {
        if (_closed || _incoming.Count == 0)
        {
            payload = [];
            return false;
        }

        payload = _incoming.Dequeue();
        return true;
    }

    public void Close() => _port.CloseChannel(this);

    internal bool EnqueueInbound(ReadOnlySpan<byte> payload)
    {
        if (_closed || _incoming.Count >= CarryPort.QueueCapacity) return false;
        _incoming.Enqueue(payload.ToArray());
        return true;
    }

    internal void MarkClosed()
    {
        _closed = true;
        _incoming.Clear();
    }
}

/// <summary>
/// Pure state behind a latest CarryPort: allocates channels in incrementing order, queues
/// outbound classed packets up to 1024, and demultiplexes incoming datagrams by their two-
/// byte channel prefix. Channels are owned by this port; zero and unknown channels are dropped.
/// </summary>
public sealed class CarryPort : IDisposable
{
    public const int QueueCapacity = 1024;

    private readonly Dictionary<ushort, CarryChannel> _channels = new();
    private readonly Queue<CarriedPacket> _outbound = new();
    private ushort _last;
    private bool _closed;

    public int OpenChannels => _channels.Count;
    public int PendingOutbound => _outbound.Count;
    public int DroppedOutbound { get; private set; }
    public int DroppedInbound { get; private set; }
    public ulong BareReceived { get; private set; }
    public bool IsClosed => _closed;

    public CarryChannel OpenChannel()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        for (int attempt = 0; attempt < (1 << 16); attempt++)
        {
            _last = unchecked((ushort)(_last + 1));
            if (_last != 0 && !_channels.ContainsKey(_last))
            {
                var channel = new CarryChannel(this, _last);
                _channels.Add(_last, channel);
                return channel;
            }
        }

        throw new InvalidOperationException("Every carried channel is in use.");
    }

    public bool CloseChannel(CarryChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.IsClosed || !_channels.TryGetValue(channel.Channel, out CarryChannel? current) || !ReferenceEquals(current, channel))
        {
            return false;
        }

        _channels.Remove(channel.Channel);
        channel.MarkClosed();
        return true;
    }

    public bool Send(CarryChannel channel, ReadOnlySpan<byte> payload, bool bare)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_closed || channel.IsClosed || !_channels.TryGetValue(channel.Channel, out CarryChannel? current) || !ReferenceEquals(current, channel))
        {
            return false;
        }

        if (_outbound.Count >= QueueCapacity)
        {
            DroppedOutbound++;
            return true;
        }

        _outbound.Enqueue(new CarriedPacket(channel.Channel, payload, bare));
        return true;
    }

    public bool TryDequeueOutbound(out CarriedPacket? packet)
    {
        if (_outbound.Count == 0)
        {
            packet = null;
            return false;
        }

        packet = _outbound.Dequeue();
        return true;
    }

    /// <summary>Reads the datagram form of the next outbound packet, including for a bare packet.</summary>
    public bool TryReadPacket(out byte[] datagram)
    {
        if (!TryDequeueOutbound(out CarriedPacket? packet))
        {
            datagram = [];
            return false;
        }

        datagram = packet!.ToDatagram();
        return true;
    }

    /// <summary>Takes a datagram from the chain. Short packets and unknown or zero channels are dropped.</summary>
    public void WritePacket(ReadOnlySpan<byte> datagram)
    {
        if (!CarryCodec.TryReadChannel(datagram, out ushort channel, out byte[] payload))
        {
            DroppedInbound++;
            return;
        }

        Deliver(channel, payload);
    }

    /// <summary>Takes a packet that arrived bare (its channel was sideband); channel zero, overflow, and unknown drop.</summary>
    public void DeliverBare(uint channel, ReadOnlySpan<byte> payload)
    {
        BareReceived++;
        if (channel == 0 || channel > ushort.MaxValue)
        {
            DroppedInbound++;
            return;
        }

        Deliver((ushort)channel, payload);
    }

    private void Deliver(ushort channel, ReadOnlySpan<byte> payload)
    {
        if (!_channels.TryGetValue(channel, out CarryChannel? target))
        {
            DroppedInbound++;
            return;
        }

        if (!target.EnqueueInbound(payload)) DroppedInbound++;
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        foreach (CarryChannel channel in _channels.Values) channel.MarkClosed();
        _channels.Clear();
        DroppedOutbound += _outbound.Count;
        _outbound.Clear();
    }

    public void Dispose() => Close();
}