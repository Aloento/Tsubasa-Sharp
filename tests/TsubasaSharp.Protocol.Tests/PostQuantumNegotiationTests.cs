using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol.Tests;

public sealed class PostQuantumNegotiationTests
{
    private static readonly byte[] Psk = TestData.Fill(0x36, 32);
    private const ulong PqCaps = ProtocolV2.CapPq;

    private static HandshakeInitiator NewInitiator(ulong capabilities, PostQuantumPolicy policy) =>
        new(Psk, TestData.Fill(0x11, 32), TestData.Fill(0x12, 12), TestData.Now, 180,
            ProtocolV2.Version, ProtocolV2.Version, capabilities, policy);

    private static HandshakeResponsePlan Plan(byte seed = 0x40) => new()
    {
        ServerEphemeralPrivateKey = TestData.Fill(seed, 32),
        Nonce = TestData.Fill((byte)(seed + 1), 12),
        TimestampSeconds = TestData.Now,
        Length = 220,
        SessionId = 0x61000000u + seed,
    };

    [Fact]
    public void AdvertisedCapabilities_NormalizesCapPqByPolicy()
    {
        const ulong baseCaps = ProtocolV2.CapStream | ProtocolV2.CapDatagram | RelayDatagramCapabilityForTest;
        Assert.Equal(baseCaps, PostQuantumNegotiation.AdvertisedCapabilities(baseCaps | PqCaps, PostQuantumPolicy.Disabled));
        Assert.Equal(baseCaps, PostQuantumNegotiation.AdvertisedCapabilities(baseCaps, PostQuantumPolicy.Opportunistic));
        Assert.Equal(baseCaps | PqCaps, PostQuantumNegotiation.AdvertisedCapabilities(baseCaps | PqCaps, PostQuantumPolicy.Opportunistic));
        Assert.Equal(baseCaps | PqCaps, PostQuantumNegotiation.AdvertisedCapabilities(baseCaps, PostQuantumPolicy.Required));
        Assert.Equal(PqCaps, PostQuantumNegotiation.AdvertisedCapabilities(0, PostQuantumPolicy.Required));
        Assert.Equal(0UL, PostQuantumNegotiation.AdvertisedCapabilities(0, PostQuantumPolicy.Opportunistic));
        Assert.Throws<ArgumentOutOfRangeException>(() => PostQuantumNegotiation.AdvertisedCapabilities(baseCaps, (PostQuantumPolicy)99));
    }

    private const ulong RelayDatagramCapabilityForTest = 1UL << 8;

    [Fact]
    public void Disabled_NeverAdvertisesCapPqEvenWhenItIsInTheSuppliedCapabilities()
    {
        var initiator = NewInitiator(PqCaps | ProtocolV2.CapStream, PostQuantumPolicy.Disabled);
        Assert.Equal(ProtocolV2.CapStream, initiator.Capabilities);
        Assert.Equal(PostQuantumPolicy.Disabled, initiator.PostQuantumPolicy);
        byte[] init = initiator.CreateInit();
        Assert.Equal(HandshakeError.None, HandshakeCodec.TryParseInit(init, Psk, out HandshakeInitMessage? message));
        Assert.NotNull(message);
        Assert.Equal(ProtocolV2.CapStream, message!.Capabilities);

        var responder = new HandshakeResponder(Psk, ProtocolV2.Version, ProtocolV2.Version, PqCaps | ProtocolV2.CapStream, postQuantumPolicy: PostQuantumPolicy.Disabled);
        Assert.Equal(ProtocolV2.CapStream, responder.Capabilities);
        Assert.Equal(PostQuantumPolicy.Disabled, responder.PostQuantumPolicy);
        HandshakeAcceptResult accepted = responder.Accept(init, TestData.Now, new HandshakeResponsePlan
        {
            ServerEphemeralPrivateKey = TestData.Fill(0x13, 32),
            Nonce = TestData.Fill(0x14, 12),
            TimestampSeconds = TestData.Now,
            Length = 220,
            SessionId = 0x62000001u,
        });
        Assert.True(accepted.Succeeded);
        Assert.Equal(ProtocolV2.CapStream, accepted.Session!.NegotiatedCapabilities);
        Assert.False(accepted.Session.Has(PqCaps));
        Assert.False(accepted.Session.CanUpgradePostQuantum);
        HandshakeInitiatorResult finished = initiator.Finish(accepted.Response!, TestData.Now);
        Assert.True(finished.Succeeded);
        Assert.False(finished.Session!.Has(PqCaps));
        using var server = accepted.Session;
        using var client = finished.Session;
        Assert.Equal(SessionOpenStatus.Ok, server.Open(client.Send("classical"u8)).Status);
    }

    [Fact]
    public void RequiredInitiator_RejectsPeerWithoutCapPqAndCreatesNoSession()
    {
        var initiator = NewInitiator(ProtocolV2.CapStream, PostQuantumPolicy.Required);
        Assert.Equal(PqCaps | ProtocolV2.CapStream, initiator.Capabilities);
        byte[] init = initiator.CreateInit();
        var responder = new HandshakeResponder(Psk, ProtocolV2.Version, ProtocolV2.Version, ProtocolV2.CapStream, postQuantumPolicy: PostQuantumPolicy.Disabled);
        HandshakeAcceptResult accepted = responder.Accept(init, TestData.Now, Plan());
        Assert.True(accepted.Succeeded);
        Assert.Equal(ProtocolV2.CapStream, accepted.Session!.NegotiatedCapabilities);
        using var server = accepted.Session;

        HandshakeInitiatorResult finished = initiator.Finish(accepted.Response!, TestData.Now);
        Assert.Equal(HandshakeError.PostQuantumRequired, finished.Error);
        Assert.False(finished.Succeeded);
        Assert.False(finished.IsRefusal);
        Assert.Null(finished.Session);
    }

    [Fact]
    public void RequiredResponder_RejectsPeerWithoutCapPqAndSendsNoResponse()
    {
        var initiator = NewInitiator(ProtocolV2.CapStream, PostQuantumPolicy.Disabled);
        var responder = new HandshakeResponder(Psk, ProtocolV2.Version, ProtocolV2.Version, ProtocolV2.CapStream, postQuantumPolicy: PostQuantumPolicy.Required);
        Assert.Equal(PqCaps | ProtocolV2.CapStream, responder.Capabilities);
        HandshakeAcceptResult accepted = responder.Accept(initiator.CreateInit(), TestData.Now, Plan());
        Assert.Equal(HandshakeError.PostQuantumRequired, accepted.Error);
        Assert.False(accepted.Succeeded);
        Assert.False(accepted.IsRefusal);
        Assert.Null(accepted.Response);
        Assert.Null(accepted.Session);
    }

    [Fact]
    public void RequiredOnBothEnds_NegotiatesCapPqAndHandsOffAnUpgradableSession()
    {
        var initiator = NewInitiator(0, PostQuantumPolicy.Required);
        Assert.Equal(PqCaps, initiator.Capabilities);
        byte[] init = initiator.CreateInit();
        Assert.Equal(HandshakeError.None, HandshakeCodec.TryParseInit(init, Psk, out HandshakeInitMessage? message));
        Assert.Equal(PqCaps, message!.Capabilities);
        var responder = new HandshakeResponder(Psk, ProtocolV2.Version, ProtocolV2.Version, 0, postQuantumPolicy: PostQuantumPolicy.Required);
        Assert.Equal(PqCaps, responder.Capabilities);
        HandshakeAcceptResult accepted = responder.Accept(init, TestData.Now, Plan());
        Assert.True(accepted.Succeeded);
        HandshakeInitiatorResult finished = initiator.Finish(accepted.Response!, TestData.Now);
        using var server = accepted.Session!;
        using var client = finished.Session!;
        Assert.True(finished.Succeeded);
        foreach (Session session in new[] { client, server })
        {
            Assert.Equal(PqCaps, session.NegotiatedCapabilities);
            Assert.True(session.Has(PqCaps));
            Assert.True(session.CanUpgradePostQuantum);
            Assert.Equal(0, session.SendPhase);
        }
        // Application data is refused until the exchange upgrades the session.
        Assert.Throws<InvalidOperationException>(() => client.Send("too-early"u8));
        Assert.Throws<InvalidOperationException>(() => server.Send("too-early"u8));
    }

    [Fact]
    public void Opportunistic_PeerWithoutCapPqGetsAClassicalSession()
    {
        var initiator = NewInitiator(PqCaps | ProtocolV2.CapStream, PostQuantumPolicy.Opportunistic);
        var responder = new HandshakeResponder(Psk, ProtocolV2.Version, ProtocolV2.Version, ProtocolV2.CapStream, postQuantumPolicy: PostQuantumPolicy.Disabled);
        HandshakeAcceptResult accepted = responder.Accept(initiator.CreateInit(), TestData.Now, Plan());
        Assert.True(accepted.Succeeded);
        Assert.Equal(ProtocolV2.CapStream, accepted.Session!.NegotiatedCapabilities);
        HandshakeInitiatorResult finished = initiator.Finish(accepted.Response!, TestData.Now);
        Assert.True(finished.Succeeded);
        using var server = accepted.Session;
        using var client = finished.Session!;
        Assert.False(client.Has(PqCaps));
        Assert.False(client.CanUpgradePostQuantum);
        Assert.Equal(SessionOpenStatus.Ok, server.Open(client.Send("classical"u8)).Status);
        Assert.Equal(SessionOpenStatus.Ok, client.Open(server.Send("reply"u8)).Status);
    }

    [Fact]
    public void Drivers_RequireTheirHandshakeRole()
    {
        using var pair = TestData.Handshake(Psk, initCaps: PqCaps, respCaps: PqCaps);
        Assert.Throws<ArgumentException>(() => new PostQuantumInitiatorDriver(pair.Server!));
        Assert.Throws<ArgumentException>(() => new PostQuantumResponderDriver(pair.Client!));
        var initiatorDriver = new PostQuantumInitiatorDriver(pair.Client!);
        var responderDriver = new PostQuantumResponderDriver(pair.Server!);
        Assert.False(initiatorDriver.IsComplete);
        Assert.False(responderDriver.IsComplete);
        Assert.Empty(initiatorDriver.Tick());
        // Unreadable datagrams do not disturb the exchange.
        PostQuantumInboundResult ignored = initiatorDriver.HandleWireDatagram(TestData.Fill(0x5A, 128));
        Assert.Equal(PostQuantumInboundAction.Consumed, ignored.Action);
        Assert.Empty(ignored.Replies);
    }

    [Fact]
    public void Drivers_ExchangeSealedWireDatagramsAndConfirmWithPhaseOneKeys()
    {
        using var pair = TestData.Handshake(Psk, initCaps: PqCaps, respCaps: PqCaps);
        using var client = pair.Client!;
        using var server = pair.Server!;
        var initiator = new PostQuantumInitiatorDriver(client);
        var responder = new PostQuantumResponderDriver(server);

        IReadOnlyList<byte[]> keyFlight = initiator.Start();
        Assert.InRange(keyFlight.Count, 28, 32);
        var ciphertextFlight = new List<byte[]>();
        foreach (byte[] datagram in keyFlight)
        {
            PostQuantumInboundResult result = responder.HandleWireDatagram(datagram);
            Assert.False(result.IsRejected, result.Error);
            ciphertextFlight.AddRange(result.Replies);
        }
        Assert.True(responder.IsComplete);
        Assert.Equal(1, server.SendPhase);
        Assert.InRange(ciphertextFlight.Count, 26, 30);
        Assert.False(initiator.IsComplete);

        var confirmations = new List<byte[]>();
        foreach (byte[] datagram in ciphertextFlight)
        {
            PostQuantumInboundResult result = initiator.HandleWireDatagram(datagram);
            Assert.False(result.IsRejected, result.Error);
            confirmations.AddRange(result.Replies);
        }
        Assert.True(initiator.IsComplete);
        Assert.Equal(1, client.SendPhase);
        Assert.Single(confirmations);

        SessionOpenResult confirmation = server.Open(confirmations[0]);
        Assert.Equal(SessionOpenStatus.Ok, confirmation.Status);
        Assert.Equal(1, confirmation.Header.Phase);
        Assert.Equal(TunnelFrameType.None, (TunnelFrameType)confirmation.Plaintext![0]);

        // Only phase-1 application data is accepted afterwards, in both directions.
        byte[] request = client.Send("after-upgrade"u8);
        SessionOpenResult opened = server.Open(request);
        Assert.Equal(SessionOpenStatus.Ok, opened.Status);
        Assert.Equal(1, opened.Header.Phase);
        Assert.Equal("after-upgrade"u8.ToArray(), opened.Plaintext);
    }
}
