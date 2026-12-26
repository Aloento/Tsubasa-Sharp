using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;

namespace TsubasaSharp.Tun.Runtime;

public sealed class L3VpnDnsSinkOptions
{
    /// <summary>Upstream recursive resolvers tried in order. At least one unicast IPv4/IPv6 address is required.</summary>
    public IReadOnlyList<IPAddress> UpstreamServers { get; init; } = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("9.9.9.9")];

    /// <summary>Total time budget across all upstream attempts for one query before a SERVFAIL is returned.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Maximum concurrent UDP/TCP questions processed by the sink.</summary>
    public int MaxConcurrentQueries { get; init; } = 256;

    /// <summary>UDP port used when contacting upstream servers. Normally 53; configurable for tests and custom local resolvers.</summary>
    public int UpstreamPort { get; init; } = 53;

    public void Validate()
    {
        if (UpstreamServers is null || UpstreamServers.Count == 0)
            throw new ArgumentException("At least one DNS upstream server is required.", nameof(UpstreamServers));
        if (UpstreamServers.Count > 8)
            throw new ArgumentException("At most 8 DNS upstream servers are supported.", nameof(UpstreamServers));
        foreach (IPAddress server in UpstreamServers)
        {
            if (server is null || server.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                || IPAddress.Any.Equals(server) || IPAddress.IPv6Any.Equals(server) || IPAddress.Broadcast.Equals(server)
                || server.IsIPv6Multicast || (server.AddressFamily == AddressFamily.InterNetwork && server.GetAddressBytes()[0] is >= 224 and <= 239))
                throw new ArgumentException("DNS upstream servers must be unicast IPv4 or IPv6 literals.", nameof(UpstreamServers));
        }
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(Timeout));
        if (MaxConcurrentQueries < 1 || MaxConcurrentQueries > 4096)
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrentQueries));
        if (UpstreamPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(UpstreamPort));
    }
}

public readonly record struct L3VpnDnsSinkSnapshot(
    long Queries,
    long UpstreamResponses,
    long ServerFailures,
    long MalformedQueries,
    long TcpQueries,
    int ActiveTcpConnections);

/// <summary>
/// In-tunnel DNS sink for the userspace Layer 3 gateway. UDP questions intercepted by the forwarder
/// and TCP questions redirected to the loopback listener are answered from the configured upstream
/// resolvers through ordinary upstream sockets (never looped into the tunnel). Invalid or response
/// packets are ignored, upstream errors produce a synthesized SERVFAIL, and the sink never allocates
/// beyond DNS message limits. The sink is not a resolver cache and does not generate fake-IP answers.
/// </summary>
public sealed class L3VpnDnsSink : IDnsInterceptor, IAsyncDisposable
{
    private const int DnsHeaderBytes = 12;
    private readonly L3VpnDnsSinkOptions _options;
    private readonly SemaphoreSlim _queryGate;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly HashSet<Task> _tcpHandlers = [];
    private TcpListener? _listener;
    private Task? _acceptTask;
    private int _tcpConnections;
    private long _queries;
    private long _upstreamResponses;
    private long _serverFailures;
    private long _malformedQueries;
    private long _tcpQueries;
    private int _disposed;

    public L3VpnDnsSink(L3VpnDnsSinkOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _queryGate = new SemaphoreSlim(options.MaxConcurrentQueries, options.MaxConcurrentQueries);
    }

    public L3VpnDnsSinkSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new L3VpnDnsSinkSnapshot(
                Interlocked.Read(ref _queries),
                Interlocked.Read(ref _upstreamResponses),
                Interlocked.Read(ref _serverFailures),
                Interlocked.Read(ref _malformedQueries),
                Interlocked.Read(ref _tcpQueries),
                _tcpConnections);
        }
    }

    public async ValueTask<ReadOnlyMemory<byte>?> InterceptAsync(DnsInterceptRequest request, CancellationToken cancellationToken = default)
    {
        byte[]? response = await QueryAsync(request.Payload, cancellationToken).ConfigureAwait(false);
        return response;
    }

    /// <summary>Answers one raw DNS message (query). Returns null for non-queries or unparseable input.</summary>
    public async ValueTask<byte[]?> QueryAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _queries);
        if (Volatile.Read(ref _disposed) != 0) return null;
        if (payload.Length < DnsHeaderBytes || payload.Length > 65535)
        {
            Interlocked.Increment(ref _malformedQueries);
            return null;
        }
        if (!DnsCodec.TryParse(payload.Span, out DnsMessage? query, out _) || query.IsResponse)
        {
            Interlocked.Increment(ref _malformedQueries);
            return null;
        }
        if (query.Questions.Count != 1)
        {
            Interlocked.Increment(ref _malformedQueries);
            return DnsCodec.Serialize(DnsMessage.CreateResponse(query, DnsRCode.FormatError, includeEdns: false));
        }
        if (query.OpCode != DnsOpCode.Query)
            return DnsCodec.Serialize(DnsMessage.CreateResponse(query, DnsRCode.NotImplemented, includeEdns: false));

        await _queryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            budget.CancelAfter(_options.Timeout);
            int remainingServers = _options.UpstreamServers.Count;
            foreach (IPAddress upstream in _options.UpstreamServers)
            {
                remainingServers--;
                TimeSpan perAttempt = TimeSpan.FromMilliseconds(
                    Math.Max(150, _options.Timeout.TotalMilliseconds / _options.UpstreamServers.Count));
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                attempt.CancelAfter(perAttempt);
                try
                {
                    byte[]? response = await ExchangeUdpAsync(payload, query, upstream, attempt.Token).ConfigureAwait(false);
                    if (response is not null)
                    {
                        Interlocked.Increment(ref _upstreamResponses);
                        return response;
                    }
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // Upstream did not answer in time; try the next server within the shared budget.
                    if (budget.IsCancellationRequested) break;
                }
                catch (SocketException)
                {
                }
                catch (IOException)
                {
                }
                if (budget.IsCancellationRequested) break;
            }
        }
        finally
        {
            _queryGate.Release();
        }
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _serverFailures);
        return DnsCodec.Serialize(DnsMessage.CreateResponse(query, DnsRCode.ServerFailure));
    }

    private async Task<byte[]?> ExchangeUdpAsync(ReadOnlyMemory<byte> payload, DnsMessage query, IPAddress upstream, CancellationToken cancellationToken)
    {
        using var socket = new Socket(upstream.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(new IPEndPoint(upstream, _options.UpstreamPort));
        await socket.SendAsync(payload, SocketFlags.None, cancellationToken).ConfigureAwait(false);
        byte[] buffer = new byte[65535];
        while (true)
        {
            int received = await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (received <= 0) return null;
            ReadOnlySpan<byte> response = buffer.AsSpan(0, received);
            if (IsValidResponse(query, response))
            {
                byte[] copy = response.ToArray();
                return copy;
            }
        }
    }

    private static bool IsValidResponse(DnsMessage query, ReadOnlySpan<byte> response)
    {
        if (!DnsCodec.TryParse(response, out DnsMessage? parsed, out _) || !parsed.IsResponse || parsed.Id != query.Id)
            return false;
        if (parsed.Questions.Count != 1 || query.Questions.Count != 1) return false;
        DnsQuestion expected = query.Questions[0];
        DnsQuestion actual = parsed.Questions[0];
        return actual.Type == expected.Type && actual.Class == expected.Class
            && string.Equals(actual.Name, expected.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Starts the loopback TCP DNS listener on first use and returns its endpoint.</summary>
    public IPEndPoint EnsureTcpListener()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_gate)
        {
            if (_listener is not null) return (IPEndPoint)_listener.LocalEndpoint;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(64);
            _listener = listener;
            _acceptTask = AcceptLoopAsync(listener, _stop.Token);
            return (IPEndPoint)listener.LocalEndpoint;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            Task handler = HandleTcpClientAsync(client, cancellationToken);
            lock (_gate) _tcpHandlers.Add(handler);
            _ = handler.ContinueWith(completed =>
            {
                lock (_gate) _tcpHandlers.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _tcpConnections);
        try
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token))
            {
                byte[] lengthBytes = new byte[2];
                byte[] queryBuffer = new byte[65536];
                while (!idle.IsCancellationRequested)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(15));
                    int read = await ReadExactAsync(stream, lengthBytes.AsMemory(0, 2), idle.Token).ConfigureAwait(false);
                    if (read < 2) break;
                    int length = BinaryPrimitives.ReadUInt16BigEndian(lengthBytes);
                    if (length == 0) break;
                    if (await ReadExactAsync(stream, queryBuffer.AsMemory(0, length), idle.Token).ConfigureAwait(false) != length) break;
                    Interlocked.Increment(ref _tcpQueries);
                    byte[]? response = await QueryAsync(queryBuffer.AsMemory(0, length), idle.Token).ConfigureAwait(false);
                    if (response is null || response.Length > 65535) break;
                    byte[] frame = new byte[2 + response.Length];
                    BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)response.Length);
                    response.CopyTo(frame, 2);
                    await stream.WriteAsync(frame, idle.Token).ConfigureAwait(false);
                    await stream.FlushAsync(idle.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            lock (_gate) _tcpConnections--;
        }
    }

    private static async Task<int> ReadExactAsync(NetworkStream stream, Memory<byte> target, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < target.Length)
        {
            int read = await stream.ReadAsync(target.Slice(total), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        TcpListener? listener;
        Task? accept;
        Task[] handlers;
        lock (_gate)
        {
            listener = _listener;
            accept = _acceptTask;
            _listener = null;
            _acceptTask = null;
            handlers = _tcpHandlers.ToArray();
        }
        try { listener?.Stop(); } catch (SocketException) { } catch (ObjectDisposedException) { }
        if (accept is not null)
        {
            try { await accept.ConfigureAwait(false); } catch (Exception) { }
        }
        try { await Task.WhenAll(handlers).ConfigureAwait(false); } catch (Exception) { }
        _stop.Dispose();
        _queryGate.Dispose();
    }
}

/// <summary>Redirects TCP port 53 flows to the local DNS sink listener; all other destinations use the supplied connector.</summary>
public sealed class L3VpnDnsTcpConnector(L3VpnDnsSink sink, IDirectTcpConnector fallback) : IDirectTcpConnector
{
    private readonly L3VpnDnsSink _sink = sink ?? throw new ArgumentNullException(nameof(sink));
    private readonly IDirectTcpConnector _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));

    public async ValueTask<Stream> ConnectAsync(IPEndPoint destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (destination.Port != 53)
            return await _fallback.ConnectAsync(destination, cancellationToken).ConfigureAwait(false);
        IPEndPoint endpoint = _sink.EnsureTcpListener();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
