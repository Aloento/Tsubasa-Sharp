using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5;

/// <summary>
/// Owns the UDP relay socket for one authenticated SOCKS5 UDP ASSOCIATE control session.
/// The client must send from the authenticated TCP peer address; the first valid request pins
/// its UDP source port. Destination flows are bounded, reused by exact destination, idle-evicted,
/// and torn down with the control connection.
/// </summary>
internal sealed class Socks5UdpAssociation
{
    internal const int DefaultMaxFlows = 32;
    internal const int MinFlowIdleTimeoutMilliseconds = 10;
    internal static readonly TimeSpan DefaultFlowIdleTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MaxFlowIdleTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly Socket _socket;
    private readonly IPEndPoint _boundEndPoint;
    private readonly IPAddress _clientTcpAddress;
    private readonly Socks5UdpConnector _connector;
    private readonly Action<string>? _log;
    private readonly Socks5Counters? _counters;
    private readonly ProxyConnectionTracker? _telemetry;
    private readonly int _maxFlows;
    private readonly TimeSpan _flowIdleTimeout;
    private readonly long _flowIdleTimeoutMs;
    private readonly object _flowsGate = new();
    private readonly Dictionary<UdpDestinationKey, FlowEntry> _flows = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _lifecycleGate = new();
    private Task? _cleanupTask;
    private IPEndPoint? _clientUdpEndPoint;
    private long _lastUse;
    private int _disposed;

    private Socks5UdpAssociation(
        Socket socket,
        IPEndPoint boundEndPoint,
        IPEndPoint clientTcpEndPoint,
        Socks5UdpConnector connector,
        Action<string>? log,
        Socks5Counters? counters,
        ProxyConnectionTracker? telemetry,
        int maxFlows,
        TimeSpan flowIdleTimeout)
    {
        _socket = socket;
        _boundEndPoint = boundEndPoint;
        _clientTcpAddress = NormalizeAddress(clientTcpEndPoint.Address);
        _connector = connector;
        _log = log;
        _counters = counters;
        _telemetry = telemetry;
        _maxFlows = maxFlows;
        _flowIdleTimeout = flowIdleTimeout;
        _flowIdleTimeoutMs = flowIdleTimeout == Timeout.InfiniteTimeSpan
            ? 0
            : (long)Math.Ceiling(flowIdleTimeout.TotalMilliseconds);
    }

    internal IPEndPoint BoundEndPoint => new(_boundEndPoint.Address, _boundEndPoint.Port);

    internal static bool IsValidFlowIdleTimeout(TimeSpan value) =>
        value == Timeout.InfiniteTimeSpan ||
        (value >= TimeSpan.FromMilliseconds(MinFlowIdleTimeoutMilliseconds) && value <= MaxFlowIdleTimeout);

    internal static Socks5UdpAssociation Create(
        IPEndPoint clientTcpEndPoint,
        IPEndPoint serverLocalEndPoint,
        Socks5UdpConnector connector,
        Action<string>? log,
        Socks5Counters? counters,
        ProxyConnectionTracker? telemetry,
        int maxFlows,
        TimeSpan flowIdleTimeout)
    {
        ArgumentNullException.ThrowIfNull(clientTcpEndPoint);
        ArgumentNullException.ThrowIfNull(serverLocalEndPoint);
        ArgumentNullException.ThrowIfNull(connector);
        if (maxFlows is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(maxFlows), "The UDP flow limit must be between 1 and 65535.");
        if (!IsValidFlowIdleTimeout(flowIdleTimeout))
            throw new ArgumentOutOfRangeException(nameof(flowIdleTimeout), "The UDP flow idle timeout must be infinite or between 10 and 4294967294 milliseconds.");

        IPAddress bindAddress = ChooseBindAddress(clientTcpEndPoint.Address, serverLocalEndPoint.Address);
        var socket = new Socket(bindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(bindAddress, 0));
            var boundEndPoint = (IPEndPoint)socket.LocalEndPoint!;
            return new Socks5UdpAssociation(socket, boundEndPoint, clientTcpEndPoint, connector, log, counters, telemetry, maxFlows, flowIdleTimeout);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        Task sweep = _flowIdleTimeout == Timeout.InfiniteTimeSpan
            ? Task.CompletedTask
            : SweepLoopAsync(linkedCts.Token);
        try
        {
            await ReceiveClientLoopAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
        {
        }
        finally
        {
            await DisposeAsync().ConfigureAwait(false);
            try
            {
                await sweep.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Log($"SOCKS5 UDP sweep ended with an error ({Socks5Log.DescribeException(ex)}).");
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Task cleanup;
        lock (_lifecycleGate)
        {
            if (_cleanupTask is null)
            {
                Volatile.Write(ref _disposed, 1);
                try
                {
                    _disposeCts.Cancel();
                }
                catch (AggregateException ex)
                {
                    Log($"SOCKS5 UDP shutdown callback failed ({Socks5Log.DescribeException(ex.GetBaseException())}).");
                }

                _cleanupTask = CleanupAsync();
            }

            cleanup = _cleanupTask;
        }

        return new ValueTask(cleanup);
    }

    private async Task CleanupAsync()
    {
        try
        {
            _socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        FlowEntry[] entries;
        lock (_flowsGate)
        {
            entries = [.. _flows.Values];
            _flows.Clear();
        }

        foreach (FlowEntry entry in entries)
            entry.Cancel();
        foreach (FlowEntry entry in entries)
            await SafeDisposeFlowAsync(entry.Flow).ConfigureAwait(false);
        foreach (FlowEntry entry in entries)
            await AwaitPumpAsync(entry).ConfigureAwait(false);
    }

    private async Task ReceiveClientLoopAsync(CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Socks5UdpProtocol.MaxDatagramBytes);
        var anyEndPoint = _boundEndPoint.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await _socket.ReceiveFromAsync(
                        buffer.AsMemory(0, Socks5UdpProtocol.MaxDatagramBytes),
                        SocketFlags.None,
                        anyEndPoint,
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                {
                    continue;
                }
                catch (SocketException ex)
                {
                    Log($"SOCKS5 UDP receive failed ({ex.SocketErrorCode}).");
                    break;
                }

                if (received.RemoteEndPoint is not IPEndPoint source)
                    continue;
                if (!NormalizeAddress(source.Address).Equals(_clientTcpAddress))
                    continue;
                int length = received.ReceivedBytes;
                if (length < 4 || length > Socks5UdpProtocol.MaxDatagramBytes)
                    continue;
                if (!Socks5UdpProtocol.TryParseRequest(buffer.AsMemory(0, length), out Socks5UdpRequest request))
                    continue;
                if (!TryAcceptClientSource(source))
                    continue;

                FlowEntry? entry = await GetOrOpenFlowAsync(request.Destination, ct).ConfigureAwait(false);
                if (entry is null)
                    continue;
                Touch(entry);
                try
                {
                    await entry.Flow.SendAsync(request.Payload, ct).ConfigureAwait(false);
                    _counters?.AddBytesUp(request.Payload.Length);
                    _telemetry?.AddBytesUp(request.Payload.Length);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested)
                        break;
                    Log($"SOCKS5 UDP send failed ({Socks5Log.DescribeException(ex)}).");
                    await EvictEntryAsync(entry, alreadyRemoved: false).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private bool TryAcceptClientSource(IPEndPoint source)
    {
        IPEndPoint? current = Volatile.Read(ref _clientUdpEndPoint);
        if (current is null)
        {
            Volatile.Write(ref _clientUdpEndPoint, new IPEndPoint(source.Address, source.Port));
            return true;
        }

        return current.Port == source.Port && NormalizeAddress(current.Address).Equals(NormalizeAddress(source.Address));
    }

    private async ValueTask<FlowEntry?> GetOrOpenFlowAsync(Socks5Target destination, CancellationToken ct)
    {
        var key = new UdpDestinationKey(destination.AddressType, destination.Host, destination.Port);
        lock (_flowsGate)
        {
            if (_flows.TryGetValue(key, out FlowEntry? existing))
                return existing;
        }

        ISocks5UdpFlow flow;
        try
        {
            flow = await _connector(destination, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"SOCKS5 UDP flow open failed ({Socks5Log.DescribeException(ex)}).");
            return null;
        }

        if (flow is null)
        {
            Log("SOCKS5 UDP connector returned null.");
            return null;
        }

        List<FlowEntry>? victims = null;
        FlowEntry? entry = null;
        FlowEntry? racedExisting = null;
        bool disposeNewFlow = false;
        lock (_flowsGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            {
                disposeNewFlow = true;
            }
            else if (_flows.TryGetValue(key, out racedExisting))
            {
                disposeNewFlow = true;
            }
            else
            {
                while (_flows.Count >= _maxFlows)
                {
                    FlowEntry? victim = null;
                    foreach (KeyValuePair<UdpDestinationKey, FlowEntry> pair in _flows)
                    {
                        if (victim is null || Volatile.Read(ref pair.Value.LastUse) < Volatile.Read(ref victim.LastUse))
                            victim = pair.Value;
                    }

                    if (victim is null)
                        break;
                    _flows.Remove(victim.Key);
                    (victims ??= []).Add(victim);
                }

                entry = new FlowEntry(key, destination, flow);
                Touch(entry);
                _flows.Add(key, entry);
                FlowEntry added = entry;
                added.Pump = Task.Run(() => PumpFlowAsync(added));
            }
        }

        if (disposeNewFlow)
        {
            await SafeDisposeFlowAsync(flow).ConfigureAwait(false);
            return racedExisting;
        }

        if (victims is not null)
        {
            foreach (FlowEntry victim in victims)
                await EvictEntryAsync(victim, alreadyRemoved: true).ConfigureAwait(false);
        }

        return entry;
    }

    private async Task PumpFlowAsync(FlowEntry entry)
    {
        CancellationToken ct = entry.Cancellation.Token;
        IPEndPoint? client = Volatile.Read(ref _clientUdpEndPoint);
        try
        {
            while (!ct.IsCancellationRequested && client is not null)
            {
                ReadOnlyMemory<byte>? payload;
                try
                {
                    payload = await entry.Flow.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        Log($"SOCKS5 UDP receive failed ({Socks5Log.DescribeException(ex)}).");
                    break;
                }

                if (payload is null)
                    break;
                if (!Socks5UdpProtocol.TryBuildResponse(entry.Target, payload.Value, out byte[] datagram))
                    continue;
                Touch(entry);
                try
                {
                    await SendDatagramToClientAsync(datagram, client, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        Log($"SOCKS5 UDP reply send failed ({Socks5Log.DescribeException(ex)}).");
                    break;
                }

                _counters?.AddBytesDown(payload.Value.Length);
                _telemetry?.AddBytesDown(payload.Value.Length);
            }
        }
        finally
        {
            await RemoveEntryAsync(entry).ConfigureAwait(false);
        }
    }

    private async ValueTask SendDatagramToClientAsync(byte[] datagram, IPEndPoint client, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int sent = await _socket.SendToAsync(datagram.AsMemory(), SocketFlags.None, client, ct).ConfigureAwait(false);
            if (sent != datagram.Length)
                throw new IOException("The UDP socket returned a partial datagram send.");
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        int delayMs = (int)Math.Clamp(_flowIdleTimeoutMs / 2, 25, 5000);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                long now = Environment.TickCount64;
                List<FlowEntry>? expired = null;
                lock (_flowsGate)
                {
                    foreach (KeyValuePair<UdpDestinationKey, FlowEntry> pair in _flows)
                    {
                        if (now - Volatile.Read(ref pair.Value.LastActivityMs) >= _flowIdleTimeoutMs)
                            (expired ??= []).Add(pair.Value);
                    }

                    if (expired is not null)
                    {
                        foreach (FlowEntry entry in expired)
                            _flows.Remove(entry.Key);
                    }
                }

                if (expired is not null)
                {
                    foreach (FlowEntry entry in expired)
                        await EvictEntryAsync(entry, alreadyRemoved: true).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task RemoveEntryAsync(FlowEntry entry)
    {
        bool removed = false;
        lock (_flowsGate)
        {
            if (_flows.TryGetValue(entry.Key, out FlowEntry? existing) && ReferenceEquals(existing, entry))
            {
                _flows.Remove(entry.Key);
                removed = true;
            }
        }

        entry.Cancel();
        if (removed)
            await SafeDisposeFlowAsync(entry.Flow).ConfigureAwait(false);
    }

    private async Task EvictEntryAsync(FlowEntry entry, bool alreadyRemoved)
    {
        bool removed = alreadyRemoved;
        if (!removed)
        {
            lock (_flowsGate)
            {
                if (_flows.TryGetValue(entry.Key, out FlowEntry? existing) && ReferenceEquals(existing, entry))
                {
                    _flows.Remove(entry.Key);
                    removed = true;
                }
            }
        }

        entry.Cancel();
        if (removed)
            await SafeDisposeFlowAsync(entry.Flow).ConfigureAwait(false);
        await AwaitPumpAsync(entry).ConfigureAwait(false);
    }

    private async ValueTask SafeDisposeFlowAsync(ISocks5UdpFlow flow)
    {
        try
        {
            await flow.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"SOCKS5 UDP flow disposal failed ({Socks5Log.DescribeException(ex)}).");
        }
    }

    private async ValueTask AwaitPumpAsync(FlowEntry entry)
    {
        try
        {
            await entry.Pump.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"SOCKS5 UDP flow pump failed ({Socks5Log.DescribeException(ex)}).");
        }
    }

    private void Touch(FlowEntry entry)
    {
        Volatile.Write(ref entry.LastActivityMs, Environment.TickCount64);
        long use = Interlocked.Increment(ref _lastUse);
        Volatile.Write(ref entry.LastUse, use);
    }

    private void Log(string message)
    {
        Action<string>? log = _log;
        if (log is null)
            return;
        try
        {
            log(message);
        }
        catch
        {
        }
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPAddress ChooseBindAddress(IPAddress clientTcpAddress, IPAddress serverLocalAddress)
    {
        IPAddress client = NormalizeAddress(clientTcpAddress);
        IPAddress local = NormalizeAddress(serverLocalAddress);
        if (client.AddressFamily != local.AddressFamily)
            return client.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        // Bind the concrete address the control connection arrived on so the success reply carries a reachable
        // relay endpoint for loopback and non-loopback clients alike. The accepted socket supplies the local IP.
        return local;
    }

    private readonly record struct UdpDestinationKey(byte AddressType, string Host, int Port);

    private sealed class FlowEntry
    {
        internal FlowEntry(UdpDestinationKey key, Socks5Target target, ISocks5UdpFlow flow)
        {
            Key = key;
            Target = target;
            Flow = flow;
        }

        internal UdpDestinationKey Key { get; }

        internal Socks5Target Target { get; }

        internal ISocks5UdpFlow Flow { get; }

        internal CancellationTokenSource Cancellation { get; } = new();

        internal Task Pump { get; set; } = Task.CompletedTask;

        internal long LastActivityMs;

        internal long LastUse;

        private int _cancelled;

        internal void Cancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) != 0)
                return;
            try
            {
                Cancellation.Cancel();
            }
            catch (AggregateException)
            {
            }
        }
    }
}
