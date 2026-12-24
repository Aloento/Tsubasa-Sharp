using System.Threading;

namespace TsubasaSharp.FakeTcp;

/// <summary>States of a reliable fake-TCP flow, including the FIN half-close states.</summary>
public enum ReliableTcpState
{
    Init = 0,
    SynSent = 1,
    SynRcvd = 2,
    Established = 3,
    FinWait1 = 4,
    FinWait2 = 5,
    CloseWait = 6,
    Closing = 7,
    LastAck = 8,
    Closed = 9,
}

/// <summary>
/// Optional reliable fake-TCP flow layered on the same IPv4/TCP wire and handshake
/// shape as <see cref="Endpoint"/>. It keeps a bounded send queue, retransmits each
/// unacknowledged data or FIN segment when its RTO expires (with exponential backoff),
/// advances on cumulative ACKs, and reassembles duplicate/out-of-order segments in
/// order. Payload datagram boundaries are preserved: one TrySend is one PSH+ACK
/// segment and becomes one TryReceive datagram. FIN is supported in both directions
/// (half-close: data may still be read after Close, and data may still be sent in
/// CloseWait before Close).
/// </summary>
/// <remarks>
/// All public members are thread-safe. Time is supplied explicitly by the caller as
/// a monotonic value; no method sleeps or starts a thread. OnPacket and OnTick put
/// reply/retransmit packets in an internal bounded queue drained with
/// TryDequeueOutgoing; TrySend, Open and Close return their new packet directly.
/// The IPv4 ID/TTL/window behavior during the handshake matches <see cref="Endpoint"/>.
/// </remarks>
public sealed class ReliableTcpEndpoint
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
    private readonly ReliableTcpOptions _options;

    private ReliableTcpState _state;
    private uint _sendSequence;
    private uint _sendUna;
    private uint _receiveSequence;
    private Offer _peerOffer;
    private uint _window;
    private uint _unread;
    private uint _tuned;
    private ushort _ipId;

    private readonly List<SendUnit> _sendBuffer = new();
    private int _sendBufferedBytes;
    private readonly List<ReceiveUnit> _receiveBuffer = new();
    private int _receiveBufferedBytes;
    private readonly Queue<byte[]> _received = new();
    private readonly Queue<byte[]> _outgoing = new();

    private TimeSpan _lastControlSent;
    private int _controlTransmissions;
    private bool _localFinQueued;
    private bool _localFinAcked;
    private bool _remoteFinReceived;
    private bool _closedByReset;
    private bool _closedGracefully;

    private long _segmentsSent;
    private long _retransmissions;
    private long _acksSent;
    private long _dataSegmentsReceived;
    private long _duplicateSegments;
    private long _outOfOrderSegments;
    private long _reassemblyDrops;
    private long _sendRejections;
    private long _deliveredDatagrams;
    private long _deliveredBytes;
    private long _outgoingDrops;

    /// <summary>Creates a flow state. A client starts in Init and sends its first SYN with Open(now).</summary>
    public ReliableTcpEndpoint(
        Ipv4Address localAddress,
        ushort localPort,
        Ipv4Address remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        bool isServer,
        ReliableTcpOptions? options = null)
    {
        if (localPort == 0)
            throw new ArgumentOutOfRangeException(nameof(localPort), "the local TCP port must be non-zero");
        if (remotePort == 0)
            throw new ArgumentOutOfRangeException(nameof(remotePort), "the remote TCP port must be non-zero");
        options ??= new ReliableTcpOptions();
        options.Validate();
        _options = options;
        _localAddress = localAddress;
        _localPort = localPort;
        _remoteAddress = remoteAddress;
        _remotePort = remotePort;
        _isServer = isServer;
        _initialSequenceNumber = initialSequenceNumber;
        _sendSequence = initialSequenceNumber;
        _sendUna = initialSequenceNumber;
        _receiveSequence = 0;
        _state = ReliableTcpState.Init;
        _peerOffer = new Offer { Scale = -1 };
        _ipId = (ushort)((initialSequenceNumber >> 16) ^ initialSequenceNumber);
    }

    public Ipv4EndPoint LocalEndPoint => new(_localAddress, _localPort);
    public Ipv4EndPoint RemoteEndPoint => new(_remoteAddress, _remotePort);
    public bool IsServer => _isServer;
    public uint InitialSequenceNumber => _initialSequenceNumber;
    public ReliableTcpOptions Options => _options;

    public ReliableTcpState State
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
                return _state == ReliableTcpState.Established;
        }
    }

    /// <summary>True once a FIN from the peer has been consumed in order (we are in CloseWait or beyond).</summary>
    public bool RemoteClosed
    {
        get
        {
            lock (_gate)
                return _remoteFinReceived;
        }
    }

    /// <summary>True once Close put our FIN into the sequence space.</summary>
    public bool LocalClosed
    {
        get
        {
            lock (_gate)
                return _localFinQueued;
        }
    }

    /// <summary>True when the flow ended because an in-sequence RST was received.</summary>
    public bool ClosedByReset
    {
        get
        {
            lock (_gate)
                return _closedByReset;
        }
    }

    public int PendingSendBytes { get { lock (_gate) return _sendBufferedBytes; } }
    public int PendingSendSegments { get { lock (_gate) return _sendBuffer.Count; } }
    public int ReceiveBufferedBytes { get { lock (_gate) return _receiveBufferedBytes; } }
    public int ReceiveBufferedSegments { get { lock (_gate) return _receiveBuffer.Count; } }
    public int QueuedDatagrams { get { lock (_gate) return _received.Count; } }
    public int OutgoingPackets { get { lock (_gate) return _outgoing.Count; } }

    public ReliableTcpStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new ReliableTcpStatistics
                {
                    SegmentsSent = _segmentsSent,
                    Retransmissions = _retransmissions,
                    AcksSent = _acksSent,
                    DataSegmentsReceived = _dataSegmentsReceived,
                    DuplicateSegments = _duplicateSegments,
                    OutOfOrderSegments = _outOfOrderSegments,
                    ReassemblyDrops = _reassemblyDrops,
                    SendRejections = _sendRejections,
                    DeliveredDatagrams = _deliveredDatagrams,
                    DeliveredBytes = _deliveredBytes,
                    OutgoingDrops = _outgoingDrops,
                };
            }
        }
    }

    /// <summary>
    /// The dialer's initial SYN (or a manual retransmission while in SynSent). A
    /// server never opens. The RTO timer starts at now; OnTick also retransmits SYN.
    /// </summary>
    public byte[]? Open(TimeSpan now)
    {
        if (_isServer)
            return null;
        lock (_gate)
        {
            if (_state is not (ReliableTcpState.Init or ReliableTcpState.SynSent))
                return null;
            bool retry = _state == ReliableTcpState.SynSent;
            _state = ReliableTcpState.SynSent;
            _sendSequence = _initialSequenceNumber;
            _sendUna = _initialSequenceNumber;
            _controlTransmissions = retry ? _controlTransmissions + 1 : 1;
            _lastControlSent = now;
            byte[] packet = BuildSegment(TcpFlags.Syn, ReadOnlySpan<byte>.Empty);
            _segmentsSent++;
            return packet;
        }
    }

    /// <summary>
    /// Queues one datagram at the next sequence number and returns its PSH+ACK
    /// packet, or false (incrementing SendRejections) when the flow is not in an
    /// Established/CloseWait sendable state or the bounded send buffer is full.
    /// Empty payloads and payloads above Options.MaxSegmentPayload are invalid arguments.
    /// </summary>
    public bool TrySend(ReadOnlySpan<byte> datagram, TimeSpan now, out byte[]? packet)
    {
        if (datagram.Length == 0)
            throw new ArgumentException("a reliable fake-TCP datagram must contain at least one byte", nameof(datagram));
        if (datagram.Length > _options.MaxSegmentPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a reliable fake-TCP datagram cannot exceed MaxSegmentPayload ({_options.MaxSegmentPayload} bytes)");
        lock (_gate)
        {
            if (_state is not (ReliableTcpState.Established or ReliableTcpState.CloseWait) ||
                _sendBuffer.Count >= _options.MaxSendBufferedSegments ||
                datagram.Length > _options.MaxSendBufferedBytes - _sendBufferedBytes)
            {
                _sendRejections++;
                packet = null;
                return false;
            }
            uint sequence = _sendSequence;
            SendUnit unit = new(sequence, datagram.ToArray(), isFin: false, unchecked(sequence + (uint)datagram.Length), now);
            if (_sendBuffer.Count == 0)
                _sendUna = sequence;
            _sendBuffer.Add(unit);
            _sendBufferedBytes += datagram.Length;
            _sendSequence = unit.EndSequence;
            packet = BuildSegment(TcpFlags.Psh | TcpFlags.Ack, unit.Data, sequence);
            _segmentsSent++;
            return true;
        }
    }

    /// <summary>
    /// Queues our FIN after all data already in the send buffer and returns the
    /// FIN+ACK packet. Allowed once from Established (FinWait1) or CloseWait
    /// (LastAck); returns null otherwise. No new datagrams can be sent afterwards.
    /// </summary>
    public byte[]? Close(TimeSpan now)
    {
        lock (_gate)
        {
            if (_state == ReliableTcpState.Established)
                _state = ReliableTcpState.FinWait1;
            else if (_state == ReliableTcpState.CloseWait)
                _state = ReliableTcpState.LastAck;
            else
                return null;
            _localFinQueued = true;
            uint sequence = _sendSequence;
            if (_sendBuffer.Count == 0)
                _sendUna = sequence;
            SendUnit fin = new(sequence, Array.Empty<byte>(), isFin: true, unchecked(sequence + 1), now);
            _sendBuffer.Add(fin);
            _sendSequence = fin.EndSequence;
            _segmentsSent++;
            return BuildSegment(TcpFlags.Fin | TcpFlags.Ack, ReadOnlySpan<byte>.Empty, sequence);
        }
    }

    /// <summary>
    /// Processes one received IPv4/TCP packet. Malformed, wrong-flow, or stray
    /// packets are ignored. Replies (handshake, ACKs) and state changes are internal;
    /// drain replies with TryDequeueOutgoing and datagrams with TryReceive.
    /// </summary>
    public void OnPacket(ReadOnlySpan<byte> raw, TimeSpan now)
    {
        if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment, out _))
            return;
        if (segment.DestinationAddress != _localAddress || segment.SourceAddress != _remoteAddress ||
            segment.DestinationPort != _localPort || segment.SourcePort != _remotePort)
            return;
        lock (_gate)
            Process(segment, now);
    }

    /// <summary>A RST+ACK for this flow, regardless of state (does not change local state).</summary>
    public byte[] Reset()
    {
        lock (_gate)
            return BuildSegment(TcpFlags.Rst | TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// Retransmits SYN/SYN-ACK/data/FIN whose RTO has expired at now, queueing the
    /// packets for TryDequeueOutgoing. Returns how many packets were queued.
    /// </summary>
    public int OnTick(TimeSpan now)
    {
        lock (_gate)
        {
            int count = 0;
            if (_state == ReliableTcpState.SynSent)
            {
                if (IsDue(_lastControlSent, now, _controlTransmissions))
                {
                    EnqueuePacket(BuildSegment(TcpFlags.Syn, ReadOnlySpan<byte>.Empty));
                    _lastControlSent = now;
                    _controlTransmissions++;
                    _retransmissions++;
                    count++;
                }
            }
            else if (_state == ReliableTcpState.SynRcvd)
            {
                if (IsDue(_lastControlSent, now, _controlTransmissions))
                {
                    EnqueuePacket(BuildSegment(TcpFlags.Syn | TcpFlags.Ack, ReadOnlySpan<byte>.Empty, _initialSequenceNumber));
                    _lastControlSent = now;
                    _controlTransmissions++;
                    _retransmissions++;
                    count++;
                }
            }
            else if (IsPostHandshake(_state))
            {
                for (int i = 0; i < _sendBuffer.Count; i++)
                {
                    SendUnit unit = _sendBuffer[i];
                    if (!IsDue(unit.LastSent, now, unit.Transmissions))
                        continue;
                    TcpFlags flags = unit.IsFin ? TcpFlags.Fin | TcpFlags.Ack : TcpFlags.Psh | TcpFlags.Ack;
                    EnqueuePacket(BuildSegment(flags, unit.Data, unit.SequenceNumber));
                    unit.LastSent = now;
                    unit.Transmissions++;
                    _retransmissions++;
                    count++;
                }
            }
            return count;
        }
    }

    public bool TryDequeueOutgoing(out byte[]? packet)
    {
        lock (_gate)
        {
            if (_outgoing.Count == 0)
            {
                packet = null;
                return false;
            }
            packet = _outgoing.Dequeue();
            return true;
        }
    }

    /// <summary>Dequeues the next in-order delivered datagram; returns false when none is ready.</summary>
    public bool TryReceive(out byte[]? datagram)
    {
        lock (_gate)
        {
            if (_received.Count == 0)
            {
                datagram = null;
                return false;
            }
            datagram = _received.Dequeue();
            return true;
        }
    }

    private static bool IsPostHandshake(ReliableTcpState state) =>
        state is ReliableTcpState.Established or ReliableTcpState.FinWait1 or ReliableTcpState.FinWait2
            or ReliableTcpState.CloseWait or ReliableTcpState.Closing or ReliableTcpState.LastAck;

    private bool IsDue(TimeSpan lastSent, TimeSpan now, int transmissions) =>
        now - lastSent >= CurrentRto(transmissions);

    private TimeSpan CurrentRto(int transmissions)
    {
        int shift = Math.Min(Math.Max(transmissions - 1, 0), 20);
        long max = _options.MaxRto.Ticks;
        long baseTicks = _options.InitialRto.Ticks;
        long ticks = baseTicks > (max >> shift) ? max : (baseTicks << shift);
        if (ticks > max)
            ticks = max;
        return TimeSpan.FromTicks(ticks);
    }

    private void Process(in ParsedTcpPacket segment, TimeSpan now)
    {
        TcpFlags flags = segment.Flags;
        if ((flags & TcpFlags.Rst) != 0)
        {
            ProcessReset(segment);
            return;
        }

        if (_state == ReliableTcpState.Closed)
        {
            if (_closedGracefully && (segment.Payload.Length > 0 || (flags & TcpFlags.Fin) != 0))
                EnqueueAck();
            return;
        }

        if (_isServer && (_state is ReliableTcpState.Init or ReliableTcpState.SynRcvd) && (flags & TcpFlags.Syn) != 0)
        {
            _peerOffer = ParseOffer(segment.Options);
            _receiveSequence = unchecked(segment.SequenceNumber + 1);
            _sendSequence = _initialSequenceNumber;
            _sendUna = _initialSequenceNumber;
            _state = ReliableTcpState.SynRcvd;
            byte[] synAck = BuildSegment(TcpFlags.Syn | TcpFlags.Ack, ReadOnlySpan<byte>.Empty);
            _segmentsSent++;
            EnqueuePacket(synAck);
            _controlTransmissions = 1;
            _lastControlSent = now;
            _sendSequence = unchecked(_sendSequence + 1);
            _sendUna = _sendSequence;
            return;
        }

        if (!_isServer && _state == ReliableTcpState.SynSent &&
            (flags & (TcpFlags.Syn | TcpFlags.Ack)) == (TcpFlags.Syn | TcpFlags.Ack))
        {
            _peerOffer = ParseOffer(segment.Options);
            _receiveSequence = unchecked(segment.SequenceNumber + 1);
            _sendSequence = unchecked(_initialSequenceNumber + 1);
            _sendUna = _sendSequence;
            _state = ReliableTcpState.Established;
            EnqueueAck();
            return;
        }

        if (_isServer && _state == ReliableTcpState.SynRcvd && (flags & TcpFlags.Ack) != 0)
        {
            _state = ReliableTcpState.Established;
            _sendUna = _sendSequence;
        }

        if (!IsPostHandshake(_state))
            return;

        if ((flags & TcpFlags.Ack) != 0)
            ProcessAck(segment.AcknowledgmentNumber);

        bool hasData = segment.Payload.Length > 0 || (flags & TcpFlags.Fin) != 0;
        if (_state == ReliableTcpState.Closed)
        {
            if (_closedGracefully && hasData)
                EnqueueAck();
            return;
        }
        if ((flags & TcpFlags.Syn) != 0)
        {
            // The handshake's third ACK may have been lost. A duplicate SYN+ACK in
            // Established state must draw a fresh ACK, otherwise the server stays in
            // SynRcvd retransmitting until its retry budget is exhausted.
            if ((flags & TcpFlags.Ack) != 0)
                EnqueueAck();
            return;
        }
        if (hasData)
        {
            ProcessData(segment, (flags & TcpFlags.Fin) != 0);
            return;
        }
        if (PumpReceive())
            EnqueueAck();
    }

    private void ProcessReset(in ParsedTcpPacket segment)
    {
        switch (_state)
        {
            case ReliableTcpState.SynSent:
                if ((segment.Flags & TcpFlags.Ack) != 0 &&
                    segment.AcknowledgmentNumber == unchecked(_initialSequenceNumber + 1))
                    CloseByReset();
                return;

            case ReliableTcpState.SynRcvd:
                if (segment.SequenceNumber == _receiveSequence)
                    CloseByReset();
                return;

            case ReliableTcpState.Closed:
            case ReliableTcpState.Init:
                return;

            default:
                if (!IsPostHandshake(_state))
                    return;
                uint window = _window == 0 ? SynWindow : _window;
                uint offset = unchecked(segment.SequenceNumber - _receiveSequence);
                if (offset == 0)
                    CloseByReset();
                else if (offset < window)
                    EnqueueAck();
                return;
        }
    }

    private void CloseByReset()
    {
        _state = ReliableTcpState.Closed;
        _closedByReset = true;
        _closedGracefully = false;
        _sendBuffer.Clear();
        _sendBufferedBytes = 0;
        _receiveBuffer.Clear();
        _receiveBufferedBytes = 0;
        _outgoing.Clear();
    }

    private void ProcessAck(uint ack)
    {
        if (unchecked((int)(ack - _sendUna)) < 0 || unchecked((int)(ack - _sendSequence)) > 0)
            return;
        if (ack == _sendUna)
            return;

        int popped = 0;
        while (_sendBuffer.Count > 0 && unchecked((int)(ack - _sendBuffer[0].EndSequence)) >= 0)
        {
            SendUnit unit = _sendBuffer[0];
            _sendBuffer.RemoveAt(0);
            _sendBufferedBytes -= unit.Data.Length;
            _sendUna = unit.EndSequence;
            popped++;
            if (unit.IsFin)
                _localFinAcked = true;
        }
        if (popped == 0)
            return;

        if (_localFinAcked)
        {
            switch (_state)
            {
                case ReliableTcpState.FinWait1:
                    _state = ReliableTcpState.FinWait2;
                    break;
                case ReliableTcpState.Closing:
                case ReliableTcpState.LastAck:
                    _state = ReliableTcpState.Closed;
                    _closedGracefully = true;
                    break;
            }
        }
    }

    private void ProcessData(in ParsedTcpPacket segment, bool finFlag)
    {
        if (PumpReceive() && _remoteFinReceived)
        {
            _duplicateSegments++;
            EnqueueAck();
            return;
        }
        if (_remoteFinReceived)
        {
            _duplicateSegments++;
            EnqueueAck();
            return;
        }

        ReadOnlySpan<byte> payload = segment.Payload;
        uint sequence = segment.SequenceNumber;
        int offset = unchecked((int)(sequence - _receiveSequence));
        if (offset < 0)
        {
            long ahead = -(long)offset;
            long unitLength = payload.Length + (finFlag ? 1 : 0);
            if (ahead >= unitLength)
            {
                _duplicateSegments++;
                EnqueueAck();
                return;
            }
            if (ahead < payload.Length)
                payload = payload[(int)ahead..];
            else
                payload = ReadOnlySpan<byte>.Empty;
            sequence = _receiveSequence;
        }

        uint endSequence = unchecked(sequence + (uint)payload.Length + (finFlag ? 1u : 0u));
        for (int i = 0; i < _receiveBuffer.Count; i++)
        {
            ReceiveUnit existing = _receiveBuffer[i];
            if (unchecked((int)(sequence - existing.EndSequence)) < 0 &&
                unchecked((int)(existing.SequenceNumber - endSequence)) < 0)
            {
                if (existing.SequenceNumber == sequence && existing.EndSequence == endSequence)
                    _duplicateSegments++;
                else
                    _reassemblyDrops++;
                EnqueueAck();
                return;
            }
        }

        // A segment that starts at rcvNext is immediately deliverable when there is room
        // in the delivered-datagram queue, so it must be admitted even if out-of-order
        // data currently fills the reassembly bound; pumping it releases that data.
        // Only segments that will actually be held must fit the reassembly bound.
        bool mustBuffer = sequence != _receiveSequence ||
            (payload.Length > 0 && _received.Count >= _options.MaxDeliveredDatagrams);
        if (mustBuffer &&
            (_receiveBuffer.Count >= _options.MaxReceiveBufferedSegments ||
             payload.Length > _options.MaxReceiveBufferedBytes - _receiveBufferedBytes))
        {
            _reassemblyDrops++;
            EnqueueAck();
            return;
        }

        ReceiveUnit unit = new(sequence, payload.ToArray(), finFlag, endSequence);
        int index = _receiveBuffer.Count;
        while (index > 0 && unchecked((int)(sequence - _receiveBuffer[index - 1].SequenceNumber)) < 0)
            index--;
        _receiveBuffer.Insert(index, unit);
        _receiveBufferedBytes += payload.Length;
        if (sequence != _receiveSequence)
            _outOfOrderSegments++;
        if (payload.Length > 0)
        {
            _dataSegmentsReceived++;
            Arrived((uint)payload.Length);
        }
        PumpReceive();
        EnqueueAck();
    }

    private bool PumpReceive()
    {
        bool progressed = false;
        while (_receiveBuffer.Count > 0 && _receiveBuffer[0].SequenceNumber == _receiveSequence)
        {
            ReceiveUnit unit = _receiveBuffer[0];
            if (unit.Data.Length > 0 && _received.Count >= _options.MaxDeliveredDatagrams)
                break;
            _receiveBuffer.RemoveAt(0);
            _receiveBufferedBytes -= unit.Data.Length;
            if (unit.Data.Length > 0)
            {
                _receiveSequence = unchecked(_receiveSequence + (uint)unit.Data.Length);
                _received.Enqueue(unit.Data);
                _deliveredDatagrams++;
                _deliveredBytes += unit.Data.Length;
            }
            if (unit.IsFin)
            {
                _receiveSequence = unchecked(_receiveSequence + 1);
                MarkRemoteFin();
            }
            progressed = true;
            if (_remoteFinReceived)
                break;
        }
        return progressed;
    }

    private void MarkRemoteFin()
    {
        if (_remoteFinReceived)
            return;
        _remoteFinReceived = true;
        switch (_state)
        {
            case ReliableTcpState.Established:
                _state = ReliableTcpState.CloseWait;
                break;
            case ReliableTcpState.FinWait1:
                _state = _localFinAcked ? ReliableTcpState.Closed : ReliableTcpState.Closing;
                if (_state == ReliableTcpState.Closed)
                    _closedGracefully = true;
                break;
            case ReliableTcpState.FinWait2:
                _state = ReliableTcpState.Closed;
                _closedGracefully = true;
                break;
        }
        if (_receiveBuffer.Count > 0)
        {
            _receiveBuffer.Clear();
            _receiveBufferedBytes = 0;
        }
    }

    private void EnqueueAck()
    {
        _acksSent++;
        EnqueuePacket(BuildSegment(TcpFlags.Ack, ReadOnlySpan<byte>.Empty));
    }

    private void EnqueuePacket(byte[] packet)
    {
        if (_outgoing.Count >= _options.MaxOutgoingPackets)
        {
            _outgoingDrops++;
            return;
        }
        _outgoing.Enqueue(packet);
    }

    private byte[] BuildSegment(TcpFlags flags, ReadOnlySpan<byte> payload, uint? sequence = null)
    {
        bool syn = (flags & TcpFlags.Syn) != 0;
        TcpPacketSpec spec = new()
        {
            SourceAddress = _localAddress,
            DestinationAddress = _remoteAddress,
            SourcePort = _localPort,
            DestinationPort = _remotePort,
            SequenceNumber = sequence ?? _sendSequence,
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

    private sealed class SendUnit
    {
        public SendUnit(uint sequenceNumber, byte[] data, bool isFin, uint endSequence, TimeSpan now)
        {
            SequenceNumber = sequenceNumber;
            Data = data;
            IsFin = isFin;
            EndSequence = endSequence;
            LastSent = now;
            Transmissions = 1;
        }

        public uint SequenceNumber { get; }
        public byte[] Data { get; }
        public bool IsFin { get; }
        public uint EndSequence { get; }
        public TimeSpan LastSent { get; set; }
        public int Transmissions { get; set; }
    }

    private readonly struct ReceiveUnit
    {
        public ReceiveUnit(uint sequenceNumber, byte[] data, bool isFin, uint endSequence)
        {
            SequenceNumber = sequenceNumber;
            Data = data;
            IsFin = isFin;
            EndSequence = endSequence;
        }

        public uint SequenceNumber { get; }
        public byte[] Data { get; }
        public bool IsFin { get; }
        public uint EndSequence { get; }
    }

    private struct Offer
    {
        public int Scale;
        public bool Sack;
        public bool Timestamp;
    }
}
