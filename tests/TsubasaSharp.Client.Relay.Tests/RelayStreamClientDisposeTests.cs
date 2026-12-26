using System.Net;
using System.Security.Cryptography;
using TsubasaSharp.Carrier;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;
using TsubasaSharp.Streams;
using Xunit;

namespace TsubasaSharp.Client.Relay.Tests;

public sealed class RelayStreamClientDisposeTests
{
    [Fact]
    public async Task Dispose_AbortsCarrierWhenGracefulResetSendStalls()
    {
        using var wire = new StallableRelayWire();
        byte[] key = new byte[32];
        RandomNumberGenerator.Fill(key);
        ulong capabilities = ProtocolV2.CapTsm | RelayDatagramProtocol.Capability;
        Session session = Session.CreateFromKeys(0x51, initiator: true, version: 2, capabilities, capabilities, key, key);
        var muxOptions = new StreamMuxOptions
        {
            TickInterval = TimeSpan.FromMinutes(10),
            RetransmitTimeout = TimeSpan.FromMinutes(10),
            MaxRetransmitTimeout = TimeSpan.FromMinutes(10),
            OpenTimeout = TimeSpan.FromMinutes(10),
        };
        var client = new RelayStreamClient(
            wire,
            session,
            obfs: null,
            muxOptions,
            new IPEndPoint(IPAddress.Loopback, 4443),
            new RelayUdpOptions(),
            TimeProvider.System);
        Assert.Equal(0, client.DroppedUdpCloseNotifications);
        using var openCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<MuxStream> pendingOpen = client.OpenTcpAsync("stall.relay.invalid", 80, openCts.Token).AsTask();
        Assert.True(wire.WaitForFirstSend(TimeSpan.FromSeconds(5)), "opening a stream should send its OPEN frame");
        wire.BlockSends();

        ValueTask disposing = client.DisposeAsync();
        try
        {
            Assert.True(wire.WaitForBlockedSend(TimeSpan.FromSeconds(5)), "disposal should try to send a RESET for the live stream");
            Assert.False(disposing.IsCompleted, "teardown is waiting behind the stalled carrier send before its grace period expires");
            await disposing.AsTask().WaitAsync(TimeSpan.FromSeconds(6));
        }
        finally
        {
            wire.UnblockAll();
            if (pendingOpen.IsCompleted) _ = pendingOpen.Exception;
        }
        Assert.False(client.IsAlive);
        await Assert.ThrowsAnyAsync<Exception>(() => pendingOpen.WaitAsync(TimeSpan.FromSeconds(3)));
        await client.DisposeAsync();
    }

    private sealed class StallableRelayWire : IRelayWireTransport
    {
        private readonly ManualResetEventSlim _firstSend = new(false);
        private readonly ManualResetEventSlim _blockedSend = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private int _sendCount;
        private int _blockNewSends;
        private int _disposed;

        public CarrierKind Carrier => CarrierKind.FakeTcp;

        public bool WaitForFirstSend(TimeSpan timeout) => _firstSend.Wait(timeout);

        public bool WaitForBlockedSend(TimeSpan timeout) => _blockedSend.Wait(timeout);

        public void BlockSends() => Volatile.Write(ref _blockNewSends, 1);

        public void UnblockAll()
        {
            Volatile.Write(ref _blockNewSends, 0);
            Volatile.Write(ref _disposed, 1);
            _release.Set();
        }

        public void Send(ReadOnlySpan<byte> data)
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(StallableRelayWire));
            if (Interlocked.Increment(ref _sendCount) == 1)
            {
                _firstSend.Set();
                return;
            }
            if (Volatile.Read(ref _blockNewSends) == 0) return;
            _blockedSend.Set();
            if (!_release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("test wire was never released");
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(StallableRelayWire));
        }

        public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct) =>
            ValueTask.FromException<int>(new NotSupportedException("the disposal test does not start a receive loop"));

        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
            _release.Set();
        }
    }
}
