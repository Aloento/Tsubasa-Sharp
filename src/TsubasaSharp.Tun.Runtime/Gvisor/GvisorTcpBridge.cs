using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.TcpStack;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>
/// Loopback bridge that lets the gVisor helper hand accepted TCP flows to a
/// <see cref="ITcpConnectionHandler"/>. Each flow opens a fresh TCP connection, authenticates
/// with a per-run random token and sends one text header:
/// <c>&lt;token&gt; TCP &lt;source-ip&gt; &lt;source-port&gt; &lt;destination-ip&gt; &lt;destination-port&gt;</c>.
/// The bridge answers <c>OK</c> (then relays bytes) or <c>ERR</c> (the helper resets the flow).
/// The bridge binds to 127.0.0.1 on an ephemeral port and is reachable only by local processes;
/// the token prevents unrelated local clients from steering flows.
/// </summary>
internal sealed class GvisorTcpBridge : IAsyncDisposable
{
    private const int MaxHandshakeLength = 256;
    private readonly ITcpConnectionHandler _handler;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<Task, byte> _flows = new();
    private readonly Action<string>? _diagnostic;
    private int _flowId;
    private int _disposed;

    public GvisorTcpBridge(ITcpConnectionHandler handler, Action<string>? diagnostic = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
        _diagnostic = diagnostic;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(64);
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _acceptLoop = AcceptLoopAsync(_cts.Token);
    }

    /// <summary>Loopback endpoint the helper connects to.</summary>
    public IPEndPoint EndPoint { get; }

    /// <summary>Per-run secret passed to the helper on its command line.</summary>
    public string Token { get; }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenRegistration registration = cancellationToken.Register(static state =>
        {
            try { ((TcpListener)state!).Stop(); } catch (SocketException) { } catch (ObjectDisposedException) { }
        }, _listener);
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested) break;
                _diagnostic?.Invoke("flow bridge accept failed; the bridge is stopping.");
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            Task flow = HandleClientAsync(client, cancellationToken);
            _flows.TryAdd(flow, 0);
            _ = flow.ContinueWith(static (completed, state) =>
                ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _), _flows, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                NetworkStream clientStream = client.GetStream();
                string? line = await ReadHandshakeLineAsync(clientStream, cancellationToken).ConfigureAwait(false);
                if (line is null)
                    return;

                if (!TryParseHandshake(line, out IPEndPoint? source, out IPEndPoint? destination))
                {
                    await TryWriteLineAsync(clientStream, "ERR malformed\n", cancellationToken).ConfigureAwait(false);
                    return;
                }

                Stream? upstream;
                try
                {
                    var context = new TcpFlowContext(
                        Interlocked.Increment(ref _flowId),
                        destination,
                        source,
                        Stream.Null,
                        cancellationToken);
                    upstream = await _handler.HandleAsync(context, cancellationToken).ConfigureAwait(false);
                }
                catch (TunFlowRejectedException)
                {
                    await TryWriteLineAsync(clientStream, "ERR rejected\n", cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _diagnostic?.Invoke($"flow handler failed ({ex.GetType().Name}); the flow was reset.");
                    await TryWriteLineAsync(clientStream, "ERR failed\n", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (upstream is null)
                {
                    await TryWriteLineAsync(clientStream, "ERR failed\n", cancellationToken).ConfigureAwait(false);
                    return;
                }

                using (upstream)
                {
                    if (!await TryWriteLineAsync(clientStream, "OK\n", cancellationToken).ConfigureAwait(false))
                        return;
                    await RelayAsync(clientStream, upstream, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or NotSupportedException)
            {
            }
        }
    }

    /// <summary>Relays bytes in both directions and propagates half-close where the streams support it.</summary>
    private static async Task RelayAsync(NetworkStream clientStream, Stream upstream, CancellationToken cancellationToken)
    {
        Task clientToUpstream = PumpAsync(clientStream, upstream, propagateWriteClose: true, cancellationToken);
        Task upstreamToClient = PumpAsync(upstream, clientStream, propagateWriteClose: true, cancellationToken);
        Task both = Task.WhenAll(clientToUpstream, upstreamToClient);
        try
        {
            await both.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = both.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or NotSupportedException)
        {
        }
    }

    private static async Task PumpAsync(Stream source, Stream destination, bool propagateWriteClose, CancellationToken cancellationToken)
    {
        try
        {
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            if (!propagateWriteClose)
                return;

            if (destination is NetworkStream networkStream)
            {
                try { networkStream.Socket.Shutdown(SocketShutdown.Send); } catch (SocketException) { } catch (ObjectDisposedException) { }
            }
            else if (destination is IHalfCloseableStream halfCloseable)
            {
                await halfCloseable.CompleteWritingAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or NotSupportedException)
        {
        }
    }

    private async Task<string?> ReadHandshakeLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] single = new byte[1];
        byte[] buffer = new byte[MaxHandshakeLength];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(single.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return null;
            if (single[0] == (byte)'\n')
            {
                int end = length;
                if (end > 0 && buffer[end - 1] == (byte)'\r') end--;
                return Encoding.UTF8.GetString(buffer, 0, end);
            }
            buffer[length++] = single[0];
        }
        return null;
    }

    private bool TryParseHandshake(string line, out IPEndPoint source, out IPEndPoint destination)
    {
        source = null!;
        destination = null!;
        string[] parts = line.Split(' ');
        if (parts.Length != 6 || parts[1] != "TCP")
            return false;

        byte[] presented = Encoding.UTF8.GetBytes(parts[0]);
        byte[] expected = Encoding.UTF8.GetBytes(Token);
        if (!CryptographicOperations.FixedTimeEquals(presented, expected))
            return false;

        if (!IPAddress.TryParse(parts[2], out IPAddress? sourceAddress) || !IPAddress.TryParse(parts[4], out IPAddress? destinationAddress))
            return false;
        if (sourceAddress.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            return false;
        if (destinationAddress.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            return false;
        if (!int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int sourcePort) || sourcePort is < 1 or > 65535)
            return false;
        if (!int.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out int destinationPort) || destinationPort is < 1 or > 65535)
            return false;

        source = new IPEndPoint(sourceAddress, sourcePort);
        destination = new IPEndPoint(destinationAddress, destinationPort);
        return true;
    }

    private static async ValueTask<bool> TryWriteLineAsync(NetworkStream stream, string text, CancellationToken cancellationToken)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Cancels the accept loop and in-flight flows; waits briefly so shutdown cannot hang on a peer.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try { _listener.Stop(); } catch (SocketException) { } catch (ObjectDisposedException) { }
        try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (TimeoutException) { } catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        Task[] flows = [.. _flows.Keys];
        if (flows.Length > 0)
        {
            try { await Task.WhenAll(flows).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
        }
        _cts.Dispose();
    }
}
