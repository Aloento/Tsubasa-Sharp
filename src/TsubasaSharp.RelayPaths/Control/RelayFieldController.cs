using System.Buffers.Binary;
using System.Numerics;

namespace TsubasaSharp.RelayPaths;

/// <summary>
/// Latest field-plane state for one link: per-tag declaration serials and retransmission,
/// seen acknowledgement, hop questions/answers, report-owed bits, and report-policy state.
/// It is deterministic and single-threaded; <see cref='Gather'/> and <see cref='ProcessFields'/>
/// are the only paths that mutate the control state. The transport owns clocks and IO.
/// </summary>
public sealed class RelayFieldController
{
    private const int DeclarationCount = 8;
    private const int ReportFieldLength = 2 + RelayWireConstants.PathReportLength;

    private sealed class LocalDeclaration
    {
        public byte[] Value = [];
        public ushort Version;
        public bool Said;
        public bool Seen;
        public int Tries;
        public TimeSpan First;
        public TimeSpan Again;
    }

    private sealed class PeerDeclarationState
    {
        public ushort Version;
        public bool Have;
    }

    private readonly TimeSpan _handshakeRtt;
    private readonly LocalDeclaration[] _mine = new LocalDeclaration[DeclarationCount];
    private readonly PeerDeclarationState[] _theirs = new PeerDeclarationState[DeclarationCount];
    private readonly List<SeenDeclaration> _seenToName = new();
    private byte[] _hopsValue = [];
    private TimeSpan _ackRound;
    private TimeSpan _hopsAskedAt;
    private bool _hopsOutstanding;
    private int _owedReports;
    private bool _dueSeen;
    private bool _dueDeclaration;
    private bool _dueAsk;
    private bool _dueHops;

    public RelayFieldController(TimeSpan handshakeRtt, TimeSpan epoch = default)
    {
        if (handshakeRtt < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(handshakeRtt));
        _handshakeRtt = handshakeRtt;
        Paths = new RelayPathLedger(epoch);
        for (int i = 0; i < DeclarationCount; i++)
        {
            _mine[i] = new LocalDeclaration();
            _theirs[i] = new PeerDeclarationState();
        }
    }

    public RelayPathLedger Paths { get; }
    public TimeSpan Epoch => Paths.Epoch;
    public TimeSpan ReportEvery => Paths.ReportEvery;
    public long PeerWantsReportsMicroseconds { get; private set; }
    public long LocalWantsReportsMicroseconds { get; private set; }
    public long MeasuredAckRoundNanoseconds => _ackRound.Ticks * 100;
    public bool HopsOutstanding => _hopsOutstanding;
    public Func<IReadOnlyList<HopStatus>>? HopsFrom { get; set; }
    public int ReportsOwedMask => _owedReports;
    public bool Due => _owedReports != 0 || _dueSeen || _dueDeclaration || _dueAsk || _dueHops;

    /// <summary>Latest explicit reports wanted, clamped to at least one microsecond.</summary>
    public bool WantReports(TimeSpan interval, TimeSpan now)
    {
        long microseconds = Math.Clamp(interval.Ticks / 10, 1, uint.MaxValue);
        if (LocalWantsReportsMicroseconds != 0 && microseconds >= LocalWantsReportsMicroseconds)
        {
            return false;
        }

        LocalWantsReportsMicroseconds = microseconds;
        return Declare(RelayFieldTag.Every, RelayWireCodec.EncodeEveryMicroseconds((uint)microseconds), now);
    }

    /// <summary>Changes one local declaration. First declaration starts at serial 1; serials can wrap.</summary>
    public bool Declare(RelayFieldTag tag, ReadOnlySpan<byte> payload, TimeSpan now)
    {
        _ = now;
        LocalDeclaration declaration = Local(tag);
        if (payload.Length > RelayWireConstants.MaxDeclarationValueLength) return false;
        if (declaration.Said && payload.SequenceEqual(declaration.Value)) return false;
        declaration.Value = payload.ToArray();
        declaration.Version++;
        declaration.Said = true;
        declaration.Seen = false;
        declaration.Tries = 0;
        declaration.Again = now;
        _dueDeclaration = true;
        return true;
    }

    public bool IsDeclarationAcknowledged(RelayFieldTag tag)
    {
        LocalDeclaration declaration = Local(tag);
        return declaration.Said && declaration.Seen;
    }

    public ushort LocalDeclarationVersion(RelayFieldTag tag) => Local(tag).Version;

    public ushort PeerDeclarationVersion(RelayFieldTag tag)
    {
        PeerDeclarationState state = Theirs(tag);
        return state.Have ? state.Version : (ushort)0;
    }

    public bool HasPeerDeclaration(RelayFieldTag tag) => Theirs(tag).Have;

    /// <summary>Twice the last measured ack round (or handshake RTT), at least 20 ms, doubling up to 64x.</summary>
    public TimeSpan Retell(int tries)
    {
        TimeSpan baseRound = _ackRound != TimeSpan.Zero ? _ackRound : _handshakeRtt;
        long ticks = Math.Max(baseRound.Ticks * 2, TimeSpan.FromMilliseconds(20).Ticks);
        int doublings = Math.Clamp(tries - 1, 0, 6);
        for (int i = 0; i < doublings; i++)
        {
            if (ticks > TimeSpan.MaxValue.Ticks / 2) return TimeSpan.MaxValue;
            ticks *= 2;
        }

        return TimeSpan.FromTicks(ticks);
    }

    /// <summary>Records one newly authenticated arrival and marks a report owed under latest keepalive/periodic rules.</summary>
    public void RecordArrival(int path, RelayCounter counter, int wireBytes, byte frameType, bool explicitWant, TimeSpan now)
    {
        if ((uint)path >= RelayWireConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
        if (counter.Path != path) throw new ArgumentException("The counter belongs to another path.", nameof(counter));
        Paths.RecordArrival(path, counter.Raw, wireBytes, now);
        bool periodic = frameType != RelayWireConstants.FrameTypeNone
            && Paths.WorthTelling(path, now, PeerWantsReportsMicroseconds, out _);
        if (explicitWant || periodic)
        {
            _owedReports |= 1 << path;
        }
    }

    public bool AskHops(TimeSpan now)
    {
        if (_hopsOutstanding && now - _hopsAskedAt < Retell(1)) return false;
        _hopsOutstanding = true;
        _hopsAskedAt = now;
        _dueAsk = true;
        return true;
    }

    /// <summary>Gathers fields that fit in room bytes; returns a TLV block without the frame or u16 trailer.</summary>
    public byte[] Gather(int path, TimeSpan now, int room, bool alone)
    {
        if ((uint)path >= RelayWireConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
        if (room <= 0) return [];
        var output = new List<byte>();

        if (_seenToName.Count > 0 && output.Count + 2 + _seenToName.Count * 3 <= room)
        {
            AppendField(output, RelayFieldTag.SeenDeclarations, RelayWireCodec.EncodeSeenDeclarations(_seenToName));
            _seenToName.Clear();
            _dueSeen = false;
        }

        for (int i = 0; i < DeclarationCount; i++)
        {
            LocalDeclaration declaration = _mine[i];
            if (!declaration.Said || declaration.Seen || output.Count + 4 + declaration.Value.Length > room) continue;
            byte[] value = RelayWireCodec.EncodeDeclarationValue(declaration.Version, declaration.Value);
            AppendField(output, (RelayFieldTag)((byte)RelayFieldTag.Fec + i), value);
            if (declaration.Tries == 0 || (alone && now >= declaration.Again))
            {
                declaration.Tries++;
                if (declaration.Tries == 1) declaration.First = now;
                declaration.Again = now + Retell(declaration.Tries);
            }
        }

        if (_dueAsk && output.Count + 2 <= room)
        {
            AppendField(output, RelayFieldTag.WantHops, ReadOnlySpan<byte>.Empty);
            _dueAsk = false;
        }

        if (_dueHops && output.Count + 2 + _hopsValue.Length <= room)
        {
            AppendField(output, RelayFieldTag.Hops, _hopsValue);
            _dueHops = false;
        }

        while (_owedReports != 0 && output.Count + ReportFieldLength <= room)
        {
            int reportPath = (_owedReports & (1 << path)) != 0 ? path : BitOperations.TrailingZeroCount((uint)_owedReports);
            int bit = 1 << reportPath;
            _owedReports &= ~bit;
            if (Paths.TryTakeReport(reportPath, now, out PathReport report))
            {
                AppendField(output, RelayFieldTag.PathReport, RelayWireCodec.EncodePathReport(report));
            }
        }

        return [.. output];
    }

    /// <summary>Decodes complete fields from a block and applies their latest control semantics.</summary>
    public RelayIncomingResult ProcessFields(ReadOnlySpan<byte> fieldBlock, TimeSpan now)
    {
        var result = new RelayIncomingResult();
        IReadOnlyList<RelayWireField> fields = FieldBlockCodec.Decode(fieldBlock, out _);
        foreach (RelayWireField field in fields)
        {
            ProcessField(field, now, result);
        }

        return result;
    }

    private void ProcessField(RelayWireField field, TimeSpan now, RelayIncomingResult result)
    {
        byte tag = field.Tag;
        ReadOnlySpan<byte> value = field.Value;
        if (tag == (byte)RelayFieldTag.PathReport)
        {
            if (RelayWireCodec.TryReadPathReport(value, out PathReport report) && report.Path < RelayWireConstants.MaxPaths)
            {
                result.Events.Add(new PathReportReceivedEvent(report));
            }
        }
        else if (tag == (byte)RelayFieldTag.WantHops)
        {
            IReadOnlyList<HopStatus>? hops = HopsFrom?.Invoke();
            if (hops is null || hops.Count == 0)
            {
                _hopsValue = [];
            }
            else
            {
                IReadOnlyList<HopStatus> limited = hops.Count > RelayWireConstants.MaxHopsPerField ? hops.Take(RelayWireConstants.MaxHopsPerField).ToArray() : hops;
                _hopsValue = RelayWireCodec.EncodeHops(limited);
            }

            _dueHops = true;
            result.Fresh = true;
        }
        else if (tag == (byte)RelayFieldTag.Hops)
        {
            _hopsOutstanding = false;
            result.Events.Add(new HopsReportedEvent(RelayWireCodec.DecodeHops(value)));
        }
        else if (tag == (byte)RelayFieldTag.SeenDeclarations)
        {
            foreach (SeenDeclaration seen in RelayWireCodec.DecodeSeenDeclarations(value))
            {
                if (!RelayFieldTags.IsDeclaration(seen.Tag)) continue;
                int index = seen.Tag - RelayFieldTags.FirstDeclaration;
                LocalDeclaration declaration = _mine[index];
                if (declaration.Said && !declaration.Seen && declaration.Version == seen.Version)
                {
                    declaration.Seen = true;
                    if (declaration.Tries == 1) _ackRound = now - declaration.First;
                }
            }

            bool unseen = false;
            foreach (LocalDeclaration declaration in _mine)
            {
                unseen |= declaration.Said && !declaration.Seen;
            }

            if (!unseen) _dueDeclaration = false;
        }
        else if (RelayFieldTags.IsDeclaration(tag) && value.Length >= 2)
        {
            ushort version = BinaryPrimitives.ReadUInt16BigEndian(value[..2]);
            byte[] payload = value[2..].ToArray();
            int index = tag - RelayFieldTags.FirstDeclaration;
            PeerDeclarationState state = _theirs[index];
            bool isNew = !state.Have || unchecked((short)(version - state.Version)) > 0;
            if (isNew)
            {
                state.Have = true;
                state.Version = version;
            }

            bool named = false;
            for (int i = 0; i < _seenToName.Count; i++)
            {
                if (_seenToName[i].Tag == tag)
                {
                    _seenToName[i] = new SeenDeclaration(tag, state.Version);
                    named = true;
                    break;
                }
            }

            if (!named) _seenToName.Add(new SeenDeclaration(tag, state.Version));
            _dueSeen = true;

            RelayFieldTag declarationTag = (RelayFieldTag)tag;
            if (isNew)
            {
                result.Fresh = true;
                result.Events.Add(new PeerDeclarationEvent(declarationTag, version, payload));
                if (declarationTag == RelayFieldTag.Every && payload.Length >= 4)
                {
                    PeerWantsReportsMicroseconds = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(0, 4));
                }
            }
            else
            {
                result.Repeat = true;
            }
        }
    }

    private static void AppendField(List<byte> output, RelayFieldTag tag, ReadOnlySpan<byte> value)
    {
        if (value.Length > RelayWireConstants.MaxFieldValueLength) throw new InvalidOperationException("Field value is too long for the one-byte length.");
        output.Add((byte)tag);
        output.Add((byte)value.Length);
        output.AddRange(value);
    }

    private static LocalDeclaration Local(RelayFieldTag tag, LocalDeclaration[] mine)
    {
        if (!RelayFieldTags.IsDeclaration((byte)tag)) throw new ArgumentException("The tag is not a declaration.", nameof(tag));
        return mine[(byte)tag - RelayFieldTags.FirstDeclaration];
    }

    private static PeerDeclarationState Their(RelayFieldTag tag, PeerDeclarationState[] theirs)
    {
        if (!RelayFieldTags.IsDeclaration((byte)tag)) throw new ArgumentException("The tag is not a declaration.", nameof(tag));
        return theirs[(byte)tag - RelayFieldTags.FirstDeclaration];
    }

    private LocalDeclaration Local(RelayFieldTag tag) => Local(tag, _mine);
    private PeerDeclarationState Theirs(RelayFieldTag tag) => Their(tag, _theirs);
}