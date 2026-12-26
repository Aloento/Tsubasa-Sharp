using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using TsubasaSharp.Look;
using Xunit;

namespace TsubasaSharp.Look.Tests;

public sealed class QuicLookSiteRelayTests
{
    private static readonly IPEndPoint Target = new(IPAddress.Parse("203.0.113.10"), 443);

    [Fact]
    public void SiteReplyBeyondAmplificationBudget_IsHeldUntilProberUsesSiteConnectionId()
    {
        var connections = new List<FakeSiteConnection>();
        var toProber = new List<(IPEndPoint Prober, byte[] Data)>();
        using QuicLookSiteRelay relay = CreateRelay(connections, toProber, out Func<int> dials);
        var prober = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 50000);

        // 100 bytes received buys 300 bytes of unvalidated reply traffic.
        relay.Forward(prober, new byte[100]);
        Assert.Equal(1, dials());
        FakeSiteConnection site = Assert.Single(connections);

        byte[] announcedCid = [0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17];
        byte[] otherCid = [0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27];
        site.Push(LongHeader([], announcedCid, 40));
        WaitUntil(() => Snapshot(toProber).Count == 1);
        Assert.Equal(Target, relay.Target);
        (IPEndPoint firstProber, byte[] firstData) = Snapshot(toProber)[0];
        Assert.Equal(prober, firstProber);
        Assert.Equal(55, firstData.Length);
        Assert.Equal(announcedCid, firstData.AsSpan(7, 8).ToArray());
        Assert.Equal(0, relay.Stats.Validated);

        // The remaining budget is 245 bytes, so a 500-byte site reply is held rather than sent.
        site.Push(LongHeader([], otherCid, 485));
        WaitUntil(() => relay.Stats.Held == 1);
        Assert.Single(Snapshot(toProber));
        Assert.Equal(1, relay.Stats.Held);

        // Sending to the connection ID the site chose validates the address; held replies are released at once.
        byte[] validating = LongHeader(announcedCid, [0x30, 0x31, 0x32, 0x33], 8);
        relay.Forward(prober, validating);
        WaitUntil(() => Snapshot(toProber).Count == 2);
        (IPEndPoint secondProber, byte[] secondData) = Snapshot(toProber)[1];
        Assert.Equal(prober, secondProber);
        Assert.Equal(500, secondData.Length);
        Assert.Equal(otherCid, secondData.AsSpan(7, 8).ToArray());
        Assert.Equal(1, relay.Stats.Validated);
        Assert.Equal(1, relay.Stats.Held); // cumulative count of datagrams that were held at some point
        Assert.Equal(0, relay.Stats.Dropped);
    }

    [Fact]
    public void OwnConnectionIdsDoNotValidate_AndFullHeldBufferDropsSiteReplies()
    {
        var connections = new List<FakeSiteConnection>();
        var toProber = new List<(IPEndPoint Prober, byte[] Data)>();
        using QuicLookSiteRelay relay = CreateRelay(connections, toProber, out _, maxHeldBytes: 1000);
        var prober = new IPEndPoint(IPAddress.Parse("192.0.2.2"), 50001);
        byte[] ownCid = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];

        relay.Forward(prober, LongHeader(ownCid, [], 100));
        FakeSiteConnection site = Assert.Single(connections);
        // A reply whose source connection ID is the prober's own does not validate anything, and it exceeds the 345-byte budget.
        site.Push(LongHeader([], ownCid, 460));
        WaitUntil(() => relay.Stats.Held == 1);
        // The prober sending to its own connection ID is not validation either.
        relay.Forward(prober, LongHeader(ownCid, [], 8));
        Thread.Sleep(50);
        Assert.Equal(0, relay.Stats.Validated);
        // A second held reply pushes the held total past the bound.
        site.Push(LongHeader([], ownCid, 600));
        WaitUntil(() => relay.Stats.Dropped == 1);
        Assert.Empty(Snapshot(toProber));
        Assert.Equal(1, relay.Stats.Held);
        Assert.Equal(1, relay.Stats.Dropped);
        Assert.Equal(0, relay.Stats.SentBytes);
    }

    [Fact]
    public void FlowLimitRefusesNewProbersUntilAFlowIsForgotten()
    {
        var connections = new List<FakeSiteConnection>();
        var toProber = new List<(IPEndPoint Prober, byte[] Data)>();
        using QuicLookSiteRelay relay = CreateRelay(connections, toProber, out Func<int> dials, maxFlows: 1);
        var first = new IPEndPoint(IPAddress.Parse("192.0.2.3"), 50002);
        var second = new IPEndPoint(IPAddress.Parse("192.0.2.4"), 50003);

        relay.Forward(first, new byte[20]);
        Assert.Equal(1, dials());
        Assert.True(relay.HasFlow(first));
        relay.Forward(second, new byte[20]);
        Assert.Equal(1, dials());
        Assert.False(relay.HasFlow(second));
        Assert.Equal(1, relay.Stats.Refused);
        Assert.Equal(1, relay.FlowCount);

        relay.Forget(first);
        Assert.False(relay.HasFlow(first));
        Assert.Equal(0, relay.FlowCount);
        relay.Forward(second, new byte[20]);
        Assert.Equal(2, dials());
        Assert.True(relay.HasFlow(second));
    }

    private static QuicLookSiteRelay CreateRelay(
        List<FakeSiteConnection> connections, List<(IPEndPoint Prober, byte[] Data)> toProber, out Func<int> dials,
        int maxFlows = 16, int maxHeldBytes = 64 * 1024)
    {
        int dialCount = 0;
        dials = () => Volatile.Read(ref dialCount);
        var options = new QuicLookSiteRelayOptions
        {
            MaxFlows = maxFlows,
            MaxHeldBytes = maxHeldBytes,
            SweepInterval = TimeSpan.FromMinutes(10),
            Dial = _ =>
            {
                var connection = new FakeSiteConnection();
                lock (connections) connections.Add(connection);
                Interlocked.Increment(ref dialCount);
                return connection;
            },
        };
        return new QuicLookSiteRelay(Target, (prober, data) =>
        {
            lock (toProber) toProber.Add((prober, data.ToArray()));
            return ValueTask.CompletedTask;
        }, options);
    }

    private static List<(IPEndPoint Prober, byte[] Data)> Snapshot(List<(IPEndPoint Prober, byte[] Data)> list)
    {
        lock (list) return [.. list];
    }

    private static byte[] LongHeader(byte[] dcid, byte[] scid, int trailingLength)
    {
        var packet = new byte[7 + dcid.Length + scid.Length + trailingLength];
        packet[0] = 0xC0;
        packet[4] = 0x01; // QUIC version 1
        packet[5] = (byte)dcid.Length;
        dcid.CopyTo(packet, 6);
        int sourceLengthOffset = 6 + dcid.Length;
        packet[sourceLengthOffset] = (byte)scid.Length;
        scid.CopyTo(packet, sourceLengthOffset + 1);
        return packet;
    }

    private static void WaitUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("condition was not met within 5 seconds");
            Thread.Sleep(5);
        }
    }

    private sealed class FakeSiteConnection : IQuicLookSiteConnection
    {
        private readonly Channel<byte[]> _toProber = Channel.CreateUnbounded<byte[]>();
        public ConcurrentQueue<byte[]> Sent { get; } = new();

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
        {
            Sent.Enqueue(datagram.ToArray());
            return ValueTask.CompletedTask;
        }

        public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            byte[] datagram;
            try { datagram = await _toProber.Reader.ReadAsync(cancellationToken); }
            catch (ChannelClosedException)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw;
            }
            datagram.CopyTo(buffer);
            return datagram.Length;
        }

        public void Push(byte[] datagram) => _toProber.Writer.TryWrite(datagram);

        public void Dispose() => _toProber.Writer.TryComplete();
    }
}
