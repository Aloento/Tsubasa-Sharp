using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Android.OS;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Core.Tunneling;
using TsubasaSharp.Crypto;
using OperationCanceledException = System.OperationCanceledException;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>Raised before any TUN exists when the native raw-IP session runtime is not installed in the host.</summary>
public sealed class TsubasaVpnEngineUnavailableException : Exception
{
    public TsubasaVpnEngineUnavailableException(string message) : base(message)
    {
    }
}

/// <summary>
/// Android engine factory for the Layer 3 raw-IP tunnel. It reads the active client profile and local
/// password source, derives the relay PSK in memory, and asks the registered native runtime factory
/// for a raw-IP session before the platform TUN exists. The runtime owns transport protection.
/// </summary>
public sealed class TsubasaVpnAndroidEngineFactory : ITsubasaVpnEngineFactory
{
    /// <inheritdoc />
    public async Task<ITsubasaVpnEngine?> CreateAsync(TsubasaVpnEngineContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        TsubasaVpnOptions options = context.Options;
        options.Validate();

        ClientProfileActiveState active;
        try
        {
            var catalog = new ClientProfileCatalog(AppPaths.ProfilesDirectory);
            active = await catalog.GetActiveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new TsubasaVpnConfigurationException("The active client profile could not be read.");
        }

        if (active.Status == ClientProfileActiveStatus.None)
            return null;
        if (!active.IsActive || active.Profile is not { } profile)
            throw new TsubasaVpnConfigurationException("The active client profile is missing or invalid.");
        try
        {
            TsubasaVpnTunnelPlanner.ValidateProfile(profile);
        }
        catch (ClientProfileValidationException ex)
        {
            throw new TsubasaVpnConfigurationException("The active client profile is invalid (" + ex.Field + ").");
        }

        // Auto and Udp both map to the neutral UDP transport. FakeTcp and UpstreamStreams are rejected
        // by ValidateProfile before a profile-tuned runtime factory can be requested.
        IRawIpTunnelClientFactory tunnelFactory = TsubasaVpnAndroidHost.ResolveTunnelClientFactory(context, profile)
            ?? throw new TsubasaVpnEngineUnavailableException(
                "The native raw-IP tunnel runtime is not registered on Android. Install a client runtime factory before starting the VPN.");

        string? password = TsubasaVpnAndroidHost.ResolvePassword(active.Id, profile);
        if (string.IsNullOrEmpty(password))
            throw new TsubasaVpnConfigurationException("No password is available for the active client profile.");

        IPAddress relayAddress = await ResolveRelayAddressAsync(profile, cancellationToken).ConfigureAwait(false);
        TunnelInterfacePlan plan = TsubasaVpnTunnelPlanner.Create(options, new[] { relayAddress });
        byte[] psk = PasswordKeyDerivation.DerivePsk(password);
        IRawIpTunnelClient? client = null;
        try
        {
            RawIpTunnelClientOptions clientOptions = TsubasaVpnTunnelPlanner.CreateClientOptions(
                plan, relayAddress, profile.ServerPort, psk);
            client = tunnelFactory.Create(clientOptions)
                ?? throw new InvalidOperationException("The native raw-IP tunnel factory returned no session.");
            await client.StartAsync(cancellationToken).ConfigureAwait(false);
            if (!client.IsActive || client.Completion.IsCompleted)
                throw new IOException("The native raw-IP tunnel session stopped during startup.");

            var engine = new TsubasaVpnAndroidEngine(context, plan, client, psk);
            engine.StartCompletionObserver();
            client = null;
            psk = null!;
            return engine;
        }
        catch
        {
            if (client is not null)
            {
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
            CryptographicOperations.ZeroMemory(psk);
            throw;
        }
    }

    private static async Task<IPAddress> ResolveRelayAddressAsync(ClientProfile profile, CancellationToken cancellationToken)
    {
        // Resolution happens before the TUN is established, so the bootstrap query cannot be captured
        // by our own VPN. After Running, the protected runtime transport reaches the resolved endpoint.
        if (IPAddress.TryParse(profile.ServerHost, out IPAddress? literal))
        {
            IPAddress normalized = literal.IsIPv4MappedToIPv6 ? literal.MapToIPv4() : literal;
            if (normalized.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
                (normalized.AddressFamily == AddressFamily.InterNetworkV6 && normalized.ScopeId != 0))
                throw new TsubasaVpnConfigurationException("The relay server must use an IPv4 or IPv6 address.");
            return normalized;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await System.Net.Dns.GetHostAddressesAsync(profile.ServerHost, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or IOException)
        {
            throw new TsubasaVpnConfigurationException("The relay server address could not be resolved.");
        }
        IPAddress? ipv6 = null;
        foreach (IPAddress raw in addresses)
        {
            IPAddress address = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return address;
            if (ipv6 is null && address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0)
                ipv6 = address;
        }
        if (ipv6 is not null)
            return ipv6;
        throw new TsubasaVpnConfigurationException("The relay server must resolve to an IPv4 or IPv6 address.");
    }
}

internal sealed class TsubasaVpnAndroidEngine : ITsubasaVpnEngine
{
    private readonly TsubasaVpnEngineContext _context;
    private readonly TunnelInterfacePlan _plan;
    private IRawIpTunnelClient? _client;
    private byte[]? _psk;
    private TsubasaVpnAndroidTunDevice? _device;
    private CancellationTokenSource? _pumpCancellation;
    private Task? _devicePump;
    private Task? _clientPump;
    private Task? _statusPump;
    private long _packetsToTunnel;
    private long _packetsFromTunnel;
    private long _bytesToTunnel;
    private long _bytesFromTunnel;
    private long _localDrops;
    private int _ready;
    private int _attached;
    private int _disposed;

    public TsubasaVpnAndroidEngine(TsubasaVpnEngineContext context, TunnelInterfacePlan plan, IRawIpTunnelClient client, byte[] psk)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _psk = psk ?? throw new ArgumentNullException(nameof(psk));
    }

    public TunnelInterfacePlan Plan => _plan;

    public bool IsReady => Volatile.Read(ref _ready) == 1 && Volatile.Read(ref _disposed) == 0;

    public ClientTunnelStatus? TunnelStatus
    {
        get
        {
            IRawIpTunnelClient? client = Volatile.Read(ref _client);
            if (client is null)
                return null;
            bool active = IsReady && client.IsActive;
            return _plan.ToClientStatus(CurrentCounters(), active);
        }
    }

    internal void StartCompletionObserver()
    {
        IRawIpTunnelClient client = Volatile.Read(ref _client) ?? throw new InvalidOperationException("The tunnel session is not available.");
        _ = ObserveCompletionAsync(client.Completion);
    }

    public async Task AttachAsync(TsubasaVpnTunnel tunnel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tunnel);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _attached, 1) != 0)
            throw new InvalidOperationException("The Android VPN engine can be attached only once.");

        IRawIpTunnelClient client = Volatile.Read(ref _client) ?? throw new InvalidOperationException("The native raw-IP session is not prepared.");
        ParcelFileDescriptor? readDescriptor = null;
        ParcelFileDescriptor? writeDescriptor = null;
        try
        {
            // The service owns the original descriptor. The device gets private duplicates so the
            // service can close its own descriptor without invalidating an in-flight poll.
            readDescriptor = tunnel.Descriptor.Dup() ?? throw new IOException("Android could not duplicate the TUN read descriptor.");
            writeDescriptor = tunnel.Descriptor.Dup() ?? throw new IOException("Android could not duplicate the TUN write descriptor.");
            TsubasaVpnAndroidTunDevice device = TsubasaVpnAndroidTunDevice.Create(readDescriptor, writeDescriptor);
            readDescriptor = null;
            writeDescriptor = null;
            _device = device;

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Interlocked.Exchange(ref _pumpCancellation, cancellation)?.Dispose();
            CancellationToken token = cancellation.Token;
            _devicePump = Task.Run(() => PumpDeviceToClientAsync(device, client, token), CancellationToken.None);
            _clientPump = Task.Run(() => PumpClientToDeviceAsync(device, client, token), CancellationToken.None);
            _statusPump = Task.Run(() => PublishStatusAsync(token), CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _ready, 1);
            if (TunnelStatus is { } status)
                _context.ReportTunnelStatus(status);
            await Task.CompletedTask.ConfigureAwait(false);
        }
        catch
        {
            Volatile.Write(ref _ready, 0);
            try
            {
                readDescriptor?.Close();
            }
            catch (Exception)
            {
            }
            try
            {
                writeDescriptor?.Close();
            }
            catch (Exception)
            {
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Volatile.Write(ref _ready, 0);
        try
        {
            // Run async shutdown on a free thread so a UI-thread caller cannot deadlock on captured context.
            Task.Run(DisposeCoreAsync).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }
    }

    private TunnelPacketCounters CurrentCounters() => new(
        Volatile.Read(ref _packetsToTunnel),
        Volatile.Read(ref _packetsFromTunnel),
        Volatile.Read(ref _bytesToTunnel),
        Volatile.Read(ref _bytesFromTunnel),
        Volatile.Read(ref _localDrops));

    private async Task PumpDeviceToClientAsync(TsubasaVpnAndroidTunDevice device, IRawIpTunnelClient client, CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new byte[_plan.Mtu];
            while (!cancellationToken.IsCancellationRequested)
            {
                int count = await device.ReadPacketAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    ReportUnexpectedStop();
                    return;
                }
                if (count < 0)
                {
                    Interlocked.Increment(ref _localDrops);
                    continue;
                }
                ReadOnlyMemory<byte> packet = buffer.AsMemory(0, count);
                if (!TsubasaVpnTunnelPlanner.ShouldForwardPacket(_plan, packet.Span))
                {
                    Interlocked.Increment(ref _localDrops);
                    continue;
                }
                if (!await client.SendPacketAsync(packet, cancellationToken).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref _localDrops);
                    continue;
                }
                Interlocked.Increment(ref _packetsToTunnel);
                Interlocked.Add(ref _bytesToTunnel, count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            ReportUnexpectedStop();
        }
    }

    private async Task PumpClientToDeviceAsync(TsubasaVpnAndroidTunDevice device, IRawIpTunnelClient client, CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new byte[_plan.Mtu];
            while (!cancellationToken.IsCancellationRequested)
            {
                int count = await client.ReceivePacketAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count <= 0)
                {
                    ReportUnexpectedStop();
                    return;
                }
                ReadOnlyMemory<byte> packet = buffer.AsMemory(0, count);
                if (!TsubasaVpnTunnelPlanner.ShouldForwardPacket(_plan, packet.Span))
                {
                    Interlocked.Increment(ref _localDrops);
                    continue;
                }
                await device.WritePacketAsync(packet, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _packetsFromTunnel);
                Interlocked.Add(ref _bytesFromTunnel, count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            ReportUnexpectedStop();
        }
    }

    private async Task PublishStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                if (TunnelStatus is { } status)
                    _context.ReportTunnelStatus(status);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ObserveCompletionAsync(Task completion)
    {
        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        ReportUnexpectedStop();
    }

    private void ReportUnexpectedStop()
    {
        if (Volatile.Read(ref _disposed) == 0)
            _context.ReportFault();
    }

    private async Task DisposeCoreAsync()
    {
        CancellationTokenSource? cancellation = Interlocked.Exchange(ref _pumpCancellation, null);
        if (cancellation is not null)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (Exception)
            {
            }
        }

        IRawIpTunnelClient? client = Interlocked.Exchange(ref _client, null);
        if (client is not null)
        {
            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        TsubasaVpnAndroidTunDevice? device = Interlocked.Exchange(ref _device, null);
        if (device is not null)
        {
            try
            {
                await device.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        Task?[] pumps = [Interlocked.Exchange(ref _devicePump, null), Interlocked.Exchange(ref _clientPump, null), Interlocked.Exchange(ref _statusPump, null)];
        try
        {
            await Task.WhenAll(pumps.OfType<Task>()).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        cancellation?.Dispose();
        byte[]? psk = Interlocked.Exchange(ref _psk, null);
        if (psk is not null)
            CryptographicOperations.ZeroMemory(psk);
    }
}
