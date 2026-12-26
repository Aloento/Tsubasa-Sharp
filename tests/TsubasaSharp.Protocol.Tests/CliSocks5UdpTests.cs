using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliSocks5UdpTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task RunSocks5Async_UdpAssociate_EchoesThroughRelayRejectsFragmentsAndTearsDown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken ct = timeout.Token;
        byte[] psk = PasswordKeyDerivation.DerivePsk("socks5-udp-e2e-value");
        int relayPort = GetFreeUdpPort();
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort),
            psk,
            relayCts.Token,
            relayDatagramOptions: new RelayDatagramServerOptions { AllowLoopbackTargets = true }));
        await using UdpEchoTarget echo4 = UdpEchoTarget.Start(AddressFamily.InterNetwork);
        await using UdpEchoTarget? echo6 = Socket.OSSupportsIPv6 ? UdpEchoTarget.Start(AddressFamily.InterNetworkV6) : null;
        using var proxyCts = new CancellationTokenSource();
        var capture = new CaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0),
            new IPEndPoint(IPAddress.Loopback, relayPort),
            psk,
            proxyCts.Token,
            control: true,
            controlStream: capture));
        try
        {
            JsonElement ready = await WaitForEventAsync(capture, "ready", null, ct);
            IPEndPoint listen = IPEndPoint.Parse(ready.GetProperty("listen").GetString()!);
            Assert.Equal("socks5", ready.GetProperty("command").GetString());

            using var control = new TcpClient();
            await control.ConnectAsync(listen, ct);
            NetworkStream stream = control.GetStream();
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
            byte[] greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, ct);
            Assert.Equal(new byte[] { 0x05, 0x00 }, greeting);

            await stream.WriteAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
            byte[] reply = new byte[10];
            await stream.ReadExactlyAsync(reply, ct);
            Assert.Equal(0x05, reply[0]);
            Assert.Equal(0x00, reply[1]);
            Assert.Equal(0x00, reply[2]);
            Assert.Equal(0x01, reply[3]);
            var relay = new IPEndPoint(new IPAddress(reply.AsSpan(4, 4)), (reply[8] << 8) | reply[9]);
            Assert.NotEqual(0, relay.Port);

            using Socket udp = CreateUdpSocket(IPAddress.Loopback);
            byte[] payload4 = new byte[1500];
            for (int i = 0; i < payload4.Length; i++) payload4[i] = (byte)((i * 31) + 7);
            byte[] datagram4 = UdpRequest(0x01, IPAddress.Loopback.GetAddressBytes(), echo4.Port, payload4);
            byte[] response4 = await RoundTripAsync(udp, relay, datagram4, ct);
            Assert.Equal(0x01, response4[3]);
            Assert.Equal(IPAddress.Loopback.GetAddressBytes(), response4.AsSpan(4, 4).ToArray());
            Assert.Equal(echo4.Port, (response4[8] << 8) | response4[9]);
            Assert.Equal(payload4, response4.AsSpan(10).ToArray());

            byte[] payloadDomain = "udp-through-relay-and-socks5"u8.ToArray();
            byte[] domain = "127.0.0.1"u8.ToArray();
            byte[] domainField = new byte[1 + domain.Length];
            domainField[0] = (byte)domain.Length;
            domain.CopyTo(domainField, 1);
            byte[] datagramDomain = UdpRequest(0x03, domainField, echo4.Port, payloadDomain);
            byte[] responseDomain = await RoundTripAsync(udp, relay, datagramDomain, ct);
            Assert.Equal(0x03, responseDomain[3]);
            Assert.Equal(domainField, responseDomain.AsSpan(4, domainField.Length).ToArray());
            int portOffset = 4 + domainField.Length;
            Assert.Equal(echo4.Port, (responseDomain[portOffset] << 8) | responseDomain[portOffset + 1]);
            Assert.Equal(payloadDomain, responseDomain.AsSpan(portOffset + 2).ToArray());

            if (echo6 is not null)
            {
                byte[] payload6 = new byte[777];
                Array.Fill(payload6, (byte)0x5A);
                byte[] datagram6 = UdpRequest(0x04, IPAddress.IPv6Loopback.GetAddressBytes(), echo6.Port, payload6);
                byte[] response6 = await RoundTripAsync(udp, relay, datagram6, ct);
                Assert.Equal(0x04, response6[3]);
                Assert.Equal(IPAddress.IPv6Loopback.GetAddressBytes(), response6.AsSpan(4, 16).ToArray());
                Assert.Equal(echo6.Port, (response6[20] << 8) | response6[21]);
                Assert.Equal(payload6, response6.AsSpan(22).ToArray());
            }

            byte[] fragmented = UdpRequest(0x01, IPAddress.Loopback.GetAddressBytes(), echo4.Port, new byte[] { 1, 2, 3 });
            fragmented[2] = 1;
            await udp.SendToAsync(fragmented, SocketFlags.None, relay, ct);
            Assert.Null(await TryReceiveAsync(udp, TimeSpan.FromMilliseconds(300), ct));

            // The association remains usable after the rejected fragment.
            byte[] finalPayload = new byte[] { 9, 8, 7, 6 };
            byte[] finalResponse = await RoundTripAsync(udp, relay, UdpRequest(0x01, IPAddress.Loopback.GetAddressBytes(), echo4.Port, finalPayload), ct);
            Assert.Equal(finalPayload, finalResponse.AsSpan(10).ToArray());

            stream.Dispose();
            control.Dispose();
            await WaitForEventAsync(capture, "stats",
                root => root.GetProperty("totalConnections").GetInt64() >= 1 &&
                        root.GetProperty("activeConnections").GetInt64() == 0,
                ct);

            await udp.SendToAsync(UdpRequest(0x01, IPAddress.Loopback.GetAddressBytes(), echo4.Port, new byte[] { 4, 5 }), SocketFlags.None, relay, ct);
            Assert.Null(await TryReceiveAsync(udp, TimeSpan.FromMilliseconds(300), ct));

            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(TimeSpan.FromSeconds(20), ct));
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    private static byte[] UdpRequest(byte addressType, byte[] addressField, int port, byte[] payload)
    {
        var datagram = new byte[4 + addressField.Length + 2 + payload.Length];
        datagram[3] = addressType;
        addressField.CopyTo(datagram, 4);
        int offset = 4 + addressField.Length;
        datagram[offset] = (byte)(port >> 8);
        datagram[offset + 1] = (byte)port;
        payload.CopyTo(datagram, offset + 2);
        return datagram;
    }

    private static async Task<byte[]> RoundTripAsync(Socket udp, IPEndPoint relay, byte[] datagram, CancellationToken ct)
    {
        await udp.SendToAsync(datagram, SocketFlags.None, relay, ct);
        byte[] response = await ReceiveAsync(udp, ct);
        Assert.True(response.Length >= 4 && response[0] == 0 && response[1] == 0 && response[2] == 0);
        return response;
    }

    private static async Task<byte[]> ReceiveAsync(Socket udp, CancellationToken ct)
    {
        var buffer = new byte[65535];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        SocketReceiveFromResult received = await udp.ReceiveFromAsync(buffer, SocketFlags.None, any, ct);
        return buffer[..received.ReceivedBytes];
    }

    private static async Task<byte[]?> TryReceiveAsync(Socket udp, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await ReceiveAsync(udp, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset && !ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static Socket CreateUdpSocket(IPAddress address)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(address, 0));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static async Task WaitQuietlyAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static string EventName(JsonElement element)
        => element.TryGetProperty("event", out JsonElement value) ? value.GetString() ?? string.Empty : string.Empty;

    private static List<JsonElement> ParseEvents(string text)
    {
        var events = new List<JsonElement>();
        int start = 0;
        while (true)
        {
            int newline = text.IndexOf('\n', start);
            if (newline < 0) break;
            string line = text[start..newline];
            start = newline + 1;
            if (line.Length == 0) continue;
            using JsonDocument doc = JsonDocument.Parse(line);
            events.Add(doc.RootElement.Clone());
        }
        return events;
    }

    private static async Task<JsonElement> WaitForEventAsync(CaptureStream capture, string eventName, Func<JsonElement, bool>? predicate, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            foreach (JsonElement root in ParseEvents(capture.Text))
            {
                if (EventName(root) == eventName && (predicate is null || predicate(root)))
                    return root;
            }
            if (stopwatch.Elapsed >= EventTimeout)
                throw new TimeoutException($"timed out waiting for control event '{eventName}':\n{capture.Text}");
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
    }

    private sealed class CaptureStream : Stream
    {
        private readonly object _sync = new();
        private readonly MemoryStream _buffer = new();

        public string Text
        {
            get
            {
                lock (_sync) return Encoding.UTF8.GetString(_buffer.GetBuffer(), 0, (int)_buffer.Length);
            }
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_sync) _buffer.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_sync) _buffer.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UdpEchoTarget : IAsyncDisposable
    {
        private readonly Socket _socket;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        private UdpEchoTarget(Socket socket)
        {
            _socket = socket;
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            _loop = EchoLoopAsync();
        }

        public int Port { get; }

        public static UdpEchoTarget Start(AddressFamily family)
        {
            var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                IPAddress address = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
                socket.Bind(new IPEndPoint(address, 0));
                return new UdpEchoTarget(socket);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private async Task EchoLoopAsync()
        {
            var buffer = new byte[65535];
            EndPoint any = _socket.AddressFamily == AddressFamily.InterNetworkV6
                ? new IPEndPoint(IPAddress.IPv6Any, 0)
                : new IPEndPoint(IPAddress.Any, 0);
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    SocketReceiveFromResult received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
                    await _socket.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, received.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _socket.Dispose();
            try { await _loop.ConfigureAwait(false); } catch (Exception) { }
            _cts.Dispose();
        }
    }
}
