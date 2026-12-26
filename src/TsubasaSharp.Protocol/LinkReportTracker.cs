using System.Buffers.Binary;
using System.Diagnostics;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Link-level receive accounting and delivery reports for v2 sessions that do not use
/// <see cref="MultipathSession"/> scheduling (for example the relay's upstream stream
/// transport). It records what arrived on each path and emits FieldReport trailer entries
/// when the peer asks for them, through FlagWant or a ReportsWanted declaration.
/// </summary>
public sealed class LinkReportTracker
{
    private sealed class PathState
    {
        public bool HasReceived;
        public ulong HighestCounter;
        public long HighestArrivalMicros;
        public ulong Packets;
        public ulong Bytes;
        public bool ReportOwed;
        public long LastReportSentMicros = -1;
        public ulong PacketsAtLastReport;
    }

    private readonly object _gate = new();
    private readonly Dictionary<byte, PathState> _paths = new();
    private readonly Func<long> _nowMicros;
    private readonly long _origin = Stopwatch.GetTimestamp();
    private uint _peerReportIntervalMicros;
    private ushort _peerReportIntervalVersion;
    private bool _hasReportIntervalVersion;

    /// <summary>Creates a tracker using a monotonic clock in microseconds, optionally supplied for tests.</summary>
    public LinkReportTracker(Func<long>? nowMicros = null)
    {
        _nowMicros = nowMicros ?? (() => Stopwatch.GetElapsedTime(_origin).Ticks / 10);
    }

    /// <summary>
    /// Records one authenticated inbound packet. Returns true when the packet carried
    /// FlagWant and therefore asks for an immediate report on its path.
    /// </summary>
    public bool ObserveInbound(ReadOnlySpan<byte> plaintext, DataPacketHeader header, int wireBytes)
    {
        if (!header.IsValidPath) return false;
        FrameParseError splitError = TunnelFrameCodec.TrySplitPlaintext(plaintext, out PlaintextSplit? split);
        bool wantsReport = splitError == FrameParseError.None && split != null && split.WantsReport;
        lock (_gate)
        {
            long now = _nowMicros();
            if (!_paths.TryGetValue(header.Path, out PathState? path))
            {
                path = new PathState();
                _paths.Add(header.Path, path);
            }
            path.Packets++;
            if (wireBytes > 0) path.Bytes += (ulong)wireBytes;
            ulong counter = header.ToCounter();
            if (!path.HasReceived || counter > path.HighestCounter)
            {
                path.HasReceived = true;
                path.HighestCounter = counter;
                path.HighestArrivalMicros = now;
            }
            if (splitError != FrameParseError.None || split is null) return false;
            if (split.WantsReport) path.ReportOwed = true;
            if (split.FieldsBytes.Length > 0)
            {
                FieldDecodeResult decoded = FieldCodec.DecodeFields(split.FieldsBytes);
                foreach (TunnelField field in decoded.Fields)
                {
                    if (field.Tag != LinkFieldTags.ReportsWantedDeclaration || field.Value.Length < 6) continue;
                    ushort version = BinaryPrimitives.ReadUInt16BigEndian(field.Value);
                    if (_hasReportIntervalVersion && !SessionFieldCodec.IsNewerVersion(version, _peerReportIntervalVersion)) continue;
                    if (!SessionFieldCodec.TryDecodeReportsWanted(version, field.Value.AsSpan(2), out uint interval)) continue;
                    _hasReportIntervalVersion = true;
                    _peerReportIntervalVersion = version;
                    _peerReportIntervalMicros = interval;
                }
            }
            if (split.Type != (byte)TunnelFrameType.None && _peerReportIntervalMicros > 0 &&
                (path.LastReportSentMicros < 0 || now - path.LastReportSentMicros >= _peerReportIntervalMicros))
            {
                path.ReportOwed = true;
            }
            return wantsReport;
        }
    }

    /// <summary>Returns the field trailer for every path with a report owed, clearing those debts.</summary>
    public byte[] TakeFields()
    {
        lock (_gate)
        {
            long now = _nowMicros();
            List<TunnelField>? fields = null;
            foreach ((byte id, PathState path) in _paths)
            {
                if (!path.ReportOwed || path.Packets == 0) continue;
                fields ??= new List<TunnelField>(2);
                fields.Add(Encode(id, path, now));
                path.ReportOwed = false;
                path.LastReportSentMicros = now;
                path.PacketsAtLastReport = path.Packets;
            }
            return fields is null ? Array.Empty<byte>() : FieldCodec.EncodeFields(fields);
        }
    }

    /// <summary>Returns a report for one path regardless of whether it was owed; empty when nothing has arrived there.</summary>
    public byte[] TakeFieldsForPath(byte pathId)
    {
        lock (_gate)
        {
            if (!_paths.TryGetValue(pathId, out PathState? path) || path.Packets == 0) return Array.Empty<byte>();
            long now = _nowMicros();
            TunnelField field = Encode(pathId, path, now);
            path.ReportOwed = false;
            path.LastReportSentMicros = now;
            path.PacketsAtLastReport = path.Packets;
            return FieldCodec.EncodeField(field.Tag, field.Value);
        }
    }

    /// <summary>
    /// Returns the field trailer for paths whose peer-requested reporting interval has elapsed
    /// while packets have arrived there since the previous report. A peer can stop sending while
    /// it waits for the delivery report that lets its congestion window grow, so the interval
    /// has to be driven by a timer as well as by arrivals.
    /// </summary>
    public byte[] TakeDueFields()
    {
        lock (_gate)
        {
            uint interval = _peerReportIntervalMicros;
            if (interval == 0) return Array.Empty<byte>();
            long now = _nowMicros();
            List<TunnelField>? fields = null;
            foreach ((byte id, PathState path) in _paths)
            {
                if (path.Packets == 0) continue;
                bool hasNews = path.ReportOwed || path.Packets > path.PacketsAtLastReport;
                if (!hasNews) continue;
                if (path.LastReportSentMicros >= 0 && now - path.LastReportSentMicros < interval) continue;
                fields ??= new List<TunnelField>(2);
                fields.Add(Encode(id, path, now));
                path.ReportOwed = false;
                path.LastReportSentMicros = now;
                path.PacketsAtLastReport = path.Packets;
            }
            return fields is null ? Array.Empty<byte>() : FieldCodec.EncodeFields(fields);
        }
    }

    private static TunnelField Encode(byte id, PathState path, long now)
    {
        long held = now - path.HighestArrivalMicros;
        uint holdMicros = held <= 0 ? 0u : held > uint.MaxValue ? uint.MaxValue : (uint)held;
        var report = new PathReport(
            id,
            path.HighestCounter,
            path.Packets,
            path.Bytes,
            (ulong)Math.Max(0, path.HighestArrivalMicros),
            holdMicros);
        return SessionFieldCodec.EncodeReport(report);
    }
}
