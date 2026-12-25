using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace TsubasaSharp.Dns;

public sealed record DotDnsTransportOptions
{
    /// <summary>DoT server host name (used for TCP connect when <see cref="PinnedAddress"/> is null, and as TLS SNI unless ServerName overrides it).</summary>
    public required string Host { get; init; }
    public int Port { get; init; } = 853;
    /// <summary>TLS target host / SNI name. Defaults to <see cref="Host"/>; set this when pinning an IP for a named server.</summary>
    public string? ServerName { get; init; }
    /// <summary>Optional fixed server address. When null the built-in connector delegates to the OS resolver (no bootstrap DNS is built in).</summary>
    public IPAddress? PinnedAddress { get; init; }
    /// <summary>
    /// Optional TLS trust options honoured by the built-in connector: custom roots replace the OS trust store,
    /// SHA-256 certificate pins are additive, and host-name validation always runs against <see cref="ServerName"/> or
    /// <see cref="Host"/>. Validation cannot be disabled. Ignored (and rejected) with an injected stream factory,
    /// which owns TLS configuration.
    /// </summary>
    public DnsTlsOptions? Tls { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxAttempts { get; init; } = 2;
    public DnsTransportTier Tier { get; init; } = DnsTransportTier.Proxy;
    public string Name { get; init; } = "dot";
}

/// <summary>
/// DNS-over-TLS client (RFC 7858): TLS stream with 2-byte big-endian length framing. The stream
/// factory is injectable, so framing/timeout/error handling is unit-testable offline. The built-in
/// factory opens TCP to <see cref="DotDnsTransportOptions.PinnedAddress"/> or the OS-resolved Host,
/// then wraps it in SslStream with the default certificate chain + host-name validation (never
/// disabled). ServerName defaults to Host. Optionally, trusted roots can replace the OS roots and
/// SHA-256 pins can be required on top of chain and host-name validation (see <see cref="DotDnsTransportOptions.Tls"/>).
/// Each attempt uses a fresh stream; only timeouts,
/// socket/IO errors and streams that close mid-frame are retried. TLS authentication failures,
/// invalid frames and malformed or mismatched responses fail immediately. No DNS bootstrap
/// resolver is included: without PinnedAddress the OS host resolver is used for the DoT host.
/// </summary>
public sealed class DotDnsTransport : IDnsTransport
{
    private readonly DotDnsTransportOptions _options;
    private readonly Func<DotDnsTransportOptions, CancellationToken, ValueTask<Stream>> _streamFactory;
    private readonly DnsTlsTrust? _trust;

    public DotDnsTransport(
        DotDnsTransportOptions options,
        Func<DotDnsTransportOptions, CancellationToken, ValueTask<Stream>>? streamFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        DnsTransportValidator.ValidateCommonOptions(options.Timeout, options.MaxAttempts, nameof(options));
        if (string.IsNullOrWhiteSpace(options.Host))
            throw new ArgumentException("DotDnsTransportOptions.Host is required.", nameof(options));
        if (options.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "Port must be between 1 and 65535.");
        if (options.ServerName is not null && string.IsNullOrWhiteSpace(options.ServerName))
            throw new ArgumentException("ServerName cannot be empty when specified.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.Name))
            throw new ArgumentException("Transport Name is required.", nameof(options));
        if (streamFactory is not null && options.Tls is not null)
            throw new ArgumentException("Tls trust options are only honoured by the built-in connector; an injected stream factory owns TLS configuration.", nameof(options));
        _trust = DnsTlsTrust.Create(options.Tls, nameof(options));
        _options = options;
        _streamFactory = streamFactory ?? ConnectTlsAsync;
    }

    public string Name => _options.Name;
    public DnsTransportTier Tier => _options.Tier;
    public DnsTransportProtocol Protocol => DnsTransportProtocol.DnsOverTls;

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
                await using Stream stream = await _streamFactory(_options, timeoutCts.Token).ConfigureAwait(false);
                await DnsStreamFraming.WriteMessageAsync(stream, payload, timeoutCts.Token).ConfigureAwait(false);
                byte[] responsePayload = await DnsStreamFraming.ReadMessageAsync(stream, ushort.MaxValue, timeoutCts.Token).ConfigureAwait(false);
                return DnsTransportValidator.ParseResponse(responsePayload, query);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                last = new DnsTransportException(DnsTransportError.Timeout, "The DoT query timed out.");
            }
            catch (AuthenticationException ex)
            {
                throw new DnsTransportException(DnsTransportError.TlsAuthentication, "TLS authentication with the DoT server failed.", innerException: ex);
            }
            catch (SocketException ex)
            {
                last = new DnsTransportException(DnsTransportError.ConnectionFailed, "DoT connection error: " + ex.SocketErrorCode + ".", innerException: ex);
            }
            catch (IOException ex)
            {
                last = new DnsTransportException(DnsTransportError.Io, "DoT stream I/O failure.", innerException: ex);
            }
            catch (DnsTransportException ex) when (ex.Error is DnsTransportError.Timeout or DnsTransportError.ConnectionFailed or DnsTransportError.Io)
            {
                last = ex;
            }
        }

        throw last ?? new DnsTransportException(DnsTransportError.Timeout, "The DoT query timed out.");
    }

    private async ValueTask<Stream> ConnectTlsAsync(DotDnsTransportOptions options, CancellationToken cancellationToken)
    {
        TcpClient client;
        if (options.PinnedAddress is IPAddress pinned)
        {
            client = new TcpClient(pinned.AddressFamily);
            try
            {
                await client.ConnectAsync(pinned, options.Port, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
        else
        {
            client = new TcpClient();
            try
            {
                await client.ConnectAsync(options.Host, options.Port, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        try
        {
            var authentication = new SslClientAuthenticationOptions
            {
                TargetHost = options.ServerName ?? options.Host,
            };
            if (_trust is { } trust)
            {
                authentication.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    trust.Validate(certificate, chain, errors);
            }
            await ssl.AuthenticateAsClientAsync(authentication, cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            ssl.Dispose();
            client.Dispose();
            throw;
        }
    }
}
