using System.Net;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Client.Core.Tunneling;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// Immutable, platform-neutral description of one Layer 3 packet tunnel. It is serialised as JSON into
/// <c>NETunnelProviderProtocol.ProviderConfiguration</c>, so it carries no secret: the derived session
/// PSK lives only in the shared keychain (see IosTunnelSecretStore). The extension validates the same
/// schema again and builds the local interface from the neutral planner before it starts the raw-IP client.
/// </summary>
internal sealed record IosTunnelConfiguration
{
    internal const int CurrentSchemaVersion = IosTunnelConstants.ConfigurationSchemaVersion;

    internal required int SchemaVersion { get; init; }
    internal required string ProfileId { get; init; }
    internal required string ProfileName { get; init; }
    internal required string ServerHost { get; init; }
    internal required int ServerPort { get; init; }
    internal required int FecGeneration { get; init; }
    internal required int FecRepairs { get; init; }
    internal required bool Harq { get; init; }
    internal required bool Reorder { get; init; }

    /// <summary>Numeric client <c>ObfsPrefix</c> value: 0 = off, 1 = tls record prefix, 2 = random prefix.</summary>
    internal required int ObfsPrefix { get; init; }

    /// <summary>Numeric client <c>CarrierSelectionMode</c> value: 0 = udp, 1 = fake-tcp (unsupported on iOS), 2 = auto.</summary>
    internal int Carrier { get; init; } = 2;

    /// <summary>Upstream proxy streams are a proxy-only option and unsupported by the raw-IP tunnel.</summary>
    internal bool UpstreamStreams { get; init; }

    /// <summary>Optional QUIC look site name. Absent values default to no QUIC look handshake.</summary>
    internal string? LookName { get; init; }

    /// <summary>Local tunnel interface address from the neutral planner (<c>IPv4/prefix[,IPv6/prefix]</c>).</summary>
    internal required string TunAddr { get; init; }

    /// <summary>Local IPv6 capture policy. False installs local drop routes and discards IPv6 at the adapter.</summary>
    internal bool Ipv6Enabled { get; init; } = true;

    internal required int Mtu { get; init; }

    /// <summary>Serialises the complete configuration into the JSON value stored under ProviderConfigurationKey.</summary>
    internal string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("profileId", ProfileId);
            writer.WriteString("profileName", ProfileName);
            writer.WriteString("serverHost", ServerHost);
            writer.WriteNumber("serverPort", ServerPort);
            writer.WriteNumber("fecGeneration", FecGeneration);
            writer.WriteNumber("fecRepairs", FecRepairs);
            writer.WriteBoolean("harq", Harq);
            writer.WriteBoolean("reorder", Reorder);
            writer.WriteNumber("obfsPrefix", ObfsPrefix);
            writer.WriteNumber("carrier", Carrier);
            writer.WriteBoolean("upstreamStreams", UpstreamStreams);
            writer.WriteString("lookName", LookName);
            writer.WriteString("tunAddr", TunAddr);
            writer.WriteBoolean("ipv6Enabled", Ipv6Enabled);
            writer.WriteNumber("mtu", Mtu);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Parses and validates a configuration produced by <see cref="ToJson"/>. Unknown members are ignored for forward compatibility.</summary>
    internal static bool TryParse(string? json, out IosTunnelConfiguration? configuration, out string? error)
    {
        configuration = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "The tunnel configuration is missing.";
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "The tunnel configuration is not an object.";
                return false;
            }

            if (!TryGetInt32(root, "schemaVersion", out int schemaVersion) || schemaVersion != CurrentSchemaVersion)
            {
                error = "The tunnel configuration schema is not supported.";
                return false;
            }

            if (!TryGetString(root, "profileId", out string profileId) ||
                !TryGetString(root, "profileName", out string profileName) ||
                !TryGetString(root, "serverHost", out string serverHost) ||
                !TryGetInt32(root, "serverPort", out int serverPort) ||
                !TryGetInt32(root, "fecGeneration", out int fecGeneration) ||
                !TryGetInt32(root, "fecRepairs", out int fecRepairs) ||
                !TryGetBoolean(root, "harq", out bool harq) ||
                !TryGetBoolean(root, "reorder", out bool reorder) ||
                !TryGetInt32(root, "obfsPrefix", out int obfsPrefix) ||
                !TryGetString(root, "tunAddr", out string tunAddr) ||
                !TryGetBoolean(root, "ipv6Enabled", out bool ipv6Enabled) ||
                !TryGetInt32(root, "mtu", out int mtu))
            {
                error = "The tunnel configuration is incomplete or uses the wrong value types.";
                return false;
            }

            int carrier = 2;
            if (root.TryGetProperty("carrier", out _) && !TryGetInt32(root, "carrier", out carrier))
            {
                error = "The tunnel configuration has an invalid carrier.";
                return false;
            }

            bool upstreamStreams = false;
            if (root.TryGetProperty("upstreamStreams", out _) && !TryGetBoolean(root, "upstreamStreams", out upstreamStreams))
            {
                error = "The tunnel configuration has an invalid upstream streams setting.";
                return false;
            }

            string? lookName = null;
            if (root.TryGetProperty("lookName", out JsonElement lookNameElement) && lookNameElement.ValueKind != JsonValueKind.Null)
            {
                if (lookNameElement.ValueKind != JsonValueKind.String)
                {
                    error = "The tunnel configuration has an invalid look name.";
                    return false;
                }

                lookName = lookNameElement.GetString();
            }

            var parsed = new IosTunnelConfiguration
            {
                SchemaVersion = schemaVersion,
                ProfileId = profileId,
                ProfileName = profileName,
                ServerHost = serverHost,
                ServerPort = serverPort,
                FecGeneration = fecGeneration,
                FecRepairs = fecRepairs,
                Harq = harq,
                Reorder = reorder,
                ObfsPrefix = obfsPrefix,
                Carrier = carrier,
                UpstreamStreams = upstreamStreams,
                LookName = lookName,
                TunAddr = tunAddr,
                Ipv6Enabled = ipv6Enabled,
                Mtu = mtu,
            };
            if (!parsed.Validate(out error))
                return false;

            configuration = parsed;
            return true;
        }
        catch (JsonException)
        {
            error = "The tunnel configuration is not valid JSON.";
            return false;
        }
    }

    /// <summary>Checks every field against the same bounds the client profile editor enforces.</summary>
    internal bool Validate(out string? error)
    {
        if (SchemaVersion != CurrentSchemaVersion)
        {
            error = "The tunnel configuration schema is not supported.";
            return false;
        }

        if (!IsValidProfileId(ProfileId))
        {
            error = "The tunnel configuration has an invalid profile id.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(ProfileName) || ProfileName.Length > IosTunnelConstants.MaxProfileNameLength ||
            ProfileName != ProfileName.Trim() || ProfileName.Any(char.IsControl))
        {
            error = "The tunnel configuration has an invalid profile name.";
            return false;
        }

        if (string.IsNullOrEmpty(ServerHost) || ServerHost.Length > IosTunnelConstants.MaxServerHostLength ||
            ServerHost.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            error = "The tunnel configuration has an invalid server host.";
            return false;
        }

        if (ServerPort is < 1 or > 65535)
        {
            error = "The tunnel configuration has an invalid server port.";
            return false;
        }

        if (FecGeneration is < 1 or > 256)
        {
            error = "The tunnel configuration has an invalid FEC generation.";
            return false;
        }

        if (FecRepairs is < 0 or > 256)
        {
            error = "The tunnel configuration has an invalid FEC repair count.";
            return false;
        }

        if (Harq && FecRepairs == 0)
        {
            error = "The tunnel configuration enables HARQ without FEC repairs.";
            return false;
        }

        if (ObfsPrefix is < 0 or > 2)
        {
            error = "The tunnel configuration has an invalid obfuscation prefix.";
            return false;
        }

        if (Carrier is < 0 or > 2)
        {
            error = "The tunnel configuration has an invalid carrier.";
            return false;
        }

        if (Carrier == 1)
        {
            error = "The iOS raw-IP tunnel does not support the fake-TCP carrier; use udp or auto.";
            return false;
        }

        if (UpstreamStreams)
        {
            error = "The iOS raw-IP tunnel does not support upstream proxy streams; disable the option.";
            return false;
        }

        if (LookName is not null)
        {
            if (!IsValidLookName(LookName))
            {
                error = "The tunnel configuration has an invalid look name.";
                return false;
            }

            if (ObfsPrefix != 0)
            {
                error = "The tunnel configuration cannot combine a look name with an obfuscation prefix.";
                return false;
            }
        }

        if (Mtu is < IosTunnelConstants.MinMtu or > IosTunnelConstants.MaxMtu)
        {
            error = "The tunnel configuration has an invalid MTU.";
            return false;
        }

        try
        {
            TunnelInterfacePlanner.Create(new TunnelInterfaceRequest
            {
                TunAddr = TunAddr,
                Ipv6Enabled = Ipv6Enabled,
                TunMtu = Mtu,
            });
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or ArgumentOutOfRangeException)
        {
            error = "The tunnel configuration has invalid local interface settings.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Projects the validated local settings into the neutral interface planner request.</summary>
    internal TunnelInterfaceRequest ToInterfaceRequest(IReadOnlyList<IPAddress> serverAddresses) => new()
    {
        TunAddr = TunAddr,
        Ipv6Enabled = Ipv6Enabled,
        TunMtu = Mtu,
        ServerAddresses = serverAddresses,
    };

    internal TunnelInterfacePlan CreatePlan(IReadOnlyList<IPAddress> serverAddresses) =>
        TunnelInterfacePlanner.Create(ToInterfaceRequest(serverAddresses));

    private static bool IsValidProfileId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > IosTunnelConstants.MaxProfileIdLength)
            return false;
        char first = value[0];
        if (first is not ((>= 'a' and <= 'z') or (>= '0' and <= '9')))
            return false;
        for (int index = 1; index < value.Length; index++)
        {
            char c = value[index];
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
                return false;
        }

        return true;
    }

    private static bool IsValidLookName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 253) return false;
        if (IPAddress.TryParse(name, out _)) return false;
        string body = name.EndsWith('.', StringComparison.Ordinal) ? name[..^1] : name;
        if (body.Length == 0) return false;
        foreach (string label in body.Split('.'))
        {
            if (label.Length is 0 or > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
            foreach (char c in label)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-')) return false;
        }
        return true;
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryGetInt32(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    private static bool TryGetBoolean(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out JsonElement element) || element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        value = element.GetBoolean();
        return true;
    }
}
