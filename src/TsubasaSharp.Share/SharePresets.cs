using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Share;

/// <summary>Builds share payloads from the same named presets used by client profiles and server setup.</summary>
public static class SharePresets
{
    /// <summary>Builds a validated share payload for <paramref name="preset"/>; the returned host is canonical.</summary>
    public static ShareProfile Create(
        ClientPreset preset,
        string serverHost,
        int serverPort,
        string password,
        string? name = null,
        CarrierSelectionMode? carrier = null,
        string? lookName = null)
    {
        ClientPresetSettings settings = ClientPresets.Resolve(preset, carrier, lookName);
        var profile = new ShareProfile
        {
            Name = name ?? ClientPresets.DefaultProfileName(preset),
            ServerHost = serverHost,
            ServerPort = serverPort,
            FecGeneration = settings.FecGeneration,
            FecRepairs = settings.FecRepairs,
            Harq = settings.Harq,
            Reorder = settings.Reorder,
            ObfsPrefix = settings.ObfsPrefix,
            Carrier = settings.Carrier,
            LookName = settings.LookName,
            PasswordEnvironmentVariable = ShareProfile.DefaultPasswordEnvironmentVariable,
            Password = password,
        };
        return profile.NormalizeAndValidate();
    }
}
