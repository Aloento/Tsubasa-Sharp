using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.FakeTcp;

/// <summary>Why a TLS-look hybrid handshake was ignored, refused or failed.</summary>
public enum TlsLookHandshakeError
{
    None,
    NotOurs,
    ShortPacket,
    AuthFailed,
    StaleTimestamp,
    Malformed,
    Replay,
    NoCommonVersion,
    RefusedKey,
    InvalidState,
    CryptoFailed,
}

/// <summary>The outcome of offering one server segment to a <see cref="TlsLookClientHandshake"/>.</summary>
public enum TlsLookClientVerdict { Ignored, Completed, Failed }

/// <summary>The outcome of a complete ClientHello offered to a <see cref="TlsLookServer"/>.</summary>
public enum TlsLookServerVerdict { Ignored, Answered, Refused }

/// <summary>The outcome of offering one segment to a <see cref="TlsLookSegmentAcceptor"/>.</summary>
public enum TlsLookSegmentVerdict { Wait, Answered, Repeat, Refused }

/// <summary>A further path of an existing session opened by a hybrid handshake.</summary>
public sealed record TlsLookPathJoin(uint SessionId, byte Path, bool Back = false);

/// <summary>Client-side parameters for the TLS 1.3 shaped hybrid handshake.</summary>
public sealed record TlsLookClientOptions
{
    /// <summary>PQ, base stream and the Cap312 short-header protocol, without unimplemented upstream bits.</summary>
    public const ulong DefaultCapabilities =
        ProtocolV2.UpstreamImplementedCapabilities | ProtocolV2.Cap312;

    /// <summary>Capability bits written into the authenticated hybrid-init field.</summary>
    public ulong Capabilities { get; init; } = DefaultCapabilities;
    public byte MinVersion { get; init; } = ProtocolV2.Version;
    public byte MaxVersion { get; init; } = ProtocolV2.Version;
    /// <summary>Open a further path instead of creating a session.</summary>
    public TlsLookPathJoin? Path { get; init; }
    /// <summary>Length of a synthetic offered ticket; null omits pre_shared_key and asks for a first visit answer.</summary>
    public int? TicketLength { get; init; } = 6;
    /// <summary>Total ECH payload length, including the 12-byte nonce. Upstream accepts 144, 176, 208 or 240.</summary>
    public int EchPayloadLength { get; init; } = 176;
    public TimeProvider? TimeProvider { get; init; }
}

/// <summary>Server-side parameters for the TLS 1.3 shaped hybrid handshake.</summary>
public sealed record TlsLookServerOptions
{
    /// <summary>The pre-shared keys tried by index; entries must each be 32 bytes.</summary>
    public required IReadOnlyList<byte[]> PreSharedKeys { get; init; }
    public ulong Capabilities { get; init; } = TlsLookClientOptions.DefaultCapabilities;
    public byte MinVersion { get; init; } = ProtocolV2.Version;
    public byte MaxVersion { get; init; } = ProtocolV2.Version;
    /// <summary>Returns true for a key index whose valid handshakes receive no answer.</summary>
    public Func<int, bool>? RefuseKey { get; init; }
    /// <summary>For a returning path, says whether the named session exists. Null treats it as present.</summary>
    public Func<uint, bool>? Here { get; init; }
    public TimeProvider? TimeProvider { get; init; }
}

/// <summary>Cipher suite and application-data record sizes for a named site answer shape.</summary>
public sealed record TlsLookFlight(ushort Suite, IReadOnlyList<int> Records);

/// <summary>Result of processing one complete server segment.</summary>
public readonly record struct TlsLookClientResult(
    TlsLookClientVerdict Verdict,
    Session? Session,
    TlsLookHandshakeError Error);

/// <summary>Answer produced for an accepted ClientHello, including a version refusal answer.</summary>
public sealed class TlsLookServerAnswer
{
    internal TlsLookServerAnswer(
        IReadOnlyList<byte[]> segments,
        Session? session,
        int keyIndex,
        TlsLookPathJoin? path,
        string serverName,
        TlsLookHandshakeError error)
    {
        Segments = segments;
        Session = session;
        KeyIndex = keyIndex;
        Path = path;
        ServerName = serverName;
        Error = error;
    }

    public IReadOnlyList<byte[]> Segments { get; }
    /// <summary>Null for a version refusal answer. For a path handshake the returned session is not to be adopted.</summary>
    public Session? Session { get; }
    public int KeyIndex { get; }
    public TlsLookPathJoin? Path { get; }
    public string ServerName { get; }
    public TlsLookHandshakeError Error { get; }
}

/// <summary>Result of a complete ClientHello offered to a <see cref="TlsLookServer"/>.</summary>
public readonly record struct TlsLookServerResult(
    TlsLookServerVerdict Verdict,
    TlsLookServerAnswer? Answer,
    TlsLookHandshakeError Error,
    int KeyIndex);

/// <summary>Result of a segment offered to a <see cref="TlsLookSegmentAcceptor"/>.</summary>
public readonly record struct TlsLookSegmentOffer(
    TlsLookSegmentVerdict Verdict,
    IReadOnlyList<byte[]> Out,
    Session? Session,
    int KeyIndex,
    TlsLookPathJoin? Path,
    string Name,
    TlsLookHandshakeError Error);
