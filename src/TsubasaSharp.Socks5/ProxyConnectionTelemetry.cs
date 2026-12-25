namespace TsubasaSharp.Socks5;

/// <summary>Protocol classification of an accepted proxy flow. Unknown is used until it can be derived honestly.</summary>
public enum ProxyConnectionProtocol
{
    Unknown = 0,
    Socks5 = 1,
    HttpConnect = 2,
    HttpPlain = 3,
}

/// <summary>Lifecycle of one accepted proxy flow.</summary>
public enum ProxyConnectionState
{
    Open = 0,
    Closed = 1,
    Failed = 2,
    Rejected = 3,
}

/// <summary>
/// Immutable best-effort view of one accepted proxy flow. <see cref="ConnectedAtMs"/> is when the
/// local client connection was accepted, not when an upstream connection was established.
/// <see cref="TargetHost"/> and <see cref="TargetPort"/> are populated only after a request target
/// has actually been parsed and validated. <see cref="Error"/> is a short safe reason with no
/// payloads, headers, or credentials.
/// </summary>
public readonly record struct ProxyConnectionInfo(
    long Id,
    ProxyConnectionProtocol Protocol,
    string? TargetHost,
    int? TargetPort,
    long ConnectedAtMs,
    long? ClosedAtMs,
    long BytesUp,
    long BytesDown,
    ProxyConnectionState State,
    string? Error);

/// <summary>
/// Optional observer for per-flow proxy telemetry. Callbacks run synchronously on connection
/// threads, must be short and non-blocking, and are wrapped so an observer failure never breaks
/// proxying. Implementations that write a control stream should buffer in memory and flush from
/// a separate loop rather than performing I/O here.
/// </summary>
public interface IProxyConnectionObserver
{
    /// <summary>Receives the latest state of a flow after an open, protocol/target, byte, or terminal change.</summary>
    void OnConnectionChanged(ProxyConnectionInfo connection);
}

/// <summary>Thread-safe mutable telemetry for one accepted flow; never throws into the relay.</summary>
internal sealed class ProxyConnectionTracker
{
    private readonly object _gate = new();
    private readonly IProxyConnectionObserver? _observer;
    private ProxyConnectionInfo _info;
    private bool _terminal;

    internal ProxyConnectionTracker(IProxyConnectionObserver? observer, long id, long connectedAtMs)
    {
        _observer = observer;
        _info = new ProxyConnectionInfo(
            id,
            ProxyConnectionProtocol.Unknown,
            null,
            null,
            connectedAtMs,
            null,
            0,
            0,
            ProxyConnectionState.Open,
            null);
        Emit();
    }

    internal long Id => _info.Id;

    internal void SetProtocol(ProxyConnectionProtocol protocol)
    {
        if (protocol == ProxyConnectionProtocol.Unknown) return;
        lock (_gate)
        {
            if (_terminal || _info.Protocol == protocol) return;
            _info = _info with { Protocol = protocol };
            EmitLocked();
        }
    }

    internal void SetTarget(Socks5Target target)
    {
        lock (_gate)
        {
            if (_terminal) return;
            if (_info.TargetHost == target.Host && _info.TargetPort == target.Port) return;
            _info = _info with { TargetHost = target.Host, TargetPort = target.Port };
            EmitLocked();
        }
    }

    internal void AddBytesUp(long count)
    {
        if (count <= 0) return;
        lock (_gate)
        {
            if (_terminal) return;
            _info = _info with { BytesUp = _info.BytesUp + count };
            EmitLocked();
        }
    }

    internal void AddBytesDown(long count)
    {
        if (count <= 0) return;
        lock (_gate)
        {
            if (_terminal) return;
            _info = _info with { BytesDown = _info.BytesDown + count };
            EmitLocked();
        }
    }

    internal void Reject(string error) => Complete(ProxyConnectionState.Rejected, error);

    internal void Fail(string error) => Complete(ProxyConnectionState.Failed, error);

    internal void Close() => Complete(ProxyConnectionState.Closed, null);

    private void Complete(ProxyConnectionState state, string? error)
    {
        lock (_gate)
        {
            if (_terminal) return;
            _terminal = true;
            _info = _info with
            {
                State = state,
                ClosedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Error = error,
            };
            EmitLocked();
        }
    }

    private void Emit()
    {
        lock (_gate)
        {
            EmitLocked();
        }
    }

    private void EmitLocked()
    {
        if (_observer is null) return;
        try
        {
            _observer.OnConnectionChanged(_info);
        }
        catch
        {
            // Telemetry is best-effort and must never take down a proxy flow.
        }
    }
}
