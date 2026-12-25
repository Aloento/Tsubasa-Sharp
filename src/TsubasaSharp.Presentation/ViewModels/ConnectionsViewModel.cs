using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Aggregate session view. Per-connection rows are deliberately absent because the SOCKS5 CLI
/// control stream exposes totals only; the page says so instead of inventing rows.
/// </summary>
public sealed class ConnectionsViewModel : ObservableObject, IDisposable
{
    private readonly IClientSessionService _session;
    private readonly LocalizationService _loc;
    private ClientSessionSnapshot _snapshot;
    private bool _disposed;

    public ConnectionsViewModel(IClientSessionService session, LocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(loc);
        _session = session;
        _loc = loc;
        _snapshot = session.Snapshot;
        _session.Changed += OnSessionChanged;
        _loc.LanguageChanged += OnLanguageChanged;
    }

    public ClientConnectionState State => _snapshot.State;
    public string StateLabel => _loc[DisplayText.StateKey(State)];
    public string StateHint => _loc[DisplayText.StateHintKey(State)];
    public bool IsConnected => State == ClientConnectionState.Connected;
    public bool IsActive => State is ClientConnectionState.Connecting or ClientConnectionState.Connected;

    public string ActiveConnectionsText => DisplayFormat.Count(_snapshot.ActiveConnections);
    public string TotalConnectionsText => DisplayFormat.Count(_snapshot.TotalConnections);
    public string BytesUpText => DisplayFormat.Bytes(_snapshot.BytesUp);
    public string BytesDownText => DisplayFormat.Bytes(_snapshot.BytesDown);
    public string ConnectedSinceText => DisplayFormat.Timestamp(_snapshot.ConnectedSince);
    public string UpdatedAtText => DisplayFormat.Timestamp(_snapshot.UpdatedAt);

    /// <summary>Always empty: the engine control contract currently exposes no per-flow records.</summary>
    public IReadOnlyList<object> ConnectionRows { get; } = Array.Empty<object>();

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        ClientSessionSnapshot snapshot = _session.Snapshot;
        if (snapshot.Revision < _snapshot.Revision)
            return;
        _snapshot = snapshot;
        RaiseAllPropertiesChanged();
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => RaiseAllPropertiesChanged();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _loc.LanguageChanged -= OnLanguageChanged;
    }
}
