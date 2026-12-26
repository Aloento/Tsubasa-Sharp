using System.Buffers.Binary;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Capability bits carried in the v2 handshake. Paths, path reports and the
/// declaration fields are part of the baseline v2 link layer and need no bit.
/// BareRelayCarry describes relay pass-through of a stream payload by token;
/// Hops is announced only by a relay that can answer hop requests.
/// </summary>
public static class TsubasaCapabilities
{
    public const ulong PostQuantum = TsubasaSharp.Crypto.ProtocolV2.CapPq;
    public const ulong Streams = TsubasaSharp.Crypto.ProtocolV2.CapStream;
    public const ulong DatagramsOnStreams = TsubasaSharp.Crypto.ProtocolV2.CapDatagram;
    public const ulong BareRelayCarry = TsubasaSharp.Crypto.ProtocolV2.CapCarry;
    public const ulong Hops = TsubasaSharp.Crypto.ProtocolV2.CapHops;
    /// <summary>
    /// Historical name kept for source compatibility. The default deliberately excludes
    /// DatagramsOnStreams (bit 4): TsubasaSharp does not implement upstream stream datagrams.
    /// </summary>
    public const ulong DefaultDatagram = TsubasaSharp.Crypto.ProtocolV2.BaselineCapabilities;
}

/// <summary>Field tags carried in the plaintext TLV trailer of a tunnel frame.</summary>
public static class LinkFieldTags
{
    public const byte Report = 0x01;
    public const byte Seen = 0x02;
    public const byte HopsWanted = 0x03;
    public const byte Hops = 0x04;
    public const byte FecDeclaration = 0x10;
    public const byte SizesDeclaration = 0x11;
    public const byte CarryDeclaration = 0x12;
    public const byte PortsDeclaration = 0x13;
    public const byte Addresses4Declaration = 0x14;
    public const byte Addresses6Declaration = 0x15;
    public const byte InPlaceOfDeclaration = 0x16;
    public const byte ReportsWantedDeclaration = 0x17;
    public const byte DeclarationLow = FecDeclaration;
    public const byte DeclarationHigh = ReportsWantedDeclaration;

    public static bool IsDeclaration(byte tag) => tag >= DeclarationLow && tag <= DeclarationHigh;
}

/// <summary>A receiver's report on one path. Counter is the highest raw data counter it accepted.</summary>
public readonly record struct PathReport(
    byte Path,
    ulong Counter,
    ulong Packets,
    ulong Bytes,
    ulong ReceivedAtMicros,
    uint HoldMicros);

/// <summary>One hop's aggregate quality values as carried by a hops field.</summary>
public readonly record struct HopReport(
    byte Hop,
    ushort RttMilliseconds,
    ushort LossQ16,
    uint RateKbps,
    ushort WindowLow,
    ushort WindowHigh);

/// <summary>A declaration version acknowledged by a peer.</summary>
public readonly record struct SeenEntry(byte Tag, ushort Version);

/// <summary>A peer declaration accepted from the wire.</summary>
public readonly record struct PeerDeclaration(byte Tag, ushort Version, byte[] Value);

/// <summary>
/// Encoders and decoders for link fields other than the negotiation fields kept
/// by <see cref="SessionDeclarationState"/>. Every integer is big-endian.
/// </summary>
public static class SessionFieldCodec
{
    public const int ReportValueSize = 37;
    public const int HopSize = 13;
    public const int MaxHopsPerField = 19;
    public const int MaxPorts = 64;

    public static byte[] EncodeReportValue(PathReport report)
    {
        var value = new byte[ReportValueSize];
        value[0] = report.Path;
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(1), report.Counter);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(9), report.Packets);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(17), report.Bytes);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(25), report.ReceivedAtMicros);
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(33), report.HoldMicros);
        return value;
    }

    public static TunnelField EncodeReport(PathReport report) =>
        new(LinkFieldTags.Report, EncodeReportValue(report));

    public static bool TryDecodeReport(ReadOnlySpan<byte> value, out PathReport report)
    {
        if (value.Length < ReportValueSize)
        {
            report = default;
            return false;
        }
        report = new PathReport(
            value[0],
            BinaryPrimitives.ReadUInt64BigEndian(value[1..9]),
            BinaryPrimitives.ReadUInt64BigEndian(value[9..17]),
            BinaryPrimitives.ReadUInt64BigEndian(value[17..25]),
            BinaryPrimitives.ReadUInt64BigEndian(value[25..33]),
            BinaryPrimitives.ReadUInt32BigEndian(value[33..37]));
        return true;
    }

    public static byte[] EncodeSeenValue(IReadOnlyList<SeenEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count > 85) throw new ArgumentException("a seen field holds at most 85 entries", nameof(entries));
        var value = new byte[entries.Count * 3];
        for (int i = 0; i < entries.Count; i++)
        {
            value[i * 3] = entries[i].Tag;
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(i * 3 + 1), entries[i].Version);
        }
        return value;
    }

    public static TunnelField EncodeSeen(IReadOnlyList<SeenEntry> entries) =>
        new(LinkFieldTags.Seen, EncodeSeenValue(entries));

    public static IReadOnlyList<SeenEntry> DecodeSeen(ReadOnlySpan<byte> value)
    {
        int count = value.Length / 3;
        if (count == 0) return Array.Empty<SeenEntry>();
        var entries = new List<SeenEntry>(count);
        for (int i = 0; i + 3 <= value.Length; i += 3)
            entries.Add(new SeenEntry(value[i], BinaryPrimitives.ReadUInt16BigEndian(value[(i + 1)..])));
        return entries;
    }

    public static TunnelField EncodeHopsWanted() => new(LinkFieldTags.HopsWanted, Array.Empty<byte>());

    public static byte[] EncodeHopsValue(IReadOnlyList<HopReport> hops, int start = 0)
    {
        ArgumentNullException.ThrowIfNull(hops);
        if (start < 0 || start > hops.Count) throw new ArgumentOutOfRangeException(nameof(start));
        int count = Math.Min(MaxHopsPerField, hops.Count - start);
        var value = new byte[count * HopSize];
        for (int i = 0; i < count; i++)
        {
            HopReport hop = hops[start + i];
            int offset = i * HopSize;
            value[offset] = hop.Hop;
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(offset + 1), hop.RttMilliseconds);
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(offset + 3), hop.LossQ16);
            BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(offset + 5), hop.RateKbps);
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(offset + 9), hop.WindowLow);
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(offset + 11), hop.WindowHigh);
        }
        return value;
    }

    public static IReadOnlyList<TunnelField> EncodeHopsFields(IReadOnlyList<HopReport> hops)
    {
        ArgumentNullException.ThrowIfNull(hops);
        if (hops.Count == 0)
            return new[] { new TunnelField(LinkFieldTags.Hops, Array.Empty<byte>()) };
        var fields = new List<TunnelField>((hops.Count + MaxHopsPerField - 1) / MaxHopsPerField);
        for (int start = 0; start < hops.Count; start += MaxHopsPerField)
            fields.Add(new TunnelField(LinkFieldTags.Hops, EncodeHopsValue(hops, start)));
        return fields;
    }

    public static IReadOnlyList<HopReport> DecodeHops(ReadOnlySpan<byte> value)
    {
        int count = value.Length / HopSize;
        if (count == 0) return Array.Empty<HopReport>();
        var hops = new List<HopReport>(count);
        for (int offset = 0; offset + HopSize <= value.Length; offset += HopSize)
        {
            hops.Add(new HopReport(
                value[offset],
                BinaryPrimitives.ReadUInt16BigEndian(value[(offset + 1)..]),
                BinaryPrimitives.ReadUInt16BigEndian(value[(offset + 3)..]),
                BinaryPrimitives.ReadUInt32BigEndian(value[(offset + 5)..]),
                BinaryPrimitives.ReadUInt16BigEndian(value[(offset + 9)..]),
                BinaryPrimitives.ReadUInt16BigEndian(value[(offset + 11)..])));
        }
        return hops;
    }

    public static byte[] EncodeCarryValue(byte paths) => new[] { paths };

    public static byte[] EncodePortsValue(IReadOnlyList<ushort> ports)
    {
        ArgumentNullException.ThrowIfNull(ports);
        if (ports.Count == 0 || ports.Count > MaxPorts)
            throw new ArgumentOutOfRangeException(nameof(ports), $"a ports declaration holds 1..{MaxPorts} ports");
        var value = new byte[ports.Count * 2];
        for (int i = 0; i < ports.Count; i++)
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(i * 2), ports[i]);
        return value;
    }

    public static byte[] EncodeReportsWantedValue(uint intervalMicros)
    {
        var value = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(value, intervalMicros);
        return value;
    }

    /// <summary>Builds one versioned declaration field: tag | len | version u16 | value.</summary>
    public static TunnelField EncodeVersioned(byte tag, ushort version, ReadOnlySpan<byte> value)
    {
        if (!LinkFieldTags.IsDeclaration(tag))
            throw new ArgumentOutOfRangeException(nameof(tag), "not a declaration tag");
        if (value.Length > byte.MaxValue - 2)
            throw new ArgumentException("a versioned declaration value is at most 253 bytes", nameof(value));
        var encoded = new byte[2 + value.Length];
        BinaryPrimitives.WriteUInt16BigEndian(encoded, version);
        value.CopyTo(encoded.AsSpan(2));
        return new TunnelField(tag, encoded);
    }

    public static TunnelField EncodeCarryDeclaration(ushort version, byte paths) =>
        EncodeVersioned(LinkFieldTags.CarryDeclaration, version, EncodeCarryValue(paths));

    public static TunnelField EncodePortsDeclaration(ushort version, IReadOnlyList<ushort> ports) =>
        EncodeVersioned(LinkFieldTags.PortsDeclaration, version, EncodePortsValue(ports));

    public static TunnelField EncodeReportsWantedDeclaration(ushort version, uint intervalMicros) =>
        EncodeVersioned(LinkFieldTags.ReportsWantedDeclaration, version, EncodeReportsWantedValue(intervalMicros));

    public static TunnelField EncodeInPlaceOfDeclaration(ushort version, ReadOnlySpan<byte> sealedOldPacket) =>
        EncodeVersioned(LinkFieldTags.InPlaceOfDeclaration, version, sealedOldPacket);

    /// <summary>Splits a versioned declaration value into version and the bytes after the version.</summary>
    public static bool TryDecodeVersioned(ReadOnlySpan<byte> value, out ushort version, out byte[] payload)
    {
        if (value.Length < 2)
        {
            version = 0;
            payload = Array.Empty<byte>();
            return false;
        }
        version = BinaryPrimitives.ReadUInt16BigEndian(value);
        payload = value[2..].ToArray();
        return true;
    }

    public static bool TryDecodeCarry(ushort version, ReadOnlySpan<byte> payload, out byte paths)
    {
        paths = payload.Length >= 1 ? payload[0] : (byte)0;
        return payload.Length >= 1;
    }

    public static bool TryDecodePorts(ushort version, ReadOnlySpan<byte> payload, out IReadOnlyList<ushort> ports)
    {
        if (payload.Length < 2)
        {
            ports = Array.Empty<ushort>();
            return false;
        }
        int count = Math.Min(payload.Length / 2, MaxPorts);
        var result = new ushort[count];
        for (int i = 0; i < count; i++)
            result[i] = BinaryPrimitives.ReadUInt16BigEndian(payload[(i * 2)..]);
        ports = result;
        return true;
    }

    public static bool TryDecodeReportsWanted(ushort version, ReadOnlySpan<byte> payload, out uint intervalMicros)
    {
        if (payload.Length < 4)
        {
            intervalMicros = 0;
            return false;
        }
        intervalMicros = BinaryPrimitives.ReadUInt32BigEndian(payload);
        return true;
    }

    /// <summary>Serial-number comparison for declaration versions; a positive difference means candidate is newer.</summary>
    public static bool IsNewerVersion(ushort candidate, ushort current) =>
        unchecked((short)(candidate - current)) > 0;
}
