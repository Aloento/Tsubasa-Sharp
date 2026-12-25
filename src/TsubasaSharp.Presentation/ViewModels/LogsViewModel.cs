using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.Presentation;

/// <summary>One entry in the level filter combo box.</summary>
public sealed class LogLevelOptionViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public LogLevelOptionViewModel(LocalizationService loc, ClientSessionLogLevel? level)
    {
        _loc = loc;
        Level = level;
    }

    public ClientSessionLogLevel? Level { get; }

    public string Label => _loc[DisplayText.LogLevelKey(Level)];

    internal void RefreshLocalized() => RaisePropertyChanged(nameof(Label));
}

/// <summary>Immutable log row, rebuilt (bounded by the controller capacity) whenever the filter or language changes.</summary>
public sealed class LogRowViewModel : ObservableObject
{
    private readonly LocalizationService _loc;

    public LogRowViewModel(ClientSessionLogEntry entry, LocalizationService loc)
    {
        Entry = entry;
        _loc = loc;
    }

    public ClientSessionLogEntry Entry { get; }
    public ClientSessionLogLevel Level => Entry.Level;
    public string TimeText => DisplayFormat.LogTime(Entry.Timestamp);
    public string LevelText => _loc[DisplayText.LogLevelKey(Entry.Level)];
    public string Message => Entry.Message;

    internal void RefreshLocalized() => RaisePropertyChanged(nameof(LevelText));
}

/// <summary>Live bounded log view over <see cref="IClientSessionService.Logs"/> with level/text filters.</summary>
public sealed class LogsViewModel : ObservableObject, IDisposable
{
    private readonly IClientSessionService _session;
    private readonly LocalizationService _loc;
    private readonly List<ClientSessionLogEntry> _source = new();
    private LogLevelOptionViewModel _selectedLevelOption;
    private string _searchText = string.Empty;
    private bool _autoScroll = true;
    private string? _clearErrorKey;
    private string? _copyResultKey;
    private int _copyResultCount;
    private string? _exportResultKey;
    private int _exportResultCount;
    private bool _disposed;

    public LogsViewModel(IClientSessionService session, LocalizationService loc)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(loc);
        _session = session;
        _loc = loc;
        LevelOptions =
        [
            new(loc, null),
            new(loc, ClientSessionLogLevel.Debug),
            new(loc, ClientSessionLogLevel.Info),
            new(loc, ClientSessionLogLevel.Warning),
            new(loc, ClientSessionLogLevel.Error),
        ];
        _selectedLevelOption = LevelOptions[0];
        ClearCommand = new RelayCommand(Clear);

        _session.Changed += OnSessionChanged;
        _loc.LanguageChanged += OnLanguageChanged;
        RefreshFromSession(force: true);
    }

    public IReadOnlyList<LogLevelOptionViewModel> LevelOptions { get; }
    public ObservableCollection<LogRowViewModel> FilteredLogs { get; } = new();
    public RelayCommand ClearCommand { get; }

    public LogLevelOptionViewModel SelectedLevelOption
    {
        get => _selectedLevelOption;
        set
        {
            if (value is null || ReferenceEquals(_selectedLevelOption, value))
                return;
            _selectedLevelOption = value;
            RaisePropertyChanged();
            RebuildFiltered();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            string next = value ?? string.Empty;
            if (SetProperty(ref _searchText, next))
                RebuildFiltered();
        }
    }

    public bool AutoScroll
    {
        get => _autoScroll;
        set => SetProperty(ref _autoScroll, value);
    }

    public bool HasClearError => _clearErrorKey is not null;
    public string ClearErrorText => _clearErrorKey is null ? string.Empty : _loc[_clearErrorKey];
    public bool HasCopyFeedback => _copyResultKey is not null;
    public string CopyFeedback => _copyResultKey switch
    {
        null => string.Empty,
        LocKeys.LogsCopySuccess => _loc.Format(_copyResultKey, _copyResultCount),
        _ => _loc[_copyResultKey],
    };
    public bool HasExportFeedback => _exportResultKey is not null;
    public string ExportFeedback => _exportResultKey switch
    {
        null => string.Empty,
        LocKeys.LogsExportSuccess => _loc.Format(_exportResultKey, _exportResultCount),
        _ => _loc[_exportResultKey],
    };

    public int TotalCount => _source.Count;
    public int FilteredCount => FilteredLogs.Count;
    public string CountText => _loc.Format(LocKeys.LogsCount, FilteredCount, TotalCount);
    public bool ShowEmpty => _source.Count == 0;
    public bool ShowFilteredEmpty => _source.Count > 0 && FilteredLogs.Count == 0;
    public bool ShowLogList => FilteredLogs.Count > 0;

    /// <summary>
    /// Formats the currently visible (filtered) log rows as plain text for the user-initiated
    /// clipboard and file-save actions. Timestamps use invariant round-trip format and levels use fixed ASCII names.
    /// </summary>
    public string BuildCopyText()
    {
        var builder = new StringBuilder();
        foreach (LogRowViewModel row in FilteredLogs)
        {
            string level = row.Level switch
            {
                ClientSessionLogLevel.Debug => "DEBUG",
                ClientSessionLogLevel.Info => "INFO",
                ClientSessionLogLevel.Warning => "WARN",
                ClientSessionLogLevel.Error => "ERROR",
                _ => "UNKNOWN",
            };
            builder.Append(row.Entry.Timestamp.ToString("O", CultureInfo.InvariantCulture));
            builder.Append(" [").Append(level).Append("] ");
            builder.AppendLine(row.Entry.Message);
        }
        return builder.ToString();
    }

    /// <summary>Publishes the outcome of the clipboard action without exposing the copied text.</summary>
    public void ReportCopyResult(bool copied, int count)
    {
        _copyResultKey = copied ? LocKeys.LogsCopySuccess : LocKeys.LogsCopyFailure;
        _copyResultCount = copied ? Math.Max(0, count) : 0;
        RaisePropertyChanged(nameof(CopyFeedback));
        RaisePropertyChanged(nameof(HasCopyFeedback));
    }

    /// <summary>Clears the transient clipboard confirmation.</summary>
    public void ClearCopyFeedback()
    {
        if (_copyResultKey is null)
            return;
        _copyResultKey = null;
        _copyResultCount = 0;
        RaisePropertyChanged(nameof(CopyFeedback));
        RaisePropertyChanged(nameof(HasCopyFeedback));
    }

    /// <summary>Builds a portable, collision-resistant default file name for a user-initiated log export.</summary>
    public static string BuildExportFileName(DateTimeOffset timestamp) =>
        $"tsubasa-sharp-logs-{timestamp.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.txt";

    /// <summary>Publishes the outcome of saving filtered logs without exposing the file path or log text.</summary>
    public void ReportExportResult(bool saved, int count)
    {
        _exportResultKey = saved ? LocKeys.LogsExportSuccess : LocKeys.LogsExportFailure;
        _exportResultCount = saved ? Math.Max(0, count) : 0;
        RaisePropertyChanged(nameof(ExportFeedback));
        RaisePropertyChanged(nameof(HasExportFeedback));
    }

    /// <summary>Clears the transient file-save confirmation.</summary>
    public void ClearExportFeedback()
    {
        if (_exportResultKey is null)
            return;
        _exportResultKey = null;
        _exportResultCount = 0;
        RaisePropertyChanged(nameof(ExportFeedback));
        RaisePropertyChanged(nameof(HasExportFeedback));
    }

    /// <summary>Clears the controller log buffer; errors are surfaced instead of thrown.</summary>
    public void Clear()
    {
        try
        {
            _session.ClearLogs();
            _clearErrorKey = null;
        }
        catch (Exception)
        {
            _clearErrorKey = LocKeys.LogsClearError;
        }

        RefreshFromSession(force: true);
        RaiseDerived();
    }

    private void OnSessionChanged(object? sender, EventArgs e) => RefreshFromSession(force: false);

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        foreach (LogLevelOptionViewModel option in LevelOptions)
            option.RefreshLocalized();
        foreach (LogRowViewModel row in FilteredLogs)
            row.RefreshLocalized();
        RaiseAllPropertiesChanged();
    }

    private void RefreshFromSession(bool force)
    {
        IReadOnlyList<ClientSessionLogEntry> logs = _session.Logs;
        bool changed = force || logs.Count != _source.Count
            || (logs.Count > 0 && (!Equals(logs[0], _source[0]) || !Equals(logs[^1], _source[^1])));
        if (!changed)
            return;

        _source.Clear();
        _source.AddRange(logs);
        RebuildFiltered();
    }

    private void RebuildFiltered()
    {
        string text = _searchText.Trim();
        ClientSessionLogLevel? level = _selectedLevelOption.Level;
        FilteredLogs.Clear();
        foreach (ClientSessionLogEntry entry in _source)
        {
            if (level is not null && entry.Level != level.Value)
                continue;
            if (text.Length > 0 && !entry.Message.Contains(text, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredLogs.Add(new LogRowViewModel(entry, _loc));
        }

        RaiseDerived();
    }

    private void RaiseDerived()
    {
        RaisePropertyChanged(nameof(TotalCount));
        RaisePropertyChanged(nameof(FilteredCount));
        RaisePropertyChanged(nameof(CountText));
        RaisePropertyChanged(nameof(ShowEmpty));
        RaisePropertyChanged(nameof(ShowFilteredEmpty));
        RaisePropertyChanged(nameof(ShowLogList));
        RaisePropertyChanged(nameof(HasClearError));
        RaisePropertyChanged(nameof(ClearErrorText));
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
