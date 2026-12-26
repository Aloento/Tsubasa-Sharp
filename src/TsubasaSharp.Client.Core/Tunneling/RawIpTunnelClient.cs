using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Core.Tunneling;

/// <summary>Transport exposed by the mobile raw-IP tunnel client contract. Only UDP is supported.</summary>
public enum RawIpTunnelTransport
{
    /// <summary>Reliable-session datagrams carried over UDP.</summary>
    Udp = 0,
}

/// <summary>
/// Inputs owned by the mobile platform adapter for one raw-IP client session. Wire framing, capabilities,
/// key schedule, FEC, HARQ, reordering, and obfuscation are configured inside the latest client runtime;
/// this contract only exposes derived PSK, server endpoints, local inner host prefixes, TUN MTU, and UDP.
/// </summary>
public sealed record RawIpTunnelClientOptions
{
    /// <summary>Derived 32-byte pre-shared key for the latest client session.</summary>
    public required ReadOnlyMemory<byte> Psk { get; init; }

    /// <summary>Resolved server endpoints to dial over UDP.</summary>
    public required IReadOnlyList<IPEndPoint> Servers { get; init; }

    /// <summary>Local inner host prefixes advertised for this client (IPv4 /32 and IPv6 /128).</summary>
    public required IReadOnlyList<TunnelCidr> InnerAddresses { get; init; }

    /// <summary>Local TUN MTU; also bounds one raw IP packet accepted by the adapter.</summary>
    public required int TunMtu { get; init; }

    /// <summary>Transport used for session datagrams. Mobile clients use UDP only.</summary>
    public RawIpTunnelTransport Transport { get; init; } = RawIpTunnelTransport.Udp;

    /// <summary>Creates validated options from a local interface plan.</summary>
    public static RawIpTunnelClientOptions FromPlan(
        TunnelInterfacePlan plan,
        IReadOnlyList<IPEndPoint> servers,
        ReadOnlyMemory<byte> psk)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var options = new RawIpTunnelClientOptions
        {
            Psk = psk,
            Servers = servers,
            InnerAddresses = plan.InnerAddresses,
            TunMtu = plan.Mtu,
            Transport = RawIpTunnelTransport.Udp,
        };
        options.Validate();
        return options;
    }

    /// <summary>Validates the adapter-owned inputs before a session is created.</summary>
    public void Validate()
    {
        if (Psk.Length != 32)
            throw new ArgumentException("The derived pre-shared key must be exactly 32 bytes.", nameof(Psk));
        if (Servers is null || Servers.Count == 0)
            throw new ArgumentException("At least one server endpoint is required.", nameof(Servers));
        foreach (IPEndPoint endpoint in Servers)
        {
            if (endpoint?.Address is null || !TunnelCidr.IsSupportedAddress(endpoint.Address))
                throw new ArgumentException("Server endpoints must use an unscoped IPv4 or IPv6 address.", nameof(Servers));
            if (endpoint.Port is <= 0 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(Servers), endpoint.Port, "Server endpoint ports must be between 1 and 65535.");
        }

        if (TunMtu < TunnelInterfacePlanner.MinimumMtu || TunMtu > TunnelInterfacePlanner.MaximumMtu)
            throw new ArgumentOutOfRangeException(nameof(TunMtu), TunMtu, "TunMtu is outside the supported range.");
        if (Transport != RawIpTunnelTransport.Udp)
            throw new ArgumentOutOfRangeException(nameof(Transport), Transport, "Mobile raw-IP sessions only support UDP transport.");
        if (InnerAddresses is null || InnerAddresses.Count is < 1 or > 8)
            throw new ArgumentException("Between one and eight inner host prefixes are required.", nameof(InnerAddresses));

        var seen = new HashSet<TunnelCidr>();
        foreach (TunnelCidr prefix in InnerAddresses)
        {
            if (prefix.Address is null || !TunnelCidr.IsSupportedAddress(prefix.Address))
                throw new ArgumentException("Inner prefixes must use an unscoped IPv4 or IPv6 address.", nameof(InnerAddresses));
            int bits = prefix.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            if (prefix.PrefixLength != bits)
                throw new ArgumentException("Inner prefixes must be host prefixes (/32 or /128).", nameof(InnerAddresses));
            if (!seen.Add(prefix))
                throw new ArgumentException("Inner prefixes must not contain duplicates.", nameof(InnerAddresses));
        }
    }
}

/// <summary>
/// Minimal application boundary for a latest raw-IP client session. Each send/receive carries exactly one
/// complete IPv4 or IPv6 packet as opaque application payload. The implementation owns the session, transport,
/// address declarations, capabilities, FEC, HARQ, reordering, and UDP socket protection; the mobile adapter
/// owns the platform TUN device, local drop policy, and counters.
/// </summary>
public interface IRawIpTunnelClient : IAsyncDisposable
{
    /// <summary>True after <see cref="StartAsync"/> and before the session completes or is disposed.</summary>
    bool IsActive { get; }

    /// <summary>
    /// Completes when the session ends. A fault carries the session failure so the adapter can stop the
    /// platform TUN and surface the error; successful completion means the session closed normally.
    /// </summary>
    Task Completion { get; }

    /// <summary>Opens the UDP relay session and starts the raw-IP packet pump. Call once.</summary>
    ValueTask StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends one complete raw IPv4/IPv6 packet. Returns false without throwing when the session is inactive,
    /// the packet exceeds the configured MTU, or the local send queue is full so the adapter counts a local drop.
    /// Failures of the session itself are surfaced through <see cref="Completion"/>.
    /// </summary>
    ValueTask<bool> SendPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for one complete raw IPv4/IPv6 packet and returns its byte count, or zero once the session has
    /// completed. The caller supplies a buffer of at least the configured TUN MTU. If <see cref="Completion"/>
    /// faulted the adapter observes the exception there after the zero result.
    /// </summary>
    ValueTask<int> ReceivePacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
}

/// <summary>Factory supplied by the latest client runtime; the adapter passes only local inputs.</summary>
public interface IRawIpTunnelClientFactory
{
    /// <summary>Creates a session that is not started until <see cref="IRawIpTunnelClient.StartAsync"/> is called.</summary>
    IRawIpTunnelClient Create(RawIpTunnelClientOptions options);
}
