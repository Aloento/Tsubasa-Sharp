using System.Net;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Core.Tunneling;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>Pure mapping from local Android settings and profile constraints to the shared Layer 3 contract.</summary>
internal static class TsubasaVpnTunnelPlanner
{
    /// <summary>Builds the local interface plan, excluding only the resolved server endpoint from capture.</summary>
    public static TunnelInterfacePlan Create(TsubasaVpnOptions options, IReadOnlyList<IPAddress> serverAddresses)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(serverAddresses);
        options.Validate();
        string tunAddr = $"{options.Ipv4Address}/{options.Ipv4PrefixLength},{options.Ipv6Address}/{options.Ipv6PrefixLength}";
        try
        {
            return TunnelInterfacePlanner.Create(new TunnelInterfaceRequest
            {
                TunAddr = tunAddr,
                Ipv6Enabled = options.EnableIpv6,
                TunMtu = options.Mtu,
                ServerAddresses = serverAddresses,
                DnsServers = Array.Empty<IPAddress>(),
            });
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or ArgumentOutOfRangeException)
        {
            throw new TsubasaVpnConfigurationException("The Android tunnel interface settings are invalid: " + ex.Message);
        }
    }

    /// <summary>Creates the adapter-owned inputs for the native raw-IP runtime using UDP transport.</summary>
    public static RawIpTunnelClientOptions CreateClientOptions(
        TunnelInterfacePlan plan,
        IPAddress serverAddress,
        int serverPort,
        ReadOnlyMemory<byte> psk)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(serverAddress);
        try
        {
            return RawIpTunnelClientOptions.FromPlan(plan, new[] { new IPEndPoint(serverAddress, serverPort) }, psk);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            throw new TsubasaVpnConfigurationException("The Android raw-IP tunnel settings are invalid: " + ex.Message);
        }
    }

    /// <summary>Rejects profile options that the mobile UDP raw-IP runtime does not implement, before opening a session.</summary>
    public static void ValidateProfile(ClientProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        if (profile.Carrier == CarrierSelectionMode.FakeTcp)
            throw new TsubasaVpnConfigurationException("The Android raw-IP tunnel does not support the fake-TCP carrier. Select Auto or UDP in the profile.");
        if (profile.UpstreamStreams)
            throw new TsubasaVpnConfigurationException("The Android raw-IP tunnel does not support upstream proxy streams. Disable upstream streams in the profile and try again.");
    }

    /// <summary>Returns false for locally blocked IPv6 and anything that is not an IPv4 or IPv6 packet.</summary>
    public static bool ShouldForwardPacket(TunnelInterfacePlan plan, ReadOnlySpan<byte> packet)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (packet.Length == 0)
            return false;
        int version = packet[0] >> 4;
        if (version == 4)
            return packet.Length >= 20;
        if (version == 6)
            return plan.Ipv6Enabled && packet.Length >= 40;
        return false;
    }
}
