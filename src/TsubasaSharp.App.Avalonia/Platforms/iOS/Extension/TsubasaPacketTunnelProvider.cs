using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Foundation;
using NetworkExtension;
using ObjCRuntime;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS.Extension;

/// <summary>
/// Packet-tunnel provider started by iOS for the TsubasaSharp VPN configuration. It is the principal class
/// named by <c>NSExtensionPrincipalClass</c> in the extension's Info.plist, so the name passed to
/// <see cref="RegisterAttribute"/> must stay exactly <c>TsubasaPacketTunnelProvider</c>.
/// </summary>
/// <remarks>
/// The provider reads the non-secret profile configuration from the NETunnelProviderProtocol and the
/// host-derived session PSK from the shared App Group keychain. It runs the raw-IP client in-process; there
/// is no desktop host, no local proxy and no password in preferences. iOS starts this extension only when
/// the app's NETunnelProviderManager configuration is authorized by a provisioning profile that carries the
/// Network Extension packet-tunnel-provider entitlement and the App Group; an ad-hoc signed build cannot
/// start it, even though the code path is complete.
/// </remarks>
// The class is only referenced from the extension's Info.plist, so ask the linker to keep it and its overrides.
[Register("TsubasaPacketTunnelProvider")]
[Preserve(AllMembers = true)]
public sealed class TsubasaPacketTunnelProvider : NEPacketTunnelProvider
{
    private static readonly TimeSpan PendingStartDisposalTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TunnelStatusPublishInterval = TimeSpan.FromMilliseconds(500);

    private readonly object _gate = new();
    private long _generation;
    private CancellationTokenSource? _startCancellation;
    private Task? _startTask;
    private IosTunnelSession? _active;

    /// <inheritdoc />
    public override void StartTunnel(NSDictionary<NSString, NSObject>? options, Action<NSError> completionHandler)
    {
        ArgumentNullException.ThrowIfNull(completionHandler);
        var cancellation = new CancellationTokenSource();
        long generation;
        CancellationTokenSource? previous;
        lock (_gate)
        {
            generation = ++_generation;
            previous = _startCancellation;
            _startCancellation = cancellation;
            _startTask = null;
        }

        CancelQuietly(previous);
        Task task = StartTunnelCoreAsync(generation, cancellation, completionHandler);
        lock (_gate)
        {
            // Kept so StopTunnel can bound how long it waits for this in-flight start to unwind.
            if (ReferenceEquals(_startCancellation, cancellation))
                _startTask = task;
        }
    }

    /// <inheritdoc />
    public override void StopTunnel(NEProviderStopReason reason, Action completionHandler)
    {
        ArgumentNullException.ThrowIfNull(completionHandler);
        IosTunnelSession? session;
        CancellationTokenSource? pendingStart;
        Task? startTask;
        lock (_gate)
        {
            _generation++;
            session = _active;
            _active = null;
            pendingStart = _startCancellation;
            startTask = _startTask;
        }

        // Cancelling the in-flight start makes StartTunnelCoreAsync dispose its own uncommitted session; the
        // generation bump above also prevents any late commit after this stop. A committed session is owned
        // by StopTunnel from here on and is disposed below, which also tears down the running tunnel.
        CancelQuietly(pendingStart);
        IosTunnelStatusDefaults.Clear();
        _ = StopTunnelCoreAsync(session, startTask, completionHandler);
    }

    private async Task StartTunnelCoreAsync(long generation, CancellationTokenSource cancellation, Action<NSError> completionHandler)
    {
        CancellationToken ct = cancellation.Token;
        IosTunnelSession? session = null;
        IosTunnelSession? committed = null;
        IosTunnelSession? previous = null;
        byte[]? sessionKey = null;
        NSError? failure = null;
        try
        {
            lock (_gate)
            {
                previous = _active;
                _active = null;
            }
            if (previous is not null)
            {
                try { await previous.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            ThrowIfCancelled(generation, ct);
            IosTunnelStatusDefaults.Clear();

            IosTunnelConfiguration configuration = ReadConfiguration();
            sessionKey = ReadSessionKey(configuration.ProfileId);
            ThrowIfCancelled(generation, ct);

            IPAddress relayAddress = await ResolveRelayAddressAsync(configuration.ServerHost, ct).ConfigureAwait(false);
            ThrowIfCancelled(generation, ct);

            IRawIpTunnelClientFactory factory = IosTunnelClientRegistry.ResolveFactory(configuration)
                ?? throw new IosTunnelSetupException(IosTunnelErrorCodes.RuntimeUnavailable, "The Layer 3 tunnel runtime is not available in this extension build.");
            session = IosTunnelSession.Create(configuration, sessionKey, relayAddress, PacketFlow, factory);
            sessionKey = null;
            await session.StartAsync(ct).ConfigureAwait(false);
            ThrowIfCancelled(generation, ct);
            await SetTunnelNetworkSettingsAsync(session.Settings).ConfigureAwait(false);
            ThrowIfCancelled(generation, ct);
            session.StartForwarding();
            if (!session.IsActive || session.Completion.IsCompleted)
                throw new IosTunnelSetupException(IosTunnelErrorCodes.DataPlane, "The Layer 3 tunnel data plane stopped during startup.");

            lock (_gate)
            {
                if (generation != _generation)
                    throw new OperationCanceledException("The tunnel start was superseded by a stop request.");
                _active = session;
                committed = session;
                session = null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || IsStale(generation))
        {
            failure = CreateError(IosTunnelErrorCodes.StoppedDuringStart, "The tunnel start was cancelled.");
        }
        catch (IosTunnelSetupException ex)
        {
            failure = CreateError(ex.Code, ex.Message);
        }
        catch (NSErrorException)
        {
            failure = CreateError(IosTunnelErrorCodes.NetworkSettings, "iOS rejected the tunnel network settings.");
        }
        catch (Exception)
        {
            failure = CreateError(IosTunnelErrorCodes.DataPlane, "The Layer 3 tunnel could not be started.");
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            if (sessionKey is not null)
                CryptographicOperations.ZeroMemory(sessionKey);
            lock (_gate)
            {
                if (ReferenceEquals(_startCancellation, cancellation))
                    _startCancellation = null;
            }
            cancellation.Dispose();
        }

        if (committed is not null)
        {
            PublishStatus(committed);
            try { completionHandler(null!); } catch (Exception) { }
            _ = MonitorCompletionAsync(committed);
        }
        else
        {
            try { completionHandler(failure ?? CreateError(IosTunnelErrorCodes.DataPlane, "The tunnel could not be started.")); } catch (Exception) { }
        }
    }

    private async Task StopTunnelCoreAsync(IosTunnelSession? session, Task? startTask, Action completionHandler)
    {
        try
        {
            if (startTask is not null)
            {
                try { await Task.WhenAny(startTask, Task.Delay(PendingStartDisposalTimeout)).ConfigureAwait(false); } catch (Exception) { }
            }
            if (session is not null)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
        }
        finally
        {
            try { completionHandler(); } catch (Exception) { }
        }
    }

    private async Task MonitorCompletionAsync(IosTunnelSession session)
    {
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    if (!ReferenceEquals(_active, session))
                        return;
                }
                PublishStatus(session);
                if (session.Completion.IsCompleted)
                    break;
                await Task.WhenAny(session.Completion, Task.Delay(TunnelStatusPublishInterval)).ConfigureAwait(false);
            }
            try { await session.Completion.ConfigureAwait(false); } catch (Exception) { }
        }
        catch (Exception)
        {
        }

        bool unexpected;
        lock (_gate)
        {
            unexpected = ReferenceEquals(_active, session);
            if (unexpected)
                _active = null;
        }

        if (!unexpected)
            return;

        IosTunnelStatusDefaults.Clear();
        // Release the packet flow, client and key material before reporting the failure.
        try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }

        // The data plane ended while this provider still owned the session (not via StopTunnel): tell iOS the
        // tunnel failed so it does not present a connected tunnel that no longer carries traffic.
        try
        {
            CancelTunnel(CreateError(IosTunnelErrorCodes.DataPlaneStopped, "The Layer 3 tunnel stopped unexpectedly."));
        }
        catch (Exception)
        {
        }
    }

    private IosTunnelConfiguration ReadConfiguration()
    {
        if (ProtocolConfiguration is not NETunnelProviderProtocol protocol)
            throw new IosTunnelSetupException(IosTunnelErrorCodes.Configuration, "The tunnel protocol configuration is missing.");
        NSDictionary<NSString, NSObject>? providerConfiguration = protocol.ProviderConfiguration;
        if (providerConfiguration is null)
            throw new IosTunnelSetupException(IosTunnelErrorCodes.Configuration, "The tunnel configuration is missing.");

        NSObject? value = providerConfiguration[new NSString(IosTunnelConstants.ProviderConfigurationKey)];
        string? json = (value as NSString)?.ToString();
        if (!IosTunnelConfiguration.TryParse(json, out IosTunnelConfiguration? configuration, out _) || configuration is null)
            throw new IosTunnelSetupException(IosTunnelErrorCodes.Configuration, "The tunnel configuration is invalid.");
        return configuration;
    }

    private static byte[] ReadSessionKey(string profileId)
    {
        try
        {
            byte[]? psk = IosTunnelSecretStore.TryRead(profileId);
            if (psk is null || psk.Length != 32)
            {
                if (psk is not null)
                    CryptographicOperations.ZeroMemory(psk);
                throw new IosTunnelSetupException(IosTunnelErrorCodes.SessionKeyMissing, "The tunnel session key is not available in the shared keychain. Start the connection again.");
            }
            return psk;
        }
        catch (IosKeychainException ex)
        {
            throw new IosTunnelSetupException(IosTunnelErrorCodes.Keychain, "The tunnel session key could not be read from the shared keychain (" + ex.Status + ").");
        }
    }

    private static void PublishStatus(IosTunnelSession session)
    {
        try
        {
            IosTunnelStatusDefaults.Publish(session.ProfileId, session.Status);
        }
        catch (Exception)
        {
        }
    }

    private static async Task<IPAddress> ResolveRelayAddressAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal) && literal is not null)
        {
            IPAddress normalized = literal.IsIPv4MappedToIPv6 ? literal.MapToIPv4() : literal;
            if ((normalized.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) &&
                (normalized.AddressFamily != AddressFamily.InterNetworkV6 || normalized.ScopeId == 0))
                return normalized;
            throw new IosTunnelSetupException(IosTunnelErrorCodes.RelayResolution, "The tunnel relay must be reachable over IPv4 or IPv6.");
        }

        IPAddress[] addresses;
        try
        {
            addresses = await System.Net.Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or IOException or InvalidOperationException)
        {
            throw new IosTunnelSetupException(IosTunnelErrorCodes.RelayResolution, "The tunnel relay address could not be resolved.");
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
        throw new IosTunnelSetupException(IosTunnelErrorCodes.RelayResolution, "The tunnel relay has no IPv4 or IPv6 address.");
    }

    private void ThrowIfCancelled(long generation, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || IsStale(generation))
            throw new OperationCanceledException("The tunnel start was cancelled.");
    }

    private bool IsStale(long generation)
    {
        lock (_gate)
            return generation != _generation;
    }

    private static void CancelQuietly(CancellationTokenSource? source)
    {
        if (source is null)
            return;
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
        }
    }

    private static NSError CreateError(int code, string description)
    {
        using NSString message = new(description);
        using NSDictionary userInfo = NSDictionary.FromObjectAndKey(message, NSError.LocalizedDescriptionKey);
        using NSString domain = new(IosTunnelConstants.ErrorDomain);
        return NSError.FromDomain(domain, code, userInfo);
    }
}
