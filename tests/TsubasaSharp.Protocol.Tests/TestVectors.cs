using System.Text.Json;

namespace TsubasaSharp.Protocol.Tests;

/// <summary>Typed readers for vectors in Vectors/ (copied next to the test assembly).</summary>
internal static class TestVectors
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public static string Read(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Vectors", name);
        return File.ReadAllText(path);
    }

    public static HandshakeKatVectors LoadHandshakeKat() =>
        JsonSerializer.Deserialize<HandshakeKatVectors>(Read("handshake-kat.json"), Options)
        ?? throw new InvalidOperationException("handshake-kat.json is missing or empty");

    public static SessionKeyScheduleVector LoadSessionKeySchedule() =>
        JsonSerializer.Deserialize<SessionKeyScheduleVector>(Read("session-key-schedule.json"), Options)
        ?? throw new InvalidOperationException("session-key-schedule.json is missing or empty");
}

internal sealed class HandshakeKatVectors
{
    public int Schema { get; set; }
    public string PskHex { get; set; } = "";
    public HandshakeNormalKat Normal { get; set; } = new();
    public HandshakeRefusalKat Refusal { get; set; } = new();
}

internal sealed class HandshakeNormalKat
{
    public string InitiatorPrivateKeyHex { get; set; } = "";
    public string InitiatorPublicKeyHex { get; set; } = "";
    public string InitNonceHex { get; set; } = "";
    public long InitTimestamp { get; set; }
    public int InitLength { get; set; }
    public byte InitOfferMin { get; set; }
    public byte InitOfferMax { get; set; }
    public ulong InitiatorCaps { get; set; }
    public ulong ResponderCaps { get; set; }
    public string InitPacketHex { get; set; } = "";
    public string ServerPrivateKeyHex { get; set; } = "";
    public string ServerPublicKeyHex { get; set; } = "";
    public string ResponseNonceHex { get; set; } = "";
    public long ResponseTimestamp { get; set; }
    public int ResponseLength { get; set; }
    public uint SessionId { get; set; }
    public byte ChosenVersion { get; set; }
    public ulong SharedCaps { get; set; }
    public string ResponsePacketHex { get; set; } = "";
    public string ClientToServerKeyHex { get; set; } = "";
    public string ServerToClientKeyHex { get; set; } = "";
    public string C2SPayloadHex { get; set; } = "";
    public uint C2SSeq { get; set; }
    public int C2SPadTo { get; set; }
    public string C2SFrameHex { get; set; } = "";
    public string C2SPacket0Hex { get; set; } = "";
    public string C2SPacket1Hex { get; set; } = "";
    public string S2CPayloadHex { get; set; } = "";
    public uint S2CSeq { get; set; }
    public int S2CPadTo { get; set; }
    public string S2CFrameHex { get; set; } = "";
    public string S2CPacket0Hex { get; set; } = "";
}

internal sealed class HandshakeRefusalKat
{
    public string InitiatorPrivateKeyHex { get; set; } = "";
    public string InitiatorPublicKeyHex { get; set; } = "";
    public string InitNonceHex { get; set; } = "";
    public long InitTimestamp { get; set; }
    public int InitLength { get; set; }
    public byte InitOfferMin { get; set; }
    public byte InitOfferMax { get; set; }
    public ulong InitiatorCaps { get; set; }
    public string InitPacketHex { get; set; } = "";
    public byte ResponderMin { get; set; }
    public byte ResponderMax { get; set; }
    public ulong ResponderCaps { get; set; }
    public string RefusalEphemeralPublicHex { get; set; } = "";
    public string ResponseNonceHex { get; set; } = "";
    public long ResponseTimestamp { get; set; }
    public int ResponseLength { get; set; }
    public string ResponsePacketHex { get; set; } = "";
}

internal sealed class SessionKeyScheduleVector
{
    public string PskHex { get; set; } = "";
    public string X25519SharedSecretHex { get; set; } = "";
    public string EphemeralClientPublicHex { get; set; } = "";
    public string EphemeralServerPublicHex { get; set; } = "";
    public byte Version { get; set; }
    public ulong SharedCapabilities { get; set; }
    public string ClientToServerKeyHex { get; set; } = "";
    public string ServerToClientKeyHex { get; set; } = "";
    public string? ChainKeyHex { get; set; }
}
