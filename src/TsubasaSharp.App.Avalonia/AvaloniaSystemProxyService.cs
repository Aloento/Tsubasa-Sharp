#if !ANDROID
using TsubasaSharp.Presentation;
using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.App.Avalonia;

/// <summary>
/// Host adapter over the system proxy manager. It maps stable error categories into UI state, performs
/// the one-time startup recovery before the first status report, and never lets backend exceptions escape
/// (cancellation is rethrown so the view model can leave its state untouched).
/// </summary>
public sealed class AvaloniaSystemProxyService : ISystemProxyService, IDisposable
{
    private readonly SystemProxyManager _manager;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _recoveryAttempted;
    private bool _disposed;

    public AvaloniaSystemProxyService(SystemProxyManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
    }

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
                    SystemProxyRecoveryNotice notice = result.Outcome switch
                    {
                        SystemProxyRecoveryOutcome.Restored => SystemProxyRecoveryNotice.Restored,
                        SystemProxyRecoveryOutcome.AlreadyRestored => SystemProxyRecoveryNotice.Restored,
                        SystemProxyRecoveryOutcome.SkippedUserModified => SystemProxyRecoveryNotice.SkippedUserModified,
                        _ => SystemProxyRecoveryNotice.None,
                    };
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

            return Map(_manager.Current, SystemProxyRecoveryNotice.None);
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
