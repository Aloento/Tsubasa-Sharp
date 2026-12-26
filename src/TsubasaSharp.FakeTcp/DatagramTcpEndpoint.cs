namespace TsubasaSharp.FakeTcp;

/// <summary>States of the upstream-equivalent unreliable fake-TCP datagram flow.</summary>
public enum DatagramTcpState
{
    Init = 0,
    SynSent = 1,
    SynRcvd = 2,
    Established = 3,
    Closed = 4,
}

/// <summary>
/// Portable fake-TCP datagram state machine with upstream semantics (pinned upstream
/// internal/faketcp Endpoint): a real SYN / SYN-ACK / ACK handshake so stateful middleboxes
/// track the flow, then one PSH+ACK segment per datagram with plausible advancing
/// sequence/acknowledgement numbers, window, options and IPv4 identification/TTL.
/// There is no TCP reliability: data is never retransmitted, never buffered for
/// reassembly or ordering, and acknowledged sequence numbers only mirror the highest
/// byte seen. Out-of-order and duplicate payload segments are delivered as they arrive.
/// </summary>
/// <remarks>
/// All public members are thread-safe. Time is supplied by the caller: Open retransmits
/// the SYN only while the dialer is in SynSent; no timer or tick is needed for data.
/// </remarks>
public sealed class DatagramTcpEndpoint
{
    private const ushort SynWindow = 64240;

    private const byte DialerTtl = 128;
    private const byte DialerScale = 8;
    private const uint DialerWindow = 262656;
    private const uint DialerMost = 65535u << 8;

    private const byte ListenerTtl = 64;
    private const byte ListenerScale = 7;
    private const uint ListenerWindow = 64128;
    private const uint ListenerMost = 3u << 20;

    private static readonly byte[] ClientSynOptions = { 2, 4, 5, 0xB4, 1, 3, 3, DialerScale, 1, 1, 4, 2 };
    private static readonly byte[] ServerOptionsMssOnly = { 2, 4, 5, 0xB4 };
    private static readonly byte[] ServerOptionsMssSack = { 2, 4, 5, 0xB4, 1, 1, 4, 2 };
    private static readonly byte[] ServerOptionsMssScale = { 2, 4, 5, 0xB4, 1, 3, 3, ListenerScale };
    private static readonly byte[] ServerOptionsMssSackScale = { 2, 4, 5, 0xB4, 1, 1, 4, 2, 1, 3, 3, ListenerScale };

    private readonly object _gate = new();
    private readonly Ipv4Address _localAddress;
    private readonly Ipv4Address _remoteAddress;
    private readonly ushort _localPort;
    private readonly ushort _remotePort;
    private readonly bool _isServer;
    private readonly uint _initialSequenceNumber;

    private DatagramTcpState _state;
    private uint _sendSequence;
    private uint _receiveSequence;
    private Offer _peerOffer;
    private uint _window;
    private uint _unread;
    private uint _tuned;
    private ushort _ipId;
    private bool _closedByReset;
    private bool _closedByFin;

    /// <summary>Creates the state for one IPv4/TCP flow. A dialer sends its first SYN with <see cref="Open"/>.</summary>
    public DatagramTcpEndpoint(
        Ipv4Address localAddress,
        ushort localPort,
        Ipv4Address remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        bool isServer)
    {
        if (localPort == 0)
            throw new ArgumentOutOfRangeException(nameof(localPort), "the local TCP port must be non-zero");
        if (remotePort == 0)
            throw new ArgumentOutOfRangeException(nameof(remotePort), "the remote TCP port must be non-zero");
        _localAddress = localAddress;
        _localPort = localPort;
        _remoteAddress = remoteAddress;
        _remotePort = remotePort;
        _isServer = isServer;
        _initialSequenceNumber = initialSequenceNumber;
        _sendSequence = initialSequenceNumber;
        _state = DatagramTcpState.Init;
        _peerOffer = new Offer { Scale = -1 };
        _ipId = unchecked((ushort)((initialSequenceNumber >> 16) ^ initialSequenceNumber));
    }

    public Ipv4EndPoint LocalEndPoint => new(_localAddress, _localPort);
    public Ipv4EndPoint RemoteEndPoint => new(_remoteAddress, _remotePort);
    public bool IsServer => _isServer;
    public uint InitialSequenceNumber => _initialSequenceNumber;

    public DatagramTcpState State
    {
        get
        {
            lock (_gate)
                return _state;
        }
    }

    public bool Established
    {
        get
        {
            lock (_gate)
                return _state == DatagramTcpState.Established;
        }
    }

    /// <summary>True when an accepted RST closed this flow (upstream RFC 5961-style rules).</summary>
    public bool ClosedByReset
    {
        get
        {
            lock (_gate)
                return _closedByReset;
        }
    }

    /// <summary>True when a peer FIN closed this flow (upstream never sends FIN; a FIN is treated as an orderly peer close).</summary>
    public bool ClosedByFin
    {
        get
        {
            lock (_gate)
                return _closedByFin;
        }
    }

    /// <summary>The next sequence number this end will emit.</summary>
    public uint SendSequence
    {
        get
        {
            lock (_gate)
                return _sendSequence;
        }
    }

    /// <summary>The acknowledgement value this end advertises: the highest peer byte end seen.</summary>
    public uint ReceiveSequence
    {
        get
        {
            lock (_gate)
                return _receiveSequence;
        }
    }

    /// <summary>
    /// The dialer's SYN packet. While not yet established this may be called again to
    /// retransmit the SYN (the server never returns a packet); after Established or
    /// Closed it returns null. Calls do not change any state beyond SynSent.
    /// </summary>
    public byte[]? Open()
    {
        lock (_gate)
        {
            if (_isServer || _state is DatagramTcpState.Established or DatagramTcpState.Closed)
                return null;
            _state = DatagramTcpState.SynSent;
            _sendSequence = _initialSequenceNumber;
            return BuildSegment(TcpFlags.Syn, ReadOnlySpan<byte>.Empty);
        }
    }

    /// <summary>
    /// Wraps one datagram as one PSH+ACK segment and advances the send sequence by its
    /// length. Returns false (packet null) until the handshake is established or after
    /// close. No data is buffered, acknowledged, retransmitted or window-limited.
    /// </summary>
    public bool TrySend(ReadOnlySpan<byte> datagram, out byte[]? packet)
    {
        ValidateDatagram(datagram);
        lock (_gate)
        {
            if (_state != DatagramTcpState.Established)
            {
                packet = null;
                return false;
            }
            packet = new byte[Ipv4Tcp.HeaderOverhead + datagram.Length];
            BuildDataSegment(datagram, packet, out _);
            _sendSequence = unchecked(_sendSequence + (uint)datagram.Length);
            return true;
        }
    }

    /// <summary>
    /// Allocation-free form of <see cref="TrySend(ReadOnlySpan{byte}, out byte[])"/>: builds
    /// the segment into <paramref name="destination"/> and advances the send sequence.
    /// Throws <see cref="ArgumentException"/> when the destination is too small.
    /// </summary>
    public bool TrySend(ReadOnlySpan<byte> datagram, Span<byte> destination, out int written)
    {
        ValidateDatagram(datagram);
        if (destination.Length < Ipv4Tcp.HeaderOverhead + datagram.Length)
            throw new ArgumentException($"destination must hold at least {Ipv4Tcp.HeaderOverhead + datagram.Length} bytes", nameof(destination));
        lock (_gate)
        {
            if (_state != DatagramTcpState.Established)
            {
                written = 0;
                return false;
            }
            BuildDataSegment(datagram, destination, out written);
            _sendSequence = unchecked(_sendSequence + (uint)datagram.Length);
            return true;
        }
    }

    /// <summary>
    /// Processes one received IPv4/TCP packet. Malformed or wrong-flow packets are
    /// ignored. At most one handshake/reply packet and at most one payload datagram are
    /// returned; payload datagrams are copies and are never reordered or held back.
    /// </summary>
    public void OnPacket(ReadOnlySpan<byte> raw, out byte[]? reply, out byte[]? datagram)
    {
        reply = null;
        datagram = null;
        if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment, out _))
            return;
        ProcessParsed(segment, out reply, out datagram);
    }

    /// <summary>Processes an already validated packet (avoids a second parse and checksum pass).</summary>
    internal void ProcessParsed(in ParsedTcpPacket segment, out byte[]? reply, out byte[]? datagram)
    {
        reply = null;
        datagram = null;
        if (segment.DestinationAddress != _localAddress || segment.SourceAddress != _remoteAddress ||
            segment.DestinationPort != _localPort || segment.SourcePort != _remotePort)
            return;
        lock (_gate)
            Process(segment, ref reply, ref datagram);
    }

    /// <summary>A RST+ACK for this flow at the current sequence numbers; does not change state.</summary>
    public byte[] Reset()
    {
        lock (_gate)
            return BuildSegment(TcpFlags.Rst | TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// Marks the flow Closed (no-op returning null if already Closed) and returns the
    /// RST+ACK that a caller should send best effort on teardown.
    /// </summary>
    public byte[]? Close()
    {
        lock (_gate)
        {
            if (_state == DatagramTcpState.Closed)
                return null;
            _state = DatagramTcpState.Closed;
            _closedByReset = false;
            _closedByFin = false;
            return BuildSegment(TcpFlags.Rst | TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
        }
    }

    private void Process(in ParsedTcpPacket segment, ref byte[]? reply, ref byte[]? datagram)
    {
        TcpFlags flags = segment.Flags;
        if ((flags & TcpFlags.Rst) != 0)
        {
            ProcessReset(segment, ref reply);
            return;
        }

        if (_state == DatagramTcpState.Closed)
            return;

        if (_isServer && _state is DatagramTcpState.Init or DatagramTcpState.SynRcvd && (flags & TcpFlags.Syn) != 0)
        {
            // A SYN (or a retransmitted SYN): (re)send the SYN-ACK.
            _peerOffer = ParseOffer(segment.Options);
            _receiveSequence = unchecked(segment.SequenceNumber + 1);
            _sendSequence = _initialSequenceNumber;
            _state = DatagramTcpState.SynRcvd;
            reply = BuildSegment(TcpFlags.Syn | TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
            _sendSequence = unchecked(_initialSequenceNumber + 1);
            return;
        }

        if (!_isServer && _state == DatagramTcpState.SynSent &&
            (flags & (TcpFlags.Syn | TcpFlags.Ack)) == (TcpFlags.Syn | TcpFlags.Ack))
        {
            // SYN-ACK: complete the handshake with the third ACK.
            _peerOffer = ParseOffer(segment.Options);
            _receiveSequence = unchecked(segment.SequenceNumber + 1);
            _sendSequence = unchecked(_initialSequenceNumber + 1);
            _state = DatagramTcpState.Established;
            reply = BuildSegment(TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
            return;
        }

        // The final ACK establishes the server. Pure ACKs and keepalives are ignored.
        if (_isServer && _state == DatagramTcpState.SynRcvd && (flags & TcpFlags.Ack) != 0)
            _state = DatagramTcpState.Established;

        if (_state != DatagramTcpState.Established)
            return;

        if (segment.Payload.Length > 0)
        {
            // Mirror upstream: the ACK mirrors the highest byte seen; nothing is
            // buffered for a gap, and an out-of-order or duplicate segment is still
            // delivered exactly as it arrived.
            uint end = unchecked(segment.SequenceNumber + (uint)segment.Payload.Length);
            if (unchecked((int)(end - _receiveSequence)) > 0)
                _receiveSequence = end;
            Arrived((uint)segment.Payload.Length);
            datagram = segment.Payload.ToArray();
        }

        if ((flags & TcpFlags.Fin) != 0)
        {
            _state = DatagramTcpState.Closed;
            _closedByFin = true;
        }
    }

    private void ProcessReset(in ParsedTcpPacket segment, ref byte[]? reply)
    {
        switch (_state)
        {
            case DatagramTcpState.SynSent:
                if ((segment.Flags & TcpFlags.Ack) != 0 &&
                    segment.AcknowledgmentNumber == unchecked(_initialSequenceNumber + 1))
                    CloseByReset();
                return;

            case DatagramTcpState.SynRcvd:
                if (segment.SequenceNumber == _receiveSequence)
                    CloseByReset();
                return;

            case DatagramTcpState.Established:
                uint window = _window == 0 ? SynWindow : _window;
                uint offset = unchecked(segment.SequenceNumber - _receiveSequence);
                if (offset == 0)
                    CloseByReset();
                else if (offset < window)
                    reply = BuildSegment(TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
                return;

            default:
                return;
        }
    }

    private void CloseByReset()
    {
        _state = DatagramTcpState.Closed;
        _closedByReset = true;
        _closedByFin = false;
    }

    private void BuildDataSegment(ReadOnlySpan<byte> datagram, Span<byte> destination, out int written)
    {
        TcpPacketSpec spec = new()
        {
            SourceAddress = _localAddress,
            DestinationAddress = _remoteAddress,
            SourcePort = _localPort,
            DestinationPort = _remotePort,
            SequenceNumber = _sendSequence,
            AcknowledgmentNumber = _receiveSequence,
            Flags = TcpFlags.Psh | TcpFlags.Ack,
            Window = WindowField(TcpFlags.Psh | TcpFlags.Ack),
            Identification = NextIdentification(TcpFlags.Psh | TcpFlags.Ack),
            TimeToLive = _isServer ? ListenerTtl : DialerTtl,
            Options = ReadOnlySpan<byte>.Empty,
            Payload = datagram,
        };
        if (!Ipv4Tcp.TryBuild(spec, destination, out written, out FakeTcpBuildError error))
            throw new InvalidOperationException($"fake-TCP datagram segment could not be built ({error})");
    }

    private byte[] BuildSegment(TcpFlags flags, ReadOnlySpan<byte> payload)
    {
        bool syn = (flags & TcpFlags.Syn) != 0;
        TcpPacketSpec spec = new()
        {
            SourceAddress = _localAddress,
            DestinationAddress = _remoteAddress,
            SourcePort = _localPort,
            DestinationPort = _remotePort,
            SequenceNumber = _sendSequence,
            AcknowledgmentNumber = _receiveSequence,
            Flags = flags,
            Window = WindowField(flags),
            Identification = NextIdentification(flags),
            TimeToLive = _isServer ? ListenerTtl : DialerTtl,
            Options = syn ? SynOptions() : ReadOnlySpan<byte>.Empty,
            Payload = payload,
        };
        return Ipv4Tcp.Build(spec);
    }

    private ReadOnlySpan<byte> SynOptions()
    {
        if (!_isServer)
            return ClientSynOptions;
        return (_peerOffer.Sack, _peerOffer.Scale >= 0) switch
        {
            (false, false) => ServerOptionsMssOnly,
            (true, false) => ServerOptionsMssSack,
            (false, true) => ServerOptionsMssScale,
            (true, true) => ServerOptionsMssSackScale,
        };
    }

    private static Offer ParseOffer(ReadOnlySpan<byte> options)
    {
        Offer offer = new() { Scale = -1 };
        int i = 0;
        while (i < options.Length)
        {
            byte kind = options[i];
            if (kind == 0)
                break;
            if (kind == 1)
            {
                i++;
                continue;
            }
            if (i + 1 >= options.Length)
                break;
            int length = options[i + 1];
            if (length < 2 || i + length > options.Length)
                break;
            switch (kind)
            {
                case 3 when length == 3:
                    offer.Scale = Math.Min((int)options[i + 2], 14);
                    break;
                case 4 when length == 2:
                    offer.Sack = true;
                    break;
                case 8 when length == 10:
                    offer.Timestamp = true;
                    break;
            }
            i += length;
        }
        return offer;
    }

    private byte Scale()
    {
        if (_peerOffer.Scale < 0)
            return 0;
        return _isServer ? ListenerScale : DialerScale;
    }

    private ushort WindowField(TcpFlags flags)
    {
        if ((flags & TcpFlags.Syn) != 0)
            return SynWindow;
        if (_window == 0)
            _window = _isServer ? ListenerWindow : DialerWindow;
        uint free = _window - Math.Min(_unread, _window / 4);
        _unread = 0;
        byte scale = Scale();
        if (scale > 0)
            return (ushort)(free >> scale);
        return (ushort)Math.Min(free, 0xFFFFu);
    }

    private void Arrived(uint count)
    {
        if (_window == 0)
            _window = _isServer ? ListenerWindow : DialerWindow;
        _unread = unchecked(_unread + count);
        _tuned = unchecked(_tuned + count);
        if (_tuned >= _window / 2)
        {
            uint most = _isServer ? ListenerMost : DialerMost;
            if (Scale() == 0)
                most = 0xFFFFu;
            _window = Math.Min(_window * 2, most);
            _tuned = 0;
        }
    }

    private ushort NextIdentification(TcpFlags flags)
    {
        if (_isServer && (flags & TcpFlags.Syn) != 0)
            return 0;
        _ipId = unchecked((ushort)(_ipId + 1));
        return _ipId;
    }

    private static void ValidateDatagram(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length == 0)
            throw new ArgumentException("a fake-TCP datagram must contain at least one byte", nameof(datagram));
        if (datagram.Length > Ipv4Tcp.MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {Ipv4Tcp.MaxPayload} bytes");
    }

    private struct Offer
    {
        public int Scale;
        public bool Sack;
        public bool Timestamp;
    }
}
