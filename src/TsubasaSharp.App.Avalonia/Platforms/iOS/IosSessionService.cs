using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// Presentation session adapter for the iOS head. Settings, profile import and the shared shell work,
/// but this build ships no packet tunnel (that needs a separately entitled Network Extension).
/// Start therefore fails closed with a stable message instead of spawning the desktop CLI host.
/// </summary>
internal sealed class IosSessionService : IClientSessionService, IAsyncDisposable
{
    internal const string UnavailableMessage =
        "Tunnel sessions are not available in this iOS build. Import and inspect profiles here, or run the desktop client to connect.";

    private readonly object _gate = new();
    private readonly List<ClientSessionLogEntry> _logs = new();
    private ClientSessionSnapshot _snapshot = NewSnapshot(1, ClientConnectionState.Disconnected, null, null);
    private long _revision = 1;
    private bool _disposed;

    public event EventHandler? Changed;

    public ClientSessionSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return _snapshot;
        }
    }

    public IReadOnlyList<ClientSessionLogEntry> Logs
    {
        get
        {
            lock (_gate)
                return _logs.ToArray();
        }
    }

    public Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        profile.Validate();
        return Task.FromResult(Fail(profile, UnavailableMessage));
    }

    public Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<ClientSessionSnapshot>(ct);
        return Task.FromResult(Reset());
    }

    public Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default) =>
        StartAsync(profile, ct);

    public ClientSessionSnapshot ClearLogs()
    {
        ThrowIfDisposed();
        lock (_gate)
        {
            _logs.Clear();
            _snapshot = _snapshot with { Revision = ++_revision, UpdatedAt = DateTimeOffset.UtcNow };
            return _snapshot;
        }
    }

    private ClientSessionSnapshot Fail(ClientProfile profile, string message)
    {
        ClientSessionSnapshot snapshot;
        lock (_gate)
        {
            snapshot = NewSnapshot(++_revision, ClientConnectionState.Error, profile, message);
            _logs.Add(new ClientSessionLogEntry(DateTimeOffset.UtcNow, ClientSessionLogLevel.Error, message));
            _snapshot = snapshot;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return snapshot;
    }

    private ClientSessionSnapshot Reset()
    {
        ClientSessionSnapshot snapshot;
        lock (_gate)
        {
            snapshot = NewSnapshot(++_revision, ClientConnectionState.Disconnected, null, null);
            _snapshot = snapshot;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return snapshot;
    }

    private static ClientSessionSnapshot NewSnapshot(long revision, ClientConnectionState state, ClientProfile? profile, string? errorMessage) =>
        new(
            revision,
            state,
            profile,
            null,
            null,
            errorMessage,
            0,
            0,
            0,
            0,
            null,
            null,
            DateTimeOffset.UtcNow);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
        }

        Changed = null;
        return ValueTask.CompletedTask;
    }
}
