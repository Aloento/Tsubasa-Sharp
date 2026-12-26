namespace TsubasaSharp.FakeTcp;

public enum FakeTcpParseError
{
    None = 0,
    PacketTooShort,
    NotIpv4,
    NotTcp,
    InvalidIpv4HeaderLength,
    InvalidTotalLength,
    InvalidTcpHeaderLength,
    BadIpv4Checksum,
    BadTcpChecksum,
    NotIpv6,
    InvalidIpv6PayloadLength,
    UnsupportedIpv6ExtensionHeader,
}

public enum FakeTcpBuildError
{
    None = 0,
    OptionsLengthNotAligned,
    PacketTooLarge,
    DestinationTooSmall,
}

public sealed class FakeTcpFormatException : Exception
{
    public FakeTcpFormatException(FakeTcpParseError error)
        : base($"invalid IPv4/TCP packet ({error})")
    {
        Error = error;
    }

    public FakeTcpParseError Error { get; }
}

