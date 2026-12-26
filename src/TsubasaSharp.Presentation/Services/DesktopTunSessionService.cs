#if !ANDROID && !IOS
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>Settings for <see cref="DesktopTunSessionService"/>; every dependency is injectable for tests.</summary>
public sealed class DesktopTunSessionOptions
{
    /// <summary>Password provider, engine host, CLI override and timeouts reused from the desktop session model.</summary>
    public ClientSessionOptions SessionOptions { get; init; } = new();

    /// <summary>Overrides <see cref="ClientSessionOptions.EngineHost"/> when set.</summary>
    public IClientEngineHost? EngineHost { get; init; }

    /// <summary>Current capture preferences; read at every launch. Defaults to TUN with gVisor and IPv4 only.</summary>
    public Func<CapturePreferences>? PreferencesProvider { get; init; }

    /// <summary>Privilege probe. It fails closed (not elevated) when omitted.</summary>
    public Func<bool>? IsElevated { get; init; }

    /// <summary>How long the TUN engine may take to publish its ready event (interface, routes and DNS set up).</summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>Maximum silence between TUN stats events before health evidence is considered stale.</summary>
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Grace period given to the TUN child to restore OS routes/DNS before it is killed.</summary>
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Parent directory of per-session temporary profile directories; defaults to the platform temp directory.</summary>
    public string? TempDirectoryRoot { get; init; }

    /// <summary>Clock for timestamps and monitors; defaults to <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Desktop TUN session backend. It launches the same <c>tsubasa-sharp tun</c> command the CLI exposes, with
/// <c>--control</c>, so GUI and CLI share one data plane (gVisor netstack helper by default, managed netstack
/// only by explicit opt-in), one rule/DNS implementation and one OS state restoration path. The child inherits
/// elevation from this process: callers must ensure the GUI runs elevated. While stopped, the snapshot reports
/// TUN capture inactive; once the child reports ready, capture is active for all traffic roles and the session
/// becomes protected only while fresh stats evidence exists. Connections/bytes are aggregate TUN data-plane
/// counters. Passwords are handed only through the child environment and never appear in arguments or logs.
/// </summary>
public sealed class DesktopTunSessionService : IClientSessionService, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly Queue<ClientSessionLogEntry> _logs = new();
    private readonly DesktopTunSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly int _logCapacity;
    private readonly int _maxLogLength;
    private ClientSessionSnapshot _snapshot;
    private EngineRun? _run;
    private long _revision;
    private long _generation;
    private bool _disposed;
    private bool _stopRestoreUnconfirmed;

    public DesktopTunSessionService(DesktopTunSessionOptions? options = null)
    {
        _options = options ?? new DesktopTunSessionOptions();
        _time = _options.TimeProvider;
        _logCapacity = Math.Max(1, _options.SessionOptions.LogCapacity);
        _maxLogLength = Math.Max(64, _options.SessionOptions.MaxLogMessageLength);
        _snapshot = IdleSnapshot(_options.PreferencesProvider?.Invoke() ?? CapturePreferences.Default, revision: 0, generation: 0);
    }

    public event EventHandler? Changed;

    public ClientSessionSnapshot Snapshot
    {
        get
        {
            lock (_stateLock) return _snapshot;
        }
    }

    public IReadOnlyList<ClientSessionLogEntry> Logs
    {
        get
        {
            lock (_stateLock) return _logs.ToArray();
        }
    }

    public Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        return StartGuardedAsync(profile, ct);
    }

    private async Task<ClientSessionSnapshot> StartGuardedAsync(ClientProfile profile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(DesktopTunSessionService));
                if (_snapshot.State is ClientConnectionState.Connecting or ClientConnectionState.Connected)
                    return _snapshot;
                // A previous helper (ready timeout or unexpected exit) may still be exiting while the
                // snapshot already reports Error. Never overwrite it while its process can still own
                // routes/DNS; a replacement is accepted only after its exit monitor cleared _run.
                if (_run is not null) return _snapshot;
            }

            CapturePreferences preferences;
            try { preferences = (_options.PreferencesProvider?.Invoke() ?? CapturePreferences.Default).Normalize(); }
            catch (ArgumentException ex)
            {
                // Never fall back to plain UDP when the selected encrypted DNS settings are invalid.
                return PublishFailure(profile,
                    "Invalid TUN preferences. No tunnel was started: " + ex.Message, generation: 0);
            }

            if (!(_options.IsElevated?.Invoke() ?? false))
                return PublishFailure(profile, TunElevationMessages.Required, generation: 0);

            long generation;
            lock (_stateLock)
            {
                generation = ++_generation;
                _stopRestoreUnconfirmed = false;
            }
            string modeText = preferences.UseManagedNetstack ? "managed netstack" : "gVisor netstack";
            Publish(s => FreshSnapshot(ClientConnectionState.Connecting, profile) with
            {
                Lifecycle = ClientLifecycleState.Starting,
                CaptureMode = ClientCaptureMode.Tun,
                CaptureState = ClientCaptureState.Applying,
                CaptureRoles = SystemProxyEndpointRole.All,
                Health = ClientSessionHealth.Unknown,
                SessionGeneration = generation,
            }, $"Starting TUN engine for profile '{profile.Name}' ({modeText}, IPv6 {(preferences.EnableIpv6 ? "enabled" : "disabled")}).");

            string? directory = null;
            IClientEngineProcess? process = null;
            try
            {
                string root = string.IsNullOrWhiteSpace(_options.TempDirectoryRoot)
                    ? Path.GetTempPath()
                    : Path.GetFullPath(_options.TempDirectoryRoot);
                Directory.CreateDirectory(root);
                directory = Path.Combine(root, "tsubasa-sharp-tun-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                    {
                    }
                }

                string profilePath = Path.Combine(directory, "profile.json");
                new ProfileStore(profilePath).Save(profile);
                ct.ThrowIfCancellationRequested();

                ClientCliExecutable executable = ClientCliLocator.Locate(new ClientCliSearchContext
                {
                    ExplicitCliPath = _options.SessionOptions.CliPath,
                    EnvironmentCliPath = Environment.GetEnvironmentVariable(ClientCliLocator.EnvironmentVariable),
                    BaseDirectory = AppContext.BaseDirectory,
                });

                string? password;
                if (_options.SessionOptions.PasswordProvider is { } provider)
                {
                    try { password = provider(profile); }
                    catch (Exception) { password = null; }
                }
                else
                {
                    password = Environment.GetEnvironmentVariable(profile.PasswordEnvironmentVariable);
                }

                if (string.IsNullOrEmpty(password))
                {
                    DeleteDirectory(directory);
                    return PublishFailure(profile,
                        $"No password is available for profile '{profile.Name}'. Provide a password for the profile or set the {profile.PasswordEnvironmentVariable} environment variable.",
                        generation: 0);
                }

                IReadOnlyList<string> arguments = BuildArguments(executable, profilePath, preferences);
                var startInfo = new ClientEngineStartInfo(
                    executable.FileName, arguments, profilePath, profile.PasswordEnvironmentVariable)
                {
                    PasswordValue = password,
                };
                IClientEngineHost host = _options.EngineHost ?? _options.SessionOptions.EngineHost;
                process = await host.StartAsync(startInfo, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The engine host did not return a process.");

                var run = new EngineRun(generation, process, directory, profilePath, password, profile);
                directory = null;
                lock (_stateLock) _run = run;
                run.OutputPump = Task.Run(() => PumpOutputAsync(run), CancellationToken.None);
                run.ErrorPump = Task.Run(() => PumpErrorAsync(run), CancellationToken.None);
                run.ReadyMonitor = Task.Run(() => MonitorReadyAsync(run), CancellationToken.None);
                run.HealthMonitor = Task.Run(() => MonitorHealthAsync(run), CancellationToken.None);
                run.ExitTask = Task.Run(() => MonitorExitAsync(run), CancellationToken.None);
                return Snapshot;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (process is not null)
                {
                    try { await process.StopAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                    try { await process.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                }
                DeleteDirectory(directory);
                PublishFailure(profile, "TUN startup was canceled.", generation: 0);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (process is not null)
                {
                    try { await process.StopAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                    try { await process.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                }
                DeleteDirectory(directory);
                return PublishFailure(profile, "Could not start the TUN engine: " + ex.Message, generation: 0);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Builds the literal <c>tun --control</c> argument list shared by the GUI launch path.
    /// <paramref name="platform"/> defaults to the current desktop OS. On Windows,
    /// <see cref="CapturePreferences.CreateWintunAdapter"/> forwards <c>--create-adapter</c>; the CLI
    /// resolves the bundled wintun.dll next to itself unless a path is configured separately.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        ClientCliExecutable executable,
        string profilePath,
        CapturePreferences preferences,
        OSPlatform? platform = null)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        ArgumentNullException.ThrowIfNull(preferences);
        OSPlatform targetPlatform = platform ?? CapturePreferences.CurrentPlatform;
        CapturePreferences normalized = preferences.NormalizeForPlatform(targetPlatform);
        var arguments = new List<string>(executable.LeadingArguments.Count + 40);
        arguments.AddRange(executable.LeadingArguments);
        arguments.Add("tun");
        arguments.Add("--profile");
        arguments.Add(profilePath);
        arguments.Add("--control");
        // ProcessClientEngineHost closes stdin to ask the child to stop before it escalates to a kill.
        arguments.Add("--stop-on-stdin-eof");
        arguments.Add("--netstack");
        arguments.Add(normalized.UseManagedNetstack ? "managed" : "gvisor");
        if (targetPlatform == OSPlatform.Windows && normalized.CreateWintunAdapter) arguments.Add("--create-adapter");
        if (normalized.EnableIpv6) arguments.Add("--ipv6");
        if (normalized.RulesPath.Length > 0)
        {
            arguments.Add("--rules");
            arguments.Add(normalized.RulesPath);
        }
        if (normalized.RuleManifestPath.Length > 0)
        {
            arguments.Add("--rule-manifest");
            arguments.Add(normalized.RuleManifestPath);
        }
        bool encryptedDns = normalized.DnsTransport is TunDnsTransport.Doh or TunDnsTransport.Dot;
        // The command refuses --dns together with DoH/DoT; the saved DNS server list is kept for UDP/TCP and omitted here.
        if (!encryptedDns && normalized.DnsServers.Length > 0)
        {
            arguments.Add("--dns");
            arguments.Add(normalized.DnsServers);
        }
        switch (normalized.DnsTransport)
        {
            case TunDnsTransport.Tcp:
                arguments.Add("--dns-protocol");
                arguments.Add("tcp");
                break;
            case TunDnsTransport.Doh:
                arguments.Add("--dns-protocol");
                arguments.Add("doh");
                arguments.Add("--doh-url");
                arguments.Add(normalized.DohUrl);
                break;
            case TunDnsTransport.Dot:
                arguments.Add("--dns-protocol");
                arguments.Add("dot");
                arguments.Add("--dot-host");
                arguments.Add(normalized.DotHost);
                if (normalized.DotPort is int dotPort)
                {
                    arguments.Add("--dot-port");
                    arguments.Add(dotPort.ToString(CultureInfo.InvariantCulture));
                }
                break;
        }
        if (encryptedDns)
        {
            if (normalized.DnsBootstrap.Length > 0)
            {
                arguments.Add("--dns-bootstrap");
                arguments.Add(normalized.DnsBootstrap);
            }
            if (normalized.DnsServerName.Length > 0)
            {
                arguments.Add("--dns-server-name");
                arguments.Add(normalized.DnsServerName);
            }
        }
        if (normalized.RelayIp.Length > 0)
        {
            arguments.Add("--relay-ip");
            arguments.Add(normalized.RelayIp);
        }
        if (normalized.Mtu != TunOptionValidation.DefaultMtu)
        {
            arguments.Add("--mtu");
            arguments.Add(normalized.Mtu.ToString(CultureInfo.InvariantCulture));
        }
        if (!string.Equals(normalized.InterfaceName, TunOptionValidation.DefaultInterfaceNameFor(targetPlatform), StringComparison.Ordinal))
        {
            arguments.Add("--interface");
            arguments.Add(normalized.InterfaceName);
        }
        if (normalized.SystemDnsServers.Length > 0)
        {
            arguments.Add("--system-dns");
            arguments.Add(normalized.SystemDnsServers);
        }
        if (normalized.LinuxDnsBackend == TunLinuxDnsBackend.Resolvconf)
        {
            arguments.Add("--linux-dns-backend");
            arguments.Add("resolvconf");
        }
        if (normalized.JournalPath.Length > 0)
        {
            arguments.Add("--journal");
            arguments.Add(normalized.JournalPath);
        }
        if (targetPlatform == OSPlatform.Windows && normalized.WintunDllPath.Length > 0)
        {
            arguments.Add("--wintun-dll");
            arguments.Add(normalized.WintunDllPath);
        }
        return arguments.AsReadOnly();
    }

    public async Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return Snapshot;
            EngineRun? run;
            lock (_stateLock) run = _run;
            if (run is null)
            {
                if (_stopRestoreUnconfirmed) return Snapshot;
                if (Snapshot.State is ClientConnectionState.Error or ClientConnectionState.Connecting or ClientConnectionState.Connected)
                    PublishStoppedSnapshot(run: null);
                return Snapshot;
            }
            run.IntentionalStop = true;
            PublishStopping(run);

            try { await run.Process.StopAsync(_options.StopGrace, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
            {
                AddLog(ClientSessionLogLevel.Warning, "Stopping the TUN engine reported: " + ex.Message);
            }
            try
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await run.ExitFinished.Task.WaitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            await CleanupRunAsync(run).ConfigureAwait(false);
            // MonitorExit publishes a normal stop result before setting ExitFinished. If it did
            // not finish within the wait above, never turn an unknown helper state into "Stopped".
            if (!run.ExitFinished.Task.IsCompletedSuccessfully)
            {
                PublishStopUnconfirmed(run, run.Process.ExitCode);
            }
            else if (run.TimedOut)
            {
                if (run.Process.ExitCode == 0) PublishStoppedSnapshot(run, 0);
                else PublishStopUnconfirmed(run, run.Process.ExitCode);
            }
            return Snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Marks the current helper as stopping only while it has no terminal outcome yet. The exit
    /// monitor publishes under the same lock; without this check a Stop click landing during its
    /// cleanup could overwrite an already-published Error or Stopped snapshot with Stopping.
    /// </summary>
    private void PublishStopping(EngineRun run)
    {
        lock (_stateLock)
        {
            if (run.TimedOut || run.ExitOutcomePublished) return;
            _snapshot = _snapshot with
            {
                Revision = ++_revision,
                UpdatedAt = _time.GetUtcNow(),
                Lifecycle = ClientLifecycleState.Stopping,
                CaptureState = ClientCaptureState.Restoring,
                CaptureRoles = SystemProxyEndpointRole.None,
                Health = ClientSessionHealth.Unknown,
            };
            AppendLogLocked(ClientSessionLogLevel.Info, "Stopping TUN engine and restoring OS routes/DNS.");
        }
        RaiseChanged();
    }

    public async Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await StopAsync(ct).ConfigureAwait(false);
        return await StartAsync(profile, ct).ConfigureAwait(false);
    }

    public ClientSessionSnapshot ClearLogs()
    {
        lock (_stateLock)
        {
            _logs.Clear();
            _snapshot = _snapshot with { UpdatedAt = _time.GetUtcNow() };
        }
        RaiseChanged();
        return Snapshot;
    }

    public async ValueTask DisposeAsync()
    {
        EngineRun? run;
        lock (_stateLock)
        {
            if (_disposed) return;
            run = _run;
        }
        if (run is not null)
        {
            try { await StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
        }
        lock (_stateLock) _disposed = true;
    }

    private async Task PumpOutputAsync(EngineRun run)
    {
        try
        {
            await foreach (string line in run.Process.ReadStandardOutputLinesAsync(run.SessionCts.Token).WithCancellation(run.SessionCts.Token).ConfigureAwait(false))
            {
                if (line.Length == 0) continue;
                if (line.Length > 64 * 1024)
                {
                    AddLog(ClientSessionLogLevel.Warning, "Ignored an oversized TUN control line.");
                    continue;
                }
                HandleControlLine(run, line);
            }
        }
        catch (OperationCanceledException) when (run.SessionCts.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            AddLog(ClientSessionLogLevel.Warning, "TUN control stream closed: " + ex.Message);
        }
    }

    private void HandleControlLine(EngineRun run, string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("v", out JsonElement version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int parsedVersion) || parsedVersion != 1)
            {
                return;
            }
            if (!root.TryGetProperty("event", out JsonElement eventElement) || eventElement.ValueKind != JsonValueKind.String) return;
            switch (eventElement.GetString())
            {
                case "ready": HandleReady(run, root); break;
                case "stats": HandleStats(run, root); break;
                case "stopped": AddLog(ClientSessionLogLevel.Info, "TUN engine reported that it stopped."); break;
                default: return;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            AddLog(ClientSessionLogLevel.Warning, "Ignored a malformed TUN control line.");
        }
    }

    private void HandleReady(EngineRun run, JsonElement root)
    {
        if (root.TryGetProperty("command", out JsonElement command) && command.ValueKind == JsonValueKind.String &&
            !string.Equals(command.GetString(), "tun", StringComparison.Ordinal))
        {
            return;
        }
        string interfaceName = ReadString(root, "interface") ?? TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform);
        string netstack = ReadString(root, "netstack") ?? "unknown";
        bool ipv6 = root.TryGetProperty("ipv6", out JsonElement ipv6Element) && ipv6Element.ValueKind == JsonValueKind.True;
        bool changed = false;
        lock (_stateLock)
        {
            if (!ReferenceEquals(_run, run) || _snapshot.SessionGeneration != run.Generation || _snapshot.State != ClientConnectionState.Connecting) return;
            DateTimeOffset now = _time.GetUtcNow();
            _snapshot = _snapshot with
            {
                Revision = ++_revision,
                UpdatedAt = now,
                State = ClientConnectionState.Connected,
                ConnectedSince = now,
                Health = ClientSessionHealth.Healthy,
                HealthEvidenceAt = now,
                LastStatsAt = now,
                Lifecycle = ClientLifecycleState.Running,
                CaptureState = ClientCaptureState.Active,
                CaptureRoles = SystemProxyEndpointRole.All,
                CaptureError = null,
                ErrorMessage = null,
            };
            AppendLogLocked(ClientSessionLogLevel.Info,
                $"TUN interface '{interfaceName}' is active (netstack {netstack}, IPv6 {(ipv6 ? "enabled" : "disabled")}).");
            changed = true;
        }
        if (changed) RaiseChanged();
    }

    private void HandleStats(EngineRun run, JsonElement root)
    {
        if (!TryReadNonNegative(root, "activeConnections", out long active) ||
            !TryReadNonNegative(root, "totalConnections", out long total) ||
            !TryReadNonNegative(root, "bytesUp", out long bytesUp) ||
            !TryReadNonNegative(root, "bytesDown", out long bytesDown))
        {
            return;
        }
        bool changed = false;
        lock (_stateLock)
        {
            if (!ReferenceEquals(_run, run) || _snapshot.SessionGeneration != run.Generation || _snapshot.State != ClientConnectionState.Connected) return;
            DateTimeOffset now = _time.GetUtcNow();
            _snapshot = _snapshot with
            {
                Revision = ++_revision,
                UpdatedAt = now,
                LastStatsAt = now,
                Health = ClientSessionHealth.Healthy,
                HealthEvidenceAt = now,
                ActiveConnections = active,
                TotalConnections = total,
                BytesUp = bytesUp,
                BytesDown = bytesDown,
                Lifecycle = ClientLifecycleState.Running,
                CaptureState = ClientCaptureState.Active,
                CaptureRoles = SystemProxyEndpointRole.All,
                CaptureError = null,
            };
            changed = true;
        }
        if (changed) RaiseChanged();
    }

    private async Task PumpErrorAsync(EngineRun run)
    {
        try
        {
            await foreach (string raw in run.Process.ReadStandardErrorLinesAsync(run.SessionCts.Token).WithCancellation(run.SessionCts.Token).ConfigureAwait(false))
            {
                string line = Redact(raw, run.Password);
                if (line.Length == 0) continue;
                run.LastErrorLine = line.Length > 400 ? line[..400] : line;
                AddLog(ClientSessionLogLevel.Warning, "tun: " + line);
            }
        }
        catch (OperationCanceledException) when (run.SessionCts.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            AddLog(ClientSessionLogLevel.Warning, "TUN diagnostic stream closed.");
        }
    }

    private async Task MonitorReadyAsync(EngineRun run)
    {
        try { await Task.Delay(_options.ReadyTimeout, _time, run.SessionCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        bool timedOut;
        lock (_stateLock)
        {
            timedOut = !run.IntentionalStop && ReferenceEquals(_run, run) &&
                _snapshot.SessionGeneration == run.Generation && _snapshot.State == ClientConnectionState.Connecting;
        }
        if (!timedOut) return;
        run.TimedOut = true;
        string detail = string.IsNullOrWhiteSpace(run.LastErrorLine) ? string.Empty : " " + run.LastErrorLine;
        PublishFailure(run.Profile,
            $"Timed out after {(int)_options.ReadyTimeout.TotalSeconds}s waiting for the TUN engine to report ready.{detail}", run.Generation);
        try { await run.Process.StopAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private async Task MonitorHealthAsync(EngineRun run)
    {
        while (!run.SessionCts.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(1), _time, run.SessionCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            bool stale = false;
            lock (_stateLock)
            {
                if (!ReferenceEquals(_run, run) || _snapshot.SessionGeneration != run.Generation ||
                    _snapshot.State != ClientConnectionState.Connected || _snapshot.Health != ClientSessionHealth.Healthy)
                {
                    continue;
                }
                DateTimeOffset evidence = _snapshot.HealthEvidenceAt ?? DateTimeOffset.MinValue;
                if (_time.GetUtcNow() - evidence <= _options.HealthTimeout) continue;
                _snapshot = _snapshot with
                {
                    Revision = ++_revision,
                    UpdatedAt = _time.GetUtcNow(),
                    Health = ClientSessionHealth.Unhealthy,
                    Lifecycle = ClientLifecycleState.Blocked,
                    CaptureError = "No health evidence from the TUN engine within the configured timeout.",
                };
                AppendLogLocked(ClientSessionLogLevel.Warning, "TUN engine health evidence is stale; the session is blocked until fresh stats arrive.");
                stale = true;
            }
            if (stale) RaiseChanged();
        }
    }

    private async Task MonitorExitAsync(EngineRun run)
    {
        int? exitCode = null;
        try { exitCode = await run.Process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        await Task.WhenAny(Task.WhenAll(run.OutputPump, run.ErrorPump), Task.Delay(TimeSpan.FromMilliseconds(500), _time)).ConfigureAwait(false);
        bool stopping = run.IntentionalStop;
        bool timedOut = run.TimedOut;
        try
        {
            if (stopping && !timedOut)
            {
                if (exitCode == 0) PublishStoppedSnapshot(run, exitCode);
                else PublishStopUnconfirmed(run, exitCode);
            }
            else if (!timedOut)
            {
                string code = exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
                string detail = string.IsNullOrWhiteSpace(run.LastErrorLine) ? string.Empty : " " + run.LastErrorLine;
                PublishUnexpectedExit(run, $"The TUN engine exited unexpectedly (exit code {code}).{detail}");
            }
        }
        finally
        {
            await CleanupRunAsync(run).ConfigureAwait(false);
            lock (_stateLock)
            {
                // WaitForExitAsync completed, so the process is gone even if an earlier Stop cleanup
                // pass ran before the exit was observed. A replacement is now safe.
                if (ReferenceEquals(_run, run)) _run = null;
            }
            run.ExitFinished.TrySetResult(true);
        }
    }

    private async Task CleanupRunAsync(EngineRun run)
    {
        if (Interlocked.Exchange(ref run.CleanedUp, 1) != 0) return;
        try { run.SessionCts.Cancel(); } catch (ObjectDisposedException) { }
        await Task.WhenAny(
            Task.WhenAll(run.OutputPump, run.ErrorPump, run.ReadyMonitor, run.HealthMonitor),
            Task.Delay(TimeSpan.FromMilliseconds(800), _time)).ConfigureAwait(false);
        try { await run.Process.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        DeleteDirectory(run.Directory);
    }

    private ClientSessionSnapshot PublishFailure(ClientProfile profile, string message, long generation = 0)
    {
        lock (_stateLock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            _snapshot = new ClientSessionSnapshot(++_revision, ClientConnectionState.Error, profile, null, null, message, 0, 0, 0, 0, null, null, now)
            {
                Lifecycle = ClientLifecycleState.Error,
                CaptureMode = ClientCaptureMode.Tun,
                CaptureState = ClientCaptureState.Failed,
                CaptureRoles = SystemProxyEndpointRole.None,
                CaptureError = message,
                Health = ClientSessionHealth.Unknown,
                SessionGeneration = generation == 0 ? _generation : generation,
                ConnectionRows = Array.Empty<ClientConnectionRow>(),
            };
            AppendLogLocked(ClientSessionLogLevel.Error, message);
        }
        RaiseChanged();
        return Snapshot;
    }

    private void PublishUnexpectedExit(EngineRun run, string message)
    {
        lock (_stateLock)
        {
            if (_run is not null && !ReferenceEquals(_run, run)) return;
            if (run.ExitOutcomePublished) return;
            DateTimeOffset now = _time.GetUtcNow();
            _snapshot = new ClientSessionSnapshot(++_revision, ClientConnectionState.Error, run.Profile, null, null, message, 0, 0, 0, 0, null, null, now)
            {
                Lifecycle = ClientLifecycleState.Error,
                CaptureMode = ClientCaptureMode.Tun,
                CaptureState = ClientCaptureState.Failed,
                CaptureRoles = SystemProxyEndpointRole.None,
                CaptureError = message,
                Health = ClientSessionHealth.Unknown,
                SessionGeneration = run.Generation,
                ConnectionRows = Array.Empty<ClientConnectionRow>(),
            };
            AppendLogLocked(ClientSessionLogLevel.Error, message);
            run.ExitOutcomePublished = true;
        }
        RaiseChanged();
    }

    private void PublishStopUnconfirmed(EngineRun run, int? exitCode)
    {
        lock (_stateLock)
        {
            if (run.ExitOutcomePublished) return;
            if (_run is not null && !ReferenceEquals(_run, run)) return;
            string detail = string.IsNullOrWhiteSpace(run.LastErrorLine) ? string.Empty : " " + run.LastErrorLine;
            string message = exitCode is { } code
                ? $"The TUN engine stopped with exit code {code.ToString(CultureInfo.InvariantCulture)} instead of a clean shutdown; OS routes or DNS may not have been restored.{detail}"
                : $"The TUN engine did not report a clean exit after the stop request (exit code unknown); OS routes or DNS may not have been restored.{detail}";
            DateTimeOffset now = _time.GetUtcNow();
            _snapshot = new ClientSessionSnapshot(++_revision, ClientConnectionState.Error, run.Profile, null, null, message, 0, 0, 0, 0, null, null, now)
            {
                Lifecycle = ClientLifecycleState.Error,
                CaptureMode = ClientCaptureMode.Tun,
                CaptureState = ClientCaptureState.Failed,
                CaptureRoles = SystemProxyEndpointRole.None,
                CaptureError = message,
                Health = ClientSessionHealth.Unknown,
                SessionGeneration = run.Generation,
                ConnectionRows = Array.Empty<ClientConnectionRow>(),
            };
            AppendLogLocked(ClientSessionLogLevel.Error, message);
            run.ExitOutcomePublished = true;
            // A clean helper exit discovered later may still replace this unconfirmed snapshot with
            // Stopped; an unexpected error without this marker stays terminal.
            run.StopOutcomeUnconfirmed = true;
            _stopRestoreUnconfirmed = true;
        }
        RaiseChanged();
    }

    private void PublishStoppedSnapshot(EngineRun? run, int? exitCode = null)
    {
        lock (_stateLock)
        {
            if (run is not null && _run is not null && !ReferenceEquals(_run, run)) return;
            if (run is not null)
            {
                if (run.ExitOutcomePublished && !run.StopOutcomeUnconfirmed) return;
                run.ExitOutcomePublished = true;
                run.StopOutcomeUnconfirmed = false;
            }
            _stopRestoreUnconfirmed = false;
            _snapshot = IdleSnapshot(_options.PreferencesProvider?.Invoke() ?? CapturePreferences.Default, ++_revision, _generation);
            AppendLogLocked(ClientSessionLogLevel.Info, run is null
                ? "TUN session stopped."
                : $"TUN engine stopped{(exitCode is { } code ? $" (exit code {code})" : string.Empty)}; OS routes and DNS are restored.");
        }
        RaiseChanged();
    }

    private void Publish(Func<ClientSessionSnapshot, ClientSessionSnapshot> mutate, string? logMessage = null)
    {
        lock (_stateLock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            _snapshot = mutate(_snapshot) with { Revision = ++_revision, UpdatedAt = now };
            if (logMessage is { Length: > 0 }) AppendLogLocked(ClientSessionLogLevel.Info, logMessage);
        }
        RaiseChanged();
    }

    private ClientSessionSnapshot FreshSnapshot(ClientConnectionState state, ClientProfile? profile) =>
        new(0, state, profile, null, null, null, 0, 0, 0, 0, null, null, _time.GetUtcNow());

    private ClientSessionSnapshot IdleSnapshot(CapturePreferences preferences, long revision, long generation)
    {
        _ = preferences;
        return new ClientSessionSnapshot(revision, ClientConnectionState.Disconnected, null, null, null, null, 0, 0, 0, 0, null, null, _time.GetUtcNow())
        {
            Lifecycle = ClientLifecycleState.Stopped,
            CaptureMode = ClientCaptureMode.Tun,
            CaptureState = ClientCaptureState.Inactive,
            CaptureRoles = SystemProxyEndpointRole.None,
            Health = ClientSessionHealth.Unknown,
            SessionGeneration = generation,
            ConnectionRows = Array.Empty<ClientConnectionRow>(),
        };
    }

    private void AddLog(ClientSessionLogLevel level, string message)
    {
        lock (_stateLock) AppendLogLocked(level, message);
        RaiseChanged();
    }

    private void AppendLogLocked(ClientSessionLogLevel level, string message)
    {
        string text = message.Length <= _maxLogLength ? message : message[.._maxLogLength];
        _logs.Enqueue(new ClientSessionLogEntry(_time.GetUtcNow(), level, text));
        while (_logs.Count > _logCapacity) _logs.Dequeue();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private static string Redact(string line, string secret) =>
        string.IsNullOrEmpty(secret) ? line : line.Replace(secret, "***", StringComparison.Ordinal);

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static bool TryReadNonNegative(JsonElement root, string name, out long value)
    {
        value = 0;
        if (!root.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt64(out long parsed) || parsed < 0)
        {
            return false;
        }
        value = parsed;
        return true;
    }

    private static void DeleteDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return;
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class EngineRun
    {
        public EngineRun(long generation, IClientEngineProcess process, string directory, string profilePath, string password, ClientProfile profile)
        {
            Generation = generation;
            Process = process;
            Directory = directory;
            ProfilePath = profilePath;
            Password = password;
            Profile = profile;
        }

        public long Generation { get; }
        public IClientEngineProcess Process { get; }
        public string Directory { get; }
        public string ProfilePath { get; }
        public string Password { get; }
        public ClientProfile Profile { get; }
        public CancellationTokenSource SessionCts { get; } = new();
        public Task OutputPump { get; set; } = Task.CompletedTask;
        public Task ErrorPump { get; set; } = Task.CompletedTask;
        public Task ExitTask { get; set; } = Task.CompletedTask;
        public Task ReadyMonitor { get; set; } = Task.CompletedTask;
        public Task HealthMonitor { get; set; } = Task.CompletedTask;
        public TaskCompletionSource<bool> ExitFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile string? LastErrorLine;
        public int CleanedUp;
        public bool ExitOutcomePublished;
        public bool StopOutcomeUnconfirmed;
        private volatile bool _intentionalStop;
        public bool IntentionalStop { get => _intentionalStop; set => _intentionalStop = value; }
        private volatile bool _timedOut;
        public bool TimedOut { get => _timedOut; set => _timedOut = value; }
    }
}
#endif
