using System.Buffers.Binary;
using System.Diagnostics;
using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class L3VpnTeardownTests
{
    [Fact]
    public async Task BestEffortClose_BoundsAStalledByeAndDoesNotWaitAgain()
    {
        IPAddress ipv4 = IPAddress.Parse("10.0.0.2");
        using var stream = new StallingWriteStream(BuildHelloAck(ipv4, 1400, L3VpnProtocol.MaxPacketBytes));
        L3VpnClientSession session = await L3VpnClientSession.ConnectAsync(
            stream,
            new L3VpnClientOptions { IPv4Address = ipv4, Mtu = 1400 },
            CancellationToken.None);

        var watch = Stopwatch.StartNew();
        // Under a loaded full-suite run, the timer completion is observable only after the thread pool
        // resumes this continuation. Keep the real-time lower bound and the generous hang guard; the
        // production timeout itself is pinned separately below instead of racing the test scheduler.
        await TunDataPlane.CloseL3VpnSessionBestEffortAsync(session).WaitAsync(TimeSpan.FromSeconds(30));
        watch.Stop();

        Assert.True(stream.ByeWriteStalled, "the bye frame did not reach the stalled stream write");
        Assert.Equal(TimeSpan.FromSeconds(2), TunDataPlane.L3VpnCloseTimeout);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(1000), $"bounded close returned before the bye timeout: {watch.Elapsed}");
        // The first attempt marked the session closed before its bounded write timed out, so the
        // repeated close in the teardown path must not pay the timeout again.
        await TunDataPlane.CloseL3VpnSessionBestEffortAsync(session).WaitAsync(TimeSpan.FromMilliseconds(500));
    }

    private static byte[] BuildHelloAck(IPAddress ipv4, int mtu, int maxPacketBytes)
    {
        byte[] payload = new byte[32];
        payload[0] = L3VpnProtocol.Version;
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4), (ushort)mtu);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), (uint)maxPacketBytes);
        ipv4.GetAddressBytes().CopyTo(payload, 12);

        byte[] frame = new byte[L3VpnProtocol.HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, 0x54534C56u); // TSLV
        frame[4] = L3VpnProtocol.Version;
        frame[5] = (byte)L3VpnFrameType.HelloAck;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), (uint)payload.Length);
        payload.CopyTo(frame, L3VpnProtocol.HeaderBytes);
        return frame;
    }

    /// <summary>Accepts the hello write, returns one hello-ack, and stalls the bye write until cancelled.</summary>
    private sealed class StallingWriteStream : Stream
    {
        private readonly byte[] _ack;
        private int _ackOffset;
        private int _writes;

        public StallingWriteStream(byte[] ack) => _ack = ack;

        public bool ByeWriteStalled { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int offset = Volatile.Read(ref _ackOffset);
            if (offset >= _ack.Length) return ValueTask.FromResult(0);
            int count = Math.Min(buffer.Length, _ack.Length - offset);
            _ack.AsSpan(offset, count).CopyTo(buffer.Span);
            Volatile.Write(ref _ackOffset, offset + count);
            return ValueTask.FromResult(count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }
            ByeWriteStalled = true;
            return WaitUntilCancelledAsync(cancellationToken);
        }

        private static async ValueTask WaitUntilCancelledAsync(CancellationToken cancellationToken)
        {
            // Models a relay flow-control window that never opens: the write only ends when its caller
            // cancels the token, which is exactly what an unbounded best-effort bye cannot rely on.
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
    }
}
