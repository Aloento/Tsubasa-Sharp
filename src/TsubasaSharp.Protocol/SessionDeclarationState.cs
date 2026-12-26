namespace TsubasaSharp.Protocol;

/// <summary>
/// Tracks versioned peer declarations and the matching seen acknowledgements.
/// Outgoing declaration versions advance whenever their value changes, starting
/// at 1, and stay pending until the peer names that version in a seen field.
/// Incoming declarations are accepted only when their version is newer in
/// serial-number arithmetic; repeats still schedule one more seen echo so a lost
/// acknowledgement is recovered.
/// </summary>
public sealed class SessionDeclarationState
{
    private sealed class OutgoingDeclaration
    {
        public ushort Version;
        public byte[] Value = Array.Empty<byte>();
        public bool Acknowledged;
        public bool Sent;
    }

    private readonly SortedDictionary<byte, OutgoingDeclaration> _outgoing = new();
    private readonly Dictionary<byte, ushort> _incoming = new();
    private readonly List<SeenEntry> _pendingSeen = new();

    public bool HasPendingSeen => _pendingSeen.Count > 0;

    public bool HasPendingDeclaration
    {
        get
        {
            foreach (var entry in _outgoing.Values)
                if (!entry.Acknowledged) return true;
            return false;
        }
    }

    public bool HasPending => HasPendingSeen || HasPendingDeclaration;

    public IReadOnlyList<SeenEntry> PendingSeen => _pendingSeen.ToArray();

    public bool TryGetOutgoing(byte tag, out ushort version, out byte[] value)
    {
        if (_outgoing.TryGetValue(tag, out var entry))
        {
            version = entry.Version;
            value = entry.Value.ToArray();
            return true;
        }
        version = 0;
        value = Array.Empty<byte>();
        return false;
    }

    public bool TryGetOutgoingState(byte tag, out ushort version, out bool acknowledged, out bool sent)
    {
        if (_outgoing.TryGetValue(tag, out var entry))
        {
            version = entry.Version;
            acknowledged = entry.Acknowledged;
            sent = entry.Sent;
            return true;
        }
        version = 0;
        acknowledged = false;
        sent = false;
        return false;
    }

    public bool TryGetIncoming(byte tag, out ushort version) => _incoming.TryGetValue(tag, out version);

    /// <summary>Sets the payload of an outgoing declaration, bumping its version only when the payload changes.</summary>
    public bool SetOutgoing(byte tag, ReadOnlySpan<byte> value)
    {
        if (!LinkFieldTags.IsDeclaration(tag))
            throw new ArgumentOutOfRangeException(nameof(tag), "not a declaration tag");
        if (value.Length > byte.MaxValue - 2)
            throw new ArgumentException("a versioned declaration value is at most 253 bytes", nameof(value));
        if (_outgoing.TryGetValue(tag, out var existing) && existing.Value.AsSpan().SequenceEqual(value))
            return false;
        ushort version = existing == null ? (ushort)1 : unchecked((ushort)(existing.Version + 1));
        _outgoing[tag] = new OutgoingDeclaration
        {
            Version = version,
            Value = value.ToArray(),
        };
        return true;
    }

    /// <summary>
    /// Appends the pending seen echo and as many unacknowledged declarations as
    /// fit in the remaining field room. Entries that do not fit stay pending.
    /// </summary>
    public int AppendPendingFields(List<TunnelField> fields, int room)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (room <= 0) return 0;
        int used = 0;
        if (_pendingSeen.Count > 0)
        {
            int cost = 2 + _pendingSeen.Count * 3;
            if (cost <= room)
            {
                fields.Add(SessionFieldCodec.EncodeSeen(_pendingSeen));
                _pendingSeen.Clear();
                used += cost;
            }
        }
        foreach (var pair in _outgoing)
        {
            var declaration = pair.Value;
            if (declaration.Acknowledged) continue;
            int cost = 2 + 2 + declaration.Value.Length;
            if (used + cost > room) continue;
            fields.Add(SessionFieldCodec.EncodeVersioned(pair.Key, declaration.Version, declaration.Value));
            declaration.Sent = true;
            used += cost;
        }
        return used;
    }

    /// <summary>Applies the seen entries named by the peer; returns how many outgoing declarations were acknowledged.</summary>
    public int AcknowledgeSeen(IReadOnlyList<SeenEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        int acknowledged = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            SeenEntry entry = entries[i];
            if (!_outgoing.TryGetValue(entry.Tag, out var declaration)) continue;
            if (declaration.Acknowledged || declaration.Version != entry.Version) continue;
            declaration.Acknowledged = true;
            acknowledged++;
        }
        return acknowledged;
    }

    /// <summary>
    /// Accepts one declaration value (version u16 followed by payload). The
    /// latest version known for the tag is always queued for echo in a seen field.
    /// Returns true when the declaration is newer than the previously known one.
    /// </summary>
    public bool ObserveDeclaration(byte tag, ReadOnlySpan<byte> value, out PeerDeclaration? declaration)
    {
        declaration = null;
        if (!LinkFieldTags.IsDeclaration(tag) || value.Length < 2) return false;
        ushort version = (ushort)((value[0] << 8) | value[1]);
        bool isNew = !_incoming.TryGetValue(tag, out ushort previous) ||
                     SessionFieldCodec.IsNewerVersion(version, previous);
        if (isNew)
        {
            _incoming[tag] = version;
            previous = version;
        }
        bool updated = false;
        for (int i = 0; i < _pendingSeen.Count; i++)
        {
            if (_pendingSeen[i].Tag != tag) continue;
            _pendingSeen[i] = new SeenEntry(tag, previous);
            updated = true;
            break;
        }
        if (!updated) _pendingSeen.Add(new SeenEntry(tag, previous));
        if (!isNew) return false;
        declaration = new PeerDeclaration(tag, version, value[2..].ToArray());
        return true;
    }
}
