using System.Collections.ObjectModel;
using System.Text;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.Presentation;

/// <summary>
/// One local-proxy connection row observed in a session snapshot. Row values are immutable; the
/// view model updates in place when a newer revision reports the same id and refreshes localized
/// labels when the language changes.
/// </summary>
public sealed class ConnectionRowViewModel : ObservableObject
{
    private const int MaxErrorLength = 256;
    private readonly LocalizationService _loc;
    private ClientConnectionRow _row;
    private string? _errorText;

    public ConnectionRowViewModel(ClientConnectionRow row, LocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(loc);
        _row = row;
        _loc = loc;
        _errorText = SanitizeError(row.Error);
    }

    public ClientConnectionRow Row => _row;
    public long Id => _row.Id;
    public ClientConnectionProtocol Protocol => _row.Protocol;
    public ClientConnectionRowState State => _row.State;
    public bool IsOpen => _row.IsOpen;
    public bool IsClosed => _row.State == ClientConnectionRowState.Closed;
    public bool IsTerminal => !_row.IsOpen;
    public DateTimeOffset ConnectedAt => _row.ConnectedAt;
    public DateTimeOffset? ClosedAt => _row.ClosedAt;

    /// <summary>Formatted target, or a localized placeholder when the engine has not parsed one.</summary>
    public string TargetText => _row.Target ?? _loc[LocKeys.ConnectionsTargetUnknown];
    public string ProtocolText => _loc[DisplayText.ConnectionProtocolKey(_row.Protocol)];
    public string StateText => _loc[DisplayText.ConnectionRowStateKey(_row.State)];
    public string BytesUpText => DisplayFormat.Bytes(_row.BytesUp);
    public string BytesDownText => DisplayFormat.Bytes(_row.BytesDown);
    public string ConnectedAtText => DisplayFormat.Timestamp(_row.ConnectedAt);
    public string ClosedAtText => DisplayFormat.Timestamp(_row.ClosedAt);

    /// <summary>For open rows the connect time; for finished rows the close, failure or rejection time.</summary>
    public string TimeText => DisplayFormat.Timestamp(_row.ClosedAt ?? _row.ConnectedAt);
    public string TimeLabel => _loc[_row.IsOpen ? LocKeys.ConnectionsTimeLabelConnected : LocKeys.ConnectionsTimeLabelEnded];

    /// <summary>Single-line, control-character-free, length-bounded text from the core-redacted error.</summary>
    public string ErrorText => _errorText ?? string.Empty;
    public bool HasError => _errorText is not null;

    internal void Update(ClientConnectionRow row)
    {
        if (Equals(_row, row))
            return;

        ClientConnectionRow old = _row;
        string? oldError = _errorText;
        _row = row;
        _errorText = SanitizeError(row.Error);

        RaisePropertyChanged(nameof(Row));
        if (old.Protocol != row.Protocol)
        {
            RaisePropertyChanged(nameof(Protocol));
            RaisePropertyChanged(nameof(ProtocolText));
        }

        if (old.State != row.State)
        {
            RaisePropertyChanged(nameof(State));
            RaisePropertyChanged(nameof(StateText));
            RaisePropertyChanged(nameof(IsOpen));
            RaisePropertyChanged(nameof(IsClosed));
            RaisePropertyChanged(nameof(IsTerminal));
            RaisePropertyChanged(nameof(TimeLabel));
        }

        if (old.TargetHost != row.TargetHost || old.TargetPort != row.TargetPort)
            RaisePropertyChanged(nameof(TargetText));
        if (old.BytesUp != row.BytesUp)
            RaisePropertyChanged(nameof(BytesUpText));
        if (old.BytesDown != row.BytesDown)
            RaisePropertyChanged(nameof(BytesDownText));
        if (old.ConnectedAt != row.ConnectedAt)
        {
            RaisePropertyChanged(nameof(ConnectedAt));
            RaisePropertyChanged(nameof(ConnectedAtText));
            RaisePropertyChanged(nameof(TimeText));
        }

        if (old.ClosedAt != row.ClosedAt)
        {
            RaisePropertyChanged(nameof(ClosedAt));
            RaisePropertyChanged(nameof(ClosedAtText));
            RaisePropertyChanged(nameof(TimeText));
        }

        if (!string.Equals(oldError, _errorText, StringComparison.Ordinal))
        {
            RaisePropertyChanged(nameof(ErrorText));
            RaisePropertyChanged(nameof(HasError));
        }
    }

    internal void RefreshLocalized()
    {
        RaisePropertyChanged(nameof(TargetText));
        RaisePropertyChanged(nameof(ProtocolText));
        RaisePropertyChanged(nameof(StateText));
        RaisePropertyChanged(nameof(TimeLabel));
    }

    internal static string? SanitizeError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return null;

        var builder = new StringBuilder(Math.Min(error.Length, MaxErrorLength));
        bool pendingSpace = false;
        foreach (char ch in error)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                if (builder.Length > 0)
                    pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
        }

        if (builder.Length == 0)
            return null;
        if (builder.Length > MaxErrorLength)
        {
            builder.Length = MaxErrorLength - 1;
            builder.Append('…');
        }

        return builder.ToString();
    }
}

/// <summary>
/// Aggregate session view plus live bounded per-connection rows from
/// <see cref="ClientSessionSnapshot.ConnectionRows"/>. Rows mirror the newest-first snapshot
/// order and are reconciled in place when a newer revision arrives. <see cref="IClientSessionService"/>
/// notifications are expected on the UI thread; the production adapter dispatches them there.
/// </summary>
public sealed class ConnectionsViewModel : ObservableObject, IDisposable
{
    private readonly IClientSessionService _session;
    private readonly LocalizationService _loc;
    private readonly ObservableCollection<ConnectionRowViewModel> _connectionRows = new();
    private IReadOnlyList<ClientConnectionRow> _appliedRows = Array.Empty<ClientConnectionRow>();
    private ClientSessionSnapshot _snapshot;
    private bool _disposed;

    public ConnectionsViewModel(IClientSessionService session, LocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(loc);
        _session = session;
        _loc = loc;
        _snapshot = session.Snapshot;
        ConnectionRows = new ReadOnlyObservableCollection<ConnectionRowViewModel>(_connectionRows);
        ReconcileConnectionRows(_snapshot.ConnectionRows);
        _session.Changed += OnSessionChanged;
        _loc.LanguageChanged += OnLanguageChanged;
    }

    public ClientConnectionState State => _snapshot.State;
    public ClientLifecycleState Lifecycle => _snapshot.Lifecycle;
    public string StateLabel => _loc[DisplayText.StateKey(Lifecycle)];
    public string StateHint => _loc[DisplayText.StateHintKey(Lifecycle)];
    public bool IsConnected => _snapshot.IsProtected;
    public bool IsProtected => _snapshot.IsProtected;
    public bool IsLocalOnly => _snapshot.IsLocalOnly;
    public bool IsActive => State is ClientConnectionState.Connecting or ClientConnectionState.Connected;

    public string ActiveConnectionsText => DisplayFormat.Count(_snapshot.ActiveConnections);
    public string TotalConnectionsText => DisplayFormat.Count(_snapshot.TotalConnections);
    public string BytesUpText => DisplayFormat.Bytes(_snapshot.BytesUp);
    public string BytesDownText => DisplayFormat.Bytes(_snapshot.BytesDown);
    public string ConnectedSinceText => DisplayFormat.Timestamp(_snapshot.ConnectedSince);
    public string UpdatedAtText => DisplayFormat.Timestamp(_snapshot.UpdatedAt);

    /// <summary>
    /// Bounded view of the current snapshot's local-proxy connection rows, newest first. The
    /// collection mirrors the snapshot cap and is reconciled in place to avoid per-tick churn.
    /// </summary>
    public ReadOnlyObservableCollection<ConnectionRowViewModel> ConnectionRows { get; }

    public bool HasRows => _connectionRows.Count > 0;
    public bool ShowEmptyState => !HasRows;
    public bool ShowStoppedEmptyState => ShowEmptyState && !IsActive;
    public bool ShowNoRowsEmptyState => ShowEmptyState && IsActive;
    public string EmptyTitle => _loc[IsActive ? LocKeys.ConnectionsNoRowsTitle : LocKeys.ConnectionsEmptyTitle];
    public string EmptyBody => _loc[IsActive ? LocKeys.ConnectionsNoRowsBody : LocKeys.ConnectionsEmptyBody];
    public string EmptyHint => _loc[IsActive ? LocKeys.ConnectionsNoRowsHint : LocKeys.ConnectionsEmptyHint];

    /// <summary>Always-visible honesty note about the scope and bounded lifetime of the rows.</summary>
    public string SourceNote => _loc[LocKeys.ConnectionsSourceNote];

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        ClientSessionSnapshot snapshot = _session.Snapshot;
        if (snapshot.Revision < _snapshot.Revision)
            return;
        _snapshot = snapshot;
        ReconcileConnectionRows(snapshot.ConnectionRows);
        RaiseAllPropertiesChanged();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (ConnectionRowViewModel row in _connectionRows)
            row.RefreshLocalized();
        RaiseAllPropertiesChanged();
    }

    private void ReconcileConnectionRows(IReadOnlyList<ClientConnectionRow> rows)
    {
        if (RowsEquivalent(rows, _appliedRows))
        {
            _appliedRows = rows;
            return;
        }

        if (rows.Count == 0)
        {
            _connectionRows.Clear();
            _appliedRows = rows;
            return;
        }

        var wanted = new HashSet<long>(rows.Count);
        foreach (ClientConnectionRow row in rows)
            wanted.Add(row.Id);
        for (int i = _connectionRows.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(_connectionRows[i].Id))
                _connectionRows.RemoveAt(i);
        }

        for (int targetIndex = 0; targetIndex < rows.Count; targetIndex++)
        {
            ClientConnectionRow row = rows[targetIndex];
            int currentIndex = IndexOf(row.Id);
            if (currentIndex < 0)
            {
                _connectionRows.Insert(targetIndex, new ConnectionRowViewModel(row, _loc));
                continue;
            }

            ConnectionRowViewModel existing = _connectionRows[currentIndex];
            existing.Update(row);
            if (currentIndex != targetIndex)
                _connectionRows.Move(currentIndex, targetIndex);
        }

        while (_connectionRows.Count > rows.Count)
            _connectionRows.RemoveAt(_connectionRows.Count - 1);
        _appliedRows = rows;
    }

    private int IndexOf(long id)
    {
        for (int i = 0; i < _connectionRows.Count; i++)
        {
            if (_connectionRows[i].Id == id)
                return i;
        }

        return -1;
    }

    private static bool RowsEquivalent(IReadOnlyList<ClientConnectionRow> left, IReadOnlyList<ClientConnectionRow> right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left.Count != right.Count)
            return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (!Equals(left[i], right[i]))
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _loc.LanguageChanged -= OnLanguageChanged;
    }
}
