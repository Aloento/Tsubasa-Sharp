using System.Threading;

namespace TsubasaSharp.FakeTcp;

public enum FakeTcpState
{
    Init = 0,
    SynSent = 1,
    SynRcvd = 2,
    Established = 3,
    Closed = 4,
}

/// <summary>What one Endpoint operation produced: at most one packet to send and one datagram to deliver.</summary>
public readonly struct EndpointResult
{
    public EndpointResult(byte[]? reply, byte[]? payload)
    {
        Reply = reply;
        Payload = payload;
    }

    public static EndpointResult None => default;

    /// <summary>Complete IPv4/TCP packet to put on the wire, or null.</summary>
    public byte[]? Reply { get; }

    /// <summary>Recovered datagram payload (a copy) to hand upward, or null.</summary>
    public byte[]? Payload { get; }

    public bool HasReply => Reply is not null;
    public bool HasPayload => Payload is not null;
}

/// <summary>
/// One fake-TCP flow: an unreliable byte-stream-looking TCP endpoint. It performs
/// the SYN / SYN-ACK / ACK handshake and emits PSH+ACK data segments whose seq and
/// ack advance like a real stack's, but it never retransmits data and never
/// reassembles holes: what is acknowledged is the highest byte seen, in or out of
/// order. RST handling follows the RFC 5961 style of upstream.
/// </summary>
/// <remarks>
/// All public members are thread-safe. Packets are produced and parsed with no
/// per-call reflection or JSON; a data reply is one allocation for the packet and a
/// delivered payload is one copy.
/// </remarks>
public sealed class Endpoint
{
    private const int Mss = 1460;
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

    private FakeTcpState _state;
    private uint _sendSequence;
    private uint _receiveSequence;

    private Offer _peerOffer;
    private uint _window;
    private uint _unread;
    private uint _tuned;
    private ushort _ipId;

    /// <summary>Creates a flow state. A client starts in Init and sends its first SYN with <see cref="Open"/>.</summary>
    public Endpoint(Ipv4Address localAddress, ushort localPort, Ipv4Address remoteAddress, ushort remotePort, uint initialSequenceNumber, bool isServer)
    {
        _localAddress = localAddress;
        _localPort = localPort;
        _remoteAddress = remoteAddress;
        _remotePort = remotePort;
        _isServer = isServer;
        _initialSequenceNumber = initialSequenceNumber;
        _sendSequence = initialSequenceNumber;
        _receiveSequence = 0;
        _state = FakeTcpState.Init;
        _peerOffer = new Offer { Scale = -1 };
        _ipId = (ushort)((initialSequenceNumber >> 16) ^ initialSequenceNumber);
    }

    public Ipv4EndPoint LocalEndPoint => new(_localAddress, _localPort);
    public Ipv4EndPoint RemoteEndPoint => new(_remoteAddress, _remotePort);
    public bool IsServer => _isServer;
    public uint InitialSequenceNumber => _initialSequenceNumber;

    public FakeTcpState State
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
                return _state == FakeTcpState.Established;
        }
    }

    /// <summary>
    /// The dialer's handshake packet: a SYN (or a retransmitted SYN with the same
    /// sequence number) while not yet established, else null. A server never opens.
    /// </summary>
    public byte[]? Open()
    {
        if (_isServer)
            return null;
        lock (_gate)
        {
            if (_state is FakeTcpState.Established or FakeTcpState.Closed)
                return null;
            _state = FakeTcpState.SynSent;
            _sendSequence = _initialSequenceNumber;
            return BuildSegment(TcpFlags.Syn, ReadOnlySpan<byte>.Empty);
        }
    }

    /// <summary>
    /// Wraps one datagram as a PSH+ACK segment, advancing our sequence by its
    /// length. Returns null before the handshake completes, after close, or when the
    /// datagram would overflow the IPv4 total-length field.
    /// </summary>
    public byte[]? Seal(ReadOnlySpan<byte> datagram)
    {
        lock (_gate)
        {
            if (_state != FakeTcpState.Established || datagram.Length > Ipv4Tcp.MaxPayload)
                return null;
            byte[] packet = BuildSegment(TcpFlags.Psh | TcpFlags.Ack, datagram);
            _sendSequence = unchecked(_sendSequence + (uint)datagram.Length);
            return packet;
        }
    }

    /// <summary>
    /// Processes one received IPv4/TCP packet. Malformed or non-matching packets
    /// produce nothing. Valid data is delivered even when its sequence number is
    /// before, after, or a duplicate of what has been seen; only the ACK value is
    /// clamped to never move backwards.
    /// </summary>
    public EndpointResult OnPacket(ReadOnlySpan<byte> raw)
    {
        if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment, out _))
            return EndpointResult.None;
        lock (_gate)
            return Process(segment);
    }

    /// <summary>A RST+ACK for this flow, regardless of state (sent on teardown).</summary>
    public byte[] Reset()
    {
        lock (_gate)
            return BuildSegment(TcpFlags.Rst | TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
    }

    private EndpointResult Process(in ParsedTcpPacket segment)
    {
        if ((segment.Flags & TcpFlags.Rst) != 0)
            return ProcessReset(segment);

        if (_isServer && (_state is FakeTcpState.Init or FakeTcpState.SynRcvd) && (segment.Flags & TcpFlags.Syn) != 0)
        {
            // A SYN (or retransmit): (re)send the SYN-ACK. The peer's SYN consumes one sequence.
            _peerOffer = ParseOffer(segment.Options);
            _receiveSequence = unchecked(segment.SequenceNumber + 1);
            _sendSequence = _initialSequenceNumber;
            _state = FakeTcpState.SynRcvd;
            byte[] synAck = BuildSegment(TcpFlags.Syn | TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
            _sendSequence = unchecked(_sendSequence + 1);
            return new EndpointResult(synAck, null);
        }

        if (!_isServer && _state == FakeTcpState.SynSent && (segment.Flags & TcpFlags.Syn) != 0 && (segment.Flags & TcpFlags.Ack) != 0)
        {
            _peerOffer = ParseOffer(segment.Options);
            _receiveSequence = unchecked(segment.SequenceNumber + 1);
            _sendSequence = unchecked(_initialSequenceNumber + 1);
            _state = FakeTcpState.Established;
            return new EndpointResult(BuildSegment(TcpFlags.Ack, ReadOnlySpan<byte>.Empty), null);
        }

        if (_isServer && _state == FakeTcpState.SynRcvd && (segment.Flags & TcpFlags.Ack) != 0)
            _state = FakeTcpState.Established;

        if (_state != FakeTcpState.Established)
            return EndpointResult.None;

        if (segment.Payload.Length > 0)
        {
            uint end = unchecked(segment.SequenceNumber + (uint)segment.Payload.Length);
            if (unchecked((int)(end - _receiveSequence)) > 0)
                _receiveSequence = end;
            Arrived((uint)segment.Payload.Length);
            return new EndpointResult(null, segment.Payload.ToArray());
        }
        return EndpointResult.None;
    }

    private EndpointResult ProcessReset(in ParsedTcpPacket segment)
    {
        switch (_state)
        {
            case FakeTcpState.SynSent:
                if ((segment.Flags & TcpFlags.Ack) != 0 && segment.AcknowledgmentNumber == unchecked(_initialSequenceNumber + 1))
                    _state = FakeTcpState.Closed;
                return EndpointResult.None;

            case FakeTcpState.SynRcvd:
                if (segment.SequenceNumber == _receiveSequence)
                    _state = FakeTcpState.Closed;
                return EndpointResult.None;

            case FakeTcpState.Established:
                uint window = _window;
                if (window == 0)
                    window = SynWindow;
                uint offset = unchecked(segment.SequenceNumber - _receiveSequence);
                if (offset == 0)
                {
                    _state = FakeTcpState.Closed;
                    return EndpointResult.None;
                }
                if (offset < window)
                    return new EndpointResult(BuildSegment(TcpFlags.Ack, ReadOnlySpan<byte>.Empty), null);
                return EndpointResult.None;

            default:
                return EndpointResult.None;
        }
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
            WindowField(TcpFlags.None);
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

    private struct Offer
    {
        public int Scale;
        public bool Sack;
        public bool Timestamp;
    }
}

