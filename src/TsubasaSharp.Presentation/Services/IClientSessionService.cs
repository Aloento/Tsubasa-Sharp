using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>
/// The narrow session surface the view models consume. Events are expected to be raised on the
/// UI thread; the production adapter marshals controller notifications through the supplied dispatcher.
/// </summary>
public interface IClientSessionService
{
    ClientSessionSnapshot Snapshot { get; }
    IReadOnlyList<ClientSessionLogEntry> Logs { get; }
    event EventHandler? Changed;

    Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default);
    Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default);
    Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default);
    ClientSessionSnapshot ClearLogs();
}

/// <summary>Thin adapter over <see cref="ClientSessionController"/>; adds UI-thread dispatch for Changed.</summary>
public sealed class ClientSessionControllerService : IClientSessionService, IAsyncDisposable
{
    private readonly ClientSessionController _controller;
    private readonly Action<Action> _dispatch;

    public ClientSessionControllerService(ClientSessionController controller, Action<Action>? dispatch = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        _controller = controller;
        _dispatch = dispatch ?? (static action => action());
        _controller.Changed += OnControllerChanged;
    }

    public event EventHandler? Changed;

    public ClientSessionSnapshot Snapshot => _controller.Snapshot;

    public IReadOnlyList<ClientSessionLogEntry> Logs => _controller.Logs;

    public Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default) =>
        _controller.StartAsync(profile, ct);

    public Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default) => _controller.StopAsync(ct);

    public Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default) =>
        _controller.RestartAsync(profile, ct);

    public ClientSessionSnapshot ClearLogs() => _controller.ClearLogs();

    private void OnControllerChanged()
    {
        if (Changed is null)
            return;
        _dispatch(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    public async ValueTask DisposeAsync()
    {
        _controller.Changed -= OnControllerChanged;
        await _controller.DisposeAsync().ConfigureAwait(false);
    }
}
