using System.Buffers.Binary;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

public enum IpVersion : byte
{
    IPv4 = 4,
    IPv6 = 6,
}

/// <summary>IP protocol / IPv6 next-header numbers used by the pipeline.</summary>
public static class IpProtocol
{
    public const byte Icmp = 1;
    public const byte Tcp = 6;
    public const byte Udp = 17;
    public const byte IcmpV6 = 58;
    public const byte NoNextHeader = 59;
}

/// <summary>
/// Decoded IPv4/IPv6 header fields. Stores offsets instead of spans so it can be kept across
/// awaits; the caller keeps the packet buffer alive.
/// </summary>
public readonly struct ParsedIpPacket
{
    public IpVersion Version { get; internal init; }
    public AddressFamily AddressFamily => Version == IpVersion.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
    /// <summary>Length of the base IPv4 header (including options) or the fixed 40-byte IPv6 header.</summary>
    public int HeaderLength { get; internal init; }
    /// <summary>Offset of the upper-layer payload (after IPv4 options or IPv6 extension headers).</summary>
    public int PayloadOffset { get; internal init; }
    /// <summary>Validated IP total length (IPv4 header + payload; IPv6 40 + payload length). Trailing buffer bytes are ignored.</summary>
    public int TotalLength { get; internal init; }
    /// <summary>Upper-layer payload length (after IPv4 options or IPv6 extension headers).</summary>
    public int PayloadLength { get; internal init; }
    public byte TrafficClass { get; internal init; }
    public byte Dscp => (byte)(TrafficClass >> 2);
    public byte Ecn => (byte)(TrafficClass & 0x03);
    public uint FlowLabel { get; internal init; }
    /// <summary>IPv4 identification or the IPv6 fragment header identification (0 when absent).</summary>
    public uint Identification { get; internal init; }
    public bool DontFragment { get; internal init; }
    public bool MoreFragments { get; internal init; }
    /// <summary>Fragment offset in bytes (IPv4 13-bit field * 8, IPv6 fragment header offset * 8).</summary>
    public int FragmentOffset { get; internal init; }
    public bool IsFragmented => MoreFragments || FragmentOffset != 0;
    public bool HasIpv6ExtensionHeaders { get; internal init; }
    public byte HopLimit { get; internal init; }
    /// <summary>Upper-layer protocol after walking IPv6 extension headers.</summary>
    public byte Protocol { get; internal init; }
    public IpAddress Source { get; internal init; }
    public IpAddress Destination { get; internal init; }
}

/// <summary>Bounds-safe IPv4/IPv6 header parsing and writing. No input can make TryParse throw.</summary>
public static class IpPacketCodec
{
    public const int MinIPv4HeaderLength = 20;
    public const int MaxIPv4HeaderLength = 60;
    public const int MinIPv6HeaderLength = 40;
    public const int MaxPacketLength = MinIPv6HeaderLength + ushort.MaxValue;
    public const int MaxIpv6ExtensionHeaders = 8;

    /// <summary>
    /// Parses an IPv4 or IPv6 packet. <paramref name="verifyHeaderChecksum"/> checks the IPv4 header
    /// checksum only; IPv6 has no header checksum.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out ParsedIpPacket parsed, out PacketError error, bool verifyHeaderChecksum = true)
    {
        if (packet.Length == 0)
        {
            parsed = default;
            error = PacketError.TooShort;
            return false;
        }

        int version = packet[0] >> 4;
        if (version == 4) return TryParseIPv4(packet, out parsed, out error, verifyHeaderChecksum);
        if (version == 6) return TryParseIPv6(packet, out parsed, out error);

        parsed = default;
        error = PacketError.UnsupportedVersion;
        return false;
    }

    /// <summary>Parses a packet or throws <see cref="PacketFormatException"/> with a typed error.</summary>
    public static ParsedIpPacket Parse(ReadOnlySpan<byte> packet, bool verifyHeaderChecksum = true)
    {
        if (!TryParse(packet, out var parsed, out var error, verifyHeaderChecksum)) throw new PacketFormatException(error);
        return parsed;
    }

    private static bool TryParseIPv4(ReadOnlySpan<byte> packet, out ParsedIpPacket parsed, out PacketError error, bool verifyHeaderChecksum)
    {
        parsed = default;
        error = PacketError.None;
        if (packet.Length < MinIPv4HeaderLength) { error = PacketError.TooShort; return false; }
        if (packet.Length > ushort.MaxValue) { error = PacketError.PacketTooLarge; return false; }

        int headerLength = (packet[0] & 0x0F) * 4;
        if (headerLength < MinIPv4HeaderLength) { error = PacketError.InvalidHeaderLength; return false; }
        if (packet.Length < headerLength) { error = PacketError.TruncatedHeader; return false; }

        int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (totalLength < headerLength) { error = PacketError.InvalidTotalLength; return false; }
        if (totalLength > packet.Length) { error = PacketError.TruncatedPacket; return false; }
        if (verifyHeaderChecksum && !InternetChecksum.Verify(packet[..headerLength])) { error = PacketError.BadHeaderChecksum; return false; }

        ushort fragmentField = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]);
        parsed = new ParsedIpPacket
        {
            Version = IpVersion.IPv4,
            HeaderLength = headerLength,
            PayloadOffset = headerLength,
            TotalLength = totalLength,
            PayloadLength = totalLength - headerLength,
            TrafficClass = packet[1],
            FlowLabel = 0,
            Identification = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]),
            DontFragment = (fragmentField & 0x4000) != 0,
            MoreFragments = (fragmentField & 0x2000) != 0,
            FragmentOffset = (fragmentField & 0x1FFF) * 8,
            HopLimit = packet[8],
            Protocol = packet[9],
            Source = IpAddress.Read(packet[12..], AddressFamily.InterNetwork),
            Destination = IpAddress.Read(packet[16..], AddressFamily.InterNetwork),
        };
        return true;
    }

    private static bool TryParseIPv6(ReadOnlySpan<byte> packet, out ParsedIpPacket parsed, out PacketError error)
    {
        parsed = default;
        error = PacketError.None;
        if (packet.Length < MinIPv6HeaderLength) { error = PacketError.TooShort; return false; }
        if (packet.Length > MaxPacketLength) { error = PacketError.PacketTooLarge; return false; }

        int trafficClass = ((packet[0] & 0x0F) << 4) | (packet[1] >> 4);
        uint flowLabel = ((uint)(packet[1] & 0x0F) << 16) | ((uint)packet[2] << 8) | packet[3];
        int payloadLength = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        if (payloadLength == 0 && packet.Length > MinIPv6HeaderLength) { error = PacketError.JumboPayloadUnsupported; return false; }

        int totalLength = MinIPv6HeaderLength + payloadLength;
        if (totalLength > packet.Length) { error = PacketError.TruncatedPacket; return false; }

        byte nextHeader = packet[6];
        int offset = MinIPv6HeaderLength;
        int extensionCount = 0;
        bool hasExtensions = false;
        uint identification = 0;
        bool moreFragments = false;
        int fragmentOffset = 0;

        while (true)
        {
            if (nextHeader is 0 or 43 or 60)
            {
                if (offset + 2 > totalLength) { error = PacketError.TruncatedHeader; return false; }
                if (++extensionCount > MaxIpv6ExtensionHeaders) { error = PacketError.ExtensionChainTooLong; return false; }
                int length = (packet[offset + 1] + 1) * 8;
                if (offset + length > totalLength) { error = PacketError.TruncatedHeader; return false; }
                hasExtensions = true;
                nextHeader = packet[offset];
                offset += length;
                continue;
            }

            if (nextHeader == 44)
            {
                if (offset + 8 > totalLength) { error = PacketError.TruncatedHeader; return false; }
                if (++extensionCount > MaxIpv6ExtensionHeaders) { error = PacketError.ExtensionChainTooLong; return false; }
                hasExtensions = true;
                ushort fragmentField = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]);
                moreFragments = (fragmentField & 0x0001) != 0;
                fragmentOffset = (fragmentField >> 3) * 8;
                identification = BinaryPrimitives.ReadUInt32BigEndian(packet[(offset + 4)..]);
                nextHeader = packet[offset];
                offset += 8;
                // Only the first fragment starts with the upper-layer header and any subsequent
                // extension headers; later fragments carry opaque payload data.
                if (fragmentOffset != 0) break;
                continue;
            }

            break;
        }

        parsed = new ParsedIpPacket
        {
            Version = IpVersion.IPv6,
            HeaderLength = MinIPv6HeaderLength,
            PayloadOffset = offset,
            TotalLength = totalLength,
            PayloadLength = totalLength - offset,
            TrafficClass = (byte)trafficClass,
            FlowLabel = flowLabel,
            Identification = identification,
            DontFragment = false,
            MoreFragments = moreFragments,
            FragmentOffset = fragmentOffset,
            HasIpv6ExtensionHeaders = hasExtensions,
            HopLimit = packet[7],
            Protocol = nextHeader,
            Source = IpAddress.Read(packet[8..], AddressFamily.InterNetworkV6),
            Destination = IpAddress.Read(packet[24..], AddressFamily.InterNetworkV6),
        };
        return true;
    }

    /// <summary>Writes an IPv4 header with checksum and returns its length (20..60).</summary>
    public static int WriteIPv4Header(
        Span<byte> destination,
        IpAddress source,
        IpAddress destinationAddress,
        byte protocol,
        int payloadLength,
        byte hopLimit = 64,
        ushort identification = 0,
        bool dontFragment = true,
        bool moreFragments = false,
        int fragmentOffset = 0,
        byte trafficClass = 0,
        ReadOnlySpan<byte> options = default)
    {
        if (!source.IsIPv4 || !destinationAddress.IsIPv4) throw new ArgumentException("IPv4 header requires IPv4 addresses.");
        if (payloadLength < 0) throw new ArgumentOutOfRangeException(nameof(payloadLength));
        if (options.Length > 40 || (options.Length & 3) != 0) throw new ArgumentException("IPv4 options must be 0..40 bytes and a multiple of 4.", nameof(options));
        if (fragmentOffset < 0 || fragmentOffset > 0x1FFF * 8 || (fragmentOffset & 7) != 0) throw new ArgumentOutOfRangeException(nameof(fragmentOffset));
        int headerLength = MinIPv4HeaderLength + options.Length;
        int totalLength = headerLength + payloadLength;
        if (totalLength > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(payloadLength), "IPv4 total length exceeds 65535.");
        if (destination.Length < headerLength) throw new ArgumentException("Destination is too short for the IPv4 header.", nameof(destination));

        Span<byte> header = destination[..headerLength];
        header[0] = (byte)(0x40 | (headerLength >> 2));
        header[1] = trafficClass;
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], (ushort)totalLength);
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], identification);
        int flags = (dontFragment ? 0x4000 : 0) | (moreFragments ? 0x2000 : 0) | (fragmentOffset >> 3);
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], (ushort)flags);
        header[8] = hopLimit;
        header[9] = protocol;
        header[10] = 0;
        header[11] = 0;
        source.WriteTo(header[12..]);
        destinationAddress.WriteTo(header[16..]);
        if (!options.IsEmpty) options.CopyTo(header[20..]);
        BinaryPrimitives.WriteUInt16BigEndian(header[10..], InternetChecksum.Compute(header));
        return headerLength;
    }

    /// <summary>Writes a 40-byte IPv6 header (no extension headers) and returns 40.</summary>
    public static int WriteIPv6Header(
        Span<byte> destination,
        IpAddress source,
        IpAddress destinationAddress,
        byte nextHeader,
        int payloadLength,
        byte hopLimit = 64,
        byte trafficClass = 0,
        uint flowLabel = 0)
    {
        if (!source.IsIPv6 || !destinationAddress.IsIPv6) throw new ArgumentException("IPv6 header requires IPv6 addresses.");
        if (payloadLength < 0 || payloadLength > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(payloadLength));
        if (flowLabel > 0xFFFFF) throw new ArgumentOutOfRangeException(nameof(flowLabel));
        if (destination.Length < MinIPv6HeaderLength) throw new ArgumentException("Destination is too short for the IPv6 header.", nameof(destination));

        Span<byte> header = destination[..MinIPv6HeaderLength];
        header[0] = (byte)((6 << 4) | (trafficClass >> 4));
        header[1] = (byte)((((uint)trafficClass & 0x0F) << 4) | ((flowLabel >> 16) & 0x0F));
        header[2] = (byte)(flowLabel >> 8);
        header[3] = (byte)flowLabel;
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], (ushort)payloadLength);
        header[6] = nextHeader;
        header[7] = hopLimit;
        source.WriteTo(header[8..]);
        destinationAddress.WriteTo(header[24..]);
        return MinIPv6HeaderLength;
    }
}
