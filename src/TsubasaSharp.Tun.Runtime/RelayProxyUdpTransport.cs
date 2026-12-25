using System.Threading.Channels;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>Limits and timings for <see cref="RelayProxyUdpTransport"/>.</summary>
public sealed class RelayProxyUdpTransportOptions
{
    /// <summary>Maximum concurrent relay UDP flows (one per local port identity). Defaults to 256.</summary>
    public int MaxFlows { get; init; } = 256;

    /// <summary>Capacity of the bounded upstream receive queue shared by all flows. New datagrams are dropped when full. Defaults to 1024.</summary>
    public int MaxPendingDatagrams { get; init; } = 1024;

    /// <summary>Deadline for opening each relay UDP flow, including lazy client connection. Defaults to 10 seconds; <see cref="Timeout.InfiniteTimeSpan"/> disables it.</summary>
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal void Validate()
    {
        if (MaxFlows is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(MaxFlows), MaxFlows, "MaxFlows must be between 1 and 65535.");
        if (MaxPendingDatagrams is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(MaxPendingDatagrams), MaxPendingDatagrams, "MaxPendingDatagrams must be between 1 and 65535.");
        if (OpenTimeout != Timeout.InfiniteTimeSpan && (OpenTimeout <= TimeSpan.Zero || OpenTimeout.TotalMilliseconds > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(OpenTimeout), OpenTimeout, "OpenTimeout must be positive or Timeout.InfiniteTimeSpan.");
    }
}

/// <summary>Point-in-time counters for <see cref="RelayProxyUdpTransport"/>.</summary>
public readonly record struct RelayProxyUdpTransportSnapshot
{
    public int ActiveFlows { get; init; }
    public int PeakFlows { get; init; }
    public long FlowsOpened { get; init; }
    public long FlowsClosed { get; init; }
    public long OpenFailures { get; init; }
    public long FlowsRejected { get; init; }
    public long SendRequests { get; init; }
    public long SendSuccesses { get; init; }
    public long SendFailures { get; init; }
    public long ReceiveDatagrams { get; init; }
    public long ReceiveBytes { get; init; }
    public long ReceiveDropped { get; init; }
    public long ReceiveErrors { get; init; }
    public long UnreachableReported { get; init; }
}

/// <summary>
/// <see cref="IDatagramTransport"/> backed by associated relay UDP flows, so <c>UdpNat</c> can use the
/// authenticated relay as its <c>ProxyUdpTransport</c>. Each NAT local port identity gets one lazily
/// opened <see cref="RelayUdpFlow"/> bound to its remote endpoint; the first send for a local port
/// opens the flow, subsequent sends reuse it, and the flow is removed after close/failure so a later
/// send retries with a fresh association. Replies are queued in one bounded upstream channel; when it
/// is full new replies are dropped and counted rather than blocking the receive pump. There is no
/// direct-socket fallback. The caller (the NAT) owns the transport and must dispose it.
/// </summary>
public sealed class RelayProxyUdpTransport : IDatagramTransport
{
    private readonly RelayProxyUdpTransportOptions _options;
    private readonly Func<CancellationToken, ValueTask<RelayStreamClient>>? _clientFactory;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _clientGate = new(1, 1);
    private readonly Channel<UpstreamDatagram> _received;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<int, Binding> _bindings = new();
    private RelayStreamClient? _client;
    private int _disposed;
    private Task? _disposeTask;
    private int _activeFlows;
    private int _peakFlows;
    private long _flowsOpened;
    private long _flowsClosed;
    private long _openFailures;
    private long _flowsRejected;
    private long _sendRequests;
    private long _sendSuccesses;
    private long _sendFailures;
    private long _receiveDatagrams;
    private long _receiveBytes;
    private long _receiveDropped;
    private long _receiveErrors;
    private long _unreachableReported;

    /// <summary>Uses an existing relay client. By default the transport owns and disposes it; pass <paramref name="ownsClient"/> = false when the caller (for example the TCP connector) keeps ownership.</summary>
    public RelayProxyUdpTransport(RelayStreamClient client, RelayProxyUdpTransportOptions? options = null, bool ownsClient = true)
    {
        ArgumentNullException.ThrowIfNull(client);
        options ??= new RelayProxyUdpTransportOptions();
        options.Validate();
        _options = options;
        _client = client;
        _clientFactory = null;
        _ownsClient = ownsClient;
        _received = CreateChannel(options);
    }

    private RelayProxyUdpTransport(Func<CancellationToken, ValueTask<RelayStreamClient>> clientFactory, RelayProxyUdpTransportOptions? options)
    {
        options ??= new RelayProxyUdpTransportOptions();
        options.Validate();
        _options = options;
        _clientFactory = clientFactory;
        _ownsClient = true;
        _received = CreateChannel(options);
    }

    /// <summary>
    /// Creates a transport that obtains (and then owns) its relay client lazily from <paramref name="clientFactory"/>
    /// on the first send. The factory is invoked at most once; disposing the transport disposes the client.
    /// </summary>
    public static RelayProxyUdpTransport FromRelayClient(Func<CancellationToken, ValueTask<RelayStreamClient>> clientFactory, RelayProxyUdpTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(clientFactory);
        return new RelayProxyUdpTransport(clientFactory, options);
    }

    /// <summary>Returns a snapshot of flow and datagram counters.</summary>
    public RelayProxyUdpTransportSnapshot GetSnapshot() => new()
    {
        ActiveFlows = Volatile.Read(ref _activeFlows),
        PeakFlows = Volatile.Read(ref _peakFlows),
        FlowsOpened = Interlocked.Read(ref _flowsOpened),
        FlowsClosed = Interlocked.Read(ref _flowsClosed),
        OpenFailures = Interlocked.Read(ref _openFailures),
        FlowsRejected = Interlocked.Read(ref _flowsRejected),
        SendRequests = Interlocked.Read(ref _sendRequests),
        SendSuccesses = Interlocked.Read(ref _sendSuccesses),
        SendFailures = Interlocked.Read(ref _sendFailures),
        ReceiveDatagrams = Interlocked.Read(ref _receiveDatagrams),
        ReceiveBytes = Interlocked.Read(ref _receiveBytes),
        ReceiveDropped = Interlocked.Read(ref _receiveDropped),
        ReceiveErrors = Interlocked.Read(ref _receiveErrors),
        UnreachableReported = Interlocked.Read(ref _unreachableReported),
    };

    /// <summary>
    /// Sends one datagram for the NAT local port identity <paramref name="localPort"/> to <paramref name="remote"/>.
    /// The first send opens a relay UDP flow; later sends to the same remote reuse it. A local port identity
    /// already bound to a different remote is rejected. Payloads above <see cref="RelayDatagramProtocol.MaxDatagramPayload"/>
    /// are rejected before any flow is opened or anything is sent.
    /// </summary>
    public async ValueTask SendAsync(int localPort, DatagramEndpoint remote, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if ((uint)localPort > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(localPort), localPort, "Local port must be between 0 and 65535.");
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RelayProxyUdpTransport));
        cancellationToken.ThrowIfCancellationRequested();
        if (remote.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(remote), remote.Port, "The remote UDP port must be between 1 and 65535.");
        Interlocked.Increment(ref _sendRequests);
        if (payload.Length > RelayDatagramProtocol.MaxDatagramPayload)
        {
            Interlocked.Increment(ref _sendFailures);
            throw new ArgumentException($"The UDP payload exceeds the relay UDP maximum of {RelayDatagramProtocol.MaxDatagramPayload} bytes.", nameof(payload));
        }
        Binding binding;
        lock (_gate)
        {
            if (_disposed != 0) throw new ObjectDisposedException(nameof(RelayProxyUdpTransport));
            if (_bindings.TryGetValue(localPort, out Binding? existing))
            {
                if (existing.Remote != remote)
                {
                    Interlocked.Increment(ref _sendFailures);
                    throw new InvalidOperationException($"Local port identity {localPort} is already associated with {existing.Remote}, not {remote}.");
                }
                binding = existing;
            }
            else
            {
                if (_bindings.Count >= _options.MaxFlows)
                {
                    Interlocked.Increment(ref _flowsRejected);
                    Interlocked.Increment(ref _sendFailures);
                    throw new InvalidOperationException($"The relay proxy UDP flow limit ({_options.MaxFlows}) has been reached.");
                }
                binding = new Binding(localPort, remote);
                _bindings.Add(localPort, binding);
                binding.OpenTask = OpenBindingAsync(binding);
            }
        }
        RelayUdpFlow flow;
        try
        {
            flow = await binding.OpenTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Increment(ref _sendFailures);
            throw;
        }
        try
        {
            await flow.SendAsync(payload, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _sendSuccesses);
        }
        catch
        {
            Interlocked.Increment(ref _sendFailures);
            if (flow.IsClosed) RemoveBinding(binding);
            throw;
        }
    }

    /// <summary>Returns the next reply (or unreachable status) for any flow, or null once the transport is disposed.</summary>
    public async ValueTask<UpstreamDatagram?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        while (await _received.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_received.Reader.TryRead(out UpstreamDatagram datagram)) return datagram;
        }
        return null;
    }

    private async Task<RelayUdpFlow> OpenBindingAsync(Binding binding)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        int timedOut = 0;
        using CancellationTokenRegistration registration = _options.OpenTimeout == Timeout.InfiniteTimeSpan
            ? default
            : timeoutCts.Token.Register(() =>
            {
                if (!_stop.IsCancellationRequested) Volatile.Write(ref timedOut, 1);
            });
        if (_options.OpenTimeout != Timeout.InfiniteTimeSpan) timeoutCts.CancelAfter(_options.OpenTimeout);
        try
        {
            RelayStreamClient client = await GetClientAsync(timeoutCts.Token).ConfigureAwait(false);
            string host = binding.Remote.Address.ToString();
            RelayUdpFlow flow = await client.OpenUdpAsync(host, binding.Remote.Port, timeoutCts.Token).ConfigureAwait(false);
            bool installed = false;
            lock (_gate)
            {
                if (_disposed == 0)
                {
                    binding.Flow = flow;
                    installed = true;
                }
            }
            if (!installed)
            {
                try { await flow.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                throw new ObjectDisposedException(nameof(RelayProxyUdpTransport));
            }
            int active = Interlocked.Increment(ref _activeFlows);
            Interlocked.Increment(ref _flowsOpened);
            lock (_gate)
            {
                if (active > _peakFlows) Volatile.Write(ref _peakFlows, active);
            }
            binding.PumpTask = PumpAsync(binding, flow);
            return flow;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref timedOut) != 0)
        {
            Interlocked.Increment(ref _openFailures);
            RemoveBinding(binding);
            throw new TimeoutException($"Timed out after {_options.OpenTimeout} opening a relay UDP flow to {binding.Remote}.");
        }
        catch
        {
            Interlocked.Increment(ref _openFailures);
            RemoveBinding(binding);
            throw;
        }
    }

    private async ValueTask<RelayStreamClient> GetClientAsync(CancellationToken ct)
    {
        RelayStreamClient? current = Volatile.Read(ref _client);
        if (current is not null) return current;
        await _clientGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RelayProxyUdpTransport));
            current = _client;
            if (current is not null) return current;
            if (_clientFactory is null) throw new InvalidOperationException("No relay client is attached to this transport.");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
            RelayStreamClient created = await _clientFactory(linked.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The relay client factory returned null.");
            bool discard;
            lock (_gate)
            {
                discard = _disposed != 0 || _client is not null;
                if (!discard) _client = created;
            }
            if (!discard) return created;
            try { await created.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RelayProxyUdpTransport));
            return _client ?? throw new InvalidOperationException("The relay client is not available.");
        }
        finally
        {
            _clientGate.Release();
        }
    }

    private async Task PumpAsync(Binding binding, RelayUdpFlow flow)
    {
        bool remoteFailure = false;
        try
        {
            while (true)
            {
                RelayUdpDatagram? datagram;
                try
                {
                    datagram = await flow.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        Interlocked.Increment(ref _receiveErrors);
                        remoteFailure = true;
                    }
                    break;
                }
                if (datagram is null) break;
                byte[] payload = datagram.Value.Payload.ToArray();
                Interlocked.Increment(ref _receiveDatagrams);
                Interlocked.Add(ref _receiveBytes, payload.Length);
                var upstream = new UpstreamDatagram(binding.LocalPort, binding.Remote, payload, DatagramStatus.Data);
                if (!_received.Writer.TryWrite(upstream) && Volatile.Read(ref _disposed) == 0)
                    Interlocked.Increment(ref _receiveDropped);
            }
            if (remoteFailure && Volatile.Read(ref _disposed) == 0)
            {
                var unreachable = new UpstreamDatagram(binding.LocalPort, binding.Remote, ReadOnlyMemory<byte>.Empty, DatagramStatus.Unreachable);
                if (_received.Writer.TryWrite(unreachable)) Interlocked.Increment(ref _unreachableReported);
                else if (Volatile.Read(ref _disposed) == 0) Interlocked.Increment(ref _receiveDropped);
            }
        }
        catch (Exception)
        {
            if (Volatile.Read(ref _disposed) == 0) Interlocked.Increment(ref _receiveErrors);
        }
        finally
        {
            RemoveBinding(binding);
            Interlocked.Decrement(ref _activeFlows);
            Interlocked.Increment(ref _flowsClosed);
        }
    }

    private void RemoveBinding(Binding binding)
    {
        lock (_gate)
        {
            if (_bindings.TryGetValue(binding.LocalPort, out Binding? existing) && ReferenceEquals(existing, binding))
                _bindings.Remove(binding.LocalPort);
        }
    }

    /// <summary>Disposes all flows, the owned relay client (unless ownership was declined), and completes pending receives with null. Idempotent.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                Volatile.Write(ref _disposed, 1);
                _disposeTask = DisposeCoreAsync();
            }
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        Binding[] bindings;
        lock (_gate)
        {
            bindings = new Binding[_bindings.Count];
            _bindings.Values.CopyTo(bindings, 0);
            _bindings.Clear();
        }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _received.Writer.TryComplete();
        foreach (Binding binding in bindings)
        {
            try { await binding.OpenTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        foreach (Binding binding in bindings)
        {
            RelayUdpFlow? flow = binding.Flow;
            if (flow is not null)
            {
                try { await flow.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
        }
        List<Task> pumps = new();
        foreach (Binding binding in bindings)
        {
            Task? pump = binding.PumpTask;
            if (pump is not null) pumps.Add(pump);
        }
        if (pumps.Count > 0)
        {
            try { await Task.WhenAll(pumps).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception) { }
        }
        RelayStreamClient? client = _client;
        if (_ownsClient && client is not null)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
    }

    private static Channel<UpstreamDatagram> CreateChannel(RelayProxyUdpTransportOptions options) =>
        Channel.CreateBounded<UpstreamDatagram>(new BoundedChannelOptions(options.MaxPendingDatagrams)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

    private sealed class Binding
    {
        public Binding(int localPort, DatagramEndpoint remote)
        {
            LocalPort = localPort;
            Remote = remote;
        }

        public int LocalPort { get; }
        public DatagramEndpoint Remote { get; }
        public Task<RelayUdpFlow> OpenTask { get; set; } = Task.FromException<RelayUdpFlow>(new InvalidOperationException("The flow was not opened."));
        public RelayUdpFlow? Flow { get; set; }
        public Task? PumpTask { get; set; }
    }
}
