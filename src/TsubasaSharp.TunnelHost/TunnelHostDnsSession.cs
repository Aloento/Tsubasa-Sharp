using TsubasaSharp.Dns;

namespace TsubasaSharp.TunnelHost;

/// <summary>
/// One host-owned encrypted/stream DNS stack and the resolver that references its transports. The resolver
/// itself owns no disposable resources; disposal releases the stack exactly once after the data plane stops.
/// </summary>
internal sealed class TunnelHostDnsSession(DnsTransportStack stack, DnsResolver resolver) : IDisposable
{
    private int _disposed;

    public DnsTransportStack Stack { get; } = stack ?? throw new ArgumentNullException(nameof(stack));
    public DnsResolver Resolver { get; } = resolver ?? throw new ArgumentNullException(nameof(resolver));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            Stack.Dispose();
    }
}
