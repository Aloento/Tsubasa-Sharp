using System.Net;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Protocol;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class TlsLookHandshakeTests
{
    private static byte[] FixedPsk(byte offset = 0)
    {
        byte[] psk = new byte[32];
        for (int i = 0; i < psk.Length; i++) psk[i] = (byte)(i + offset);
        return psk;
    }

    private static byte[] WholeHello(TlsLookClientHandshake client) =>
        client.Hello.SelectMany(static segment => segment).ToArray();

    private static TlsLookServer NewServer(byte[] psk, TimeProvider time, params byte[][] keys)
    {
        if (keys.Length == 0) keys = [psk];
        return new TlsLookServer(new TlsLookServerOptions { PreSharedKeys = keys, TimeProvider = time });
    }

    [Fact]
    public void HybridTlsLook_RoundTrips_AndBothSidesDerivePhaseOneSession()
    {
        byte[] psk = FixedPsk();
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "example.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer server = NewServer(psk, time);

        IReadOnlyList<byte[]> hello = client.Hello;
        Assert.True(hello.Count >= 2);
        Assert.All(hello, segment => Assert.InRange(segment.Length, 1, 1400));
        byte[] helloRecord = WholeHello(client);
        Assert.Equal(TlsLookWire.ContentTypeHandshake, helloRecord[0]);
        Assert.Equal(3, helloRecord[1]);

        TlsLookServerResult accepted = server.AcceptClientHello(helloRecord);
        Assert.Equal(TlsLookServerVerdict.Answered, accepted.Verdict);
        Assert.Equal(TlsLookHandshakeError.None, accepted.Error);
        Assert.Equal(0, accepted.KeyIndex);
        TlsLookServerAnswer answer = Assert.IsType<TlsLookServerAnswer>(accepted.Answer);
        Assert.Equal("example.test", answer.ServerName);
        Assert.Null(answer.Path);
        Assert.Equal(TlsLookHandshakeError.None, answer.Error);
        Assert.NotNull(answer.Session);
        // A PSK Hello produces the upstream returning flight: ServerHello + CCS + short Finished-sized data.
        Assert.Single(answer.Segments);
        Assert.All(answer.Segments, segment => Assert.InRange(segment.Length, 1, 1400));

        TlsLookClientResult received = client.Receive(answer.Segments[0]);
        Assert.Equal(TlsLookClientVerdict.Completed, received.Verdict);
        Assert.Equal(TlsLookHandshakeError.None, received.Error);
        Assert.True(client.IsCompleted);
        Assert.False(client.Gone);
        Assert.Equal(TlsLookWire.SuiteAes128GcmSha256, client.NegotiatedSuite);
        Session clientSession = Assert.IsType<Session>(client.Session);
        Assert.Same(clientSession, received.Session);
        Session serverSession = Assert.IsType<Session>(answer.Session);
        Assert.Equal(clientSession.SessionId, serverSession.SessionId);
        Assert.True(clientSession.IsInitiator);
        Assert.False(serverSession.IsInitiator);
        Assert.True(clientSession.Has(ProtocolV2.CapPq));
        Assert.True(clientSession.Has(ProtocolV2.Cap312));
        Assert.True(serverSession.Has(ProtocolV2.CapPq));
        Assert.True(serverSession.Has(ProtocolV2.Cap312));
        Assert.Equal(8, clientSession.HeaderSize);
        Assert.Equal(1, clientSession.SendPhase);
        Assert.Equal(1, serverSession.SendPhase);
        Assert.False(clientSession.CanUpgradePostQuantum);
        Assert.False(serverSession.CanUpgradePostQuantum);

        byte[] wire = clientSession.Send([1, 2, 3, 4, 5]);
        SessionOpenResult opened = serverSession.Open(wire);
        Assert.True(opened.Success);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, opened.Plaintext);
        byte[] reverse = serverSession.Send([9, 8, 7]);
        SessionOpenResult reverseOpened = clientSession.Open(reverse);
        Assert.True(reverseOpened.Success);
        Assert.Equal(new byte[] { 9, 8, 7 }, reverseOpened.Plaintext);

        byte[] finished = client.Finished();
        Assert.Equal(6 + 5 + TlsLookWire.FinishedLength(client.NegotiatedSuite!.Value), finished.Length);
        Assert.Equal(TlsLookWire.ContentTypeChangeCipherSpec, finished[0]);
        Assert.Equal([1], finished.AsSpan(5, 1).ToArray());
        Assert.Equal(TlsLookWire.ContentTypeApplicationData, finished[6]);
        Assert.Equal(3, finished[7]);
        Assert.Equal(TlsLookClientVerdict.Failed, client.Receive(answer.Segments[0]).Verdict);
        Assert.Throws<InvalidOperationException>(() => new TlsLookClientHandshake(psk, "x").Finished());
        clientSession.Dispose();
        serverSession.Dispose();
    }

    [Fact]
    public void SecondHelloWithSameEphemeral_IsReplay_AndGetsNoSession()
    {
        byte[] psk = FixedPsk(3);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "replay.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer server = NewServer(psk, time);
        byte[] hello = WholeHello(client);
        TlsLookServerResult first = server.AcceptClientHello(hello);
        Assert.Equal(TlsLookServerVerdict.Answered, first.Verdict);
        TlsLookServerResult second = server.AcceptClientHello(hello);
        Assert.Equal(TlsLookServerVerdict.Ignored, second.Verdict);
        Assert.Equal(TlsLookHandshakeError.Replay, second.Error);
        Assert.Null(second.Answer);
        Assert.Equal(-1, second.KeyIndex);
        first.Answer!.Session!.Dispose();
    }

    [Fact]
    public void WrongPsk_AndStaleTimestamp_AreIgnored()
    {
        byte[] psk = FixedPsk(7);
        ManualTimeProvider time = new();
        TlsLookClientHandshake wrongClient = new(psk, "wrong.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer otherServer = NewServer(FixedPsk(99), time);
        TlsLookServerResult wrong = otherServer.AcceptClientHello(WholeHello(wrongClient));
        Assert.Equal(TlsLookServerVerdict.Ignored, wrong.Verdict);
        Assert.Equal(TlsLookHandshakeError.AuthFailed, wrong.Error);
        Assert.Null(wrong.Answer);

        TlsLookClientHandshake staleClient = new(psk, "stale.test", new TlsLookClientOptions { TimeProvider = time });
        time.Advance(TimeSpan.FromSeconds(121));
        TlsLookServer server = NewServer(psk, time);
        TlsLookServerResult stale = server.AcceptClientHello(WholeHello(staleClient));
        Assert.Equal(TlsLookServerVerdict.Ignored, stale.Verdict);
        Assert.Equal(TlsLookHandshakeError.StaleTimestamp, stale.Error);
        Assert.Null(stale.Answer);
    }

    [Fact]
    public void MultiKeyServer_ReportsMatchingKeyIndex()
    {
        byte[] good = FixedPsk(10);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(good, "keys.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer server = NewServer(good, time, FixedPsk(1), FixedPsk(2), good);
        TlsLookServerResult accepted = server.AcceptClientHello(WholeHello(client));
        Assert.Equal(TlsLookServerVerdict.Answered, accepted.Verdict);
        Assert.Equal(2, accepted.KeyIndex);
        Assert.Equal(2, accepted.Answer!.KeyIndex);
        Assert.Equal(TlsLookClientVerdict.Completed, client.Receive(accepted.Answer.Segments[0]).Verdict);
        accepted.Answer.Session!.Dispose();
        client.Session!.Dispose();
    }

    [Fact]
    public void NoCommonVersion_GetsAuthenticatedRefusalThatFailsClient()
    {
        byte[] psk = FixedPsk(20);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "version.test", new TlsLookClientOptions
        {
            TimeProvider = time,
            MinVersion = 3,
            MaxVersion = 3,
        });
        TlsLookServer server = NewServer(psk, time);
        TlsLookServerResult result = server.AcceptClientHello(WholeHello(client));
        Assert.Equal(TlsLookServerVerdict.Answered, result.Verdict);
        Assert.Equal(TlsLookHandshakeError.NoCommonVersion, result.Error);
        Assert.NotNull(result.Answer);
        Assert.Null(result.Answer.Session);
        Assert.Equal(TlsLookHandshakeError.NoCommonVersion, result.Answer.Error);
        TlsLookClientResult received = client.Receive(result.Answer.Segments[0]);
        Assert.Equal(TlsLookClientVerdict.Failed, received.Verdict);
        Assert.Equal(TlsLookHandshakeError.NoCommonVersion, received.Error);
        Assert.Null(received.Session);
        Assert.False(client.IsCompleted);
    }

    [Fact]
    public void PathJoin_ReportsHereResultAndDoesNotHidePath()
    {
        byte[] psk = FixedPsk(30);
        ManualTimeProvider time = new();
        const uint existingSession = 0x01020304;
        TlsLookClientHandshake missing = new(psk, "path.test", new TlsLookClientOptions
        {
            TimeProvider = time,
            Path = new TlsLookPathJoin(existingSession, 9, Back: true),
        });
        TlsLookServer server = new(new TlsLookServerOptions
        {
            PreSharedKeys = [psk],
            TimeProvider = time,
            Here = id => id == existingSession,
        });
        TlsLookServerResult result = server.AcceptClientHello(WholeHello(missing));
        Assert.Equal(TlsLookServerVerdict.Answered, result.Verdict);
        Assert.Equal(new TlsLookPathJoin(existingSession, 9, true), result.Answer!.Path);
        Assert.NotNull(result.Answer.Session);
        TlsLookClientResult received = missing.Receive(result.Answer.Segments[0]);
        Assert.Equal(TlsLookClientVerdict.Completed, received.Verdict);
        Assert.True(missing.Gone);
        Assert.NotEqual(existingSession, result.Answer.Session!.SessionId);
        Assert.Equal(result.Answer.Session.SessionId, received.Session!.SessionId);
        Assert.NotEqual(existingSession, received.Session!.SessionId);
        result.Answer.Session.Dispose();
        received.Session!.Dispose();

        TlsLookClientHandshake present = new(psk, "path.test", new TlsLookClientOptions
        {
            TimeProvider = time,
            Path = new TlsLookPathJoin(77, 2),
            TicketLength = null,
        });
        server = new(new TlsLookServerOptions { PreSharedKeys = [psk], TimeProvider = time, Here = _ => false });
        TlsLookServerResult second = server.AcceptClientHello(WholeHello(present));
        Assert.Equal(new TlsLookPathJoin(77, 2, false), second.Answer!.Path);
        TlsLookClientResult presentResult = present.Receive(second.Answer.Segments[0]);
        Assert.Equal(TlsLookClientVerdict.Completed, presentResult.Verdict);
        Assert.False(present.Gone);
        second.Answer.Session!.Dispose();
        presentResult.Session!.Dispose();
    }

    [Fact]
    public void SiteFlightShape_SelectsSuiteAndLaterRecordForReply()
    {
        byte[] psk = FixedPsk(40);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "shape.test", new TlsLookClientOptions
        {
            TimeProvider = time,
            TicketLength = null,
        });
        TlsLookServer server = NewServer(psk, time);
        server.SetFlights("shape.test", [new TlsLookFlight(0x1302, [32, 200, 53])]);
        TlsLookServerResult result = server.AcceptClientHello(WholeHello(client));
        Assert.Equal(TlsLookServerVerdict.Answered, result.Verdict);
        Assert.Equal(TlsLookHandshakeError.None, result.Error);
        TlsLookClientResult received = client.Receive(result.Answer!.Segments[0]);
        Assert.Equal(TlsLookClientVerdict.Completed, received.Verdict);
        Assert.Equal((ushort)0x1302, client.NegotiatedSuite);
        Assert.True(client.Session!.Has(ProtocolV2.Cap312));
        Assert.Equal(69, TlsLookWire.FinishedLength(0x1302));
        Assert.Equal(6 + 5 + 69, client.Finished().Length);
        server.SetFlights("shape.test", null);
        result.Answer.Session!.Dispose();
        client.Session!.Dispose();
    }

    [Fact]
    public void ModifiedOrStrayServerSegment_IsIgnored_ThenRealReplyStillCompletes()
    {
        byte[] psk = FixedPsk(50);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "tamper.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer server = NewServer(psk, time);
        TlsLookServerResult result = server.AcceptClientHello(WholeHello(client));
        byte[] first = result.Answer!.Segments[0];
        byte[] tampered = first.ToArray();
        tampered[1300] ^= 0x80;
        Assert.Equal(TlsLookClientVerdict.Ignored, client.Receive(tampered).Verdict);
        Assert.False(client.IsCompleted);
        Assert.Equal(TlsLookClientVerdict.Ignored, client.Receive(new byte[] { 1, 2, 3, 4, 5 }).Verdict);
        Assert.Equal(TlsLookClientVerdict.Completed, client.Receive(first).Verdict);
        result.Answer.Session!.Dispose();
        client.Session!.Dispose();
    }

    [Fact]
    public void ClientHelloRecord_HasExpectedTlsShapeAndHybridShares()
    {
        byte[] psk = FixedPsk(60);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "shape.tls.test", new TlsLookClientOptions { TimeProvider = time });
        byte[] record = WholeHello(client);
        Assert.True(TlsLookWire.TryCutRecord(record, out byte type, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> trailing));
        Assert.Equal(22, type);
        Assert.Empty(trailing.ToArray());
        Assert.True(TlsLookWire.TryParseClientHello(body, out TlsLookClientHello? hello));
        Assert.NotNull(hello);
        Assert.Equal("shape.tls.test", TlsLookWire.ServerName(hello));
        Assert.Contains((ushort)0x0304, TlsLookWire.SupportedVersions(hello));
        Assert.Contains((ushort)0xfe0d, hello.Extensions.Select(e => e.Type));
        Assert.Equal(41, hello.Extensions[^1].Type);
        Assert.True(TlsLookWire.TryExtractHybridInit(hello, out byte[] x, out byte[] kem, out byte[] nonce, out byte[] sealedBytes));
        Assert.Equal(32, x.Length);
        Assert.Equal(TlsLookWire.HybridKemKeySize, kem.Length);
        Assert.Equal(TlsLookWire.NonceLength, nonce.Length);
        Assert.True(sealedBytes.Length >= TlsLookWire.HybridInitMin);
        Assert.Equal(176 - 12, sealedBytes.Length);
    }

    [Fact]
    public void InvalidOptions_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => new TlsLookClientHandshake(new byte[31], "x"));
        Assert.Throws<ArgumentException>(() => new TlsLookClientHandshake(FixedPsk(), " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TlsLookClientHandshake(FixedPsk(), "x", new TlsLookClientOptions { EchPayloadLength = 175 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TlsLookClientHandshake(FixedPsk(), "x", new TlsLookClientOptions { MinVersion = 3, MaxVersion = 2 }));
        Assert.Throws<ArgumentException>(() => new TlsLookServer(new TlsLookServerOptions { PreSharedKeys = [new byte[31]] }));
        TlsLookServer server = new(new TlsLookServerOptions { PreSharedKeys = [FixedPsk()] });
        Assert.Throws<ArgumentException>(() => server.SetFlights("x", [new TlsLookFlight(0x1301, [])]));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.SetFlights("x", [new TlsLookFlight(0x1301, [16641])]));
    }
}
