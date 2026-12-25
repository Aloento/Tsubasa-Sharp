using System.Buffers.Binary;

namespace TsubasaSharp.Protocol.Tests;

/// <summary>Byte-for-byte checks against vectors emitted by the upstream Go oracle.</summary>
public sealed class KatTests
{
    private static byte[] Hex(string value) => Convert.FromHexString(value);
    private static string ToHex(ReadOnlySpan<byte> value) => Convert.ToHexString(value).ToLowerInvariant();

    [Fact]
    public void SessionKeySchedule_ExistingCryptoVector_Matches()
    {
        var v = TestVectors.LoadSessionKeySchedule();
        var material = SessionKeySchedule.DeriveInitial(
            Hex(v.PskHex), Hex(v.X25519SharedSecretHex), Hex(v.EphemeralClientPublicHex),
            Hex(v.EphemeralServerPublicHex), v.Version, v.SharedCapabilities);

        Assert.Equal(v.ClientToServerKeyHex, ToHex(material.ClientToServer));
        Assert.Equal(v.ServerToClientKeyHex, ToHex(material.ServerToClient));
        if (v.ChainKeyHex is null)
            Assert.Null(material.Chain);
        else
            Assert.Equal(v.ChainKeyHex, ToHex(material.Chain!));
    }

    [Fact]
    public void Normal_GoOracleHandshakeFramesAndInitialSessionPackets_MatchByteForByte()
    {
        var v = TestVectors.LoadHandshakeKat();
        var n = v.Normal;
        var psk = Hex(v.PskHex);

        var initiator = new HandshakeInitiator(
            psk, Hex(n.InitiatorPrivateKeyHex), Hex(n.InitNonceHex), n.InitTimestamp, n.InitLength,
            n.InitOfferMin, n.InitOfferMax, n.InitiatorCaps);
        Assert.Equal(n.InitiatorPublicKeyHex, ToHex(initiator.EphemeralPublicKey));
        Assert.Equal(n.InitPacketHex, ToHex(initiator.CreateInit()));

        var responder = new HandshakeResponder(psk, n.ChosenVersion, n.ChosenVersion, n.ResponderCaps);
        var plan = new HandshakeResponsePlan
        {
            ServerEphemeralPrivateKey = Hex(n.ServerPrivateKeyHex),
            Nonce = Hex(n.ResponseNonceHex),
            TimestampSeconds = n.ResponseTimestamp,
            Length = n.ResponseLength,
            SessionId = n.SessionId,
        };
        var accepted = responder.Accept(Hex(n.InitPacketHex), n.InitTimestamp, plan);
        Assert.Equal(HandshakeError.None, accepted.Error);
        Assert.True(accepted.Succeeded);
        Assert.NotNull(accepted.Session);
        Assert.NotNull(accepted.Response);
        Assert.Equal(n.ResponsePacketHex, ToHex(accepted.Response!));
        Assert.Equal(HandshakeError.None, HandshakeCodec.TryParseResponse(accepted.Response!, psk, initiator.EphemeralPublicKey, out var parsedResponse));
        Assert.NotNull(parsedResponse);
        Assert.Equal(n.ServerPublicKeyHex, ToHex(parsedResponse!.EphemeralServerPublic));
        Assert.Equal(n.SessionId, parsedResponse.SessionId);
        Assert.Equal(new byte[] { n.ChosenVersion }, parsedResponse.VersionsField);
        Assert.Equal(n.ResponderCaps, parsedResponse.Capabilities);

        var finished = initiator.Finish(Hex(n.ResponsePacketHex), n.ResponseTimestamp);
        Assert.Equal(HandshakeError.None, finished.Error);
        Assert.True(finished.Succeeded);
        Assert.Equal(n.ChosenVersion, finished.ChosenVersion);
        Assert.NotNull(finished.Session);

        using var client = finished.Session!;
        using var server = accepted.Session!;
        Assert.Equal(n.SessionId, client.SessionId);
        Assert.Equal(n.SessionId, server.SessionId);
        Assert.Equal(n.ChosenVersion, client.Version);
        Assert.Equal(n.ChosenVersion, server.Version);
        Assert.Equal(n.SharedCaps, client.NegotiatedCapabilities);
        Assert.Equal(n.SharedCaps, server.NegotiatedCapabilities);
        Assert.Equal(n.InitiatorCaps, client.LocalCapabilities);
        Assert.Equal(n.ResponderCaps, client.PeerCapabilities);
        Assert.Equal(n.ResponderCaps, server.LocalCapabilities);
        Assert.Equal(n.InitiatorCaps, server.PeerCapabilities);
        Assert.True(client.IsInitiator);
        Assert.False(server.IsInitiator);

        // Key schedule from the same transcript and X25519 inputs.
        var shared = X25519Agreement.DeriveSharedSecret(Hex(n.InitiatorPrivateKeyHex), Hex(n.ServerPublicKeyHex));
        var material = SessionKeySchedule.DeriveInitial(
            psk, shared, Hex(n.InitiatorPublicKeyHex), Hex(n.ServerPublicKeyHex), n.ChosenVersion, n.SharedCaps);
        Assert.Equal(n.ClientToServerKeyHex, ToHex(material.ClientToServer));
        Assert.Equal(n.ServerToClientKeyHex, ToHex(material.ServerToClient));

        // Frame bytes (DATA with zero padding).
        var c2sFrame = TunnelFrameCodec.BuildData(Hex(n.C2SPayloadHex), n.C2SSeq, padTo: n.C2SPadTo);
        Assert.Equal(n.C2SFrameHex, ToHex(c2sFrame));
        var s2cFrame = TunnelFrameCodec.BuildData(Hex(n.S2CPayloadHex), n.S2CSeq, padTo: n.S2CPadTo);
        Assert.Equal(n.S2CFrameHex, ToHex(s2cFrame));

        // Initial session packets (counters 0 and 1 from the initiator).
        Assert.Equal(n.C2SPacket0Hex, ToHex(client.Send(c2sFrame)));
        Assert.Equal(n.C2SPacket1Hex, ToHex(client.Send(c2sFrame)));
        Assert.Equal(n.S2CPacket0Hex, ToHex(server.Send(s2cFrame)));

        var serverOpened0 = server.Open(Hex(n.C2SPacket0Hex));
        Assert.Equal(SessionOpenStatus.Ok, serverOpened0.Status);
        Assert.Equal(c2sFrame, serverOpened0.Plaintext);
        Assert.Equal(0UL, serverOpened0.Header.Number);
        Assert.Equal(0, serverOpened0.Header.Path);
        var serverOpened1 = server.Open(Hex(n.C2SPacket1Hex));
        Assert.Equal(SessionOpenStatus.Ok, serverOpened1.Status);
        Assert.Equal(1UL, serverOpened1.Header.Number);
        Assert.Equal(0, serverOpened1.Header.Phase);

        var clientOpened = client.Open(Hex(n.S2CPacket0Hex));
        Assert.Equal(SessionOpenStatus.Ok, clientOpened.Status);
        Assert.Equal(s2cFrame, clientOpened.Plaintext);
        Assert.Equal(0UL, clientOpened.Header.Number);

        // Independent nonce/AAD check straight from the vector keys.
        AssertPacketCrypto(n.ClientToServerKeyHex, n.C2SPacket0Hex, 0, c2sFrame);
        AssertPacketCrypto(n.ClientToServerKeyHex, n.C2SPacket1Hex, 1, c2sFrame);
        AssertPacketCrypto(n.ServerToClientKeyHex, n.S2CPacket0Hex, 0, s2cFrame);
    }

    [Fact]
    public void Refusal_GoOracleAuthenticatedRefusal_MatchesByteForByte()
    {
        var v = TestVectors.LoadHandshakeKat();
        var r = v.Refusal;
        var psk = Hex(v.PskHex);

        var initiator = new HandshakeInitiator(
            psk, Hex(r.InitiatorPrivateKeyHex), Hex(r.InitNonceHex), r.InitTimestamp, r.InitLength,
            r.InitOfferMin, r.InitOfferMax, r.InitiatorCaps);
        Assert.Equal(r.InitiatorPublicKeyHex, ToHex(initiator.EphemeralPublicKey));
        Assert.Equal(r.InitPacketHex, ToHex(initiator.CreateInit()));

        var responder = new HandshakeResponder(psk, r.ResponderMin, r.ResponderMax, r.ResponderCaps);
        var plan = new HandshakeResponsePlan
        {
            RefusalEphemeralPublic = Hex(r.RefusalEphemeralPublicHex),
            Nonce = Hex(r.ResponseNonceHex),
            TimestampSeconds = r.ResponseTimestamp,
            Length = r.ResponseLength,
        };
        var accepted = responder.Accept(Hex(r.InitPacketHex), r.InitTimestamp, plan);
        Assert.Equal(HandshakeError.NoCommonVersion, accepted.Error);
        Assert.True(accepted.IsRefusal);
        Assert.NotNull(accepted.Response);
        Assert.Equal(r.ResponsePacketHex, ToHex(accepted.Response!));
        Assert.Null(accepted.Session);
        Assert.Equal(r.InitOfferMin, accepted.PeerMinVersion);
        Assert.Equal(r.InitOfferMax, accepted.PeerMaxVersion);
        Assert.Equal(r.ResponderMin, accepted.LocalMinVersion);
        Assert.Equal(r.ResponderMax, accepted.LocalMaxVersion);

        Assert.Equal(HandshakeError.None, HandshakeCodec.TryParseResponse(accepted.Response!, psk, initiator.EphemeralPublicKey, out var message));
        Assert.NotNull(message);
        Assert.Equal(0u, message!.SessionId);
        Assert.Equal(new byte[] { r.ResponderMin, r.ResponderMax }, message.VersionsField);
        Assert.Equal(r.ResponderCaps, message.Capabilities);
        Assert.Equal(r.RefusalEphemeralPublicHex, ToHex(message.EphemeralServerPublic));

        var finished = initiator.Finish(accepted.Response!, r.ResponseTimestamp);
        Assert.False(finished.Succeeded);
        Assert.True(finished.IsRefusal);
        Assert.Equal(HandshakeError.NoCommonVersion, finished.Error);
        Assert.Null(finished.Session);
        Assert.Equal(r.ResponderMin, finished.PeerMinVersion);
        Assert.Equal(r.ResponderMax, finished.PeerMaxVersion);
        Assert.Equal(r.InitOfferMin, finished.LocalMinVersion);
        Assert.Equal(r.InitOfferMax, finished.LocalMaxVersion);
    }

    [Fact]
    public void WrongPassword_NormalAndRefusalVectors_FailAuthenticationInBothRoles()
    {
        var v = TestVectors.LoadHandshakeKat();
        var n = v.Normal;
        var r = v.Refusal;
        var wrongPsk = Hex(v.PskHex);
        wrongPsk[0] ^= 0xFF;

        var normalResponder = new HandshakeResponder(wrongPsk, 2, 2, n.ResponderCaps);
        var rejectedInit = normalResponder.Accept(Hex(n.InitPacketHex), n.InitTimestamp);
        Assert.Equal(HandshakeError.AuthFailed, rejectedInit.Error);
        Assert.Null(rejectedInit.Response);
        Assert.Null(rejectedInit.Session);
        Assert.False(rejectedInit.IsRefusal);
        Assert.Equal(0, normalResponder.ReplayCacheCount);

        var normalInitiator = new HandshakeInitiator(
            wrongPsk, Hex(n.InitiatorPrivateKeyHex), Hex(n.InitNonceHex), n.InitTimestamp, n.InitLength,
            n.InitOfferMin, n.InitOfferMax, n.InitiatorCaps);
        var rejectedResponse = normalInitiator.Finish(Hex(n.ResponsePacketHex), n.ResponseTimestamp);
        Assert.Equal(HandshakeError.AuthFailed, rejectedResponse.Error);
        Assert.False(rejectedResponse.Succeeded);
        Assert.False(rejectedResponse.IsRefusal);
        Assert.Null(rejectedResponse.Session);

        var refusalResponder = new HandshakeResponder(wrongPsk, r.ResponderMin, r.ResponderMax, r.ResponderCaps);
        var rejectedRefusal = refusalResponder.Accept(Hex(r.InitPacketHex), r.InitTimestamp);
        Assert.Equal(HandshakeError.AuthFailed, rejectedRefusal.Error);
        Assert.Null(rejectedRefusal.Response);

        var refusalInitiator = new HandshakeInitiator(
            wrongPsk, Hex(r.InitiatorPrivateKeyHex), Hex(r.InitNonceHex), r.InitTimestamp, r.InitLength,
            r.InitOfferMin, r.InitOfferMax, r.InitiatorCaps);
        var rejectedRefusalFinished = refusalInitiator.Finish(Hex(r.ResponsePacketHex), r.ResponseTimestamp);
        Assert.Equal(HandshakeError.AuthFailed, rejectedRefusalFinished.Error);
        Assert.False(rejectedRefusalFinished.IsRefusal);
        Assert.Null(rejectedRefusalFinished.Session);
    }

    private static void AssertPacketCrypto(string keyHex, string packetHex, ulong counter, byte[] expectedPlaintext)
    {
        var wire = Hex(packetHex);
        Assert.Equal(expectedPlaintext.Length + ProtocolConstants.DataOverhead, wire.Length);
        Assert.Equal(0, wire[1] & 0x80); // path id occupies at most 7 bits
        var nonce = new byte[ProtocolConstants.NonceSize];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), DataCounter.Pack(0, 0, counter));
        var ciphertext = wire.AsSpan(12, wire.Length - 28);
        var tag = wire.AsSpan(wire.Length - 16);
        using var key = new Aes256GcmKey(Hex(keyHex));
        var plaintext = new byte[ciphertext.Length];
        key.Open(nonce, ciphertext, tag, plaintext, wire.AsSpan(0, 12));
        Assert.Equal(expectedPlaintext, plaintext);
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56, 0x78 }, wire.AsSpan(0, 4).ToArray()); // session id is the packet prefix
        Assert.Equal(counter, BinaryPrimitives.ReadUInt64BigEndian(wire.AsSpan(4)));
    }
}
