using System.Globalization;

namespace TsubasaSharp.Look;

/// <summary>Packet classes of a QUIC first flight as seen by a passive observer.</summary>
public enum QuicPacketClass
{
    Initial = 0,
    Handshake = 1,
    ShortHeader = 2,
    ZeroPadding = 3,
    Unknown = 4,
}

/// <summary>A contiguous CRYPTO stream range carried by one QUIC packet.</summary>
/// <remarks>
/// <c>(Offset: 0, Length: 0)</c> is the upstream-compatible "whole ServerHello"
/// sentinel accepted only for an Initial packet. Captured samples always carry
/// explicit non-zero lengths.
/// </remarks>
public readonly record struct CryptoRange(int Offset, int Length)
{
    public int End => checked(Offset + Length);

    public bool IsWholeServerHelloSentinel => Offset == 0 && Length == 0;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Offset}+{Length}");
}

/// <summary>One QUIC packet of a first flight: class, byte size and Initial metadata.</summary>
public sealed record LookPacketShape(
    QuicPacketClass Class,
    int Size,
    bool Acknowledges,
    IReadOnlyList<CryptoRange> Crypto)
{
    public static LookPacketShape Of(QuicPacketClass packetClass, int size, bool acknowledges = false, params CryptoRange[] crypto) =>
        new(packetClass, size, acknowledges, crypto);

    public int CryptoBytes
    {
        get
        {
            int total = 0;
            foreach (CryptoRange range in Crypto)
                total += range.Length;
            return total;
        }
    }
}

/// <summary>One UDP datagram of a first flight and how long after the flight start it arrived.</summary>
public sealed record LookDatagramShape(
    int Size,
    IReadOnlyList<LookPacketShape> Packets,
    double AfterMs = 0);

/// <summary>An ordered first flight: datagram sizes, packet classes and observed times.</summary>
public sealed record LookFirstFlightShape(IReadOnlyList<LookDatagramShape> Datagrams)
{
    public int TotalBytes
    {
        get
        {
            int total = 0;
            foreach (LookDatagramShape datagram in Datagrams)
                total += datagram.Size;
            return total;
        }
    }

    public int DatagramCount => Datagrams.Count;

    public int PacketCount
    {
        get
        {
            int total = 0;
            foreach (LookDatagramShape datagram in Datagrams)
                total += datagram.Packets.Count;
            return total;
        }
    }

    public override string ToString() =>
        "[" + string.Join(",", Datagrams.Select(d => d.Size.ToString(CultureInfo.InvariantCulture))) + "]";
}

/// <summary>Site calibration result: site identity, valid samples and observation time.</summary>
public sealed record LookCalibration(
    string SiteHost,
    int SitePort,
    string Sni,
    IReadOnlyList<LookFirstFlightShape> Samples,
    DateTimeOffset ObservedAt)
{
    /// <summary>Free-form provenance ("udp-probe", "local-udp-mock", "synthetic-template", "capture").</summary>
    public string Source { get; init; } = "unknown";
}

/// <summary>Fixed bounds shared with the ADR and the upstream look code.</summary>
public static class LookShapeLimits
{
    public const int MaxDatagrams = 16;
    public const int MaxProbeDatagrams = 24;
    public const int MaxDatagramBytes = 65535;
    public const int MinClientDatagramSize = 1200;
    public const int DefaultLookPort = 443;
    public const int MaxCryptoStreamBytes = 64 << 10;
    public const int TagLength = 16;
}

/// <summary>Why a shape or a flight plan was rejected.</summary>
public enum LookRejectReason
{
    None = 0,
    EmptyFlight,
    TooManyDatagrams,
    InvalidDatagramSize,
    InvalidTiming,
    EmptyDatagram,
    InvalidPacketSize,
    PacketSizesDoNotMatch,
    UnknownPacketClass,
    InvalidCryptoRange,
    UnexpectedMetadata,
    MissingServerHelloCrypto,
    MissingHandshake,
    HelloCryptoNotContiguous,
    HelloCryptoPastEnd,
    HelloCryptoIncomplete,
    InitialCapacityInsufficient,
    HandshakeTooSmall,
    NoHandshakeCarrier,
}

/// <summary>Outcome of validating the outer shape.</summary>
public readonly record struct LookShapeValidationResult(bool IsValid, LookRejectReason Reason, string? Message)
{
    public static LookShapeValidationResult Ok { get; } = new(true, LookRejectReason.None, null);
}

/// <summary>Structural checks for shapes loaded from JSON or produced by a probe.</summary>
public static class LookShapeValidator
{
    /// <summary>Checks sizes, count bounds, packet classes and Initial-only metadata.</summary>
    public static LookShapeValidationResult Validate(LookFirstFlightShape? shape)
    {
        if (shape?.Datagrams is null || shape.Datagrams.Count == 0)
            return Fail(LookRejectReason.EmptyFlight, "a flight must contain at least one datagram");
        if (shape.Datagrams.Count > LookShapeLimits.MaxDatagrams)
            return Fail(LookRejectReason.TooManyDatagrams, $"a flight may contain at most {LookShapeLimits.MaxDatagrams} datagrams, got {shape.Datagrams.Count}");

        for (int i = 0; i < shape.Datagrams.Count; i++)
        {
            LookDatagramShape? datagram = shape.Datagrams[i];
            if (datagram is null)
                return Fail(LookRejectReason.EmptyDatagram, $"datagram {i} is null");
            if (datagram.Size <= 0 || datagram.Size > LookShapeLimits.MaxDatagramBytes)
                return Fail(LookRejectReason.InvalidDatagramSize, $"datagram {i} has invalid size {datagram.Size}");
            if (double.IsNaN(datagram.AfterMs) || double.IsInfinity(datagram.AfterMs) || datagram.AfterMs < 0)
                return Fail(LookRejectReason.InvalidTiming, $"datagram {i} has invalid afterMs {datagram.AfterMs}");
            if (datagram.Packets is null || datagram.Packets.Count == 0)
                return Fail(LookRejectReason.EmptyDatagram, $"datagram {i} has no packets");

            long sum = 0;
            for (int j = 0; j < datagram.Packets.Count; j++)
            {
                LookPacketShape? packet = datagram.Packets[j];
                if (packet is null)
                    return Fail(LookRejectReason.InvalidPacketSize, $"datagram {i} packet {j} is null");
                if (packet.Size <= 0 || packet.Size > datagram.Size)
                    return Fail(LookRejectReason.InvalidPacketSize, $"datagram {i} packet {j} has invalid size {packet.Size}");
                sum += packet.Size;

                if (!Enum.IsDefined(packet.Class) || packet.Class == QuicPacketClass.Unknown)
                    return Fail(LookRejectReason.UnknownPacketClass, $"datagram {i} packet {j} has unsupported class {packet.Class}");
                if (packet.Crypto is null)
                    return Fail(LookRejectReason.InvalidCryptoRange, $"datagram {i} packet {j} has no crypto list");
                if (packet.Class != QuicPacketClass.Initial)
                {
                    if (packet.Acknowledges || packet.Crypto.Count != 0)
                        return Fail(LookRejectReason.UnexpectedMetadata, $"datagram {i} packet {j} ({packet.Class}) must not carry Initial ACK/CRYPTO metadata");
                    continue;
                }

                foreach (CryptoRange range in packet.Crypto)
                {
                    if (range.Offset < 0 || range.Length < 0 || range.End > LookShapeLimits.MaxCryptoStreamBytes)
                        return Fail(LookRejectReason.InvalidCryptoRange, $"datagram {i} packet {j} has invalid crypto range {range}");
                    if (range.Length == 0 && !range.IsWholeServerHelloSentinel)
                        return Fail(LookRejectReason.InvalidCryptoRange, $"datagram {i} packet {j} has zero-length crypto range {range} that is not the whole-hello sentinel");
                }
            }

            if (sum != datagram.Size)
                return Fail(LookRejectReason.PacketSizesDoNotMatch, $"datagram {i}: packets sum to {sum} bytes, datagram is {datagram.Size} bytes");
        }

        return LookShapeValidationResult.Ok;
    }

    /// <summary>Checks structure plus the sample requirements: ServerHello CRYPTO and a Handshake packet.</summary>
    public static LookShapeValidationResult ValidateSample(LookFirstFlightShape? shape)
    {
        LookShapeValidationResult result = Validate(shape);
        if (!result.IsValid)
            return result;

        bool hello = false, handshake = false;
        foreach (LookDatagramShape datagram in shape!.Datagrams)
        {
            foreach (LookPacketShape packet in datagram.Packets)
            {
                if (packet.Class == QuicPacketClass.Initial && packet.Crypto.Count > 0)
                    hello = true;
                else if (packet.Class == QuicPacketClass.Handshake)
                    handshake = true;
            }
        }

        if (!hello)
            return Fail(LookRejectReason.MissingServerHelloCrypto, "the sample has no Initial packet carrying ServerHello CRYPTO");
        if (!handshake)
            return Fail(LookRejectReason.MissingHandshake, "the sample has no Handshake packet to carry the encrypted reply");
        return LookShapeValidationResult.Ok;
    }

    private static LookShapeValidationResult Fail(LookRejectReason reason, string message) => new(false, reason, message);
}

/// <summary>Thrown when a calibration or a sample set cannot be accepted.</summary>
public sealed class LookCalibrationException : Exception
{
    public LookCalibrationException(string message) : base(message) { }
    public LookCalibrationException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Stable error codes from ADR D4 (config/CLI wiring is a later slice).</summary>
public static class LookErrorCodes
{
    public const string SiteRequired = "E_LOOK_SITE_REQUIRED";
    public const string SiteUnsuitable = "E_LOOK_SITE_UNSUITABLE";
    public const string CalibrationFailed = "E_LOOK_CALIBRATION_FAILED";
    public const string ExplicitFallbackRequired = "E_LOOK_EXPLICIT_FALLBACK_REQUIRED";
}

/// <summary>Configuration rejection carrying one of the stable look error codes.</summary>
public sealed class LookConfigurationException : Exception
{
    public LookConfigurationException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
