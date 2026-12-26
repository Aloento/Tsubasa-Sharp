using TsubasaSharp.Carrier;

namespace TsubasaSharp.Client.Core;

/// <summary>Named starting points for client profiles and generated server configuration.</summary>
public enum ClientPreset
{
    /// <summary>Out-of-box profile for unreliable networks: carrier auto, TLS-record outer obfuscation (or QUIC look when a look name is supplied), and baseline FEC sizing.</summary>
    Recommended = 0,

    /// <summary>Explicit opt-out matching the previous generated baseline: no outer obfuscation or look, carrier auto, and baseline FEC sizing.</summary>
    UpstreamCompatible = 1,
}

/// <summary>Protocol-facing settings resolved for a client preset. No capabilities are required from the peer beyond the selected carrier and look choice.</summary>
public sealed record ClientPresetSettings(
    ObfsPrefix ObfsPrefix,
    int FecGeneration,
    int FecRepairs,
    bool Harq,
    bool Reorder,
    CarrierSelectionMode Carrier,
    string? LookName);

/// <summary>Single source of truth for named client presets; CLI, sharing, and future GUI surfaces should call this type.</summary>
public static class ClientPresets
{
    public const string RecommendedId = "recommended";
    public const string UpstreamCompatibleId = "upstream-compatible";
    public const string UpstreamCompatibleAlias = "basic";
    public const string RecommendedProfileName = "recommended-v1";
    public const string UpstreamCompatibleProfileName = "basic-v1";
    public const ClientPreset DefaultPreset = ClientPreset.Recommended;

    /// <summary>Canonical, stable identifier suitable for CLI input, JSON, and GUI controls.</summary>
    public static string ToId(ClientPreset preset) => preset switch
    {
        ClientPreset.Recommended => RecommendedId,
        ClientPreset.UpstreamCompatible => UpstreamCompatibleId,
        _ => throw new ArgumentOutOfRangeException(nameof(preset)),
    };

    /// <summary>Parses canonical identifiers case-insensitively and accepts <c>basic</c> as an alias for the upstream-compatible preset.</summary>
    public static bool TryParse(string? text, out ClientPreset preset)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case RecommendedId:
                preset = ClientPreset.Recommended;
                return true;
            case UpstreamCompatibleId:
            case UpstreamCompatibleAlias:
                preset = ClientPreset.UpstreamCompatible;
                return true;
            default:
                preset = default;
                return false;
        }
    }

    /// <summary>Default display name used when a new profile does not provide one.</summary>
    public static string DefaultProfileName(ClientPreset preset) => preset switch
    {
        ClientPreset.Recommended => RecommendedProfileName,
        ClientPreset.UpstreamCompatible => UpstreamCompatibleProfileName,
        _ => throw new ArgumentOutOfRangeException(nameof(preset)),
    };

    /// <summary>
    /// Resolves a preset before any profile is created. Explicit carrier and look choices stay explicit;
    /// the recommended preset uses TLS-record outer obfuscation unless a look name is supplied, in which case
    /// QUIC look replaces outer obfuscation and the profile records carrier auto (or the caller's UDP choice).
    /// </summary>
    public static ClientPresetSettings Resolve(
        ClientPreset preset,
        CarrierSelectionMode? carrier = null,
        string? lookName = null)
    {
        CarrierSelectionMode effectiveCarrier = carrier ?? CarrierSelectionMode.Auto;
        if (!Enum.IsDefined(effectiveCarrier))
            throw new ClientProfileValidationException(nameof(ClientProfile.Carrier), "Carrier must be a defined value (Auto, Udp, or FakeTcp).");

        if (preset == ClientPreset.UpstreamCompatible)
        {
            if (lookName is not null)
                throw new ClientProfileValidationException(nameof(ClientProfile.LookName), "The upstream-compatible preset does not enable QUIC look; use the recommended preset when selecting a look name.");
            return new ClientPresetSettings(ObfsPrefix.Off, 16, 0, false, false, effectiveCarrier, null);
        }

        if (preset != ClientPreset.Recommended)
            throw new ArgumentOutOfRangeException(nameof(preset));

        if (lookName is not null)
        {
            if (!ClientProfile.IsValidLookName(lookName))
                throw new ClientProfileValidationException(nameof(ClientProfile.LookName), "LookName must be a DNS host name of ASCII letters, digits, hyphens and dots, with labels of 1..63 characters, at most 253 characters overall, and must not be an IP address.");
            if (effectiveCarrier == CarrierSelectionMode.FakeTcp)
                throw new ClientProfileValidationException(nameof(ClientProfile.Carrier), "Carrier FakeTcp cannot be used with LookName; QUIC look runs over UDP only.");
            return new ClientPresetSettings(ObfsPrefix.Off, 16, 0, false, false, effectiveCarrier, lookName);
        }

        return new ClientPresetSettings(ObfsPrefix.Tls, 16, 0, false, false, effectiveCarrier, null);
    }

    /// <summary>Builds and validates a ready-to-save client profile. The password is referenced only by environment variable name.</summary>
    public static ClientProfile Create(
        ClientPreset preset,
        string serverHost,
        int serverPort,
        string? name = null,
        string passwordEnvironmentVariable = "TSUBASA_PASSWORD",
        CarrierSelectionMode? carrier = null,
        string? lookName = null)
    {
        ClientPresetSettings settings = Resolve(preset, carrier, lookName);
        var profile = new ClientProfile
        {
            Name = name ?? DefaultProfileName(preset),
            ServerHost = serverHost,
            ServerPort = serverPort,
            PasswordEnvironmentVariable = passwordEnvironmentVariable,
            FecGeneration = settings.FecGeneration,
            FecRepairs = settings.FecRepairs,
            Harq = settings.Harq,
            Reorder = settings.Reorder,
            ObfsPrefix = settings.ObfsPrefix,
            Carrier = settings.Carrier,
            LookName = settings.LookName,
        };
        profile.Validate();
        return profile;
    }
}
