using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Foundation;
using NetworkExtension;
using TsubasaSharp.Client.Core.Tunneling;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS.Extension;

/// <summary>Error codes used for the NSError handed back to iOS (they are also logged by the system).</summary>
internal static class IosTunnelErrorCodes
{
    internal const int Configuration = 1;
    internal const int SessionKeyMissing = 2;
    internal const int Keychain = 3;
    internal const int RelayResolution = 4;
    internal const int RuntimeUnavailable = 5;
    internal const int NetworkSettings = 6;
    internal const int DataPlane = 7;
    internal const int StoppedDuringStart = 8;
    internal const int DataPlaneStopped = 9;
}

/// <summary>Setup failure carrying an NSError code and a fixed, user-safe description.</summary>
internal sealed class IosTunnelSetupException : Exception
{
    internal IosTunnelSetupException(int code, string message)
        : base(message)
    {
        Code = code;
    }

    internal int Code { get; }
}

/// <summary>
/// One running Layer 3 tunnel inside the Network Extension process. The platform packet flow supplies
/// complete raw IPv4/IPv6 packets to the injected latest raw-IP client session and writes returned packets
/// back unchanged. The neutral planner owns the local interface addresses, MTU, routes, server exclusions
/// and local IPv6 drop policy; this class only projects that plan into Network Extension settings and
/// forwards packets and counters. There is no proxy, DNS interception, fake-IP mapping or rule engine here.
/// </summary>
internal sealed class IosTunnelSession : IAsyncDisposable
{
    private IosPacketTunnelDevice? _device;
    private NEPacketTunnelNetworkSettings? _settings;
    private IRawIpTunnelClient? _client;
    private TunnelInterfacePlan? _plan;
    private byte[]? _psk;
    private string? _profileId;
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _pumpCancellation = new();
    private Task? _toTunnelPump;
    private Task? _fromTunnelPump;
    private long _packetsToTunnel;
    private long _packetsFromTunnel;
    private long _bytesToTunnel;
    private long _bytesFromTunnel;
    private long _localDrops;
    private int _started;
    private int _monitorStarted;
    private int _forwarding;
    private int _disposed;

    private IosTunnelSession()
    {
    }

    internal NEPacketTunnelNetworkSettings Settings =>
        _settings ?? throw new InvalidOperationException("The tunnel session is not built.");

    internal string ProfileId =>
        _profileId ?? throw new InvalidOperationException("The tunnel session is not built.");

    internal TunnelInterfacePlan Plan =>
        _plan ?? throw new InvalidOperationException("The tunnel session is not built.");

    /// <summary>Completes when the client session ends or a local packet pump fails.</summary>
    internal Task Completion => _completion.Task;

    internal bool IsActive => Volatile.Read(ref _disposed) == 0 &&
        Volatile.Read(ref _forwarding) == 1 && _client is { IsActive: true } && !_completion.Task.IsCompleted;

    internal ClientTunnelStatus Status => Plan.ToClientStatus(
        new TunnelPacketCounters(
            Interlocked.Read(ref _packetsToTunnel),
            Interlocked.Read(ref _packetsFromTunnel),
            Interlocked.Read(ref _bytesToTunnel),
            Interlocked.Read(ref _bytesFromTunnel),
            Interlocked.Read(ref _localDrops)),
        IsActive);

    /// <summary>
    /// Builds the local plan, client options, client session and network settings without starting any
    /// transport or reading the packet flow. The returned session owns <paramref name="psk"/> after success;
    /// on failure the caller still owns and zeroes it.
    /// </summary>
    internal static IosTunnelSession Create(
        IosTunnelConfiguration configuration,
        byte[] psk,
        IPAddress relayAddress,
        NEPacketTunnelFlow flow,
        IRawIpTunnelClientFactory factory)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(psk);
        ArgumentNullException.ThrowIfNull(relayAddress);
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(factory);
        if (psk.Length != 32)
            throw new ArgumentException("The derived tunnel session key must be 32 bytes.", nameof(psk));
        if (!configuration.Validate(out _))
            throw new IosTunnelSetupException(IosTunnelErrorCodes.Configuration, "The tunnel configuration is invalid.");

        var session = new IosTunnelSession();
        try
        {
            TunnelInterfacePlan plan = configuration.CreatePlan(new[] { relayAddress });
            var options = RawIpTunnelClientOptions.FromPlan(
                plan,
                new[] { new IPEndPoint(relayAddress, configuration.ServerPort) },
                psk);
            IRawIpTunnelClient client;
            try
            {
                client = factory.Create(options)
                    ?? throw new IosTunnelSetupException(IosTunnelErrorCodes.DataPlane, "The Layer 3 tunnel client could not be created.");
            }
            catch (IosTunnelSetupException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new IosTunnelSetupException(IosTunnelErrorCodes.DataPlane, "The Layer 3 tunnel client could not be created.");
            }
            session._plan = plan;
            session._client = client;
            session._settings = CreateSettings(plan, relayAddress);
            session._device = new IosPacketTunnelDevice(flow);
            session._profileId = configuration.ProfileId;
            session._psk = psk;
            return session;
        }
        catch (IosTunnelSetupException)
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw new IosTunnelSetupException(IosTunnelErrorCodes.Configuration, "The tunnel configuration has invalid local interface settings.");
        }
        catch
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw new IosTunnelSetupException(IosTunnelErrorCodes.DataPlane, "The Layer 3 tunnel client could not be created.");
        }
    }

    private static NEPacketTunnelNetworkSettings CreateSettings(TunnelInterfacePlan plan, IPAddress relayAddress)
    {
        var ipv4 = new NEIPv4Settings(
            new[] { plan.Ipv4Address.Address.ToString() },
            new[] { Ipv4SubnetMask(plan.Ipv4Address.PrefixLength) })
        {
            IncludedRoutes = BuildIpv4Routes(plan.IncludedRoutes),
            ExcludedRoutes = BuildIpv4Routes(plan.ExcludedRoutes),
        };

        TunnelIpAssignment ipv6Assignment = plan.Ipv6Enabled
            ? plan.Ipv6Address ?? throw new InvalidOperationException("An active IPv6 plan requires a local address.")
            : plan.Ipv6BlockAddress ?? throw new InvalidOperationException("An inactive IPv6 plan requires a local drop address.");
        var ipv6 = new NEIPv6Settings(
            new[] { ipv6Assignment.Address.ToString() },
            new[] { NSNumber.FromInt32(ipv6Assignment.PrefixLength) })
        {
            IncludedRoutes = BuildIpv6Routes(plan.IncludedRoutes),
            ExcludedRoutes = BuildIpv6Routes(plan.ExcludedRoutes),
        };

        var settings = new NEPacketTunnelNetworkSettings(relayAddress.ToString())
        {
            Mtu = NSNumber.FromInt32(plan.Mtu),
            IPv4Settings = ipv4,
            IPv6Settings = ipv6,
        };
        if (plan.DnsServers.Count > 0)
            settings.DnsSettings = new NEDnsSettings(plan.DnsServers.Select(address => address.ToString()).ToArray());
        return settings;
    }

    private static NEIPv4Route[] BuildIpv4Routes(IReadOnlyList<TunnelCidr> routes)
    {
        var result = new List<NEIPv4Route>();
        foreach (TunnelCidr route in routes)
        {
            if (route.AddressFamily != AddressFamily.InterNetwork)
                continue;
            result.Add(new NEIPv4Route(route.Address.ToString(), Ipv4SubnetMask(route.PrefixLength)));
        }
        return result.ToArray();
    }

    private static NEIPv6Route[] BuildIpv6Routes(IReadOnlyList<TunnelCidr> routes)
    {
        var result = new List<NEIPv6Route>();
        foreach (TunnelCidr route in routes)
        {
            if (route.AddressFamily != AddressFamily.InterNetworkV6)
                continue;
            result.Add(new NEIPv6Route(route.Address.ToString(), NSNumber.FromInt32(route.PrefixLength)));
        }
        return result.ToArray();
    }

    private static string Ipv4SubnetMask(int prefixLength)
    {
        uint mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
        return new IPAddress(new byte[]
        {
            (byte)(mask >> 24), (byte)(mask >> 16), (byte)(mask >> 8), (byte)mask,
        }).ToString();
    }

    /// <summary>
    /// Opens the raw-IP client session and completes its transport setup before the platform interface is
    /// installed. The caller applies <see cref="Settings"/> and then calls <see cref="StartForwarding"/>.
    /// </summary>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The tunnel session has already been started.");
        IRawIpTunnelClient client = _client ?? throw new InvalidOperationException("The tunnel session is not built.");
        try
        {
            await client.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new IosTunnelSetupException(IosTunnelErrorCodes.DataPlane, "The Layer 3 tunnel client could not start.");
        }

        if (!client.IsActive || client.Completion.IsCompleted)
            throw new IosTunnelSetupException(IosTunnelErrorCodes.DataPlane, "The Layer 3 tunnel client stopped during startup.");
        if (Interlocked.Exchange(ref _monitorStarted, 1) == 0)
            _ = MonitorClientCompletionAsync(client);
    }

    /// <summary>Starts reading the installed packet flow and forwarding complete packets in both directions.</summary>
    internal void StartForwarding()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _started) == 0)
            throw new InvalidOperationException("The tunnel session has not been started.");
        if (Interlocked.Exchange(ref _forwarding, 1) != 0)
            throw new InvalidOperationException("The tunnel packet flow has already been started.");
        IRawIpTunnelClient client = _client ?? throw new InvalidOperationException("The tunnel session is not built.");
        IosPacketTunnelDevice device = _device ?? throw new InvalidOperationException("The tunnel session is not built.");
        if (!client.IsActive || _completion.Task.IsCompleted)
            throw new IosTunnelSetupException(IosTunnelErrorCodes.DataPlane, "The Layer 3 tunnel client stopped during startup.");

        CancellationToken cancellationToken = _pumpCancellation.Token;
        device.Start();
        _toTunnelPump = Task.Run(() => RunPumpAsync(token => PumpToTunnelAsync(device, client, token), cancellationToken));
        _fromTunnelPump = Task.Run(() => RunPumpAsync(token => PumpFromTunnelAsync(device, client, token), cancellationToken));
    }

    private async Task MonitorClientCompletionAsync(IRawIpTunnelClient client)
    {
        try
        {
            await client.Completion.ConfigureAwait(false);
            _completion.TrySetResult(true);
        }
        catch (Exception ex)
        {
            _completion.TrySetException(ex);
        }
    }

    private async Task RunPumpAsync(Func<CancellationToken, Task> pump, CancellationToken cancellationToken)
    {
        try
        {
            await pump(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
        }
        catch (Exception ex)
        {
            _completion.TrySetException(ex);
        }
    }

    private async Task PumpToTunnelAsync(IosPacketTunnelDevice device, IRawIpTunnelClient client, CancellationToken cancellationToken)
    {
        TunnelInterfacePlan plan = Plan;
        byte[] buffer = new byte[plan.Mtu];
        while (!cancellationToken.IsCancellationRequested)
        {
            int length = await device.ReadPacketAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                return;
            if (length == 0)
            {
                _completion.TrySetException(new IOException("The packet tunnel flow ended before the session completed."));
                return;
            }
            if (length < 0 || !ShouldForward(plan, buffer.AsSpan(0, length)))
            {
                Interlocked.Increment(ref _localDrops);
                continue;
            }

            bool sent = await client.SendPacketAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            if (!sent)
            {
                Interlocked.Increment(ref _localDrops);
                continue;
            }
            Interlocked.Increment(ref _packetsToTunnel);
            Interlocked.Add(ref _bytesToTunnel, length);
        }
    }

    private async Task PumpFromTunnelAsync(IosPacketTunnelDevice device, IRawIpTunnelClient client, CancellationToken cancellationToken)
    {
        TunnelInterfacePlan plan = Plan;
        byte[] buffer = new byte[plan.Mtu];
        while (!cancellationToken.IsCancellationRequested)
        {
            int length = await client.ReceivePacketAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (length == 0)
                return;
            if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                return;
            if (length < 0 || length > buffer.Length)
            {
                _completion.TrySetException(new IOException("The raw-IP tunnel client returned an invalid packet length."));
                return;
            }
            if (!ShouldForward(plan, buffer.AsSpan(0, length)))
            {
                Interlocked.Increment(ref _localDrops);
                continue;
            }

            await device.WritePacketAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _packetsFromTunnel);
            Interlocked.Add(ref _bytesFromTunnel, length);
        }
    }

    private static bool ShouldForward(TunnelInterfacePlan plan, ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty)
            return false;
        return (packet[0] >> 4) switch
        {
            4 => packet.Length >= 20,
            6 => plan.Ipv6Enabled && packet.Length >= 40,
            _ => false,
        };
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Interlocked.Exchange(ref _forwarding, 0);
        try { _pumpCancellation.Cancel(); } catch (ObjectDisposedException) { }

        IRawIpTunnelClient? client = _client;
        if (client is not null)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
        IosPacketTunnelDevice? device = _device;
        if (device is not null)
        {
            try { await device.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
        Task? toTunnel = _toTunnelPump;
        Task? fromTunnel = _fromTunnelPump;
        if (toTunnel is not null)
        {
            try { await toTunnel.ConfigureAwait(false); } catch (Exception) { }
        }
        if (fromTunnel is not null)
        {
            try { await fromTunnel.ConfigureAwait(false); } catch (Exception) { }
        }

        _client = null;
        _device = null;
        _completion.TrySetResult(true);
        try { _pumpCancellation.Dispose(); } catch (Exception) { }
        byte[]? psk = _psk;
        _psk = null;
        if (psk is not null)
            CryptographicOperations.ZeroMemory(psk);
    }
}
