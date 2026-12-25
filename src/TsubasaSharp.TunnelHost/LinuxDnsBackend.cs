namespace TsubasaSharp.TunnelHost;

/// <summary>DNS ownership strategy used by the Linux TUN platform.</summary>
public enum LinuxDnsBackend
{
    /// <summary>Default: read and update per-link DNS through systemd-resolved's resolvectl.</summary>
    Resolvectl = 0,

    /// <summary>Linux-only: atomically replace and later restore /etc/resolv.conf from a journaled snapshot.</summary>
    ResolvConf = 1,
}
