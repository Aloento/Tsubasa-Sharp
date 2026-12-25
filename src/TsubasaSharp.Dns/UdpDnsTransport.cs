using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Dns;

/// <summary>A received datagram (length plus authenticated-ish source endpoint).</summary>
public readonly record struct DnsDatagram(int Length, IPEndPoint RemoteEndPoint);

/// <summary>Injection seam for the UDP transport. A real implementation wraps a datagram socket; tests use an in-memory fake.</summary>
public interface IDnsDatagramSocket : IDisposable
{
    ValueTask<int> SendToAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remoteEndPoint, CancellationToken cancellationToken);

    /// <summary>Receives one datagram into <paramref name="buffer"/>; <see cref="DnsDatagram.Length"/> is the number of bytes received.</summary>
    ValueTask<DnsDatagram> ReceiveFromAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}

/// <summary>Real UDP socket wrapper used when no socket factory is injected.</summary>
public sealed class SocketDnsDatagramSocket : IDnsDatagramSocket
{
    private readonly Socket _socket;
    private readonly IPEndPoint _receiveTemplate;

    public SocketDnsDatagramSocket(AddressFamily family)
    {
        if (family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("Only IPv4 and IPv6 datagram sockets are supported.", nameof(family));
        _socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        _receiveTemplate = new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
    }

    public ValueTask<int> SendToAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remoteEndPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        return _socket.SendToAsync(datagram, SocketFlags.None, remoteEndPoint, cancellationToken);
    }

    public async ValueTask<DnsDatagram> ReceiveFromAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        SocketReceiveFromResult result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, _receiveTemplate, cancellationToken).ConfigureAwait(false);
        return new DnsDatagram(result.ReceivedBytes, (IPEndPoint)result.RemoteEndPoint);
    }

    public void Dispose() => _socket.Dispose();
}

public sealed record UdpDnsTransportOptions
{
    public required IPEndPoint Server { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);
    public int MaxAttempts { get; init; } = 2;
    /// <summary>Receive buffer size; datagrams are never read beyond this bound (default 4096 bytes).</summary>
    public int MaxResponseBytes { get; init; } = 4096;
    /// <summary>When set, a bare OPT record advertising this UDP size is appended if the query has none.</summary>
    public ushort? EdnsUdpSize { get; init; } = 1232;
    public DnsTransportTier Tier { get; init; } = DnsTransportTier.Direct;
    public string Name { get; init; } = "udp";
    /// <summary>Datagrams from other sources are ignored; after this many, the attempt counts as a timeout.</summary>
    public int MaxDatagramsPerAttempt { get; init; } = 8;
}

/// <summary>
/// Plain UDP DNS client. Each attempt creates a fresh socket via the injected factory, sends one
/// datagram and accepts only a reply from the configured server endpoint for this query ID/question.
/// Per-attempt timeout is <see cref="UdpDnsTransportOptions.Timeout"/>; total work is bounded by
/// MaxAttempts and MaxDatagramsPerAttempt. Retries happen only on timeouts and socket/IO errors,
/// never on protocol errors. A truncated (TC) response is returned as-is so the resolver can fall
/// back to a TCP transport of the same tier.
/// </summary>
public sealed class UdpDnsTransport : IDnsTransport
{
    private readonly UdpDnsTransportOptions _options;
    private readonly Func<IDnsDatagramSocket> _socketFactory;

    public UdpDnsTransport(UdpDnsTransportOptions options, Func<IDnsDatagramSocket>? socketFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Server);
        DnsTransportValidator.ValidateCommonOptions(options.Timeout, options.MaxAttempts, nameof(options));
        if (options.MaxResponseBytes is < 12 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResponseBytes must be between 12 and 65535.");
        if (options.MaxDatagramsPerAttempt is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDatagramsPerAttempt must be between 1 and 64.");
        if (string.IsNullOrWhiteSpace(options.Name))
            throw new ArgumentException("Transport Name is required.", nameof(options));
        _options = options;
        _socketFactory = socketFactory ?? (() => new SocketDnsDatagramSocket(options.Server.AddressFamily));
    }

    public string Name => _options.Name;
    public DnsTransportTier Tier => _options.Tier;
    public DnsTransportProtocol Protocol => DnsTransportProtocol.Udp;

    public async ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        DnsMessage outgoing = query;
        if (_options.EdnsUdpSize is ushort udpSize && query.FindOpt() is null)
            outgoing = query with { Additionals = [.. query.Additionals, DnsResourceRecord.Opt(udpSize)] };
        byte[] payload = DnsCodec.Serialize(outgoing);
        DnsTransportException? last = null;

        for (int attempt = 0; attempt < _options.MaxAttempts; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.Timeout);
            try
            {
                using IDnsDatagramSocket socket = _socketFactory();
                await socket.SendToAsync(payload, _options.Server, timeoutCts.Token).ConfigureAwait(false);
                var buffer = new byte[_options.MaxResponseBytes];
                for (int receivedCount = 0; receivedCount < _options.MaxDatagramsPerAttempt; receivedCount++)
                {
                    DnsDatagram datagram = await socket.ReceiveFromAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                    if (!_options.Server.Equals(datagram.RemoteEndPoint))
                        continue;
                    if (datagram.Length < 0 || datagram.Length > buffer.Length)
                        throw new DnsTransportException(DnsTransportError.Protocol, "The UDP layer reported an out-of-range datagram length.");
                    DnsMessage response = DnsTransportValidator.ParseResponse(buffer.AsSpan(0, datagram.Length), outgoing);
                    return response;
                }
                last = new DnsTransportException(DnsTransportError.Timeout, "No matching DNS response arrived from the configured UDP server.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                last = new DnsTransportException(DnsTransportError.Timeout, "The UDP DNS query timed out.");
            }
            catch (SocketException ex)
            {
                last = new DnsTransportException(DnsTransportError.ConnectionFailed, "UDP socket error: " + ex.SocketErrorCode + ".", innerException: ex);
            }
            catch (IOException ex)
            {
                last = new DnsTransportException(DnsTransportError.Io, "UDP socket I/O failure.", innerException: ex);
            }
        }

        throw last ?? new DnsTransportException(DnsTransportError.Timeout, "The UDP DNS query timed out.");
    }
}
