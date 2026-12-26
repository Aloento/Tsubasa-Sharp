using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.L3Vpn;

/// <summary>Portable ICMP error kinds the userspace gateway can synthesize from packet context.</summary>
public enum L3VpnIcmpErrorKind
{
    DestinationUnreachable = 0,
    TimeExceeded,
    ProtocolUnreachable,
    PortUnreachable,
    AdministrativelyProhibited,
}

/// <summary>Strict, bounded metadata for one complete IPv4 or IPv6 packet.</summary>
public readonly struct L3VpnPacket
{
    /// <summary>Creates metadata with the default fragment-header offset of -1 and unspecified addresses.</summary>
    public L3VpnPacket()
    {
        Source = IPAddress.None;
        Destination = IPAddress.None;
    }

    public AddressFamily AddressFamily { get; init; }
    /// <summary>Upper-layer protocol after the IPv6 extension chain (IPv4 protocol for fragments).</summary>
    public byte Protocol { get; init; }
    public IPAddress Source { get; init; }
    public IPAddress Destination { get; init; }
    public byte HopLimit { get; init; }
    public int TotalLength { get; init; }
    /// <summary>Bytes before the upper-layer header (IPv4 header and options, or the IPv6 extension chain and fragment header).</summary>
    public int HeaderLength { get; init; }
    public int TransportOffset => HeaderLength;
    public int TransportLength => TotalLength - HeaderLength;
    public bool IsFragmented { get; init; }
    /// <summary>Fragment offset in bytes; zero for the first fragment and for unfragmented packets.</summary>
    public int FragmentOffset { get; init; }
    /// <summary>True when this is a non-final fragment (IPv4 MF flag or IPv6 M flag).</summary>
    public bool MoreFragments { get; init; }
    /// <summary>IPv4 identification or IPv6 fragment identification; zero for unfragmented packets.</summary>
    public uint Identification { get; init; }
    /// <summary>Byte offset of the IPv6 fragment header, or -1 when there is none (always -1 for IPv4).</summary>
    public int Ipv6FragmentHeaderOffset { get; init; } = -1;
    public bool IsIcmpEchoRequest { get; init; }
}

/// <summary>
/// Strict IPv4/IPv6 packet parsing plus the small set of packet rewrites the gateway needs:
/// TTL/hop-limit decrement and ICMP/ICMPv6 echo replies. Unsupported or malformed packets fail
/// closed without throwing. Checksum helpers are exposed for tests and packet builders.
/// </summary>
public static class L3VpnPacketCodec
{
    private const int Ipv4HeaderBytes = 20;
    private const int Ipv6HeaderBytes = 40;
    private const int IcmpEchoHeaderBytes = 8;
    private const int MaxIpv6Extensions = 16;
    private const byte Ipv4Icmp = 1;
    private const byte Ipv6Icmp = 58;
    private const byte Ipv6HopByHop = 0;
    private const byte Ipv6Fragment = 44;
    private const byte Ipv6Authentication = 51;
    private const byte Ipv6Routing = 43;
    private const byte Ipv6Destination = 60;

    /// <summary>Returns true only for IPv4/IPv6 unicast-shaped addresses (not unspecified, multicast, or IPv4 broadcast/reserved).</summary>
    public static bool IsUnicast(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            if (bytes.Length != 4) return false;
            if (bytes[0] == 0) return false;
            if (bytes[0] >= 224) return false;
            return true;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (bytes.Length != 16) return false;
            bool any = false;
            foreach (byte value in bytes) any |= value != 0;
            if (!any) return false;
            if (bytes[0] == 0xFF) return false;
            if (IsIpv4Mapped(bytes)) return false;
            return true;
        }
        return false;
    }

    public static bool TryParse(ReadOnlySpan<byte> packet, out L3VpnPacket parsed, out string? error)
    {
        parsed = default;
        error = null;
        if (packet.Length < Ipv4HeaderBytes) { error = "The packet is shorter than an IPv4 header."; return false; }
        int version = packet[0] >> 4;
        if (version == 4) return TryParseIpv4(packet, out parsed, out error);
        if (version == 6) return TryParseIpv6(packet, out parsed, out error);
        error = "The IP version is not 4 or 6.";
        return false;
    }

    /// <summary>Builds an echo reply for an unfragmented, checksum-valid ICMPv4/ICMPv6 echo request.</summary>
    public static bool TryCreateIcmpEchoReply(ReadOnlySpan<byte> request, out byte[] reply)
    {
        reply = [];
        if (!TryParse(request, out L3VpnPacket parsed, out _)) return false;
        if (parsed.IsFragmented || !parsed.IsIcmpEchoRequest) return false;
        int offset = parsed.TransportOffset;
        int icmpLength = parsed.TotalLength - offset;
        if (icmpLength < IcmpEchoHeaderBytes) return false;
        bool ipv4 = parsed.AddressFamily == AddressFamily.InterNetwork;
        byte requestType = ipv4 ? (byte)8 : (byte)128;
        byte replyType = ipv4 ? (byte)0 : (byte)129;
        if (request[offset] != requestType || request[offset + 1] != 0) return false;
        if (ipv4)
        {
            if (Fold(SumWords(request.Slice(offset))) != 0xFFFF) return false;
        }
        else
        {
            uint sum = PseudoHeaderSum(parsed.Source, parsed.Destination, icmpLength, Ipv6Icmp) + SumWords(request.Slice(offset));
            if (Fold(sum) != 0xFFFF) return false;
        }

        byte[] result = request.ToArray();
        if (ipv4)
        {
            byte[] source = request.Slice(12, 4).ToArray();
            request.Slice(16, 4).CopyTo(result.AsSpan(12, 4));
            source.CopyTo(result, 16);
            result[8] = 64;
            result[10] = 0;
            result[11] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(10), ComputeChecksum(result.AsSpan(0, parsed.HeaderLength)));
        }
        else
        {
            byte[] source = request.Slice(8, 16).ToArray();
            request.Slice(24, 16).CopyTo(result.AsSpan(8, 16));
            source.CopyTo(result, 24);
            result[7] = 64;
        }

        result[offset] = replyType;
        result[offset + 1] = 0;
        result[offset + 2] = 0;
        result[offset + 3] = 0;
        ushort checksum;
        if (ipv4)
        {
            checksum = ComputeChecksum(result.AsSpan(offset, icmpLength));
        }
        else
        {
            ReadOnlySpan<byte> replySource = result.AsSpan(8, 16);
            ReadOnlySpan<byte> replyDestination = result.AsSpan(24, 16);
            uint sum = PseudoHeaderSum(replySource, replyDestination, icmpLength, Ipv6Icmp) + SumWords(result.AsSpan(offset, icmpLength));
            checksum = (ushort)~Fold(sum);
        }
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(offset + 2), checksum);
        reply = result;
        return true;
    }

    /// <summary>
    /// Returns true when the packet is an ICMPv4/ICMPv6 error message. ICMP errors must never be
    /// originated in response to another ICMP error.
    /// </summary>
    public static bool IsIcmpError(ReadOnlySpan<byte> packet, in L3VpnPacket parsed)
    {
        if (parsed.TransportLength < IcmpEchoHeaderBytes) return false;
        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            if (parsed.Protocol != Ipv4Icmp) return false;
            byte type = packet[parsed.TransportOffset];
            return type is 3 or 4 or 5 or 11 or 12;
        }
        if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (parsed.Protocol != Ipv6Icmp) return false;
            return packet[parsed.TransportOffset] < 128;
        }
        return false;
    }

    /// <summary>
    /// Builds a compact ICMPv4/ICMPv6 error message quoting the original IP header and leading payload.
    /// Fragments, malformed packets and ICMP errors return false and must be dropped silently by the
    /// caller so error loops are impossible. The reply source is the original destination (the hop
    /// that declined to deliver the packet) and the reply destination is the original source.
    /// </summary>
    public static bool TryCreateIcmpError(ReadOnlySpan<byte> original, L3VpnIcmpErrorKind kind, out byte[] reply)
    {
        reply = [];
        if (!Enum.IsDefined(kind)) return false;
        if (!TryParse(original, out L3VpnPacket parsed, out _)) return false;
        if (parsed.IsFragmented) return false;
        if (IsIcmpError(original, parsed)) return false;

        bool ipv4 = parsed.AddressFamily == AddressFamily.InterNetwork;
        int quoteLength = ipv4
            ? Math.Min(original.Length, parsed.HeaderLength + 8)
            // RFC 4443: quote as much as possible without exceeding the IPv6 minimum MTU.
            : Math.Min(original.Length, 1280 - Ipv6HeaderBytes - IcmpEchoHeaderBytes);
        int icmpLength = IcmpEchoHeaderBytes + quoteLength;

        byte type;
        byte code;
        if (ipv4)
        {
            (type, code) = kind switch
            {
                L3VpnIcmpErrorKind.DestinationUnreachable => ((byte)3, (byte)0),
                L3VpnIcmpErrorKind.TimeExceeded => ((byte)11, (byte)0),
                L3VpnIcmpErrorKind.ProtocolUnreachable => ((byte)3, (byte)2),
                L3VpnIcmpErrorKind.PortUnreachable => ((byte)3, (byte)3),
                L3VpnIcmpErrorKind.AdministrativelyProhibited => ((byte)3, (byte)13),
                _ => ((byte)0, (byte)0),
            };
        }
        else
        {
            (type, code) = kind switch
            {
                L3VpnIcmpErrorKind.DestinationUnreachable => ((byte)1, (byte)0),
                L3VpnIcmpErrorKind.TimeExceeded => ((byte)3, (byte)0),
                L3VpnIcmpErrorKind.ProtocolUnreachable => ((byte)4, (byte)1),
                L3VpnIcmpErrorKind.PortUnreachable => ((byte)1, (byte)4),
                L3VpnIcmpErrorKind.AdministrativelyProhibited => ((byte)1, (byte)1),
                _ => ((byte)0, (byte)0),
            };
        }
        if (type == 0) return false;

        int headerLength = ipv4 ? Ipv4HeaderBytes : Ipv6HeaderBytes;
        byte[] result = new byte[headerLength + icmpLength];
        Span<byte> ipHeader = result.AsSpan(0, headerLength);
        if (ipv4)
        {
            ipHeader[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(ipHeader.Slice(2, 2), (ushort)result.Length);
            ipHeader[8] = 64;
            ipHeader[9] = Ipv4Icmp;
            parsed.Destination.GetAddressBytes().CopyTo(ipHeader.Slice(12, 4));
            parsed.Source.GetAddressBytes().CopyTo(ipHeader.Slice(16, 4));
            BinaryPrimitives.WriteUInt16BigEndian(ipHeader.Slice(10, 2), ComputeChecksum(ipHeader));
        }
        else
        {
            ipHeader[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(ipHeader.Slice(4, 2), (ushort)icmpLength);
            ipHeader[6] = Ipv6Icmp;
            ipHeader[7] = 64;
            parsed.Destination.GetAddressBytes().CopyTo(ipHeader.Slice(8, 16));
            parsed.Source.GetAddressBytes().CopyTo(ipHeader.Slice(24, 16));
        }

        Span<byte> icmp = result.AsSpan(headerLength, icmpLength);
        icmp[0] = type;
        icmp[1] = code;
        original.Slice(0, quoteLength).CopyTo(icmp.Slice(IcmpEchoHeaderBytes));
        if (ipv4)
        {
            BinaryPrimitives.WriteUInt16BigEndian(icmp.Slice(2, 2), ComputeChecksum(icmp));
        }
        else
        {
            ReadOnlySpan<byte> replySource = ipHeader.Slice(8, 16);
            ReadOnlySpan<byte> replyDestination = ipHeader.Slice(24, 16);
            ushort checksum = (ushort)~Fold(PseudoHeaderSum(replySource, replyDestination, icmpLength, Ipv6Icmp) + SumWords(icmp));
            BinaryPrimitives.WriteUInt16BigEndian(icmp.Slice(2, 2), checksum);
        }
        reply = result;
        return true;
    }

    /// <summary>Copies a valid packet and decrements its TTL/hop limit. Returns false at zero or one hop remaining.</summary>
    public static bool TryDecrementHopLimit(ReadOnlySpan<byte> packet, out byte[] forwarded)
    {
        forwarded = [];
        if (!TryParse(packet, out L3VpnPacket parsed, out _)) return false;
        if (parsed.HopLimit <= 1) return false;
        byte[] copy = packet.ToArray();
        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            copy[8] = (byte)(copy[8] - 1);
            copy[10] = 0;
            copy[11] = 0;
            ushort checksum = ComputeChecksum(copy.AsSpan(0, parsed.HeaderLength));
            BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(10), checksum);
        }
        else
        {
            copy[7] = (byte)(copy[7] - 1);
        }
        forwarded = copy;
        return true;
    }

    /// <summary>Ones-complement Internet checksum over a whole message (checksum field included or zeroed by the caller).</summary>
    public static ushort ComputeChecksum(ReadOnlySpan<byte> data) => (ushort)~Fold(SumWords(data));

    internal static uint SumWords(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int index = 0;
        for (; index + 1 < data.Length; index += 2)
            sum += (uint)((data[index] << 8) | data[index + 1]);
        if (index < data.Length) sum += (uint)(data[index] << 8);
        return sum;
    }

    private static ushort Fold(uint sum)
    {
        while ((sum >> 16) != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)sum;
    }

    private static uint PseudoHeaderSum(IPAddress source, IPAddress destination, int upperLayerLength, byte protocol) =>
        PseudoHeaderSum(source.GetAddressBytes(), destination.GetAddressBytes(), upperLayerLength, protocol);

    private static uint PseudoHeaderSum(ReadOnlySpan<byte> source, ReadOnlySpan<byte> destination, int upperLayerLength, byte protocol)
    {
        uint sum = SumWords(source) + SumWords(destination);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)upperLayerLength);
        sum += SumWords(length);
        sum += protocol;
        return sum;
    }

    private static bool TryParseIpv4(ReadOnlySpan<byte> packet, out L3VpnPacket parsed, out string? error)
    {
        parsed = default;
        error = null;
        int headerLength = (packet[0] & 0x0F) * 4;
        if (headerLength < Ipv4HeaderBytes) { error = "The IPv4 header length is invalid."; return false; }
        if (packet.Length < headerLength) { error = "The IPv4 header is truncated."; return false; }
        int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        if (totalLength != packet.Length) { error = "The IPv4 total length does not match the packet length."; return false; }
        if (totalLength < headerLength) { error = "The IPv4 total length is shorter than its header."; return false; }
        if (Fold(SumWords(packet.Slice(0, headerLength))) != 0xFFFF) { error = "The IPv4 header checksum is invalid."; return false; }
        int flagsAndFragment = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6, 2));
        if ((flagsAndFragment & 0x8000) != 0) { error = "The reserved IPv4 flag is set."; return false; }
        bool moreFragments = (flagsAndFragment & 0x2000) != 0;
        int fragmentOffset = flagsAndFragment & 0x1FFF;
        int fragmentOffsetBytes = fragmentOffset * 8;
        int payloadLength = totalLength - headerLength;
        if (moreFragments && payloadLength % 8 != 0) { error = "A non-final IPv4 fragment payload is not a multiple of 8 bytes."; return false; }
        if (fragmentOffsetBytes > 0 && payloadLength == 0) { error = "An IPv4 fragment is empty."; return false; }
        bool fragmented = moreFragments || fragmentOffsetBytes != 0;
        byte protocol = packet[9];
        var source = new IPAddress(packet.Slice(12, 4));
        var destination = new IPAddress(packet.Slice(16, 4));
        parsed = new L3VpnPacket
        {
            AddressFamily = AddressFamily.InterNetwork,
            Protocol = protocol,
            Source = source,
            Destination = destination,
            HopLimit = packet[8],
            TotalLength = totalLength,
            HeaderLength = headerLength,
            IsFragmented = fragmented,
            FragmentOffset = fragmentOffsetBytes,
            MoreFragments = moreFragments,
            Identification = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4, 2)),
            IsIcmpEchoRequest = !fragmented && protocol == Ipv4Icmp && payloadLength >= IcmpEchoHeaderBytes
                && packet[headerLength] == 8 && packet[headerLength + 1] == 0,
        };
        return true;
    }

    private static bool TryParseIpv6(ReadOnlySpan<byte> packet, out L3VpnPacket parsed, out string? error)
    {
        parsed = default;
        error = null;
        int payloadLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4, 2));
        if (payloadLength == 0) { error = "IPv6 jumbograms and empty payloads are not supported."; return false; }
        int totalLength = Ipv6HeaderBytes + payloadLength;
        if (totalLength != packet.Length) { error = "The IPv6 payload length does not match the packet length."; return false; }
        byte nextHeader = packet[6];
        int offset = Ipv6HeaderBytes;
        int extensionCount = 0;
        bool sawFragment = false;
        bool fragmented = false;
        int fragmentOffsetBytes = 0;
        uint identification = 0;
        bool moreFragmentsFlag = false;
        int fragmentHeaderOffset = -1;
        while (offset < totalLength)
        {
            if (nextHeader is Ipv6HopByHop or Ipv6Routing or Ipv6Destination)
            {
                if (offset + 2 > totalLength) { error = "An IPv6 extension header is truncated."; return false; }
                int headerLength = (packet[offset + 1] + 1) * 8;
                if (offset + headerLength > totalLength) { error = "An IPv6 extension header exceeds the packet."; return false; }
                nextHeader = packet[offset];
                offset += headerLength;
                if (++extensionCount > MaxIpv6Extensions) { error = "Too many IPv6 extension headers."; return false; }
                continue;
            }
            if (nextHeader == Ipv6Authentication)
            {
                if (offset + 2 > totalLength) { error = "The IPv6 authentication header is truncated."; return false; }
                int headerLength = (packet[offset + 1] + 2) * 4;
                if (offset + headerLength > totalLength) { error = "The IPv6 authentication header exceeds the packet."; return false; }
                nextHeader = packet[offset];
                offset += headerLength;
                if (++extensionCount > MaxIpv6Extensions) { error = "Too many IPv6 extension headers."; return false; }
                continue;
            }
            if (nextHeader == Ipv6Fragment)
            {
                if (sawFragment) { error = "Duplicate IPv6 fragment headers."; return false; }
                sawFragment = true;
                if (offset + 8 > totalLength) { error = "The IPv6 fragment header is truncated."; return false; }
                int fragmentField = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2));
                if ((fragmentField & 0x0006) != 0) { error = "Reserved IPv6 fragment bits are set."; return false; }
                fragmentOffsetBytes = fragmentField & 0xFFF8;
                bool moreFragments = (fragmentField & 0x0001) != 0;
                moreFragmentsFlag = moreFragments;
                identification = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset + 4, 4));
                fragmentHeaderOffset = offset;
                int fragmentPayloadLength = totalLength - offset - 8;
                if (fragmentOffsetBytes > 65535 - fragmentPayloadLength) { error = "The IPv6 fragment offset plus payload exceeds the maximum reassembled length."; return false; }
                if (moreFragments && (totalLength - offset - 8) % 8 != 0) { error = "A non-final IPv6 fragment payload is not a multiple of 8 bytes."; return false; }
                nextHeader = packet[offset];
                offset += 8;
                if (++extensionCount > MaxIpv6Extensions) { error = "Too many IPv6 extension headers."; return false; }
                if (fragmentOffsetBytes != 0 || moreFragments) { fragmented = true; break; }
                continue;
            }
            break;
        }
        var source = new IPAddress(packet.Slice(8, 16));
        var destination = new IPAddress(packet.Slice(24, 16));
        parsed = new L3VpnPacket
        {
            AddressFamily = AddressFamily.InterNetworkV6,
            Protocol = nextHeader,
            Source = source,
            Destination = destination,
            HopLimit = packet[7],
            TotalLength = totalLength,
            HeaderLength = offset,
            IsFragmented = fragmented,
            FragmentOffset = fragmentOffsetBytes,
            MoreFragments = moreFragmentsFlag,
            Identification = identification,
            Ipv6FragmentHeaderOffset = fragmentHeaderOffset,
            IsIcmpEchoRequest = !fragmented && nextHeader == Ipv6Icmp && offset + IcmpEchoHeaderBytes <= totalLength
                && packet[offset] == 128 && packet[offset + 1] == 0,
        };
        return true;
    }

    private static bool IsIpv4Mapped(ReadOnlySpan<byte> address)
    {
        if (address.Length != 16) return false;
        for (int i = 0; i < 10; i++)
            if (address[i] != 0) return false;
        return address[10] == 0xFF && address[11] == 0xFF;
    }
}
