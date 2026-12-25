namespace TsubasaSharp.Dns;

/// <summary>DNS RR types. Numeric values are the IANA-assigned constants.</summary>
public enum DnsType : ushort
{
    A = 1,
    NS = 2,
    CNAME = 5,
    SOA = 6,
    PTR = 12,
    MX = 15,
    TXT = 16,
    AAAA = 28,
    SRV = 33,
    DNAME = 39,
    OPT = 41,
}

public enum DnsClass : ushort
{
    IN = 1,
    CH = 3,
    HS = 4,
    ANY = 255,
}

/// <summary>Low 4-bit header RCODE values; the OPT extended RCODE is exposed as <see cref="DnsMessage.FullRCode"/>.</summary>
public enum DnsRCode : ushort
{
    NoError = 0,
    FormatError = 1,
    ServerFailure = 2,
    NameError = 3,
    NotImplemented = 4,
    Refused = 5,
    YxDomain = 6,
    YxRrSet = 7,
    NxRrSet = 8,
    NotAuth = 9,
    NotZone = 10,
}

public enum DnsOpCode : byte
{
    Query = 0,
    IQuery = 1,
    Status = 2,
    Notify = 4,
    Update = 5,
}

/// <summary>Categories of malformed DNS wire input rejected by <see cref="DnsCodec"/>.</summary>
public enum DnsFormatError
{
    HeaderTooShort,
    Truncated,
    CompressionPointer,
    CompressionLoop,
    InvalidLabel,
    NameTooLong,
    TrailingData,
    MalformedRData,
    MalformedRecord,
    TooManyRecords,
    MessageTooLarge,
    InvalidName,
}

/// <summary>Thrown for malformed DNS wire data and for messages that cannot be represented on the wire.</summary>
public sealed class DnsFormatException : Exception
{
    public DnsFormatException(DnsFormatError error, string message, int? offset = null)
        : base(message + (offset is int position ? " (at offset " + position.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")" : string.Empty))
    {
        Error = error;
        Offset = offset;
    }

    public DnsFormatError Error { get; }

    /// <summary>Byte offset where the problem was detected, when known.</summary>
    public int? Offset { get; }
}
