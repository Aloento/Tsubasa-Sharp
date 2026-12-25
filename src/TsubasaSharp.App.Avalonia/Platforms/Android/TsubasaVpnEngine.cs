using Android.OS;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Creates the data-plane engine for one VPN start attempt. This is the only seam a future engine host needs
/// to implement; without a registered factory the service reports Blocked/EngineUnavailable and never Running.
/// </summary>
public interface ITsubasaVpnEngineFactory
{
    /// <summary>
    /// Creates the engine and starts its protected transports before the platform TUN is established.
    /// Every outbound socket must be protected through <see cref="TsubasaVpnEngineContext.ProtectSocket(int)"/>;
    /// if protection fails, creation must fail. Return null when the engine is unavailable.
    /// The engine must observe the cancellation token promptly and dispose any partially created resources.
    /// </summary>
    Task<ITsubasaVpnEngine?> CreateAsync(TsubasaVpnEngineContext context, CancellationToken cancellationToken);
}

/// <summary>The per-start data-plane instance; a future engine owns packet processing and DNS/rules wiring.</summary>
public interface ITsubasaVpnEngine : IDisposable
{
    /// <summary>
    /// Must become true only after <see cref="AttachAsync"/> has completed and the engine is processing the TUN.
    /// The service enters Running only when this is true after AttachAsync.
    /// </summary>
    bool IsReady { get; }

    /// <summary>
    /// Called once after the platform TUN is established. The engine must begin reading it and return when ready.
    /// The service owns the descriptor: engines must not close or detach it, and the service closes it after Dispose.
    /// The engine must observe the cancellation token promptly and return or throw when it is signaled.
    /// </summary>
    Task AttachAsync(TsubasaVpnTunnel tunnel, CancellationToken cancellationToken);
}

/// <summary>Per-start helper passed to the engine factory; sockets must be protected before the TUN is established.</summary>
public sealed class TsubasaVpnEngineContext
{
    private readonly TsubasaVpnService _service;

    internal TsubasaVpnEngineContext(TsubasaVpnService service, TsubasaVpnOptions options)
    {
        _service = service;
        Options = options;
    }

    public TsubasaVpnOptions Options { get; }

    /// <summary>Protects a raw socket file descriptor from the VPN. Returns false when protection failed.</summary>
    public bool ProtectSocket(int socketFileDescriptor) => _service.ProtectSocket(socketFileDescriptor);

    public bool ProtectSocket(Java.Net.Socket socket) => _service.ProtectSocket(socket);

    public bool ProtectSocket(Java.Net.DatagramSocket socket) => _service.ProtectSocket(socket);
}

/// <summary>The established Android TUN descriptor offered to an engine; owned by the service.</summary>
public sealed class TsubasaVpnTunnel
{
    internal TsubasaVpnTunnel(ParcelFileDescriptor descriptor)
    {
        Descriptor = descriptor;
    }

    /// <summary>The service owns this descriptor. Engines must not close or detach it.</summary>
    public ParcelFileDescriptor Descriptor { get; }
}

/// <summary>Process-wide registration point for the future data-plane engine factory.</summary>
public static class TsubasaVpnEngineRegistry
{
    private static readonly object Gate = new();
    private static ITsubasaVpnEngineFactory? _factory;

    /// <summary>Registers the single engine factory. Dispose the result to unregister it (only affects the same factory).</summary>
    public static IDisposable RegisterFactory(ITsubasaVpnEngineFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (Gate)
        {
            if (_factory is not null)
                throw new InvalidOperationException("A Tsubasa VPN engine factory is already registered.");
            _factory = factory;
        }
        return new Registration(factory);
    }

    internal static ITsubasaVpnEngineFactory? CurrentFactory
    {
        get
        {
            lock (Gate)
            {
                return _factory;
            }
        }
    }

    private static void Unregister(ITsubasaVpnEngineFactory factory)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_factory, factory))
                _factory = null;
        }
    }

    private sealed class Registration : IDisposable
    {
        private readonly ITsubasaVpnEngineFactory _factory;
        private int _disposed;

        public Registration(ITsubasaVpnEngineFactory factory)
        {
            _factory = factory;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Unregister(_factory);
        }
    }
}
