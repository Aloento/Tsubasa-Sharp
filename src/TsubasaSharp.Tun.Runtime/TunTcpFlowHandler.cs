using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Routing;
using TsubasaSharp.TcpStack;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>Bounded reasons a TCP flow was rejected before or instead of relay setup.</summary>
public enum TunFlowRejectReason : byte
{
    InvalidFlow = 0,
    RuleReject,
    RouterFailed,
    DirectUnavailable,
    ProtectedDirectDestination,
    ProxyUnavailable,
}

/// <summary>
/// A TCP flow was refused by policy or because the required connector is unavailable. The message
/// names only the bounded reason; it never contains a target, domain, address or payload.
/// </summary>
public sealed class TunFlowRejectedException : IOException
{
    public TunFlowRejectedException(TunFlowRejectReason reason)
        : base(Describe(reason))
    {
        Reason = reason;
    }

    public TunFlowRejectedException(TunFlowRejectReason reason, Exception innerException)
        : base(Describe(reason), innerException)
    {
        Reason = reason;
    }

    public TunFlowRejectReason Reason { get; }

    private static string Describe(TunFlowRejectReason reason) => reason switch
    {
        TunFlowRejectReason.InvalidFlow => "The TCP flow description is invalid.",
        TunFlowRejectReason.RuleReject => "The TCP flow was rejected by routing policy.",
        TunFlowRejectReason.RouterFailed => "TCP flow routing failed closed.",
        TunFlowRejectReason.DirectUnavailable => "No direct TCP connector is configured.",
        TunFlowRejectReason.ProtectedDirectDestination => "A protected destination cannot be reached directly.",
        TunFlowRejectReason.ProxyUnavailable => "No proxy TCP connector is configured.",
        _ => "The TCP flow was rejected.",
    };
}

/// <summary>Thread-safe, fixed-size counters for one <see cref="TunTcpFlowHandler"/>.</summary>
public sealed class TunTcpFlowCounters
{
    private long _handled;
    private long _invalidFlows;
    private long _directAttempts;
    private long _directConnected;
    private long _directFailed;
    private long _directUnavailable;
    private long _directProtectedRejected;
    private long _proxyAttempts;
    private long _proxyConnected;
    private long _proxyFailed;
    private long _proxyUnavailable;
    private long _policyRejected;
    private long _routerFailed;
    private long _domainLookupFailed;
    private long _active;

    internal void RecordHandled() => Interlocked.Increment(ref _handled);
    internal void RecordInvalidFlow() => Interlocked.Increment(ref _invalidFlows);
    internal void RecordDirectAttempt() => Interlocked.Increment(ref _directAttempts);
    internal void RecordDirectConnected() => Interlocked.Increment(ref _directConnected);
    internal void RecordDirectFailed() => Interlocked.Increment(ref _directFailed);
    internal void RecordDirectUnavailable() => Interlocked.Increment(ref _directUnavailable);
    internal void RecordDirectProtectedRejected() => Interlocked.Increment(ref _directProtectedRejected);
    internal void RecordProxyAttempt() => Interlocked.Increment(ref _proxyAttempts);
    internal void RecordProxyConnected() => Interlocked.Increment(ref _proxyConnected);
    internal void RecordProxyFailed() => Interlocked.Increment(ref _proxyFailed);
    internal void RecordProxyUnavailable() => Interlocked.Increment(ref _proxyUnavailable);
    internal void RecordPolicyRejected() => Interlocked.Increment(ref _policyRejected);
    internal void RecordRouterFailed() => Interlocked.Increment(ref _routerFailed);
    internal void RecordDomainLookupFailed() => Interlocked.Increment(ref _domainLookupFailed);
    internal void RecordActive(int delta) => Interlocked.Add(ref _active, delta);

    public TunTcpFlowSnapshot GetSnapshot() => new()
    {
        Active = Interlocked.Read(ref _active),
        Handled = Interlocked.Read(ref _handled),
        InvalidFlows = Interlocked.Read(ref _invalidFlows),
        DirectAttempts = Interlocked.Read(ref _directAttempts),
        DirectConnected = Interlocked.Read(ref _directConnected),
        DirectFailed = Interlocked.Read(ref _directFailed),
        DirectUnavailable = Interlocked.Read(ref _directUnavailable),
        DirectProtectedRejected = Interlocked.Read(ref _directProtectedRejected),
        ProxyAttempts = Interlocked.Read(ref _proxyAttempts),
        ProxyConnected = Interlocked.Read(ref _proxyConnected),
        ProxyFailed = Interlocked.Read(ref _proxyFailed),
        ProxyUnavailable = Interlocked.Read(ref _proxyUnavailable),
        PolicyRejected = Interlocked.Read(ref _policyRejected),
        RouterFailed = Interlocked.Read(ref _routerFailed),
        DomainLookupFailed = Interlocked.Read(ref _domainLookupFailed),
    };
}

/// <summary>Bounded snapshot of TCP flow handler counters.</summary>
public readonly record struct TunTcpFlowSnapshot
{
    /// <summary>Flows whose handler is currently running (accepted and not yet closed).</summary>
    public long Active { get; init; }
    public long Handled { get; init; }
    public long InvalidFlows { get; init; }
    public long DirectAttempts { get; init; }
    public long DirectConnected { get; init; }
    public long DirectFailed { get; init; }
    public long DirectUnavailable { get; init; }
    public long DirectProtectedRejected { get; init; }
    public long ProxyAttempts { get; init; }
    public long ProxyConnected { get; init; }
    public long ProxyFailed { get; init; }
    public long ProxyUnavailable { get; init; }
    public long PolicyRejected { get; init; }
    public long RouterFailed { get; init; }
    public long DomainLookupFailed { get; init; }
}

/// <summary>
/// The policy-enforcing TCP connection handler behind <c>VpnHoodTcpTerminator</c>.
/// <list type="bullet">
/// <item><description><see cref="FlowAction.Direct"/> uses only <see cref="IDirectTcpConnector"/> and only for a destination
/// classified public; it never resolves the domain and never falls back to a proxy.</description></item>
/// <item><description><see cref="FlowAction.Proxy"/> uses only <see cref="IProxyTcpConnector"/>, forwards the restored original
/// domain verbatim (or the literal destination IP text when no domain exists) and never uses the direct connector.</description></item>
/// <item><description><see cref="FlowAction.Reject"/> is counted and throws so the terminator closes just this flow.</description></item>
/// </list>
/// Every router exception and connector failure is counted and ends only the affected flow. No target,
/// domain, address or payload is included in any thrown message or counter. The handler does not own
/// its connectors; <see cref="TunDataPlane"/> disposes those after the terminator.
/// </summary>
public sealed class TunTcpFlowHandler : ITcpConnectionHandler
{
    private readonly IFlowRouter _router;
    private readonly IFakeIpDomainLookup? _fakeIpLookup;
    private readonly IDirectTcpConnector? _directConnector;
    private readonly IProxyTcpConnector? _proxyConnector;
    private readonly TunTcpFlowCounters _counters;
    private readonly bool _allowProtectedDestinations;

    public TunTcpFlowHandler(
        IFlowRouter router,
        IFakeIpDomainLookup? fakeIpLookup = null,
        IDirectTcpConnector? directConnector = null,
        IProxyTcpConnector? proxyConnector = null,
        TunTcpFlowCounters? counters = null,
        bool allowProtectedDestinations = false)
    {
        ArgumentNullException.ThrowIfNull(router);
        _router = router;
        _fakeIpLookup = fakeIpLookup;
        _directConnector = directConnector;
        _proxyConnector = proxyConnector;
        _counters = counters ?? new TunTcpFlowCounters();
        _allowProtectedDestinations = allowProtectedDestinations;
    }

    public TunTcpFlowCounters Counters => _counters;

    public async ValueTask<Stream> HandleAsync(TcpFlowContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        _counters.RecordActive(1);
        try
        {
            return await HandleCoreAsync(context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _counters.RecordActive(-1);
        }
    }

    private async ValueTask<Stream> HandleCoreAsync(TcpFlowContext context, CancellationToken cancellationToken)
    {
        _counters.RecordHandled();

        if (!TryCreateFlow(context, out FlowKey flow))
        {
            _counters.RecordInvalidFlow();
            throw new TunFlowRejectedException(TunFlowRejectReason.InvalidFlow);
        }

        string? domain = null;
        IFakeIpDomainLookup? lookup = _fakeIpLookup;
        if (lookup is not null)
        {
            try
            {
                if (lookup.TryGetDomain(flow.DestinationAddress, out string mapped) && !string.IsNullOrWhiteSpace(mapped))
                    domain = mapped;
            }
            catch (Exception)
            {
                // Continue without a domain: the router must fail closed for anything it cannot classify.
                _counters.RecordDomainLookupFailed();
            }
        }

        FlowDecision decision;
        try
        {
            decision = _router.Decide(flow, domain);
        }
        catch (Exception ex)
        {
            _counters.RecordRouterFailed();
            throw new TunFlowRejectedException(TunFlowRejectReason.RouterFailed, ex);
        }

        switch (decision.Action)
        {
            case FlowAction.Reject:
                _counters.RecordPolicyRejected();
                throw new TunFlowRejectedException(TunFlowRejectReason.RuleReject);
            case FlowAction.Direct:
                return await ConnectDirectAsync(context.Destination, flow.DestinationAddress, cancellationToken).ConfigureAwait(false);
            case FlowAction.Proxy:
                return await ConnectProxyAsync(context.Destination, domain, cancellationToken).ConfigureAwait(false);
            default:
                _counters.RecordPolicyRejected();
                throw new TunFlowRejectedException(TunFlowRejectReason.RuleReject);
        }
    }

    private async ValueTask<Stream> ConnectDirectAsync(IPEndPoint destination, IpAddress destinationAddress, CancellationToken cancellationToken)
    {
        _counters.RecordDirectAttempt();
        IDirectTcpConnector? connector = _directConnector;
        if (connector is null)
        {
            _counters.RecordDirectUnavailable();
            throw new TunFlowRejectedException(TunFlowRejectReason.DirectUnavailable);
        }
        if (!_allowProtectedDestinations && ProtectedDestination.IsProtected(destinationAddress))
        {
            _counters.RecordDirectProtectedRejected();
            throw new TunFlowRejectedException(TunFlowRejectReason.ProtectedDirectDestination);
        }

        try
        {
            Stream stream = await connector.ConnectAsync(destination, cancellationToken).ConfigureAwait(false);
            if (stream is null)
                throw new IOException("The direct TCP connector returned no stream.");
            _counters.RecordDirectConnected();
            return stream;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _counters.RecordDirectFailed();
            throw;
        }
    }

    private async ValueTask<Stream> ConnectProxyAsync(IPEndPoint destination, string? domain, CancellationToken cancellationToken)
    {
        _counters.RecordProxyAttempt();
        IProxyTcpConnector? connector = _proxyConnector;
        if (connector is null)
        {
            _counters.RecordProxyUnavailable();
            throw new TunFlowRejectedException(TunFlowRejectReason.ProxyUnavailable);
        }

        string host = domain ?? destination.Address.ToString();
        try
        {
            Stream stream = await connector.OpenTcpAsync(host, destination.Port, cancellationToken).ConfigureAwait(false);
            if (stream is null)
                throw new IOException("The proxy TCP connector returned no stream.");
            _counters.RecordProxyConnected();
            return stream;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _counters.RecordProxyFailed();
            throw;
        }
    }

    private static bool TryCreateFlow(TcpFlowContext context, out FlowKey flow)
    {
        flow = default;
        IPEndPoint? destination = context.Destination;
        IPEndPoint? source = context.Source;
        if (destination is null || source is null)
            return false;
        AddressFamily family = destination.AddressFamily;
        if (family != source.AddressFamily || family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            return false;
        int destinationPort = destination.Port;
        int sourcePort = source.Port;
        if (destinationPort is < 1 or > 65535 || sourcePort is < 0 or > 65535)
            return false;

        try
        {
            IpAddress destinationAddress = IpAddress.Read(destination.Address.GetAddressBytes(), family);
            IpAddress sourceAddress = IpAddress.Read(source.Address.GetAddressBytes(), family);
            flow = new FlowKey(family, IpProtocol.Tcp, sourceAddress, sourcePort, destinationAddress, destinationPort);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
