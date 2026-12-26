using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Session-gated adapter for receiving Cap312 short STREAM frames at the envelope layer.
/// A session that negotiated bit 15 may carry short STREAM alongside long frames; this
/// class remembers the tokens this end announced in its own long STREAM frames and expands
/// a received short STREAM back to its canonical frame and payload. Other short forms are
/// deliberately left to the old parser: relay streams need only the STREAM envelope form.
/// </summary>
public sealed class ShortStreamEnvelope
{
    private readonly ShortStreamTokenTable _sentTokens = new();
    private readonly ShortFrameParseContext _context;

    /// <summary>Creates an adapter for <paramref name="session"/>. Short forms stay disabled unless bit 15 was negotiated.</summary>
    public ShortStreamEnvelope(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        bool negotiated = session.Has(ProtocolV2.Cap312);
        _context = new ShortFrameParseContext
        {
            PeerAnnounced312 = negotiated,
            ChannelTokens = session.Has(ProtocolV2.CapCarry),
            ResolveSentStreamToken = ResolveSentToken,
        };
    }

    /// <summary>True when this session negotiated Cap312 and may therefore see short STREAM frames.</summary>
    public bool ShortFramesEnabled => _context.PeerAnnounced312;

    /// <summary>True when CapCarry turned STREAM tokens into channels; short STREAM is then forbidden.</summary>
    public bool ChannelTokens => _context.ChannelTokens;

    /// <summary>
    /// Remembers a token carried by a long STREAM sent on this session. Zero tokens and
    /// calls on a session without negotiated Cap312 or with CapCarry are ignored.
    /// </summary>
    public void RecordSentToken(uint token)
    {
        if (!_context.PeerAnnounced312 || _context.ChannelTokens || token == 0)
            return;
        _sentTokens.RecordSent(token);
    }

    /// <summary>Resolves a short STREAM low byte to a token this envelope recorded.</summary>
    public bool TryResolveSentToken(byte lastByte, out uint token) => _sentTokens.TryResolve(lastByte, out token);

    /// <summary>
    /// Parses decrypted plaintext. Only canonical short STREAM is expanded; every other frame,
    /// including short DATA and FEC forms, keeps the legacy unknown-frame parse behavior.
    /// </summary>
    public ParsedPlaintext Parse(ReadOnlySpan<byte> plaintext)
    {
        if (!_context.PeerAnnounced312)
            return TunnelFrameCodec.ParsePlaintext(plaintext);
        FrameParseError splitError = TunnelFrameCodec.TrySplitPlaintext(plaintext, out PlaintextSplit? split);
        if (splitError != FrameParseError.None)
            return new ParsedPlaintext { Error = splitError };
        if (split!.Type != (byte)TunnelFrameType.ShortStream)
            return TunnelFrameCodec.ParsePlaintext(plaintext);
        FrameParseError frameError = ShortFrameCodec.TryParseFrame(split.FrameBytes, split.WantsReport, _context, out TunnelFrame? frame);
        return new ParsedPlaintext { Error = frameError, Split = split, Frame = frame };
    }

    /// <summary>Extracts the stream bytes from a successfully expanded short STREAM frame.</summary>
    public static bool TryGetShortStreamPayload(ParsedPlaintext parsed, out ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        TunnelFrame? frame = parsed.Frame;
        if (parsed.Success && frame is not null && frame.IsShortForm && frame.Type == (byte)TunnelFrameType.Stream)
        {
            payload = frame.Data;
            return true;
        }
        payload = default;
        return false;
    }

    private uint? ResolveSentToken(byte lastByte) => _sentTokens.TryResolve(lastByte, out uint token) ? token : null;
}
