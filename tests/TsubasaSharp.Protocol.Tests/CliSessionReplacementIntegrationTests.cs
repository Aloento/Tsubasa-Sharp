using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Cli;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliSessionReplacementIntegrationTests
{
    private static readonly byte[] Psk = TestData.Fill(0x44, 32);

    [Fact]
    public async Task NewSessionPlacement_AdoptsOldUpstreamSocketForFirstAndLaterDatagrams()
    {
        // The deadline covers process-wide test scheduling as well as this loopback exchange.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serverEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        using var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        upstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamEndpoint = (IPEndPoint)upstream.LocalEndPoint!;
        var upstreamSources = new ConcurrentQueue<IPEndPoint>();
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task echo = EchoLoopAsync(upstream, upstreamSources, runCts.Token);
        Task<int> server = ServerRuntime.RunAsync(serverEndpoint, upstreamEndpoint, Psk, runCts.Token);
        try
        {
            using var oldWire = Connect(serverEndpoint);
            using Session oldSession = await HandshakeAsync(oldWire, timeout.Token);
            byte[] first = "before-replacement"u8.ToArray();
            oldWire.Send(oldSession.Send(TunnelFrameCodec.BuildData(first, 0), 0));
            Assert.Equal(first, await ReceiveDataAsync(oldWire, oldSession, first, timeout.Token));
            Assert.True(upstreamSources.TryDequeue(out IPEndPoint? oldUpstreamSource));

            using var newWire = Connect(serverEndpoint);
            using Session newSession = await HandshakeAsync(newWire, timeout.Token);
            Assert.NotEqual(oldSession.SessionId, newSession.SessionId);

            byte[] proof = SessionMobility.BuildPlacePayload(oldSession, newSession.SessionId);
            TunnelField placement = SessionFieldCodec.EncodeInPlaceOfDeclaration(1, proof);
            byte[] second = "first-on-new-session"u8.ToArray();
            byte[] frame = TunnelFrameCodec.BuildData(second, 0, fields: FieldCodec.EncodeField(placement.Tag, placement.Value));
            newWire.Send(newSession.Send(frame, 0));

            Assert.Equal(second, await ReceiveDataAsync(newWire, newSession, second, timeout.Token));
            Assert.True(upstreamSources.TryDequeue(out IPEndPoint? secondSource));
            Assert.Equal(oldUpstreamSource, secondSource);

            byte[] third = "second-on-new-session"u8.ToArray();
            newWire.Send(newSession.Send(TunnelFrameCodec.BuildData(third, 1), 0));
            Assert.Equal(third, await ReceiveDataAsync(newWire, newSession, third, timeout.Token));
            Assert.True(upstreamSources.TryDequeue(out IPEndPoint? thirdSource));
            Assert.Equal(oldUpstreamSource, thirdSource);

            oldWire.Send(oldSession.Send(TunnelFrameCodec.BuildData("stale-old-session"u8.ToArray(), 1), 0));
            await Task.Delay(150, timeout.Token);
            Assert.False(upstreamSources.TryDequeue(out _));
        }
        finally
        {
            runCts.Cancel();
            try { await Task.WhenAll(server, echo); }
            catch (OperationCanceledException) { }
        }
        Assert.Equal(0, await server);
    }

    [Fact]
    public async Task ForgedPlacement_IsRejectedAndLeavesOldSessionIntact()
    {
        // Under parallel solution tests a short overall deadline can expire between two successful
        // loopback handshakes even though each isolated exchange completes in milliseconds.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serverEndpoint = new IPEndPoint(IPAddress.Loopback, GetFreeUdpPort());
        using var upstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        upstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamEndpoint = (IPEndPoint)upstream.LocalEndPoint!;
        var upstreamSources = new ConcurrentQueue<IPEndPoint>();
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task echo = EchoLoopAsync(upstream, upstreamSources, runCts.Token);
        Task<int> server = ServerRuntime.RunAsync(serverEndpoint, upstreamEndpoint, Psk, runCts.Token);
        try
        {
            using var oldWire = Connect(serverEndpoint);
            using Session oldSession = await HandshakeAsync(oldWire, timeout.Token);
            byte[] first = "old-session-setup"u8.ToArray();
            oldWire.Send(oldSession.Send(TunnelFrameCodec.BuildData(first, 0), 0));
            Assert.Equal(first, await ReceiveDataAsync(oldWire, oldSession, first, timeout.Token));
            Assert.True(upstreamSources.TryDequeue(out IPEndPoint? oldUpstreamSource));

            using var newWire = Connect(serverEndpoint);
            using Session newSession = await HandshakeAsync(newWire, timeout.Token);
            byte[] forgedProof = SessionMobility.BuildPlacePayload(oldSession, newSession.SessionId + 1);
            TunnelField placement = SessionFieldCodec.EncodeInPlaceOfDeclaration(1, forgedProof);
            byte[] rejected = "forged-placement-payload"u8.ToArray();
            byte[] frame = TunnelFrameCodec.BuildData(rejected, 0, fields: FieldCodec.EncodeField(placement.Tag, placement.Value));
            newWire.Send(newSession.Send(frame, 0));
            Assert.Equal(rejected, await ReceiveDataAsync(newWire, newSession, rejected, timeout.Token));
            Assert.True(upstreamSources.TryDequeue(out IPEndPoint? newUpstreamSource));
            Assert.NotEqual(oldUpstreamSource, newUpstreamSource);

            byte[] later = "old-session-still-alive"u8.ToArray();
            oldWire.Send(oldSession.Send(TunnelFrameCodec.BuildData(later, 0), 0));
            Assert.Equal(later, await ReceiveDataAsync(oldWire, oldSession, later, timeout.Token));
            Assert.True(upstreamSources.TryDequeue(out IPEndPoint? laterSource));
            Assert.Equal(oldUpstreamSource, laterSource);
        }
        finally
        {
            runCts.Cancel();
            try { await Task.WhenAll(server, echo); }
            catch (OperationCanceledException) { }
        }
        Assert.Equal(0, await server);
    }

    private static Socket Connect(IPEndPoint serverEndpoint)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(serverEndpoint);
        return socket;
    }

    private static async Task<Session> HandshakeAsync(Socket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[4096];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var initiator = new HandshakeInitiator(Psk, ProtocolConstants.Version, ProtocolConstants.Version, 0);
            try
            {
                socket.Send(initiator.CreateInit());
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromMilliseconds(250));
                int received = await socket.ReceiveAsync(buffer, SocketFlags.None, attempt.Token);
                HandshakeInitiatorResult result = initiator.Finish(buffer.AsSpan(0, received));
                if (result.Succeeded && result.Session is not null) return result.Session;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused)
            {
            }
        }
    }

    private static async Task<byte[]> ReceiveDataAsync(Socket socket, Session session, byte[] expected, CancellationToken ct)
    {
        byte[] buffer = new byte[65535];
        while (true)
        {
            int received = await socket.ReceiveAsync(buffer, SocketFlags.None, ct);
            SessionOpenResult opened = session.Open(buffer.AsSpan(0, received));
            if (!opened.Success || opened.Plaintext is null) continue;
            ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext);
            if (!parsed.Success || parsed.Frame is not { } frame) continue;
            if (frame.Type == (byte)TunnelFrameType.Data && frame.Data.AsSpan().SequenceEqual(expected))
                return frame.Data;
        }
    }

    private static async Task EchoLoopAsync(Socket socket, ConcurrentQueue<IPEndPoint> sources, CancellationToken ct)
    {
        byte[] buffer = new byte[65535];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult result = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), ct);
                sources.Enqueue((IPEndPoint)result.RemoteEndPoint);
                await socket.SendToAsync(buffer.AsMemory(0, result.ReceivedBytes), SocketFlags.None, result.RemoteEndPoint, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (SocketException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static int GetFreeUdpPort()
    {
        // Avoid handing back an ephemeral port that another parallel test runtime can immediately reuse.
        for (int attempt = 0; attempt < 256; attempt++)
        {
            int candidate = Random.Shared.Next(20000, 32700);
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, candidate));
                return candidate;
            }
            catch (SocketException)
            {
            }
        }
        throw new InvalidOperationException("Could not reserve a UDP test port.");
    }
}
