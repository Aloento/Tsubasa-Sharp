using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace TsubasaSharp.Vpn;

/// <summary>Writes the local control interface's JSON without reflection, so the same code stays trim- and AOT-safe.</summary>
internal static class VpnGatewayJson
{
    public static byte[] Users(IReadOnlyList<VpnUserStat> users)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (VpnUserStat user in users)
            {
                writer.WriteStartObject();
                writer.WriteString("name", user.Name);
                writer.WriteNumber("sessions", user.Sessions);
                writer.WriteNumber("flows", user.Flows);
                writer.WriteNumber("bytes_from_client", user.BytesFromClient);
                writer.WriteNumber("bytes_to_client", user.BytesToClient);
                writer.WriteString("since", Rfc3339(user.Since));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] Reload(VpnReloadResult result)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            WriteStrings(writer, "added", result.Added);
            WriteStrings(writer, "changed", result.Changed);
            WriteStrings(writer, "removed", result.Removed);
            writer.WriteNumber("sessions_closed", result.SessionsClosed);
            writer.WriteStartArray("final");
            foreach (VpnFinalUserStat user in result.Final)
            {
                writer.WriteStartObject();
                writer.WriteString("name", user.Name);
                writer.WriteNumber("bytes_from_client", user.BytesFromClient);
                writer.WriteNumber("bytes_to_client", user.BytesToClient);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] Status(VpnGatewayStatus status)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("active_sessions", status.ActiveSessions);
            writer.WriteNumber("clients", status.Clients);
            writer.WriteNumber("keys", status.Keys);
            writer.WriteBoolean("has_shared_key", status.HasSharedKey);
            writer.WriteBoolean("enable_gateway", status.EnableGateway);
            writer.WriteBoolean("enable_client_to_client", status.EnableClientToClient);
            writer.WriteBoolean("enable_streams", status.EnableStreams);
            writer.WriteBoolean("enable_ipv6", status.EnableIpv6);
            writer.WriteNumber("packets_from_clients", status.PacketsFromClients);
            writer.WriteNumber("bytes_from_clients", status.BytesFromClients);
            writer.WriteNumber("packets_to_clients", status.PacketsToClients);
            writer.WriteNumber("bytes_to_clients", status.BytesToClients);
            writer.WriteNumber("dropped_malformed", status.DroppedMalformed);
            writer.WriteNumber("dropped_oversized", status.DroppedOversized);
            writer.WriteNumber("dropped_streams_only", status.DroppedStreamsOnly);
            writer.WriteNumber("dropped_source_not_allowed", status.DroppedSourceNotAllowed);
            writer.WriteNumber("dropped_client_to_client_disabled", status.DroppedClientToClientDisabled);
            writer.WriteNumber("dropped_gateway_disabled", status.DroppedGatewayDisabled);
            writer.WriteNumber("dropped_gateway_not_allowed", status.DroppedGatewayNotAllowed);
            writer.WriteNumber("dropped_ipv6_disabled", status.DroppedIpv6Disabled);
            writer.WriteNumber("dropped_session_closed", status.DroppedSessionClosed);
            writer.WriteNumber("dropped_unknown_destination", status.DroppedUnknownDestination);
            writer.WriteNumber("send_failures", status.SendFailures);
            writer.WriteNumber("sessions_opened", status.SessionsOpened);
            writer.WriteNumber("sessions_closed", status.SessionsClosed);
            writer.WriteNumber("sessions_rejected_limit", status.SessionsRejectedLimit);
            writer.WriteNumber("peer_reloads", status.PeerReloads);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] EmptyArray() => "[]"u8.ToArray();

    public static byte[] Error(string message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("error", message);
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteStrings(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
    {
        writer.WriteStartArray(name);
        foreach (string value in values) writer.WriteStringValue(value);
        writer.WriteEndArray();
    }

    private static string Rfc3339(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
