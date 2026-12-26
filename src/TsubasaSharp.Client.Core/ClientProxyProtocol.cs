namespace TsubasaSharp.Client.Core;

/// <summary>The listener role selected for the local ordinary proxy engine.</summary>
public enum ClientProxyProtocol
{
    /// <summary>One loopback endpoint serving HTTP and SOCKS5 (the CLI default).</summary>
    Mixed = 0,
    /// <summary>An HTTP-only loopback endpoint.</summary>
    HttpOnly = 1,
    /// <summary>A SOCKS5-only loopback endpoint.</summary>
    Socks5Only = 2,
}

/// <summary>Rules shared by the desktop client, coordinator and preference editor for the listener protocol.</summary>
public static class ClientProxyProtocolRules
{
    public static string ToCliToken(ClientProxyProtocol protocol) => protocol switch
    {
        ClientProxyProtocol.Mixed => "mixed",
        ClientProxyProtocol.HttpOnly => "http",
        ClientProxyProtocol.Socks5Only => "socks5",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
    };

    public static string ToPreferenceToken(ClientProxyProtocol protocol) => protocol switch
    {
        ClientProxyProtocol.Mixed => "mixed",
        ClientProxyProtocol.HttpOnly => "http",
        ClientProxyProtocol.Socks5Only => "socks5",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
    };

    /// <summary>
    /// Returns null when the selected protocol can be combined with a system-wide proxy capture which
    /// programs <paramref name="backendRoles"/> at the same endpoint; otherwise returns a user-facing
    /// explanation. Mixed deliberately accepts any backend role set: existing backends may provide only
    /// SOCKS, in which case the session stays visibly degraded instead of pretending that HTTP is captured.
    /// </summary>
    public static string? ValidateSystemProxy(ClientProxyProtocol protocol, SystemProxyEndpointRole backendRoles)
    {
        switch (protocol)
        {
            case ClientProxyProtocol.Mixed:
                return null;
            case ClientProxyProtocol.HttpOnly:
                if ((backendRoles & (SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https)) !=
                    (SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https))
                {
                    return "An HTTP-only listener needs a system proxy backend which configures both HTTP and HTTPS.";
                }
                if ((backendRoles & SystemProxyEndpointRole.Socks) != 0)
                {
                    return "This system proxy backend also routes SOCKS5 to the same endpoint, so an HTTP-only listener cannot be used. Choose Mixed or keep the proxy local.";
                }
                return null;
            case ClientProxyProtocol.Socks5Only:
                return "A SOCKS5-only listener cannot back a system-wide HTTP/HTTPS proxy configuration. Choose Mixed or keep the proxy local.";
            default:
                return "Unsupported local proxy protocol.";
        }
    }
}
