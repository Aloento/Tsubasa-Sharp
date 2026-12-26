using System.Net;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Tun;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>
/// One established Layer 3 tunnel client: the authenticated relay client, its reserved TSLV/1
/// stream and the negotiated session. The connection is created before OS tunnel state is applied
/// so the caller can use <see cref="NegotiatedMtu"/> and <see cref="Ipv6Negotiated"/> for the
/// platform request. <see cref="PumpAsync"/> then exchanges whole IP packets with the TUN device.
/// </summary>
public sealed class L3VpnClientConnection : IAsyncDisposable
{
    private readonly RelayStreamClient? _relay;
    private readonly Stream _stream;
    private readonly L3VpnClientSession _session;
    private readonly L3VpnDatagramSessionTransport? _transport;
    private readonly int _maxPacketBytes;
    private int _pumping;
    private int _disposed;
    private long _packetsToRelay;
    private long _packetsFromRelay;
    private long _bytesToRelay;
    private long _bytesFromRelay;
    private long _localDrops;

    private L3VpnClientConnection(
        RelayStreamClient? relay, Stream stream, L3VpnClientSession session,
        int maxPacketBytes, IPAddress? offeredIPv6, L3VpnIpv6Mode ipv6Mode,
        L3VpnDatagramSessionTransport? transport = null)
    {
        _relay = relay;
        _stream = stream;
        _session = session;
        _transport = transport;
        _maxPacketBytes = Math.Min(maxPacketBytes, session.MaxPacketBytes);
        OfferedIPv6Address = offeredIPv6;
        Ipv6Mode = ipv6Mode;
    }

    /// <summary>The negotiated TSLV/1 session. Callers must not read from or write to it concurrently with <see cref="PumpAsync"/>.</summary>
    public L3VpnClientSession Session => _session;
    public IPAddress IPv4Address => _session.IPv4Address;
    public IPAddress? IPv6Address => _session.IPv6Address;
    /// <summary>True only when the server acknowledged the offered IPv6 identity.</summary>
    public bool Ipv6Negotiated => _session.Ipv6Negotiated;
    /// <summary>The IPv6 identity offered before negotiation, also when a legacy server forced an IPv4-only retry.</summary>
    public IPAddress? OfferedIPv6Address { get; }
    public L3VpnIpv6Mode Ipv6Mode { get; }
    /// <summary>True when IPv6 was offered but not granted by the gateway. The host then installs the IPv6 leak block.</summary>
    public bool Ipv6Denied => Ipv6Mode != L3VpnIpv6Mode.Disabled && OfferedIPv6Address is not null && !Ipv6Negotiated;
    /// <summary>True while <see cref="PumpAsync"/> is exchanging packets.</summary>
    public bool IsPumping => Volatile.Read(ref _pumping) != 0;
    public int NegotiatedMtu => _session.Mtu;
    /// <summary>Effective packet ceiling: the smaller of the configured limit and the negotiated server limit.</summary>
    public int MaxPacketBytes => _maxPacketBytes;
    public long PacketsToRelay => Interlocked.Read(ref _packetsToRelay);
    public long PacketsFromRelay => Interlocked.Read(ref _packetsFromRelay);
    public long BytesToRelay => Interlocked.Read(ref _bytesToRelay);
    public long BytesFromRelay => Interlocked.Read(ref _bytesFromRelay);
    public long LocalDrops => Interlocked.Read(ref _localDrops);

    /// <summary>Prefix length for the default IPv4 client identity (10.111.222.0/24).</summary>
    public const int DefaultIpv4PrefixLength = 24;
    /// <summary>Prefix length for the default IPv6 client identity (fd74:7375:6261::/64).</summary>
    public const int DefaultIpv6PrefixLength = 64;
    /// <summary>IPv4 in-tunnel DNS server: the default gateway sink address, reached through the TUN.</summary>
    public static IPAddress InTunnelDnsIPv4 { get; } = IPAddress.Parse("10.111.222.2");
    /// <summary>IPv6 in-tunnel DNS server: the default gateway sink address, reached through the TUN.</summary>
    public static IPAddress InTunnelDnsIPv6 { get; } = IPAddress.Parse("fd74:7375:6261::2");
    /// <summary>IPv4 DNS server to program into the OS tunnel settings.</summary>
    public IPAddress DnsServerIPv4 => InTunnelDnsIPv4;
    /// <summary>IPv6 DNS server, null unless the gateway granted IPv6.</summary>
    public IPAddress? DnsServerIPv6 => Ipv6Negotiated ? InTunnelDnsIPv6 : null;

    /// <summary>
    /// Opens an authenticated relay client and its Layer 3 stream (through <paramref name="relayFactory"/>),
    /// then performs the TSLV/1 hello. In <see cref="L3VpnIpv6Mode.Auto"/> mode an older gateway that
    /// rejects the optional-IPv6 hello flags is retried once with an IPv4-only hello so that existing
    /// servers remain usable; the returned connection then reports <see cref="Ipv6Negotiated"/> as false.
    /// The factory and stream are owned by the returned connection, or disposed before an exception propagates.
    /// </summary>
    public static async ValueTask<L3VpnClientConnection> ConnectAsync(
        Func<CancellationToken, ValueTask<RelayStreamClient>> relayFactory,
        L3VpnTunnelOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relayFactory);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        L3VpnClientOptions client = options.Client;
        try
        {
            return await ConnectOnceAsync(relayFactory, client, options.MaxPacketBytes, client.IPv6Address, client.Ipv6Mode, cancellationToken).ConfigureAwait(false);
        }
        catch (L3VpnRejectedException ex) when (client.Ipv6Mode == L3VpnIpv6Mode.Auto
            && client.IPv6Address is not null
            && ex.Code is L3VpnRejectCode.InvalidHandshake or L3VpnRejectCode.AddressNotAllowed)
        {
            // Gateways predating optional IPv6 reject the new hello flag bits as an invalid handshake.
            // Retry once with the original IPv4-only hello; a second refusal is reported unchanged.
            var fallback = new L3VpnClientOptions
            {
                IPv4Address = client.IPv4Address,
                IPv6Address = null,
                Ipv6Mode = L3VpnIpv6Mode.Disabled,
                Mtu = client.Mtu,
            };
            return await ConnectOnceAsync(relayFactory, fallback, options.MaxPacketBytes, client.IPv6Address, client.Ipv6Mode, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Opens a Layer 3 connection whose control handshake stays on <see cref="L3VpnDatagramSessionTransport.ControlStream"/>
    /// and whose raw IP packets are exchanged as whole datagrams over
    /// <see cref="L3VpnDatagramSessionTransport.Packets"/>. This is the transport-neutral entry point
    /// for the resilient relay datagram rail: the factory returns an already opened transport (for
    /// example from the authenticated relay client), and the returned connection owns and disposes it
    /// together with its optional <see cref="L3VpnDatagramSessionTransport.Owner"/>. There is no legacy
    /// retry on this path because only gateways that negotiated the datagram capability serve it.
    /// </summary>
    public static async ValueTask<L3VpnClientConnection> ConnectAsync(
        Func<CancellationToken, ValueTask<L3VpnDatagramSessionTransport>> transportFactory,
        L3VpnTunnelOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transportFactory);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        L3VpnClientOptions client = options.Client;
        L3VpnDatagramSessionTransport? transport = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            transport = await transportFactory(cancellationToken).ConfigureAwait(false);
            if (transport is null || transport.ControlStream is null || transport.Packets is null)
                throw new InvalidOperationException("The datagram transport factory returned no control stream or packet channel.");
            L3VpnClientSession session = await L3VpnClientSession.ConnectAsync(transport.ControlStream, transport.Packets, client, cancellationToken).ConfigureAwait(false);
            return new L3VpnClientConnection(null, transport.ControlStream, session, options.MaxPacketBytes, client.IPv6Address, client.Ipv6Mode, transport);
        }
        catch
        {
            if (transport is not null)
            {
                try { await transport.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            throw;
        }
    }

    private static async ValueTask<L3VpnClientConnection> ConnectOnceAsync(
        Func<CancellationToken, ValueTask<RelayStreamClient>> relayFactory,
        L3VpnClientOptions client, int maxPacketBytes, IPAddress? offeredIPv6, L3VpnIpv6Mode mode,
        CancellationToken cancellationToken)
    {
        RelayStreamClient? relay = null;
        Stream? stream = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            relay = await relayFactory(cancellationToken).ConfigureAwait(false);
            stream = await relay.OpenL3VpnAsync(cancellationToken).ConfigureAwait(false);
            L3VpnClientSession session = await L3VpnClientSession.ConnectAsync(stream, client, cancellationToken).ConfigureAwait(false);
            return new L3VpnClientConnection(relay, stream, session, maxPacketBytes, offeredIPv6, mode);
        }
        catch
        {
            if (stream is not null)
            {
                try { await stream.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            if (relay is not null)
            {
                try { await relay.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            throw;
        }
    }

    /// <summary>
    /// Exchanges raw IP packets between <paramref name="device"/> and the negotiated stream until
    /// cancellation, device closure or peer bye. Packets rejected locally by the session (for example
    /// IPv6 packets after the gateway denied IPv6) are counted as drops and never written to the relay.
    /// Returns normally when either direction ends first. Does not dispose the connection.
    /// </summary>
    public async Task PumpAsync(ITunDevice device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _pumping, 1) != 0)
            throw new InvalidOperationException("The Layer 3 connection is already pumping.");
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task upload = PumpDeviceToSessionAsync(device, linked.Token);
            Task download = PumpSessionToDeviceAsync(device, linked.Token);
            Task first = await Task.WhenAny(upload, download).ConfigureAwait(false);
            bool sendBye = ReferenceEquals(first, upload) && upload.IsCompletedSuccessfully;
            await linked.CancelAsync().ConfigureAwait(false);
            if (sendBye)
                await TunDataPlane.CloseL3VpnSessionBestEffortAsync(_session).ConfigureAwait(false);
            try
            {
                await Task.WhenAll(upload, download).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested)
            {
                // One direction ended normally; the paired pump was cancelled by this loop.
            }
        }
        finally
        {
            Volatile.Write(ref _pumping, 0);
        }
    }

    private async Task PumpDeviceToSessionAsync(ITunDevice device, CancellationToken cancellationToken)
    {
        var buffer = new byte[_maxPacketBytes];
        while (true)
        {
            int read = await device.ReadPacketAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return;
            if (read < 0)
            {
                Interlocked.Increment(ref _localDrops);
                continue;
            }
            bool accepted = await _session.SendPacketAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (!accepted)
            {
                Interlocked.Increment(ref _localDrops);
                continue;
            }
            Interlocked.Increment(ref _packetsToRelay);
            Interlocked.Add(ref _bytesToRelay, read);
        }
    }

    private async Task PumpSessionToDeviceAsync(ITunDevice device, CancellationToken cancellationToken)
    {
        while (true)
        {
            byte[]? packet = await _session.ReadPacketAsync(cancellationToken).ConfigureAwait(false);
            if (packet is null)
                return;
            if (packet.Length > _maxPacketBytes)
            {
                Interlocked.Increment(ref _localDrops);
                continue;
            }
            await device.WritePacketAsync(packet, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _packetsFromRelay);
            Interlocked.Add(ref _bytesFromRelay, packet.Length);
        }
    }

    /// <summary>Best-effort bye, then disposes the stream and the relay client. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { await TunDataPlane.CloseL3VpnSessionBestEffortAsync(_session).ConfigureAwait(false); }
        catch (Exception) { }
        if (_transport is not null)
        {
            try { await _transport.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            return;
        }
        try { await _stream.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        try { await _relay!.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
    }
}
