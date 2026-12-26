using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Routing;
using TsubasaSharp.TcpStack;
using TsubasaSharp.Tun;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>Point-in-time bounded snapshot of a <see cref="TunDataPlane"/> and its components.</summary>
public readonly record struct TunDataPlaneSnapshot
{
    public PipelineSnapshot Pipeline { get; init; }
    public TcpTerminatorStatistics TcpTerminator { get; init; }
    public TunTcpFlowSnapshot TcpFlow { get; init; }
    public DirectUdpTransportSnapshot DirectUdp { get; init; }
    public bool Started { get; init; }
    public bool Completed { get; init; }
    public bool Disposed { get; init; }
    public long CleanupFailures { get; init; }
    public long RunFailures { get; init; }
    public L3VpnTunnelSnapshot L3Vpn { get; init; }
}

/// <summary>Point-in-time counters for the opt-in Layer 3 relay tunnel.</summary>
public readonly record struct L3VpnTunnelSnapshot
{
    public bool Active { get; init; }
    public int NegotiatedMtu { get; init; }
    public int MaxPacketBytes { get; init; }
    public long PacketsToRelay { get; init; }
    public long PacketsFromRelay { get; init; }
    public long BytesToRelay { get; init; }
    public long BytesFromRelay { get; init; }
    public long LocalDrops { get; init; }
}

/// <summary>
/// Runs one composed TUN data plane: a platform device feeding the packet pipeline, UDP NAT and DNS
/// interception, a TCP terminator (gVisor netstack helper when configured, otherwise the
/// in-process managed terminator) and the policy-driven direct/proxy stream handler.
/// <para>
/// Routing: every TCP flow is classified by the configured <see cref="IFlowRouter"/>. DIRECT only
/// happens on an explicit DIRECT decision and only for a non-protected destination, through the
/// direct connector (protected socket adapter by default). PROXY only happens through the proxy
/// connector (an authenticated relay stream by default) and never resolves the original domain
/// locally; fake-IP destination addresses are mapped back with <see cref="IFakeIpDomainLookup"/>.
/// REJECT and every missing/failed proxy path throw instead of falling back to direct. Proxy UDP is
/// not implemented by the relay and is fail-closed unless the caller injects a proxy UDP transport.
/// </para>
/// <para>
/// Ownership: the data plane owns the device and direct/proxy UDP transports (released through the
/// pipeline NAT) and the TCP connectors it was configured with (including caller-provided connectors,
/// which are disposed after the terminator and pipeline). Shutdown order is: cancel run loop, dispose
/// the TCP terminator first, dispose the pipeline (NAT transports, then device), then connectors.
/// The caller keeps ownership of the router, resolver, DNS interceptor and lookup, which are not
/// disposable through this type.
/// </para>
/// </summary>
public sealed class TunDataPlane : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly VpnHoodTcpTerminator? _terminator;
    private readonly GvisorNetstackOptions? _gvisor;
    private readonly L3VpnTunnelOptions? _l3Vpn;
    private readonly Func<CancellationToken, ValueTask<RelayStreamClient>>? _l3RelayFactory;
    private readonly ITunDevice _device;
    private readonly IDirectTcpConnector? _directConnector;
    private readonly IProxyTcpConnector? _proxyConnector;
    private readonly DirectUdpDatagramTransport? _directUdp;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private Task? _shutdownTask;
    private int _started;
    private int _completed;
    private int _disposed;
    private long _runFailures;
    private long _cleanupFailures;
    private int _l3Active;
    private int _l3Mtu;
    private int _l3MaxPacketBytes;
    private long _l3PacketsToRelay;
    private long _l3PacketsFromRelay;
    private long _l3BytesToRelay;
    private long _l3BytesFromRelay;
    private long _l3LocalDrops;

    /// <summary>Creates and wires a data plane. No loop starts until <see cref="StartAsync"/> or <see cref="RunAsync"/>.</summary>
    /// <exception cref="ArgumentException">Neither a router nor a rule engine was supplied, or both a proxy connector and relay factory were supplied.</exception>
    public TunDataPlane(TunDataPlaneOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ProxyTcpConnector is not null && options.RelayClientFactory is not null)
            throw new ArgumentException("ProxyTcpConnector and RelayClientFactory are mutually exclusive.", nameof(options));
        bool l3Mode = options.L3Vpn is not null;
        if (l3Mode)
        {
            options.L3Vpn!.Validate();
            if (options.RelayClientFactory is null)
                throw new ArgumentException("L3Vpn requires RelayClientFactory.", nameof(options));
            if (options.GvisorNetstack is not null)
                throw new ArgumentException("L3Vpn cannot be combined with GvisorNetstack.", nameof(options));
        }
        if (options.GvisorNetstack is not null)
        {
            options.GvisorNetstack.Validate();
            _ = GvisorHelperLocator.ResolveRequired(options.GvisorNetstack.HelperPath);
        }

        ITunDevice? device = null;
        IDatagramTransport? directUdpTransport = null;
        IDatagramTransport? proxyUdpTransport = null;
        IDirectTcpConnector? directTcp = null;
        IProxyTcpConnector? proxyTcp = null;
        VpnHoodTcpTerminator? terminator = null;
        TunPipeline? pipeline = null;
        try
        {
            IDnsInterceptor? dnsInterceptor = options.DnsInterceptor;
            if (dnsInterceptor is null && options.DnsResolver is not null)
                dnsInterceptor = new ResolverDnsInterceptor(options.DnsResolver);

            IFakeIpDomainLookup? fakeIpLookup = options.FakeIpLookup;
            if (fakeIpLookup is null)
            {
                if (options.DnsResolver is not null)
                    fakeIpLookup = new FakeIpDomainLookup(options.DnsResolver);
                else if (dnsInterceptor is ResolverDnsInterceptor resolverInterceptor)
                    fakeIpLookup = new FakeIpDomainLookup(resolverInterceptor.Resolver);
            }

            IFlowRouter router;
            if (options.Router is not null)
            {
                router = options.Router;
            }
            else if (options.RuleEngine is not null)
            {
                router = options.RoutingStateProvider is not null
                    ? new RuleFlowRouter(options.RuleEngine, fakeIpLookup, options.RoutingStateProvider)
                    : new RuleFlowRouter(options.RuleEngine, options.RoutingMode, options.RuntimeState, fakeIpLookup);
            }
            else if (l3Mode)
            {
                router = new RejectAllFlowRouter();
            }
            else
            {
                throw new ArgumentException("Either Router or RuleEngine must be supplied.", nameof(options));
            }

            if (l3Mode)
            {
                // The Layer 3 tunnel OWNS the relay client and raw packet path; legacy proxy and direct
                // connectors are neither created nor advertised in this mode.
            }
            else if (options.DirectTcpConnector is not null)
            {
                directTcp = options.DirectTcpConnector;
            }
            else if (options.EnableDirectTcp)
            {
                directTcp = new ProtectedDirectTcpConnector(options.SocketProtector);
            }

            if (!l3Mode && options.ProxyTcpConnector is not null)
            {
                proxyTcp = options.ProxyTcpConnector;
            }
            else if (!l3Mode && options.RelayClientFactory is not null)
            {
                Func<CancellationToken, ValueTask<RelayStreamClient>> clientFactory = options.RelayClientFactory;
                proxyTcp = new RelayProxyTcpConnector(async cancellationToken =>
                    (IRelayTcpSession)new RelayStreamClientSession(await clientFactory(cancellationToken).ConfigureAwait(false)));
            }

            if (!l3Mode)
            {
                directUdpTransport = options.DirectUdpTransport
                    ?? (options.EnableDirectUdpTransport
                        ? new DirectUdpDatagramTransport(options.DirectUdpOptions, options.SocketProtector)
                        : null);
                proxyUdpTransport = options.ProxyUdpTransport;
                // Share the resolver-derived fake-IP lookup with the relay UDP transport so hostname
                // destinations recovered from fake-IP addresses open the relay flow by original domain.
                if (proxyUdpTransport is RelayProxyUdpTransport relayUdpTransport && fakeIpLookup is not null)
                    relayUdpTransport.TryAttachFakeIpLookup(fakeIpLookup);
            }
            device = options.Device ?? TunDeviceFactory.Create(options.DeviceOptions ?? new TunDeviceOptions());

            var handler = new TunTcpFlowHandler(router, fakeIpLookup, directTcp, proxyTcp);
            if (options.GvisorNetstack is null && !l3Mode)
                terminator = new VpnHoodTcpTerminator(handler, options.TcpTerminatorOptions);
            pipeline = new TunPipeline(
                device,
                router,
                options.PipelineOptions,
                dnsInterceptor,
                directUdpTransport,
                proxyUdpTransport,
                tcpTerminator: null,
                options.Clock);
            pipeline.TcpTerminator = terminator;
            if (terminator is not null)
                terminator.AttachSink(pipeline);

            Router = router;
            DnsInterceptor = dnsInterceptor;
            TcpHandler = handler;
            Pipeline = pipeline;
            _terminator = terminator;
            _gvisor = options.GvisorNetstack;
            _l3Vpn = options.L3Vpn;
            _l3RelayFactory = l3Mode ? options.RelayClientFactory : null;
            _device = device;
            _directConnector = directTcp;
            _proxyConnector = proxyTcp;
            _directUdp = directUdpTransport as DirectUdpDatagramTransport;
        }
        catch
        {
            DisposeOnConstructorFailure(terminator, pipeline, device, directUdpTransport, proxyUdpTransport, directTcp, proxyTcp);
            throw;
        }
    }

    /// <summary>The composed packet pipeline (also the TCP terminator's packet sink).</summary>
    public TunPipeline Pipeline { get; }

    /// <summary>The policy-driven TCP connection handler used by the terminator.</summary>
    public TunTcpFlowHandler TcpHandler { get; }

    /// <summary>The flow router used for TCP and UDP policy decisions.</summary>
    public IFlowRouter Router { get; }

    /// <summary>The DNS interceptor wired into the pipeline, or null when DNS interception is not configured.</summary>
    public IDnsInterceptor? DnsInterceptor { get; }

    /// <summary>True once <see cref="TunDataPlane.DisposeAsync"/> has been entered.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>The run task once started, otherwise an already-completed task.</summary>
    public Task Completion
    {
        get
        {
            lock (_gate)
                return _runTask ?? Task.CompletedTask;
        }
    }

    /// <summary>
    /// Starts the receive loop in the background and returns once it has been started. Starting an
    /// already-running plane is a no-op. A plane is one-shot: starting after the loop completed throws
    /// <see cref="InvalidOperationException"/> and starting after disposal throws
    /// <see cref="ObjectDisposedException"/>. The first start call's cancellation token controls the
    /// run loop; completion (including teardown) is observed through <see cref="Completion"/> or a
    /// previously obtained <see cref="RunAsync"/> task. Run failures and cleanup failures are counted,
    /// never thrown from the run task.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        EnsureStarted(cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Starts the loop (idempotently, same rules as <see cref="StartAsync"/>) and returns a task that
    /// completes after the loop has stopped, the terminator and pipeline were disposed in order, and
    /// connectors were released. Failures are counted, so the returned task completes successfully.
    /// </summary>
    public ValueTask RunAsync(CancellationToken cancellationToken = default)
    {
        EnsureStarted(cancellationToken);
        Task run;
        lock (_gate)
            run = _runTask!;
        return new ValueTask(run);
    }

    /// <summary>Thread-safe bounded counters for every layer of this data plane.</summary>
    public TunDataPlaneSnapshot GetSnapshot()
    {
        bool started;
        bool completed;
        bool disposed;
        lock (_gate)
        {
            started = Volatile.Read(ref _started) != 0;
            completed = Volatile.Read(ref _completed) != 0;
            disposed = Volatile.Read(ref _disposed) != 0;
        }
        return new TunDataPlaneSnapshot
        {
            Pipeline = Pipeline.Counters.GetSnapshot(),
            TcpTerminator = _terminator?.GetStatistics() ?? default,
            TcpFlow = TcpHandler.Counters.GetSnapshot(),
            DirectUdp = _directUdp?.GetSnapshot() ?? default,
            Started = started,
            Completed = completed,
            Disposed = disposed,
            CleanupFailures = Interlocked.Read(ref _cleanupFailures),
            RunFailures = Interlocked.Read(ref _runFailures),
            L3Vpn = new L3VpnTunnelSnapshot
            {
                Active = Volatile.Read(ref _l3Active) != 0,
                NegotiatedMtu = Volatile.Read(ref _l3Mtu),
                MaxPacketBytes = Volatile.Read(ref _l3MaxPacketBytes),
                PacketsToRelay = Interlocked.Read(ref _l3PacketsToRelay),
                PacketsFromRelay = Interlocked.Read(ref _l3PacketsFromRelay),
                BytesToRelay = Interlocked.Read(ref _l3BytesToRelay),
                BytesFromRelay = Interlocked.Read(ref _l3BytesFromRelay),
                LocalDrops = Interlocked.Read(ref _l3LocalDrops),
            },
        };
    }

    /// <summary>
    /// Stops the plane and releases owned resources. Cancels the run loop and waits for it to finish
    /// before running the teardown sequence (terminator, then pipeline/NAT/device, then connectors).
    /// Never throws for cleanup failures (they are counted). Idempotent and safe concurrently with
    /// itself or a running loop. If never started, teardown runs directly. A device that ignores its
    /// cancellation token can delay cancellation until its pending read completes.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task? runTask;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            Volatile.Write(ref _disposed, 1);
            runTask = _runTask;
            cts = _runCts;
        }
        CancelQuietly(cts);
        if (runTask is not null)
        {
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _cleanupFailures);
            }
        }
        try
        {
            await ShutdownAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _cleanupFailures);
        }
    }

    private void EnsureStarted(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(TunDataPlane));
            if (_runTask is not null)
            {
                if (Volatile.Read(ref _completed) == 0)
                    return;
                throw new InvalidOperationException("The TUN data plane has already completed.");
            }
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _runCts = cts;
            Volatile.Write(ref _started, 1);
            _runTask = RunCoreAsync(cts.Token);
        }
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                if (_l3Vpn is not null)
                    await RunL3VpnAsync(_l3Vpn, cancellationToken).ConfigureAwait(false);
                else if (_gvisor is not null)
                    await RunGvisorAsync(_gvisor, cancellationToken).ConfigureAwait(false);
                else
                    await Pipeline.RunAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                LastRunError = ex;
                Interlocked.Increment(ref _runFailures);
            }
        }
        finally
        {
            await ShutdownAsync().ConfigureAwait(false);
            Volatile.Write(ref _completed, 1);
        }
    }

    /// <summary>The exception that ended the run loop, when it was not ordinary cancellation.</summary>
    public Exception? LastRunError { get; private set; }

    /// <summary>
    /// Opt-in Layer 3 path: negotiate a TSLV/1 session on the reserved relay stream and exchange whole
    /// raw IP packets between the TUN device and the authenticated gateway stream. No TCP/UDP flow
    /// proxy, fake-IP, DNS interception or protected-destination filter is applied to these packets;
    /// address admission and network allowlists are enforced by the gateway.
    /// </summary>
    private async Task RunL3VpnAsync(L3VpnTunnelOptions tunnel, CancellationToken cancellationToken)
    {
        Func<CancellationToken, ValueTask<RelayStreamClient>> factory = _l3RelayFactory!;
        RelayStreamClient? relay = null;
        Stream? stream = null;
        L3VpnClientSession? session = null;
        try
        {
            relay = await factory(cancellationToken).ConfigureAwait(false);
            stream = await relay.OpenL3VpnAsync(cancellationToken).ConfigureAwait(false);
            session = await L3VpnClientSession.ConnectAsync(stream, tunnel.Client, cancellationToken).ConfigureAwait(false);
            int maxPacketBytes = Math.Min(tunnel.MaxPacketBytes, session.MaxPacketBytes);
            Volatile.Write(ref _l3Mtu, session.Mtu);
            Volatile.Write(ref _l3MaxPacketBytes, maxPacketBytes);
            Volatile.Write(ref _l3Active, 1);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task upload = PumpL3DeviceToSessionAsync(_device, session, maxPacketBytes, linked.Token);
            Task download = PumpL3SessionToDeviceAsync(session, _device, maxPacketBytes, linked.Token);
            Task first = await Task.WhenAny(upload, download).ConfigureAwait(false);
            bool sendBye = ReferenceEquals(first, upload) && upload.IsCompletedSuccessfully;
            await linked.CancelAsync().ConfigureAwait(false);
            if (sendBye)
                await CloseL3VpnSessionBestEffortAsync(session).ConfigureAwait(false);
            try
            {
                await Task.WhenAll(upload, download).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested)
            {
                // One direction ended normally; the paired pump was cancelled by this loop.
            }
        }
        finally
        {
            Volatile.Write(ref _l3Active, 0);
            if (session is not null)
                await CloseL3VpnSessionBestEffortAsync(session).ConfigureAwait(false);
            if (stream is not null)
            {
                try { await stream.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            if (relay is not null)
            {
                try { await relay.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// A bounded best-effort bye for the Layer 3 session. The stream can apply backpressure from a
    /// stalled relay flow-control window; writing the bye with an infinite token would keep the run
    /// loop (and therefore TUN teardown and OS state restore) blocked indefinitely.
    /// </summary>
    internal static readonly TimeSpan L3VpnCloseTimeout = TimeSpan.FromSeconds(2);

    internal static async Task CloseL3VpnSessionBestEffortAsync(L3VpnClientSession session)
    {
        using var timeout = new CancellationTokenSource(L3VpnCloseTimeout);
        await session.CloseAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task PumpL3DeviceToSessionAsync(ITunDevice device, L3VpnClientSession session, int maxPacketBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[maxPacketBytes];
        while (true)
        {
            int read = await device.ReadPacketAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return;
            if (read < 0)
            {
                Interlocked.Increment(ref _l3LocalDrops);
                continue;
            }
            bool accepted = await session.SendPacketAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (!accepted)
            {
                Interlocked.Increment(ref _l3LocalDrops);
                continue;
            }
            Interlocked.Increment(ref _l3PacketsToRelay);
            Interlocked.Add(ref _l3BytesToRelay, read);
        }
    }

    private async Task PumpL3SessionToDeviceAsync(L3VpnClientSession session, ITunDevice device, int maxPacketBytes, CancellationToken cancellationToken)
    {
        while (true)
        {
            byte[]? packet = await session.ReadPacketAsync(cancellationToken).ConfigureAwait(false);
            if (packet is null)
                return;
            if (packet.Length > maxPacketBytes)
            {
                Interlocked.Increment(ref _l3LocalDrops);
                continue;
            }
            await device.WritePacketAsync(packet, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _l3PacketsFromRelay);
            Interlocked.Add(ref _l3BytesFromRelay, packet.Length);
        }
    }

    /// <summary>Flow router placeholder for Layer 3 mode, where the raw packet path bypasses FlowRouter.</summary>
    private sealed class RejectAllFlowRouter : IFlowRouter
    {
        public FlowDecision Decide(FlowKey flow, string? domain) => FlowDecision.Reject("l3-vpn-bypasses-flow-router");
    }

    /// <summary>
    /// gVisor netstack path. This loop keeps ownership of the device: TCP packets go to the helper
    /// (which terminates them and hands flows back through <see cref="GvisorTcpBridge"/>), while
    /// every other packet goes through the normal pipeline (UDP NAT, DNS interception, ICMP drop).
    /// The helper's outbound packets are written back through the pipeline's serialized writer.
    /// </summary>
    private async Task RunGvisorAsync(GvisorNetstackOptions gvisorOptions, CancellationToken cancellationToken)
    {
        gvisorOptions.Validate();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = linked.Token;
        await using var bridge = new GvisorTcpBridge(TcpHandler);
        GvisorNetstackProcess? helper = null;
        Task? natTask = null;
        Task? helperOutput = null;
        Task? deviceRead = null;
        try
        {
            helper = GvisorNetstackProcess.Start(gvisorOptions, bridge.EndPoint, bridge.Token);
            natTask = Pipeline.RunNatAsync(token).AsTask();
            helperOutput = PumpHelperPacketsAsync(helper, token);
            deviceRead = ReadDevicePacketsAsync(helper, token);

            Task first = await Task.WhenAny(deviceRead, helperOutput).ConfigureAwait(false);
            if (first == helperOutput && !token.IsCancellationRequested)
            {
                await helperOutput.ConfigureAwait(false);
                throw helper.CreateFailure("The gVisor helper stopped unexpectedly");
            }

            linked.Cancel();
            await deviceRead.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            try { linked.Cancel(); } catch (ObjectDisposedException) { }
            if (helper is not null)
            {
                try { await helper.DisposeAsync().ConfigureAwait(false); } catch (Exception) { Interlocked.Increment(ref _cleanupFailures); }
            }
            try { await bridge.DisposeAsync().ConfigureAwait(false); } catch (Exception) { Interlocked.Increment(ref _cleanupFailures); }
            if (helperOutput is not null)
            {
                try { await helperOutput.ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception) { Interlocked.Increment(ref _cleanupFailures); }
            }
            if (deviceRead is not null)
            {
                try { await deviceRead.ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception) { Interlocked.Increment(ref _cleanupFailures); }
            }
            if (natTask is not null)
            {
                try { await natTask.ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception) { Interlocked.Increment(ref _cleanupFailures); }
            }
        }
    }

    private async Task ReadDevicePacketsAsync(GvisorNetstackProcess helper, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[Math.Max(65535, Pipeline.Options.MaxPacketLength)];
        while (!cancellationToken.IsCancellationRequested)
        {
            int count;
            try
            {
                count = await _device.ReadPacketAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                Pipeline.RecordDeviceReadFailure();
                return;
            }

            if (count == 0) return;
            if (count < 0 || count > buffer.Length)
            {
                Pipeline.RecordMalformedInput();
                continue;
            }

            ReadOnlyMemory<byte> packet = buffer.AsMemory(0, count);
            if (Pipeline.TryAcceptExternalTcp(packet))
                await helper.SendPacketAsync(packet, cancellationToken).ConfigureAwait(false);
            else
                await Pipeline.ProcessPacketAsync(packet, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PumpHelperPacketsAsync(GvisorNetstackProcess helper, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            byte[]? packet = await helper.ReadPacketAsync(cancellationToken).ConfigureAwait(false);
            if (packet is null) return;
            if (packet.Length == 0) continue;
            await Pipeline.WritePacketAsync(packet, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task ShutdownAsync()
    {
        lock (_gate)
            return _shutdownTask ??= ShutdownCoreAsync();
    }

    private async Task ShutdownCoreAsync()
    {
        CancellationTokenSource? cts;
        lock (_gate)
            cts = _runCts;
        CancelQuietly(cts);

        if (_terminator is not null)
        {
            try
            {
                await _terminator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _cleanupFailures);
            }
        }

        try
        {
            await Pipeline.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _cleanupFailures);
        }

        await DisposeConnectorAsync(_proxyConnector).ConfigureAwait(false);
        if (!ReferenceEquals(_directConnector, _proxyConnector))
            await DisposeConnectorAsync(_directConnector).ConfigureAwait(false);

        try
        {
            cts?.Dispose();
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _cleanupFailures);
        }
    }

    private async Task DisposeConnectorAsync(object? connector)
    {
        if (connector is null)
            return;
        try
        {
            if (connector is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else if (connector is IDisposable disposable)
                disposable.Dispose();
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _cleanupFailures);
        }
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void DisposeOnConstructorFailure(
        VpnHoodTcpTerminator? terminator,
        TunPipeline? pipeline,
        ITunDevice? device,
        IDatagramTransport? directUdp,
        IDatagramTransport? proxyUdp,
        IDirectTcpConnector? directTcp,
        IProxyTcpConnector? proxyTcp)
    {
        DisposeBlocking(terminator);
        if (pipeline is not null)
        {
            DisposeBlocking(pipeline);
        }
        else
        {
            DisposeBlocking(directUdp);
            if (!ReferenceEquals(directUdp, proxyUdp))
                DisposeBlocking(proxyUdp);
            DisposeBlocking(device);
        }
        DisposeBlocking(directTcp);
        if (!ReferenceEquals(directTcp, proxyTcp))
            DisposeBlocking(proxyTcp);
    }

    private static void DisposeBlocking(object? resource)
    {
        if (resource is null)
            return;
        try
        {
            if (resource is IAsyncDisposable asyncDisposable)
            {
                ValueTask task = asyncDisposable.DisposeAsync();
                if (!task.IsCompletedSuccessfully)
                    task.AsTask().GetAwaiter().GetResult();
            }
            else if (resource is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch (Exception)
        {
        }
    }
}
