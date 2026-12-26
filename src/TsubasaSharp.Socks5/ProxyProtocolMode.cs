namespace TsubasaSharp.Socks5;

/// <summary>Selects which local proxy protocols a <see cref="MixedProxyServer"/> accepts.</summary>
public enum ProxyProtocolMode
{
    /// <summary>Demultiplexes SOCKS5 (first byte 0x05) and HTTP proxy clients on one listener.</summary>
    Mixed,

    /// <summary>Accepts only HTTP proxy clients (absolute-form requests and CONNECT).</summary>
    HttpOnly,

    /// <summary>Accepts only SOCKS5 clients.</summary>
    Socks5Only,
}
