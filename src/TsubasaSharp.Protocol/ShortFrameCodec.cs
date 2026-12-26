using System.Buffers.Binary;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Builders and parser for the Cap312 short frame forms of PROTOCOL.md §5.11:
/// 0x13 short STREAM, 0x14 short DATA, 0x15 short FECDATA and 0x16 short FECREPAIR.
/// Short forms have no length field and are never padded: their payload runs to the
/// frame's end. A trailing fields trailer is still handled by <see cref="TunnelFrameCodec.TrySplitPlaintext"/>
/// before these frames are parsed. Parsed frames keep the canonical long type in
/// <see cref="TunnelFrame.Type"/> and set <see cref="TunnelFrame.IsShortForm"/>.
/// </summary>
public static class ShortFrameCodec
{
    public const int StreamHeaderSize = 2;
    public const int DataHeaderSize = 4;
    public const int FecDataHeaderSize = 4;
    public const int FecRepairHeaderSize = 5;
    public const int MaxFecK = 256;

    /// <summary>True when <paramref name="type"/> is one of the four short frame forms 0x13–0x16.</summary>
    public static bool IsShortFormType(byte type) =>
        type >= (byte)TunnelFrameType.ShortStream && type <= (byte)TunnelFrameType.ShortFecRepair;

    /// <summary>
    /// Whether the peer announced Cap312 and can therefore read any short frame form.
    /// This does not by itself enable short headers: those require both ends to negotiate bit 15.
    /// </summary>
    public static bool PeerReadsShortForms(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.PeerAnnounced(ProtocolV2.Cap312);
    }

    /// <summary>
    /// Whether a short STREAM frame may go to this peer: it must have announced Cap312 and
    /// the session must not have negotiated CapCarry (bit 5), where a token is a channel.
    /// The caller must also know that the peer has itself sent a STREAM with the token.
    /// </summary>
    public static bool PeerReadsShortStream(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PeerReadsShortForms(session) && !session.Has(ProtocolV2.CapCarry);
    }

    /// <summary>Builds a short STREAM frame (type + token low byte + payload) with optional fields trailer.</summary>
    public static byte[] BuildStream(
        uint token,
        ReadOnlySpan<byte> streamBytes,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        if (token == 0) throw new ArgumentOutOfRangeException(nameof(token), "short STREAM cannot resolve token 0");
        var body = new byte[StreamHeaderSize + streamBytes.Length];
        body[0] = (byte)TunnelFrameType.ShortStream;
        body[1] = (byte)token;
        streamBytes.CopyTo(body.AsSpan(StreamHeaderSize));
        return TunnelFrameCodec.JoinFields(body, fields, wantReport);
    }

    /// <summary>Builds a short DATA frame carrying the low 24 bits of <paramref name="sequence"/>.</summary>
    public static byte[] BuildData(
        uint sequence,
        ReadOnlySpan<byte> data,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        var body = new byte[DataHeaderSize + data.Length];
        body[0] = (byte)TunnelFrameType.ShortData;
        body[1] = (byte)(sequence >> 16);
        body[2] = (byte)(sequence >> 8);
        body[3] = (byte)sequence;
        data.CopyTo(body.AsSpan(DataHeaderSize));
        return TunnelFrameCodec.JoinFields(body, fields, wantReport);
    }

    /// <summary>Builds a short FECDATA frame (low 16 bits of generation, source index, inner frame bytes, still unpadded).</summary>
    public static byte[] BuildFecData(
        uint generation,
        byte index,
        ReadOnlySpan<byte> inner,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        var body = new byte[FecDataHeaderSize + inner.Length];
        body[0] = (byte)TunnelFrameType.ShortFecData;
        body[1] = (byte)(generation >> 8);
        body[2] = (byte)generation;
        body[3] = index;
        inner.CopyTo(body.AsSpan(FecDataHeaderSize));
        return TunnelFrameCodec.JoinFields(body, fields, wantReport);
    }

    /// <summary>
    /// Builds a short FECREPAIR frame (low 16 bits of generation, k - 1, repair ordinal, coded bytes).
    /// <paramref name="k"/> is the source-symbol count from 1 to 256; the repair ordinal is "which" from 0.
    /// </summary>
    public static byte[] BuildFecRepair(
        uint generation,
        ushort k,
        byte repairIndex,
        ReadOnlySpan<byte> coded,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        if (k == 0 || k > MaxFecK)
            throw new ArgumentOutOfRangeException(nameof(k), $"k must be from 1 to {MaxFecK}");
        var body = new byte[FecRepairHeaderSize + coded.Length];
        body[0] = (byte)TunnelFrameType.ShortFecRepair;
        body[1] = (byte)(generation >> 8);
        body[2] = (byte)generation;
        body[3] = (byte)(k - 1);
        body[4] = repairIndex;
        coded.CopyTo(body.AsSpan(FecRepairHeaderSize));
        return TunnelFrameCodec.JoinFields(body, fields, wantReport);
    }

    /// <summary>Low 32 bits of the 64-bit wrapping finalizer over generation &lt;&lt; 32 | repair ordinal (PROTOCOL.md §5.11).</summary>
    public static uint RepairSeed(uint generation, byte repairIndex)
    {
        ulong z = ((ulong)generation << 32) | repairIndex;
        unchecked
        {
            z ^= z >> 33;
            z *= 0xff51afd7ed558ccdUL;
            z ^= z >> 33;
            z *= 0xc4ceb9fe1a85ec53UL;
            z ^= z >> 33;
        }
        return (uint)z;
    }

    /// <summary>
    /// Parses one frame body (flags already cleared; fields trailer already stripped). Non-short
    /// types are delegated to <see cref="TunnelFrameCodec.TryParseFrame"/>. Short types require a
    /// context whose peer announced Cap312; otherwise <see cref="FrameParseError.ShortFormsUnavailable"/>.
    /// Never throws on malformed bytes. Short STREAM also refuses a session that negotiated CapCarry.
    /// </summary>
    public static FrameParseError TryParseFrame(
        ReadOnlySpan<byte> body,
        bool wantsReport,
        ShortFrameParseContext? context,
        out TunnelFrame? frame)
    {
        frame = null;
        if (body.Length == 0) return FrameParseError.Empty;
        byte type = (byte)(body[0] & TunnelFrameCodec.TypeBits);
        if (!IsShortFormType(type))
            return TunnelFrameCodec.TryParseFrame(body, wantsReport, out frame);
        if (context is null || !context.PeerAnnounced312)
            return FrameParseError.ShortFormsUnavailable;

        switch ((TunnelFrameType)type)
        {
            case TunnelFrameType.ShortStream:
            {
                if (context.ChannelTokens) return FrameParseError.ChannelShortStreamForbidden;
                if (body.Length < StreamHeaderSize) return FrameParseError.TooShort;
                byte last = body[1];
                uint? resolved = context.ResolveSentStreamToken?.Invoke(last);
                if (resolved is not uint token || token == 0 || (byte)token != last)
                    return FrameParseError.UnknownShortToken;
                frame = new TunnelFrame
                {
                    Type = (byte)TunnelFrameType.Stream,
                    IsKnownType = true,
                    IsShortForm = true,
                    WantsReport = wantsReport,
                    Token = token,
                    Data = body[StreamHeaderSize..].ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.ShortData:
            {
                if (body.Length < DataHeaderSize) return FrameParseError.TooShort;
                uint low24 = ((uint)body[1] << 16) | ((uint)body[2] << 8) | body[3];
                frame = new TunnelFrame
                {
                    Type = (byte)TunnelFrameType.Data,
                    IsKnownType = true,
                    IsShortForm = true,
                    WantsReport = wantsReport,
                    Seq = ShortCounterReconstruction.ReconstructSequence(context.DataSequenceAnchor, low24),
                    Data = body[DataHeaderSize..].ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.ShortFecData:
            {
                if (body.Length < FecDataHeaderSize) return FrameParseError.TooShort;
                uint low16 = ((uint)body[1] << 8) | body[2];
                uint generation = ShortCounterReconstruction.ReconstructGeneration(context.FecGenerationAnchor, low16);
                byte index = body[3];
                frame = new TunnelFrame
                {
                    Type = (byte)TunnelFrameType.FecData,
                    IsKnownType = true,
                    IsShortForm = true,
                    WantsReport = wantsReport,
                    FecGen = generation,
                    FecIdx = index,
                    FecSeed = RepairSeed(generation, index),
                    Data = body[FecDataHeaderSize..].ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.ShortFecRepair:
            {
                if (body.Length < FecRepairHeaderSize) return FrameParseError.TooShort;
                uint low16 = ((uint)body[1] << 8) | body[2];
                uint generation = ShortCounterReconstruction.ReconstructGeneration(context.FecGenerationAnchor, low16);
                ushort k = (ushort)(body[3] + 1);
                byte repairIndex = body[4];
                byte[] coded = body[FecRepairHeaderSize..].ToArray();
                frame = new TunnelFrame
                {
                    Type = (byte)TunnelFrameType.FecRepair,
                    IsKnownType = true,
                    IsShortForm = true,
                    WantsReport = wantsReport,
                    FecGen = generation,
                    FecK = k,
                    FecIdx = repairIndex,
                    FecRepairIndex = repairIndex,
                    FecE = (ushort)coded.Length,
                    FecSeed = RepairSeed(generation, repairIndex),
                    Data = coded,
                };
                return FrameParseError.None;
            }
            default:
                return FrameParseError.ShortFormsUnavailable;
        }
    }
}

/// <summary>
/// Context used to expand a short frame. <see cref="PeerAnnounced312"/> must be true whenever
/// a peer announced bit 15; <see cref="ChannelTokens"/> is set when CapCarry was negotiated.
/// Anchors are supplied by the stream layer: DATA uses the next expected sequence number
/// (highest seen + 1, wrapping in 32 bits) and FEC generations use the newest known generation.
/// </summary>
public sealed class ShortFrameParseContext
{
    public bool PeerAnnounced312 { get; init; }
    public bool ChannelTokens { get; init; }
    public uint DataSequenceAnchor { get; init; }
    public uint FecGenerationAnchor { get; init; }
    /// <summary>Resolves the low byte carried by a short STREAM to the full token this end has sent, or null.</summary>
    public Func<byte, uint?>? ResolveSentStreamToken { get; init; }

    /// <summary>Builds a context from the session's negotiated/peer capabilities and local stream-layer anchors.</summary>
    public static ShortFrameParseContext ForSession(
        Session session,
        uint dataSequenceAnchor,
        uint fecGenerationAnchor,
        ShortStreamTokenTable? sentStreamTokens = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new ShortFrameParseContext
        {
            PeerAnnounced312 = ShortFrameCodec.PeerReadsShortForms(session),
            ChannelTokens = session.Has(ProtocolV2.CapCarry),
            DataSequenceAnchor = dataSequenceAnchor,
            FecGenerationAnchor = fecGenerationAnchor,
            ResolveSentStreamToken = sentStreamTokens is null
                ? null
                : last => sentStreamTokens.TryResolve(last, out uint token) ? token : null,
        };
    }
}

/// <summary>
/// Bounded, thread-safe table of the latest STREAM tokens this end has sent (capacity 8, latest
/// first, duplicates are not moved). A short STREAM names only the last byte; lookup picks the
/// latest recorded token whose low byte matches and whose full value is non-zero. This mirrors
/// the upstream heuristic; the wire carries no other disambiguator.
/// </summary>
public sealed class ShortStreamTokenTable
{
    public const int Capacity = 8;
    private readonly object _gate = new();
    private readonly uint[] _tokens = new uint[Capacity];
    private int _count;

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    /// <summary>Records a token after sending the STREAM that carries it. Token 0 cannot be resolved; duplicates are ignored.</summary>
    public void RecordSent(uint token)
    {
        if (token == 0) throw new ArgumentOutOfRangeException(nameof(token), "token 0 cannot resolve a short STREAM");
        lock (_gate)
        {
            for (int i = 0; i < _count; i++)
            {
                if (_tokens[i] == token) return;
            }
            if (_count < Capacity) _count++;
            for (int i = _count - 1; i > 0; i--) _tokens[i] = _tokens[i - 1];
            _tokens[0] = token;
        }
    }

    /// <summary>Finds the latest recorded non-zero token whose low byte equals <paramref name="lastByte"/>.</summary>
    public bool TryResolve(byte lastByte, out uint token)
    {
        lock (_gate)
        {
            for (int i = 0; i < _count; i++)
            {
                uint candidate = _tokens[i];
                if ((byte)candidate == lastByte && candidate != 0)
                {
                    token = candidate;
                    return true;
                }
            }
        }
        token = 0;
        return false;
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_tokens);
            _count = 0;
        }
    }
}
