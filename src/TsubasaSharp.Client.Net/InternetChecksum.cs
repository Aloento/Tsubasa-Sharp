using System.Buffers.Binary;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

/// <summary>RFC 1071 one's-complement checksum arithmetic (also used for the IPv4 header checksum).</summary>
public static class InternetChecksum
{
    /// <summary>Adds the 16-bit big-endian words of <paramref name="data"/> to an existing folded sum.</summary>
    public static uint Accumulate(uint sum, ReadOnlySpan<byte> data)
    {
        int i = 0;
        while (data.Length - i >= 2)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
            i += 2;
        }

        if (i < data.Length) sum += (uint)data[i] << 8;
        return Fold(sum);
    }

    /// <summary>Folds carries until the value fits in 16 bits.</summary>
    public static uint Fold(uint sum)
    {
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return sum;
    }

    /// <summary>Folds the sum and returns its one's complement (the value written into a checksum field).</summary>
    public static ushort Finish(uint sum) => (ushort)~Fold(sum);

    /// <summary>Computes the checksum of <paramref name="data"/> with any checksum field already zeroed.</summary>
    public static ushort Compute(ReadOnlySpan<byte> data) => Finish(Accumulate(0, data));

    /// <summary>True when <paramref name="data"/> (including its checksum field) sums to 0xFFFF.</summary>
    public static bool Verify(ReadOnlySpan<byte> data) => Compute(data) == 0;
}

/// <summary>Pseudo-header checksum helpers shared by UDP and TCP over IPv4 and IPv6.</summary>
public static class TransportChecksum
{
    /// <summary>Accumulates a pseudo-header followed by the transport bytes, skipping the 16-bit checksum field.</summary>
    public static uint AccumulatePseudoHeader(uint sum, AddressFamily family, IpAddress source, IpAddress destination, byte protocol, int transportLength)
    {
        if ((uint)transportLength > 0xFFFF && family == AddressFamily.InterNetwork)
            throw new ArgumentOutOfRangeException(nameof(transportLength));

        Span<byte> header = stackalloc byte[40];
        int length;
        if (family == AddressFamily.InterNetwork)
        {
            if (!source.IsIPv4 || !destination.IsIPv4) throw new ArgumentException("IPv4 pseudo-header requires IPv4 addresses.");
            source.WriteTo(header);
            destination.WriteTo(header[4..]);
            header[8] = 0;
            header[9] = protocol;
            BinaryPrimitives.WriteUInt16BigEndian(header[10..], (ushort)transportLength);
            length = 12;
        }
        else if (family == AddressFamily.InterNetworkV6)
        {
            if (!source.IsIPv6 || !destination.IsIPv6) throw new ArgumentException("IPv6 pseudo-header requires IPv6 addresses.");
            source.WriteTo(header);
            destination.WriteTo(header[16..]);
            BinaryPrimitives.WriteUInt32BigEndian(header[32..], (uint)transportLength);
            header[36] = 0;
            header[37] = 0;
            header[38] = 0;
            header[39] = protocol;
            length = 40;
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(family), "Only IPv4 and IPv6 are supported.");
        }

        return InternetChecksum.Accumulate(sum, header[..length]);
    }

    /// <summary>Accumulates a transport header and body, treating the 16-bit field at <paramref name="checksumOffset"/> as zero.</summary>
    public static uint AccumulateTransport(uint sum, ReadOnlySpan<byte> data, int checksumOffset)
    {
        if (checksumOffset < 0 || checksumOffset + 2 > data.Length) throw new ArgumentOutOfRangeException(nameof(checksumOffset));
        sum = InternetChecksum.Accumulate(sum, data[..checksumOffset]);
        return InternetChecksum.Accumulate(sum, data[(checksumOffset + 2)..]);
    }
}
