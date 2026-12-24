namespace TsubasaSharp.Protocol.Tests;

internal static class TestData
{
    public const long Now = 1_800_000_000;

    public static byte[] Fill(byte value, int count)
    {
        var result = new byte[count];
        Array.Fill(result, value);
        return result;
    }

    public static byte[] Hex(string value) => Convert.FromHexString(value);
    public static string HexLower(ReadOnlySpan<byte> value) => Convert.ToHexString(value).ToLowerInvariant();

    public static HandshakeTestPair Handshake(
        byte[] psk,
        byte initMin = 2, byte initMax = 2,
        byte respMin = 2, byte respMax = 2,
        ulong initCaps = 0, ulong respCaps = 0,
        byte seed = 0x30, long now = Now, long responseDeltaSeconds = 0, int responseLength = 220)
    {
        var initiator = new HandshakeInitiator(
            psk, Fill((byte)(seed + 1), 32), Fill((byte)(seed + 2), 12), now, 180,
            initMin, initMax, initCaps);
        var responder = new HandshakeResponder(psk, respMin, respMax, respCaps);
        var plan = new HandshakeResponsePlan
        {
            ServerEphemeralPrivateKey = Fill((byte)(seed + 3), 32),
            Nonce = Fill((byte)(seed + 4), 12),
            TimestampSeconds = now + responseDeltaSeconds,
            Length = responseLength,
            SessionId = 0x51000000u + seed,
        };
        var initPacket = initiator.CreateInit();
        var accepted = responder.Accept(initPacket, now, plan);
        var finished = initiator.Finish(accepted.Response ?? Array.Empty<byte>(), now);
        return new HandshakeTestPair(initiator, responder, accepted, finished, now);
    }
}

internal sealed class HandshakeTestPair : IDisposable
{
    public HandshakeTestPair(
        HandshakeInitiator initiator, HandshakeResponder responder,
        HandshakeAcceptResult accepted, HandshakeInitiatorResult finished, long now)
    {
        Initiator = initiator;
        Responder = responder;
        Accepted = accepted;
        Finished = finished;
        Now = now;
    }

    public HandshakeInitiator Initiator { get; }
    public HandshakeResponder Responder { get; }
    public HandshakeAcceptResult Accepted { get; }
    public HandshakeInitiatorResult Finished { get; }
    public long Now { get; }
    public Session? Server => Accepted.Session;
    public Session? Client => Finished.Session;

    public void Dispose()
    {
        Finished.Session?.Dispose();
        Accepted.Session?.Dispose();
    }
}
