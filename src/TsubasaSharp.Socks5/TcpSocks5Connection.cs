using System.Net;
using System.Net.Sockets;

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
    /// Domain names are resolved here, at the connector, using the host's normal DNS path and dual-stack TCP connect.
    /// The returned instance implements <see cref="ISocks5Connection"/> and can be passed directly as a <see cref="Socks5Connector"/>.
    /// </summary>
    public static async ValueTask<ISocks5Connection> ConnectAsync(Socks5Target target, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(target), "The target port must be between 1 and 65535.");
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
                case 3:
                    if (string.IsNullOrEmpty(target.Host) || target.Host.Contains('\0'))
                    {
                        throw new ArgumentException("A domain target must be a non-empty string without NUL characters.", nameof(target));
                    }

                    await client.ConnectAsync(target.Host, target.Port, ct).ConfigureAwait(false);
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

    private static void RequireAddress(string host, AddressFamily family, string parameterName)
    {
        if (!IPAddress.TryParse(host, out IPAddress? address) || address.AddressFamily != family)
        {
            throw new ArgumentException("The target Host does not match the declared IP address family.", parameterName);
        }
    }
}
