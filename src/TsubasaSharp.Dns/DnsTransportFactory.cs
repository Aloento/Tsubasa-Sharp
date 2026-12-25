using System.Net;
using System.Runtime.ExceptionServices;

namespace TsubasaSharp.Dns;

/// <summary>
/// Declarative configuration for one nameserver transport. Only the fields relevant to
/// <see cref="Protocol"/> may be set; irrelevant fields are rejected instead of being ignored.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="DnsTransportProtocol.Udp"/> and <see cref="DnsTransportProtocol.Tcp"/>: set <see cref="Server"/>.
/// No DNS-over-HTTPS/TLS fields are allowed.</item>
/// <item><see cref="DnsTransportProtocol.DnsOverHttp"/>: set the absolute https <see cref="Endpoint"/>; optionally set
/// <see cref="BootstrapAddress"/> (dial address), <see cref="ServerName"/> (effective request host / SNI / certificate
/// name) and <see cref="Tls"/>. When ServerName is set and BootstrapAddress is null and the endpoint host is an
/// IP literal, that endpoint IP is used as the dial address, so https://192.0.2.1/dns-query with a ServerName
/// connects to 192.0.2.1 with TLS validated for the name.</item>
/// <item><see cref="DnsTransportProtocol.DnsOverTls"/>: set <see cref="Host"/> (DNS name or IP literal); optionally
/// set <see cref="Port"/> (default 853), <see cref="BootstrapAddress"/> (dial address), <see cref="ServerName"/>
/// (SNI / certificate name; defaults to Host) and <see cref="Tls"/>.</item>
/// </list>
/// There is no plaintext fallback: UDP/TCP are only produced when explicitly configured as the protocol or
/// as a separate transport in the stack. Certificate and host-name validation is always enabled.
/// </remarks>
public sealed record DnsNameserverConfig
{
    /// <summary>Transport protocol. Determines which of the other fields are valid.</summary>
    public required DnsTransportProtocol Protocol { get; init; }

    /// <summary>Nameserver address for UDP and TCP. Must be null for DoH and DoT.</summary>
    public IPEndPoint? Server { get; init; }

    /// <summary>Absolute https endpoint URL for DoH. Must be null for UDP, TCP and DoT.</summary>
    public Uri? Endpoint { get; init; }

    /// <summary>DoT server name (DNS host name or IP literal). Must be null for UDP, TCP and DoH.</summary>
    public string? Host { get; init; }

    /// <summary>DoT port (default 853). Must be null for UDP, TCP and DoH.</summary>
    public int? Port { get; init; }

    /// <summary>
    /// Optional fixed address dialled instead of resolving the effective host, for DoH and DoT. TLS still
    /// validates the certificate against <see cref="ServerName"/> / endpoint host. Not valid for UDP/TCP.
    /// </summary>
    public IPAddress? BootstrapAddress { get; init; }

    /// <summary>
    /// Optional DNS host name used for TLS validation and SNI (DoT) or also as the effective request URI
    /// host and Host header (DoH). Must be a DNS host name, not an IP literal. Not valid for UDP/TCP.
    /// </summary>
    public string? ServerName { get; init; }

    /// <summary>Optional custom roots / SHA-256 certificate pins for DoH and DoT. Not valid for UDP/TCP.</summary>
    public DnsTlsOptions? Tls { get; init; }

    /// <summary>Per-attempt timeout. Defaults to five seconds.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Total attempts per query (1-16). Defaults to two.</summary>
    public int MaxAttempts { get; init; } = 2;

    /// <summary>Optional transport name used in resolver diagnostics. Defaults to the protocol name.</summary>
    public string? Name { get; init; }
}

/// <summary>Direct and proxy nameserver lists used to build a <see cref="DnsTransportStack"/>.</summary>
public sealed record DnsTransportStackConfig
{
    /// <summary>Transports used only for policy-direct DNS questions. Order is transport fallback order.</summary>
    public IReadOnlyList<DnsNameserverConfig> Direct { get; init; } = Array.Empty<DnsNameserverConfig>();

    /// <summary>Transports used only for policy-proxy DNS questions. Order is transport fallback order.</summary>
    public IReadOnlyList<DnsNameserverConfig> Proxy { get; init; } = Array.Empty<DnsNameserverConfig>();
}

/// <summary>
/// Owns the transports built by <see cref="DnsTransportFactory.CreateStack"/>: the two pools stay separate
/// (no cross-pool fallback) and the stack disposes transports that are <see cref="IDisposable"/>.
/// </summary>
public sealed class DnsTransportStack : IDisposable
{
    private readonly IDnsTransport[] _direct;
    private readonly IDnsTransport[] _proxy;
    private int _disposed;

    internal DnsTransportStack(IDnsTransport[] direct, IDnsTransport[] proxy)
    {
        _direct = direct;
        _proxy = proxy;
        Direct = Array.AsReadOnly(direct);
        Proxy = Array.AsReadOnly(proxy);
    }

    /// <summary>Transports for policy-direct questions, in configured order.</summary>
    public IReadOnlyList<IDnsTransport> Direct { get; }

    /// <summary>Transports for policy-proxy questions, in configured order.</summary>
    public IReadOnlyList<IDnsTransport> Proxy { get; }

    /// <summary>Disposes every created transport that implements <see cref="IDisposable"/>. Safe to call twice.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        List<Exception>? failures = null;
        DisposePool(_direct, ref failures);
        DisposePool(_proxy, ref failures);
        if (failures is { Count: 1 })
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is { Count: > 1 })
            throw new AggregateException("One or more DNS transports failed to dispose.", failures);
    }

    private static void DisposePool(IDnsTransport[] transports, ref List<Exception>? failures)
    {
        foreach (IDnsTransport transport in transports)
        {
            if (transport is not IDisposable disposable)
                continue;
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= new List<Exception>()).Add(ex);
            }
        }
    }
}

/// <summary>
/// Builds DNS transports and direct/proxy stacks from explicit <see cref="DnsNameserverConfig"/> values.
/// This is configuration plumbing only: it never reads environment variables, OS DNS settings or CLI flags,
/// and it never falls back from DoH/DoT to plaintext or from the proxy pool to the direct pool. Callers
/// pass the resulting transports to <see cref="DnsResolverOptions.DirectTransports"/> and
/// <see cref="DnsResolverOptions.ProxyTransports"/>.
/// </summary>
public static class DnsTransportFactory
{
    /// <summary>
    /// Validates one nameserver declaration without constructing a transport or opening any connection.
    /// Throws the same configuration exceptions as <see cref="Create"/>.
    /// </summary>
    public static void Validate(DnsNameserverConfig config, DnsTransportTier tier)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!Enum.IsDefined(tier))
            throw new ArgumentOutOfRangeException(nameof(tier), "Unknown DNS transport tier.");
        DnsTransportValidator.ValidateCommonOptions(config.Timeout, config.MaxAttempts, nameof(config));
        if (config.Name is not null && string.IsNullOrWhiteSpace(config.Name))
            throw new ArgumentException("Name cannot be blank when specified.", nameof(config));
        if (!Enum.IsDefined(config.Protocol))
            throw new ArgumentOutOfRangeException(nameof(config), "Unknown DNS transport protocol.");

        switch (config.Protocol)
        {
            case DnsTransportProtocol.Udp:
            case DnsTransportProtocol.Tcp:
                RejectTlsFields(config);
                RequireServer(config);
                break;

            case DnsTransportProtocol.DnsOverHttp:
            {
                RejectDohFields(config);
                if (config.Endpoint is not { } endpoint
                    || !endpoint.IsAbsoluteUri
                    || !string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrEmpty(endpoint.Host))
                    throw new ArgumentException("DnsOverHttp requires an absolute https Endpoint.", nameof(config));
                if (!string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment))
                    throw new ArgumentException("The DoH endpoint must not contain user info or a fragment.", nameof(config));
                if (config.ServerName is not null && !DnsTlsNames.IsValidDnsHostName(config.ServerName))
                    throw new ArgumentException("ServerName must be a DNS host name (without a trailing dot or port).", nameof(config));
                DnsTlsTrust.Create(config.Tls, nameof(config));
                break;
            }

            case DnsTransportProtocol.DnsOverTls:
            {
                RejectDotFields(config);
                if (string.IsNullOrEmpty(config.Host) || !DnsTlsNames.IsValidHostOrAddress(config.Host))
                    throw new ArgumentException("DnsOverTls requires a Host that is a DNS host name or an IP literal without brackets or a port.", nameof(config));
                int port = config.Port ?? 853;
                if (port is < 1 or > 65535)
                    throw new ArgumentOutOfRangeException(nameof(config), "Port must be between 1 and 65535.");
                if (config.ServerName is not null && !DnsTlsNames.IsValidDnsHostName(config.ServerName))
                    throw new ArgumentException("ServerName must be a DNS host name (without a trailing dot or port).", nameof(config));
                DnsTlsTrust.Create(config.Tls, nameof(config));
                break;
            }
        }
    }

    /// <summary>Builds one transport for <paramref name="tier"/>, validating all configuration up front.</summary>
    public static IDnsTransport Create(DnsNameserverConfig config, DnsTransportTier tier)
    {
        Validate(config, tier);

        switch (config.Protocol)
        {
            case DnsTransportProtocol.Udp:
            {
                IPEndPoint server = RequireServer(config);
                return new UdpDnsTransport(new UdpDnsTransportOptions
                {
                    Server = server,
                    Timeout = config.Timeout,
                    MaxAttempts = config.MaxAttempts,
                    Tier = tier,
                    Name = config.Name ?? DefaultName(config.Protocol),
                });
            }

            case DnsTransportProtocol.Tcp:
            {
                IPEndPoint server = RequireServer(config);
                return new TcpDnsTransport(new TcpDnsTransportOptions
                {
                    Server = server,
                    Timeout = config.Timeout,
                    MaxAttempts = config.MaxAttempts,
                    Tier = tier,
                    Name = config.Name ?? DefaultName(config.Protocol),
                });
            }

            case DnsTransportProtocol.DnsOverHttp:
            {
                Uri endpoint = config.Endpoint!;
                IPAddress? pinned = config.BootstrapAddress;
                if (pinned is null && config.ServerName is not null
                    && IPAddress.TryParse(endpoint.DnsSafeHost, out IPAddress? endpointAddress))
                    pinned = endpointAddress;
                return new DohDnsTransport(new DohDnsTransportOptions
                {
                    Endpoint = endpoint,
                    PinnedAddress = pinned,
                    ServerName = config.ServerName,
                    Tls = config.Tls,
                    Timeout = config.Timeout,
                    MaxAttempts = config.MaxAttempts,
                    Tier = tier,
                    Name = config.Name ?? DefaultName(config.Protocol),
                });
            }

            case DnsTransportProtocol.DnsOverTls:
            {
                int port = config.Port ?? 853;
                return new DotDnsTransport(new DotDnsTransportOptions
                {
                    Host = config.Host!,
                    Port = port,
                    PinnedAddress = config.BootstrapAddress,
                    ServerName = config.ServerName,
                    Tls = config.Tls,
                    Timeout = config.Timeout,
                    MaxAttempts = config.MaxAttempts,
                    Tier = tier,
                    Name = config.Name ?? DefaultName(config.Protocol),
                });
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(config), "Unknown DNS transport protocol.");
        }
    }

    /// <summary>
    /// Builds both transport pools. Each pool is constructed independently; if any transport fails
    /// validation or construction, already-created transports are disposed and the exception propagates.
    /// When a nameserver omits Name, stack members get distinct names such as direct-udp-1 or proxy-doh-1.
    /// </summary>
    public static DnsTransportStack CreateStack(DnsTransportStackConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        IDnsTransport[] direct = CreateMany(config.Direct, DnsTransportTier.Direct, nameof(config));
        IDnsTransport[] proxy;
        try
        {
            proxy = CreateMany(config.Proxy, DnsTransportTier.Proxy, nameof(config));
        }
        catch
        {
            DisposeAll(direct, direct.Length);
            throw;
        }
        return new DnsTransportStack(direct, proxy);
    }

    private static IDnsTransport[] CreateMany(
        IReadOnlyList<DnsNameserverConfig> configs, DnsTransportTier tier, string paramName)
    {
        if (configs is null)
            throw new ArgumentException("Transport lists cannot be null.", paramName);
        var result = new IDnsTransport[configs.Count];
        int created = 0;
        try
        {
            for (int i = 0; i < configs.Count; i++)
            {
                DnsNameserverConfig config = configs[i]
                    ?? throw new ArgumentException("Transport lists cannot contain null entries.", paramName);
                if (config.Name is null)
                {
                    string tierName = tier == DnsTransportTier.Direct ? "direct" : "proxy";
                    string protocolName = Enum.IsDefined(config.Protocol) ? DefaultName(config.Protocol) : "dns";
                    config = config with { Name = tierName + "-" + protocolName + "-" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) };
                }
                result[i] = Create(config, tier);
                created++;
            }
        }
        catch
        {
            DisposeAll(result, created);
            throw;
        }
        return result;
    }

    private static void DisposeAll(IDnsTransport[] transports, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (transports[i] is IDisposable disposable)
                disposable.Dispose();
        }
    }

    private static IPEndPoint RequireServer(DnsNameserverConfig config)
    {
        IPEndPoint server = config.Server ?? throw new ArgumentException("UDP and TCP nameservers require Server.", nameof(config));
        if (server.Port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(config), "Server.Port must be between 1 and 65535.");
        return server;
    }

    private static void RejectDohFields(DnsNameserverConfig config)
    {
        if (config.Server is not null)
            throw new ArgumentException("Server is only valid for UDP and TCP nameservers.", nameof(config));
        if (config.Host is not null)
            throw new ArgumentException("Host is only valid for DnsOverTls nameservers.", nameof(config));
        if (config.Port is not null)
            throw new ArgumentException("Port is only valid for DnsOverTls nameservers.", nameof(config));
    }

    private static void RejectDotFields(DnsNameserverConfig config)
    {
        if (config.Server is not null)
            throw new ArgumentException("Server is only valid for UDP and TCP nameservers.", nameof(config));
        if (config.Endpoint is not null)
            throw new ArgumentException("Endpoint is only valid for DnsOverHttp nameservers.", nameof(config));
    }

    private static void RejectTlsFields(DnsNameserverConfig config)
    {
        if (config.Endpoint is not null)
            throw new ArgumentException("Endpoint is only valid for DnsOverHttp nameservers.", nameof(config));
        if (config.Host is not null)
            throw new ArgumentException("Host is only valid for DnsOverTls nameservers.", nameof(config));
        if (config.Port is not null)
            throw new ArgumentException("Port is only valid for DnsOverTls nameservers.", nameof(config));
        if (config.BootstrapAddress is not null)
            throw new ArgumentException("BootstrapAddress is only valid for DnsOverHttp and DnsOverTls nameservers.", nameof(config));
        if (config.ServerName is not null)
            throw new ArgumentException("ServerName is only valid for DnsOverHttp and DnsOverTls nameservers.", nameof(config));
        if (config.Tls is not null)
            throw new ArgumentException("Tls is only valid for DnsOverHttp and DnsOverTls nameservers.", nameof(config));
    }

    private static string DefaultName(DnsTransportProtocol protocol) => protocol switch
    {
        DnsTransportProtocol.Udp => "udp",
        DnsTransportProtocol.Tcp => "tcp",
        DnsTransportProtocol.DnsOverHttp => "doh",
        DnsTransportProtocol.DnsOverTls => "dot",
        _ => "dns",
    };
}
