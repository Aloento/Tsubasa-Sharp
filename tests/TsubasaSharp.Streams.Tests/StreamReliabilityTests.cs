using System.Collections.Concurrent;
using System.Text;
using Xunit;

namespace TsubasaSharp.Streams.Tests;

public sealed class StreamReliabilityTests
{
    // DefaultMaxPacketBytes (1000) minus the 22-byte TSMS/1 DATA header.
    private const int DefaultChunkPayload = 1000 - 22;

    [Fact]
    public async Task LargeBidirectionalTransferIsByteExact()
    {
        await using var network = new FaultDatagramNetwork(seed: 10);
        await using var client = new StreamMux(p => network.Send(0, p), TestDefaults.Networked(StreamMuxRole.Client, windowChunks: 128, rtoMs: 50, maxRtoMs: 500));
        await using var server = new StreamMux(p => network.Send(1, p), TestDefaults.Networked(StreamMuxRole.Server, windowChunks: 128, rtoMs: 50, maxRtoMs: 500));
        network.Register(0, client);
        network.Register(1, server);

        var (clientStream, serverStream) = await ManualMux.OpenNetworkAsync(client, server);
        byte[] fromClient = TestDefaults.Bytes(101, 1024 * 1024 + 123);
        byte[] fromServer = TestDefaults.Bytes(102, 1024 * 1024 + 77);
        var serverReadTask = TestAsync.ReadToEndAsync(serverStream);
        var clientReadTask = TestAsync.ReadToEndAsync(clientStream);

        var clientWriteTask = clientStream.WriteAsync(fromClient).AsTask();
        var serverWriteTask = serverStream.WriteAsync(fromServer).AsTask();
        await Task.WhenAll(clientWriteTask, serverWriteTask).WithDeadline("1 MiB writes in both directions");
        await clientStream.CompleteWritesAsync();
        await serverStream.CompleteWritesAsync();

        byte[] serverReceived = await serverReadTask.WithDeadline("server 1 MiB read");
        byte[] clientReceived = await clientReadTask.WithDeadline("client 1 MiB read");
        TestAsync.AssertBytesEqual(fromClient, serverReceived);
        TestAsync.AssertBytesEqual(fromServer, clientReceived);
        await TestAsync.UntilAsync(() => clientStream.IsCompleted && serverStream.IsCompleted, "1 MiB bidirectional clean completion");

        Assert.Equal(fromClient.Length, clientStream.Statistics.BytesSent);
        Assert.Equal(fromClient.Length, serverStream.Statistics.BytesReceived);
        Assert.Equal(fromServer.Length, serverStream.Statistics.BytesSent);
        Assert.Equal(fromServer.Length, clientStream.Statistics.BytesReceived);
        Assert.Equal(0, network.Dropped);
        Assert.Equal(0, network.Duplicated);
    }

    [Fact]
    public async Task LossyReorderedDuplicatedDelayedTransferCompletes()
    {
        await using var network = new FaultDatagramNetwork(seed: 20261224, lossRate: 0.10, duplicateRate: 0.05, maxDelayMs: 20);
        await using var client = new StreamMux(p => network.Send(0, p), TestDefaults.Networked(StreamMuxRole.Client, windowChunks: 24, maxSendBufferBytes: 8 * DefaultChunkPayload, rtoMs: 25, maxRtoMs: 200));
        await using var server = new StreamMux(p => network.Send(1, p), TestDefaults.Networked(StreamMuxRole.Server, windowChunks: 24, maxSendBufferBytes: 8 * DefaultChunkPayload, rtoMs: 25, maxRtoMs: 200));
        network.Register(0, client);
        network.Register(1, server);

        var (clientStream, serverStream) = await ManualMux.OpenNetworkAsync(client, server, "lossy.example", 8080);
        byte[] fromClient = TestDefaults.Bytes(201, 96 * 1024 + 37);
        byte[] fromServer = TestDefaults.Bytes(202, 80 * 1024 + 11);
        var serverReadTask = TestAsync.ReadToEndAsync(serverStream);
        var clientReadTask = TestAsync.ReadToEndAsync(clientStream);

        var clientWriteTask = clientStream.WriteAsync(fromClient).AsTask();
        var serverWriteTask = serverStream.WriteAsync(fromServer).AsTask();
        await Task.WhenAll(clientWriteTask, serverWriteTask).WithDeadline("lossy writes in both directions");
        await clientStream.CompleteWritesAsync();
        await serverStream.CompleteWritesAsync();

        byte[] serverReceived = await serverReadTask.WithDeadline("lossy server read");
        byte[] clientReceived = await clientReadTask.WithDeadline("lossy client read");
        TestAsync.AssertBytesEqual(fromClient, serverReceived);
        TestAsync.AssertBytesEqual(fromServer, clientReceived);
        await TestAsync.UntilAsync(() => clientStream.IsCompleted && serverStream.IsCompleted, "lossy streams clean completion");

        Assert.True(network.Dropped > 0, "the seeded fault model should have dropped packets");
        Assert.True(network.Duplicated > 0, "the seeded fault model should have duplicated packets");
        Assert.True(network.ReorderedDataPackets > 0, "the seeded delay model should have delivered DATA out of order");
        Assert.True(clientStream.Statistics.Retransmits > 0 || serverStream.Statistics.Retransmits > 0, "loss should trigger retransmission");
        Assert.Equal(fromClient.Length, clientStream.Statistics.BytesSent);
        Assert.Equal(fromClient.Length, serverStream.Statistics.BytesReceived);
        Assert.Equal(fromServer.Length, serverStream.Statistics.BytesSent);
        Assert.Equal(fromServer.Length, clientStream.Statistics.BytesReceived);
    }

    [Fact]
    public async Task MultipleConcurrentStreamsInterleaveAndComplete()
    {
        const int count = 24;
        await using var network = new FaultDatagramNetwork(seed: 5, maxDelayMs: 2);
        await using var client = new StreamMux(p => network.Send(0, p), TestDefaults.Networked(StreamMuxRole.Client, maxStreams: 32, maxPendingAccepts: 32, windowChunks: 16, maxSendBufferBytes: 16 * DefaultChunkPayload));
        await using var server = new StreamMux(p => network.Send(1, p), TestDefaults.Networked(StreamMuxRole.Server, maxStreams: 32, maxPendingAccepts: 32, windowChunks: 16, maxSendBufferBytes: 16 * DefaultChunkPayload));
        network.Register(0, client);
        network.Register(1, server);

        var accepted = new List<MuxStream>();
        var echoTasks = new List<Task>();
        var clientStreams = new ConcurrentBag<MuxStream>();
        var targets = new ConcurrentDictionary<uint, (string Host, int Port)>();
        var clientTasks = new List<Task>();
        for (int i = 0; i < count; i++)
        {
            int index = i;
            clientTasks.Add(Task.Run(async () =>
            {
                string host = $"svc-{index}.example";
                int port = 12000 + index;
                var stream = await client.OpenAsync(host, port).AsTask().WithDeadline($"concurrent open {index}").ConfigureAwait(false);
                clientStreams.Add(stream);
                targets[stream.Id] = (host, port);
                byte[] payload = TestDefaults.Bytes(300 + index, 1500 + index * 137);
                var readTask = TestAsync.ReadToEndAsync(stream);
                await stream.WriteAsync(payload).AsTask().WithDeadline($"concurrent write {index}").ConfigureAwait(false);
                await stream.CompleteWritesAsync().ConfigureAwait(false);
                byte[] echo = await readTask.WithDeadline($"concurrent echo read {index}").ConfigureAwait(false);
                TestAsync.AssertBytesEqual(payload, echo);
                await TestAsync.UntilAsync(() => stream.IsCompleted, $"client stream {index} clean completion").ConfigureAwait(false);
            }));
        }

        var acceptLoop = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                var stream = await server.AcceptStreamAsync().AsTask().WithDeadline("server accept in accept loop").ConfigureAwait(false);
                accepted.Add(stream);
                stream.AcceptOpen();
                echoTasks.Add(Task.Run(async () =>
                {
                    MuxStream captured = stream;
                    byte[] data = await TestAsync.ReadToEndAsync(captured).ConfigureAwait(false);
                    await captured.WriteAsync(data).AsTask().WithDeadline("server echo write").ConfigureAwait(false);
                    await captured.CompleteWritesAsync().ConfigureAwait(false);
                    await TestAsync.UntilAsync(() => captured.IsCompleted, $"server stream {captured.Id} clean completion").ConfigureAwait(false);
                }));
            }
        });

        await Task.WhenAll(clientTasks.Append(acceptLoop)).WithDeadline("concurrent client opens/echoes and accept loop");
        await Task.WhenAll(echoTasks).WithDeadline("concurrent server echo tasks");

        Assert.Equal(count, accepted.Count);
        Assert.Equal(count, accepted.Select(s => s.Id).Distinct().Count());
        Assert.Equal(count, clientStreams.Select(s => s.Id).Distinct().Count());
        foreach (var stream in accepted)
        {
            Assert.True(targets.TryGetValue(stream.Id, out var target), $"unexpected server stream id {stream.Id}");
            Assert.Equal(target.Host, stream.TargetHost);
            Assert.Equal(target.Port, stream.TargetPort);
            Assert.Equal(1u, stream.Id & 1u);
        }
    }

    [Fact]
    public async Task WindowLimitsInFlightAndBackpressureReleasesOnRead()
    {
        const int window = 4;
        const int chunks = 10;
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client, windowChunks: window, maxSendBufferBytes: 8 * DefaultChunkPayload));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server));
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        byte[] payload = TestDefaults.Bytes(21, chunks * DefaultChunkPayload);
        var writeTask = clientStream.WriteAsync(payload).AsTask();
        var initialPackets = clientOutbox.Drain();
        Assert.Equal(window, initialPackets.Count);
        Assert.All(initialPackets, p => Assert.Equal(Wire.TypeData, Wire.Type(p)));
        Assert.Equal(new ulong[] { 0, 1, 2, 3 }, initialPackets.Select(p => Wire.Seq(p)).ToArray());
        Assert.False(writeTask.IsCompleted);

        int deliveredData = 0;
        foreach (byte[] packet in initialPackets)
        {
            server.ReceivePacket(packet);
            deliveredData++;
        }
        ManualMux.DeliverAll(serverOutbox, client);
        await Task.Delay(50);
        Assert.Equal(0, clientOutbox.Count);
        Assert.False(writeTask.IsCompleted);

        using var received = new MemoryStream();
        var readBuffer = new byte[DefaultChunkPayload];
        int readChunks = 0;
        for (int iteration = 0; iteration < 1000 && !(writeTask.IsCompleted && readChunks == chunks); iteration++)
        {
            while (readChunks < deliveredData)
            {
                int n = await serverStream.ReadAsync(readBuffer.AsMemory()).AsTask().WithDeadline("server window read");
                Assert.Equal(DefaultChunkPayload, n);
                received.Write(readBuffer, 0, n);
                readChunks++;
            }
            ManualMux.DeliverAll(serverOutbox, client);
            foreach (byte[] packet in clientOutbox.Drain())
            {
                Assert.Equal(Wire.TypeData, Wire.Type(packet));
                server.ReceivePacket(packet);
                deliveredData++;
            }
            await Task.Delay(2);
        }

        await writeTask.WithDeadline("backpressured write completes after peer reads");
        Assert.Equal(chunks, readChunks);
        TestAsync.AssertBytesEqual(payload, received.ToArray());
    }

    [Fact]
    public async Task LostReleaseAckWithFullWindowRecoversByProbe()
    {
        const int chunk = DefaultChunkPayload;
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), new StreamMuxOptions
        {
            Role = StreamMuxRole.Client,
            WindowChunks = 2,
            MaxSendBufferBytes = 2 * chunk,
            RetransmitTimeout = TimeSpan.FromMilliseconds(20),
            MaxRetransmitTimeout = TimeSpan.FromMilliseconds(120),
            TickInterval = TimeSpan.FromMilliseconds(5),
            OpenTimeout = TimeSpan.FromSeconds(5),
        });
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server));
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        byte[] payload = TestDefaults.Bytes(55, 3 * chunk);
        var writeTask = clientStream.WriteAsync(payload).AsTask();
        var firstTwo = clientOutbox.Drain();
        Assert.Equal(2, firstTwo.Count);
        Assert.All(firstTwo, p => Assert.Equal(Wire.TypeData, Wire.Type(p)));
        Assert.Equal(new ulong[] { 0, 1 }, firstTwo.Select(p => Wire.Seq(p)).ToArray());
        Assert.False(writeTask.IsCompleted);

        foreach (byte[] packet in firstTwo) server.ReceivePacket(packet);
        ManualMux.DeliverAll(serverOutbox, client);
        Assert.Equal(0, clientOutbox.Count);
        Assert.False(writeTask.IsCompleted);

        using var received = new MemoryStream();
        var buffer = new byte[chunk];
        for (int i = 0; i < 2; i++)
        {
            int n = await serverStream.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("server read of initial chunks");
            Assert.Equal(chunk, n);
            received.Write(buffer, 0, n);
        }
        Assert.Equal(2, serverOutbox.Count);
        Assert.Equal(0, clientOutbox.Count);

        await TestAsync.UntilAsync(() => clientOutbox.Count > 0, "window probe retransmission", 3000);
        var probes = clientOutbox.Drain();
        Assert.NotEmpty(probes);
        Assert.All(probes, p =>
        {
            Assert.Equal(Wire.TypeData, Wire.Type(p));
            Assert.Equal(0UL, Wire.Seq(p));
        });
        foreach (byte[] probe in probes) server.ReceivePacket(probe);
        ManualMux.DeliverAll(serverOutbox, client);
        Assert.True(clientStream.Statistics.Retransmits >= 1);

        // The timer may enqueue another probe or retransmit the third chunk while this test is
        // being scheduled; every queued packet is legitimate wire traffic. Wait for the third chunk
        // and deliver all observed packets instead of assuming the outbox holds exactly one packet.
        var thirdPackets = new List<byte[]>();
        await TestAsync.UntilAsync(() =>
        {
            thirdPackets.AddRange(clientOutbox.Drain());
            return thirdPackets.Any(p => Wire.Type(p) == Wire.TypeData && Wire.Seq(p) == 2UL);
        }, "third chunk after release", 3000);
        Assert.All(thirdPackets, p =>
        {
            Assert.Equal(Wire.TypeData, Wire.Type(p));
            // Only the old window probe (seq 0) and the newly released third chunk (seq 2) are legitimate
            // while waiting for this release. Retransmitting an already-ACKed chunk or another sequence is not.
            Assert.True(Wire.Seq(p) is 0UL or 2UL, $"unexpected data sequence {Wire.Seq(p)} after window release");
        });
        Assert.Contains(thirdPackets, p => Wire.Seq(p) == 2UL);
        foreach (byte[] packet in thirdPackets) server.ReceivePacket(packet);
        int thirdRead = await serverStream.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("server read of third chunk");
        Assert.Equal(chunk, thirdRead);
        received.Write(buffer, 0, thirdRead);
        ManualMux.DeliverAll(serverOutbox, client);
        await writeTask.WithDeadline("3-chunk write after lost release ACK", TimeSpan.FromSeconds(3));
        TestAsync.AssertBytesEqual(payload, received.ToArray());
    }

    [Fact]
    public async Task BackpressuredWriteCancellationLeavesStreamUsable()
    {
        const int chunk = DefaultChunkPayload;
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client, windowChunks: 2, maxSendBufferBytes: 2 * chunk));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server));
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        byte[] payload = TestDefaults.Bytes(41, 4 * chunk);
        using var cts = new CancellationTokenSource();
        var writeTask = clientStream.WriteAsync(payload, cts.Token).AsTask();
        var initialPackets = clientOutbox.Drain();
        Assert.Equal(2, initialPackets.Count);
        Assert.False(writeTask.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writeTask.WithDeadline("cancelled backpressured write"));

        foreach (byte[] packet in initialPackets) server.ReceivePacket(packet);
        var received = new byte[2 * chunk];
        int total = 0;
        while (total < received.Length)
        {
            int n = await serverStream.ReadAsync(received.AsMemory(total)).AsTask().WithDeadline("server read after cancelled write");
            Assert.True(n > 0);
            total += n;
        }
        TestAsync.AssertBytesEqual(payload[..(2 * chunk)], received);
        ManualMux.DeliverAll(serverOutbox, client);

        byte[] tail = Encoding.UTF8.GetBytes("tail-after-cancel");
        await clientStream.WriteAsync(tail).AsTask().WithDeadline("write after cancelled write");
        var tailPackets = clientOutbox.Drain();
        var tailPacket = Assert.Single(tailPackets);
        Assert.Equal(Wire.TypeData, Wire.Type(tailPacket));
        Assert.Equal(2UL, Wire.Seq(tailPacket));
        server.ReceivePacket(tailPacket);
        var tailBuffer = new byte[tail.Length + 8];
        int tailRead = await serverStream.ReadAsync(tailBuffer.AsMemory()).AsTask().WithDeadline("server reads tail");
        Assert.Equal(tail, tailBuffer[..tailRead]);
    }

    [Fact]
    public async Task PendingReadCancellationLeavesStreamUsable()
    {
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server));
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        using var cts = new CancellationTokenSource();
        var readTask = serverStream.ReadAsync(new byte[16], cts.Token).AsTask();
        Assert.False(readTask.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask.WithDeadline("cancelled pending read"));

        await clientStream.WriteAsync(Encoding.UTF8.GetBytes("hello")).AsTask().WithDeadline("write after read cancel");
        ManualMux.DeliverAll(clientOutbox, server);
        var buffer = new byte[16];
        int read = await serverStream.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("read after read cancel");
        Assert.Equal("hello", Encoding.UTF8.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task OpenCancellationFreesLocalSlotAndResetsRemotePendingOpen()
    {
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client, maxStreams: 1, maxPendingAccepts: 1));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server, maxStreams: 1, maxPendingAccepts: 1));

        using var cts = new CancellationTokenSource();
        var openTask = client.OpenAsync("cancel.example", 99, cts.Token).AsTask();
        var openPacket = Assert.Single(clientOutbox.Drain());
        server.ReceivePacket(openPacket);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => openTask.WithDeadline("cancelled OpenAsync"));

        var reset = Assert.Single(clientOutbox.Drain());
        Assert.Equal(Wire.TypeReset, Wire.Type(reset));
        Assert.Equal((byte)StreamResetReason.Cancelled, reset[Wire.HeaderSize]);
        server.ReceivePacket(reset);
        using (var acceptCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.AcceptStreamAsync(acceptCts.Token).AsTask());
        }

        var (_, accepted) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox, "next.example", 100);
        Assert.Equal("next.example", accepted.TargetHost);
        Assert.Equal(100, accepted.TargetPort);
    }

    [Fact]
    public async Task ResetFailsPendingReadAndWriteAndFreesSlots()
    {
        const int chunk = DefaultChunkPayload;
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client, maxStreams: 1, maxPendingAccepts: 1, windowChunks: 2, maxSendBufferBytes: 2 * chunk));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server, maxStreams: 1, maxPendingAccepts: 1, windowChunks: 2, maxSendBufferBytes: 2 * chunk));
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        var serverReadTask = serverStream.ReadAsync(new byte[16]).AsTask();
        Assert.False(serverReadTask.IsCompleted);
        var serverWriteTask = serverStream.WriteAsync(TestDefaults.Bytes(31, 3 * chunk)).AsTask();
        Assert.Equal(2, serverOutbox.Count);
        Assert.False(serverWriteTask.IsCompleted);

        await clientStream.ResetAsync(StreamResetReason.Cancelled);
        var clientReadError = await Assert.ThrowsAsync<StreamResetException>(() => clientStream.ReadAsync(new byte[8]).AsTask());
        Assert.Equal(StreamResetReason.Cancelled, clientReadError.Reason);
        var clientWriteError = await Assert.ThrowsAsync<StreamResetException>(() => clientStream.WriteAsync(new byte[8]).AsTask());
        Assert.Equal(StreamResetReason.Cancelled, clientWriteError.Reason);
        var clientFinishError = await Assert.ThrowsAsync<StreamResetException>(() => clientStream.CompleteWritesAsync().AsTask());
        Assert.Equal(StreamResetReason.Cancelled, clientFinishError.Reason);

        var resetPackets = ManualMux.DeliverAll(clientOutbox, server);
        var reset = Assert.Single(resetPackets);
        Assert.Equal(Wire.TypeReset, Wire.Type(reset));
        Assert.Equal((byte)StreamResetReason.Cancelled, reset[Wire.HeaderSize]);

        var serverReadError = await Assert.ThrowsAsync<StreamResetException>(() => serverReadTask.WithDeadline("server pending read after reset"));
        Assert.Equal(StreamResetReason.Cancelled, serverReadError.Reason);
        var serverWriteError = await Assert.ThrowsAsync<StreamResetException>(() => serverWriteTask.WithDeadline("server pending write after reset"));
        Assert.Equal(StreamResetReason.Cancelled, serverWriteError.Reason);
        serverOutbox.Drain();
        await clientStream.ResetAsync();

        var (_, nextServer) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox, "after-reset.example", 101);
        Assert.Equal("after-reset.example", nextServer.TargetHost);
    }

    [Fact]
    public async Task DisposeStreamFailsPeerPendingReadAndFreesSlots()
    {
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client, maxStreams: 1, maxPendingAccepts: 1));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server, maxStreams: 1, maxPendingAccepts: 1));
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        var serverReadTask = serverStream.ReadAsync(new byte[16]).AsTask();
        Assert.False(serverReadTask.IsCompleted);
        await clientStream.DisposeAsync();
        var resetPackets = ManualMux.DeliverAll(clientOutbox, server);
        var reset = Assert.Single(resetPackets);
        Assert.Equal(Wire.TypeReset, Wire.Type(reset));
        Assert.Equal((byte)StreamResetReason.Disposed, reset[Wire.HeaderSize]);

        var serverError = await Assert.ThrowsAsync<StreamResetException>(() => serverReadTask.WithDeadline("server pending read after peer stream dispose"));
        Assert.Equal(StreamResetReason.Disposed, serverError.Reason);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => clientStream.ReadAsync(new byte[8]).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => clientStream.WriteAsync(new byte[8]).AsTask());

        var (_, nextServer) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox, "after-dispose.example", 102);
        Assert.Equal("after-dispose.example", nextServer.TargetHost);
    }

    [Fact]
    public async Task DisposeMuxFailsPendingOperations()
    {
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client, maxStreams: 2, maxPendingAccepts: 2));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server, maxStreams: 2, maxPendingAccepts: 2));
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        var clientReadTask = clientStream.ReadAsync(new byte[16]).AsTask();
        var serverReadTask = serverStream.ReadAsync(new byte[16]).AsTask();
        Assert.False(clientReadTask.IsCompleted);
        Assert.False(serverReadTask.IsCompleted);
        var secondOpenTask = client.OpenAsync("blocked.example", 7).AsTask();
        var pendingAcceptTask = server.AcceptStreamAsync().AsTask();
        var serverOpenTask = server.OpenAsync("outbound.example", 8).AsTask();
        Assert.False(secondOpenTask.IsCompleted);
        Assert.False(pendingAcceptTask.IsCompleted);
        Assert.False(serverOpenTask.IsCompleted);

        await client.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => clientReadTask.WithDeadline("client pending read after mux dispose"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => secondOpenTask.WithDeadline("client pending open after mux dispose"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.OpenAsync("after-dispose.example", 9).AsTask());
        client.ReceivePacket(Wire.Reset(123, 1));
        client.ReceivePacket(new byte[3]);
        await client.DisposeAsync();

        var clientPackets = clientOutbox.Drain();
        var resets = clientPackets.Where(p => Wire.Type(p) == Wire.TypeReset).ToList();
        Assert.Equal(2, resets.Count);
        var reset = Assert.Single(resets, p => Wire.StreamId(p) == clientStream.Id);
        Assert.Equal((byte)StreamResetReason.Disposed, reset[Wire.HeaderSize]);
        server.ReceivePacket(reset);
        var serverReadError = await Assert.ThrowsAsync<StreamResetException>(() => serverReadTask.WithDeadline("server pending read after peer mux dispose"));
        Assert.Equal(StreamResetReason.Disposed, serverReadError.Reason);

        await server.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pendingAcceptTask.WithDeadline("server pending accept after mux dispose"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => serverOpenTask.WithDeadline("server pending open after mux dispose"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.AcceptStreamAsync().AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.OpenAsync("after-dispose.example", 10).AsTask());
        await server.DisposeAsync();
    }

    [Fact]
    public async Task MalformedPacketsAreIgnoredAndMuxRemainsUsable()
    {
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server));

        // Seeded fuzz: random byte strings plus mutated non-OPEN templates for an unknown stream id.
        var rng = new Random(424242);
        byte[][] templates =
        {
            Wire.Data(0x7F01, 5, "abc"u8.ToArray()),
            Wire.Ack(0x7F01, 5, 2),
            Wire.Reset(0x7F01, 1),
            Wire.OpenReject(0x7F01, 1),
            Wire.OpenAck(0x7F01),
        };
        for (int i = 0; i < 400; i++)
        {
            byte[] packet;
            if (i % 3 == 0)
            {
                packet = new byte[rng.Next(0, 1201)];
                rng.NextBytes(packet);
            }
            else
            {
                packet = (byte[])templates[rng.Next(templates.Length)].Clone();
                int mutations = 1 + rng.Next(4);
                for (int m = 0; m < mutations; m++)
                {
                    int at = rng.Next(packet.Length - 1);
                    if (at >= 5) at++; // never mutate the type byte into OPEN
                    packet[at] = (byte)rng.Next(256);
                }
            }
            if ((i & 1) == 0) client.ReceivePacket(packet);
            else server.ReceivePacket(packet);
        }
        clientOutbox.Drain();
        serverOutbox.Drain();

        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);
        uint id = clientStream.Id;
        var bad = new List<byte[]>
        {
            Array.Empty<byte>(),
            new byte[1],
            new byte[13],
            Wire.Packet(Wire.TypeAck, 0, 0x7F01, ReadOnlySpan<byte>.Empty, version: 2),
            Wire.Packet(Wire.TypeAck, 0, 0x7F01, ReadOnlySpan<byte>.Empty, reserved: 1),
            Wire.Packet(Wire.TypeAck, 0, 0x7F01, ReadOnlySpan<byte>.Empty, magic: "TSMZ"),
            Wire.Packet(0, 0, 0x7F01, ReadOnlySpan<byte>.Empty),
            Wire.Packet(7, 0, 0x7F01, ReadOnlySpan<byte>.Empty),
            Wire.Packet(255, 0, 0x7F01, ReadOnlySpan<byte>.Empty),
            Wire.OpenAck(0),
            Wire.Packet(Wire.TypeOpen, 2, 0x7F03, Wire.OpenBody("x.example", 80)),
            Wire.Packet(Wire.TypeOpen, 0, 0x7F03, new byte[3]),
            Wire.Packet(Wire.TypeOpen, 0, 0x7F03, new byte[] { 0x01, 0xBB, 0x00 }),
            Wire.Packet(Wire.TypeOpen, 0, 0x7F03, new byte[] { 0x01, 0xBB, 0x05, (byte)'a', (byte)'b', (byte)'c', (byte)'d' }),
            Wire.Packet(Wire.TypeOpen, 0, 0x7F03, new byte[] { 0x01, 0xBB, 0x03, 0xC3, 0x28, 0x28 }),
            Wire.Open(0x7F04, "bad host", 80),
            Wire.Open(0x7F04, "bad\nhost", 80),
            Wire.Open(0x7F04, "zero-port.example", 0),
            Wire.Packet(Wire.TypeOpenAck, 1, 0x7F05, ReadOnlySpan<byte>.Empty),
            Wire.Packet(Wire.TypeOpenAck, 0, 0x7F05, new byte[1]),
            Wire.Packet(Wire.TypeOpenReject, 0, 0x7F05, ReadOnlySpan<byte>.Empty),
            Wire.Packet(Wire.TypeOpenReject, 0, 0x7F05, new byte[] { 0 }),
            Wire.Packet(Wire.TypeOpenReject, 0, 0x7F05, new byte[] { 1, 2 }),
            Wire.Packet(Wire.TypeOpenReject, 1, 0x7F05, new byte[] { 1 }),
            Wire.Packet(Wire.TypeData, 2, id, Wire.DataBody(0, "x"u8.ToArray())),
            Wire.Data(id, 0, "x"u8.ToArray(), fin: true),
            Wire.Packet(Wire.TypeData, Wire.FlagFin | 2, id, Wire.DataBody(0, ReadOnlySpan<byte>.Empty, fin: true)),
            Wire.Packet(Wire.TypeData, 0, id, Wire.DataBody(0, ReadOnlySpan<byte>.Empty)),
            Wire.Packet(Wire.TypeData, 0, id, new byte[4]),
            Wire.Data(id, ulong.MaxValue, "x"u8.ToArray()),
            Wire.Data(id, 0, new byte[979]),
            Wire.Packet(Wire.TypeAck, 1, id, Wire.AckBody(1, 1)),
            Wire.Packet(Wire.TypeAck, 0, id, new byte[16]),
            Wire.Packet(Wire.TypeAck, 0, id, new byte[18]),
            Wire.Ack(id, 0, 1),
            Wire.Ack(id, 1000, 1000),
            Wire.Ack(id, 1, 1, (0UL, 1UL)),
            Wire.Ack(id, 0, 0, (0UL, 0UL)),
            Wire.Ack(id, 0, 0, (1UL, 2UL), (1UL, 3UL)),
            Wire.Ack(id, 0, 0, (0UL, ulong.MaxValue)),
            Wire.Packet(Wire.TypeAck, 0, id, new byte[] { 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 1 }),
            Wire.Packet(Wire.TypeAck, 0, id, Wire.AckBody(1, 0, (1UL, 2UL))[..^1]),
            Wire.Packet(Wire.TypeAck, 0, id, new byte[987]),
            Wire.Packet(Wire.TypeReset, 0, id, ReadOnlySpan<byte>.Empty),
            Wire.Packet(Wire.TypeReset, 0, id, new byte[] { 1, 2 }),
            Wire.Packet(Wire.TypeReset, 0, id, new byte[] { 0 }),
            Wire.Packet(Wire.TypeReset, 1, id, new byte[] { 1 }),
            Wire.Packet(Wire.TypeOpenAck, 0, 0x7F06, ReadOnlySpan<byte>.Empty)[..^0],
        };
        bad.Add(Wire.OpenReject(0x7F07, 1)); // valid OPEN_REJECT for an unknown stream must be ignored by a server
        bad.Add(Wire.Open(0x7F08, "wrong-parity.example", 80)); // even id sent to server

        foreach (byte[] packet in bad)
        {
            client.ReceivePacket(packet);
            server.ReceivePacket(packet);
        }
        // Out-of-window DATA is discarded but may elicit a receiver-state ACK; replies must not disturb the live stream.
        clientOutbox.Drain();
        serverOutbox.Drain();

        byte[] request = "still-alive"u8.ToArray();
        await clientStream.WriteAsync(request).AsTask().WithDeadline("write after malformed packets");
        foreach (byte[] packet in clientOutbox.Drain()) server.ReceivePacket(packet);
        var buffer = new byte[64];
        int read = await serverStream.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("read after malformed packets");
        Assert.Equal("still-alive", Encoding.UTF8.GetString(buffer, 0, read));
        ManualMux.DeliverAll(serverOutbox, client);

        await serverStream.WriteAsync("pong"u8.ToArray()).AsTask().WithDeadline("server write after malformed packets");
        ManualMux.DeliverAll(serverOutbox, client);
        read = await clientStream.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("client read after malformed packets");
        Assert.Equal("pong", Encoding.UTF8.GetString(buffer, 0, read));
        ManualMux.DeliverAll(clientOutbox, server);
    }

    [Fact]
    public async Task UnknownStreamDataProducesResetUnknownStream()
    {
        var clientOutbox = new PacketOutbox();
        var serverOutbox = new PacketOutbox();
        await using var client = new StreamMux(p => clientOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Client));
        await using var server = new StreamMux(p => serverOutbox.Add(p), TestDefaults.Manual(StreamMuxRole.Server));
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        server.ReceivePacket(Wire.Data(0x7F0B, 0, "orphan"u8.ToArray()));
        var reply = Assert.Single(serverOutbox.Drain());
        Assert.Equal(Wire.TypeReset, Wire.Type(reply));
        Assert.Equal(0x7F0Bu, Wire.StreamId(reply));
        Assert.Equal((byte)StreamResetReason.UnknownStream, reply[Wire.HeaderSize]);
        client.ReceivePacket(reply);
        Assert.Empty(clientOutbox.Drain());
        Assert.False(clientStream.IsCompleted);
        Assert.False(serverStream.IsCompleted);
    }
}
