#if !ANDROID && !IOS
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation;
using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.App.Avalonia;

/// <summary>
/// Host adapter over the system proxy manager. It maps stable error categories into UI state, performs
/// the one-time startup recovery before the first status report, and never lets backend exceptions escape
/// (cancellation is rethrown so the view model can leave its state untouched).
/// </summary>
public sealed class AvaloniaSystemProxyService : ISystemProxyService, ISystemProxyCapture, IDisposable
{
    private readonly SystemProxyManager _manager;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _recoveryAttempted;
    private SystemProxyRecoveryNotice _pendingRecoveryNotice = SystemProxyRecoveryNotice.None;
    private bool _disposed;

    public AvaloniaSystemProxyService(SystemProxyManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
    }

    // The local engine listener is a mixed proxy: it accepts HTTP proxy requests (including CONNECT)
    // and SOCKS5 CONNECT on the same loopback endpoint. Report only the roles the selected OS backend
    // actually programs: macOS and GNOME program HTTP, HTTPS and SOCKS5, while Windows WinINet can only
    // use the HTTP proxy for HTTP/HTTPS (no SOCKS5). Never claim a role the backend did not write.
    public bool IsSupported => _manager.Current.Supported;

    public SystemProxyEndpointRole SupportedRoles
    {
        get
        {
            if (!IsSupported)
                return SystemProxyEndpointRole.None;
            SystemProxyRole roles = _manager.Current.SupportedRoles;
            SystemProxyEndpointRole result = SystemProxyEndpointRole.None;
            if ((roles & SystemProxyRole.Http) != 0)
                result |= SystemProxyEndpointRole.Http;
            if ((roles & SystemProxyRole.Https) != 0)
                result |= SystemProxyEndpointRole.Https;
            if ((roles & SystemProxyRole.Socks) != 0)
                result |= SystemProxyEndpointRole.Socks;
            return result;
        }
    }

    /// <summary>Applies this app's system proxy with a ledger written before the OS is modified.</summary>
    public async Task<SystemProxyCaptureResult> ApplyAsync(string host, int port, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, "The system proxy service is disposed.");
            try
            {
                SystemProxySnapshot snapshot = await _manager.EnableAsync(new SystemProxyEndpoint(host, port), ct).ConfigureAwait(false);
                _recoveryAttempted = true;
                if (snapshot.LastError is { } error)
                    return SystemProxyCaptureResult.Fail(MapFailure(error.Code), error.Message);
                if (!snapshot.Supported)
                    return SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unsupported, "System proxy capture is not supported on this platform.");
                return SystemProxyCaptureResult.Success;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SystemProxyException ex)
            {
                return SystemProxyCaptureResult.Fail(MapFailure(ex.Code), ex.Message);
            }
            catch (Exception ex)
            {
                return SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Restores the captured original settings. A missing ledger is treated as already restored.</summary>
    public async Task<SystemProxyCaptureResult> RestoreAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, "The system proxy service is disposed.");
            try
            {
                SystemProxySnapshot snapshot = await _manager.DisableAsync(ct).ConfigureAwait(false);
                _recoveryAttempted = true;
                if (snapshot.LastError is { } error)
                    return SystemProxyCaptureResult.Fail(MapFailure(error.Code), error.Message);
                return SystemProxyCaptureResult.Success;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SystemProxyException ex) when (ex.Code == SystemProxyErrorCode.NotApplied)
            {
                _recoveryAttempted = true;
                return SystemProxyCaptureResult.Success;
            }
            catch (SystemProxyException ex)
            {
                return SystemProxyCaptureResult.Fail(MapFailure(ex.Code), ex.Message);
            }
            catch (Exception ex)
            {
                return SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Recovers a ledger left by a previous run; the recovery notice is shown by the next status read.</summary>
    public async Task<SystemProxyCaptureResult> RecoverAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, "The system proxy service is disposed.");
            if (_recoveryAttempted)
                return SystemProxyCaptureResult.Success;
            try
            {
                SystemProxyRecoveryResult result = await _manager.RecoverIfNeededAsync(ct).ConfigureAwait(false);
                _recoveryAttempted = true;
                _pendingRecoveryNotice = ToNotice(result.Outcome);
                return SystemProxyCaptureResult.Success;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SystemProxyException ex)
            {
                return SystemProxyCaptureResult.Fail(MapFailure(ex.Code), ex.Message);
            }
            catch (Exception ex)
            {
                return SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static SystemProxyRecoveryNotice ToNotice(SystemProxyRecoveryOutcome outcome) => outcome switch
    {
        SystemProxyRecoveryOutcome.Restored => SystemProxyRecoveryNotice.Restored,
        SystemProxyRecoveryOutcome.AlreadyRestored => SystemProxyRecoveryNotice.Restored,
        SystemProxyRecoveryOutcome.SkippedUserModified => SystemProxyRecoveryNotice.SkippedUserModified,
        _ => SystemProxyRecoveryNotice.None,
    };

    private static SystemProxyCaptureFailure MapFailure(SystemProxyErrorCode code) => code switch
    {
        SystemProxyErrorCode.Unsupported => SystemProxyCaptureFailure.Unsupported,
        SystemProxyErrorCode.NotApplied => SystemProxyCaptureFailure.NotApplied,
        SystemProxyErrorCode.SettingsUnavailable => SystemProxyCaptureFailure.SettingsUnavailable,
        SystemProxyErrorCode.LedgerCorrupt => SystemProxyCaptureFailure.LedgerCorrupt,
        SystemProxyErrorCode.LedgerUnavailable => SystemProxyCaptureFailure.LedgerUnavailable,
        SystemProxyErrorCode.ApplyFailed => SystemProxyCaptureFailure.ApplyFailed,
        SystemProxyErrorCode.RestoreFailed => SystemProxyCaptureFailure.RestoreFailed,
        _ => SystemProxyCaptureFailure.Unknown,
    };

    public async Task<SystemProxyStateView> GetStatusAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_recoveryAttempted)
            {
                try
                {
                    SystemProxyRecoveryResult result = await _manager.RecoverIfNeededAsync(ct).ConfigureAwait(false);
                    _recoveryAttempted = true;
                    _pendingRecoveryNotice = ToNotice(result.Outcome);
                    SystemProxyRecoveryNotice notice = _pendingRecoveryNotice;
                    _pendingRecoveryNotice = SystemProxyRecoveryNotice.None;
                    return Map(result.Snapshot, notice);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (SystemProxyException ex)
                {
                    return MapError(ex, _manager.Current.BackendName);
                }
                catch (Exception ex)
                {
                    return new SystemProxyStateView
                    {
                        Status = SystemProxyStatus.Error,
                        Failure = SystemProxyFailure.Unknown,
                        Detail = ex.Message,
                        BackendName = _manager.Current.BackendName,
                    };
                }
            }

            SystemProxyRecoveryNotice pending = _pendingRecoveryNotice;
            _pendingRecoveryNotice = SystemProxyRecoveryNotice.None;
            return Map(_manager.Current, pending);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SystemProxyStateView> EnableAsync(string host, int port, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                SystemProxySnapshot snapshot = await _manager.EnableAsync(new SystemProxyEndpoint(host, port), ct).ConfigureAwait(false);
                _recoveryAttempted = true;
                return Map(snapshot, SystemProxyRecoveryNotice.None);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SystemProxyException ex)
            {
                return MapError(ex, _manager.Current.BackendName);
            }
            catch (Exception ex)
            {
                return Unknown(ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SystemProxyStateView> DisableAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                SystemProxySnapshot snapshot = await _manager.DisableAsync(ct).ConfigureAwait(false);
                _recoveryAttempted = true;
                return Map(snapshot, SystemProxyRecoveryNotice.None);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SystemProxyException ex)
            {
                return MapError(ex, _manager.Current.BackendName);
            }
            catch (Exception ex)
            {
                return Unknown(ex.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private SystemProxyStateView Unknown(string detail) => new()
    {
        Status = SystemProxyStatus.Error,
        Failure = SystemProxyFailure.Unknown,
        Detail = detail,
        BackendName = _manager.Current.BackendName,
    };

    private static SystemProxyStateView Map(SystemProxySnapshot snapshot, SystemProxyRecoveryNotice notice) => new()
    {
        Status = snapshot.State switch
        {
            SystemProxyState.Enabled => SystemProxyStatus.Enabled,
            SystemProxyState.Disabled => SystemProxyStatus.Disabled,
            _ => SystemProxyStatus.Unsupported,
        },
        Failure = snapshot.State == SystemProxyState.Unsupported ? SystemProxyFailure.Unsupported : SystemProxyFailure.None,
        BackendName = snapshot.BackendName,
        Host = snapshot.Host,
        Port = snapshot.Port,
        Recovery = notice,
    };

    private static SystemProxyStateView MapError(SystemProxyException ex, string backendName)
    {
        SystemProxyFailure failure = ex.Code switch
        {
            SystemProxyErrorCode.Unsupported => SystemProxyFailure.Unsupported,
            SystemProxyErrorCode.NotApplied => SystemProxyFailure.NotApplied,
            SystemProxyErrorCode.SettingsUnavailable => SystemProxyFailure.SettingsUnavailable,
            SystemProxyErrorCode.LedgerCorrupt => SystemProxyFailure.LedgerCorrupt,
            SystemProxyErrorCode.LedgerUnavailable => SystemProxyFailure.LedgerUnavailable,
            SystemProxyErrorCode.ApplyFailed => SystemProxyFailure.ApplyFailed,
            SystemProxyErrorCode.RestoreFailed => SystemProxyFailure.RestoreFailed,
            _ => SystemProxyFailure.Unknown,
        };
        return new SystemProxyStateView
        {
            Status = failure == SystemProxyFailure.Unsupported ? SystemProxyStatus.Unsupported : SystemProxyStatus.Error,
            Failure = failure,
            Detail = ex.Message,
            BackendName = backendName,
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _manager.Dispose();
        _gate.Dispose();
    }
}
#endif
