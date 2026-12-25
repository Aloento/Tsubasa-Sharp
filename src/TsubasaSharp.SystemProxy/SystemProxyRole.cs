namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Operating-system proxy roles a backend can actually program for the local engine endpoint.
/// A role is claimed only when the platform's own proxy client stack speaks that protocol to the
/// endpoint the backend writes. The local engine listener is a mixed HTTP/CONNECT and SOCKS5 proxy,
/// but Windows WinINet only understands HTTP proxies and SOCKS4 (no SOCKS4a or SOCKS5), so the
/// Windows backend does not claim <see cref="Socks"/>.
/// </summary>
[Flags]
public enum SystemProxyRole
{
    None = 0,

    /// <summary>Plain HTTP through an HTTP proxy (absolute-form requests).</summary>
    Http = 1,

    /// <summary>HTTPS through an HTTP proxy using CONNECT.</summary>
    Https = 2,

    /// <summary>SOCKS through the local listener; requires a SOCKS5-capable client stack.</summary>
    Socks = 4,

    All = Http | Https | Socks,
}
