namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Serialized coordinator for applying and restoring the OS manual system proxy with a durable restore
/// ledger. Every public operation takes <see cref="_gate"/> (a <see cref="SemaphoreSlim"/>) so a UI and a
/// background caller cannot interleave OS changes. Calls into the backend run on the thread pool.
/// </summary>
public sealed class SystemProxyManager : IDisposable
{
    private readonly ISystemProxyBackend _backend;
    private readonly SystemProxyLedgerStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SystemProxySnapshot _current;
    private volatile bool _disposed;

    /// <summary>
    /// Creates a manager for the current platform. The backend is selected (and, for gsettings/networksetup,
    /// probed) once here; an unsupported environment yields a manager whose <see cref="Current"/> snapshot is
    /// <see cref="SystemProxyState.Unsupported"/> rather than throwing. The restore ledger lives in
    /// <paramref name="appDataDirectory"/> when supplied, otherwise in the default app-data directory
    /// (<c>TsubasaSharp</c> under local application data). The ledger is not read by the constructor.
    /// </summary>
    public SystemProxyManager(string? appDataDirectory = null)
        : this(SystemProxyBackendFactory.CreateDefault(), new SystemProxyLedgerStore(appDataDirectory))
    {
    }

    /// <summary>Creates a manager over an explicit backend and ledger store (used by tests and hosts with custom wiring).</summary>
    public SystemProxyManager(ISystemProxyBackend backend, SystemProxyLedgerStore ledgerStore)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(ledgerStore);
        _backend = backend;
        _store = ledgerStore;
        _current = CreateInitialSnapshot(backend);
    }

    /// <summary>Last known snapshot. Updated after every successful operation and with LastError after a failed one.</summary>
    public SystemProxySnapshot Current => Volatile.Read(ref _current);

    /// <summary>True when the selected backend can manage the system proxy in this environment.</summary>
    public bool IsSupported => _backend.IsSupported;

    /// <summary>Stable name of the backend selected for this manager.</summary>
    public string BackendName => _backend.Name;

    /// <summary>Roles the selected backend actually programs for a local engine endpoint.</summary>
    public SystemProxyRole SupportedRoles => Current.SupportedRoles;

    /// <summary>The restore ledger store used by this manager.</summary>
    public SystemProxyLedgerStore LedgerStore => _store;

    /// <summary>
    /// Applies the manual system proxy for <paramref name="endpoint"/>.
    /// A leftover ledger from an earlier apply is resolved first: if the OS still equals what this app
    /// applied, the original settings are restored; otherwise the OS is left alone and the ledger is removed.
    /// After that the current settings are captured, written atomically to a new ledger, and only then applied.
    /// Calling again with the same endpoint while the applied state is still intact is a no-op that returns
    /// the Enabled snapshot. Calling with a different endpoint keeps the one saved original (the previous
    /// apply is resolved first). On failure a <see cref="SystemProxyException"/> is thrown and Current.LastError
    /// is set. When the backend's Apply call fails and an immediate restore of the just-captured original
    /// succeeds, the original settings are put back and the ledger is deleted before the exception is
    /// rethrown; only when that automatic rollback (or the ledger deletion after it) fails is the ledger
    /// retained for recovery.
    /// </summary>
    public async Task<SystemProxySnapshot> EnableAsync(
        SystemProxyEndpoint endpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                if (!_backend.IsSupported)
                {
                    throw CreateUnsupportedException();
                }

                var ledger = _store.Read();
                if (ledger is not null)
                {
                    EnsureLedgerBelongsToBackend(ledger);
                    var match = await RunBackendAsync(
                            () => _backend.CompareWithLedger(ledger),
                            SystemProxyErrorCode.SettingsUnavailable,
                            "Failed to compare the current system proxy settings with the restore ledger.",
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (match == SystemProxySettingsMatch.Applied && ledger.Endpoint == endpoint)
                    {
                        SetSnapshot(CreateEnabledSnapshot(endpoint));
                        return Current;
                    }

                    if (match == SystemProxySettingsMatch.Applied)
                    {
                        await RunBackendAsync(
                                () => _backend.Restore(ledger.Original),
                                SystemProxyErrorCode.RestoreFailed,
                                "Failed to restore the original system proxy settings before applying a new endpoint.",
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // For an Original match the restore already happened before a crash; for a Modified
                    // match the user's newer settings must not be clobbered. In both cases only the stale
                    // ledger is removed here. A fresh enable below captures whatever is current then.
                    SetSnapshot(CreateDisabledSnapshot());
                    DeleteLedgerAfterRestore();
                }

                var original = await RunBackendAsync(
                        () => _backend.CaptureOriginal(),
                        SystemProxyErrorCode.SettingsUnavailable,
                        "Failed to capture the original system proxy settings.",
                        cancellationToken)
                    .ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                var newLedger = new SystemProxyLedger
                {
                    BackendName = _backend.Name,
                    Endpoint = endpoint,
                    Original = original,
                    AppliedAtUtc = DateTimeOffset.UtcNow,
                };
                _store.Write(newLedger);

                try
                {
                    await RunBackendAsync(
                            () => _backend.Apply(endpoint),
                            SystemProxyErrorCode.ApplyFailed,
                            "Failed to apply the system proxy settings.",
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (SystemProxyException applyFailure)
                {
                    // Applying may have written only part of the settings. Roll back immediately with
                    // the original values captured above instead of leaving the machine half-applied;
                    // if rollback fails the ledger stays in place for RecoverIfNeededAsync / DisableAsync.
                    try
                    {
                        _backend.Restore(original);
                    }
                    catch (Exception rollbackFailure)
                    {
                        throw new SystemProxyException(
                            SystemProxyErrorCode.ApplyFailed,
                            applyFailure.Message
                                + " Automatic rollback to the original settings also failed: "
                                + rollbackFailure.Message
                                + " The restore ledger was kept for recovery.",
                            new AggregateException(applyFailure, rollbackFailure));
                    }

                    SetSnapshot(CreateDisabledSnapshot());
                    try
                    {
                        _store.Delete();
                    }
                    catch (SystemProxyException deleteFailure)
                    {
                        throw new SystemProxyException(
                            SystemProxyErrorCode.ApplyFailed,
                            applyFailure.Message
                                + " The original settings were restored, but the restore ledger could not be removed: "
                                + deleteFailure.Message,
                            new AggregateException(applyFailure, deleteFailure));
                    }

                    throw;
                }

                SetSnapshot(CreateEnabledSnapshot(endpoint));
                return Current;
            }
            catch (SystemProxyException ex)
            {
                RecordError(ex);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Restores the captured original settings unconditionally and deletes the ledger. This is the explicit
    /// user "turn off" operation, so it does not compare the current OS settings with the applied state.
    /// Throws <see cref="SystemProxyErrorCode.NotApplied"/> when no ledger exists. Throws
    /// <see cref="SystemProxyErrorCode.Unsupported"/> when no backend is available (an existing ledger is
    /// left untouched). A restore failure keeps the ledger for a retry; a ledger-deletion failure after a
    /// successful restore is reported as RestoreFailed. On failure Current.LastError is set.
    /// </summary>
    public async Task<SystemProxySnapshot> DisableAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                if (!_backend.IsSupported)
                {
                    throw CreateUnsupportedException();
                }

                var ledger = _store.Read();
                if (ledger is null)
                {
                    throw new SystemProxyException(
                        SystemProxyErrorCode.NotApplied,
                        "No system proxy restore ledger exists; the system proxy was not applied by this app.");
                }

                EnsureLedgerBelongsToBackend(ledger);
                await RunBackendAsync(
                        () => _backend.Restore(ledger.Original),
                        SystemProxyErrorCode.RestoreFailed,
                        "Failed to restore the original system proxy settings.",
                        cancellationToken)
                    .ConfigureAwait(false);

                SetSnapshot(CreateDisabledSnapshot());
                DeleteLedgerAfterRestore();
                return Current;
            }
            catch (SystemProxyException ex)
            {
                RecordError(ex);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Startup recovery, call once before showing state after a new manager is constructed.
    /// With no ledger this returns NothingToRecover. Otherwise the current OS settings are compared with
    /// the ledger: if they equal this app's applied state, the captured original is restored and the ledger
    /// deleted (Restored); if they already equal the original, only the ledger is deleted (AlreadyRestored);
    /// if the user changed them since the apply, they are left untouched, the ledger is deleted, and
    /// SkippedUserModified is returned. A ledger that is corrupt or belongs to another backend raises
    /// LedgerCorrupt and is preserved. If the environment has no supported backend, an existing ledger
    /// raises Unsupported and is preserved; without a ledger the result is NothingToRecover with an
    /// Unsupported snapshot.
    /// </summary>
    public async Task<SystemProxyRecoveryResult> RecoverIfNeededAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                var ledger = _store.Read();
                if (ledger is null)
                {
                    SetSnapshot(_backend.IsSupported ? CreateDisabledSnapshot() : CreateInitialSnapshot(_backend));
                    return new SystemProxyRecoveryResult
                    {
                        Outcome = SystemProxyRecoveryOutcome.NothingToRecover,
                        Snapshot = Current,
                    };
                }

                if (!_backend.IsSupported)
                {
                    throw CreateUnsupportedException(
                        "A system proxy restore ledger exists, but no supported backend is available in this environment to recover it. The ledger was left untouched.");
                }

                EnsureLedgerBelongsToBackend(ledger);
                var match = await RunBackendAsync(
                        () => _backend.CompareWithLedger(ledger),
                        SystemProxyErrorCode.SettingsUnavailable,
                        "Failed to compare the current system proxy settings with the restore ledger.",
                        cancellationToken)
                    .ConfigureAwait(false);

                SystemProxyRecoveryOutcome outcome;
                switch (match)
                {
                    case SystemProxySettingsMatch.Applied:
                        await RunBackendAsync(
                                () => _backend.Restore(ledger.Original),
                                SystemProxyErrorCode.RestoreFailed,
                                "Failed to restore the original system proxy settings from the restore ledger.",
                                cancellationToken)
                            .ConfigureAwait(false);
                        SetSnapshot(CreateDisabledSnapshot());
                        DeleteLedgerAfterRestore();
                        outcome = SystemProxyRecoveryOutcome.Restored;
                        break;
                    case SystemProxySettingsMatch.Original:
                        SetSnapshot(CreateDisabledSnapshot());
                        DeleteLedgerAfterRestore();
                        outcome = SystemProxyRecoveryOutcome.AlreadyRestored;
                        break;
                    case SystemProxySettingsMatch.Modified:
                        // The user changed the OS proxy settings since this app applied them. Do not
                        // overwrite those newer choices; only forget our now-stale restore information.
                        SetSnapshot(CreateDisabledSnapshot());
                        DeleteLedgerAfterRestore();
                        outcome = SystemProxyRecoveryOutcome.SkippedUserModified;
                        break;
                    default:
                        throw new SystemProxyException(
                            SystemProxyErrorCode.LedgerCorrupt,
                            $"The restore ledger contains an unknown settings match state '{match}'.");
                }

                return new SystemProxyRecoveryResult { Outcome = outcome, Snapshot = Current };
            }
            catch (SystemProxyException ex)
            {
                RecordError(ex);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Normal-exit cleanup: waits for an in-flight operation, restores the original settings when a ledger
    /// exists (unconditionally, like <see cref="DisableAsync"/>), and deletes the ledger. Dispose does not
    /// throw: failures are recorded in <see cref="Current"/>.<see cref="SystemProxySnapshot.LastError"/> and
    /// the ledger is left for the next start's <see cref="RecoverIfNeededAsync"/>. Further operations throw
    /// <see cref="ObjectDisposedException"/>. Calling Dispose again is a no-op.
    /// </summary>
    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_backend.IsSupported)
            {
                return;
            }

            SystemProxyLedger? ledger;
            try
            {
                ledger = _store.Read();
            }
            catch (SystemProxyException ex)
            {
                RecordError(ex);
                return;
            }

            if (ledger is null)
            {
                return;
            }

            try
            {
                EnsureLedgerBelongsToBackend(ledger);
                _backend.Restore(ledger.Original);
            }
            catch (SystemProxyException ex)
            {
                RecordError(ex);
                return;
            }
            catch (Exception ex)
            {
                RecordError(new SystemProxyException(
                    SystemProxyErrorCode.RestoreFailed,
                    "Failed to restore the system proxy settings during dispose: " + ex.Message,
                    ex));
                return;
            }

            SetSnapshot(CreateDisabledSnapshot());
            try
            {
                _store.Delete();
            }
            catch (SystemProxyException ex)
            {
                RecordError(new SystemProxyException(
                    SystemProxyErrorCode.RestoreFailed,
                    "The original system proxy settings were restored during dispose, but the restore ledger could not be removed: " +
                    ex.Message,
                    ex));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<T> RunBackendAsync<T>(
        Func<T> operation,
        SystemProxyErrorCode failureCode,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await Task.Run(
                    () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return operation();
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SystemProxyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SystemProxyException(failureCode, failureMessage + " " + ex.Message, ex);
        }
    }

    private static async Task RunBackendAsync(
        Action operation,
        SystemProxyErrorCode failureCode,
        string failureMessage,
        CancellationToken cancellationToken) =>
        await RunBackendAsync(
                () =>
                {
                    operation();
                    return true;
                },
                failureCode,
                failureMessage,
                cancellationToken)
            .ConfigureAwait(false);

    private void EnsureLedgerBelongsToBackend(SystemProxyLedger ledger)
    {
        if (!string.Equals(ledger.BackendName, _backend.Name, StringComparison.Ordinal))
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.LedgerCorrupt,
                $"The restore ledger belongs to backend '{ledger.BackendName}', not '{_backend.Name}'. The ledger was left untouched.");
        }
    }

    private void DeleteLedgerAfterRestore()
    {
        try
        {
            _store.Delete();
        }
        catch (SystemProxyException ex)
        {
            throw new SystemProxyException(
                SystemProxyErrorCode.RestoreFailed,
                "The original system proxy settings are in place, but the restore ledger could not be removed: " + ex.Message,
                ex);
        }
    }

    private SystemProxyException CreateUnsupportedException(string? message = null) =>
        new(
            SystemProxyErrorCode.Unsupported,
            message ?? $"The system proxy backend '{_backend.Name}' is not supported in this environment.");

    private void RecordError(SystemProxyException exception)
    {
        _current = _current with { LastError = exception.Error };
    }

    private void SetSnapshot(SystemProxySnapshot snapshot)
    {
        _current = snapshot;
    }

    private SystemProxySnapshot CreateEnabledSnapshot(SystemProxyEndpoint endpoint) => new()
    {
        State = SystemProxyState.Enabled,
        BackendName = _backend.Name,
        SupportedRoles = _backend.SupportedRoles,
        Endpoint = endpoint,
        LastError = null,
    };

    private SystemProxySnapshot CreateDisabledSnapshot() => new()
    {
        State = SystemProxyState.Disabled,
        BackendName = _backend.Name,
        SupportedRoles = _backend.SupportedRoles,
        Endpoint = null,
        LastError = null,
    };

    private static SystemProxySnapshot CreateInitialSnapshot(ISystemProxyBackend backend)
    {
        if (backend.IsSupported)
        {
            return new SystemProxySnapshot
            {
                State = SystemProxyState.Disabled,
                BackendName = backend.Name,
                SupportedRoles = backend.SupportedRoles,
            };
        }

        var message = backend is UnsupportedSystemProxyBackend unsupported
            ? unsupported.Reason
            : "No usable system proxy backend is available in this environment.";
        return new SystemProxySnapshot
        {
            State = SystemProxyState.Unsupported,
            BackendName = backend.Name,
            SupportedRoles = SystemProxyRole.None,
            LastError = new SystemProxyError(SystemProxyErrorCode.Unsupported, message),
        };
    }
}
