using TsubasaSharp.TcpStack;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunTcpFlowHandlerTests
{
    private static TcpFlowContext Context(
        string destinationIp, int destinationPort, CancellationToken cancellationToken = default,
        string sourceIp = "10.0.0.2", int sourcePort = 40000)
        => new(1, new IPEndPoint(IPAddress.Parse(destinationIp), destinationPort), new IPEndPoint(IPAddress.Parse(sourceIp), sourcePort), new MemoryStream(), cancellationToken);

    [Fact]
    public async Task RejectDecision_CountsPolicyRejection_AndNeverCallsConnectors()
    {
        var router = new RecordingRouter { Handler = static (_, _) => FlowDecision.Reject("blocked for test") };
        var direct = new RecordingDirectTcpConnector();
        var proxy = new RecordingProxyTcpConnector();
        var handler = new TunTcpFlowHandler(router, null, direct, proxy);

        TunFlowRejectedException error = await Assert.ThrowsAsync<TunFlowRejectedException>(
            async () => await handler.HandleAsync(Context("203.0.113.10", 443), CancellationToken.None));
        Assert.Equal(TunFlowRejectReason.RuleReject, error.Reason);
        Assert.DoesNotContain("203.0.113.10", error.Message, StringComparison.Ordinal);
        TunTcpFlowSnapshot counters = handler.Counters.GetSnapshot();
        Assert.Equal(1, counters.Handled);
        Assert.Equal(1, counters.PolicyRejected);
        Assert.Equal(0, counters.DirectAttempts);
        Assert.Equal(0, counters.ProxyAttempts);
        Assert.Empty(direct.Calls);
        Assert.Empty(proxy.Calls);
        Assert.Single(router.Calls);
    }

    [Fact]
    public async Task ProxyDecision_WithoutProxyConnector_FailsClosed_AndDoesNotTouchDirect()
    {
        var router = new RecordingRouter { Handler = static (_, _) => FlowDecision.Proxy("proxy for test") };
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var handler = new TunTcpFlowHandler(router, null, direct, proxyConnector: null);

        TunFlowRejectedException error = await Assert.ThrowsAsync<TunFlowRejectedException>(
            async () => await handler.HandleAsync(Context("203.0.113.10", 443), CancellationToken.None));
        Assert.Equal(TunFlowRejectReason.ProxyUnavailable, error.Reason);
        Assert.DoesNotContain("203.0.113.10", error.Message, StringComparison.Ordinal);
        TunTcpFlowSnapshot counters = handler.Counters.GetSnapshot();
        Assert.Equal(1, counters.Handled);
        Assert.Equal(1, counters.ProxyAttempts);
        Assert.Equal(1, counters.ProxyUnavailable);
        Assert.Equal(0, counters.ProxyFailed);
        Assert.Equal(0, counters.DirectAttempts);
        Assert.Empty(direct.Calls);
    }

    [Fact]
    public async Task ProxyDecision_ConnectorThrows_DoesNotFallBackToDirect()
    {
        var router = new RecordingRouter { Handler = static (_, _) => FlowDecision.Proxy("proxy for test") };
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var proxy = new RecordingProxyTcpConnector((_, _, _) => ValueTask.FromException<Stream>(new IOException("simulated proxy failure")));
        var handler = new TunTcpFlowHandler(router, null, direct, proxy);

        IOException error = await Assert.ThrowsAsync<IOException>(
            async () => await handler.HandleAsync(Context("203.0.113.10", 443), CancellationToken.None));
        Assert.IsType<IOException>(error);
        Assert.Equal(("203.0.113.10", 443), Assert.Single(proxy.Calls));
        Assert.Empty(direct.Calls);
        TunTcpFlowSnapshot counters = handler.Counters.GetSnapshot();
        Assert.Equal(1, counters.Handled);
        Assert.Equal(1, counters.ProxyAttempts);
        Assert.Equal(1, counters.ProxyFailed);
        Assert.Equal(0, counters.ProxyConnected);
        Assert.Equal(0, counters.ProxyUnavailable);
        Assert.Equal(0, counters.DirectAttempts);
        Assert.Equal(0, counters.DirectConnected);
    }

    [Fact]
    public async Task ProxyDecision_UsesRestoredDomain_Verbatim_AndNeverCallsDirect()
    {
        var lookup = new RecordingFakeIpLookup();
        lookup.Map("198.18.0.42", "mapped.example.test");
        var router = new RecordingRouter { Handler = static (_, _) => FlowDecision.Proxy("domain rule") };
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var proxy = new RecordingProxyTcpConnector((_, _, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var handler = new TunTcpFlowHandler(router, lookup, direct, proxy);

        Stream stream = await handler.HandleAsync(Context("198.18.0.42", 8443), CancellationToken.None);
        await stream.DisposeAsync();
        Assert.Equal(("mapped.example.test", 8443), Assert.Single(proxy.Calls));
        Assert.Empty(direct.Calls);
        Assert.Equal("mapped.example.test", Assert.Single(router.Calls).Domain);
        Assert.Equal(1, lookup.Calls);
        TunTcpFlowSnapshot counters = handler.Counters.GetSnapshot();
        Assert.Equal(1, counters.ProxyAttempts);
        Assert.Equal(1, counters.ProxyConnected);
        Assert.Equal(0, counters.ProxyFailed);
        Assert.Equal(0, counters.DirectAttempts);
    }

    [Fact]
    public async Task ExplicitDirect_ToProtectedDestination_IsRejected_WithoutCallingConnector()
    {
        var router = new RecordingRouter { Handler = static (_, _) => FlowDecision.Direct("explicit direct") };
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var proxy = new RecordingProxyTcpConnector();
        var handler = new TunTcpFlowHandler(router, null, direct, proxy);

        TunFlowRejectedException error = await Assert.ThrowsAsync<TunFlowRejectedException>(
            async () => await handler.HandleAsync(Context("127.0.0.1", 8080), CancellationToken.None));
        Assert.Equal(TunFlowRejectReason.ProtectedDirectDestination, error.Reason);
        Assert.DoesNotContain("127.0.0.1", error.Message, StringComparison.Ordinal);
        Assert.Empty(direct.Calls);
        Assert.Empty(proxy.Calls);
        TunTcpFlowSnapshot counters = handler.Counters.GetSnapshot();
        Assert.Equal(1, counters.DirectAttempts);
        Assert.Equal(1, counters.DirectProtectedRejected);
        Assert.Equal(0, counters.DirectUnavailable);
        Assert.Equal(0, counters.DirectFailed);
        Assert.Equal(0, counters.ProxyAttempts);
    }

    [Fact]
    public async Task DirectDecision_WithoutDirectConnector_FailsClosed()
    {
        var router = new RecordingRouter { Handler = static (_, _) => FlowDecision.Direct("explicit direct") };
        var proxy = new RecordingProxyTcpConnector((_, _, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var handler = new TunTcpFlowHandler(router, null, directConnector: null, proxy);

        TunFlowRejectedException error = await Assert.ThrowsAsync<TunFlowRejectedException>(
            async () => await handler.HandleAsync(Context("203.0.113.10", 443), CancellationToken.None));
        Assert.Equal(TunFlowRejectReason.DirectUnavailable, error.Reason);
        Assert.Empty(proxy.Calls);
        TunTcpFlowSnapshot counters = handler.Counters.GetSnapshot();
        Assert.Equal(1, counters.DirectAttempts);
        Assert.Equal(1, counters.DirectUnavailable);
        Assert.Equal(0, counters.ProxyAttempts);
    }

    [Fact]
    public async Task RouterFailure_IsCounted_AndFailsClosed()
    {
        var failure = new InvalidOperationException("router failure for test");
        var router = new RecordingRouter { Handler = (_, _) => throw failure };
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var proxy = new RecordingProxyTcpConnector((_, _, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var handler = new TunTcpFlowHandler(router, null, direct, proxy);

        TunFlowRejectedException error = await Assert.ThrowsAsync<TunFlowRejectedException>(
            async () => await handler.HandleAsync(Context("203.0.113.10", 443), CancellationToken.None));
        Assert.Equal(TunFlowRejectReason.RouterFailed, error.Reason);
        Assert.Same(failure, error.InnerException);
        Assert.Empty(direct.Calls);
        Assert.Empty(proxy.Calls);
        TunTcpFlowSnapshot counters = handler.Counters.GetSnapshot();
        Assert.Equal(1, counters.RouterFailed);
        Assert.Equal(0, counters.DirectAttempts);
        Assert.Equal(0, counters.ProxyAttempts);
    }

    [Fact]
    public async Task FakeIpLookupFailure_IsCounted_AndProxyUsesLiteralAddress()
    {
        var lookup = new RecordingFakeIpLookup { Exception = new InvalidOperationException("lookup failure for test") };
        var router = new RecordingRouter { Handler = static (_, _) => FlowDecision.Proxy("match") };
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var proxy = new RecordingProxyTcpConnector((_, _, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var handler = new TunTcpFlowHandler(router, lookup, direct, proxy);

        Stream stream = await handler.HandleAsync(Context("203.0.113.10", 443), CancellationToken.None);
        await stream.DisposeAsync();
        Assert.Equal(("203.0.113.10", 443), Assert.Single(proxy.Calls));
        Assert.Empty(direct.Calls);
        Assert.Equal(1, handler.Counters.GetSnapshot().DomainLookupFailed);
        Assert.Equal(1, handler.Counters.GetSnapshot().ProxyConnected);
        Assert.Equal(0, handler.Counters.GetSnapshot().DirectAttempts);
    }

    [Fact]
    public async Task CanceledToken_Propagates_WithoutConsultingRouterOrConnectors()
    {
        var router = new RecordingRouter { Handler = static (_, _) => FlowDecision.Direct("should not be consulted") };
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var handler = new TunTcpFlowHandler(router, null, direct, proxyConnector: null);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await handler.HandleAsync(Context("203.0.113.10", 443, cts.Token), cts.Token));
        Assert.Empty(router.Calls);
        Assert.Empty(direct.Calls);
        TunTcpFlowSnapshot counters = handler.Counters.GetSnapshot();
        Assert.Equal(0, counters.Handled);
        Assert.Equal(0, counters.DirectAttempts);
        Assert.Equal(0, counters.DirectFailed);
        Assert.Equal(0, counters.PolicyRejected);
    }
}
