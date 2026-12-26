using System.Text.Json;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol.Tests;

/// <summary>
/// Replays the deterministic exchange recorded in Vectors/pq-exchange-kat.json. The KEM header
/// layout was observed in the pinned upstream frame builder; the sealed datagrams in the
/// vector are a snapshot produced by this implementation, not an upstream-emitted transcript.
/// </summary>
public sealed class PostQuantumExchangeVectorTests
{
    private sealed class ExchangeKat
    {
        public int Schema { get; set; }
        public uint SessionId { get; set; }
        public ulong NegotiatedCapabilities { get; set; }
        public string InitiatorKeySeedHex { get; set; } = "";
        public string EncapsulationKeyHex { get; set; } = "";
        public string CiphertextHex { get; set; } = "";
        public string SharedSecretHex { get; set; } = "";
        public string ClientToServerKeyHex { get; set; } = "";
        public string ServerToClientKeyHex { get; set; } = "";
        public string ChainKeyHex { get; set; } = "";
        public string[] KeyFlight { get; set; } = [];
        public string[] CiphertextFlight { get; set; } = [];
        public string[] Confirmations { get; set; } = [];
        public string ConfirmationPlaintextHex { get; set; } = "";
        public int ConfirmationPhase { get; set; }
    }

    private static byte[] Hex(string value) => Convert.FromHexString(value);
    private static int Minimum(int min, int max) => min;

    [Fact]
    public void DeterministicExchange_MatchesRecordedWireSnapshot()
    {
        ExchangeKat kat = JsonSerializer.Deserialize<ExchangeKat>(
            TestVectors.Read("pq-exchange-kat.json"),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("pq-exchange-kat.json is missing");
        Assert.Equal(1, kat.Schema);
        Assert.Equal(25UL, kat.NegotiatedCapabilities);

        byte[] seed = Hex(kat.InitiatorKeySeedHex);
        byte[] ek = Hex(kat.EncapsulationKeyHex);
        byte[] ct = Hex(kat.CiphertextHex);
        byte[] shared = Hex(kat.SharedSecretHex);
        MlKem768KeyPair keyPair = MlKem768.DeriveKeyPair(seed);
        Assert.Equal(ek, keyPair.EncapsulationKey);

        using var client = Session.CreateFromKeys(kat.SessionId, true, ProtocolV2.Version, kat.NegotiatedCapabilities,
            kat.NegotiatedCapabilities, Hex(kat.ClientToServerKeyHex), Hex(kat.ServerToClientKeyHex), Hex(kat.ChainKeyHex));
        using var server = Session.CreateFromKeys(kat.SessionId, false, ProtocolV2.Version, kat.NegotiatedCapabilities,
            kat.NegotiatedCapabilities, Hex(kat.ClientToServerKeyHex), Hex(kat.ServerToClientKeyHex), Hex(kat.ChainKeyHex));
        var initiator = new PostQuantumExchange(client, Minimum, seed);
        var responder = new PostQuantumExchange(server, Minimum, encapsulate: blob =>
        {
            Assert.Equal(ek, blob);
            return new MlKemEncapsulationResult(ct, shared);
        });

        byte[][] keyFlight = initiator.StartInitiator().ToArray();
        Assert.Equal(kat.KeyFlight.Length, keyFlight.Length);
        for (int i = 0; i < keyFlight.Length; i++) Assert.Equal(kat.KeyFlight[i], Convert.ToHexStringLower(keyFlight[i]));
        var ciphertextFlight = new List<byte[]>();
        for (int i = 0; i < keyFlight.Length; i++)
        {
            byte[] datagram = keyFlight[i];
            SessionOpenResult opened = server.Open(datagram);
            Assert.Equal(SessionOpenStatus.Ok, opened.Status);
            Assert.Equal(0, opened.Header.Phase);
            ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext!);
            Assert.Equal(FrameParseError.None, parsed.Error);
            Assert.Equal((byte)TunnelFrameType.Kem, parsed.Frame!.Type);
            if (i == 0) Assert.Equal(100, parsed.Split!.FrameBytes.Length);
            PostQuantumInboundResult handled = responder.Handle(opened.Plaintext!, opened.Header.Phase);
            Assert.False(handled.IsRejected, handled.Error);
            ciphertextFlight.AddRange(handled.Replies);
        }
        Assert.True(responder.IsComplete);
        Assert.Equal(kat.CiphertextFlight.Length, ciphertextFlight.Count);
        for (int i = 0; i < ciphertextFlight.Count; i++) Assert.Equal(kat.CiphertextFlight[i], Convert.ToHexStringLower(ciphertextFlight[i]));

        var confirmations = new List<byte[]>();
        foreach (byte[] datagram in ciphertextFlight)
        {
            SessionOpenResult opened = client.Open(datagram);
            Assert.Equal(SessionOpenStatus.Ok, opened.Status);
            Assert.Equal(0, opened.Header.Phase);
            PostQuantumInboundResult handled = initiator.Handle(opened.Plaintext!, opened.Header.Phase);
            Assert.False(handled.IsRejected, handled.Error);
            confirmations.AddRange(handled.Replies);
        }
        Assert.True(initiator.IsComplete);
        Assert.Equal(kat.Confirmations.Length, confirmations.Count);
        for (int i = 0; i < confirmations.Count; i++) Assert.Equal(kat.Confirmations[i], Convert.ToHexStringLower(confirmations[i]));

        SessionOpenResult confirmation = Open(server, confirmations[0]);
        Assert.Equal(SessionOpenStatus.Ok, confirmation.Status);
        Assert.Equal(kat.ConfirmationPhase, confirmation.Header.Phase);
        Assert.Equal(kat.ConfirmationPlaintextHex, Convert.ToHexStringLower(confirmation.Plaintext!));
        Assert.Equal(1, client.SendPhase);
        Assert.Equal(1, server.SendPhase);
        Assert.False(client.CanUpgradePostQuantum);
        Assert.False(server.CanUpgradePostQuantum);

        // The recorded confirmation moves the responder into phase 1: only phase-1 data opens now.
        SessionOpenResult application = Open(server, client.Send("post-quantum-application-data"u8));
        Assert.Equal(SessionOpenStatus.Ok, application.Status);
        Assert.Equal(1, application.Header.Phase);
        Assert.Equal("post-quantum-application-data"u8.ToArray(), application.Plaintext);
    }

    private static SessionOpenResult Open(Session session, byte[] datagram) => session.Open(datagram);
}
