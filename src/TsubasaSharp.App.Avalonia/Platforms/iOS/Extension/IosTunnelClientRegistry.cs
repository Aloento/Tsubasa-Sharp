using TsubasaSharp.Client.Core.Tunneling;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS.Extension;

/// <summary>
/// Process-local registration point for the latest raw-IP client runtime inside the packet-tunnel extension.
/// The runtime implementation registers once from its extension composition before StartTunnel; the provider
/// asks for a profile-configured factory after resolving the relay and reading the derived session key.
/// </summary>
internal static class IosTunnelClientRegistry
{
    private static readonly object Gate = new();
    private static Func<IosTunnelConfiguration, IRawIpTunnelClientFactory?>? _provider;

    /// <summary>Registers a provider that builds a factory from the profile wire settings for each tunnel start.</summary>
    internal static IDisposable RegisterFactory(Func<IosTunnelConfiguration, IRawIpTunnelClientFactory?> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (Gate)
        {
            if (_provider is not null)
                throw new InvalidOperationException("An iOS raw-IP tunnel client factory provider is already registered.");
            _provider = provider;
        }

        return new Registration(provider);
    }

    /// <summary>Registers a ready factory whose implementation already configures its own wire tuning and UDP path.</summary>
    internal static IDisposable RegisterFactory(IRawIpTunnelClientFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return RegisterFactory(_ => factory);
    }

    internal static IRawIpTunnelClientFactory? ResolveFactory(IosTunnelConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Func<IosTunnelConfiguration, IRawIpTunnelClientFactory?>? provider = Volatile.Read(ref _provider);
        return provider?.Invoke(configuration);
    }

    private static void Unregister(Func<IosTunnelConfiguration, IRawIpTunnelClientFactory?> provider)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_provider, provider))
                _provider = null;
        }
    }

    private sealed class Registration : IDisposable
    {
        private readonly Func<IosTunnelConfiguration, IRawIpTunnelClientFactory?> _provider;
        private int _disposed;

        internal Registration(Func<IosTunnelConfiguration, IRawIpTunnelClientFactory?> provider)
        {
            _provider = provider;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Unregister(_provider);
        }
    }
}
