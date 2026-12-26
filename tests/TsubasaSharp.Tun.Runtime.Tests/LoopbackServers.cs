using System.Collections.Concurrent;
using TsubasaSharp.Dns;

namespace TsubasaSharp.Tun.Runtime.Tests;

/// <summary>Real loopback TCP echo server with an OS-chosen port.</summary>
internal sealed class LoopbackTcpEchoServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentBag<Task> _connections = new();
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private int _accepted;

    public LoopbackTcpEchoServer(IPAddress? address = null)
    {
        _listener = new TcpListener(address ?? IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port { get; }
    public int Accepted => Volatile.Read(ref _accepted);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }
            Interlocked.Increment(ref _accepted);
            _connections.Add(EchoAsync(client));
        }
    }

    private async Task EchoAsync(TcpClient client)
    {
        using (client)
        {
            NetworkStream stream = client.GetStream();
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    await stream.WriteAsync(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            _disposeTask ??= DisposeCoreAsync();
        return new ValueTask(_disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            _listener.Stop();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        try
        {
            await Task.WhenAll(_connections.ToArray()).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        _cts.Dispose();
    }
}

/// <summary>Real loopback UDP echo server with an OS-chosen port.</summary>
internal sealed class LoopbackUdpEchoServer : IAsyncDisposable
{
    private readonly UdpClient _client;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private int _received;

    public LoopbackUdpEchoServer(IPAddress? address = null)
    {
        _client = new UdpClient(new IPEndPoint(address ?? IPAddress.Loopback, 0));
        Port = ((IPEndPoint)_client.Client.LocalEndPoint!).Port;
        _loop = LoopAsync();
    }

    public int Port { get; }
    public int Received => Volatile.Read(ref _received);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _client.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }
            Interlocked.Increment(ref _received);
            try
            {
                await _client.SendAsync(received.Buffer, received.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            _disposeTask ??= DisposeCoreAsync();
        return new ValueTask(_disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _client.Dispose();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        _cts.Dispose();
    }
}

/// <summary>Offline UDP DNS server on loopback that answers from a test delegate.</summary>
internal sealed class LoopbackDnsServer : IAsyncDisposable
{
    private readonly UdpClient _client = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly Func<DnsMessage, DnsMessage?> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly ConcurrentQueue<string> _askedNames = new();
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private int _queries;

    public LoopbackDnsServer(Func<DnsMessage, DnsMessage?> handler)
    {
        _handler = handler;
        Port = ((IPEndPoint)_client.Client.LocalEndPoint!).Port;
        _loop = LoopAsync();
    }

    public int Port { get; }
    public int Queries => Volatile.Read(ref _queries);
    public string[] AskedNames => _askedNames.ToArray();

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _client.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }

            DnsMessage query;
            try
            {
                query = DnsCodec.Parse(received.Buffer);
            }
            catch (Exception)
            {
                continue;
            }
            if (query.Questions.Count > 0)
                _askedNames.Enqueue(query.Questions[0].Name);
            Interlocked.Increment(ref _queries);
            DnsMessage? response;
            try
            {
                response = _handler(query);
            }
            catch (Exception)
            {
                continue;
            }
            if (response is null)
                continue;
            byte[] bytes = DnsCodec.Serialize(response);
            try
            {
                await _client.SendAsync(bytes, received.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            _disposeTask ??= DisposeCoreAsync();
        return new ValueTask(_disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _client.Dispose();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        _cts.Dispose();
    }
}
