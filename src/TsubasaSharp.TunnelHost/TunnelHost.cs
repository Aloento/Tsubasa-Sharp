using System.Text.Json;
using AddressFamily = System.Net.Sockets.AddressFamily;
using IPAddress = System.Net.IPAddress;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.TunnelHost;

/// <summary>
/// Owns one desktop TUN session: it opens the platform device, captures and journals the prior OS
/// network state, applies addresses/routes/DNS, starts the existing <see cref="TunDataPlane"/>,
/// and restores the captured OS state on stop, failure, unexpected data-plane exit or disposal.
/// A durable journal makes an interrupted session recoverable with <see cref="RecoverAsync"/>.
/// </summary>
public sealed class TunnelHost : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly TunnelHostOptions _options;
    private readonly TunnelPlatformRequest _request;
    private readonly TunDeviceOptions _deviceOptions;
    private readonly TunnelJournalStore _journal;
    private readonly TimeProvider _time;
    private readonly Queue<TunnelHostLogEntry> _logs = new();

    private TunnelHostState _state = TunnelHostState.Stopped;
    private string? _platformId;
    private bool _osStateApplied;
    private bool _dataPlaneStarted;
    private bool _dataPlaneCompleted;
    private bool _pendingRestore;
    private bool _socketProtectionActive;
    private TunnelHostErrorCode? _lastErrorCode;
    private string? _lastError;
    private long _generation;
    private long _recoveryCount;
    private long _rollbackCount;
    private long _nextLogSequence;
    private DateTimeOffset _transitionedAtUtc;
    private bool _disposed;

    private TunnelJournalLock? _journalLock;
    private ITunnelPlatform? _sessionPlatform;
    private TunnelPlatformSnapshot? _sessionSnapshot;
    private TunnelPlatformRequest? _sessionRequest;
    private ITunDevice? _sessionDevice;
    private TunDataPlane? _sessionPlane;
    private TunnelHostDnsSession? _sessionDns;
    private L3VpnClientConnection? _sessionL3Connection;
    private bool _sessionL3Active;
    private bool _sessionFallback;
    private CancellationTokenSource? _sessionRunCts;
    private TaskCompletionSource<bool> _sessionEnded = CompletedSession();

    /// <summary>Validates options and prepares the host without touching the OS, devices or journal files.</summary>
    /// <exception cref="ArgumentException">An option invariant is invalid.</exception>
    /// <exception cref="TunnelHostException">Rule text is invalid (<see cref="TunnelHostErrorCode.InvalidRules"/>).</exception>
    public TunnelHost(TunnelHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _request = options.CreatePlatformRequest();
        _deviceOptions = options.CreateDeviceOptions();
        _journal = new TunnelJournalStore(options.JournalPath);
        _time = options.TimeProvider;
        _transitionedAtUtc = Now();
    }

    /// <summary>Current lifecycle state.</summary>
    public TunnelHostState State
    {
        get
        {
            lock (_sync)
                return _state;
        }
    }

    /// <summary>The absolute recovery journal path owned by this host.</summary>
    public string JournalPath => _journal.FilePath;

    /// <summary>Point-in-time host and data-plane snapshot, equivalent to <see cref="GetSnapshot"/>.</summary>
    public TunnelHostSnapshot Snapshot => GetSnapshot();

    /// <summary>
    /// Starts a TUN session and returns once the data plane is running. Starting again while Running
    /// is a no-op. A stale journal is recovered first. Every startup failure attempts rollback before
    /// throwing; an existing data plane is never replaced while running.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(TunnelHost));
            lock (_sync)
            {
                if (_state == TunnelHostState.Running)
                    return;
            }

            EnsureJournalLockLocked();
            if (HasSessionResourcesLocked())
            {
                bool cleaned = await CleanupSessionLockedAsync(unexpected: false).ConfigureAwait(false);
                if (!cleaned)
                {
                    TunnelHostErrorCode code;
                    string message;
                    lock (_sync)
                    {
                        code = _lastErrorCode ?? TunnelHostErrorCode.RollbackFailed;
                        message = _lastError ?? FailureMessage(code);
                    }
                    if (code == TunnelHostErrorCode.RestoreFailed)
                        code = TunnelHostErrorCode.RollbackFailed;
                    throw new TunnelHostException(code, message);
                }
            }

            ITunnelPlatform platform;
            try
            {
                platform = TunnelPlatformFactory.Create(_options);
            }
            catch (Exception ex)
            {
                TunnelHostErrorCode code = ex is TunnelHostException hostException
                    ? hostException.Code
                    : TunnelHostErrorCode.UnsupportedPlatform;
                bool hasJournal = SafeJournalExists();
                lock (_sync)
                {
                    _lastErrorCode = code;
                    _lastError = FailureMessage(code);
                    _transitionedAtUtc = Now();
                    if (hasJournal)
                    {
                        _state = TunnelHostState.Blocked;
                        _pendingRestore = true;
                    }
                    _sessionEnded.TrySetResult(true);
                }
                AddLog(TunnelHostLogLevel.Error, "PlatformUnavailable", FailureMessage(code));
                if (ex is TunnelHostException)
                    throw;
                throw new TunnelHostException(code, FailureMessage(code), ex);
            }

            if (_journal.Exists)
            {
                try
                {
                    await RecoverJournalLockedAsync(platform, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    lock (_sync)
                    {
                        _state = TunnelHostState.Blocked;
                        _pendingRestore = true;
                        _lastErrorCode = TunnelHostErrorCode.RecoveryFailed;
                        _lastError = "Recovery was cancelled before the prior OS state could be confirmed restored.";
                        _transitionedAtUtc = Now();
                        _sessionEnded.TrySetResult(true);
                    }
                    AddLog(TunnelHostLogLevel.Warning, "RecoveryCancelled", "Recovery was cancelled; the journal was retained.");
                    throw;
                }
                catch (Exception ex)
                {
                    TunnelHostErrorCode code = ex is TunnelHostException hostException
                        && hostException.Code is TunnelHostErrorCode.JournalCorrupt or TunnelHostErrorCode.JournalUnavailable or TunnelHostErrorCode.RecoveryFailed
                        ? hostException.Code
                        : TunnelHostErrorCode.RecoveryFailed;
                    lock (_sync)
                    {
                        _state = TunnelHostState.Blocked;
                        _pendingRestore = true;
                        _lastErrorCode = code;
                        _lastError = FailureMessage(code);
                        _transitionedAtUtc = Now();
                        _sessionEnded.TrySetResult(true);
                    }
                    AddLog(TunnelHostLogLevel.Error, code == TunnelHostErrorCode.JournalCorrupt ? "JournalCorrupt" : "RecoveryFailed", FailureMessage(code));
                    if (ex is TunnelHostException)
                        throw;
                    throw new TunnelHostException(code, FailureMessage(code), ex);
                }
            }

            await StartNewSessionLockedAsync(platform, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseJournalLockIfIdleLocked();
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Starts the session and waits until it ends. Cancelling <paramref name="cancellationToken"/>
    /// requests a graceful stop and then throws <see cref="OperationCanceledException"/>. An unexpected
    /// data-plane exit throws <see cref="TunnelHostException"/> with <see cref="TunnelHostErrorCode.DataPlaneExited"/>
    /// (or the cleanup error code) after attempting OS restoration.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);
        Task<bool> ended;
        lock (_sync)
            ended = _sessionEnded.Task;
        bool failed;
        try
        {
            failed = await ended.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (!failed)
            return;
        TunnelHostErrorCode code;
        lock (_sync)
            code = _lastErrorCode ?? TunnelHostErrorCode.DataPlaneExited;
        throw new TunnelHostException(code, FailureMessage(code));
    }

    /// <summary>
    /// Stops a running session in order: data plane, OS restoration, journal removal, device disposal.
    /// Idempotent. If restoration or journal removal fails the host remains Blocked with PendingRestore
    /// true and this method throws; calling it again or <see cref="RecoverAsync"/> retries restoration.
    /// Cancellation only cancels waiting for the lifecycle gate; teardown itself always runs to completion.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            TunnelHostState stateBefore;
            lock (_sync)
                stateBefore = _state;
            bool hasResources = HasSessionResourcesLocked();
            bool hasJournal = _journal.Exists;
            if (!hasResources && !hasJournal && stateBefore == TunnelHostState.Stopped)
                return;

            if (hasResources)
            {
                bool cleaned = await CleanupSessionLockedAsync(unexpected: false).ConfigureAwait(false);
                if (!cleaned)
                {
                    TunnelHostErrorCode code;
                    string message;
                    lock (_sync)
                    {
                        code = _lastErrorCode ?? TunnelHostErrorCode.RestoreFailed;
                        message = _lastError ?? FailureMessage(code);
                    }
                    throw new TunnelHostException(code, message);
                }
            }

            if (_journal.Exists)
            {
                try
                {
                    ITunnelPlatform platform = ResolvePlatformForRecovery();
                    await RecoverJournalLockedAsync(platform, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    TunnelHostErrorCode code = ex is TunnelHostException hostException
                        && hostException.Code is TunnelHostErrorCode.JournalCorrupt or TunnelHostErrorCode.JournalUnavailable
                        ? hostException.Code
                        : TunnelHostErrorCode.RecoveryFailed;
                    lock (_sync)
                    {
                        _state = TunnelHostState.Blocked;
                        _pendingRestore = true;
                        _lastErrorCode = code;
                        _lastError = FailureMessage(code);
                        _transitionedAtUtc = Now();
                        _sessionEnded.TrySetResult(true);
                    }
                    AddLog(TunnelHostLogLevel.Error, code == TunnelHostErrorCode.JournalCorrupt ? "JournalCorrupt" : "RecoveryFailed", FailureMessage(code));
                    if (ex is TunnelHostException)
                        throw;
                    throw new TunnelHostException(code, FailureMessage(code), ex);
                }
            }

            lock (_sync)
            {
                _state = TunnelHostState.Stopped;
                _lastErrorCode = null;
                _lastError = null;
                _transitionedAtUtc = Now();
            }
            if (stateBefore == TunnelHostState.Degraded)
                AddLog(TunnelHostLogLevel.Info, "Stopped", "Tunnel host stopped after the data plane ended.");
            ReleaseJournalLockIfIdleLocked();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Attempts the same graceful teardown as <see cref="StopAsync"/> and releases every handle.
    /// If OS restoration cannot be confirmed, the journal is kept and the host is Blocked/PendingRestore;
    /// use <see cref="RecoverAsync"/> with the same options. DisposeAsync is idempotent and does not throw
    /// for a restoration failure (inspect <see cref="GetSnapshot"/> and <see cref="GetLogs"/>).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            bool cleaned = true;
            if (HasSessionResourcesLocked())
                cleaned = await CleanupSessionLockedAsync(unexpected: false).ConfigureAwait(false);
            if (cleaned && _journal.Exists)
            {
                try
                {
                    ITunnelPlatform platform = ResolvePlatformForRecovery();
                    await RecoverJournalLockedAsync(platform, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    cleaned = false;
                    TunnelHostErrorCode code = ex is TunnelHostException hostException
                        && hostException.Code is TunnelHostErrorCode.JournalCorrupt or TunnelHostErrorCode.JournalUnavailable
                        ? hostException.Code
                        : TunnelHostErrorCode.RecoveryFailed;
                    lock (_sync)
                    {
                        _state = TunnelHostState.Blocked;
                        _pendingRestore = true;
                        _lastErrorCode = code;
                        _lastError = FailureMessage(code);
                        _transitionedAtUtc = Now();
                        _sessionEnded.TrySetResult(true);
                    }
                    AddLog(TunnelHostLogLevel.Error, code == TunnelHostErrorCode.JournalCorrupt ? "JournalCorrupt" : "RecoveryFailed", FailureMessage(code));
                }
            }
            if (!cleaned)
            {
                await ForceReleaseResourcesLockedAsync().ConfigureAwait(false);
                lock (_sync)
                {
                    _pendingRestore = _journal.Exists || _pendingRestore;
                    if (_pendingRestore)
                        _state = TunnelHostState.Blocked;
                    _sessionEnded.TrySetResult(true);
                }
            }
            lock (_sync)
            {
                _disposed = true;
                _sessionEnded.TrySetResult(true);
            }
        }
        finally
        {
            ReleaseJournalLockLocked();
            _lifecycle.Release();
        }
    }

    /// <summary>Thread-safe bounded snapshot of the host and current data plane. Never throws for a stale plane.</summary>
    public TunnelHostSnapshot GetSnapshot()
    {
        TunDataPlane? plane;
        L3VpnClientConnection? l3Connection;
        TunnelHostSnapshot snapshot;
        lock (_sync)
        {
            plane = _sessionPlane;
            l3Connection = _sessionL3Connection;
            bool journalPresent;
            try
            {
                journalPresent = _journal.Exists;
            }
            catch (Exception)
            {
                journalPresent = true;
            }
            snapshot = new TunnelHostSnapshot
            {
                State = _state,
                InterfaceName = (_sessionRequest ?? _request).InterfaceName,
                PlatformId = _platformId,
                JournalPath = _journal.FilePath,
                JournalPresent = journalPresent,
                OsStateApplied = _osStateApplied,
                DataPlaneStarted = _dataPlaneStarted,
                SocketProtectionActive = _socketProtectionActive,
                DataPlaneCompleted = _dataPlaneCompleted,
                PendingRestore = _pendingRestore,
                LastErrorCode = _lastErrorCode,
                LastError = _lastError,
                Generation = _generation,
                RecoveryCount = _recoveryCount,
                RollbackCount = _rollbackCount,
                TransitionedAtUtc = _transitionedAtUtc,
                IsLayer3 = _sessionL3Active,
                L3Backend = _sessionL3Active
                    ? (_options.L3VpnTransportFactory is not null ? "l3-datagram" : "legacy-l3-stream")
                    : _sessionFallback ? "local-termination" : null,
                Ipv6Mode = _options.EnableL3Vpn ? _options.L3VpnIpv6Mode : null,
                Ipv6Negotiated = _sessionFallback ? false : l3Connection?.Ipv6Negotiated,
                NegotiatedMtu = _sessionFallback ? _options.Mtu : l3Connection?.NegotiatedMtu,
            };
        }
        if (l3Connection is not null)
            snapshot = snapshot with { Ipv6Negotiated = l3Connection.Ipv6Negotiated, NegotiatedMtu = l3Connection.NegotiatedMtu };
        if (plane is not null)
        {
            TunDataPlaneSnapshot dataPlane;
            try
            {
                dataPlane = plane.GetSnapshot();
            }
            catch (Exception)
            {
                dataPlane = default;
            }
            snapshot = snapshot with { DataPlane = dataPlane };
            if (dataPlane.L3Vpn.Active && snapshot.IsLayer3)
                snapshot = snapshot with { Ipv6Negotiated = dataPlane.L3Vpn.Ipv6Negotiated, NegotiatedMtu = dataPlane.L3Vpn.NegotiatedMtu };
        }
        return snapshot;
    }

    /// <summary>Returns a copy of the bounded metadata-only log ring in chronological order.</summary>
    public IReadOnlyList<TunnelHostLogEntry> GetLogs()
    {
        lock (_sync)
            return _logs.ToArray();
    }

    /// <summary>
    /// Restores OS state from a stale journal using the platform selected from <paramref name="options"/>
    /// (or the injected platform). Returns false when no journal exists. Holds the same exclusive
    /// journal lock as a running <see cref="TunnelHost"/>; a live host yields JournalLocked. The journal
    /// is deleted only after restoration succeeds; cancellation or a restore error leaves it intact.
    /// This is an explicit next-run recovery API, not a background watchdog.
    /// </summary>
    public static async Task<bool> RecoverAsync(TunnelHostOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var store = new TunnelJournalStore(options.JournalPath);
        using TunnelJournalLock journalLock = store.AcquireLock();
        TunnelJournal? record = store.Read();
        if (record is null)
            return false;
        cancellationToken.ThrowIfCancellationRequested();

        ITunnelPlatform platform;
        try
        {
            platform = TunnelPlatformFactory.Create(options);
        }
        catch (Exception ex)
        {
            throw new TunnelHostException(TunnelHostErrorCode.RecoveryFailed, FailureMessage(TunnelHostErrorCode.RecoveryFailed), ex);
        }
        if (!string.Equals(record.PlatformSnapshot.PlatformId, SafePlatformId(platform), StringComparison.Ordinal))
        {
            throw new TunnelHostException(
                TunnelHostErrorCode.RecoveryFailed,
                "The recovery journal belongs to a different OS platform backend than the configured host.");
        }
        try
        {
            await platform.RestoreAsync(record.PlatformSnapshot, record.Request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new TunnelHostException(TunnelHostErrorCode.RecoveryFailed, FailureMessage(TunnelHostErrorCode.RecoveryFailed), ex);
        }

        try
        {
            store.Delete();
        }
        catch (Exception ex)
        {
            throw new TunnelHostException(
                TunnelHostErrorCode.RecoveryFailed,
                "OS state was restored but the recovery journal could not be deleted; run RecoverAsync again to finish recovery.",
                ex);
        }
        return true;
    }

    private async Task StartNewSessionLockedAsync(ITunnelPlatform platform, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long generation;
        lock (_sync)
        {
            generation = ++_generation;
            _platformId = SafePlatformId(platform);
            _state = TunnelHostState.Starting;
            _osStateApplied = false;
            _dataPlaneStarted = false;
            _dataPlaneCompleted = false;
            _pendingRestore = false;
            _socketProtectionActive = false;
            _lastErrorCode = null;
            _lastError = null;
            _transitionedAtUtc = Now();
            _sessionPlatform = null;
            _sessionSnapshot = null;
            _sessionRequest = null;
            _sessionDevice = null;
            _sessionPlane = null;
            _sessionDns = null;
            _sessionL3Connection = null;
            _sessionL3Active = false;
            _sessionFallback = false;
            _sessionRunCts = null;
            _sessionEnded = NewSessionEnded();
        }
        AddLog(TunnelHostLogLevel.Info, "Starting", "Tunnel session startup began.");

        ITunDevice? device = null;
        TunnelPlatformSnapshot? snapshot = null;
        TunDataPlane? plane = null;
        TunnelHostDnsSession? dnsSession = null;
        L3VpnClientConnection? l3Connection = null;
        CancellationTokenSource? runCts = null;
        bool journalWritten = false;
        TunnelHostErrorCode stage = TunnelHostErrorCode.DeviceOpenFailed;
        try
        {
            bool layer3 = _options.EnableL3Vpn;
            bool l3Active = false;
            if (layer3)
            {
                stage = TunnelHostErrorCode.L3VpnNegotiationFailed;
                l3Connection = await ConnectL3VpnAsync(cancellationToken).ConfigureAwait(false);
                if (l3Connection is not null)
                {
                    l3Active = true;
                    lock (_sync)
                    {
                        _sessionL3Connection = l3Connection;
                        _sessionL3Active = true;
                    }
                    AddLog(TunnelHostLogLevel.Info, "L3VpnNegotiated",
                        l3Connection.Ipv6Negotiated
                            ? "The Layer 3 VPN session was negotiated with IPv6 enabled."
                            : "The Layer 3 VPN session was negotiated without IPv6.");
                }
                else
                {
                    if (_options.RequireL3Vpn)
                        throw new InvalidOperationException("The relay server does not offer the Layer 3 VPN gateway and the session requires Layer 3 routing.");
                    lock (_sync)
                        _sessionFallback = true;
                    AddLog(TunnelHostLogLevel.Warning, "L3VpnFallback",
                        "The relay server does not offer the Layer 3 VPN gateway; the session uses client-local termination with IPv6 blocked.");
                }
            }
            stage = TunnelHostErrorCode.DeviceOpenFailed;
            device = (_options.DeviceFactory ?? TunDeviceFactory.Create)(_deviceOptions);
            if (device is null)
                throw new InvalidOperationException("The device factory returned null.");
            TunnelPlatformRequest sessionRequest = l3Active
                ? BuildL3PlatformRequest(l3Connection!)
                : layer3 ? BuildFallbackPlatformRequest() : _request;
            if (device.InterfaceName is not null)
            {
                TunnelHostValidation.ValidateInterfaceName(device.InterfaceName, nameof(device.InterfaceName));
                if (!string.Equals(device.InterfaceName, sessionRequest.InterfaceName, StringComparison.Ordinal))
                    sessionRequest = sessionRequest with { InterfaceName = device.InterfaceName };
            }
            lock (_sync)
            {
                _sessionDevice = device;
                _sessionPlatform = platform;
            }
            AddLog(TunnelHostLogLevel.Debug, "DeviceOpened", "The TUN device was opened.");

            stage = TunnelHostErrorCode.PlatformCaptureFailed;
            snapshot = await platform.CaptureAsync(sessionRequest, cancellationToken).ConfigureAwait(false);
            ValidateCapturedSnapshot(platform, snapshot, sessionRequest);
            lock (_sync)
            {
                _sessionSnapshot = snapshot;
                _sessionRequest = sessionRequest;
            }
            AddLog(TunnelHostLogLevel.Debug, "PlatformCaptured", "The prior OS network state was captured.");

            ISocketProtector? protector = null;
            if (!layer3 || !l3Active)
            {
                stage = TunnelHostErrorCode.SocketProtectionUnavailable;
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    protector = ResolveSocketProtector(platform, snapshot, sessionRequest);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new TunnelPlatformException(
                        SafePlatformId(platform),
                        "Socket protection could not be constructed from the captured upstream state: " + ex.Message,
                        ex);
                }
                if (protector is null && RequiresSocketProtection(_options))
                {
                    throw new TunnelPlatformException(
                        SafePlatformId(platform),
                        "DIRECT rules require an active socket protector, but none could be constructed from the captured upstream state; no tunnel was started.");
                }
                lock (_sync)
                    _socketProtectionActive = protector is not null;
                AddLog(
                    protector is not null ? TunnelHostLogLevel.Debug : TunnelHostLogLevel.Warning,
                    protector is not null ? "SocketProtectionResolved" : "SocketProtectionUnavailable",
                    protector is not null
                        ? "Direct sockets will be pinned to the captured upstream path."
                        : "No socket protector is active; built-in DIRECT paths are disabled and DIRECT flows fail closed.");
            }
            else
            {
                AddLog(TunnelHostLogLevel.Debug, "SocketProtectionDisabled", "Layer 3 traffic is forwarded by the gateway through the relay datagram rail; protected direct sockets are not used.");
            }

            stage = TunnelHostErrorCode.DnsTransportInitFailed;
            if ((!layer3 || !l3Active) && _options.DnsTransportConfig is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                dnsSession = CreateDnsSession();
                lock (_sync)
                    _sessionDns = dnsSession;
                AddLog(TunnelHostLogLevel.Debug, "DnsTransportResolved", "The host-owned DNS transport stack and resolver are active.");
            }

            stage = TunnelHostErrorCode.JournalWriteFailed;
            cancellationToken.ThrowIfCancellationRequested();
            _journal.Write(new TunnelJournal
            {
                CreatedAtUtc = Now(),
                PlatformSnapshot = snapshot,
                Request = sessionRequest,
            });
            journalWritten = true;
            AddLog(TunnelHostLogLevel.Info, "JournalWritten", "The recovery journal was durably written before OS mutation.");

            stage = TunnelHostErrorCode.PlatformApplyFailed;
            cancellationToken.ThrowIfCancellationRequested();
            await platform.ApplyAsync(snapshot, sessionRequest, cancellationToken).ConfigureAwait(false);
            lock (_sync)
                _osStateApplied = true;
            AddLog(TunnelHostLogLevel.Info, "PlatformApplied", "TUN address, routes, MTU and DNS were applied.");

            stage = TunnelHostErrorCode.DataPlaneStartFailed;
            cancellationToken.ThrowIfCancellationRequested();
            TunDataPlaneOptions dataPlaneOptions = TunnelDataPlaneComposer.CreateOptions(_options, device, protector, dnsSession?.Resolver, l3Connection, layer3 && !l3Active);
            plane = new TunDataPlane(dataPlaneOptions);
            runCts = new CancellationTokenSource();
            lock (_sync)
            {
                _sessionPlane = plane;
                _sessionRunCts = runCts;
                // The data plane owns the already negotiated connection from this point on.
                _sessionL3Connection = null;
            }
            await plane.StartAsync(runCts.Token).ConfigureAwait(false);
            lock (_sync)
                _dataPlaneStarted = true;
            cancellationToken.ThrowIfCancellationRequested();
            Task loop = plane.Completion;
            lock (_sync)
            {
                _state = TunnelHostState.Running;
                _transitionedAtUtc = Now();
            }
            AddLog(TunnelHostLogLevel.Info, "Running", "The TUN host and data plane are running.");
            _ = ObserveDataPlaneAsync(plane, generation, loop);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            if (!journalWritten)
            {
                await ClearPreJournalFailureLockedAsync(device).ConfigureAwait(false);
                lock (_sync)
                {
                    _state = TunnelHostState.Stopped;
                    _lastErrorCode = null;
                    _lastError = null;
                    _transitionedAtUtc = Now();
                }
                AddLog(TunnelHostLogLevel.Warning, "StartCancelled", "Startup was cancelled before any OS mutation.");
                throw;
            }
            bool cleaned = await CleanupSessionLockedAsync(unexpected: false).ConfigureAwait(false);
            if (cleaned)
            {
                lock (_sync)
                {
                    _state = TunnelHostState.Stopped;
                    _lastErrorCode = stage;
                    _lastError = FailureMessage(stage);
                    _transitionedAtUtc = Now();
                }
                AddLog(TunnelHostLogLevel.Warning, "StartCancelled", "Startup was cancelled; applied OS state was rolled back.");
                throw;
            }
            lock (_sync)
            {
                _lastErrorCode = TunnelHostErrorCode.RollbackFailed;
                _lastError = FailureMessage(TunnelHostErrorCode.RollbackFailed);
                _transitionedAtUtc = Now();
            }
            AddLog(TunnelHostLogLevel.Error, "RollbackFailed", FailureMessage(TunnelHostErrorCode.RollbackFailed));
            throw new TunnelHostException(TunnelHostErrorCode.RollbackFailed, FailureMessage(TunnelHostErrorCode.RollbackFailed), ex);
        }
        catch (Exception ex)
        {
            if (!journalWritten)
            {
                await ClearPreJournalFailureLockedAsync(device).ConfigureAwait(false);
                lock (_sync)
                {
                    _state = TunnelHostState.Stopped;
                    _osStateApplied = false;
                    _dataPlaneStarted = false;
                    _dataPlaneCompleted = false;
                    _pendingRestore = false;
                    _lastErrorCode = stage;
                    _lastError = FailureMessage(stage);
                    _transitionedAtUtc = Now();
                }
                AddLog(TunnelHostLogLevel.Error, stage.ToString(), FailureMessage(stage));
                throw new TunnelHostException(stage, FailureMessage(stage), ex);
            }
            bool cleaned = await CleanupSessionLockedAsync(unexpected: false).ConfigureAwait(false);
            if (cleaned)
            {
                lock (_sync)
                {
                    _state = TunnelHostState.Stopped;
                    _lastErrorCode = stage;
                    _lastError = FailureMessage(stage);
                    _transitionedAtUtc = Now();
                }
                AddLog(TunnelHostLogLevel.Error, stage.ToString(), FailureMessage(stage));
                throw new TunnelHostException(stage, FailureMessage(stage), ex);
            }
            lock (_sync)
            {
                _lastErrorCode = TunnelHostErrorCode.RollbackFailed;
                _lastError = FailureMessage(TunnelHostErrorCode.RollbackFailed);
                _transitionedAtUtc = Now();
            }
            AddLog(TunnelHostLogLevel.Error, "RollbackFailed", FailureMessage(TunnelHostErrorCode.RollbackFailed));
            throw new TunnelHostException(TunnelHostErrorCode.RollbackFailed, FailureMessage(TunnelHostErrorCode.RollbackFailed), ex);
        }
    }

    private TunnelHostDnsSession CreateDnsSession()
    {
        DnsTransportStackConfig config = _options.DnsTransportConfig!;
        Func<DnsTransportStackConfig, DnsTransportStack> factory = _options.DnsTransportStackFactory ?? DnsTransportFactory.CreateStack;
        DnsTransportStack? stack = null;
        try
        {
            stack = factory(config) ?? throw new InvalidOperationException("The DNS transport stack factory returned null.");
            DnsResolver resolver = TunnelDataPlaneComposer.CreateResolver(_options, stack.Direct, stack.Proxy);
            return new TunnelHostDnsSession(stack, resolver);
        }
        catch
        {
            stack?.Dispose();
            throw;
        }
    }

    private void DisposeDnsSessionBestEffort(TunnelHostDnsSession dnsSession)
    {
        try
        {
            dnsSession.Dispose();
        }
        catch (Exception)
        {
            AddLog(TunnelHostLogLevel.Warning, "DnsDisposeFailed", "The DNS transport stack reported a dispose failure.");
        }
    }

    private async Task ClearPreJournalFailureLockedAsync(ITunDevice? device)
    {
        TunnelHostDnsSession? dnsSession;
        L3VpnClientConnection? l3Connection;
        lock (_sync)
        {
            dnsSession = _sessionDns;
            _sessionDns = null;
            l3Connection = _sessionL3Connection;
            _sessionL3Connection = null;
            _sessionDevice = null;
            _sessionSnapshot = null;
            _sessionRequest = null;
            _sessionPlatform = null;
            _sessionPlane = null;
            _socketProtectionActive = false;
            if (_sessionRunCts is not null)
            {
                try
                {
                    _sessionRunCts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
                _sessionRunCts = null;
            }
        }
        if (dnsSession is not null)
            DisposeDnsSessionBestEffort(dnsSession);
        if (l3Connection is not null)
            await DisposeL3ConnectionBestEffortAsync(l3Connection).ConfigureAwait(false);
        if (device is not null)
        {
            try
            {
                await device.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                AddLog(TunnelHostLogLevel.Warning, "DeviceDisposeFailed", "The TUN device reported a dispose failure.");
            }
        }
    }

    private async Task DisposeL3ConnectionBestEffortAsync(L3VpnClientConnection connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            AddLog(TunnelHostLogLevel.Warning, "L3VpnDisposeFailed", "The Layer 3 connection reported a dispose failure.");
        }
    }

    private async Task<bool> CleanupSessionLockedAsync(bool unexpected)
    {
        ITunnelPlatform? platform;
        TunnelPlatformSnapshot? snapshot;
        TunnelPlatformRequest? request;
        ITunDevice? device;
        TunDataPlane? plane;
        TunnelHostDnsSession? dnsSession;
        L3VpnClientConnection? l3Connection;
        CancellationTokenSource? runCts;
        lock (_sync)
        {
            platform = _sessionPlatform;
            snapshot = _sessionSnapshot;
            request = _sessionRequest;
            device = _sessionDevice;
            plane = _sessionPlane;
            dnsSession = _sessionDns;
            _sessionDns = null;
            l3Connection = _sessionL3Connection;
            _sessionL3Connection = null;
            runCts = _sessionRunCts;
            if (platform is null && snapshot is null && device is null && plane is null && dnsSession is null)
                return !_pendingRestore;
            _state = TunnelHostState.Stopping;
            _transitionedAtUtc = Now();
            _socketProtectionActive = false;
        }
        AddLog(TunnelHostLogLevel.Info, "Stopping", "Tunnel session teardown started.");

        if (runCts is not null)
        {
            try
            {
                runCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        if (plane is not null)
        {
            try
            {
                await plane.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                AddLog(TunnelHostLogLevel.Warning, "DataPlaneDisposeFailed", "The data plane reported a cleanup failure.");
            }
            bool completed;
            try
            {
                completed = plane.GetSnapshot().Completed;
            }
            catch (Exception)
            {
                completed = false;
            }
            lock (_sync)
            {
                _dataPlaneCompleted = completed || _dataPlaneCompleted;
                _sessionPlane = null;
            }
        }
        if (runCts is not null)
        {
            try
            {
                runCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
            lock (_sync)
                _sessionRunCts = null;
        }
        if (dnsSession is not null)
            DisposeDnsSessionBestEffort(dnsSession);
        if (l3Connection is not null)
            await DisposeL3ConnectionBestEffortAsync(l3Connection).ConfigureAwait(false);

        Exception? restoreFailure = null;
        if (snapshot is not null)
        {
            if (platform is null || request is null)
                restoreFailure = new InvalidOperationException("The session snapshot is missing its platform or request.");
            else
            {
                try
                {
                    await platform.RestoreAsync(snapshot, request, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    restoreFailure = ex;
                }
            }
        }
        if (restoreFailure is not null)
        {
            lock (_sync)
            {
                _state = TunnelHostState.Blocked;
                _pendingRestore = true;
                _lastErrorCode = TunnelHostErrorCode.RestoreFailed;
                _lastError = FailureMessage(TunnelHostErrorCode.RestoreFailed);
                _transitionedAtUtc = Now();
            }
            AddLog(TunnelHostLogLevel.Error, "RestoreFailed", FailureMessage(TunnelHostErrorCode.RestoreFailed));
            _sessionEnded.TrySetResult(true);
            return false;
        }
        if (snapshot is not null)
        {
            lock (_sync)
            {
                _osStateApplied = false;
                _rollbackCount++;
            }
            AddLog(TunnelHostLogLevel.Info, "OsRestored", "Captured OS state was restored.");
        }

        bool journalDeleted = true;
        try
        {
            _journal.Delete();
        }
        catch (Exception)
        {
            journalDeleted = false;
        }
        if (device is not null)
        {
            try
            {
                await device.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                AddLog(TunnelHostLogLevel.Warning, "DeviceDisposeFailed", "The TUN device reported a dispose failure.");
            }
            lock (_sync)
                _sessionDevice = null;
        }
        if (!journalDeleted)
        {
            lock (_sync)
            {
                _state = TunnelHostState.Blocked;
                _pendingRestore = true;
                _lastErrorCode = TunnelHostErrorCode.RestoreFailed;
                _lastError = "OS state was restored but the recovery journal could not be deleted.";
                _transitionedAtUtc = Now();
                _sessionDevice = null;
                _sessionPlane = null;
                _sessionRunCts = null;
            }
            AddLog(TunnelHostLogLevel.Error, "JournalDeleteFailed", "OS state was restored but the recovery journal could not be deleted.");
            _sessionEnded.TrySetResult(true);
            return false;
        }

        lock (_sync)
        {
            _pendingRestore = false;
            _osStateApplied = false;
            _socketProtectionActive = false;
            _sessionPlatform = null;
            _sessionSnapshot = null;
            _sessionRequest = null;
            _sessionDevice = null;
            _sessionPlane = null;
            _sessionL3Connection = null;
            _sessionRunCts = null;
            if (unexpected)
            {
                _state = TunnelHostState.Degraded;
                _lastErrorCode = TunnelHostErrorCode.DataPlaneExited;
                _lastError = FailureMessage(TunnelHostErrorCode.DataPlaneExited);
            }
            else
            {
                _state = TunnelHostState.Stopped;
            }
            _transitionedAtUtc = Now();
        }
        if (unexpected)
            AddLog(TunnelHostLogLevel.Warning, "DataPlaneExited", FailureMessage(TunnelHostErrorCode.DataPlaneExited));
        else
            AddLog(TunnelHostLogLevel.Info, "Stopped", "Tunnel session stopped and OS state was restored.");
        _sessionEnded.TrySetResult(unexpected);
        return true;
    }

    private async Task ObserveDataPlaneAsync(TunDataPlane plane, long generation, Task loop)
    {
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            bool unexpected;
            lock (_sync)
            {
                unexpected = !_disposed
                    && _state == TunnelHostState.Running
                    && ReferenceEquals(_sessionPlane, plane)
                    && _generation == generation;
            }
            if (!unexpected)
                return;
            bool cleaned = await CleanupSessionLockedAsync(unexpected: true).ConfigureAwait(false);
            if (cleaned)
                ReleaseJournalLockIfIdleLocked();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task RecoverJournalLockedAsync(ITunnelPlatform platform, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TunnelJournal? record = _journal.Read();
        if (record is null)
            return;
        if (!string.Equals(record.PlatformSnapshot.PlatformId, SafePlatformId(platform), StringComparison.Ordinal))
        {
            throw new TunnelHostException(
                TunnelHostErrorCode.RecoveryFailed,
                "The recovery journal belongs to a different OS platform backend than the configured host.");
        }
        try
        {
            await platform.RestoreAsync(record.PlatformSnapshot, record.Request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new TunnelHostException(TunnelHostErrorCode.RecoveryFailed, FailureMessage(TunnelHostErrorCode.RecoveryFailed), ex);
        }
        try
        {
            _journal.Delete();
        }
        catch (Exception ex)
        {
            throw new TunnelHostException(
                TunnelHostErrorCode.RecoveryFailed,
                "OS state was restored but the recovery journal could not be deleted.",
                ex);
        }
        lock (_sync)
        {
            _recoveryCount++;
            _state = TunnelHostState.Stopped;
            _pendingRestore = false;
            _osStateApplied = false;
            _lastErrorCode = null;
            _lastError = null;
            _transitionedAtUtc = Now();
        }
        AddLog(TunnelHostLogLevel.Info, "Recovered", "OS state from a stale journal was restored and the journal was deleted.");
    }

    private async Task ForceReleaseResourcesLockedAsync()
    {
        TunDataPlane? plane;
        ITunDevice? device;
        TunnelHostDnsSession? dnsSession;
        L3VpnClientConnection? l3Connection;
        CancellationTokenSource? runCts;
        lock (_sync)
        {
            plane = _sessionPlane;
            device = _sessionDevice;
            dnsSession = _sessionDns;
            l3Connection = _sessionL3Connection;
            runCts = _sessionRunCts;
            _sessionPlane = null;
            _sessionDevice = null;
            _sessionDns = null;
            _sessionL3Connection = null;
            _sessionRunCts = null;
            _sessionSnapshot = null;
            _sessionRequest = null;
            _sessionPlatform = null;
            _socketProtectionActive = false;
        }
        if (runCts is not null)
        {
            try
            {
                runCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        if (plane is not null)
        {
            try
            {
                await plane.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        if (device is not null)
        {
            try
            {
                await device.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        if (dnsSession is not null)
            DisposeDnsSessionBestEffort(dnsSession);
        if (l3Connection is not null)
            await DisposeL3ConnectionBestEffortAsync(l3Connection).ConfigureAwait(false);
        if (runCts is not null)
        {
            try
            {
                runCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void EnsureJournalLockLocked()
    {
        if (_journalLock is not null)
            return;
        try
        {
            _journalLock = _journal.AcquireLock();
        }
        catch (TunnelHostException ex)
        {
            lock (_sync)
            {
                _lastErrorCode = ex.Code;
                _lastError = FailureMessage(ex.Code);
                _transitionedAtUtc = Now();
            }
            AddLog(TunnelHostLogLevel.Error, "JournalLocked", FailureMessage(ex.Code));
            throw;
        }
    }

    private ITunnelPlatform ResolvePlatformForRecovery()
    {
        try
        {
            return TunnelPlatformFactory.Create(_options);
        }
        catch (Exception ex)
        {
            throw new TunnelHostException(TunnelHostErrorCode.RecoveryFailed, FailureMessage(TunnelHostErrorCode.RecoveryFailed), ex);
        }
    }

    private ISocketProtector? ResolveSocketProtector(ITunnelPlatform platform, TunnelPlatformSnapshot snapshot, TunnelPlatformRequest request)
    {
        if (_options.SocketProtector is not null)
            return _options.SocketProtector;
        if (!_options.EnablePlatformSocketProtection)
            return null;
        return platform.CreateSocketProtector(snapshot, request);
    }

    private static bool RequiresSocketProtection(TunnelHostOptions options)
    {
        if (options.Router is not null)
            return false;
        if (options.RoutingMode == RoutingMode.Direct)
            return true;
        RuleEngine? engine = options.RuleEngine;
        if (engine is null && options.RuleText is not null)
            engine = TunnelHostValidation.CompileRules(options.RuleText);
        return engine is not null
            && engine.Rules.Any(static rule => rule.Action.Kind == RuleActionKind.Direct);
    }

    private bool HasSessionResourcesLocked()
    {
        lock (_sync)
            return _sessionPlatform is not null || _sessionSnapshot is not null || _sessionDevice is not null || _sessionPlane is not null || _sessionDns is not null || _sessionL3Connection is not null;
    }

    private bool ShouldHoldJournalLockLocked()
    {
        lock (_sync)
        {
            if (_state is TunnelHostState.Starting or TunnelHostState.Running or TunnelHostState.Stopping)
                return true;
            if (_pendingRestore || _sessionPlatform is not null || _sessionSnapshot is not null || _sessionDevice is not null || _sessionPlane is not null || _sessionDns is not null || _sessionL3Connection is not null)
                return true;
        }
        return SafeJournalExists();
    }

    private void ReleaseJournalLockIfIdleLocked()
    {
        if (ShouldHoldJournalLockLocked())
            return;
        ReleaseJournalLockLocked();
    }

    private void ReleaseJournalLockLocked()
    {
        TunnelJournalLock? journalLock;
        lock (_sync)
        {
            journalLock = _journalLock;
            _journalLock = null;
        }
        journalLock?.Dispose();
    }

    private bool SafeJournalExists()
    {
        try
        {
            return _journal.Exists;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private DateTimeOffset Now() => _time.GetUtcNow();

    private void AddLog(TunnelHostLogLevel level, string code, string message)
    {
        lock (_sync)
        {
            while (_logs.Count >= _options.LogCapacity)
                _logs.Dequeue();
            _logs.Enqueue(new TunnelHostLogEntry(++_nextLogSequence, Now(), level, code, message));
        }
    }

    private static string SafePlatformId(ITunnelPlatform platform)
    {
        try
        {
            return platform.Id ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static void ValidateCapturedSnapshot(
        ITunnelPlatform platform,
        TunnelPlatformSnapshot? snapshot,
        TunnelPlatformRequest request)
    {
        string platformId = SafePlatformId(platform);
        if (string.IsNullOrWhiteSpace(platformId))
            throw new TunnelPlatformException(platformId, "The platform did not provide a stable backend identifier.");
        if (snapshot is null)
            throw new TunnelPlatformException(platformId, "Platform capture returned null.");
        if (!string.Equals(snapshot.PlatformId, platformId, StringComparison.Ordinal))
            throw new TunnelPlatformException(platformId, "Captured snapshot platform identifier does not match the platform backend.");
        if (!string.Equals(snapshot.InterfaceName, request.InterfaceName, StringComparison.Ordinal))
            throw new TunnelPlatformException(platformId, "Captured snapshot interface does not match the requested interface.");
        if (snapshot.OriginalState.ValueKind != JsonValueKind.Object)
            throw new TunnelPlatformException(platformId, "Captured snapshot original state must be a JSON object.");
    }

    private static TaskCompletionSource<bool> CompletedSession()
    {
        var source = NewSessionEnded();
        source.SetResult(false);
        return source;
    }

    private static TaskCompletionSource<bool> NewSessionEnded() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static string FailureMessage(TunnelHostErrorCode code) => code switch
    {
        TunnelHostErrorCode.InvalidOptions => "Tunnel host options are invalid.",
        TunnelHostErrorCode.InvalidRules => "The routing rules are invalid.",
        TunnelHostErrorCode.UnsupportedPlatform => "This operating system has no supported desktop TUN ownership backend.",
        TunnelHostErrorCode.JournalLocked => "Another live tunnel host owns the recovery journal.",
        TunnelHostErrorCode.JournalCorrupt => "The tunnel recovery journal is corrupt and requires inspection.",
        TunnelHostErrorCode.JournalUnavailable => "The tunnel recovery journal is unavailable.",
        TunnelHostErrorCode.DeviceOpenFailed => "The TUN device could not be opened.",
        TunnelHostErrorCode.PlatformCaptureFailed => "The prior OS interface, route and DNS state could not be captured.",
        TunnelHostErrorCode.JournalWriteFailed => "The recovery journal could not be written before making OS changes.",
        TunnelHostErrorCode.PlatformApplyFailed => "The OS interface, route and DNS changes could not be applied.",
        TunnelHostErrorCode.DataPlaneStartFailed => "The TUN data plane could not be started.",
        TunnelHostErrorCode.RollbackFailed => "Startup failed and OS state rollback did not complete; the recovery journal was retained.",
        TunnelHostErrorCode.RestoreFailed => "OS state restoration did not complete; the recovery journal was retained for retry or RecoverAsync.",
        TunnelHostErrorCode.RecoveryFailed => "OS state could not be restored from the recovery journal.",
        TunnelHostErrorCode.DataPlaneExited => "The TUN data plane exited unexpectedly.",
        TunnelHostErrorCode.SocketProtectionUnavailable => "DIRECT traffic needs an active socket protector, but the platform could not construct one from the captured upstream state.",
        TunnelHostErrorCode.DnsTransportInitFailed => "The host-owned DNS transport stack or resolver could not be initialized.",
        TunnelHostErrorCode.L3VpnNegotiationFailed => "The Layer 3 VPN session could not be negotiated before OS tunnel state was applied.",
        _ => "The tunnel host operation failed.",
    };

    private async ValueTask<L3VpnClientConnection?> ConnectL3VpnAsync(CancellationToken cancellationToken)
    {
        L3VpnIpv6Mode mode = _options.L3VpnIpv6Mode;
        var client = new L3VpnClientOptions
        {
            IPv4Address = _options.TunnelAddress,
            IPv6Address = mode == L3VpnIpv6Mode.Disabled ? null : _options.L3VpnIpv6Address,
            Ipv6Mode = mode,
            Mtu = _options.Mtu,
        };
        var tunnel = new L3VpnTunnelOptions { Client = client };
        if (_options.L3VpnTransportFactory is not null)
        {
            L3VpnDatagramSessionTransport? transport = await _options.L3VpnTransportFactory(cancellationToken).ConfigureAwait(false);
            if (transport is null)
                return null;
            return await L3VpnClientConnection.ConnectAsync(
                _ => ValueTask.FromResult(transport), tunnel, cancellationToken).ConfigureAwait(false);
        }
        if (_options.AllowLegacyL3VpnStream && _options.RelayClientFactory is not null)
            return await L3VpnClientConnection.ConnectAsync(_options.RelayClientFactory, tunnel, cancellationToken).ConfigureAwait(false);
        throw new InvalidOperationException("No Layer 3 transport is configured. Supply L3VpnTransportFactory, or enable AllowLegacyL3VpnStream with RelayClientFactory for the legacy reliable-stream binding.");
    }

    private TunnelPlatformRequest BuildFallbackPlatformRequest()
    {
        IPAddress[] dns = _request.DnsServers.Where(static a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
        IPAddress[] bypass = _options.RelayBypassAddresses
            .Where(static a => a.AddressFamily == AddressFamily.InterNetwork)
            .ToArray();
        TunnelPlatformRequest request = _request with
        {
            EnableIpv6 = true,
            BlockIpv6 = true,
            Ipv6TunnelAddress = _options.L3VpnIpv6Address,
            Ipv6PrefixLength = _options.L3VpnIpv6PrefixLength,
            DnsServers = dns,
            BypassAddresses = bypass,
        };
        TunnelHostValidation.ValidatePlatformRequest(request);
        return request;
    }

    private TunnelPlatformRequest BuildL3PlatformRequest(L3VpnClientConnection connection)
    {
        bool ipv6 = connection.Ipv6Negotiated;
        bool block = connection.Ipv6Denied;
        IPAddress[] dns = ipv6 && connection.DnsServerIPv6 is not null
            ? new[] { connection.DnsServerIPv4, connection.DnsServerIPv6 }
            : new[] { connection.DnsServerIPv4 };
        IPAddress[] bypass = _options.RelayBypassAddresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork || ipv6)
            .ToArray();
        TunnelPlatformRequest request = _request with
        {
            Mtu = connection.NegotiatedMtu,
            EnableIpv6 = ipv6 || block,
            BlockIpv6 = block,
            Ipv6TunnelAddress = ipv6 ? connection.IPv6Address : block ? _options.L3VpnIpv6Address : null,
            Ipv6PrefixLength = ipv6 || block ? _options.L3VpnIpv6PrefixLength : 0,
            DnsServers = dns,
            BypassAddresses = bypass,
        };
        TunnelHostValidation.ValidatePlatformRequest(request);
        return request;
    }
}
