using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// Non-secret Layer 3 snapshot published by the packet-tunnel extension in the shared App Group defaults.
/// The profile id scopes the value to the active tunnel so a previous profile's counters are never shown.
/// Parsing validates the complete neutral status shape before the host carries it into the shared UI.
/// </summary>
internal sealed record IosTunnelStatusRecord
{
    internal const int CurrentSchemaVersion = 1;

    internal required int SchemaVersion { get; init; }
    internal required string ProfileId { get; init; }
    internal required ClientTunnelStatus Status { get; init; }

    internal string ToJson()
    {
        ArgumentNullException.ThrowIfNull(Status);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("profileId", ProfileId);
            writer.WriteStartObject("status");
            writer.WriteString("ipv4Address", Status.Ipv4Address);
            writer.WriteNumber("ipv4PrefixLength", Status.Ipv4PrefixLength);
            if (Status.Ipv6Address is null)
                writer.WriteNull("ipv6Address");
            else
                writer.WriteString("ipv6Address", Status.Ipv6Address);
            writer.WriteNumber("ipv6PrefixLength", Status.Ipv6PrefixLength);
            writer.WriteBoolean("ipv6Enabled", Status.Ipv6Enabled);
            writer.WriteNumber("mtu", Status.Mtu);
            writer.WriteNumber("packetsToTunnel", Status.PacketsToTunnel);
            writer.WriteNumber("packetsFromTunnel", Status.PacketsFromTunnel);
            writer.WriteNumber("bytesToTunnel", Status.BytesToTunnel);
            writer.WriteNumber("bytesFromTunnel", Status.BytesFromTunnel);
            writer.WriteNumber("localDrops", Status.LocalDrops);
            writer.WriteBoolean("active", Status.Active);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Parses a published snapshot and accepts it only for the expected profile.</summary>
    internal static bool TryParse(string? json, string expectedProfileId, out ClientTunnelStatus? status)
    {
        status = null;
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrEmpty(expectedProfileId))
            return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetInt32(root, "schemaVersion", out int schemaVersion) || schemaVersion != CurrentSchemaVersion ||
                !TryGetString(root, "profileId", out string profileId) ||
                !string.Equals(profileId, expectedProfileId, StringComparison.Ordinal) ||
                !root.TryGetProperty("status", out JsonElement value) || value.ValueKind != JsonValueKind.Object)
                return false;

            if (!TryGetString(value, "ipv4Address", out string ipv4Address) ||
                !TryGetInt32(value, "ipv4PrefixLength", out int ipv4Prefix) ||
                !TryGetString(value, "ipv6Address", out string ipv6Address) ||
                !TryGetInt32(value, "ipv6PrefixLength", out int ipv6Prefix) ||
                !TryGetBoolean(value, "ipv6Enabled", out bool ipv6Enabled) ||
                !TryGetInt32(value, "mtu", out int mtu) ||
                !TryGetInt64(value, "packetsToTunnel", out long packetsToTunnel) ||
                !TryGetInt64(value, "packetsFromTunnel", out long packetsFromTunnel) ||
                !TryGetInt64(value, "bytesToTunnel", out long bytesToTunnel) ||
                !TryGetInt64(value, "bytesFromTunnel", out long bytesFromTunnel) ||
                !TryGetInt64(value, "localDrops", out long localDrops) ||
                !TryGetBoolean(value, "active", out bool active))
                return false;

            if (!IPAddress.TryParse(ipv4Address, out IPAddress? ipv4) ||
                ipv4.AddressFamily != AddressFamily.InterNetwork || ipv4Prefix is < 1 or > 32 ||
                mtu is < 1 or > 65535 ||
                packetsToTunnel < 0 || packetsFromTunnel < 0 || bytesToTunnel < 0 || bytesFromTunnel < 0 || localDrops < 0)
                return false;

            if (ipv6Enabled)
            {
                if (!IPAddress.TryParse(ipv6Address, out IPAddress? ipv6) ||
                    ipv6.AddressFamily != AddressFamily.InterNetworkV6 || ipv6Prefix is < 1 or > 128)
                    return false;
            }
            else if (!string.IsNullOrEmpty(ipv6Address) || ipv6Prefix != 0)
            {
                return false;
            }

            status = new ClientTunnelStatus(
                ipv4Address,
                ipv4Prefix,
                ipv6Enabled ? ipv6Address : null,
                ipv6Enabled ? ipv6Prefix : 0,
                ipv6Enabled,
                mtu,
                packetsToTunnel,
                packetsFromTunnel,
                bytesToTunnel,
                bytesFromTunnel,
                localDrops,
                active);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out JsonElement element))
            return false;
        if (element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryGetInt32(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    private static bool TryGetInt64(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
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
