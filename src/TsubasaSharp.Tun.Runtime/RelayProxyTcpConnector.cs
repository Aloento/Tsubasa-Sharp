using System.Net;
using TsubasaSharp.Client.Relay;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>Opens a TCP stream toward a target host through a proxy path. Never dials directly.</summary>
/// <remarks>
/// <paramref name="host"/> is the original domain when fake-IP reverse lookup restored one, otherwise
/// the literal destination IP text. Implementations must transmit it to the proxy and must not resolve
/// it locally. The runtime never substitutes a direct connection when this call fails or no connector
/// is configured. Ownership of a returned stream passes to the TCP terminator.
/// </remarks>
public interface IProxyTcpConnector
{
    ValueTask<Stream> OpenTcpAsync(string host, int port, CancellationToken cancellationToken = default);
}

/// <summary>A live, authenticated proxy TCP session that can open multiple streams.</summary>
public interface IRelayTcpSession : IAsyncDisposable
{
    bool IsAlive { get; }
    ValueTask<Stream> OpenTcpAsync(string host, int port, CancellationToken cancellationToken = default);
}

/// <summary>Adapts a <see cref="RelayStreamClient"/> (authenticated UDP relay, TCP streams only) to <see cref="IRelayTcpSession"/>.</summary>
public sealed class RelayStreamClientSession : IRelayTcpSession
{
    private readonly RelayStreamClient _client;

    public RelayStreamClientSession(RelayStreamClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    public RelayStreamClient Client => _client;

    public bool IsAlive => _client.IsAlive;

    public async ValueTask<Stream> OpenTcpAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        return await _client.OpenStreamAsync(host, port, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}

/// <summary>
/// PROXY TCP connector backed by an authenticated relay session. The session is created lazily on the
/// first proxy flow and reused for later flows. If the session factory fails, the failure propagates;
/// there is no attempt to use a direct connector. Once an existing session is no longer alive every
/// subsequent flow fails closed without reconnecting or falling back; create a new data plane to
/// recover. Disposal is idempotent and also disposes a session whose creation raced with disposal.
/// </summary>
public sealed class RelayProxyTcpConnector : IProxyTcpConnector, IAsyncDisposable
{
    private readonly Func<CancellationToken, ValueTask<IRelayTcpSession>> _sessionFactory;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _gate = new();
    private IRelayTcpSession? _session;
    private int _disposed;
    private Task? _disposeTask;

    public RelayProxyTcpConnector(IRelayTcpSession session)
        : this(CreateFixedFactory(session))
    {
    }

    public RelayProxyTcpConnector(Func<CancellationToken, ValueTask<IRelayTcpSession>> sessionFactory)
    {
        ArgumentNullException.ThrowIfNull(sessionFactory);
        _sessionFactory = sessionFactory;
    }

    private static Func<CancellationToken, ValueTask<IRelayTcpSession>> CreateFixedFactory(IRelayTcpSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return _ => ValueTask.FromResult(session);
    }

    /// <summary>Builds a connector whose session is an authenticated <see cref="RelayStreamClient"/> from the supplied factory.</summary>
    public static RelayProxyTcpConnector FromRelayClient(Func<CancellationToken, ValueTask<RelayStreamClient>> clientFactory)
    {
        ArgumentNullException.ThrowIfNull(clientFactory);
        return new RelayProxyTcpConnector(async cancellationToken =>
        {
            RelayStreamClient client = await clientFactory(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The relay client factory returned no client.");
            return new RelayStreamClientSession(client);
        });
    }

    public async ValueTask<Stream> OpenTcpAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("A target host is required.", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "The target port must be 1..65535.");

        IRelayTcpSession session = await GetSessionAsync(cancellationToken).ConfigureAwait(false);
        return await session.OpenTcpAsync(host, port, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IRelayTcpSession> GetSessionAsync(CancellationToken cancellationToken)
    {
        IRelayTcpSession? existing = Volatile.Read(ref _session);
        if (existing is not null && existing.IsAlive)
            return existing;

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            existing = Volatile.Read(ref _session);
            if (existing is not null)
            {
                if (existing.IsAlive)
                    return existing;
                throw new InvalidOperationException("The relay TCP session is no longer alive.");
            }

            IRelayTcpSession created = await _sessionFactory(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The relay session factory returned no session.");
            bool discard;
            lock (_gate)
            {
                discard = _disposed != 0 || _session is not null;
                if (!discard)
                    _session = created;
            }
            if (discard)
            {
                await DisposeSessionQuietlyAsync(created).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                throw new InvalidOperationException("A relay TCP session already exists.");
            }
            return created;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>Disposes the relay session (and any session created concurrently). Idempotent.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is not null)
                return new ValueTask(_disposeTask);
            _disposed = 1;
            IRelayTcpSession? session = _session;
            _session = null;
            _disposeTask = DisposeSessionQuietlyAsync(session).AsTask();
            return new ValueTask(_disposeTask);
        }
    }

    private static async ValueTask DisposeSessionQuietlyAsync(IRelayTcpSession? session)
    {
        if (session is null)
            return;
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }
}
