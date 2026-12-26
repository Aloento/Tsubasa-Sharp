using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
using TsubasaSharp.Protocol;
using TsubasaSharp.Routing;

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

    /// <summary>
    /// Optional reverse lookup for fake-IP destinations. When supplied, a remote address that maps to a domain
    /// opens the relay UDP flow to that domain (the relay resolves it); addresses the lookup does not know keep
    /// the literal-IP behavior. When the lookup is a <see cref="FakeIpDomainLookup"/>, its fake-IP lease is pinned
    /// for the lifetime of the UDP binding and released on close, failure, and disposal. Null keeps literal-only
    /// behavior for standalone use; <see cref="TunDataPlane"/> attaches its resolver-derived lookup automatically.
    /// </summary>
    public IFakeIpDomainLookup? FakeIpLookup { get; init; }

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
    public long FakeIpHostBindings { get; init; }
    public long FakeIpLookupFailures { get; init; }
}

/// <summary>
/// <see cref="IDatagramTransport"/> backed by associated relay UDP flows, so <c>UdpNat</c> can use the
/// authenticated relay as its <c>ProxyUdpTransport</c>. Each NAT local port identity gets one lazily
/// opened <see cref="RelayUdpFlow"/> bound to its remote endpoint; the first send for a local port
/// opens the flow, subsequent sends reuse it, and the flow is removed after close/failure so a later
/// send retries with a fresh association. Replies are queued in one bounded upstream channel; when it
/// is full new replies are dropped and counted rather than blocking the receive pump. There is no
/// direct-socket fallback. With an optional fake-IP lookup, a destination address that maps to a live
/// fake-IP lease opens the flow to the original domain (the relay resolves it) and pins the mapping
/// for the binding lifetime; raw destinations keep opening by IP literal. The caller (the NAT) owns
/// the transport and must dispose it.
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
    private IFakeIpDomainLookup? _fakeIpLookup;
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
    private long _fakeIpHostBindings;
    private long _fakeIpLookupFailures;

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
        _fakeIpLookup = options.FakeIpLookup;
        _received = CreateChannel(options);
    }

    private RelayProxyUdpTransport(Func<CancellationToken, ValueTask<RelayStreamClient>> clientFactory, RelayProxyUdpTransportOptions? options)
    {
        options ??= new RelayProxyUdpTransportOptions();
        options.Validate();
        _options = options;
        _clientFactory = clientFactory;
        _ownsClient = true;
        _fakeIpLookup = options.FakeIpLookup;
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
        FakeIpHostBindings = Interlocked.Read(ref _fakeIpHostBindings),
        FakeIpLookupFailures = Interlocked.Read(ref _fakeIpLookupFailures),
    };

    /// <summary>
    /// Attaches a fake-IP reverse lookup to a transport constructed without one. Used by <see cref="TunDataPlane"/>
    /// to share its resolver-derived lookup. Returns false (and keeps the existing state) when a lookup is already
    /// configured or the transport is disposed. Existing bindings keep the target host they were opened with; new
    /// bindings use the attached lookup.
    /// </summary>
    internal bool TryAttachFakeIpLookup(IFakeIpDomainLookup lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        lock (_gate)
        {
            if (_disposed != 0 || _fakeIpLookup is not null) return false;
            _fakeIpLookup = lookup;
            return true;
        }
    }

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
                BindingTarget target;
                try
                {
                    target = ResolveTarget(remote.Address);
                }
                catch
                {
                    Interlocked.Increment(ref _fakeIpLookupFailures);
                    Interlocked.Increment(ref _sendFailures);
                    throw;
                }
                binding = new Binding(localPort, remote, target);
                try
                {
                    _bindings.Add(localPort, binding);
                }
                catch
                {
                    binding.ReleaseLease();
                    Interlocked.Increment(ref _sendFailures);
                    throw;
                }
                if (target.IsHostname) Interlocked.Increment(ref _fakeIpHostBindings);
                // Start the open on the thread pool: the first OPEN is sent synchronously
                // by the relay client and may wait behind a stalled carrier send. Never run
                // that work while holding _gate, or every Release/return would queue behind it.
                binding.OpenTask = Task.Run(() => OpenBindingAsync(binding));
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

    /// <summary>
    /// Closes and removes the UDP flow bound to <paramref name="localPort"/>, if any, and permits a
    /// later send on that port to open a fresh flow. Synchronous and idempotent: the close is local
    /// (the relay client queues a best-effort CLOSE on its background pump) and the receive pump observes the close on its own.
    /// </summary>
    public void Release(int localPort)
    {
        Binding? binding;
        RelayUdpFlow? flow;
        lock (_gate)
        {
            if (!_bindings.TryGetValue(localPort, out binding))
                return;
            _bindings.Remove(localPort);
            binding.MarkReleased();
            flow = binding.Flow;
        }

        binding.ReleaseLease();
        if (flow is not null)
        {
            try { flow.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
        }
    }

    private async Task<RelayUdpFlow> OpenBindingAsync(Binding binding)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        if (_options.OpenTimeout != Timeout.InfiniteTimeSpan) timeoutCts.CancelAfter(_options.OpenTimeout);
        try
        {
            RelayStreamClient client = await GetClientAsync(timeoutCts.Token).ConfigureAwait(false);
            string host = binding.TargetHost;
            RelayUdpFlow flow = await client.OpenUdpAsync(host, binding.Remote.Port, timeoutCts.Token).ConfigureAwait(false);
            bool installed = false;
            lock (_gate)
            {
                if (_disposed == 0 && !binding.IsReleased)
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
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !_stop.IsCancellationRequested)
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
        binding.ReleaseLease();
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
        foreach (Binding binding in bindings) binding.ReleaseLease();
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

    private BindingTarget ResolveTarget(TsubasaSharp.Client.Net.IpAddress address)
    {
        IFakeIpDomainLookup? lookup = _fakeIpLookup;
        if (lookup is null) return new BindingTarget(address.ToString(), null, false);
        if (!lookup.TryGetDomain(address, out string domain))
            return new BindingTarget(address.ToString(), null, false);
        if (lookup is not FakeIpDomainLookup fakeIpLookup)
            return new BindingTarget(domain, null, true);
        FakeIpLease? lease = fakeIpLookup.Allocator.TryAcquire(domain);
        if (lease is null)
            throw new InvalidOperationException("The fake-IP mapping could not be pinned for the UDP binding.");
        if (!AddressEquals(lease.Address, address))
        {
            lease.Dispose();
            throw new InvalidOperationException("The fake-IP mapping changed before the UDP binding could pin it.");
        }
        return new BindingTarget(domain, lease, true);
    }

    private static bool AddressEquals(IPAddress leaseAddress, TsubasaSharp.Client.Net.IpAddress remote)
    {
        TsubasaSharp.Client.Net.IpAddress normalized = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        if (!normalized.IsIPv4 || leaseAddress.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] expected = normalized.GetAddressBytes();
        Span<byte> actual = stackalloc byte[4];
        return leaseAddress.TryWriteBytes(actual, out int written) && written == expected.Length && actual.SequenceEqual(expected);
    }

    private sealed class Binding
    {
        public Binding(int localPort, DatagramEndpoint remote, BindingTarget target)
        {
            LocalPort = localPort;
            Remote = remote;
            TargetHost = target.Host;
            _lease = target.Lease;
        }

        public int LocalPort { get; }
        public DatagramEndpoint Remote { get; }
        public string TargetHost { get; }
        private FakeIpLease? _lease;
        public Task<RelayUdpFlow> OpenTask { get; set; } = Task.FromException<RelayUdpFlow>(new InvalidOperationException("The flow was not opened."));
        public RelayUdpFlow? Flow { get; set; }
        public Task? PumpTask { get; set; }

        private int _released;
        public bool IsReleased => Volatile.Read(ref _released) != 0;
        public void MarkReleased() => Interlocked.Exchange(ref _released, 1);

        public void ReleaseLease()
        {
            FakeIpLease? lease = Interlocked.Exchange(ref _lease, null);
            lease?.Dispose();
        }
    }

    private readonly record struct BindingTarget(string Host, FakeIpLease? Lease, bool IsHostname);
}
