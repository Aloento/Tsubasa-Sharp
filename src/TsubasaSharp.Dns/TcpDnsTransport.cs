using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Dns;

public sealed record TcpDnsTransportOptions
{
    public required IPEndPoint Server { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxAttempts { get; init; } = 2;
    public DnsTransportTier Tier { get; init; } = DnsTransportTier.Direct;
    public string Name { get; init; } = "tcp";
}

/// <summary>
/// DNS-over-TCP client (2-byte big-endian length framing). Each attempt opens a fresh stream from
/// the injected factory (a real TCP connection by default), sends one framed query and reads one
/// framed response up to 65535 bytes. Retries only timeouts, socket/IO failures and streams that
/// close mid-frame; malformed frames and mismatched responses throw a protocol error immediately.
/// </summary>
public sealed class TcpDnsTransport : IDnsTransport
{
    private readonly TcpDnsTransportOptions _options;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> _streamFactory;

    public TcpDnsTransport(
        TcpDnsTransportOptions options,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>>? streamFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Server);
        DnsTransportValidator.ValidateCommonOptions(options.Timeout, options.MaxAttempts, nameof(options));
        if (string.IsNullOrWhiteSpace(options.Name))
            throw new ArgumentException("Transport Name is required.", nameof(options));
        _options = options;
        _streamFactory = streamFactory ?? ConnectAsync;
    }

    public string Name => _options.Name;
    public DnsTransportTier Tier => _options.Tier;
    public DnsTransportProtocol Protocol => DnsTransportProtocol.Tcp;

    public async ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        byte[] payload = DnsCodec.Serialize(query);
        DnsTransportException? last = null;

        for (int attempt = 0; attempt < _options.MaxAttempts; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.Timeout);
            try
            {
                await using Stream stream = await _streamFactory(_options.Server, timeoutCts.Token).ConfigureAwait(false);
                await DnsStreamFraming.WriteMessageAsync(stream, payload, timeoutCts.Token).ConfigureAwait(false);
                byte[] responsePayload = await DnsStreamFraming.ReadMessageAsync(stream, ushort.MaxValue, timeoutCts.Token).ConfigureAwait(false);
                return DnsTransportValidator.ParseResponse(responsePayload, query);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                last = new DnsTransportException(DnsTransportError.Timeout, "The TCP DNS query timed out.");
            }
            catch (SocketException ex)
            {
                last = new DnsTransportException(DnsTransportError.ConnectionFailed, "TCP connection error: " + ex.SocketErrorCode + ".", innerException: ex);
            }
            catch (IOException ex)
            {
                last = new DnsTransportException(DnsTransportError.Io, "TCP DNS I/O failure.", innerException: ex);
            }
            catch (DnsTransportException ex) when (ex.Error is DnsTransportError.Timeout or DnsTransportError.ConnectionFailed or DnsTransportError.Io)
            {
                last = ex;
            }
        }

        throw last ?? new DnsTransportException(DnsTransportError.Timeout, "The TCP DNS query timed out.");
    }

    private static async ValueTask<Stream> ConnectAsync(IPEndPoint server, CancellationToken cancellationToken)
    {
        var client = new TcpClient(server.AddressFamily);
        try
        {
            await client.ConnectAsync(server, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(client.Client, ownsSocket: true);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
