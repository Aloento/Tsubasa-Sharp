using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Transport;

/// <summary>Latest v2 capabilities. Only these bits are ever offered or accepted.</summary>
public static class LatestCapabilities
{
    public const byte Version = 2;
    public const ulong CapPq = 1UL << 0;
    public const ulong Cap312 = 1UL << 15;
    public const ulong Offered = CapPq | Cap312;
    public const ulong Required = CapPq | Cap312;
}

/// <summary>A validated raw IPv4/IPv6 datagram with the addresses in its IP header.</summary>
public sealed record RawIpDatagram(IPAddress Source, IPAddress Destination, byte[] Payload);

internal static class RawIp
{
    public static bool TryParse(ReadOnlySpan<byte> packet, out IPAddress source, out IPAddress destination)
    {
        source = IPAddress.None;
        destination = IPAddress.None;
        if (packet.Length < 20) return false;
        int version = packet[0] >> 4;
        if (version == 4)
        {
            int headerLength = (packet[0] & 0x0F) * 4;
            if (headerLength < 20 || headerLength > packet.Length) return false;
            int total = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
            if (total < headerLength || total != packet.Length) return false;
            source = new IPAddress(packet.Slice(12, 4));
            destination = new IPAddress(packet.Slice(16, 4));
            return true;
        }
        if (version == 6)
        {
            if (packet.Length < 40) return false;
            int payload = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
            if (payload + 40 != packet.Length) return false;
            source = new IPAddress(packet.Slice(8, 16));
            destination = new IPAddress(packet.Slice(24, 16));
            return true;
        }
        return false;
    }
}

/// <summary>
/// One latest upstream v2 session after the plain-UDP handshake: phase-0 PQ exchange (ML-KEM-768
/// symbols), phase-1 AEAD packets with Cap312 short headers, FEC/HARQ and reorder, carrying opaque
/// raw IPv4/IPv6 app datagrams as DATA/FRAG frames. No legacy or private machinery exists here.
/// Not thread-safe: the owning client/server serializes all calls.
/// </summary>
internal sealed class LatestSession : IDisposable
{
    private sealed class Declaration
    {
        public required byte[] Value { get; init; }
        public bool Acked { get; set; }
    }

    private readonly TransportOptions _options;
    private readonly bool _isClient;
    private readonly PacketLayer _layer;
    private readonly PqExchange _pq;
    private readonly FecSender? _fecSender;
    private readonly FecReceiver? _fecReceiver;
    private readonly ReorderQueue? _reorder;
    private readonly FragmentBuffer _fragments = new();
    private readonly DateTime _epoch;
    private readonly TimeSpan _rtt;
    private readonly Counters _counters = new();
    private readonly List<RawIpDatagram> _ready = new();
    private readonly Dictionary<byte, Declaration> _declarations = new();
    private readonly Dictionary<byte, ushort> _appliedVersions = new();
    private readonly HashSet<(byte Tag, ushort Version)> _seenToAck = new();
    private readonly List<InnerPrefix> _clientPrefixes = new();
    private readonly List<InnerPrefix> _peerV4 = new();
    private readonly List<InnerPrefix> _peerV6 = new();
    private byte[]? _chain;
    private List<byte[]>? _sink;
    private uint _nextSeq;
    private ushort _nextMsgId;
    private uint _fecAnchor;
    private bool _hasFecAnchor;
    private uint _peerSent;
    private bool _peerHarq;
    private ulong _recvHighCounter;
    private ulong _recvPackets;
    private ulong _recvBytes;
    private DateTime _recvHighAt;
    private bool _reportWanted;
    private DateTime _pqStartedAt;
    private DateTime _pqNextTickAt;
    private DateTime _lastSendAt;
    private DateTime _lastReceiveAt;
    private DateTime _lastFieldsSent = DateTime.MinValue;
    private long _reportedSkipped;
    private long _reportedLate;
    private long _reportedFecRecovered;
    private bool _closed;
    private bool _disposed;
    private string? _faultReason;

    public LatestSession(byte[] psk, bool isClient, uint sessionId, byte[] ephC, byte[] ephS, byte[] x25519SharedSecret,
        ulong localCapabilities, ulong peerCapabilities, TransportOptions options, DateTime now, TimeSpan roundTrip)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if ((localCapabilities & ~LatestCapabilities.Offered) != 0)
            throw new ArgumentException("local capabilities may only be CapPq and Cap312", nameof(localCapabilities));
        ulong shared = localCapabilities & peerCapabilities;
        if ((shared & LatestCapabilities.Required) != LatestCapabilities.Required)
            throw new InvalidOperationException("peer does not offer the required latest capabilities (CapPq and Cap312)");
        _options = options;
        _isClient = isClient;
        _epoch = now;
        _rtt = roundTrip > TimeSpan.Zero ? roundTrip : TimeSpan.FromMilliseconds(100);
        _lastSendAt = now;
        _lastReceiveAt = now;
        _pqStartedAt = now;
        _pqNextTickAt = now + PqWait();
        InitialKeyMaterial initial = SessionKeySchedule.DeriveInitial(psk, x25519SharedSecret, ephC, ephS, LatestCapabilities.Version, shared);
        _chain = initial.Chain ?? throw new InvalidOperationException("latest key schedule returned no chain key");
        _layer = new PacketLayer(sessionId, isClient, shortHeaders: true);
        _layer.SetInitialKeys(initial.ClientToServer, initial.ServerToClient);
        _pq = new PqExchange(isClient);
        _fecSender = options.FecEnabled ? new FecSender(options.FecGeneration, options.FecRepairs, options.FecFlushInterval, options.HarqEnabled) : null;
        _fecReceiver = options.FecEnabled ? new FecReceiver(options.HarqEnabled) : null;
        _reorder = options.ReorderEnabled ? new ReorderQueue(options.ReorderDepth, options.ReorderHold, TimeSpan.FromSeconds(1)) : null;
    }

    public uint SessionId => _layer.SessionId;
    public bool IsClient => _isClient;
    public bool IsEstablished => _pq.Done;
    public bool IsClosed => _closed;
    public string? FaultReason => _faultReason;
    public TransportOptions Options => _options;
    public IReadOnlyList<InnerPrefix> ClientPrefixes => _clientPrefixes;
    public IReadOnlyList<InnerPrefix> PeerPrefixes => _isClient ? ConcatPeerPrefixes() : _clientPrefixes;

    private IReadOnlyList<InnerPrefix> ConcatPeerPrefixes()
    {
        var all = new List<InnerPrefix>(_peerV4.Count + _peerV6.Count);
        all.AddRange(_peerV4);
        all.AddRange(_peerV6);
        return all;
    }

    private TimeSpan PqWait()
    {
        double ms = Math.Clamp(_rtt.TotalMilliseconds * 1.25 + 20, 60, 1000);
        return TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>Client only: starts the PQ exchange and returns the first phase-0 KEM datagrams.</summary>
    public List<byte[]> Begin(DateTime now)
    {
        var sink = new List<byte[]>();
        _sink = sink;
        try
        {
            if (_closed || !_pq.IsInitiator || _pq.Begun) return sink;
            _pqStartedAt = now;
            _pqNextTickAt = now + PqWait();
            List<byte[]>? frames = _pq.Initiate();
            if (frames != null) SendKemFrames(frames);
            return sink;
        }
        finally { _sink = null; }
    }

    /// <summary>Opens one received UDP datagram, advances the session and returns any reply datagrams.</summary>
    public List<byte[]> HandleDatagram(byte[] wire, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(wire);
        var sink = new List<byte[]>();
        _sink = sink;
        try
        {
            if (_closed) return sink;
            OpenResult open = _layer.TryOpen(wire, out int phase, out ulong counter, out byte[]? plaintext);
            if (open == OpenResult.Ok && plaintext != null)
            {
                _lastReceiveAt = now;
                Counters.Inc(ref _counters.DatagramsReceived);
                Counters.Add(ref _counters.BytesReceived, wire.Length);
                RecordReceived(counter, wire.Length, now);
                if (!_pq.Done)
                {
                    if (phase != 0) Counters.Inc(ref _counters.WrongPhaseRejected);
                    else ProcessPhase0(plaintext, now);
                }
                else if (phase != 1)
                {
                    Counters.Inc(ref _counters.WrongPhaseRejected);
                }
                else
                {
                    ProcessPhase1(plaintext, now);
                }
                if (!_closed && _pq.Done && _seenToAck.Count > 0) SendPhase1Frame(FrameCodec.BuildNone(), now);
                if (!_closed && _pq.Done && _reportWanted) SendReport(now);
            }
            else
            {
                switch (open)
                {
                    case OpenResult.AuthFailed: Counters.Inc(ref _counters.AuthFailures); break;
                    case OpenResult.Replay: Counters.Inc(ref _counters.ReplayRejected); break;
                    case OpenResult.WrongPhase: Counters.Inc(ref _counters.WrongPhaseRejected); break;
                }
            }
            return sink;
        }
        finally
        {
            _sink = null;
            SyncDeferredCounters();
        }
    }

    /// <summary>Sends one opaque raw IPv4/IPv6 datagram, fragmenting it over FRAG when it does not fit one DATA frame.</summary>
    public List<byte[]> SendRawIp(byte[] rawIp, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(rawIp);
        var sink = new List<byte[]>();
        _sink = sink;
        try
        {
            if (_closed) throw new InvalidOperationException("session is closed" + (_faultReason != null ? ": " + _faultReason : ""));
            if (!_pq.Done) throw new InvalidOperationException("session is not established (post-quantum exchange pending)");
            if (!RawIp.TryParse(rawIp, out _, out _)) throw new ArgumentException("payload is not a valid raw IPv4/IPv6 datagram", nameof(rawIp));
            if (rawIp.Length > ushort.MaxValue) throw new ArgumentException("raw IP datagram exceeds 65535 bytes", nameof(rawIp));
            SendRawIpCore(rawIp, now);
            return sink;
        }
        finally
        {
            _sink = null;
            SyncDeferredCounters();
        }
    }

    private void SendRawIpCore(byte[] rawIp, DateTime now)
    {
        int pending = PendingFieldsSize();
        int outer = _layer.CurrentOverhead;
        bool fec = _fecSender != null;
        bool shortHeaders = _layer.ShortHeaders;
        int fecOverhead = fec ? (shortHeaders ? FrameTypes.ShortFecDataHeaderSize : FrameTypes.FecDataHeaderSize) : 0;
        int overhead = outer + fecOverhead + pending;
        int dataHeader = shortHeaders ? FrameTypes.ShortDataHeaderSize : FrameTypes.DataHeaderSize;
        int dataBudget = _options.MaxWireDatagram - overhead - dataHeader;
        if (dataBudget < 1) dataBudget = _options.MaxWireDatagram - outer - fecOverhead - dataHeader;
        int fragBudget = _options.MaxWireDatagram - overhead - FrameTypes.FragHeaderSize;
        if (fragBudget < 1) fragBudget = _options.MaxWireDatagram - outer - fecOverhead - FrameTypes.FragHeaderSize;
        if (dataBudget < 1 || fragBudget < 1) throw new InvalidOperationException("MaxWireDatagram is too small for latest frame headers");
        uint seq = _nextSeq++;
        if (rawIp.Length <= dataBudget)
        {
            if (fec)
            {
                byte[] inner = FrameCodec.BuildData(seq, rawIp, shortForm: shortHeaders);
                Counters.Inc(ref _counters.DataFramesSent);
                SendDataBearing(inner, now);
            }
            else
            {
                byte[] frame = FrameCodec.BuildData(seq, rawIp, shortForm: true);
                Counters.Inc(ref _counters.DataFramesSent);
                SendPhase1Frame(frame, now);
            }
            return;
        }
        ushort messageId = _nextMsgId++;
        int offset = 0;
        int total = rawIp.Length;
        while (offset < total)
        {
            int length = Math.Min(fragBudget, total - offset);
            byte[] inner = FrameCodec.BuildFrag(messageId, seq, offset, total, rawIp.AsSpan(offset, length));
            Counters.Inc(ref _counters.FragFramesSent);
            if (fec) SendDataBearing(inner, now);
            else SendPhase1Frame(inner, now);
            offset += length;
        }
    }

    private void SendDataBearing(byte[] innerLongFrame, DateTime now)
    {
        FecSender? sender = _fecSender;
        if (sender == null)
        {
            SendPhase1Frame(innerLongFrame, now);
            return;
        }
        int before = sender.NextGeneration;
        List<FecRepairItem> repairs = sender.AddSource(innerLongFrame, now, out uint generation, out int index);
        int sealedCount = sender.NextGeneration - before;
        if (sealedCount > 0) Counters.Add(ref _counters.FecFlushes, sealedCount);
        byte[] frame = FrameCodec.BuildFecData(generation, index, innerLongFrame, shortForm: _layer.ShortHeaders);
        Counters.Inc(ref _counters.FecSourcesSent);
        SendPhase1Frame(frame, now);
        SendRepairs(repairs, now);
    }

    private void SendRepairs(List<FecRepairItem> items, DateTime now)
    {
        foreach (FecRepairItem item in items)
        {
            bool shortForm = _layer.ShortHeaders && item.Ordinal >= 0 && item.Ordinal <= 255;
            byte[] frame = FrameCodec.BuildFecRepair(item.Generation, item.K, item.Ordinal, item.Seed, item.Coded, shortForm);
            Counters.Inc(ref _counters.FecRepairsSent);
            SendPhase1Frame(frame, now);
        }
    }

    /// <summary>Runs timers: PQ retransmission, FEC flush, HARQ NACKs, reorder release, declarations, keepalive, idle.</summary>
    public List<byte[]> Tick(DateTime now)
    {
        var sink = new List<byte[]>();
        _sink = sink;
        try
        {
            if (_closed) return sink;
            if (!_pq.Done)
            {
                if (now - _pqStartedAt > TimeSpan.FromSeconds(8))
                {
                    Fault("post-quantum exchange timed out");
                    return sink;
                }
                if (_pq.IsInitiator && _pq.Begun && now >= _pqNextTickAt)
                {
                    List<byte[]>? frames = _pq.Tick();
                    if (frames != null) SendKemFrames(frames);
                    _pqNextTickAt = now + PqWait();
                }
                return sink;
            }
            if (_fecSender != null)
            {
                int before = _fecSender.NextGeneration;
                List<FecRepairItem> repairs = _fecSender.Tick(now);
                int sealedCount = _fecSender.NextGeneration - before;
                if (sealedCount > 0) Counters.Add(ref _counters.FecFlushes, sealedCount);
                SendRepairs(repairs, now);
            }
            if (_fecReceiver != null && _options.HarqEnabled && _peerHarq)
            {
                List<NackEntry> nacks = _fecReceiver.Tick(now, _rtt);
                for (int i = 0; i < nacks.Count; i += 32)
                {
                    int count = Math.Min(32, nacks.Count - i);
                    byte[] frame = FrameCodec.BuildNack(CollectionsMarshal.AsSpan(nacks.GetRange(i, count)));
                    Counters.Add(ref _counters.NacksSent, count);
                    SendPhase1Frame(frame, now);
                }
            }
            if (_reorder != null) _reorder.Release(now - _epoch, EmitAfterReorder);
            if ((_seenToAck.Count > 0 || HasUnackedDeclarations()) && now - _lastFieldsSent >= TimeSpan.FromMilliseconds(25))
                SendPhase1Frame(FrameCodec.BuildNone(), now);
            if (_options.KeepaliveInterval > TimeSpan.Zero && now - _lastSendAt >= _options.KeepaliveInterval)
            {
                Counters.Inc(ref _counters.KeepalivesSent);
                SendPhase1Frame(FrameCodec.BuildKeepalive(), now);
            }
            if (now - _lastReceiveAt > _options.SessionIdleTimeout) Fault("session idle timeout");
            return sink;
        }
        finally
        {
            _sink = null;
            SyncDeferredCounters();
        }
    }

    /// <summary>Removes and returns the in-order, validated raw-IP datagrams ready for the app/gateway.</summary>
    public List<RawIpDatagram> TakeReady()
    {
        var result = new List<RawIpDatagram>(_ready);
        _ready.Clear();
        return result;
    }

    public TransportCounters Statistics()
    {
        SyncDeferredCounters();
        return _counters.Snapshot();
    }

    private void SyncDeferredCounters()
    {
        if (_reorder != null)
        {
            long skipped = _reorder.Skipped;
            if (skipped != _reportedSkipped)
            {
                Counters.Add(ref _counters.ReorderSkipped, skipped - _reportedSkipped);
                _reportedSkipped = skipped;
            }
            long late = _reorder.LateDelivered;
            if (late != _reportedLate)
            {
                Counters.Add(ref _counters.ReorderLateDelivered, late - _reportedLate);
                _reportedLate = late;
            }
        }
        if (_fecReceiver != null)
        {
            long recovered = _fecReceiver.Recovered;
            if (recovered != _reportedFecRecovered)
            {
                Counters.Add(ref _counters.FecRecovered, recovered - _reportedFecRecovered);
                _reportedFecRecovered = recovered;
            }
        }
    }

    private void Fault(string reason)
    {
        if (_closed) return;
        _closed = true;
        _faultReason = reason;
    }

    /// <summary>Stops the session locally (no wire message).</summary>
    public void Close() => _closed = true;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closed = true;
        _layer.Dispose();
        _ready.Clear();
        _fragments.Clear();
    }

    private void SendPhase1Frame(byte[] frame, DateTime now)
    {
        if (_sink == null) throw new InvalidOperationException("no outgoing sink is active");
        byte[] withFields = AttachFields(frame, now);
        byte[] wire = _layer.Seal(1, withFields);
        Counters.Inc(ref _counters.DatagramsSent);
        Counters.Add(ref _counters.BytesSent, wire.Length);
        _sink.Add(wire);
        _lastSendAt = now;
    }

    private void SendKemFrames(List<byte[]> frames)
    {
        if (_sink == null) throw new InvalidOperationException("no outgoing sink is active");
        foreach (byte[] frame in frames)
        {
            byte[] plain;
            if (_layer.ShortHeaders)
            {
                plain = new byte[frame.Length + 4];
                frame.CopyTo(plain, 0);
            }
            else
            {
                plain = frame;
            }
            byte[] wire = _layer.Seal(0, plain);
            Counters.Inc(ref _counters.DatagramsSent);
            Counters.Add(ref _counters.BytesSent, wire.Length);
            _sink.Add(wire);
        }
    }

    private int PendingFieldsSize()
    {
        int size = 0;
        foreach (Declaration declaration in _declarations.Values)
            if (!declaration.Acked) size += 2 + declaration.Value.Length;
        if (_seenToAck.Count > 0) size += 2 + 3 * _seenToAck.Count;
        if (size > 0) size += 2;
        return size;
    }

    private bool HasUnackedDeclarations()
    {
        foreach (Declaration declaration in _declarations.Values)
            if (!declaration.Acked) return true;
        return false;
    }

    private byte[] AttachFields(byte[] frame, DateTime now)
    {
        if (_declarations.Count == 0 && _seenToAck.Count == 0) return frame;
        var fields = new List<byte>();
        foreach (var pair in _declarations)
        {
            if (pair.Value.Acked) continue;
            FieldCodec.Append(fields, pair.Key, pair.Value.Value);
        }
        bool hadSeen = false;
        if (_seenToAck.Count > 0)
        {
            var seen = new List<(byte Tag, ushort Version)>(_seenToAck);
            FieldCodec.Append(fields, FieldTags.Seen, FieldCodec.BuildSeen(seen));
            hadSeen = true;
        }
        if (fields.Count == 0) return frame;
        if (frame.Length + fields.Count + 2 > _options.MaxWireDatagram) return frame;
        byte[] joined = FrameCodec.JoinFields(frame, fields.ToArray());
        if (hadSeen) _seenToAck.Clear();
        _lastFieldsSent = now;
        return joined;
    }

    private void AddDeclaration(byte tag, byte[] value)
    {
        _declarations[tag] = new Declaration { Value = value };
    }

    private void InitializeDeclarations()
    {
        if (_declarations.Count > 0) return;
        if (_options.FecEnabled) AddDeclaration(FieldTags.Fec, FieldCodec.BuildFecValue(_options.FecRepairs, _options.HarqEnabled));
        if (_isClient)
        {
            var v4 = new List<InnerPrefix>();
            var v6 = new List<InnerPrefix>();
            foreach (InnerPrefix prefix in _options.InnerPrefixes)
            {
                if (prefix.Address.AddressFamily == AddressFamily.InterNetwork) v4.Add(prefix);
                else v6.Add(prefix);
            }
            AddAddressDeclaration(FieldTags.Addrs4, v4, AddressFamily.InterNetwork);
            AddAddressDeclaration(FieldTags.Addrs6, v6, AddressFamily.InterNetworkV6);
        }
    }

    private void AddAddressDeclaration(byte tag, List<InnerPrefix> prefixes, AddressFamily family)
    {
        if (prefixes.Count == 0) return;
        byte[] body = FieldCodec.BuildAddressPayload(prefixes, family);
        var value = new byte[2 + body.Length];
        BinaryPrimitives.WriteUInt16BigEndian(value, FieldCodec.DeclarationVersion);
        body.CopyTo(value.AsSpan(2));
        AddDeclaration(tag, value);
    }

    private void InstallUpgrade(PqReceipt receipt, DateTime now)
    {
        if (_chain == null) return;
        if (receipt.SharedSecret == null || receipt.Transcript == null)
        {
            Fault("post-quantum exchange completed without key material");
            return;
        }
        UpgradedKeyMaterial upgraded = SessionKeySchedule.DeriveUpgradedFromTranscript(_chain, receipt.SharedSecret, receipt.Transcript);
        _layer.SetUpgradedKeys(upgraded.ClientToServer, upgraded.ServerToClient);
        _chain = null;
        InitializeDeclarations();
        _lastFieldsSent = now - TimeSpan.FromMilliseconds(25);
    }

    private void ProcessPhase0(byte[] plaintext, DateTime now)
    {
        if (!FrameCodec.TryParse(plaintext, wantsReport: false, shortAllowed: true, dataAnchor: _peerSent, fecAnchor: _fecAnchor, out ParsedFrame? frame) || frame == null)
        {
            Counters.Inc(ref _counters.MalformedFrames);
            return;
        }
        if (frame.Kind != FrameKind.Kem)
        {
            Counters.Inc(ref _counters.WrongPhaseRejected);
            return;
        }
        PqReceipt receipt = _pq.Handle(frame.KemKind, frame.KemN, frame.KemIdx, frame.KemSeed, frame.KemData);
        if (receipt.Failed)
        {
            Fault("post-quantum exchange failed: " + receipt.Error);
            return;
        }
        if (receipt.Upgrade) InstallUpgrade(receipt, now);
        if (_closed) return;
        if (receipt.InitialFrames.Count > 0) SendKemFrames(receipt.InitialFrames);
        foreach (byte[] confirmation in receipt.Phase1Frames) SendPhase1Frame(confirmation, now);
    }

    private void ProcessPhase1(byte[] plaintext, DateTime now)
    {
        if (!FrameCodec.TrySplitPlaintext(plaintext, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> fields))
        {
            Counters.Inc(ref _counters.MalformedFrames);
            return;
        }
        bool wantsReport = (plaintext[0] & FrameTypes.FlagWant) != 0;
        if (!FrameCodec.TryParse(body, wantsReport: wantsReport, shortAllowed: true, dataAnchor: _peerSent, fecAnchor: _fecAnchor, out ParsedFrame? frame) || frame == null)
        {
            Counters.Inc(ref _counters.MalformedFrames);
            return;
        }
        if (frame.WantsReport) _reportWanted = true;
        if (fields.Length > 0) ProcessFields(fields, now);
        if (_closed) return;
        switch (frame.Kind)
        {
            case FrameKind.Data:
                Counters.Inc(ref _counters.DataFramesReceived);
                DeliverApp(frame.Seq, frame.Data, now);
                break;
            case FrameKind.Frag:
                Counters.Inc(ref _counters.FragFramesReceived);
                if (_fragments.TryPush(frame, out byte[]? message) && message != null)
                {
                    Counters.Inc(ref _counters.FragsReassembled);
                    DeliverApp(frame.Seq, message, now);
                }
                break;
            case FrameKind.FecData:
                Counters.Inc(ref _counters.FecSourcesReceived);
                NoteFecAnchor(frame.FecGeneration);
                if (_fecReceiver != null) _fecReceiver.HandleSource(frame.FecGeneration, frame.FecIndex, frame.Data, now, inner => RouteInner(inner, now));
                else RouteInner(frame.Data, now);
                break;
            case FrameKind.FecRepair:
                Counters.Inc(ref _counters.FecRepairsReceived);
                NoteFecAnchor(frame.FecGeneration);
                _fecReceiver?.HandleRepair(frame.FecGeneration, frame.FecK, frame.FecE, frame.FecSeed, frame.Coded, now, inner => RouteInner(inner, now));
                break;
            case FrameKind.Nack:
                Counters.Inc(ref _counters.NacksReceived);
                if (_fecSender != null && _options.HarqEnabled)
                {
                    List<FecRepairItem> repairs = _fecSender.AnswerNack(frame.Nacks, now);
                    Counters.Add(ref _counters.HarqRepairsSent, repairs.Count);
                    SendRepairs(repairs, now);
                }
                else
                {
                    Counters.Add(ref _counters.HarqRequestsIgnored, frame.Nacks.Length);
                }
                break;
            case FrameKind.None:
            case FrameKind.Keepalive:
            case FrameKind.Kem:
            default:
                break;
        }
    }

    private void RouteInner(byte[] inner, DateTime now)
    {
        if (!FrameCodec.TryParse(inner, wantsReport: false, shortAllowed: _layer.ShortHeaders, dataAnchor: _peerSent, fecAnchor: _fecAnchor, out ParsedFrame? frame) || frame == null)
        {
            Counters.Inc(ref _counters.MalformedFrames);
            return;
        }
        switch (frame.Kind)
        {
            case FrameKind.Data:
                Counters.Inc(ref _counters.DataFramesReceived);
                DeliverApp(frame.Seq, frame.Data, now);
                break;
            case FrameKind.Frag:
                Counters.Inc(ref _counters.FragFramesReceived);
                if (_fragments.TryPush(frame, out byte[]? message) && message != null)
                {
                    Counters.Inc(ref _counters.FragsReassembled);
                    DeliverApp(frame.Seq, message, now);
                }
                break;
        }
    }

    private void NoteFecAnchor(uint generation)
    {
        if (!_hasFecAnchor || unchecked((int)(generation - _fecAnchor)) > 0)
        {
            _fecAnchor = generation;
            _hasFecAnchor = true;
        }
    }

    private void RecordReceived(ulong counter, int wireLength, DateTime now)
    {
        _recvPackets++;
        _recvBytes += (ulong)wireLength;
        if (_recvPackets == 1 || unchecked((long)(counter - _recvHighCounter)) > 0)
        {
            _recvHighCounter = counter;
            _recvHighAt = now;
        }
    }

    /// <summary>Answers the peer's FlagWant question with the latest FieldReport for path 0.</summary>
    private void SendReport(DateTime now)
    {
        if (!_reportWanted) return;
        _reportWanted = false;
        long receivedAt = Math.Max(0, (_recvHighAt - _epoch).Ticks / 10);
        long held = Math.Clamp((now - _recvHighAt).Ticks / 10, 0, uint.MaxValue);
        byte[] value = FieldCodec.BuildReport(0, _recvHighCounter, _recvPackets, _recvBytes, (ulong)receivedAt, (uint)held);
        var fields = new List<byte>(FieldCodec.ReportLength + 2);
        FieldCodec.Append(fields, FieldTags.Report, value);
        byte[] joined = FrameCodec.JoinFields(FrameCodec.BuildNone(), fields.ToArray());
        byte[] wire = _layer.Seal(1, joined);
        Counters.Inc(ref _counters.DatagramsSent);
        Counters.Add(ref _counters.BytesSent, wire.Length);
        _sink!.Add(wire);
        _lastSendAt = now;
        _lastFieldsSent = now;
    }

    private void DeliverApp(uint seq, byte[] payload, DateTime now)
    {
        int delta = unchecked((int)(seq + 1 - _peerSent));
        if (delta > 0) _peerSent = unchecked(_peerSent + (uint)delta);
        if (_reorder != null) _reorder.Push(seq, payload, now - _epoch, EmitAfterReorder);
        else EmitAfterReorder(payload);
    }

    private void EmitAfterReorder(byte[] payload)
    {
        if (!RawIp.TryParse(payload, out IPAddress source, out IPAddress destination))
        {
            Counters.Inc(ref _counters.MalformedFrames);
            return;
        }
        if (!_isClient && _options.RequireDeclaredSource)
        {
            bool match = false;
            foreach (InnerPrefix prefix in _clientPrefixes)
            {
                if (prefix.Contains(source)) { match = true; break; }
            }
            if (!match)
            {
                Counters.Inc(ref _counters.PolicyDropped);
                return;
            }
        }
        _ready.Add(new RawIpDatagram(source, destination, payload));
    }

    private void ProcessFields(ReadOnlySpan<byte> fieldBytes, DateTime now)
    {
        var items = new List<FieldItem>();
        if (!FieldCodec.TryReadAll(fieldBytes, items))
        {
            Counters.Inc(ref _counters.MalformedFrames);
            return;
        }
        foreach (FieldItem item in items)
        {
            if (item.Tag == FieldTags.Seen)
            {
                var seen = new List<(byte Tag, ushort Version)>();
                if (!FieldCodec.TryParseSeen(item.Value, seen))
                {
                    Counters.Inc(ref _counters.MalformedFrames);
                    continue;
                }
                foreach (var (tag, version) in seen)
                {
                    if (_declarations.TryGetValue(tag, out Declaration? declaration))
                    {
                        if (version >= FieldCodec.DeclarationVersion) declaration.Acked = true;
                    }
                }
                continue;
            }
            if (item.Tag < 0x10) continue;
            if (!FieldCodec.TryGetVersioned(item.Value, out ushort declarationVersion, out _))
            {
                Counters.Inc(ref _counters.MalformedFrames);
                continue;
            }
            _seenToAck.Add((item.Tag, declarationVersion));
            if (_appliedVersions.TryGetValue(item.Tag, out ushort previous) && declarationVersion <= previous) continue;
            switch (item.Tag)
            {
                case FieldTags.Fec:
                    if (FieldCodec.TryParseFec(item.Value, out int redundancy, out int _, out byte flags))
                        ApplyFecDeclaration(redundancy, flags);
                    else
                        Counters.Inc(ref _counters.MalformedFrames);
                    break;
                case FieldTags.Addrs4:
                    ApplyAddressDeclaration(item.Value, AddressFamily.InterNetwork);
                    break;
                case FieldTags.Addrs6:
                    ApplyAddressDeclaration(item.Value, AddressFamily.InterNetworkV6);
                    break;
            }
            _appliedVersions[item.Tag] = declarationVersion;
        }
        _ = now;
    }

    private void ApplyFecDeclaration(int redundancy, byte flags)
    {
        bool harq = (flags & FieldCodec.FecFlagHarq) != 0;
        _peerHarq = harq;
        if (_fecSender == null) return;
        if ((flags & FieldCodec.FecFlagKeep) != 0)
        {
            int clamped = Math.Min(redundancy, _options.FecGeneration);
            _fecSender.SetPeerRedundancy(Math.Max(_fecSender.RequestedRedundancy, clamped), harq);
        }
        else
        {
            _fecSender.SetPeerRedundancy(redundancy, harq);
        }
    }

    private void ApplyAddressDeclaration(ReadOnlySpan<byte> value, AddressFamily family)
    {
        var parsed = new List<InnerPrefix>();
        if (!FieldCodec.TryParseAddresses(value, family, parsed))
        {
            Counters.Inc(ref _counters.MalformedFrames);
            return;
        }
        if (_isClient)
        {
            List<InnerPrefix> target = family == AddressFamily.InterNetwork ? _peerV4 : _peerV6;
            target.Clear();
            target.AddRange(parsed);
            return;
        }
        int otherCount = family == AddressFamily.InterNetwork ? _peerV6.Count : _peerV4.Count;
        if (parsed.Count + otherCount > _options.MaxDeclaredPrefixesPerClient)
        {
            Counters.Add(ref _counters.PolicyDropped, parsed.Count);
            return;
        }
        if (_options.AllowedClientPrefixes != null)
        {
            foreach (InnerPrefix prefix in parsed)
            {
                bool allowed = false;
                foreach (InnerPrefix candidate in _options.AllowedClientPrefixes)
                {
                    if (candidate.Address.AddressFamily == family && candidate.Contains(prefix.Address))
                    {
                        allowed = true;
                        break;
                    }
                }
                if (!allowed)
                {
                    Counters.Add(ref _counters.PolicyDropped, parsed.Count);
                    return;
                }
            }
        }
        List<InnerPrefix> accepted = family == AddressFamily.InterNetwork ? _peerV4 : _peerV6;
        accepted.Clear();
        accepted.AddRange(parsed);
        _clientPrefixes.Clear();
        _clientPrefixes.AddRange(_peerV4);
        _clientPrefixes.AddRange(_peerV6);
    }
}
