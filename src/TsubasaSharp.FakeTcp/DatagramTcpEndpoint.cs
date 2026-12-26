using System.Net;
using System.Net.Sockets;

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
/// sequence/acknowledgement numbers, window, options, and IPv4 identification/TTL or an
/// IPv6 flow label/hop limit.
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
    private readonly TcpAddress _localAddress;
    private readonly TcpAddress _remoteAddress;
    private readonly ushort _localPort;
    private readonly ushort _remotePort;
    private readonly bool _isServer;
    private readonly uint _initialSequenceNumber;
    private readonly uint _flowLabel;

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
    private bool _usesCap312;

    /// <summary>Creates the state for one IPv4/TCP flow. A dialer sends its first SYN with <see cref="Open"/>.</summary>
    public DatagramTcpEndpoint(
        Ipv4Address localAddress,
        ushort localPort,
        Ipv4Address remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        bool isServer,
        bool usesCap312 = false)
        : this(TcpAddress.From(localAddress), localPort, TcpAddress.From(remoteAddress), remotePort, initialSequenceNumber, isServer, usesCap312)
    {
    }

    /// <summary>Creates the state for one IPv6/TCP flow. A dialer sends its first SYN with <see cref="Open"/>.</summary>
    public DatagramTcpEndpoint(
        Ipv6Address localAddress,
        ushort localPort,
        Ipv6Address remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        bool isServer,
        bool usesCap312 = false)
        : this(TcpAddress.From(localAddress), localPort, TcpAddress.From(remoteAddress), remotePort, initialSequenceNumber, isServer, usesCap312)
    {
    }

    private DatagramTcpEndpoint(
        TcpAddress localAddress,
        ushort localPort,
        TcpAddress remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        bool isServer,
        bool usesCap312)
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
        _usesCap312 = usesCap312;
        // One constant flow label per flow, derived from the initial sequence number.
        _flowLabel = unchecked(initialSequenceNumber * 2654435761u) >> 12 | 1u;
        _sendSequence = initialSequenceNumber;
        _state = DatagramTcpState.Init;
        _peerOffer = new Offer { Scale = -1 };
        _ipId = unchecked((ushort)((initialSequenceNumber >> 16) ^ initialSequenceNumber));
    }

    /// <summary>The address family this flow's packets use.</summary>
    public AddressFamily AddressFamily => _localAddress.AddressFamily;

    /// <summary>The IPv4 local endpoint; throws when this flow is IPv6 (use <see cref="LocalIpv6EndPoint"/> or <see cref="LocalIPEndPoint"/>).</summary>
    public Ipv4EndPoint LocalEndPoint => AddressFamily == AddressFamily.InterNetwork
        ? new(_localAddress.AsIpv4, _localPort)
        : throw new InvalidOperationException("an IPv6 flow has no IPv4 local endpoint; use LocalIpv6EndPoint or LocalIPEndPoint");

    /// <summary>The IPv4 remote endpoint; throws when this flow is IPv6 (use <see cref="RemoteIpv6EndPoint"/> or <see cref="RemoteIPEndPoint"/>).</summary>
    public Ipv4EndPoint RemoteEndPoint => AddressFamily == AddressFamily.InterNetwork
        ? new(_remoteAddress.AsIpv4, _remotePort)
        : throw new InvalidOperationException("an IPv6 flow has no IPv4 remote endpoint; use RemoteIpv6EndPoint or RemoteIPEndPoint");

    /// <summary>The IPv6 local endpoint; throws when this flow is IPv4.</summary>
    public Ipv6EndPoint LocalIpv6EndPoint => AddressFamily == AddressFamily.InterNetworkV6
        ? new(_localAddress.AsIpv6, _localPort)
        : throw new InvalidOperationException("an IPv4 flow has no IPv6 local endpoint; use LocalEndPoint or LocalIPEndPoint");

    /// <summary>The IPv6 remote endpoint; throws when this flow is IPv4.</summary>
    public Ipv6EndPoint RemoteIpv6EndPoint => AddressFamily == AddressFamily.InterNetworkV6
        ? new(_remoteAddress.AsIpv6, _remotePort)
        : throw new InvalidOperationException("an IPv4 flow has no IPv6 remote endpoint; use RemoteEndPoint or RemoteIPEndPoint");

    /// <summary>The local endpoint in either address family.</summary>
    public IPEndPoint LocalIPEndPoint => new(_localAddress.ToIPAddress(), _localPort);

    /// <summary>The remote endpoint in either address family.</summary>
    public IPEndPoint RemoteIPEndPoint => new(_remoteAddress.ToIPAddress(), _remotePort);

    internal TcpAddress LocalAddress => _localAddress;
    internal TcpAddress RemoteAddress => _remoteAddress;
    internal ushort LocalPort => _localPort;
    internal ushort RemotePort => _remotePort;
    public bool IsServer => _isServer;
    public uint InitialSequenceNumber => _initialSequenceNumber;

    /// <summary>
    /// Whether the established peer negotiated Cap312. Set this after the session
    /// handshake when short headers and push-run omission are available. It is false by
    /// default, preserving the legacy PSH+ACK data segment behavior.
    /// </summary>
    public bool UsesCap312
    {
        get { lock (_gate) return _usesCap312; }
        set { lock (_gate) _usesCap312 = value; }
    }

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
    /// Wraps one datagram as one segment and advances the send sequence by its length.
    /// Returns false (packet null) until the handshake is established or after close.
    /// No data is buffered, acknowledged, retransmitted or window-limited.
    /// </summary>
    public bool TrySend(ReadOnlySpan<byte> datagram, out byte[]? packet) =>
        TrySend(datagram, lastInRun: true, out packet);

    /// <summary>
    /// Wraps one datagram. When <paramref name="lastInRun"/> is false and Cap312 was
    /// negotiated, a complete TLS application-data record is sent ACK-only so adjacent
    /// records share one PSH-delimited push run; other data and the final record retain
    /// PSH. Calling this overload still advances the sequence once per datagram.
    /// </summary>
    public bool TrySend(ReadOnlySpan<byte> datagram, bool lastInRun, out byte[]? packet)
    {
        ValidateDatagram(datagram);
        lock (_gate)
        {
            if (_state != DatagramTcpState.Established)
            {
                packet = null;
                return false;
            }
            packet = new byte[HeaderOverhead + datagram.Length];
            BuildDataSegment(datagram, lastInRun, packet, out _);
            _sendSequence = unchecked(_sendSequence + (uint)datagram.Length);
            return true;
        }
    }

    /// <summary>
    /// Allocation-free form of <see cref="TrySend(ReadOnlySpan{byte}, out byte[])"/>: builds
    /// the segment into <paramref name="destination"/> and advances the send sequence.
    /// Throws <see cref="ArgumentException"/> when the destination is too small.
    /// </summary>
    public bool TrySend(ReadOnlySpan<byte> datagram, Span<byte> destination, out int written) =>
        TrySend(datagram, lastInRun: true, destination, out written);

    /// <summary>Allocation-free form that controls whether more TLS records follow in the same push run.</summary>
    public bool TrySend(ReadOnlySpan<byte> datagram, bool lastInRun, Span<byte> destination, out int written)
    {
        ValidateDatagram(datagram);
        if (destination.Length < HeaderOverhead + datagram.Length)
            throw new ArgumentException($"destination must hold at least {HeaderOverhead + datagram.Length} bytes", nameof(destination));
        lock (_gate)
        {
            if (_state != DatagramTcpState.Established)
            {
                written = 0;
                return false;
            }
            BuildDataSegment(datagram, lastInRun, destination, out written);
            _sendSequence = unchecked(_sendSequence + (uint)datagram.Length);
            return true;
        }
    }

    /// <summary>
    /// Processes one received IPv4/TCP or IPv6/TCP packet. Malformed, wrong-family or
    /// wrong-flow packets are ignored. At most one handshake/reply packet and at most one
    /// payload datagram are returned; payload datagrams are copies and are never reordered
    /// or held back.
    /// </summary>
    public void OnPacket(ReadOnlySpan<byte> raw, out byte[]? reply, out byte[]? datagram)
    {
        reply = null;
        datagram = null;
        if (!TcpPacketCodec.TryParse(raw, out ParsedTcpSegment segment, out _))
            return;
        ProcessParsed(segment, out reply, out datagram);
    }

    internal void ProcessParsed(in ParsedTcpSegment segment, out byte[]? reply, out byte[]? datagram)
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

    private void Process(in ParsedTcpSegment segment, ref byte[]? reply, ref byte[]? datagram)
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

    private void ProcessReset(in ParsedTcpSegment segment, ref byte[]? reply)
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

    private int HeaderOverhead => _localAddress.IsIpv6 ? Ipv6Tcp.HeaderOverhead : Ipv4Tcp.HeaderOverhead;
    private int MaxPayload => _localAddress.IsIpv6 ? Ipv6Tcp.MaxPayload : Ipv4Tcp.MaxPayload;

    private Ipv6TcpPacketSpec Ipv6Spec(TcpFlags flags, ushort window, ReadOnlySpan<byte> options, ReadOnlySpan<byte> payload) => new()
    {
        SourceAddress = _localAddress.AsIpv6,
        DestinationAddress = _remoteAddress.AsIpv6,
        SourcePort = _localPort,
        DestinationPort = _remotePort,
        SequenceNumber = _sendSequence,
        AcknowledgmentNumber = _receiveSequence,
        Flags = flags,
        Window = window,
        TrafficClass = 0,
        FlowLabel = _flowLabel,
        HopLimit = _isServer ? ListenerTtl : DialerTtl,
        Options = options,
        Payload = payload,
    };

    private void BuildDataSegment(ReadOnlySpan<byte> datagram, bool lastInRun, Span<byte> destination, out int written)
    {
        TcpFlags flags = TcpFlags.Ack;
        if (!ShouldDeferPush(datagram, lastInRun))
            flags |= TcpFlags.Psh;
        if (_localAddress.IsIpv6)
        {
            Ipv6TcpPacketSpec spec6 = Ipv6Spec(flags, WindowField(flags), ReadOnlySpan<byte>.Empty, datagram);
            if (!Ipv6Tcp.TryBuild(spec6, destination, out written, out FakeTcpBuildError error6))
                throw new InvalidOperationException($"fake-TCP datagram segment could not be built ({error6})");
            return;
        }
        TcpPacketSpec spec = new()
        {
            SourceAddress = _localAddress.AsIpv4,
            DestinationAddress = _remoteAddress.AsIpv4,
            SourcePort = _localPort,
            DestinationPort = _remotePort,
            SequenceNumber = _sendSequence,
            AcknowledgmentNumber = _receiveSequence,
            Flags = flags,
            Window = WindowField(flags),
            Identification = NextIdentification(flags),
            TimeToLive = _isServer ? ListenerTtl : DialerTtl,
            Options = ReadOnlySpan<byte>.Empty,
            Payload = datagram,
        };
        if (!Ipv4Tcp.TryBuild(spec, destination, out written, out FakeTcpBuildError error))
            throw new InvalidOperationException($"fake-TCP datagram segment could not be built ({error})");
    }

    private bool ShouldDeferPush(ReadOnlySpan<byte> datagram, bool lastInRun)
    {
        if (lastInRun || !_usesCap312 || datagram.Length < 5 || datagram[0] != TlsLookRecordShaper.ApplicationDataRecordType || datagram[1] != 3 || datagram[2] != 3)
            return false;
        int recordLength = (datagram[3] << 8) | datagram[4];
        return recordLength > 0 && recordLength + 5 == datagram.Length;
    }

    private byte[] BuildSegment(TcpFlags flags, ReadOnlySpan<byte> payload)
    {
        bool syn = (flags & TcpFlags.Syn) != 0;
        if (_localAddress.IsIpv6)
        {
            Ipv6TcpPacketSpec spec6 = Ipv6Spec(flags, WindowField(flags), syn ? SynOptions() : ReadOnlySpan<byte>.Empty, payload);
            return Ipv6Tcp.Build(spec6);
        }
        TcpPacketSpec spec = new()
        {
            SourceAddress = _localAddress.AsIpv4,
            DestinationAddress = _remoteAddress.AsIpv4,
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

    private void ValidateDatagram(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length == 0)
            throw new ArgumentException("a fake-TCP datagram must contain at least one byte", nameof(datagram));
        if (datagram.Length > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {MaxPayload} bytes");
    }

    private struct Offer
    {
        public int Scale;
        public bool Sack;
        public bool Timestamp;
    }
}
