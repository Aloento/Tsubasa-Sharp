using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.Presentation.Tests;

internal sealed class FakeSession : IClientSessionService, ITunSessionStatusSource
{
    private readonly List<ClientSessionLogEntry> _logs = new();
    private ClientSessionSnapshot _snapshot;

    public FakeSession(ClientSessionSnapshot? initial = null) => _snapshot = initial ?? MakeSnapshot();

    public static ClientSessionSnapshot MakeSnapshot(
        long revision = 0,
        ClientConnectionState state = ClientConnectionState.Disconnected,
        ClientProfile? profile = null,
        string? proxyHost = null,
        int? proxyPort = null,
        string? errorMessage = null,
        long activeConnections = 0,
        long totalConnections = 0,
        long bytesUp = 0,
        long bytesDown = 0,
        DateTimeOffset? connectedSince = null) => new(
            revision,
            state,
            profile,
            proxyHost,
            proxyPort,
            errorMessage,
            activeConnections,
            totalConnections,
            bytesUp,
            bytesDown,
            connectedSince,
            null,
            DateTimeOffset.UnixEpoch.AddSeconds(revision));

    public ClientSessionSnapshot Snapshot => _snapshot;
    public TunSessionStatus? TunStatus { get; set; }
    public IReadOnlyList<ClientSessionLogEntry> Logs => _logs;
    public event EventHandler? Changed;
    public int StartCalls { get; private set; }
    public int StopCalls { get; private set; }
    public int RestartCalls { get; private set; }
    public int ClearCalls { get; private set; }
    public ClientProfile? LastStartProfile { get; private set; }
    public Func<ClientProfile, CancellationToken, Task<ClientSessionSnapshot>>? OnStart;
    public Func<CancellationToken, Task<ClientSessionSnapshot>>? OnStop;
    public Func<ClientSessionSnapshot>? OnClear;

    public void SetSnapshot(ClientSessionSnapshot snapshot, bool raise = true)
    {
        _snapshot = snapshot;
        if (raise)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public void AddLog(ClientSessionLogEntry entry, bool raise = true)
    {
        _logs.Add(entry);
        if (raise)
            RaiseChanged();
    }

    public void ReplaceLogs(IEnumerable<ClientSessionLogEntry> entries, bool raise = true)
    {
        _logs.Clear();
        _logs.AddRange(entries);
        if (raise)
            RaiseChanged();
    }

    public Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        StartCalls++;
        LastStartProfile = profile;
        if (OnStart is not null)
            return OnStart(profile, ct);
        _snapshot = MakeSnapshot(
            revision: _snapshot.Revision + 1,
            state: ClientConnectionState.Connected,
            profile: profile,
            proxyHost: "127.0.0.1",
            proxyPort: 1080,
            activeConnections: 2,
            totalConnections: 3,
            bytesUp: 2048,
            bytesDown: 4096,
            connectedSince: DateTimeOffset.UnixEpoch.AddDays(2));
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(_snapshot);
    }

    public Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        StopCalls++;
        if (OnStop is not null)
            return OnStop(ct);
        _snapshot = MakeSnapshot(revision: _snapshot.Revision + 1);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(_snapshot);
    }

    public Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        RestartCalls++;
        return StartAsync(profile, ct);
    }

    public ClientSessionSnapshot ClearLogs()
    {
        ClearCalls++;
        if (OnClear is not null)
            return OnClear();
        _logs.Clear();
        _snapshot = _snapshot with { Revision = _snapshot.Revision + 1 };
        return _snapshot;
    }
}

internal sealed class FakeActiveProfile : IActiveProfileSource
{
    public ClientProfile? ActiveProfile { get; private set; }
    public string? ActiveId { get; private set; }
    public event EventHandler? ActiveProfileChanged;
    public void Set(ClientProfile? profile, string? id = null)
    {
        ActiveProfile = profile;
        ActiveId = id;
        ActiveProfileChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Delegates to a real or fake catalog and injects failures on demand.</summary>
internal sealed class HookedProfileCatalog : IProfileCatalog
{
    private readonly IProfileCatalog _inner;

    public HookedProfileCatalog(IProfileCatalog inner) => _inner = inner;

    public string DirectoryPath => _inner.DirectoryPath;
    public Exception? LoadError { get; set; }
    public Exception? SaveError { get; set; }
    public Exception? ExistsError { get; set; }
    public Exception? DeleteError { get; set; }
    public Exception? SetActiveError { get; set; }
    public int SaveCalls { get; private set; }
    public int DeleteCalls { get; private set; }
    public int SetActiveCalls { get; private set; }

    public Task<ClientProfileCatalogSnapshot> LoadAsync(CancellationToken ct = default) =>
        LoadError is not null ? Task.FromException<ClientProfileCatalogSnapshot>(LoadError) : _inner.LoadAsync(ct);

    public Task SaveAsync(string id, ClientProfile profile, CancellationToken ct = default)
    {
        SaveCalls++;
        return SaveError is not null ? Task.FromException(SaveError) : _inner.SaveAsync(id, profile, ct);
    }

    public Task<ClientProfile> ReadAsync(string id, CancellationToken ct = default) => _inner.ReadAsync(id, ct);

    public Task<bool> ExistsAsync(string id, CancellationToken ct = default) =>
        ExistsError is not null ? Task.FromException<bool>(ExistsError) : _inner.ExistsAsync(id, ct);

    public Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        DeleteCalls++;
        return DeleteError is not null ? Task.FromException<bool>(DeleteError) : _inner.DeleteAsync(id, ct);
    }

    public Task<ClientProfileActiveState> GetActiveAsync(CancellationToken ct = default) => _inner.GetActiveAsync(ct);

    public Task SetActiveIdAsync(string id, CancellationToken ct = default)
    {
        SetActiveCalls++;
        return SetActiveError is not null ? Task.FromException(SetActiveError) : _inner.SetActiveIdAsync(id, ct);
    }

    public Task ClearActiveAsync(CancellationToken ct = default) => _inner.ClearActiveAsync(ct);
}

internal sealed class FakeProxyService : ISystemProxyService
{
    public SystemProxyStateView State { get; set; } = DisabledState();
    public Exception? GetStatusError { get; set; }
    public Exception? EnableError { get; set; }
    public Exception? DisableError { get; set; }
    public Func<string, int, Task<SystemProxyStateView>>? OnEnable { get; set; }
    public Func<Task<SystemProxyStateView>>? OnDisable { get; set; }
    public int GetStatusCalls { get; private set; }
    public int EnableCalls { get; private set; }
    public int DisableCalls { get; private set; }
    public string? LastHost { get; private set; }
    public int? LastPort { get; private set; }

    public static SystemProxyStateView DisabledState(string backend = "Test backend") => new()
    {
        Status = SystemProxyStatus.Disabled,
        BackendName = backend,
    };

    public Task<SystemProxyStateView> GetStatusAsync(CancellationToken ct = default)
    {
        GetStatusCalls++;
        return GetStatusError is not null
            ? Task.FromException<SystemProxyStateView>(GetStatusError)
            : Task.FromResult(State);
    }

    public async Task<SystemProxyStateView> EnableAsync(string host, int port, CancellationToken ct = default)
    {
        EnableCalls++;
        LastHost = host;
        LastPort = port;
        if (EnableError is not null)
            throw EnableError;
        if (OnEnable is not null)
        {
            State = await OnEnable(host, port);
            return State;
        }

        State = new SystemProxyStateView
        {
            Status = SystemProxyStatus.Enabled,
            BackendName = "Test backend",
            Host = host,
            Port = port,
        };
        return State;
    }

    public async Task<SystemProxyStateView> DisableAsync(CancellationToken ct = default)
    {
        DisableCalls++;
        if (DisableError is not null)
            throw DisableError;
        if (OnDisable is not null)
        {
            State = await OnDisable();
            return State;
        }

        State = DisabledState();
        return State;
    }
}

internal sealed class InMemoryPreferences : IUiPreferencesStore
{
    public UiPreferences Value { get; set; } = UiPreferences.Default;
    public Exception? LoadError { get; set; }
    public Exception? SaveError { get; set; }
    public int SaveCalls { get; private set; }
    public List<UiPreferences> Saves { get; } = new();

    public UiPreferences Load() => LoadError is not null ? throw LoadError : Value;

    public void Save(UiPreferences preferences)
    {
        SaveCalls++;
        if (SaveError is not null)
            throw SaveError;
        Value = preferences;
        Saves.Add(preferences);
    }
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tsubasa-presentation-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class TestData
{
    public static LocalizationService Loc(string language = LocalizationService.ChineseSimplified)
    {
        var loc = new LocalizationService();
        loc.SetLanguage(language);
        return loc;
    }

    public static ClientProfile Profile(
        string name = "Test node",
        string host = "127.0.0.1",
        int port = 443,
        string env = "TSUBASA_PASSWORD",
        int generation = 16,
        int repairs = 8,
        bool harq = false,
        bool reorder = false,
        ObfsPrefix obfs = ObfsPrefix.Off,
        CarrierSelectionMode carrier = CarrierSelectionMode.Auto) => new()
    {
        Name = name,
        ServerHost = host,
        ServerPort = port,
        PasswordEnvironmentVariable = env,
        FecGeneration = generation,
        FecRepairs = repairs,
        Harq = harq,
        Reorder = reorder,
        ObfsPrefix = obfs,
        Carrier = carrier,
    };

    public static ClientSessionLogEntry Log(ClientSessionLogLevel level, string message, int second = 0) =>
        new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddSeconds(second), level, message);
}
