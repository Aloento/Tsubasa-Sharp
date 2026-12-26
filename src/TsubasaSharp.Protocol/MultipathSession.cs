using System.Diagnostics;
using System.Net;

namespace TsubasaSharp.Protocol;

/// <summary>How a multipath session chooses the next path for traffic.</summary>
public enum PathScheduleMode
{
    /// <summary>Spread packets over every usable open path in rotation.</summary>
    RoundRobin,
    /// <summary>Prefer the usable path with the lowest measured round-trip time.</summary>
    LowestRtt,
}

/// <summary>Configuration for <see cref="MultipathSession"/>. All declared values are optional.</summary>
public sealed class MultipathOptions
{
    /// <summary>Number of paths opened locally at construction (path 0 through LocalPathCount - 1).</summary>
    public int LocalPathCount { get; init; } = 1;
    /// <summary>Maximum paths carrying traffic at once advertised to the peer; 0 means unlimited.</summary>
    public byte? CarryPaths { get; init; }
    /// <summary>Server listen ports advertised to a peer that declared a carry limit.</summary>
    public IReadOnlyList<ushort>? ListenPorts { get; init; }
    /// <summary>Ask the peer to report every this many microseconds while our datagrams arrive; 0 disables the declaration.</summary>
    public uint DeclareReportIntervalMicros { get; init; }
    public PathScheduleMode Schedule { get; init; } = PathScheduleMode.RoundRobin;
    /// <summary>Send a keepalive on an open path that has been silent for this long.</summary>
    public long KeepaliveIdleMicros { get; init; } = 5_000_000;
    /// <summary>Ask for a report with a want flag when no peer report arrived for this long.</summary>
    public long ProbeIntervalMicros { get; init; } = 500_000;
    /// <summary>Minimum spacing between control datagrams that only carry declarations.</summary>
    public long DeclarationRetryMicros { get; init; } = 100_000;
    /// <summary>Periodically ask a hops-capable peer for its hop reports; 0 disables automatic requests.</summary>
    public uint HopsRequestIntervalMicros { get; init; }
    /// <summary>Provides this end's hop reports. Only consulted when the session advertised capability bit Hops.</summary>
    public Func<IReadOnlyList<HopReport>>? HopsProvider { get; init; }
}

/// <summary>A sealed tunnel datagram and the path it was scheduled on.</summary>
public readonly record struct SealedPathPacket(byte[] Wire, byte Path, DataPacketHeader Header, bool HasFields);

/// <summary>Point-in-time view of one path's counters, address and health.</summary>
public readonly record struct PathStatus(
    byte Id,
    bool LocalOpen,
    bool RemoteOpen,
    IPEndPoint? RemoteEndpoint,
    ulong HighestCounter,
    ulong PacketsReceived,
    ulong BytesReceived,
    ulong SentPackets,
    ulong SentBytes,
    long RttMicros,
    double Loss,
    bool IsDead,
    int AddressGeneration,
    long LastSendMicros,
    long LastReceiveMicros,
    bool ReportOwed,
    ulong PeerReportedCounter,
    ulong PeerReportedPackets,
    ulong PeerReportedBytes)
{
    public bool IsOpen => LocalOpen || RemoteOpen;
}

/// <summary>
/// Multipath and mobility state for one <see cref="Session"/>. It learns a
/// remote endpoint per path only from the newest authenticated counter on that
/// path, schedules outgoing frames across open paths, generates and consumes
/// path reports, and manages carries, port lists, report-interval declarations,
/// hop reports and session-placement declarations. Path 0 works with or without
/// declarations; unknown fields are ignored by design.
/// </summary>
public sealed class MultipathSession
{
    public const int DefaultFieldRoom = 240;
    public const int MaxSendHistoryPerPath = 512;

    private sealed class PathState
    {
        public byte Id;
        public bool LocalOpen;
        public bool RemoteOpen;
        public IPEndPoint? Remote;
        public bool HasReceived;
        public ulong HighestCounter;
        public long HighestArrivalMicros;
        public ulong PacketsReceived;
        public ulong BytesReceived;
        public long LastReportSentMicros = -1;
        public bool ReportOwed;
        public ulong SentPackets;
        public ulong SentBytes;
        public long LastSendMicros = -1;
        public long LastReceiveMicros = -1;
        public long LastProbeMicros;
        public bool OpenedKeepaliveSent;
        public List<(ulong Counter, long Micros)> SendHistory = new();
        public ulong PeerReportedCounter;
        public ulong PeerReportedPackets;
        public ulong PeerReportedBytes;
        public bool HasPeerReport;
        public long LastPeerReportMicros = -1;
        public long RttMicros = -1;
        public double Loss;
        public int LossSamples;
        public ulong SentPacketsAtLastReport;
        public int AddressGeneration;
    }

    private static readonly Func<long> DefaultClock = static () =>
        (long)(Stopwatch.GetTimestamp() * (1_000_000.0 / Stopwatch.Frequency));

    private readonly object _gate = new();
    private readonly Session _session;
    private readonly MultipathOptions _options;
    private readonly Func<long> _clock;
    private readonly long _origin;
    private readonly PathState?[] _paths = new PathState?[ProtocolConstants.MaxPaths];
    private readonly SessionDeclarationState _declarations = new();
    private readonly List<byte[]> _pendingPlacements = new();
    private PathScheduleMode _schedule;
    private byte? _preferredPath;
    private byte _peerCarryLimit;
    private uint _peerReportIntervalMicros;
    private IReadOnlyList<ushort> _peerPorts = Array.Empty<ushort>();
    private IReadOnlyList<HopReport> _lastHops = Array.Empty<HopReport>();
    private long _lastHopsReceivedMicros = -1;
    private long _hopsReceived;
    private bool _hopsResponseDue;
    private bool _wantHopsDue;
    private long _lastHopsRequestMicros = -1;
    private long _lastDeclarationCarrierMicros = -1;
    private uint _roundRobin;
    private int _localPathCount;
    private long _reportsReceived;

    public MultipathSession(Session session, MultipathOptions? options = null, Func<long>? clockMicros = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _options = options ?? new MultipathOptions();
        if (_options.LocalPathCount < 0 || _options.LocalPathCount > ProtocolConstants.MaxPaths)
            throw new ArgumentOutOfRangeException(nameof(options), $"LocalPathCount must be 0..{ProtocolConstants.MaxPaths}");
        if (_options.KeepaliveIdleMicros <= 0) throw new ArgumentOutOfRangeException(nameof(options), "KeepaliveIdleMicros must be positive");
        if (_options.ProbeIntervalMicros <= 0) throw new ArgumentOutOfRangeException(nameof(options), "ProbeIntervalMicros must be positive");
        if (_options.DeclarationRetryMicros <= 0) throw new ArgumentOutOfRangeException(nameof(options), "DeclarationRetryMicros must be positive");
        if (_options.ListenPorts is { } ports) _ = SessionFieldCodec.EncodePortsValue(ports);
        _schedule = _options.Schedule;
        _clock = clockMicros ?? DefaultClock;
        _origin = _clock();
        _localPathCount = _options.LocalPathCount;
        long now = NowLocked();
        for (byte id = 0; id < _options.LocalPathCount; id++)
        {
            PathState path = GetOrCreatePathLocked(id, now);
            path.LocalOpen = true;
        }
        if (_options.CarryPaths is byte carry) SetCarryLocked(carry);
        if (_options.DeclareReportIntervalMicros > 0) SetReportIntervalLocked(_options.DeclareReportIntervalMicros);
    }

    public Session Session => _session;
    public SessionDeclarationState Declarations => _declarations;
    public int LocalPathCount { get { lock (_gate) return _localPathCount; } }
    public long ReportsReceived { get { lock (_gate) return _reportsReceived; } }
    public int HopsReceived { get { lock (_gate) return (int)_hopsReceived; } }

    public PathScheduleMode Schedule
    {
        get { lock (_gate) return _schedule; }
        set { lock (_gate) _schedule = value; }
    }

    /// <summary>When set to an open usable path id, traffic prefers that path; otherwise automatic selection applies.</summary>
    public byte? PreferredPath
    {
        get { lock (_gate) return _preferredPath; }
        set
        {
            if (value is byte path && path >= ProtocolConstants.MaxPaths)
                throw new ArgumentOutOfRangeException(nameof(value), $"path must be below {ProtocolConstants.MaxPaths}");
            lock (_gate) _preferredPath = value;
        }
    }

    public byte PeerCarryLimit { get { lock (_gate) return _peerCarryLimit; } }
    public IReadOnlyList<ushort> PeerPorts { get { lock (_gate) return _peerPorts; } }
    public uint PeerReportIntervalMicros { get { lock (_gate) return _peerReportIntervalMicros; } }
    public IReadOnlyList<HopReport> LastHops { get { lock (_gate) return _lastHops; } }
    public long LastHopsReceivedMicros { get { lock (_gate) return _lastHopsReceivedMicros; } }

    private long NowLocked() => _clock() - _origin;

    private PathState GetOrCreatePathLocked(byte id, long now)
    {
        PathState? path = _paths[id];
        if (path != null) return path;
        path = new PathState
        {
            Id = id,
            LastProbeMicros = now,
        };
        _paths[id] = path;
        return path;
    }

    private static bool IsSendable(PathState path) => path.LocalOpen || path.RemoteOpen;

    /// <summary>Opens local paths 0..count-1. Paths stay open; there is no close message in the protocol.</summary>
    public void OpenLocalPaths(int count)
    {
        if (count < 1 || count > ProtocolConstants.MaxPaths)
            throw new ArgumentOutOfRangeException(nameof(count), $"count must be 1..{ProtocolConstants.MaxPaths}");
        lock (_gate)
        {
            long now = NowLocked();
            for (byte id = 0; id < count; id++)
                GetOrCreatePathLocked(id, now).LocalOpen = true;
            _localPathCount = Math.Max(_localPathCount, count);
        }
    }

    public void SetCarry(byte paths)
    {
        lock (_gate) SetCarryLocked(paths);
    }

    private void SetCarryLocked(byte paths)
    {
        _declarations.SetOutgoing(LinkFieldTags.CarryDeclaration, SessionFieldCodec.EncodeCarryValue(paths));
    }

    public void SetPorts(IReadOnlyList<ushort> ports)
    {
        byte[] value = SessionFieldCodec.EncodePortsValue(ports);
        lock (_gate) _declarations.SetOutgoing(LinkFieldTags.PortsDeclaration, value);
    }

    private void SetPortsLocked(IReadOnlyList<ushort> ports)
    {
        _declarations.SetOutgoing(LinkFieldTags.PortsDeclaration, SessionFieldCodec.EncodePortsValue(ports));
    }

    public void SetReportInterval(uint intervalMicros)
    {
        lock (_gate) SetReportIntervalLocked(intervalMicros);
    }

    private void SetReportIntervalLocked(uint intervalMicros)
    {
        _declarations.SetOutgoing(LinkFieldTags.ReportsWantedDeclaration, SessionFieldCodec.EncodeReportsWantedValue(intervalMicros));
    }

    /// <summary>
    /// Declares that this end moved to another session by naming a packet sealed
    /// under this (old) session's keys. The packet is built by <see cref="SessionMobility"/>.
    /// </summary>
    public bool SetInPlaceOf(ReadOnlySpan<byte> sealedOldSessionPacket)
    {
        byte[] value = sealedOldSessionPacket.ToArray();
        lock (_gate)
            return _declarations.SetOutgoing(LinkFieldTags.InPlaceOfDeclaration, value);
    }

    /// <summary>Queues a hop request when the peer announced capability bit Hops; returns false otherwise.</summary>
    public bool RequestHops()
    {
        if (!_session.PeerAnnounced(TsubasaCapabilities.Hops)) return false;
        lock (_gate) _wantHopsDue = true;
        return true;
    }

    /// <summary>Returns and clears placement payloads received from the peer, in arrival order.</summary>
    public IReadOnlyList<byte[]> TakePendingPlacements()
    {
        lock (_gate)
        {
            if (_pendingPlacements.Count == 0) return Array.Empty<byte[]>();
            byte[][] result = _pendingPlacements.ToArray();
            _pendingPlacements.Clear();
            return result;
        }
    }

    /// <summary>Returns the remote endpoint learned for a path, or null when none is known.</summary>
    public IPEndPoint? RemoteEndpoint(byte path)
    {
        if (path >= ProtocolConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
        lock (_gate) return _paths[path]?.Remote;
    }

    public bool IsPathOpen(byte path)
    {
        if (path >= ProtocolConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
        lock (_gate)
        {
            PathState? state = _paths[path];
            return state != null && IsSendable(state);
        }
    }

    public PathStatus Snapshot(byte path)
    {
        if (path >= ProtocolConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
        lock (_gate)
        {
            PathState? state = _paths[path];
            return state == null
                ? new PathStatus(path, false, false, null, 0, 0, 0, 0, 0, -1, 0, false, 0, -1, -1, false, 0, 0, 0)
                : ToStatus(state);
        }
    }

    public IReadOnlyList<PathStatus> Snapshots()
    {
        lock (_gate)
        {
            var list = new List<PathStatus>(_localPathCount);
            foreach (PathState? path in _paths)
                if (path != null) list.Add(ToStatus(path));
            return list;
        }
    }

    private static PathStatus ToStatus(PathState path) => new(
        path.Id,
        path.LocalOpen,
        path.RemoteOpen,
        path.Remote,
        path.HighestCounter,
        path.PacketsReceived,
        path.BytesReceived,
        path.SentPackets,
        path.SentBytes,
        path.RttMicros,
        path.Loss,
        path.LossSamples >= 2 && path.Loss >= 0.9,
        path.AddressGeneration,
        path.LastSendMicros,
        path.LastReceiveMicros,
        path.ReportOwed,
        path.PeerReportedCounter,
        path.PeerReportedPackets,
        path.PeerReportedBytes);

    /// <summary>
    /// Seals one plaintext frame on the selected path and returns the wire
    /// datagram. The body may already carry a fields trailer (for example from
    /// the outer FEC encoder); it is merged with the multipath fields rather than
    /// appended twice. fieldRoom bounds only the newly added field bytes.
    /// </summary>
    public SealedPathPacket Seal(ReadOnlySpan<byte> plaintextFrame, bool wantsReport = false, byte? path = null, int fieldRoom = DefaultFieldRoom)
    {
        if (plaintextFrame.Length == 0) throw new ArgumentException("plaintext frame must contain at least a type byte", nameof(plaintextFrame));
        if (fieldRoom < 0) throw new ArgumentOutOfRangeException(nameof(fieldRoom));
        lock (_gate)
        {
            long now = NowLocked();
            if (!TrySelectPathLocked(path, out PathState selected))
            {
                if (path is byte id) throw new InvalidOperationException($"path {id} is not open");
                throw new InvalidOperationException("session has no open path");
            }
            return SealLocked(plaintextFrame, wantsReport, selected, fieldRoom, now);
        }
    }

    private SealedPathPacket SealLocked(ReadOnlySpan<byte> plaintextFrame, bool wantsReport, PathState path, int fieldRoom, long now)
    {
        ReadOnlySpan<byte> body = plaintextFrame;
        ReadOnlySpan<byte> existingFields = ReadOnlySpan<byte>.Empty;
        bool want = wantsReport;
        if ((plaintextFrame[0] & TunnelFrameCodec.FlagFields) != 0)
        {
            FrameParseError error = TunnelFrameCodec.TrySplitPlaintext(plaintextFrame, out PlaintextSplit? split);
            if (error != FrameParseError.None || split == null)
                throw new ArgumentException("plaintext frame has an invalid fields trailer", nameof(plaintextFrame));
            body = split.FrameBytes;
            existingFields = split.FieldsBytes;
            want |= split.WantsReport;
        }

        var fields = new List<TunnelField>(4);
        int room = fieldRoom;
        room -= _declarations.AppendPendingFields(fields, room);

        if (_wantHopsDue && room >= 2)
        {
            fields.Add(SessionFieldCodec.EncodeHopsWanted());
            room -= 2;
            _wantHopsDue = false;
        }

        if (_hopsResponseDue && _options.HopsProvider != null &&
            (_session.LocalCapabilities & TsubasaCapabilities.Hops) != 0)
        {
            IReadOnlyList<HopReport> hops = _options.HopsProvider();
            foreach (TunnelField field in SessionFieldCodec.EncodeHopsFields(hops))
            {
                int cost = 2 + field.Value.Length;
                if (cost > room) break;
                fields.Add(field);
                room -= cost;
                _hopsResponseDue = false;
            }
        }

        if (path.ReportOwed && path.PacketsReceived > 0 && room >= 2 + SessionFieldCodec.ReportValueSize)
        {
            fields.Add(SessionFieldCodec.EncodeReport(BuildReportLocked(path, now)));
            room -= 2 + SessionFieldCodec.ReportValueSize;
            path.ReportOwed = false;
            path.LastReportSentMicros = now;
        }

        int added = 0;
        foreach (TunnelField field in fields) added += 2 + field.Value.Length;
        byte[] fieldBytes;
        if (existingFields.Length == 0 && added == 0)
        {
            fieldBytes = Array.Empty<byte>();
        }
        else
        {
            fieldBytes = new byte[existingFields.Length + added];
            existingFields.CopyTo(fieldBytes);
            int offset = existingFields.Length;
            foreach (TunnelField field in fields)
            {
                fieldBytes[offset++] = field.Tag;
                fieldBytes[offset++] = (byte)field.Value.Length;
                field.Value.CopyTo(fieldBytes.AsSpan(offset));
                offset += field.Value.Length;
            }
        }

        byte[] joined = TunnelFrameCodec.JoinFields(body, fieldBytes, want);
        byte[] wire = _session.Send(joined, path.Id, out DataPacketHeader header);
        path.SentPackets++;
        path.SentBytes += (ulong)wire.Length;
        path.LastSendMicros = now;
        path.SendHistory.Add((header.ToCounter(), now));
        if (path.SendHistory.Count > MaxSendHistoryPerPath)
            path.SendHistory.RemoveRange(0, path.SendHistory.Count - MaxSendHistoryPerPath);
        return new SealedPathPacket(wire, path.Id, header, fieldBytes.Length > 0 || want);
    }

    private PathReport BuildReportLocked(PathState path, long now)
    {
        uint hold = 0;
        if (path.HasReceived)
        {
            long delta = now - path.HighestArrivalMicros;
            if (delta < 0) delta = 0;
            hold = delta > uint.MaxValue ? uint.MaxValue : (uint)delta;
        }
        return new PathReport(
            path.Id,
            path.HighestCounter,
            path.PacketsReceived,
            path.BytesReceived,
            path.HasReceived ? (ulong)Math.Max(0, path.HighestArrivalMicros) : 0UL,
            hold);
    }

    /// <summary>
    /// Feeds one authenticated and replay-admitted inbound packet to the path
    /// tracker. The remote endpoint replaces the stored one only when the packet
    /// carries the newest counter seen on that path; measurements from the old
    /// address are discarded on such a move. Fields are processed before the
    /// caller routes the frame.
    /// </summary>
    public void ObserveInbound(ReadOnlySpan<byte> plaintext, DataPacketHeader header, int wireBytes, IPEndPoint? remote = null)
    {
        lock (_gate)
        {
            long now = NowLocked();
            PathState path = GetOrCreatePathLocked(header.Path, now);
            ulong raw = header.ToCounter();
            bool newest = !path.HasReceived || raw > path.HighestCounter;
            if (newest)
            {
                bool first = !path.HasReceived;
                bool addressChanged = remote != null && (path.Remote == null || !path.Remote.Equals(remote));
                path.HasReceived = true;
                path.HighestCounter = raw;
                path.HighestArrivalMicros = now;
                if (remote != null) path.Remote = remote;
                if (addressChanged && !first)
                {
                    path.AddressGeneration++;
                    path.RttMicros = -1;
                    path.Loss = 0;
                    path.LossSamples = 0;
                    path.HasPeerReport = false;
                    path.LastPeerReportMicros = -1;
                    path.SendHistory.Clear();
                }
            }
            path.RemoteOpen = true;
            path.PacketsReceived++;
            if (wireBytes > 0) path.BytesReceived += (ulong)wireBytes;
            path.LastReceiveMicros = now;

            FrameParseError splitError = TunnelFrameCodec.TrySplitPlaintext(plaintext, out PlaintextSplit? split);
            if (splitError != FrameParseError.None || split == null) return;
            byte frameType = (byte)(split.FirstByte & TunnelFrameCodec.TypeBits);
            if (split.WantsReport)
            {
                path.ReportOwed = true;
            }
            if (split.FieldsBytes.Length > 0)
            {
                FieldDecodeResult decoded = FieldCodec.DecodeFields(split.FieldsBytes);
                foreach (TunnelField field in decoded.Fields)
                    ProcessFieldLocked(field, now);
            }
            if (frameType != (byte)TunnelFrameType.None && _peerReportIntervalMicros > 0 &&
                (path.LastReportSentMicros < 0 || now - path.LastReportSentMicros >= _peerReportIntervalMicros))
            {
                path.ReportOwed = true;
            }
        }
    }

    private void ProcessFieldLocked(TunnelField field, long now)
    {
        switch (field.Tag)
        {
            case LinkFieldTags.Report:
                if (SessionFieldCodec.TryDecodeReport(field.Value, out PathReport report))
                    ApplyReportLocked(report, now);
                break;
            case LinkFieldTags.Seen:
                _declarations.AcknowledgeSeen(SessionFieldCodec.DecodeSeen(field.Value));
                break;
            case LinkFieldTags.HopsWanted:
                if (_options.HopsProvider != null && (_session.LocalCapabilities & TsubasaCapabilities.Hops) != 0)
                    _hopsResponseDue = true;
                break;
            case LinkFieldTags.Hops:
                _lastHops = SessionFieldCodec.DecodeHops(field.Value);
                _lastHopsReceivedMicros = now;
                _hopsReceived++;
                break;
            default:
                if (LinkFieldTags.IsDeclaration(field.Tag) &&
                    _declarations.ObserveDeclaration(field.Tag, field.Value, out PeerDeclaration? declaration) &&
                    declaration is { } accepted)
                {
                    ApplyDeclarationLocked(accepted);
                }
                break;
        }
    }

    private void ApplyDeclarationLocked(PeerDeclaration declaration)
    {
        switch (declaration.Tag)
        {
            case LinkFieldTags.CarryDeclaration:
                if (SessionFieldCodec.TryDecodeCarry(declaration.Version, declaration.Value, out byte carry))
                {
                    _peerCarryLimit = carry;
                    if (_options.ListenPorts is { Count: > 0 } listenPorts) SetPortsLocked(listenPorts);
                }
                break;
            case LinkFieldTags.PortsDeclaration:
                if (SessionFieldCodec.TryDecodePorts(declaration.Version, declaration.Value, out IReadOnlyList<ushort> ports))
                    _peerPorts = ports;
                break;
            case LinkFieldTags.ReportsWantedDeclaration:
                if (SessionFieldCodec.TryDecodeReportsWanted(declaration.Version, declaration.Value, out uint interval))
                    _peerReportIntervalMicros = interval;
                break;
            case LinkFieldTags.InPlaceOfDeclaration:
                _pendingPlacements.Add(declaration.Value);
                if (_pendingPlacements.Count > 8) _pendingPlacements.RemoveAt(0);
                break;
        }
    }

    private void ApplyReportLocked(PathReport report, long now)
    {
        if (report.Path >= ProtocolConstants.MaxPaths) return;
        PathState path = GetOrCreatePathLocked(report.Path, now);
        if (path.HasPeerReport)
        {
            ulong delivered = report.Packets >= path.PeerReportedPackets ? report.Packets - path.PeerReportedPackets : 0;
            ulong sent = path.SentPackets >= path.SentPacketsAtLastReport ? path.SentPackets - path.SentPacketsAtLastReport : 0;
            if (sent > 0)
            {
                double sample = 1.0 - Math.Min(1.0, (double)delivered / sent);
                path.Loss = path.LossSamples == 0 ? sample : path.Loss * 0.75 + sample * 0.25;
                path.LossSamples++;
            }
        }
        else if (path.SentPackets > 0)
        {
            path.Loss = 1.0 - Math.Min(1.0, (double)report.Packets / path.SentPackets);
            path.LossSamples = 1;
        }

        int found = -1;
        for (int i = path.SendHistory.Count - 1; i >= 0; i--)
        {
            if (path.SendHistory[i].Counter != report.Counter) continue;
            found = i;
            break;
        }
        if (found >= 0)
        {
            long sample = now - path.SendHistory[found].Micros - report.HoldMicros;
            if (sample >= 0)
                path.RttMicros = path.RttMicros < 0 ? sample : (path.RttMicros * 7 + sample) / 8;
            if (found > 0) path.SendHistory.RemoveRange(0, found);
        }

        path.PeerReportedCounter = report.Counter;
        path.PeerReportedPackets = report.Packets;
        path.PeerReportedBytes = report.Bytes;
        path.HasPeerReport = true;
        path.LastPeerReportMicros = now;
        path.SentPacketsAtLastReport = path.SentPackets;
        _reportsReceived++;
    }

    private bool TrySelectPathLocked(byte? requested, out PathState selected)
    {
        if (requested is byte id)
        {
            if (id >= ProtocolConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(requested));
            PathState? explicitPath = _paths[id];
            if (explicitPath != null && IsSendable(explicitPath))
            {
                selected = explicitPath;
                return true;
            }
            selected = null!;
            return false;
        }

        var candidates = new List<PathState>(4);
        foreach (PathState? path in _paths)
            if (path != null && IsSendable(path)) candidates.Add(path);
        if (candidates.Count == 0)
        {
            selected = null!;
            return false;
        }

        var live = new List<PathState>(candidates.Count);
        foreach (PathState path in candidates)
            if (!IsDeadLocked(path)) live.Add(path);
        if (live.Count > 0) candidates = live;

        if (_preferredPath is byte preferred)
        {
            foreach (PathState path in candidates)
            {
                if (path.Id != preferred) continue;
                selected = path;
                return true;
            }
        }

        if (_peerCarryLimit > 0 && _peerCarryLimit < candidates.Count)
        {
            candidates.Sort(ComparePathQuality);
            candidates = candidates.GetRange(0, _peerCarryLimit);
        }

        if (_schedule == PathScheduleMode.LowestRtt)
        {
            PathState? best = null;
            foreach (PathState path in candidates)
            {
                if (path.RttMicros < 0) continue;
                if (best == null || path.RttMicros < best.RttMicros || (path.RttMicros == best.RttMicros && path.Id < best.Id))
                    best = path;
            }
            if (best != null)
            {
                selected = best;
                return true;
            }
        }

        int index = (int)(_roundRobin++ % (uint)candidates.Count);
        selected = candidates[index];
        return true;
    }

    private static bool IsDeadLocked(PathState path) => path.LossSamples >= 2 && path.Loss >= 0.9;

    private static int ComparePathQuality(PathState left, PathState right)
    {
        long leftRtt = left.RttMicros < 0 ? long.MaxValue : left.RttMicros;
        long rightRtt = right.RttMicros < 0 ? long.MaxValue : right.RttMicros;
        int compared = leftRtt.CompareTo(rightRtt);
        if (compared != 0) return compared;
        compared = left.Loss.CompareTo(right.Loss);
        if (compared != 0) return compared;
        return left.Id.CompareTo(right.Id);
    }

    private bool ShouldProbeLocked(PathState path, long now) =>
        !path.HasPeerReport || now - path.LastPeerReportMicros >= _options.ProbeIntervalMicros;

    /// <summary>
    /// Returns control datagrams that are due now: reports owed to the peer,
    /// declaration/hop carriers, opening keepalives for local paths the peer has
    /// not yet seen, and idle or probe keepalives. The caller sends each wire
    /// datagram on the socket bound to its Path. force skips the declaration
    /// carrier spacing interval.
    /// </summary>
    public IReadOnlyList<SealedPathPacket> CollectOutgoing(bool force = false)
    {
        var output = new List<SealedPathPacket>();
        lock (_gate)
        {
            long now = NowLocked();
            if (_options.HopsRequestIntervalMicros > 0 &&
                _session.PeerAnnounced(TsubasaCapabilities.Hops) &&
                (_lastHopsRequestMicros < 0 || now - _lastHopsRequestMicros >= _options.HopsRequestIntervalMicros))
            {
                _wantHopsDue = true;
                _lastHopsRequestMicros = now;
            }

            for (byte id = 0; id < ProtocolConstants.MaxPaths; id++)
            {
                PathState? path = _paths[id];
                if (path == null || !path.ReportOwed || path.PacketsReceived == 0 || !IsSendable(path)) continue;
                output.Add(SealLocked(TunnelFrameCodec.BuildKeepalive(), false, path, 255, now));
            }

            bool declarationsDue = _declarations.HasPending || _hopsResponseDue || _wantHopsDue;
            if (declarationsDue &&
                (force || _lastDeclarationCarrierMicros < 0 || now - _lastDeclarationCarrierMicros >= _options.DeclarationRetryMicros) &&
                TrySelectPathLocked(null, out PathState carrier))
            {
                output.Add(SealLocked(TunnelFrameCodec.BuildNone(), false, carrier, 255, now));
                _lastDeclarationCarrierMicros = now;
            }

            for (byte id = 0; id < ProtocolConstants.MaxPaths; id++)
            {
                PathState? path = _paths[id];
                if (path == null || !IsSendable(path)) continue;
                if (path.LocalOpen && !path.RemoteOpen && !path.OpenedKeepaliveSent)
                {
                    bool probe = ShouldProbeLocked(path, now);
                    output.Add(SealLocked(TunnelFrameCodec.BuildKeepalive(), probe, path, 255, now));
                    path.OpenedKeepaliveSent = true;
                    if (probe) path.LastProbeMicros = now;
                    continue;
                }
                if (path.LastSendMicros >= 0 && now - path.LastSendMicros >= _options.KeepaliveIdleMicros)
                {
                    bool probe = ShouldProbeLocked(path, now);
                    output.Add(SealLocked(TunnelFrameCodec.BuildKeepalive(), probe, path, 255, now));
                    if (probe) path.LastProbeMicros = now;
                    continue;
                }
                if (ShouldProbeLocked(path, now) && now - path.LastProbeMicros >= _options.ProbeIntervalMicros)
                {
                    output.Add(SealLocked(TunnelFrameCodec.BuildKeepalive(), true, path, 255, now));
                    path.LastProbeMicros = now;
                }
            }
        }
        return output;
    }
}
