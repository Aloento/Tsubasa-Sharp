using System.Net;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Protocol;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class TlsLookSegmentAcceptorTests
{
    private static byte[] FixedPsk(byte offset = 0)
    {
        byte[] psk = new byte[32];
        for (int i = 0; i < psk.Length; i++) psk[i] = (byte)(i + offset);
        return psk;
    }

    private static TlsLookServer NewServer(byte[] psk, TimeProvider time) =>
        new(new TlsLookServerOptions { PreSharedKeys = [psk], TimeProvider = time });

    private static byte[] Whole(TlsLookClientHandshake client) =>
        client.Hello.SelectMany(static segment => segment).ToArray();

    private static IPEndPoint Peer(string address = "2001:db8::10", int port = 40000) =>
        new(IPAddress.Parse(address), port);

    [Fact]
    public void OutOfOrderHello_Answers_ThenCachedHeadRepeatsOnlyAfterGap()
    {
        byte[] psk = FixedPsk();
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "example.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer server = NewServer(psk, time);
        TlsLookSegmentAcceptor acceptor = new(server);
        IPEndPoint from = Peer();
        Assert.True(client.Hello.Count >= 2);

        TlsLookSegmentOffer waiting = acceptor.Offer(from, client.Hello[1]);
        Assert.Equal(TlsLookSegmentVerdict.Wait, waiting.Verdict);
        Assert.Empty(waiting.Out);
        Assert.Null(waiting.Session);
        Assert.Equal(TlsLookHandshakeError.None, waiting.Error);
        Assert.Equal(1, acceptor.Flights);

        TlsLookSegmentOffer answered = acceptor.Offer(from, client.Hello[0]);
        Assert.Equal(TlsLookSegmentVerdict.Answered, answered.Verdict);
        Assert.NotEmpty(answered.Out);
        Assert.Equal(0, answered.KeyIndex);
        Assert.Equal("example.test", answered.Name);
        Assert.Null(answered.Path);
        Assert.Equal(TlsLookHandshakeError.None, answered.Error);
        Session serverSession = Assert.IsType<Session>(answered.Session);
        Assert.Equal(TlsLookClientVerdict.Completed, client.Receive(answered.Out[0]).Verdict);
        Assert.Equal(serverSession.SessionId, client.Session!.SessionId);

        TlsLookSegmentOffer early = acceptor.Offer(from, client.Hello[0]);
        Assert.Equal(TlsLookSegmentVerdict.Repeat, early.Verdict);
        Assert.Empty(early.Out);
        Assert.Null(early.Session);
        time.Advance(TimeSpan.FromMilliseconds(99));
        Assert.Empty(acceptor.Offer(from, client.Hello[0]).Out);
        time.Advance(TimeSpan.FromMilliseconds(1));
        TlsLookSegmentOffer retry = acceptor.Offer(from, client.Hello[0]);
        Assert.Equal(TlsLookSegmentVerdict.Repeat, retry.Verdict);
        Assert.Equal(answered.Out.Count, retry.Out.Count);
        for (int i = 0; i < answered.Out.Count; i++) Assert.Equal(answered.Out[i], retry.Out[i]);
        Assert.Null(retry.Session);
        Assert.Equal(TlsLookSegmentVerdict.Repeat, acceptor.Offer(from, client.Hello[1]).Verdict);
        Assert.Empty(acceptor.Offer(from, client.Hello[1]).Out);

        time.Advance(TimeSpan.FromMilliseconds(101));
        TlsLookSegmentOffer secondRetry = acceptor.Offer(from, client.Hello[0]);
        Assert.Equal(TlsLookSegmentVerdict.Repeat, secondRetry.Verdict);
        Assert.NotEmpty(secondRetry.Out);
        Assert.Equal(1, acceptor.Flights);
        serverSession.Dispose();
        client.Session.Dispose();
    }

    [Fact]
    public void InOrderHello_AnsweredAtCompletion_AndFlightExpiresAfterTenSeconds()
    {
        byte[] psk = FixedPsk(12);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "ordered.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer server = NewServer(psk, time);
        TlsLookSegmentAcceptor acceptor = new(server);
        IPEndPoint from = Peer("2001:db8::20");
        Assert.Equal(TlsLookSegmentVerdict.Wait, acceptor.Offer(from, client.Hello[0]).Verdict);
        TlsLookSegmentOffer answer = acceptor.Offer(from, client.Hello[1]);
        Assert.Equal(TlsLookSegmentVerdict.Answered, answer.Verdict);
        Assert.NotNull(answer.Session);
        Assert.Equal(TlsLookClientVerdict.Completed, client.Receive(answer.Out[0]).Verdict);

        time.Advance(TimeSpan.FromSeconds(10));
        acceptor.Sweep();
        Assert.Equal(1, acceptor.Flights);
        time.Advance(TimeSpan.FromMilliseconds(1));
        acceptor.Sweep();
        Assert.Equal(0, acceptor.Flights);
        Assert.Equal(TlsLookSegmentVerdict.Wait, acceptor.Offer(from, client.Hello[0]).Verdict);
        answer.Session!.Dispose();
        client.Session!.Dispose();
    }

    [Fact]
    public void SingleSegmentHello_IsAnsweredDirectly()
    {
        byte[] psk = FixedPsk(22);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "whole.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookSegmentAcceptor acceptor = new(NewServer(psk, time));
        byte[] record = Whole(client);
        TlsLookSegmentOffer answer = acceptor.Offer(Peer(), record);
        Assert.Equal(TlsLookSegmentVerdict.Answered, answer.Verdict);
        Assert.Equal("whole.test", answer.Name);
        Assert.NotNull(answer.Session);
        Assert.Equal(TlsLookClientVerdict.Completed, client.Receive(answer.Out[0]).Verdict);
        Assert.Equal(TlsLookSegmentVerdict.Repeat, acceptor.Offer(Peer(), record).Verdict);
        answer.Session!.Dispose();
        client.Session!.Dispose();
    }

    [Fact]
    public void RefusedKey_ReturnsNoOutput_AndFlightIsDone()
    {
        byte[] psk = FixedPsk(32);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "refuse.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer server = new(new TlsLookServerOptions
        {
            PreSharedKeys = [psk],
            TimeProvider = time,
            RefuseKey = index => index == 0,
        });
        TlsLookSegmentAcceptor acceptor = new(server);
        IPEndPoint from = Peer("2001:db8::30");
        Assert.Equal(TlsLookSegmentVerdict.Wait, acceptor.Offer(from, client.Hello[0]).Verdict);
        TlsLookSegmentOffer refused = acceptor.Offer(from, client.Hello[1]);
        Assert.Equal(TlsLookSegmentVerdict.Refused, refused.Verdict);
        Assert.Empty(refused.Out);
        Assert.Null(refused.Session);
        Assert.Equal(0, refused.KeyIndex);
        Assert.Equal(TlsLookHandshakeError.RefusedKey, refused.Error);
        TlsLookSegmentOffer later = acceptor.Offer(from, client.Hello[0]);
        Assert.Equal(TlsLookSegmentVerdict.Wait, later.Verdict);
        Assert.Empty(later.Out);
        Assert.Equal(TlsLookHandshakeError.None, later.Error);
        Assert.False(client.IsCompleted);
    }

    [Fact]
    public void IgnoredHandshake_ReturnsWaitWithError_ThenIgnoresMoreSegments()
    {
        byte[] psk = FixedPsk(42);
        ManualTimeProvider time = new();
        TlsLookClientHandshake client = new(psk, "ignore.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookSegmentAcceptor acceptor = new(NewServer(FixedPsk(99), time));
        IPEndPoint from = Peer("2001:db8::40");
        Assert.Equal(TlsLookSegmentVerdict.Wait, acceptor.Offer(from, client.Hello[0]).Verdict);
        TlsLookSegmentOffer ignored = acceptor.Offer(from, client.Hello[1]);
        Assert.Equal(TlsLookSegmentVerdict.Wait, ignored.Verdict);
        Assert.Empty(ignored.Out);
        Assert.Equal(TlsLookHandshakeError.AuthFailed, ignored.Error);
        Assert.Null(ignored.Session);
        TlsLookSegmentOffer after = acceptor.Offer(from, client.Hello[0]);
        Assert.Equal(TlsLookSegmentVerdict.Wait, after.Verdict);
        Assert.Equal(TlsLookHandshakeError.None, after.Error);
        Assert.Equal(1, acceptor.Flights);
        time.Advance(TimeSpan.FromSeconds(11));
        acceptor.Sweep();
        Assert.Equal(0, acceptor.Flights);
    }

    [Fact]
    public void InterleavedPeers_KeepIndependentFlightsAndSessions()
    {
        byte[] psk = FixedPsk(52);
        ManualTimeProvider time = new();
        TlsLookClientHandshake first = new(psk, "first.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookClientHandshake second = new(psk, "second.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookSegmentAcceptor acceptor = new(NewServer(psk, time));
        IPEndPoint firstFrom = Peer("2001:db8::50", 40001);
        IPEndPoint secondFrom = Peer("2001:db8::50", 40002);
        Assert.Equal(TlsLookSegmentVerdict.Wait, acceptor.Offer(firstFrom, first.Hello[1]).Verdict);
        Assert.Equal(TlsLookSegmentVerdict.Wait, acceptor.Offer(secondFrom, second.Hello[0]).Verdict);
        TlsLookSegmentOffer secondAnswer = acceptor.Offer(secondFrom, second.Hello[1]);
        Assert.Equal(TlsLookSegmentVerdict.Answered, secondAnswer.Verdict);
        Assert.Equal("second.test", secondAnswer.Name);
        TlsLookSegmentOffer firstAnswer = acceptor.Offer(firstFrom, first.Hello[0]);
        Assert.Equal(TlsLookSegmentVerdict.Answered, firstAnswer.Verdict);
        Assert.Equal("first.test", firstAnswer.Name);
        Assert.NotEqual(firstAnswer.Session!.SessionId, secondAnswer.Session!.SessionId);
        Assert.Equal(TlsLookClientVerdict.Completed, first.Receive(firstAnswer.Out[0]).Verdict);
        Assert.Equal(TlsLookClientVerdict.Completed, second.Receive(secondAnswer.Out[0]).Verdict);
        Assert.Equal(2, acceptor.Flights);
        firstAnswer.Session.Dispose();
        secondAnswer.Session.Dispose();
        first.Session!.Dispose();
        second.Session!.Dispose();
    }

    [Fact]
    public void FlightCapacity_DoesNotEvictLiveFlights_ThenSweepsExpired()
    {
        byte[] psk = FixedPsk(62);
        ManualTimeProvider time = new();
        TlsLookSegmentAcceptor acceptor = new(NewServer(psk, time));
        for (int i = 0; i < 1024; i++)
        {
            IPEndPoint from = new(IPAddress.Parse("2001:db8:1::1"), 10000 + i);
            TlsLookSegmentOffer offer = acceptor.Offer(from, [1, 2, 3, 4]);
            Assert.Equal(TlsLookSegmentVerdict.Wait, offer.Verdict);
        }
        Assert.Equal(1024, acceptor.Flights);
        IPEndPoint extra = Peer("2001:db8:2::1", 50000);
        Assert.Equal(TlsLookSegmentVerdict.Wait, acceptor.Offer(extra, [1, 2, 3, 4]).Verdict);
        Assert.Equal(1024, acceptor.Flights);
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(TlsLookSegmentVerdict.Wait, acceptor.Offer(extra, [1, 2, 3, 4]).Verdict);
        Assert.Equal(1, acceptor.Flights);
    }
}
