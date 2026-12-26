using System.Buffers.Binary;

namespace TsubasaSharp.Protocol;

public enum PlacementFailure
{
    None,
    Malformed,
    OldSessionAuthenticationFailed,
    NotKeepMoved,
    NewSessionMismatch,
}

/// <summary>
/// Session replacement primitives. A client establishes a new session and then
/// declares, inside that session, a packet sealed under the old session's keys
/// whose single frame is a KEEPALIVE body naming the new session id. The server
/// uses the old session named by the packet's session id to authenticate it and
/// can then move client-facing state to the new session. A raw sealed packet is
/// only ever accepted for the exact new session id it names.
/// </summary>
public static class SessionMobility
{
    public static byte[] BuildPlacePayload(Session oldSession, uint newSessionId)
    {
        ArgumentNullException.ThrowIfNull(oldSession);
        if (newSessionId == 0) throw new ArgumentOutOfRangeException(nameof(newSessionId), "session id must be non-zero");
        if (newSessionId == oldSession.SessionId)
            throw new ArgumentException("the replacement session id must differ from the old session id", nameof(newSessionId));
        return oldSession.Send(TunnelFrameCodec.BuildKeepMoved(newSessionId), 0);
    }

    /// <summary>Reads the old session id and header from the first bytes of a sealed placement packet.</summary>
    public static bool TryReadOldSessionId(ReadOnlySpan<byte> placementPayload, out uint oldSessionId, out DataPacketHeader header)
    {
        oldSessionId = 0;
        header = default;
        if (placementPayload.Length < ProtocolConstants.DataOverhead) return false;
        oldSessionId = BinaryPrimitives.ReadUInt32BigEndian(placementPayload);
        header = DataCounter.Unpack(BinaryPrimitives.ReadUInt64BigEndian(placementPayload[4..12]));
        return oldSessionId != 0 && header.IsValidPath;
    }

    /// <summary>
    /// Authenticates placementPayload with the old session and checks that its
    /// single frame names newSessionId. The old session's replay window advances
    /// on success, so the same old packet cannot be accepted twice.
    /// </summary>
    public static bool TryVerifyPlacement(
        Session oldSession,
        ReadOnlySpan<byte> placementPayload,
        uint newSessionId,
        out PlacementFailure failure)
    {
        ArgumentNullException.ThrowIfNull(oldSession);
        failure = PlacementFailure.None;
        if (newSessionId == 0 || newSessionId == oldSession.SessionId)
        {
            failure = PlacementFailure.NewSessionMismatch;
            return false;
        }
        if (placementPayload.Length < ProtocolConstants.DataOverhead)
        {
            failure = PlacementFailure.Malformed;
            return false;
        }
        SessionOpenResult opened = oldSession.Open(placementPayload);
        if (!opened.Success || opened.Plaintext == null)
        {
            failure = PlacementFailure.OldSessionAuthenticationFailed;
            return false;
        }
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext);
        if (!parsed.Success || parsed.Frame is not { } frame ||
            frame.Type != (byte)TunnelFrameType.Keepalive || !frame.IsKeepMoved)
        {
            failure = PlacementFailure.NotKeepMoved;
            return false;
        }
        if (frame.KeepaliveSessionId != newSessionId)
        {
            failure = PlacementFailure.NewSessionMismatch;
            return false;
        }
        return true;
    }
}
