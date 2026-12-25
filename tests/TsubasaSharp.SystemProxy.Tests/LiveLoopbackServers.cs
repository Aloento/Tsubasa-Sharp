using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.SystemProxy.Tests;

/// <summary>
/// Minimal loopback HTTP target for the opt-in live test. Each GET receives the configured body and the
/// request target is recorded, so the test can prove the local proxy actually forwarded the request.
/// </summary>
internal sealed class LiveLoopbackHttpTarget : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ConcurrentDictionary<int, Task> _active = new();
    private readonly Task _acceptLoop;
    private readonly string _body;

    public LiveLoopbackHttpTarget(string body)
    {
        _body = body;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public ConcurrentQueue<string> RequestTargets { get; } = new();

    private async Task AcceptLoopAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            Track(Task.Run(() => ServeAsync(client)));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var head = await LiveLoopbackHttp.ReadRequestHeadAsync(stream, _cancellation.Token).ConfigureAwait(false);
                if (head is null)
                {
                    return;
                }

                var requestLine = head.Split("\r\n", 2)[0];
                var parts = requestLine.Split(' ');
                if (parts.Length >= 2)
                {
                    RequestTargets.Enqueue(parts[1]);
                }

                var body = Encoding.UTF8.GetBytes(_body);
                var responseHead =
                    "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: "
                    + body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(responseHead), _cancellation.Token).ConfigureAwait(false);
                await stream.WriteAsync(body, _cancellation.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private void Track(Task task)
    {
        _active[task.Id] = task;
        _ = task.ContinueWith(
            (completed, state) => ((ConcurrentDictionary<int, Task>)state!).TryRemove(completed.Id, out _),
            _active,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task DrainAsync()
    {
        try
        {
            await Task.WhenAll(_active.Values).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        await DrainAsync().ConfigureAwait(false);
        _cancellation.Dispose();
    }
}

/// <summary>
/// Minimal loopback forward proxy for the opt-in live test. It records the absolute-form request line a
/// WinINet client sends, forwards a plain origin-form GET to the local target, and relays the response.
/// This is test scaffolding, not production proxy code.
/// </summary>
internal sealed class LiveLoopbackForwardProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ConcurrentDictionary<int, Task> _active = new();
    private readonly Task _acceptLoop;
    private readonly int _targetPort;

    public LiveLoopbackForwardProxy(int targetPort)
    {
        _targetPort = targetPort;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public ConcurrentQueue<string> RequestLines { get; } = new();

    private async Task AcceptLoopAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            Track(Task.Run(() => ServeAsync(client)));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var clientStream = client.GetStream();
                var head = await LiveLoopbackHttp.ReadRequestHeadAsync(clientStream, _cancellation.Token).ConfigureAwait(false);
                if (head is null)
                {
                    return;
                }

                var requestLine = head.Split("\r\n", 2)[0];
                RequestLines.Enqueue(requestLine);
                var parts = requestLine.Split(' ');
                if (parts.Length < 3 ||
                    !Uri.TryCreate(parts[1], UriKind.Absolute, out var uri) ||
                    uri.Scheme != Uri.UriSchemeHttp)
                {
                    var bad = "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await clientStream.WriteAsync(Encoding.ASCII.GetBytes(bad), _cancellation.Token).ConfigureAwait(false);
                    return;
                }

                using var upstream = new TcpClient();
                await upstream.ConnectAsync(IPAddress.Loopback, _targetPort, _cancellation.Token).ConfigureAwait(false);
                var upstreamStream = upstream.GetStream();
                var forwardedHead =
                    parts[0] + " " + uri.PathAndQuery + " " + parts[2] + "\r\nHost: " + uri.Authority +
                    "\r\nConnection: close\r\n\r\n";
                await upstreamStream.WriteAsync(Encoding.ASCII.GetBytes(forwardedHead), _cancellation.Token).ConfigureAwait(false);
                await upstreamStream.FlushAsync(_cancellation.Token).ConfigureAwait(false);

                var buffer = new byte[8192];
                while (true)
                {
                    var read = await upstreamStream.ReadAsync(buffer, _cancellation.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await clientStream.WriteAsync(buffer.AsMemory(0, read), _cancellation.Token).ConfigureAwait(false);
                }

                await clientStream.FlushAsync(_cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private void Track(Task task)
    {
        _active[task.Id] = task;
        _ = task.ContinueWith(
            (completed, state) => ((ConcurrentDictionary<int, Task>)state!).TryRemove(completed.Id, out _),
            _active,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task DrainAsync()
    {
        try
        {
            await Task.WhenAll(_active.Values).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        await DrainAsync().ConfigureAwait(false);
        _cancellation.Dispose();
    }
}

internal static class LiveLoopbackHttp
{
    /// <summary>Reads a request head up to and including the blank line that terminates it.</summary>
    public static async Task<string?> ReadRequestHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        using var collected = new MemoryStream();
        while (collected.Length < 64 * 1024)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return collected.Length == 0 ? null : Encoding.ASCII.GetString(collected.ToArray());
            }

            collected.Write(buffer, 0, read);
            var bytes = collected.GetBuffer();
            var length = (int)collected.Length;
            for (var index = 0; index + 3 < length; index++)
            {
                if (bytes[index] == (byte)'\r' && bytes[index + 1] == (byte)'\n' &&
                    bytes[index + 2] == (byte)'\r' && bytes[index + 3] == (byte)'\n')
                {
                    return Encoding.ASCII.GetString(bytes, 0, index + 4);
                }
            }
        }

        return null;
    }
}
