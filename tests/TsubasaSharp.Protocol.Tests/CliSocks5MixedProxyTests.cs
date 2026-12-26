using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Carrier;
using TsubasaSharp.Crypto;
using TsubasaSharp.Socks5;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliSocks5MixedProxyTests
{
    private const string SampleText = "http-proxy-value";
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task RunSocks5Async_MixedListenerProxiesHttpAbsoluteFormAndConnectThroughRelay()
    {
        using var timeout = new CancellationTokenSource(EventTimeout);
        CancellationToken ct = timeout.Token;
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SampleText);
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        await using var httpTarget = new HttpStubServer();
        await using var echoTarget = new EchoStubServer();
        using var proxyCts = new CancellationTokenSource();
        var capture = new CaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture));
        try
        {
            JsonElement ready = await WaitForEventAsync(capture, "ready", null, ct);
            Assert.Equal(1, ready.GetProperty("v").GetInt32());
            Assert.Equal("socks5", ready.GetProperty("command").GetString());
            IPEndPoint listen = IPEndPoint.Parse(ready.GetProperty("listen").GetString()!);
            Assert.NotEqual(0, listen.Port);
            Assert.Equal($"127.0.0.1:{relayPort}", ready.GetProperty("server").GetString());
            AssertJsonPropertyNames(ready, "v", "event", "command", "listen", "server");

            // HTTP absolute-form GET through the mixed listener, relay and StreamMux to a loopback stub.
            string absoluteRequest =
                $"GET http://127.0.0.1:{httpTarget.Port}/hello?x=1 HTTP/1.1\r\n" +
                "Host: ignored.invalid\r\n" +
                "Proxy-Connection: keep-alive\r\n" +
                "Proxy-Authorization: Basic c2VjcmV0\r\n" +
                "Connection: keep-alive, X-Hop\r\n" +
                "X-Hop: drop-me\r\n" +
                "X-Custom: keep-me\r\n" +
                "\r\n";
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, listen.Port, ct);
                NetworkStream stream = client.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes(absoluteRequest), ct);
                string response = Encoding.Latin1.GetString(await ReadToEofAsync(stream, ct));
                Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
                Assert.EndsWith("hello", response);
            }

            string received = await httpTarget.RequestHead.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.StartsWith("GET /hello?x=1 HTTP/1.1\r\n", received);
            Assert.Contains($"Host: 127.0.0.1:{httpTarget.Port}\r\n", received);
            Assert.DoesNotContain("Proxy-Connection", received, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Proxy-Authorization", received, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("X-Hop", received, StringComparison.Ordinal);
            Assert.Contains("X-Custom: keep-me\r\n", received);
            Assert.Contains("Connection: close\r\n", received);

            // HTTP CONNECT tunnel through the same mixed listener, relay and StreamMux to an echo stub.
            byte[] tunnelPayload = new byte[4096];
            for (int i = 0; i < tunnelPayload.Length; i++) tunnelPayload[i] = (byte)((i * 29) + 11);
            using (var tunnel = new TcpClient())
            {
                await tunnel.ConnectAsync(IPAddress.Loopback, listen.Port, ct);
                NetworkStream stream = tunnel.GetStream();
                string connect =
                    $"CONNECT 127.0.0.1:{echoTarget.Port} HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{echoTarget.Port}\r\n" +
                    "Proxy-Authorization: Basic c2VjcmV0\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(connect), ct);
                string connectHead = Encoding.Latin1.GetString(
                    await ReadUntilAsync(stream, "\r\n\r\n"u8.ToArray(), ct));
                Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", connectHead);
                await stream.WriteAsync(tunnelPayload, ct);
                byte[] echoed = new byte[tunnelPayload.Length];
                await stream.ReadExactlyAsync(echoed, ct);
                Assert.Equal(tunnelPayload, echoed);

                tunnel.Client.Shutdown(SocketShutdown.Send);
                var one = new byte[1];
                Assert.Equal(0, await stream.ReadAsync(one, ct));
            }

            await WaitForEventAsync(
                capture, "stats",
                root => root.GetProperty("totalConnections").GetInt64() == 2 &&
                        root.GetProperty("activeConnections").GetInt64() == 0,
                ct);

            proxyCts.Cancel();
            Assert.Equal(0, await proxyTask.WaitAsync(TimeSpan.FromSeconds(20), ct));
            List<JsonElement> events = ParseEvents(capture.Text);
            Assert.Equal("ready", EventName(events[0]));
            Assert.Equal("stats", EventName(events[1]));
            Assert.Equal("stopped", EventName(events[^1]));
            JsonElement finalStats = events[^2];
            Assert.Equal("stats", EventName(finalStats));
            Assert.Equal(0, finalStats.GetProperty("activeConnections").GetInt64());
            Assert.Equal(2, finalStats.GetProperty("totalConnections").GetInt64());
            Assert.True(finalStats.GetProperty("bytesUp").GetInt64() >= tunnelPayload.Length, finalStats.ToString());
            Assert.True(finalStats.GetProperty("bytesDown").GetInt64() >= tunnelPayload.Length + 5, finalStats.ToString());
            AssertJsonPropertyNames(finalStats, "v", "event", "timestampMs", "activeConnections", "totalConnections", "bytesUp", "bytesDown");

            List<JsonElement> connectionEvents = events.Where(root => EventName(root) == "connection").ToList();
            Assert.NotEmpty(connectionEvents);
            foreach (JsonElement connection in connectionEvents)
            {
                Assert.Equal(1, connection.GetProperty("v").GetInt32());
                Assert.True(connection.GetProperty("id").GetInt64() > 0);
                AssertJsonPropertyNames(connection, "v", "event", "id", "protocol", "targetHost", "targetPort",
                    "connectedAtMs", "closedAtMs", "bytesUp", "bytesDown", "state", "error");
            }
            int lastConnectionIndex = events.FindLastIndex(root => EventName(root) == "connection");
            Assert.True(lastConnectionIndex >= 0 && lastConnectionIndex < events.Count - 2);
            List<JsonElement> latestRows = connectionEvents
                .GroupBy(root => root.GetProperty("id").GetInt64())
                .Select(group => group.Last())
                .ToList();
            Assert.Equal(2, latestRows.Count);
            Assert.All(latestRows, row =>
            {
                Assert.Equal("closed", row.GetProperty("state").GetString());
                Assert.Equal(JsonValueKind.Null, row.GetProperty("error").ValueKind);
                Assert.True(row.GetProperty("closedAtMs").GetInt64() >= row.GetProperty("connectedAtMs").GetInt64());
            });
            JsonElement plainRow = Assert.Single(latestRows, row => row.GetProperty("protocol").GetString() == "http-plain");
            Assert.Equal("127.0.0.1", plainRow.GetProperty("targetHost").GetString());
            Assert.Equal(httpTarget.Port, plainRow.GetProperty("targetPort").GetInt32());
            Assert.True(plainRow.GetProperty("bytesDown").GetInt64() >= 5);
            JsonElement connectRow = Assert.Single(latestRows, row => row.GetProperty("protocol").GetString() == "http-connect");
            Assert.Equal("127.0.0.1", connectRow.GetProperty("targetHost").GetString());
            Assert.Equal(echoTarget.Port, connectRow.GetProperty("targetPort").GetInt32());
            Assert.True(connectRow.GetProperty("bytesUp").GetInt64() >= tunnelPayload.Length);
            Assert.True(connectRow.GetProperty("bytesDown").GetInt64() >= tunnelPayload.Length);
            Assert.Equal(finalStats.GetProperty("bytesUp").GetInt64(), latestRows.Sum(row => row.GetProperty("bytesUp").GetInt64()));
            Assert.Equal(finalStats.GetProperty("bytesDown").GetInt64(), latestRows.Sum(row => row.GetProperty("bytesDown").GetInt64()));
            string connectionWire = string.Join("\n", connectionEvents.Select(row => row.GetRawText()));
            Assert.DoesNotContain("Proxy-Authorization", connectionWire, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("c2VjcmV0", connectionWire, StringComparison.Ordinal);
            Assert.DoesNotContain("/hello", connectionWire, StringComparison.Ordinal);
            Assert.DoesNotContain("keep-me", connectionWire, StringComparison.Ordinal);
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            relayCts.Cancel();
            await WaitQuietlyAsync(relayTask);
        }
    }

    [Fact]
    public async Task RunSocks5Async_RelayNotYetListening_RetriesTransientUdpErrorsUntilReady()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        CancellationToken ct = timeout.Token;
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SampleText);
        using var proxyCts = new CancellationTokenSource();
        var capture = new CaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture));
        using var relayCts = new CancellationTokenSource();
        Task<int>? relayTask = null;
        try
        {
            // Give the first handshake at least one chance to hit the unbound UDP port. On Linux this
            // arrives as ECONNREFUSED on the next receive (Windows: WSAECONNRESET); the engine must keep
            // retrying instead of exiting before its local proxy can announce ready.
            await Task.Delay(750, ct);
            Assert.False(proxyTask.IsCompleted, "the local engine exited while the relay was not yet listening");
            relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));

            JsonElement ready = await WaitForEventAsync(capture, "ready", null, ct);
            Assert.Equal("socks5", ready.GetProperty("command").GetString());
            IPEndPoint listen = IPEndPoint.Parse(ready.GetProperty("listen").GetString()!);
            Assert.NotEqual(0, listen.Port);
            Assert.Equal($"127.0.0.1:{relayPort}", ready.GetProperty("server").GetString());
            Assert.False(proxyTask.IsCompleted);
        }
        finally
        {
            proxyCts.Cancel();
            await WaitQuietlyAsync(proxyTask);
            if (relayTask is not null)
            {
                relayCts.Cancel();
                await WaitQuietlyAsync(relayTask);
            }
        }
    }

    [Fact]
    public void Parse_HttpCommandDefaultsToHttpOnlyAndAutoCarrier()
    {
        RunOptions options = CommandLine.Parse([
            "http", "--listen", "127.0.0.1:8080", "--server", "127.0.0.1:42000", "--password", "proxy-mode-value"]);
        Assert.Equal("http", options.Command);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 8080), options.Listen);
        Assert.Equal(ProxyProtocolMode.HttpOnly, options.Protocol);
        Assert.Equal(CarrierSelectionMode.Auto, options.Carrier);
        Assert.False(options.SystemProxy);
    }

    [Fact]
    public void Parse_Socks5KeepsMixedDefaultAndProtocolAndLocalAuthAreSelectable()
    {
        RunOptions socks5 = CommandLine.Parse([
            "socks5", "--listen", "[::1]:1080", "--server", "[::1]:42000", "--password", "proxy-mode-value"]);
        Assert.Equal(new IPEndPoint(IPAddress.IPv6Loopback, 1080), socks5.Listen);
        Assert.Equal(ProxyProtocolMode.Mixed, socks5.Protocol);

        RunOptions mixed = CommandLine.Parse([
            "http", "--listen", "127.0.0.1:0", "--server", "127.0.0.1:42000",
            "--password", "proxy-mode-value", "--protocol", "mixed",
            "--proxy-username", "alice", "--proxy-passphrase", "local-proxy-value"]);
        Assert.Equal(ProxyProtocolMode.Mixed, mixed.Protocol);
        Assert.Equal(0, mixed.Listen.Port);
        Assert.Equal("alice", mixed.ProxyUsername);
        Assert.Equal("local-proxy-value", mixed.ProxyPassphrase);

        RunOptions socks5Only = CommandLine.Parse([
            "socks5", "--listen", "127.0.0.1:1080", "--server", "127.0.0.1:42000", "--password", "proxy-mode-value",
            "--protocol", "socks5", "--system-proxy"]);
        Assert.Equal(ProxyProtocolMode.Socks5Only, socks5Only.Protocol);
        Assert.True(socks5Only.SystemProxy);
    }

    [Theory]
    [InlineData("ftp", false, false)]
    [InlineData("http", true, false)]
    [InlineData("mixed", false, true)]
    public void Parse_RejectsInvalidProtocolOrLocalAuthCombination(string mode, bool withUsername, bool usernameOnly)
    {
        var args = new List<string> {
            "http", "--server", "127.0.0.1:42000", "--password", "proxy-mode-value", "--protocol", mode };
        if (withUsername)
        {
            args.Add("--proxy-username");
            args.Add("alice");
            args.Add("--proxy-passphrase");
            args.Add("local-proxy-value");
        }
        if (usernameOnly)
        {
            args.Add("--proxy-username");
            args.Add("alice");
        }
        Assert.Throws<CommandLineException>(() => CommandLine.Parse(args.ToArray()));
    }

    [Fact]
    public async Task RunSocks5Async_HttpOnlyCommand_AnnouncesHttpAndAcceptsOnlyHttp()
    {
        using var timeout = new CancellationTokenSource(EventTimeout);
        CancellationToken ct = timeout.Token;
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk("http-only-command-value");
        using var relayCts = new CancellationTokenSource();
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, relayCts.Token));
        await using var httpTarget = new HttpStubServer();
        using var proxyCts = new CancellationTokenSource();
        var capture = new CaptureStream();
        Task<int> proxyTask = Task.Run(() => StreamRelayRuntime.RunSocks5Async(
            new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, relayPort), psk,
            proxyCts.Token, obfs: null, control: true, controlStream: capture,
            protocol: ProxyProtocolMode.HttpOnly, commandName: "http"));
        try
        {
            JsonElement ready = await WaitForEventAsync(capture, "ready", null, ct);
            Assert.Equal("http", ready.GetProperty("command").GetString());
            IPEndPoint listen = IPEndPoint.Parse(ready.GetProperty("listen").GetString()!);
            string absoluteRequest =
                $"GET http://127.0.0.1:{httpTarget.Port}/mode?x=1 HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{httpTarget.Port}\r\nConnection: close\r\n\r\n";
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, listen.Port, ct);
                NetworkStream stream = client.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes(absoluteRequest), ct);
                string response = Encoding.Latin1.GetString(await ReadToEofAsync(stream, ct));
                Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
                Assert.EndsWith("hello", response);
            }
            string received = await httpTarget.RequestHead.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.StartsWith("GET /mode?x=1 HTTP/1.1\r\n", received);

            using (var socksClient = new TcpClient())
            {
                await socksClient.ConnectAsync(IPAddress.Loopback, listen.Port, ct);
                NetworkStream stream = socksClient.GetStream();
                await stream.WriteAsync(new byte[] { 5, 1, 0 }, ct);
                using var greetingTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                greetingTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var reply = new byte[512];
                int read;
                try
                {
                    read = await stream.ReadAsync(reply, greetingTimeout.Token);
                }
                catch (OperationCanceledException) when (greetingTimeout.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    read = 0;
                }
                if (read > 0)
                    Assert.StartsWith("HTTP/1.1 400", Encoding.Latin1.GetString(reply, 0, read));
            }
            Assert.False(proxyTask.IsCompleted);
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

    [Fact]
    public async Task RunSocks5Async_Socks5OnlyWithSystemProxy_RejectsBeforeConnecting()
    {
        using var timeout = new CancellationTokenSource(EventTimeout);
        byte[] psk = PasswordKeyDerivation.DerivePsk("socks-only-system-value");
        CliOperationException error = await Assert.ThrowsAsync<CliOperationException>(() =>
            StreamRelayRuntime.RunSocks5Async(
                new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, 9), psk,
                timeout.Token, control: false, controlStream: null, systemProxy: true,
                protocol: ProxyProtocolMode.Socks5Only, commandName: "socks5"));
        Assert.Contains("HTTP-capable", error.Message);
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

    private static void AssertJsonPropertyNames(JsonElement element, params string[] expected)
    {
        string[] actual = element.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        string[] wanted = expected.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(wanted, actual);
    }

    private static async Task<byte[]> ReadToEofAsync(NetworkStream stream, CancellationToken ct)
    {
        using var received = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) return received.ToArray();
            received.Write(buffer, 0, read);
        }
    }

    private static async Task<byte[]> ReadUntilAsync(NetworkStream stream, ReadOnlyMemory<byte> delimiter, CancellationToken ct)
    {
        var collected = new List<byte>(256);
        var one = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("The proxy closed before the expected delimiter.");
            collected.Add(one[0]);
            if (collected.Count >= delimiter.Length)
            {
                int offset = collected.Count - delimiter.Length;
                bool match = true;
                for (int i = 0; i < delimiter.Length; i++)
                {
                    if (collected[offset + i] != delimiter.Span[i])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return collected.ToArray();
            }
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

    private sealed class HttpStubServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource<string> _requestHead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _acceptTask;

        public HttpStubServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint!).Port;
            _acceptTask = Task.Run(AcceptOnceAsync);
        }

        public int Port { get; }

        public Task<string> RequestHead => _requestHead.Task;

        private async Task AcceptOnceAsync()
        {
            try
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                NetworkStream stream = client.GetStream();
                byte[] head = await ReadHeadAsync(stream, _cts.Token).ConfigureAwait(false);
                _requestHead.TrySetResult(Encoding.Latin1.GetString(head));
                byte[] response = Encoding.Latin1.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello");
                await stream.WriteAsync(response, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                try { client.Client.Shutdown(SocketShutdown.Send); } catch (SocketException) { }
            }
            catch (OperationCanceledException)
            {
                _requestHead.TrySetCanceled();
            }
            catch (ObjectDisposedException)
            {
                _requestHead.TrySetCanceled();
            }
            catch (Exception ex)
            {
                _requestHead.TrySetException(ex);
            }
        }

        private static async Task<byte[]> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
        {
            using var collected = new MemoryStream();
            var one = new byte[1];
            while (true)
            {
                int read = await stream.ReadAsync(one, ct).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("The peer closed before the request head ended.");
                collected.WriteByte(one[0]);
                byte[] buffer = collected.GetBuffer();
                int length = (int)collected.Length;
                if (length >= 4 &&
                    buffer[length - 4] == (byte)'\r' && buffer[length - 3] == (byte)'\n' &&
                    buffer[length - 2] == (byte)'\r' && buffer[length - 1] == (byte)'\n')
                {
                    return collected.ToArray();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await WaitQuietlyAsync(_acceptTask).ConfigureAwait(false);
            _cts.Dispose();
        }
    }

    private sealed class EchoStubServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public EchoStubServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint!).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException)
                {
                    if (_cts.IsCancellationRequested) break;
                    continue;
                }
                _ = Task.Run(() => EchoAsync(client));
            }
        }

        private async Task EchoAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    byte[] buffer = new byte[8192];
                    while (true)
                    {
                        int read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                        if (read == 0) return;
                        await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            await WaitQuietlyAsync(_acceptLoop).ConfigureAwait(false);
            _cts.Dispose();
        }
    }
}
