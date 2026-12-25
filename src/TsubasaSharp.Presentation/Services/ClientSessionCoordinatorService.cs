using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Capture-aware system proxy control exposed by a coordinator-backed session. When a session
/// implements this interface, the settings page drives capture through the session coordinator
/// instead of applying the OS proxy directly; this keeps arming, startup, cleanup, and the
/// dashboard's lifecycle state in one place.
/// </summary>
public interface ISystemProxySessionControl
{
    bool IsSystemProxySupported { get; }
    Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default);
}

/// <summary>Thin UI-thread adapter over <see cref="ClientSessionCoordinator"/>.</summary>
public sealed class ClientSessionCoordinatorService : IClientSessionService, ISystemProxySessionControl, IAsyncDisposable
{
    private readonly ClientSessionCoordinator _coordinator;
    private readonly Action<Action> _dispatch;

    public ClientSessionCoordinatorService(ClientSessionCoordinator coordinator, Action<Action>? dispatch = null)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        _coordinator = coordinator;
        _dispatch = dispatch ?? (static action => action());
        _coordinator.Changed += OnCoordinatorChanged;
    }

    public event EventHandler? Changed;

    public ClientSessionSnapshot Snapshot => _coordinator.Snapshot;

    public IReadOnlyList<ClientSessionLogEntry> Logs => _coordinator.Logs;

    public bool IsSystemProxySupported => _coordinator.IsSystemProxySupported;

    public Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default) =>
        _coordinator.StartAsync(profile, ct);

    public Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default) => _coordinator.StopAsync(ct);

    public Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default) =>
        _coordinator.RestartAsync(profile, ct);

    public ClientSessionSnapshot ClearLogs() => _coordinator.ClearLogs();

    public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default) =>
        _coordinator.SetSystemProxyEnabledAsync(enabled, ct);

    private void OnCoordinatorChanged()
    {
        if (Changed is null)
            return;
        _dispatch(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    public async ValueTask DisposeAsync()
    {
        _coordinator.Changed -= OnCoordinatorChanged;
        await _coordinator.DisposeAsync().ConfigureAwait(false);
    }
}
