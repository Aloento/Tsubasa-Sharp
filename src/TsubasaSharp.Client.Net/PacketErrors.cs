namespace TsubasaSharp.Client.Net;

/// <summary>Typed reason a packet or transport header was rejected.</summary>
public enum PacketError : byte
{
    None = 0,
    /// <summary>Fewer bytes than the minimum header size.</summary>
    TooShort,
    /// <summary>IP version nibble is neither 4 nor 6.</summary>
    UnsupportedVersion,
    /// <summary>IPv4 IHL / IPv6 extension header length is invalid.</summary>
    InvalidHeaderLength,
    /// <summary>The packet ends inside an IP (extension) header.</summary>
    TruncatedHeader,
    /// <summary>Declared total length is smaller than the header.</summary>
    InvalidTotalLength,
    /// <summary>The packet is shorter than its declared total length.</summary>
    TruncatedPacket,
    /// <summary>The buffer is larger than the maximum IP packet size.</summary>
    PacketTooLarge,
    /// <summary>IPv4 header checksum mismatch.</summary>
    BadHeaderChecksum,
    /// <summary>Too many IPv6 extension headers in the chain.</summary>
    ExtensionChainTooLong,
    /// <summary>IPv6 payload length 0 with trailing bytes (jumbogram); not supported.</summary>
    JumboPayloadUnsupported,
    /// <summary>A transport parse was requested on a fragmented IP packet.</summary>
    Fragmented,
    /// <summary>UDP length is below 8 or differs from the IP payload length.</summary>
    InvalidUdpLength,
    /// <summary>TCP data offset is below 5 or extends past the IP payload.</summary>
    InvalidTcpHeaderLength,
    /// <summary>UDP/TCP checksum mismatch (or a zero checksum on IPv6 UDP).</summary>
    BadTransportChecksum,
}

/// <summary>Thrown by <c>Parse</c> helpers when a packet cannot be decoded.</summary>
public sealed class PacketFormatException : FormatException
{
    public PacketFormatException(PacketError error)
        : base($"Malformed packet: {error}.")
    {
        Error = error;
    }

    public PacketFormatException(PacketError error, string message)
        : base(message)
    {
        Error = error;
    }

    public PacketError Error { get; }
}
