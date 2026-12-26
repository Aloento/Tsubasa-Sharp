using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Relay;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>Maps the active client profile's relay options onto the Android tunnel's local UDP shim.</summary>
internal static class TsubasaVpnAndroidRelayOptions
{
    internal static RelayStreamClientOptions Create(ClientProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Carrier == CarrierSelectionMode.FakeTcp)
            throw new TsubasaVpnConfigurationException("The Android VPN engine does not support the fake-TCP carrier; use udp or auto.");

        return new RelayStreamClientOptions
        {
            // The shim only forwards UDP, so Auto is pinned to its UDP preference instead of probing fake-TCP.
            Carrier = profile.Carrier == CarrierSelectionMode.Auto ? CarrierSelectionMode.Udp : profile.Carrier,
            UseUpstreamStreams = profile.UpstreamStreams,
            LookName = profile.LookName,
        };
    }
}
