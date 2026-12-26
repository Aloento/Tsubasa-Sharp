using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// Immutable, platform-neutral description of one packet tunnel. It is serialised as JSON into
/// <c>NETunnelProviderProtocol.ProviderConfiguration</c>, so it carries no secret: the profile password
/// lives only in the shared keychain (see IosTunnelSecretStore). The extension validates the same schema
/// again before it uses any value.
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

    internal required string[] DnsServers { get; init; }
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
            writer.WriteStartArray("dnsServers");
            foreach (string server in DnsServers)
                writer.WriteStringValue(server);
            writer.WriteEndArray();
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
                !TryGetInt32(root, "mtu", out int mtu))
            {
                error = "The tunnel configuration is incomplete or uses the wrong value types.";
                return false;
            }

            if (!root.TryGetProperty("dnsServers", out JsonElement dnsElement) || dnsElement.ValueKind != JsonValueKind.Array)
            {
                error = "The tunnel configuration has no DNS server list.";
                return false;
            }

            var dnsServers = new List<string>();
            foreach (JsonElement entry in dnsElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String)
                {
                    error = "The tunnel configuration has an invalid DNS server list.";
                    return false;
                }

                dnsServers.Add(entry.GetString() ?? string.Empty);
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
                DnsServers = dnsServers.ToArray(),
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

        if (DnsServers is null || DnsServers.Length == 0 || DnsServers.Length > IosTunnelConstants.MaxDnsServers)
        {
            error = "The tunnel configuration has an invalid DNS server list.";
            return false;
        }

        foreach (string server in DnsServers)
        {
            if (!IsSupportedDnsServer(server))
            {
                error = "The tunnel configuration only accepts IPv4 or IPv6 DNS servers.";
                return false;
            }
        }

        if (Mtu is < IosTunnelConstants.MinMtu or > IosTunnelConstants.MaxMtu)
        {
            error = "The tunnel configuration has an invalid MTU.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsSupportedDnsServer(string? server)
    {
        if (!IPAddress.TryParse(server, out IPAddress? address))
            return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return true;
        // Accept literal IPv6 resolvers without IPv4-mapped aliases or scoped zone identifiers that
        // NEDnsSettings cannot carry as tunnel DNS addresses.
        return address.AddressFamily == AddressFamily.InterNetworkV6 &&
               !address.IsIPv4MappedToIPv6 && address.ScopeId == 0;
    }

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
