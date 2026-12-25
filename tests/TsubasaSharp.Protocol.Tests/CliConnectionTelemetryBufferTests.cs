using TsubasaSharp.Cli;
using TsubasaSharp.Socks5;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliConnectionTelemetryBufferTests
{
    [Fact]
    public void BufferCoalescesLatestRowsInIdOrderAndClearsDirtySet()
    {
        var buffer = new ConnectionTelemetryBuffer(capacity: 3);
        buffer.OnConnectionChanged(Row(2, ProxyConnectionState.Open, bytesUp: 10));
        buffer.OnConnectionChanged(Row(1, ProxyConnectionState.Open, bytesUp: 5));
        buffer.OnConnectionChanged(Row(2, ProxyConnectionState.Closed, bytesUp: 20));
        Assert.Equal(2, buffer.Count);

        ProxyConnectionInfo[] first = buffer.Drain();
        Assert.Collection(first,
            row =>
            {
                Assert.Equal(1, row.Id);
                Assert.Equal(ProxyConnectionState.Open, row.State);
                Assert.Equal(5, row.BytesUp);
            },
            row =>
            {
                Assert.Equal(2, row.Id);
                Assert.Equal(ProxyConnectionState.Closed, row.State);
                Assert.Equal(20, row.BytesUp);
                Assert.NotNull(row.ClosedAtMs);
            });
        Assert.Empty(buffer.Drain());
        Assert.Equal(2, buffer.Count);
    }

    [Fact]
    public void BufferBoundsCapacityAndEvictsTheLowestRetainedId()
    {
        var buffer = new ConnectionTelemetryBuffer(capacity: 2);
        buffer.OnConnectionChanged(Row(1));
        buffer.OnConnectionChanged(Row(2));
        buffer.OnConnectionChanged(Row(3));
        Assert.Equal(2, buffer.Count);
        Assert.Equal(new long[] { 2, 3 }, buffer.Drain().Select(row => row.Id).ToArray());

        buffer.OnConnectionChanged(Row(4));
        Assert.Equal(2, buffer.Count);
        // Rows 2 and 3 were already flushed; eviction of 2 is visible through Count, while only new row 4 is dirty.
        Assert.Equal(new long[] { 4 }, buffer.Drain().Select(row => row.Id).ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConnectionTelemetryBuffer(0));
    }

    [Fact]
    public async Task BufferRetainsBoundedStateUnderConcurrentCallbacks()
    {
        var buffer = new ConnectionTelemetryBuffer(capacity: 32);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                long id = ((worker * 17 + i) % 100) + 1;
                buffer.OnConnectionChanged(Row(id, i % 2 == 0 ? ProxyConnectionState.Open : ProxyConnectionState.Closed));
            }
        })));

        ProxyConnectionInfo[] rows = buffer.Drain();
        Assert.InRange(buffer.Count, 1, 32);
        Assert.NotEmpty(rows);
        Assert.True(rows.Zip(rows.Skip(1), (left, right) => left.Id < right.Id).All(sorted => sorted));
        Assert.Equal(rows.Length, rows.Select(row => row.Id).Distinct().Count());
    }

    private static ProxyConnectionInfo Row(
        long id,
        ProxyConnectionState state = ProxyConnectionState.Open,
        long bytesUp = 0) => new(
            id,
            ProxyConnectionProtocol.Socks5,
            "127.0.0.1",
            443,
            ConnectedAtMs: 1000,
            ClosedAtMs: state == ProxyConnectionState.Open ? null : 2000,
            BytesUp: bytesUp,
            BytesDown: 0,
            state,
            Error: null);
}
