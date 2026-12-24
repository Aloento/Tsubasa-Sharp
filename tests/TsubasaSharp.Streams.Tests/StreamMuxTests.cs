using System.Text;
using Xunit;

namespace TsubasaSharp.Streams.Tests;

public sealed class StreamMuxTests
{
    [Fact]
    public async Task OpenAcceptExposesTargetsAndEchoes()
    {
        var (client, clientOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Client));
        var (server, serverOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Server));
        await using var clientScope = client;
        await using var serverScope = server;

        var (clientStream, serverStream) = await ManualMux.OpenAsync(
            client, clientOutbox, server, serverOutbox, "echo.example", 9443);

        Assert.Equal(clientStream.Id, serverStream.Id);
        Assert.Equal(1u, clientStream.Id & 1u);
        Assert.Equal("echo.example", clientStream.TargetHost);
        Assert.Equal(9443, clientStream.TargetPort);
        Assert.Equal("echo.example", serverStream.TargetHost);
        Assert.Equal(9443, serverStream.TargetPort);

        await clientStream.WriteAsync(Encoding.UTF8.GetBytes("ping")).AsTask().WithDeadline("client write");
        ManualMux.DeliverAll(clientOutbox, server);
        var buffer = new byte[32];
        int read = await serverStream.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("server read");
        Assert.Equal("ping", Encoding.UTF8.GetString(buffer, 0, read));
        ManualMux.DeliverAll(serverOutbox, client);

        await serverStream.WriteAsync(Encoding.UTF8.GetBytes("pong")).AsTask().WithDeadline("server write");
        ManualMux.DeliverAll(serverOutbox, client);
        read = await clientStream.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("client read");
        Assert.Equal("pong", Encoding.UTF8.GetString(buffer, 0, read));
        ManualMux.DeliverAll(clientOutbox, server);
    }

    [Fact]
    public async Task MaxLengthUtf8HostRoundTrips()
    {
        string host = new string('é', 127) + "a";
        Assert.Equal(255, Encoding.UTF8.GetByteCount(host));
        var (client, clientOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Client));
        var (server, serverOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Server));
        await using var clientScope = client;
        await using var serverScope = server;

        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox, host, 65535);
        Assert.Equal(host, clientStream.TargetHost);
        Assert.Equal(host, serverStream.TargetHost);
        Assert.Equal(65535, serverStream.TargetPort);
    }

    [Fact]
    public async Task HalfCloseThenPeerReplyAndCleanCompletion()
    {
        await using var network = new FaultDatagramNetwork(seed: 1);
        await using var client = new StreamMux(p => network.Send(0, p), TestDefaults.Networked(StreamMuxRole.Client, windowChunks: 32, rtoMs: 30, maxRtoMs: 300));
        await using var server = new StreamMux(p => network.Send(1, p), TestDefaults.Networked(StreamMuxRole.Server, windowChunks: 32, rtoMs: 30, maxRtoMs: 300));
        network.Register(0, client);
        network.Register(1, server);

        var (clientStream, serverStream) = await ManualMux.OpenNetworkAsync(client, server);
        byte[] request = TestDefaults.Bytes(11, 5000);
        byte[] reply = TestDefaults.Bytes(12, 7000);
        var serverReadTask = TestAsync.ReadToEndAsync(serverStream);
        var clientReadTask = TestAsync.ReadToEndAsync(clientStream);

        await clientStream.WriteAsync(request).AsTask().WithDeadline("client write");
        await clientStream.CompleteWritesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => clientStream.WriteAsync(new byte[1]).AsTask());
        await clientStream.CompleteWritesAsync();

        byte[] receivedByServer = await serverReadTask.WithDeadline("server read to EOF");
        TestAsync.AssertBytesEqual(request, receivedByServer);

        await serverStream.WriteAsync(reply).AsTask().WithDeadline("server write");
        await serverStream.CompleteWritesAsync();
        byte[] receivedByClient = await clientReadTask.WithDeadline("client read to EOF");
        TestAsync.AssertBytesEqual(reply, receivedByClient);

        await TestAsync.UntilAsync(() => clientStream.IsCompleted && serverStream.IsCompleted, "both streams completed after final ACK");
        Assert.Equal(0, await clientStream.ReadAsync(new byte[8]).AsTask().WithDeadline("client read after completion"));
        Assert.Equal(0, await serverStream.ReadAsync(new byte[8]).AsTask().WithDeadline("server read after completion"));
        Assert.Equal(request.Length, clientStream.Statistics.BytesSent);
        Assert.Equal(request.Length, serverStream.Statistics.BytesReceived);
        Assert.Equal(reply.Length, serverStream.Statistics.BytesSent);
        Assert.Equal(reply.Length, clientStream.Statistics.BytesReceived);
    }

    [Fact]
    public async Task FinalAckLossRecoversViaFinRetransmission()
    {
        int droppedAcks = 0;
        await using var network = new FaultDatagramNetwork(seed: 7, filter: (from, packet) =>
        {
            if (from == 1 && packet.Length >= Wire.HeaderSize && Wire.Type(packet) == Wire.TypeAck &&
                Interlocked.CompareExchange(ref droppedAcks, 1, 0) == 0)
                return false;
            return true;
        });
        await using var client = new StreamMux(p => network.Send(0, p), TestDefaults.Networked(StreamMuxRole.Client, windowChunks: 4, rtoMs: 25, maxRtoMs: 200));
        await using var server = new StreamMux(p => network.Send(1, p), TestDefaults.Networked(StreamMuxRole.Server, windowChunks: 4, rtoMs: 25, maxRtoMs: 200));
        network.Register(0, client);
        network.Register(1, server);

        var (clientStream, serverStream) = await ManualMux.OpenNetworkAsync(client, server);
        await clientStream.CompleteWritesAsync();
        await serverStream.CompleteWritesAsync();

        await TestAsync.UntilAsync(() => clientStream.IsCompleted && serverStream.IsCompleted, "completion after retransmitted FIN and final ACK", 5000);
        Assert.Equal(1, Volatile.Read(ref droppedAcks));
        Assert.True(clientStream.Statistics.Retransmits >= 1, "client should retransmit its FIN after the dropped ACK");
    }

    [Fact]
    public async Task RemoteRejectSurfacesExceptionWithReasonAndFreesSlot()
    {
        await using var network = new FaultDatagramNetwork(seed: 2);
        await using var client = new StreamMux(p => network.Send(0, p), TestDefaults.Networked(StreamMuxRole.Client, maxStreams: 1, maxPendingAccepts: 1, rtoMs: 30));
        await using var server = new StreamMux(p => network.Send(1, p), TestDefaults.Networked(StreamMuxRole.Server, maxStreams: 1, maxPendingAccepts: 1, rtoMs: 30));
        network.Register(0, client);
        network.Register(1, server);

        var openTask = client.OpenAsync("refused.example", 8080).AsTask();
        var accepted = await server.AcceptStreamAsync().AsTask().WithDeadline("AcceptStreamAsync");
        Assert.Equal("refused.example", accepted.TargetHost);
        Assert.Equal(8080, accepted.TargetPort);
        accepted.RejectOpen(StreamRejectReason.HostUnreachable);

        var error = await Assert.ThrowsAsync<StreamOpenRejectedException>(() => openTask.WithDeadline("rejected OpenAsync"));
        Assert.Equal(StreamRejectReason.HostUnreachable, error.Reason);
        Assert.Equal("refused.example", error.TargetHost);
        Assert.Equal(8080, error.TargetPort);
        Assert.Equal(accepted.Id, error.StreamId);
        Assert.Contains("HostUnreachable", error.Message);

        var (nextClient, nextServer) = await ManualMux.OpenNetworkAsync(client, server, "next.example", 8081);
        Assert.NotEqual(accepted.Id, nextClient.Id);
        await nextClient.WriteAsync(Encoding.UTF8.GetBytes("ok")).AsTask().WithDeadline("write after rejection");
        var buffer = new byte[8];
        int read = await nextServer.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("read after rejection");
        Assert.Equal("ok", Encoding.UTF8.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task DisposingUnacceptedRemoteStreamRejectsOpen()
    {
        await using var network = new FaultDatagramNetwork(seed: 3);
        await using var client = new StreamMux(p => network.Send(0, p), TestDefaults.Networked(StreamMuxRole.Client, maxStreams: 1, rtoMs: 30));
        await using var server = new StreamMux(p => network.Send(1, p), TestDefaults.Networked(StreamMuxRole.Server, maxStreams: 1, rtoMs: 30));
        network.Register(0, client);
        network.Register(1, server);

        var openTask = client.OpenAsync("dispose-me.example", 444).AsTask();
        var accepted = await server.AcceptStreamAsync().AsTask().WithDeadline("AcceptStreamAsync");
        await accepted.DisposeAsync();

        var error = await Assert.ThrowsAsync<StreamOpenRejectedException>(() => openTask.WithDeadline("rejected OpenAsync"));
        Assert.Equal(StreamRejectReason.Refused, error.Reason);
        Assert.Equal(accepted.Id, error.StreamId);

        var (nextClient, nextServer) = await ManualMux.OpenNetworkAsync(client, server, "next.example", 445);
        Assert.NotEqual(accepted.Id, nextClient.Id);
        Assert.Equal("next.example", nextServer.TargetHost);
    }

    [Fact]
    public async Task DuplicateOpenIsCoalesced()
    {
        var (client, clientOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Client));
        var (server, serverOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Server));
        await using var clientScope = client;
        await using var serverScope = server;

        var openTask = client.OpenAsync("dup.example", 444).AsTask();
        var openPacket = Assert.Single(clientOutbox.Drain());
        Assert.Equal(Wire.TypeOpen, Wire.Type(openPacket));
        server.ReceivePacket(openPacket);
        server.ReceivePacket(openPacket);

        var accepted = await server.AcceptStreamAsync().AsTask().WithDeadline("AcceptStreamAsync");
        Assert.Equal("dup.example", accepted.TargetHost);
        Assert.Equal(444, accepted.TargetPort);
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.AcceptStreamAsync(cts.Token).AsTask());
        }

        accepted.AcceptOpen();
        var ackPacket = Assert.Single(serverOutbox.Drain());
        Assert.Equal(Wire.TypeOpenAck, Wire.Type(ackPacket));
        client.ReceivePacket(ackPacket);
        var clientStream = await openTask.WithDeadline("OpenAsync");
        Assert.Equal(accepted.Id, clientStream.Id);

        server.ReceivePacket(openPacket);
        var duplicateAck = Assert.Single(serverOutbox.Drain());
        Assert.Equal(Wire.TypeOpenAck, Wire.Type(duplicateAck));
        Assert.Equal(clientStream.Id, Wire.StreamId(duplicateAck));
        client.ReceivePacket(duplicateAck);
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.AcceptStreamAsync(cts.Token).AsTask());
        }
    }

    [Fact]
    public async Task InvalidTargetsAreRejectedBeforeAnyPacketIsSent()
    {
        var (client, clientOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Client));
        await using var clientScope = client;
        (string? Host, int Port)[] invalid =
        {
            (null, 80), (string.Empty, 80), ("   ", 80), ("bad host", 80), ("tab\there", 80),
            ("line\nbreak", 80), (new string('a', 256), 80), (new string('é', 128), 80), ("\uD800", 80),
            ("ok.example", 0), ("ok.example", -1), ("ok.example", 65536),
        };
        foreach (var (host, port) in invalid)
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => client.OpenAsync(host!, port).AsTask());
        }
        Assert.Empty(clientOutbox.Drain());
    }

    [Fact]
    public async Task InvalidReasonEnumValuesAreRejected()
    {
        var (client, clientOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Client));
        var (server, serverOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Server));
        await using var clientScope = client;
        await using var serverScope = server;
        var (clientStream, serverStream) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox);

        Assert.Throws<ArgumentOutOfRangeException>(() => serverStream.RejectOpen((StreamRejectReason)0));
        Assert.Throws<ArgumentOutOfRangeException>(() => serverStream.RejectOpen((StreamRejectReason)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = clientStream.ResetAsync((StreamResetReason)0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = clientStream.ResetAsync((StreamResetReason)99); });
    }

    [Fact]
    public async Task UnknownRejectReasonDecodesToOtherAndMalformedRejectsAreIgnored()
    {
        var (client, clientOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Client));
        var (server, serverOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Server));
        await using var clientScope = client;
        await using var serverScope = server;

        var openTask = client.OpenAsync("unknown-reason.example", 80).AsTask();
        var openPacket = Assert.Single(clientOutbox.Drain());
        server.ReceivePacket(openPacket);
        var accepted = await server.AcceptStreamAsync().AsTask().WithDeadline("AcceptStreamAsync");
        uint id = accepted.Id;

        client.ReceivePacket(Wire.Packet(Wire.TypeOpenReject, 0, id, ReadOnlySpan<byte>.Empty));
        client.ReceivePacket(Wire.OpenReject(id, 0));
        client.ReceivePacket(Wire.Packet(Wire.TypeOpenReject, 1, id, new byte[] { 1 }));
        client.ReceivePacket(Wire.Packet(Wire.TypeOpenReject, 0, id, new byte[] { 1, 2 }));
        Assert.False(openTask.IsCompleted);

        client.ReceivePacket(Wire.OpenReject(id, 99));
        var error = await Assert.ThrowsAsync<StreamOpenRejectedException>(() => openTask.WithDeadline("rejected OpenAsync with unknown wire reason"));
        Assert.Equal(StreamRejectReason.Other, error.Reason);
        Assert.Equal(id, error.StreamId);
        Assert.Equal("unknown-reason.example", error.TargetHost);
        Assert.Equal(80, error.TargetPort);
        Assert.Equal(0, serverOutbox.Count);
        await accepted.DisposeAsync();
    }

    [Fact]
    public async Task LocalStreamLimitFreesSlotOnStreamDispose()
    {
        var (client, clientOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Client, maxStreams: 1));
        var (server, serverOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Server, maxStreams: 2));
        await using var clientScope = client;
        await using var serverScope = server;

        var (firstClient, _) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox, "first.example", 81);
        await Assert.ThrowsAsync<StreamLimitException>(() => client.OpenAsync("second.example", 82).AsTask());
        Assert.Empty(clientOutbox.Drain());

        await firstClient.DisposeAsync();
        var resetPackets = ManualMux.DeliverAll(clientOutbox, server);
        var reset = Assert.Single(resetPackets);
        Assert.Equal(Wire.TypeReset, Wire.Type(reset));
        Assert.Equal((byte)StreamResetReason.Disposed, reset[Wire.HeaderSize]);

        var (secondClient, _) = await ManualMux.OpenAsync(client, clientOutbox, server, serverOutbox, "second.example", 82);
        Assert.NotEqual(firstClient.Id, secondClient.Id);
    }

    [Fact]
    public async Task ServerStreamLimitRejectsWithTooManyStreams()
    {
        await using var network = new FaultDatagramNetwork(seed: 4);
        await using var client = new StreamMux(p => network.Send(0, p), TestDefaults.Networked(StreamMuxRole.Client, maxStreams: 2, maxPendingAccepts: 2, rtoMs: 30));
        await using var server = new StreamMux(p => network.Send(1, p), TestDefaults.Networked(StreamMuxRole.Server, maxStreams: 1, maxPendingAccepts: 1, rtoMs: 30));
        network.Register(0, client);
        network.Register(1, server);

        var (firstClient, firstServer) = await ManualMux.OpenNetworkAsync(client, server, "first.example", 90);
        var error = await Assert.ThrowsAsync<StreamOpenRejectedException>(() =>
            client.OpenAsync("second.example", 91).AsTask().WithDeadline("second OpenAsync"));
        Assert.Equal(StreamRejectReason.TooManyStreams, error.Reason);
        Assert.Equal("second.example", error.TargetHost);
        Assert.Equal(91, error.TargetPort);

        await firstClient.WriteAsync(Encoding.UTF8.GetBytes("alive")).AsTask().WithDeadline("write");
        var buffer = new byte[8];
        int read = await firstServer.ReadAsync(buffer.AsMemory()).AsTask().WithDeadline("read");
        Assert.Equal("alive", Encoding.UTF8.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task PendingAcceptLimitRejectsWithServerBusy()
    {
        var (client, clientOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Client, maxStreams: 4, maxPendingAccepts: 4));
        var (server, serverOutbox) = ManualMux.Create(TestDefaults.Manual(StreamMuxRole.Server, maxStreams: 4, maxPendingAccepts: 1));
        await using var clientScope = client;
        await using var serverScope = server;

        var openOne = client.OpenAsync("one.example", 1).AsTask();
        server.ReceivePacket(Assert.Single(clientOutbox.Drain()));
        var openTwo = client.OpenAsync("two.example", 2).AsTask();
        server.ReceivePacket(Assert.Single(clientOutbox.Drain()));

        ManualMux.DeliverAll(serverOutbox, client);
        var error = await Assert.ThrowsAsync<StreamOpenRejectedException>(() => openTwo.WithDeadline("second OpenAsync"));
        Assert.Equal(StreamRejectReason.ServerBusy, error.Reason);
        Assert.Equal("two.example", error.TargetHost);
        Assert.Equal(2, error.TargetPort);

        var accepted = await server.AcceptStreamAsync().AsTask().WithDeadline("AcceptStreamAsync");
        Assert.Equal("one.example", accepted.TargetHost);
        accepted.AcceptOpen();
        ManualMux.DeliverAll(serverOutbox, client);
        var firstClient = await openOne.WithDeadline("first OpenAsync");
        Assert.Equal(accepted.Id, firstClient.Id);
    }
}
