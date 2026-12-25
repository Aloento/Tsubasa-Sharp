using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol.Tests;

public sealed class PostQuantumExchangeTests
{
    private static readonly byte[] Psk = TestData.Fill(0x21, 32);
    private const ulong PqCaps = ProtocolV2.CapPq;

    private static int ZeroRandom(int min, int max) => min;

    private static Func<int, int, int> SequenceRandom(int seed = 0x1234)
    {
        int state = seed;
        return (min, max) =>
        {
            state = unchecked(state * 1664525 + 1013904223);
            int span = max - min;
            return min + (int)((uint)state % (uint)span);
        };
    }

    private static PostQuantumExchange[] CreateExchangePair(Session client, Session server, Func<int, int, int>? random = null)
    {
        random ??= ZeroRandom;
        return [new PostQuantumExchange(client, random), new PostQuantumExchange(server, random)];
    }

    private static List<PostQuantumInboundResult> Feed(
        IEnumerable<byte[]> wires, Session receiver, PostQuantumExchange exchange, List<byte[]>? replies = null)
    {
        var results = new List<PostQuantumInboundResult>();
        foreach (var wire in wires)
        {
            var opened = receiver.Open(wire);
            Assert.True(opened.Success, $"wire did not open: {opened.Status}");
            var result = exchange.Handle(opened.Plaintext!, opened.Header.Phase);
            results.Add(result);
            if (replies != null) replies.AddRange(result.Replies);
        }
        return results;
    }

    [Fact]
    public void RoundTrip_ZeroRandom_CompletesAndConfirmsWithPhaseOneKeys()
    {
        using var pair = TestData.Handshake(Psk, initCaps: PqCaps, respCaps: PqCaps);
        var client = pair.Client!;
        var server = pair.Server!;
        Assert.True(client.Has(ProtocolV2.CapPq));
        Assert.True(client.CanUpgradePostQuantum);
        Assert.True(server.CanUpgradePostQuantum);
        var exchanges = CreateExchangePair(client, server);
        var clientExchange = exchanges[0];
        var serverExchange = exchanges[1];

        Assert.Throws<InvalidOperationException>(() => client.Send(new byte[] { 1 }));
        Assert.Throws<InvalidOperationException>(() => server.Send(new byte[] { 1 }));
        Assert.Throws<InvalidOperationException>(() => serverExchange.StartInitiator());

        var firstFlight = clientExchange.StartInitiator();
        Assert.Equal(PostQuantumExchange.MaxKeyFlight - 4, firstFlight.Count);
        Assert.Equal(28, firstFlight.Count);
        Assert.Equal(0, clientExchange.AskCount);
        Assert.Throws<InvalidOperationException>(() => clientExchange.StartInitiator());

        var serverReplies = new List<byte[]>();
        Feed(firstFlight, server, serverExchange, serverReplies);
        Assert.True(serverExchange.IsComplete);
        Assert.False(server.IsInitiator);
        Assert.Equal(1, server.SendPhase);
        Assert.Equal(PostQuantumExchange.MaxCiphertextFlight - 4, serverReplies.Count);
        Assert.Equal(26, serverReplies.Count);

        var confirmations = new List<byte[]>();
        Feed(serverReplies, client, clientExchange, confirmations);
        Assert.True(clientExchange.IsComplete);
        Assert.Equal(1, client.SendPhase);
        Assert.Single(confirmations);
        Assert.Equal(0, clientExchange.AskCount);

        var confirm = Feed(confirmations, server, serverExchange);
        Assert.Equal(PostQuantumInboundAction.Data, confirm[0].Action);
        Assert.True(serverExchange.IsConfirmed);
        Assert.False(clientExchange.IsConfirmed);

        // The first frame under phase-1 keys confirms the exchange at the initiator.
        var data = TunnelFrameCodec.BuildData(new byte[] { 9, 8, 7 }, 5);
        var serverToClient = server.Send(data);
        var opened = client.Open(serverToClient);
        Assert.True(opened.Success);
        var dataResult = clientExchange.Handle(opened.Plaintext!, opened.Header.Phase);
        Assert.Equal(PostQuantumInboundAction.Data, dataResult.Action);
        Assert.True(clientExchange.IsConfirmed);
        Assert.Equal(data, opened.Plaintext);
        Assert.Empty(dataResult.Replies);
    }

    [Fact]
    public void FirstFlight_UsesWholeRangeAndRepairsRebuildKeyAndCiphertext()
    {
        using var pair = TestData.Handshake(Psk, initCaps: PqCaps, respCaps: PqCaps);
        var client = pair.Client!;
        var server = pair.Server!;
        var exchanges = CreateExchangePair(client, server, SequenceRandom(77));
        var clientExchange = exchanges[0];
        var serverExchange = exchanges[1];

        var firstFlight = clientExchange.StartInitiator();
        Assert.InRange(firstFlight.Count, 28, 32);
        Assert.Equal(32, PostQuantumExchange.MaxKeyFlight);
        Assert.All(firstFlight, wire =>
        {
            int plaintextLength = wire.Length - ProtocolV2.DataOverhead;
            Assert.InRange(plaintextLength, PostQuantumExchange.MinPlaintextLength, PostQuantumExchange.MaxPlaintextLength);
        });

        // The sources are the first 14 frames; the next 14 are repairs. Deliver
        // repairs only: any 14 symbols of the flight must rebuild the key.
        var onlyRepairs = firstFlight.Skip(PostQuantumExchange.KeySymbolCount).ToList();
        var serverReplies = new List<byte[]>();
        Feed(onlyRepairs, server, serverExchange, serverReplies);
        Assert.True(serverExchange.IsComplete);
        Assert.True(serverReplies.Count >= 26 && serverReplies.Count <= 30);

        // Same for the ciphertext: its flight's repairs alone must rebuild it.
        var ctRepairs = serverReplies.Skip(PostQuantumExchange.CiphertextSymbolCount).ToList();
        var confirmations = new List<byte[]>();
        Feed(ctRepairs, client, clientExchange, confirmations);
        Assert.True(clientExchange.IsComplete);
        Assert.Single(confirmations);
    }

    [Fact]
    public void Tick_ResendsKeySymbolsAndHaveFramesDriveMissingCiphertext()
    {
        using var pair = TestData.Handshake(Psk, initCaps: PqCaps, respCaps: PqCaps);
        var client = pair.Client!;
        var server = pair.Server!;
        var exchanges = CreateExchangePair(client, server, ZeroRandom);
        var clientExchange = exchanges[0];
        var serverExchange = exchanges[1];

        var firstFlight = clientExchange.StartInitiator();
        Assert.Equal(28, firstFlight.Count);
        // Five sources reach the responder; no ciphertext symbols reach the initiator.
        Feed(firstFlight.Take(5), server, serverExchange);
        Assert.False(serverExchange.IsComplete);

        var tick1 = clientExchange.Tick();
        Assert.Equal(8, tick1.Count); // 7 key symbols and one Have
        Assert.Equal(1, clientExchange.AskCount);
        Feed(tick1, server, serverExchange);
        Assert.False(serverExchange.IsComplete);

        var serverReplies = new List<byte[]>();
        Feed(clientExchange.Tick(), server, serverExchange, serverReplies);
        Assert.True(serverExchange.IsComplete);
        // The tick's trailing Have (n=0) is answered too: the 26-frame ciphertext
        // flight plus missing(13)+2 more ciphertext frames.
        Assert.Equal(41, serverReplies.Count);
        var ciphertextFlight = serverReplies.Take(26).ToList();

        // Only five ciphertext sources reach the initiator; its next tick asks
        // with a Have frame (n=5) and the responder answers with what is missing.
        Feed(ciphertextFlight.Take(5), client, clientExchange);
        Assert.False(clientExchange.IsComplete);
        var ask = clientExchange.Tick();
        Assert.Equal(3, clientExchange.AskCount);
        Assert.Single(ask);
        var askOpened = server.Open(ask[0]);
        Assert.True(askOpened.Success);
        var askFrame = TunnelFrameCodec.ParsePlaintext(askOpened.Plaintext!).Frame!;
        Assert.Equal(TunnelFrameType.Kem, (TunnelFrameType)askFrame.Type);
        Assert.Equal(KemFrameKinds.Have, askFrame.KemKind);
        Assert.Equal(5, askFrame.KemN);
        Assert.Equal(3, askFrame.KemIdx);

        var answers = new List<byte[]>();
        var askResult = serverExchange.Handle(askOpened.Plaintext!, askOpened.Header.Phase);
        Assert.Equal(PostQuantumInboundAction.Consumed, askResult.Action);
        answers.AddRange(askResult.Replies);
        Assert.Equal(10, answers.Count); // missing 8 + 2

        // The same ask counter is answered once; a replay of the Have is consumed silently.
        var repeated = serverExchange.Handle(askOpened.Plaintext!, askOpened.Header.Phase);
        Assert.Equal(PostQuantumInboundAction.Consumed, repeated.Action);
        Assert.Empty(repeated.Replies);

        var confirmations = new List<byte[]>();
        Feed(answers, client, clientExchange, confirmations);
        Assert.True(clientExchange.IsComplete);
        Assert.Single(confirmations);
    }

    [Fact]
    public void CompleteExchange_StillEnforcesPhaseForKeyPhaseForSessionLife()
    {
        using var pair = TestData.Handshake(Psk, initCaps: PqCaps, respCaps: PqCaps);
        var client = pair.Client!;
        var server = pair.Server!;
        var exchanges = CreateExchangePair(client, server, ZeroRandom);
        var clientExchange = exchanges[0];
        var serverExchange = exchanges[1];

        // Before the responder has the key, a non-KEM frame under phase-0 keys is refused.
        var earlyNonKem = server.SendInitial(TunnelFrameCodec.BuildNone());
        Assert.Equal(SessionOpenStatus.PostQuantumPhaseMismatch, client.Open(earlyNonKem).Status);

        var first = clientExchange.StartInitiator();
        var replies = new List<byte[]>();
        Feed(first, server, serverExchange, replies);
        var confirmations = new List<byte[]>();
        Feed(replies, client, clientExchange, confirmations);
        Feed(confirmations, server, serverExchange);
        Assert.True(serverExchange.IsConfirmed);
        Assert.True(clientExchange.IsComplete && serverExchange.IsComplete);

        // After the upgrade the old keys carry only KEM frames, for the session's life.
        var oldPhaseNonKem = server.SendInitial(TunnelFrameCodec.BuildData(new byte[] { 1, 2, 3 }, 1));
        var openedOld = client.Open(oldPhaseNonKem);
        Assert.Equal(SessionOpenStatus.PostQuantumPhaseMismatch, openedOld.Status);
        Assert.Null(openedOld.Plaintext);

        // A KEM frame under the new keys is refused as well.
        var newPhaseKem = client.Send(TunnelFrameCodec.BuildKem(KemFrameKinds.Have, 0, 9, 0, ReadOnlySpan<byte>.Empty, 100));
        var openedNew = server.Open(newPhaseKem);
        Assert.Equal(SessionOpenStatus.PostQuantumPhaseMismatch, openedNew.Status);
        Assert.Null(openedNew.Plaintext);

        // Late KEM frames under the old keys are consumed, never delivered as data.
        var lateKem = client.SendInitial(TunnelFrameCodec.BuildKem(KemFrameKinds.Have, 0, 9, 0, ReadOnlySpan<byte>.Empty, 100));
        var openedLate = server.Open(lateKem);
        Assert.True(openedLate.Success);
        var late = serverExchange.Handle(openedLate.Plaintext!, openedLate.Header.Phase);
        Assert.Equal(PostQuantumInboundAction.Consumed, late.Action);
        Assert.Empty(late.Replies);
    }

    [Fact]
    public void Handle_RejectsWrongPhaseAndMalformedKemFramesOnItsOwn()
    {
        using var pair = TestData.Handshake(Psk, initCaps: PqCaps, respCaps: PqCaps);
        var exchanges = CreateExchangePair(pair.Client!, pair.Server!, ZeroRandom);
        var clientExchange = exchanges[0];
        var serverExchange = exchanges[1];

        var nonKem = TunnelFrameCodec.BuildNone();
        var rejectedNonKem = clientExchange.Handle(nonKem, 0);
        Assert.Equal(PostQuantumInboundAction.Rejected, rejectedNonKem.Action);
        Assert.NotNull(rejectedNonKem.Error);

        var kem = TunnelFrameCodec.BuildKem(KemFrameKinds.Have, 0, 1, 0, ReadOnlySpan<byte>.Empty, 100);
        var rejectedKem = clientExchange.Handle(kem, 1);
        Assert.Equal(PostQuantumInboundAction.Rejected, rejectedKem.Action);

        // A phase-0 frame that starts with the KEM type but is too short to parse.
        var malformed = new byte[] { (byte)TunnelFrameType.Kem, 1, 14, 0, 0, 0, 0, 0, 89 };
        var rejectedMalformed = serverExchange.Handle(malformed, 0);
        Assert.Equal(PostQuantumInboundAction.Rejected, rejectedMalformed.Action);

        // A complete flight whose encapsulation key fails the FIPS 203 modulus
        // check is refused without installing phase-1 keys.
        var badFlight = new byte[PostQuantumExchange.KeySymbolCount * PostQuantumExchange.SymbolSize];
        badFlight[0] = 0x01;
        badFlight[1] = 0x0D; // first 12-bit coefficient is q = 3329
        for (int i = 0; i < PostQuantumExchange.KeySymbolCount; i++)
        {
            var badSymbol = TunnelFrameCodec.BuildKem(
                KemFrameKinds.KeySource, PostQuantumExchange.KeySymbolCount, (byte)i, 0,
                badFlight.AsSpan(i * PostQuantumExchange.SymbolSize, PostQuantumExchange.SymbolSize),
                PostQuantumExchange.MinPlaintextLength);
            var result = serverExchange.Handle(badSymbol, 0);
            if (i < PostQuantumExchange.KeySymbolCount - 1) Assert.Equal(PostQuantumInboundAction.Consumed, result.Action);
            else Assert.Equal(PostQuantumInboundAction.Rejected, result.Action);
        }
        Assert.True(serverExchange.IsFailed);
        Assert.NotNull(serverExchange.Failure);
        Assert.Equal(0, pair.Server!.SendPhase);
        Assert.True(pair.Server.CanUpgradePostQuantum);
        var afterFailure = serverExchange.Handle(TunnelFrameCodec.BuildKem(KemFrameKinds.Have, 0, 1, 0, ReadOnlySpan<byte>.Empty, 100), 0);
        Assert.Equal(PostQuantumInboundAction.Rejected, afterFailure.Action);
    }

    [Fact]
    public void Constructor_RejectsSessionsWithoutNegotiatedPostQuantumCapability()
    {
        using var pair = TestData.Handshake(Psk); // capabilities 0, no chain key
        var client = pair.Client!;
        var server = pair.Server!;
        Assert.Throws<ArgumentException>(() => new PostQuantumExchange(client));
        Assert.Throws<ArgumentException>(() => new PostQuantumExchange(server));
        Assert.False(client.CanUpgradePostQuantum);
        // A classical session keeps its ordinary phase-0 data path.
        var wire = client.Send(TunnelFrameCodec.BuildNone());
        Assert.True(server.Open(wire).Success);
    }
}
