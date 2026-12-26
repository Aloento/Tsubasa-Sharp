using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Transport;

/// <summary>
/// Latest-only transport configuration. The engine speaks only the pinned upstream v2 protocol:
/// CapPq (ML-KEM-768 exchange) and Cap312 (short headers and frames) are negotiated when both
/// ends offer them, and no legacy or private capability is ever offered.
/// </summary>
public sealed record TransportOptions
{
    /// <summary>32-byte pre-shared key. Derive it from a password with PasswordKeyDerivation.DerivePsk (Argon2id, upstream parameters).</summary>
    public byte[] Psk { get; init; } = [];

    /// <summary>Client only: the local inner /32 and /128 addresses declared to the server in FieldAddrs.</summary>
    public IReadOnlyList<InnerPrefix> InnerPrefixes { get; init; } = [];

    /// <summary>Outer FEC. Off by default, as for the upstream tun command line.</summary>
    public bool FecEnabled { get; init; }
    public int FecGeneration { get; init; } = 16;
    /// <summary>Repairs per generation this end asks the peer for (FieldFEC) and, before a peer declaration arrives, sends.</summary>
    public int FecRepairs { get; init; } = 2;
    public TimeSpan FecFlushInterval { get; init; } = TimeSpan.FromMilliseconds(25);
    public bool HarqEnabled { get; init; } = true;

    /// <summary>Resequence received app datagrams by their DATA/FRAG sequence number.</summary>
    public bool ReorderEnabled { get; init; } = true;
    public TimeSpan ReorderHold { get; init; } = TimeSpan.FromMilliseconds(40);
    public int ReorderDepth { get; init; } = 256;

    /// <summary>Largest UDP payload this end sends. Upstream tun default is 1452; inner MTU is 1380.</summary>
    public int MaxWireDatagram { get; init; } = 1452;
    public int InnerMtu { get; init; } = 1380;

    public TimeSpan KeepaliveInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan SessionIdleTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Server: if set, a client may declare only host routes inside one of these prefixes.</summary>
    public IReadOnlyList<InnerPrefix>? AllowedClientPrefixes { get; init; }
    /// <summary>Server: require the source address of an app datagram to be one of the current declared addresses of its session.</summary>
    public bool RequireDeclaredSource { get; init; } = true;
    /// <summary>Server: deliver a packet addressed to the inner address of another client to that client instead of the app gateway.</summary>
    public bool ClientToClient { get; init; }
    public int MaxDeclaredPrefixesPerClient { get; init; } = 8;

    internal void Validate()
    {
        if (Psk is null || Psk.Length != 32)
            throw new ArgumentException("PSK must be exactly 32 bytes (use PasswordKeyDerivation.DerivePsk)", nameof(Psk));
        if (FecGeneration < 1 || FecGeneration > 256) throw new ArgumentOutOfRangeException(nameof(FecGeneration));
        if (FecRepairs < 0 || FecRepairs > 64) throw new ArgumentOutOfRangeException(nameof(FecRepairs));
        if (FecFlushInterval < TimeSpan.FromMilliseconds(1)) throw new ArgumentOutOfRangeException(nameof(FecFlushInterval));
        if (ReorderDepth < 8 || ReorderDepth > 1 << 20) throw new ArgumentOutOfRangeException(nameof(ReorderDepth));
        if (ReorderHold < TimeSpan.FromMilliseconds(1)) throw new ArgumentOutOfRangeException(nameof(ReorderHold));
        if (MaxWireDatagram < 128 || MaxWireDatagram > 65507) throw new ArgumentOutOfRangeException(nameof(MaxWireDatagram));
        if (InnerMtu < 20 || InnerMtu > MaxWireDatagram) throw new ArgumentOutOfRangeException(nameof(InnerMtu));
        if (KeepaliveInterval < TimeSpan.FromMilliseconds(10)) throw new ArgumentOutOfRangeException(nameof(KeepaliveInterval));
        if (ConnectTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ConnectTimeout));
        if (SessionIdleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(SessionIdleTimeout));
        if (MaxDeclaredPrefixesPerClient < 1 || MaxDeclaredPrefixesPerClient > 8) throw new ArgumentOutOfRangeException(nameof(MaxDeclaredPrefixesPerClient));
        if (InnerPrefixes is null) throw new ArgumentException("InnerPrefixes must not be null", nameof(InnerPrefixes));
        foreach (InnerPrefix prefix in InnerPrefixes)
        {
            if (!prefix.IsHostRoute)
                throw new ArgumentException("inner declaration " + prefix + " must be a /32 or /128 host route", nameof(InnerPrefixes));
        }
        if (InnerPrefixes.Count > MaxDeclaredPrefixesPerClient)
            throw new ArgumentException("at most " + MaxDeclaredPrefixesPerClient + " inner addresses may be declared", nameof(InnerPrefixes));
        if (InnerPrefixes.Count > 0)
        {
            int v4 = 0, v6 = 0;
            foreach (InnerPrefix p in InnerPrefixes)
            {
                if (p.Address.AddressFamily == AddressFamily.InterNetwork) v4++; else v6++;
            }
            if (v4 > 0 && 2 + 5 * v4 > 250) throw new ArgumentException("too many IPv4 inner addresses for one FieldAddrs4 value", nameof(InnerPrefixes));
            if (v6 > 0 && 2 + 17 * v6 > 238) throw new ArgumentException("too many IPv6 inner addresses for one FieldAddrs6 value", nameof(InnerPrefixes));
        }
        if (AllowedClientPrefixes is not null)
        {
            foreach (InnerPrefix p in AllowedClientPrefixes)
                if (p.Address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                    throw new ArgumentException("allowed client prefix has an unsupported family", nameof(AllowedClientPrefixes));
        }
    }
}
