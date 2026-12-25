using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace TsubasaSharp.Socks5;

/// <summary>
/// Adapts a connected TCP socket or <see cref="TcpClient"/> to <see cref="ISocks5Connection"/>.
/// The wrapper owns and disposes the client/socket. Writes are serialized by the caller (one writer per connection).
/// </summary>
public sealed class TcpSocks5Connection : ISocks5Connection
{
    private readonly Socket _socket;
    private readonly TcpClient? _tcpClient;
    private int _writeClosed;
    private int _disposed;

    /// <summary>Wraps an existing connected TCP client. Disposal of this connection disposes the client.</summary>
    public TcpSocks5Connection(TcpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _tcpClient = client;
        _socket = client.Client;
    }

    /// <summary>Wraps an existing connected stream socket. Disposal of this connection disposes the socket.</summary>
    public TcpSocks5Connection(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (socket.SocketType != SocketType.Stream)
        {
            throw new ArgumentException("A stream socket is required.", nameof(socket));
        }

        _socket = socket;
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        => _socket.ReceiveAsync(buffer, SocketFlags.None, ct);

    /// <inheritdoc />
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        while (!buffer.IsEmpty)
        {
            int sent = await _socket.SendAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
            if (sent <= 0)
            {
                throw new IOException("The TCP connection closed before the buffer was fully written.");
            }

            buffer = buffer[sent..];
        }
    }

    /// <inheritdoc />
    public ValueTask CompleteWritesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _writeClosed, 1) == 0)
        {
            try
            {
                _socket.Shutdown(SocketShutdown.Send);
            }
            catch (SocketException)
            {
                // The write side is already closed or the peer reset the connection; either way it is complete.
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (_tcpClient is not null)
            {
                _tcpClient.Dispose();
            }
            else
            {
                _socket.Dispose();
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Convenience connector that opens a real TCP connection for <paramref name="target"/>.
    /// Domain names are resolved here, at the connector, using the host's normal DNS path. Resolved
    /// addresses are connected with Happy Eyeballs sequencing (IPv4 first, then IPv6, staggered by
    /// <see cref="DefaultAttemptDelayMilliseconds"/>): a broken IPv6 path must not black-hole an
    /// otherwise reachable IPv4 target. The returned instance implements <see cref="ISocks5Connection"/>
    /// and can be passed directly as a <see cref="Socks5Connector"/>.
    /// </summary>
    public static async ValueTask<ISocks5Connection> ConnectAsync(Socks5Target target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(target), "The target port must be between 1 and 65535.");
        }

        if (target.AddressType == 3)
        {
            if (string.IsNullOrEmpty(target.Host) || target.Host.Contains('\0'))
            {
                throw new ArgumentException("A domain target must be a non-empty string without NUL characters.", nameof(target));
            }

            IPAddress[] addresses = await Dns.GetHostAddressesAsync(target.Host, ct).ConfigureAwait(false);
            return await ConnectAddressesAsync(addresses, target.Port, ct).ConfigureAwait(false);
        }

        var client = new TcpClient { NoDelay = true };
        try
        {
            switch (target.AddressType)
            {
                case 1:
                    RequireAddress(target.Host, AddressFamily.InterNetwork, nameof(target));
                    await client.ConnectAsync(IPAddress.Parse(target.Host), target.Port, ct).ConfigureAwait(false);
                    break;
                case 4:
                    RequireAddress(target.Host, AddressFamily.InterNetworkV6, nameof(target));
                    await client.ConnectAsync(IPAddress.Parse(target.Host), target.Port, ct).ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(target), "AddressType must be 1 (IPv4), 3 (domain), or 4 (IPv6).");
            }

            return new TcpSocks5Connection(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal const int DefaultAttemptDelayMilliseconds = 250;

    /// <summary>
    /// Connects the first successful address using a Happy Eyeballs-style stagger. IPv4 addresses win
    /// ties so environments with an unusable IPv6 route remain usable; IPv6 is still attempted when
    /// no IPv4 address exists or IPv4 fails. The first connected socket is returned and every losing
    /// attempt is cancelled and disposed, including a late success racing the cancellation.
    /// </summary>
    internal static async ValueTask<TcpSocks5Connection> ConnectAddressesAsync(
        IReadOnlyList<IPAddress> addresses,
        int port,
        CancellationToken ct = default,
        TimeSpan? attemptDelay = null,
        Func<IPAddress, int, CancellationToken, Task<Socket>>? connect = null)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "The target port must be between 1 and 65535.");
        TimeSpan delay = attemptDelay ?? TimeSpan.FromMilliseconds(DefaultAttemptDelayMilliseconds);
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(attemptDelay), "The attempt delay cannot be negative.");

        IPAddress[] ordered = addresses
            .Where(static address => address.AddressFamily == AddressFamily.InterNetwork)
            .Concat(addresses.Where(static address => address.AddressFamily == AddressFamily.InterNetworkV6))
            .ToArray();
        if (ordered.Length == 0 || ordered.Any(static address => address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)))
            throw new SocketException((int)SocketError.HostNotFound);

        ct.ThrowIfCancellationRequested();
        connect ??= DefaultConnectAsync;
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempts = new List<Task<Socket>>();
        int next = 0;
        Exception? lastError = null;
        Socket? winner = null;
        try
        {
            while (next < ordered.Length || attempts.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (next < ordered.Length)
                {
                    if (attempts.Count == 0)
                    {
                        attempts.Add(connect(ordered[next++], port, attemptCts.Token));
                        continue;
                    }

                    Task stagger = Task.Delay(delay, attemptCts.Token);
                    Task first = await Task.WhenAny(attempts.Cast<Task>().Append(stagger)).ConfigureAwait(false);
                    if (ReferenceEquals(first, stagger))
                    {
                        // The stagger timer fired first: start the next address while earlier attempts stay pending.
                        attempts.Add(connect(ordered[next++], port, attemptCts.Token));
                        continue;
                    }
                }
                else
                {
                    await Task.WhenAny(attempts).ConfigureAwait(false);
                }

                for (int i = attempts.Count - 1; i >= 0; i--)
                {
                    Task<Socket> attempt = attempts[i];
                    if (!attempt.IsCompleted) continue;
                    attempts.RemoveAt(i);
                    if (attempt.IsCompletedSuccessfully)
                    {
                        winner = attempt.Result;
                        goto Finished;
                    }

                    try { await attempt.ConfigureAwait(false); }
                    catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) { lastError = ex; }
                }
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            // Stop the other attempts and dispose both completed losers and any late winners.
            attemptCts.Cancel();
            foreach (Task<Socket> attempt in attempts)
            {
                if (attempt.IsCompletedSuccessfully)
                {
                    attempt.Result.Dispose();
                }
                else
                {
                    _ = attempt.ContinueWith(
                        static completed =>
                        {
                            if (completed.IsCompletedSuccessfully) completed.Result.Dispose();
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }

    Finished:
        if (winner is null)
        {
            if (lastError is not null) ExceptionDispatchInfo.Capture(lastError).Throw();
            throw new SocketException((int)SocketError.HostNotFound);
        }
        return new TcpSocks5Connection(winner);
    }

    private static async Task<Socket> DefaultConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static void RequireAddress(string host, AddressFamily family, string parameterName)
    {
        if (!IPAddress.TryParse(host, out IPAddress? address) || address.AddressFamily != family)
        {
            throw new ArgumentException("The target Host does not match the declared IP address family.", parameterName);
        }
    }
}
