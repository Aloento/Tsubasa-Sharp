using System.Buffers.Binary;
using System.Net;

namespace TsubasaSharp.RelayPaths;

/// <summary>Codecs for the latest relay field values. Decoders accept the same trailing data as the latest peer.</summary>
public static class RelayWireCodec
{
    public static byte[] EncodePathReport(PathReport report)
    {
        byte[] value = new byte[RelayWireConstants.PathReportLength];
        value[0] = (byte)report.Path;
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(1, 8), report.Counter);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(9, 8), report.Packets);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(17, 8), report.Bytes);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(25, 8), report.ReceivedAtMicroseconds);
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(33, 4), report.HeldMicroseconds);
        return value;
    }

    public static bool TryReadPathReport(ReadOnlySpan<byte> value, out PathReport report)
    {
        if (value.Length < RelayWireConstants.PathReportLength)
        {
            report = default;
            return false;
        }

        report = new PathReport(
            value[0],
            BinaryPrimitives.ReadUInt64BigEndian(value.Slice(1, 8)),
            BinaryPrimitives.ReadUInt64BigEndian(value.Slice(9, 8)),
            BinaryPrimitives.ReadUInt64BigEndian(value.Slice(17, 8)),
            BinaryPrimitives.ReadUInt64BigEndian(value.Slice(25, 8)),
            BinaryPrimitives.ReadUInt32BigEndian(value.Slice(33, 4)));
        return true;
    }

    public static byte[] EncodeSeenDeclarations(IReadOnlyList<SeenDeclaration> seen)
    {
        ArgumentNullException.ThrowIfNull(seen);
        if (seen.Count * 3 > RelayWireConstants.MaxFieldValueLength)
        {
            throw new ArgumentOutOfRangeException(nameof(seen), "A seen field holds at most 85 entries.");
        }

        byte[] value = new byte[seen.Count * 3];
        for (int i = 0; i < seen.Count; i++)
        {
            value[i * 3] = seen[i].Tag;
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(i * 3 + 1, 2), seen[i].Version);
        }

        return value;
    }

    public static IReadOnlyList<SeenDeclaration> DecodeSeenDeclarations(ReadOnlySpan<byte> value)
    {
        var seen = new List<SeenDeclaration>(value.Length / 3);
        for (int offset = 0; (offset + 3) <= value.Length; offset += 3)
        {
            seen.Add(new SeenDeclaration(value[offset], BinaryPrimitives.ReadUInt16BigEndian(value.Slice(offset + 1, 2))));
        }

        return seen;
    }

    public static byte[] EncodePorts(IReadOnlyList<ushort> ports)
    {
        ArgumentNullException.ThrowIfNull(ports);
        if (ports.Count > RelayWireConstants.MaxPorts)
        {
            throw new ArgumentOutOfRangeException(nameof(ports), "At most 64 ports fit in one field.");
        }

        byte[] value = new byte[ports.Count * 2];
        for (int i = 0; i < ports.Count; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(i * 2, 2), ports[i]);
        }

        return value;
    }

    public static IReadOnlyList<ushort> DecodePorts(ReadOnlySpan<byte> value)
    {
        int count = Math.Min(value.Length / 2, RelayWireConstants.MaxPorts);
        var ports = new List<ushort>(count);
        for (int i = 0; i < count; i++)
        {
            ports.Add(BinaryPrimitives.ReadUInt16BigEndian(value.Slice(i * 2, 2)));
        }

        return ports;
    }

    public static byte[] EncodeReceivedAddresses(RelayFieldTag tag, IEnumerable<RelayAddressPrefix> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        int addressLength;
        int byteLimit;
        bool ipv4;
        if (tag == RelayFieldTag.Addresses4)
        {
            addressLength = 4;
            byteLimit = 250;
            ipv4 = true;
        }
        else if (tag == RelayFieldTag.Addresses6)
        {
            addressLength = 16;
            byteLimit = 238;
            ipv4 = false;
        }
        else
        {
            throw new ArgumentException("An address declaration must use tag 0x14 or 0x15.", nameof(tag));
        }

        var output = new List<byte>(addressLength + 1);
        foreach (RelayAddressPrefix prefix in addresses)
        {
            ArgumentNullException.ThrowIfNull(prefix);
            if (prefix.IsIPv4 != ipv4)
            {
                throw new ArgumentException("The address family does not match the declaration tag.", nameof(addresses));
            }

            if (output.Count + addressLength + 1 > byteLimit)
            {
                break;
            }

            output.AddRange(prefix.Address.GetAddressBytes());
            output.Add(prefix.PrefixBits);
        }

        return [.. output];
    }

    public static IReadOnlyList<RelayAddressPrefix> DecodeReceivedAddresses(RelayFieldTag tag, ReadOnlySpan<byte> value)
    {
        int addressLength;
        int maxBits;
        if (tag == RelayFieldTag.Addresses4)
        {
            addressLength = 4;
            maxBits = 32;
        }
        else if (tag == RelayFieldTag.Addresses6)
        {
            addressLength = 16;
            maxBits = 128;
        }
        else
        {
            throw new ArgumentException("An address declaration must use tag 0x14 or 0x15.", nameof(tag));
        }

        var addresses = new List<RelayAddressPrefix>();
        int offset = 0;
        while ((offset + addressLength + 1) <= value.Length)
        {
            byte bits = value[offset + addressLength];
            if (bits <= maxBits)
            {
                IPAddress address = new(value.Slice(offset, addressLength));
                addresses.Add(new RelayAddressPrefix(address, bits));
            }

            offset += addressLength + 1;
        }

        return addresses;
    }

    public static byte[] EncodeDeclarationValue(ushort version, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > RelayWireConstants.MaxDeclarationValueLength)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "A declaration payload cannot exceed 253 bytes.");
        }

        byte[] value = new byte[payload.Length + 2];
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(0, 2), version);
        payload.CopyTo(value.AsSpan(2));
        return value;
    }

    public static bool TryReadDeclarationValue(ReadOnlySpan<byte> value, out ushort version, out byte[] payload)
    {
        if (value.Length < 2)
        {
            version = 0;
            payload = [];
            return false;
        }

        version = BinaryPrimitives.ReadUInt16BigEndian(value[..2]);
        payload = value[2..].ToArray();
        return true;
    }

    public static byte[] EncodeEveryMicroseconds(uint intervalMicroseconds)
    {
        byte[] value = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(value, intervalMicroseconds);
        return value;
    }

    public static bool TryReadEveryMicroseconds(ReadOnlySpan<byte> value, out uint intervalMicroseconds)
    {
        if (value.Length < 4)
        {
            intervalMicroseconds = 0;
            return false;
        }

        intervalMicroseconds = BinaryPrimitives.ReadUInt32BigEndian(value[..4]);
        return true;
    }

    public static byte[] EncodeMovedKeepaliveBody(uint newSessionId)
    {
        byte[] body = new byte[6];
        body[0] = RelayWireConstants.FrameTypeKeepalive;
        body[1] = RelayWireConstants.KeepaliveMoved;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(2, 4), newSessionId);
        return body;
    }

    public static byte[] EncodeHops(IReadOnlyList<HopStatus> hops)
    {
        ArgumentNullException.ThrowIfNull(hops);
        if (hops.Count > RelayWireConstants.MaxHopsPerField)
        {
            throw new ArgumentOutOfRangeException(nameof(hops), "A hop field holds at most 19 statuses.");
        }

        byte[] value = new byte[hops.Count * RelayWireConstants.HopStatusLength];
        for (int i = 0; i < hops.Count; i++)
        {
            HopStatus hop = hops[i];
            Span<byte> destination = value.AsSpan(i * RelayWireConstants.HopStatusLength, RelayWireConstants.HopStatusLength);
            destination[0] = (byte)Math.Clamp(hop.Hop, 0, byte.MaxValue);
            int rtt = hop.RoundTrip.TotalMilliseconds <= 0 ? 0 : (int)Math.Min(Math.Truncate(hop.RoundTrip.TotalMilliseconds), ushort.MaxValue);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(1, 2), (ushort)rtt);
            double loss = double.IsNaN(hop.Loss) ? 0 : Math.Clamp(hop.Loss * 65535d + 0.5, 0, ushort.MaxValue);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(3, 2), (ushort)loss);
            double rate = double.IsNaN(hop.RateBytesPerSecond) ? 0 : Math.Clamp(hop.RateBytesPerSecond * 8d / 1000d + 0.5, 0, uint.MaxValue);
            BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(5, 4), (uint)rate);
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(9, 2), (ushort)Math.Clamp(hop.WindowLow, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(11, 2), (ushort)Math.Clamp(hop.WindowHigh, 0, ushort.MaxValue));
        }

        return value;
    }

    public static IReadOnlyList<HopStatus> DecodeHops(ReadOnlySpan<byte> value)
    {
        int count = Math.Min(value.Length / RelayWireConstants.HopStatusLength, RelayWireConstants.MaxHopsPerField);
        var hops = new List<HopStatus>(count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> source = value.Slice(i * RelayWireConstants.HopStatusLength, RelayWireConstants.HopStatusLength);
            hops.Add(new HopStatus(
                source[0],
                TimeSpan.FromMilliseconds(BinaryPrimitives.ReadUInt16BigEndian(source.Slice(1, 2))),
                BinaryPrimitives.ReadUInt16BigEndian(source.Slice(3, 2)) / 65535d,
                BinaryPrimitives.ReadUInt32BigEndian(source.Slice(5, 4)) * 125d,
                BinaryPrimitives.ReadUInt16BigEndian(source.Slice(9, 2)),
                BinaryPrimitives.ReadUInt16BigEndian(source.Slice(11, 2))));
        }

        return hops;
    }

    public static bool TryReadMovedKeepaliveBody(ReadOnlySpan<byte> body, out uint newSessionId)
    {
        if (body.Length >= 6 && body[0] == RelayWireConstants.FrameTypeKeepalive && body[1] == RelayWireConstants.KeepaliveMoved)
        {
            newSessionId = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(2, 4));
            return true;
        }

        newSessionId = 0;
        return false;
    }

    public static bool TryReadMovedKeepalivePlaintext(ReadOnlySpan<byte> plaintext, out uint newSessionId)
    {
        DecodedRelayFrame? frame = RelayFrameFieldCodec.Split(plaintext);
        if (frame is not null && TryReadMovedKeepaliveBody(frame.Body, out newSessionId))
        {
            return true;
        }

        newSessionId = 0;
        return false;
    }
}
