using Android.OS;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Core.Tunneling;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Creates the data-plane engine for one VPN start attempt. The app host registers the production Android
/// factory; without a registered factory the service reports Blocked/EngineUnavailable and never Running.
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

/// <summary>The per-start raw-IP data-plane instance; the engine owns the TUN packet pumps and local drop policy.</summary>
public interface ITsubasaVpnEngine : IDisposable
{
    /// <summary>
    /// Must become true only after <see cref="AttachAsync"/> has completed and the engine is processing the TUN.
    /// The service enters Running only when this is true after AttachAsync.
    /// </summary>
    bool IsReady { get; }

    /// <summary>The local Layer 3 interface plan applied when establishing the TUN.</summary>
    TunnelInterfacePlan Plan { get; }

    /// <summary>The latest local tunnel snapshot; null before the engine is prepared.</summary>
    ClientTunnelStatus? TunnelStatus { get; }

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
    private readonly int _generation;
    private int _faultReported;

    internal TsubasaVpnEngineContext(TsubasaVpnService service, TsubasaVpnOptions options, int generation)
    {
        _service = service;
        Options = options;
        _generation = generation;
    }

    public TsubasaVpnOptions Options { get; }

    /// <summary>Protects a raw socket file descriptor from the VPN. Returns false when protection failed.</summary>
    public bool ProtectSocket(int socketFileDescriptor) => _service.ProtectSocket(socketFileDescriptor);

    public bool ProtectSocket(Java.Net.Socket socket) => _service.ProtectSocket(socket);

    public bool ProtectSocket(Java.Net.DatagramSocket socket) => _service.ProtectSocket(socket);

    /// <summary>
    /// Publishes local interface and packet-counter state. The service accepts it only for this generation
    /// while the tunnel is Running; status-only updates never change the VPN lifecycle.
    /// </summary>
    public void ReportTunnelStatus(ClientTunnelStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        _service.ReportTunnelStatus(_generation, status);
    }

    /// <summary>
    /// Reports that this engine's data plane stopped unexpectedly after it was created. The service only
    /// accepts a report for its current start attempt and moves Running to Blocked/EngineRuntimeFailed.
    /// The report carries no exception text or payload. Repeated calls are ignored.
    /// </summary>
    public void ReportFault()
    {
        if (Interlocked.Exchange(ref _faultReported, 1) == 0)
            _service.ReportEngineFault(_generation);
    }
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

/// <summary>Process-wide registration point for the data-plane engine factory.</summary>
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
