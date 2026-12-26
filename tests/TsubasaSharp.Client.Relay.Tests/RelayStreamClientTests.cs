using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.Carrier;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Streams;
using Xunit;

namespace TsubasaSharp.Client.Relay.Tests;

public sealed class RelayStreamClientTests
{
    private const string EchoHost = "echo-boundary.relay.invalid";

    [Fact]
    public async Task ConnectAsync_NegotiatesStreamCapability_AndReturnsDefensiveRemoteEndpoint()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);

        Assert.True(client.IsAlive);
        Assert.Equal(ProtocolV2.CapTsm, client.NegotiatedCapabilities & ProtocolV2.CapTsm);
        Assert.Equal(0UL, client.NegotiatedCapabilities & ProtocolV2.CapStream);
        Assert.Equal(relay.EndPoint, client.RemoteEndPoint);
        Assert.Null(client.FaultException);
        Assert.False(client.Completion.IsCompleted);

        IPEndPoint copy = client.RemoteEndPoint;
        copy.Port = unchecked((ushort)(copy.Port + 1));
        Assert.NotEqual(copy.Port, client.RemoteEndPoint.Port);
    }

    [Fact]
    public async Task ConnectAsync_InvalidPskLength_IsRejected()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);

        await Assert.ThrowsAsync<ArgumentException>(() => RelayStreamClient.ConnectAsync(relay.EndPoint, new byte[31]).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => RelayStreamClient.ConnectAsync(relay.EndPoint, new byte[33]).AsTask());
    }

    [Fact]
    public async Task ConnectAsync_LookWithPostQuantumDisabled_IsRejectedBeforeAnyDatagramIsSent()
    {
        byte[] psk = RelayTestData.NewPsk();
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)listener.LocalEndPoint!;
        var options = new RelayStreamClientOptions
        {
            Carrier = CarrierSelectionMode.Udp,
            LookName = "www.example.test",
            PostQuantum = PostQuantumPolicy.Disabled,
            HandshakeTimeout = TimeSpan.FromMilliseconds(500),
        };

        ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await RelayStreamClient.ConnectAsync(endpoint, psk, options: options));
        Assert.Contains("QUIC look is inherently hybrid post-quantum", error.Message);
        Assert.Contains("PostQuantumPolicy.Disabled", error.Message);
        Assert.Contains("Opportunistic or Required", error.Message);

        using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await listener.ReceiveFromAsync(new byte[2048], SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), wait.Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(977)]
    [InlineData(978)]
    [InlineData(979)]
    [InlineData(1000)]
    [InlineData(1143)]
    [InlineData(4096)]
    [InlineData(70000)]
    public async Task OpenTcpAsync_EchoesCompletePayload_AcrossChunkBoundaries(int length)
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await using MuxStream stream = await client.OpenTcpAsync(EchoHost, 443, cts.Token);
        Assert.Equal(EchoHost, stream.TargetHost);
        Assert.Equal(443, stream.TargetPort);

        byte[] payload = MakePayload(length, 3);
        await RoundTripAsync(stream, payload, cts.Token);

        Assert.Contains((EchoHost, 443), relay.AcceptedTargets);
    }

    [Fact]
    public async Task OpenTcpAsync_ConcurrentStreams_EchoIndependently()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        await using MuxStream first = await client.OpenTcpAsync("alpha.relay.invalid", 1001, cts.Token);
        await using MuxStream second = await client.OpenTcpAsync("beta.relay.invalid", 1002, cts.Token);

        byte[] alpha = MakePayload(120_000, 11);
        byte[] beta = MakePayload(140_000, 29);
        Task firstTrip = RoundTripAsync(first, alpha, cts.Token);
        Task secondTrip = RoundTripAsync(second, beta, cts.Token);
        await Task.WhenAll(firstTrip, secondTrip).WaitAsync(TimeSpan.FromSeconds(25));

        (string Host, int Port)[] targets = relay.AcceptedTargets;
        Assert.Contains(("alpha.relay.invalid", 1001), targets);
        Assert.Contains(("beta.relay.invalid", 1002), targets);
    }

    [Fact]
    public async Task CompleteWritesAsync_HalfClosesRequest_WhileResponseCanStillBeRead()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk, handler: ReadAllThenDigestReplyAsync);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await using MuxStream stream = await client.OpenTcpAsync("half-close.relay.invalid", 80, cts.Token);
        byte[] payload = MakePayload(70_000, 5);
        for (int offset = 0; offset < payload.Length;)
        {
            int size = Math.Min(4096, payload.Length - offset);
            await stream.WriteAsync(payload.AsMemory(offset, size), cts.Token);
            offset += size;
        }
        await stream.CompleteWritesAsync(cts.Token);

        byte[] reply = await ReadAllAsync(stream, cts.Token);
        string expected = "seen:" + payload.Length + ":" + Convert.ToHexString(SHA256.HashData(payload));
        Assert.Equal(expected, Encoding.ASCII.GetString(reply));
    }

    [Fact]
    public async Task ObfsMode_HandshakeAndEcho_IgnoreInvalidAndUnexpectedDatagrams()
    {
        byte[] psk = RelayTestData.NewPsk(0x77);
        using var clientObfs = new ObfsCodec(psk, ObfsPrefixStyle.TlsRecord);
        using var relayObfs = new ObfsCodec(psk, ObfsPrefixStyle.TlsRecord);
        await using var relay = new LoopbackRelay(psk, obfs: relayObfs);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, clientObfs);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await using MuxStream stream = await client.OpenTcpAsync("obfs.relay.invalid", 443, cts.Token);

        byte[] first = "first"u8.ToArray();
        await stream.WriteAsync(first, cts.Token);
        AssertBytesEqual(first, await ReadExactlyAsync(stream, first.Length, cts.Token));

        // A datagram that is not a valid obfs envelope must be dropped.
        relay.InjectRawToClient(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });

        // A properly sealed outer frame that is NOT a STREAM frame carries a valid-looking TSMS
        // DATA packet for the live stream. Forwarding it would corrupt the echo stream.
        byte[] injected = Encoding.ASCII.GetBytes("injected-payload");
        byte[] tsmsData = RelayFrames.BuildDataPacket(stream.Id, 2, injected);
        relay.InjectOuterFrame(0x01, tsmsData);
        await Task.Delay(50, cts.Token);

        byte[] second = "second"u8.ToArray();
        await stream.WriteAsync(second, cts.Token);
        AssertBytesEqual(second, await ReadExactlyAsync(stream, second.Length, cts.Token));
    }

    [Fact]
    public async Task InvalidDatagrams_DoNotBreakEcho()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await using MuxStream stream = await client.OpenTcpAsync("invalid.relay.invalid", 80, cts.Token);
        byte[] hello = "hello"u8.ToArray();
        await stream.WriteAsync(hello, cts.Token);
        AssertBytesEqual(hello, await ReadExactlyAsync(stream, hello.Length, cts.Token));

        relay.InjectRawToClient(new byte[] { 0xFF, 0x00, 0x7F, 0x99, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 });
        relay.InjectOuterFrame(0x7F, new byte[] { 9, 8, 7, 6, 5, 4, 3, 2, 1 });
        await Task.Delay(50, cts.Token);

        byte[] world = "world"u8.ToArray();
        await stream.WriteAsync(world, cts.Token);
        AssertBytesEqual(world, await ReadExactlyAsync(stream, world.Length, cts.Token));
        Assert.True(client.IsAlive);
    }

    [Fact]
    public async Task ConnectAsync_WrongPsk_RetriesWithBackoff_ThenTimesOut()
    {
        byte[] clientPsk = RelayTestData.NewPsk(0x11);
        byte[] relayPsk = RelayTestData.DifferentPsk(clientPsk);
        var time = new ManualTimeProvider();
        await using var relay = new LoopbackRelay(relayPsk, timeProvider: time);
        var options = new RelayStreamClientOptions
        {
            HandshakeInitialTimeout = TimeSpan.FromMilliseconds(100),
            HandshakeMaxTimeout = TimeSpan.FromMilliseconds(400),
            HandshakeTimeout = TimeSpan.FromMilliseconds(1000),
            TimeProvider = time,
        };

        Task<RelayStreamClient> connect = RelayStreamClient.ConnectAsync(relay.EndPoint, clientPsk, options: options).AsTask();
        await RelayTestData.UntilAsync(() => relay.HandshakeAttempts >= 1, "first handshake attempt");
        Assert.Equal(1, relay.HandshakeAttempts);
        Assert.False(connect.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(100));
        await RelayTestData.UntilAsync(() => relay.HandshakeAttempts >= 2, "second handshake attempt");
        time.Advance(TimeSpan.FromMilliseconds(200));
        await RelayTestData.UntilAsync(() => relay.HandshakeAttempts >= 3, "third handshake attempt");
        time.Advance(TimeSpan.FromMilliseconds(400));
        await RelayTestData.UntilAsync(() => relay.HandshakeAttempts >= 4, "fourth handshake attempt");
        Assert.False(connect.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(300));
        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => connect.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("Timed out after", timeout.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(clientPsk), timeout.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(relay.HandshakeAttempts >= 4);
    }

    [Fact]
    public async Task ConnectAsync_UnboundRelayPort_RetriesUntilDeadline_InsteadOfFailing()
    {
        byte[] psk = RelayTestData.NewPsk(0x22);
        IPEndPoint unused;
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            unused = (IPEndPoint)probe.LocalEndPoint!;
        }

        var time = new ManualTimeProvider();
        var options = new RelayStreamClientOptions
        {
            HandshakeInitialTimeout = TimeSpan.FromMilliseconds(100),
            HandshakeMaxTimeout = TimeSpan.FromMilliseconds(100),
            HandshakeTimeout = TimeSpan.FromMilliseconds(350),
            TimeProvider = time,
        };

        Task<RelayStreamClient> connect = RelayStreamClient.ConnectAsync(unused, psk, options: options).AsTask();
        for (int i = 0; i < 30 && !connect.IsCompleted; i++)
        {
            await Task.Delay(20);
            time.Advance(TimeSpan.FromMilliseconds(50));
        }

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => connect.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("Timed out after", timeout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectAsync_UnresponsiveRelay_HonorsCancellationPromptly()
    {
        byte[] psk = RelayTestData.NewPsk();
        var time = new ManualTimeProvider();
        await using var relay = new LoopbackRelay(psk, silent: true, timeProvider: time);
        var options = new RelayStreamClientOptions
        {
            HandshakeInitialTimeout = TimeSpan.FromMilliseconds(100),
            HandshakeMaxTimeout = TimeSpan.FromMilliseconds(400),
            HandshakeTimeout = Timeout.InfiniteTimeSpan,
            TimeProvider = time,
        };
        using var cts = new CancellationTokenSource();

        Task<RelayStreamClient> connect = RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: options, ct: cts.Token).AsTask();
        await RelayTestData.UntilAsync(() => relay.HandshakeAttempts >= 1, "first handshake attempt");
        time.Advance(TimeSpan.FromMilliseconds(100));
        await RelayTestData.UntilAsync(() => relay.HandshakeAttempts >= 2, "second handshake attempt");
        Assert.False(connect.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(relay.HandshakeAttempts >= 2);
    }

    [Fact]
    public async Task ConnectAsync_AlreadyCancelledToken_SendsNoHandshake()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RelayStreamClient.ConnectAsync(relay.EndPoint, psk, ct: cts.Token).AsTask());
        await Task.Delay(100);
        Assert.Equal(0, relay.HandshakeAttempts);
    }

    [Fact]
    public async Task ConnectAsync_RefusedVersion_ThrowsInvalidOperationException()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk, minVersion: 3, maxVersion: 3);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RelayStreamClient.ConnectAsync(relay.EndPoint, psk).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("refused", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(relay.HandshakeAttempts >= 1);
        Assert.DoesNotContain(Convert.ToHexString(psk), ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectAsync_MissingStreamCapability_ThrowsInvalidOperationException()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk, capabilities: ProtocolV2.Cap312);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RelayStreamClient.ConnectAsync(relay.EndPoint, psk).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("stream capability", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("negotiated=0x8000", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectAsync_UpstreamStreamCapabilityAlone_DoesNotNegotiateTsm()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk, capabilities: ProtocolV2.Cap312 | ProtocolV2.CapStream);

        // Fixed UDP retains the strict TSMS/1 requirement; auto mode now prefers the upstream
        // reliable stream protocol when both peers know it (see RelayLiveCarrierTests).
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: new RelayStreamClientOptions { Carrier = CarrierSelectionMode.Udp }).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("TSMS/1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("negotiated=0x8000", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectAsync_MissingCap312_ThrowsInvalidOperationException()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk, capabilities: ProtocolV2.CapTsm);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RelayStreamClient.ConnectAsync(relay.EndPoint, psk).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("Cap312 short wire capability", ex.Message, StringComparison.Ordinal);
        Assert.Contains("negotiated=0x1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectAsync_UseUpstreamStreams_WithTsmOnlyRelay_FailsWithCapabilityError()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: new RelayStreamClientOptions { UseUpstreamStreams = true }).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("upstream stream capability", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("TSMS/1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenTcpAsync_InvalidTarget_ThrowsBeforeSending()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);

        await Assert.ThrowsAsync<ArgumentNullException>(() => client.OpenTcpAsync(null!, 80).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => client.OpenTcpAsync("", 80).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => client.OpenTcpAsync("bad host", 80).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => client.OpenTcpAsync("bad\u0001host", 80).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => client.OpenTcpAsync(new string('a', 256), 80).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.OpenTcpAsync("valid.relay.invalid", 0).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.OpenTcpAsync("valid.relay.invalid", 65536).AsTask());

        await Task.Delay(100);
        Assert.Empty(relay.AcceptedTargets);
        Assert.True(client.IsAlive);
    }

    [Fact]
    public async Task OpenTcpAsync_AcceptsBoundaryHostAndPort()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string host = new('a', 255);

        await using MuxStream stream = await client.OpenTcpAsync(host, 65535, cts.Token);
        byte[] data = "boundary"u8.ToArray();
        await stream.WriteAsync(data, cts.Token);
        AssertBytesEqual(data, await ReadExactlyAsync(stream, data.Length, cts.Token));
        Assert.Contains((host, 65535), relay.AcceptedTargets);
    }

    [Fact]
    public async Task ConcurrentWriters_DoNotInterleaveWriteBuffers()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using MuxStream stream = await client.OpenTcpAsync("writers.relay.invalid", 80, cts.Token);

        const int blockSize = 400;
        const int perWriter = 15;
        byte[] blockA = Enumerable.Repeat((byte)'A', blockSize).ToArray();
        byte[] blockB = Enumerable.Repeat((byte)'B', blockSize).ToArray();
        Task<byte[]> reader = ReadExactlyAsync(stream, blockSize * perWriter * 2, cts.Token);
        Task writerA = WriteBlocksAsync(stream, blockA, perWriter, cts.Token);
        Task writerB = WriteBlocksAsync(stream, blockB, perWriter, cts.Token);

        await Task.WhenAll(writerA, writerB).WaitAsync(TimeSpan.FromSeconds(20));
        await stream.CompleteWritesAsync(cts.Token);
        byte[] received = await reader.WaitAsync(TimeSpan.FromSeconds(20));

        int countA = 0;
        int countB = 0;
        for (int offset = 0; offset < received.Length; offset += blockSize)
        {
            ReadOnlySpan<byte> block = received.AsSpan(offset, blockSize);
            if (block.SequenceEqual(blockA)) countA++;
            else if (block.SequenceEqual(blockB)) countB++;
            else Assert.Fail($"A {blockSize}-byte block was interleaved or corrupted at offset {offset}.");
        }
        Assert.Equal(perWriter, countA);
        Assert.Equal(perWriter, countB);

        int eof = await stream.ReadAsync(new byte[1], cts.Token);
        Assert.Equal(0, eof);
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent_DrainsStreams_AndStopsReceiving()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int eventCount = 0;
        var faulted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Faulted += fault =>
        {
            Interlocked.Increment(ref eventCount);
            faulted.TrySetResult(fault);
        };

        await using MuxStream stream = await client.OpenTcpAsync("dispose.relay.invalid", 80, cts.Token);
        byte[] hello = "hello"u8.ToArray();
        await stream.WriteAsync(hello, cts.Token);
        AssertBytesEqual(hello, await ReadExactlyAsync(stream, hello.Length, cts.Token));
        await relay.WaitForHandlersAsync(1);

        ValueTask firstDispose = client.DisposeAsync();
        ValueTask secondDispose = client.DisposeAsync();
        await Task.WhenAll(firstDispose.AsTask(), secondDispose.AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        await client.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(client.Completion.IsCompletedSuccessfully);
        Assert.False(client.IsAlive);
        Assert.Null(client.FaultException);
        Assert.Equal(1, Volatile.Read(ref eventCount));
        Assert.Null(await faulted.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        await relay.WaitForHandlersAsync(0);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.OpenTcpAsync("after.dispose.relay.invalid", 80).AsTask());
        await Assert.ThrowsAnyAsync<Exception>(() => stream.WriteAsync(new byte[] { 1 }, CancellationToken.None).AsTask());

        await client.DisposeAsync();
        await stream.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref eventCount));
    }

    [Fact]
    public async Task SendFault_CompletesFaulted_AndFailsSubsequentOpens()
    {
        byte[] psk = RelayTestData.NewPsk(0x55);
        using var clientObfs = new ObfsCodec(psk);
        using var relayObfs = new ObfsCodec(psk);
        await using var relay = new LoopbackRelay(psk, obfs: relayObfs);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, clientObfs);
        int eventCount = 0;
        var faulted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Faulted += fault =>
        {
            Interlocked.Increment(ref eventCount);
            faulted.TrySetResult(fault);
        };

        // Disposing the caller-owned codec makes the next send throw; this exercises the terminal
        // fault path without needing an external network failure.
        clientObfs.Dispose();
        var openError = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.OpenTcpAsync("fault.relay.invalid", 80).AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("faulted", openError.Message, StringComparison.OrdinalIgnoreCase);

        Exception? terminal = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(terminal);
        Assert.IsType<ObjectDisposedException>(terminal);
        Assert.Same(terminal, client.FaultException);
        Assert.False(client.IsAlive);
        Assert.Equal(1, Volatile.Read(ref eventCount));

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        var secondOpen = await Assert.ThrowsAsync<InvalidOperationException>(() => client.OpenTcpAsync("fault2.relay.invalid", 80).AsTask());
        Assert.Contains("faulted", secondOpen.Message, StringComparison.OrdinalIgnoreCase);

        await client.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref eventCount));
    }

    [Fact]
    public async Task RelayDisappearing_OpenFailsWithinConfiguredOpenTimeout()
    {
        byte[] psk = RelayTestData.NewPsk();
        var relay = new LoopbackRelay(psk);
        var options = new RelayStreamClientOptions
        {
            MuxOptions = new StreamMuxOptions
            {
                OpenTimeout = TimeSpan.FromMilliseconds(400),
                RetransmitTimeout = TimeSpan.FromMilliseconds(50),
                MaxRetransmitTimeout = TimeSpan.FromMilliseconds(100),
                TickInterval = TimeSpan.FromMilliseconds(20),
            },
        };
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: options);
        await relay.DisposeAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAnyAsync<TimeoutException>(
            () => client.OpenTcpAsync("gone.relay.invalid", 80, cts.Token).AsTask());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"Open took {watch.Elapsed}; configured timeout was 400 ms.");
        Assert.IsType<StreamOpenTimeoutException>(ex);
    }

    private static byte[] MakePayload(int length, int seed)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)((i * 31 + seed * 17 + (i >> 8) * 13) & 0xFF);
        return data;
    }

    private static void AssertBytesEqual(byte[] expected, byte[] actual)
    {
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"Payload mismatch: expected {expected.Length} bytes, received {actual.Length} bytes.");
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int n = await stream.ReadAsync(buffer, ct);
            if (n == 0) break;
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count, CancellationToken ct)
    {
        var data = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(data.AsMemory(offset, count - offset), ct);
            if (n == 0) throw new EndOfStreamException($"Stream ended after {offset} of {count} bytes.");
            offset += n;
        }
        return data;
    }

    private static async Task RoundTripAsync(MuxStream stream, byte[] payload, CancellationToken ct)
    {
        Task<byte[]> reader = ReadAllAsync(stream, ct);
        int offset = 0;
        int step = 1;
        while (offset < payload.Length)
        {
            int size = Math.Min(Math.Min(step, 8192), payload.Length - offset);
            await stream.WriteAsync(payload.AsMemory(offset, size), ct);
            offset += size;
            step = step == 1 ? 977 : step == 977 ? 8192 : 977;
        }
        await stream.CompleteWritesAsync(ct);
        byte[] echoed = await reader;
        Assert.True(payload.AsSpan().SequenceEqual(echoed), $"Echo mismatch for {payload.Length} bytes: received {echoed.Length} bytes.");
    }

    private static async Task WriteBlocksAsync(Stream stream, byte[] block, int count, CancellationToken ct)
    {
        for (int i = 0; i < count; i++)
            await stream.WriteAsync(block, ct);
    }

    private static async Task ReadAllThenDigestReplyAsync(MuxStream stream, CancellationToken ct)
    {
        stream.AcceptOpen();
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            int n = await stream.ReadAsync(buffer, ct);
            if (n == 0) break;
            ms.Write(buffer, 0, n);
        }
        byte[] received = ms.ToArray();
        byte[] reply = Encoding.ASCII.GetBytes("seen:" + received.Length + ":" + Convert.ToHexString(SHA256.HashData(received)));
        await stream.WriteAsync(reply, ct);
        await stream.CompleteWritesAsync(ct);
    }
}
