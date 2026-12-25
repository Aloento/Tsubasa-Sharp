using System.Text.Json;

namespace TsubasaSharp.Client.Core;

/// <summary>Protocol that produced an accepted local proxy flow, as reported by the engine.</summary>
public enum ClientConnectionProtocol
{
    Unknown = 0,
    Socks5 = 1,
    HttpConnect = 2,
    HttpPlain = 3,
}

/// <summary>Latest reported lifecycle of an accepted local proxy flow.</summary>
public enum ClientConnectionRowState
{
    Open = 0,
    Closed = 1,
    Failed = 2,
    Rejected = 3,
}

/// <summary>
/// Immutable per-connection telemetry row. <see cref="TargetHost"/> and <see cref="TargetPort"/> are
/// populated only when the engine parsed a target; null means unknown or not yet parsed. Timestamps are
/// UTC and describe local accept/close times. <see cref="Error"/> is a redacted, single-line safe reason.
/// </summary>
public sealed record ClientConnectionRow(
    long Id,
    ClientConnectionProtocol Protocol,
    string? TargetHost,
    int? TargetPort,
    DateTimeOffset ConnectedAt,
    DateTimeOffset? ClosedAt,
    long BytesUp,
    long BytesDown,
    ClientConnectionRowState State,
    string? Error)
{
    /// <summary>True while the row is in the open state.</summary>
    public bool IsOpen => State == ClientConnectionRowState.Open;

    /// <summary>Formatted target host and port when both are known; otherwise null.</summary>
    public string? Target
    {
        get
        {
            if (TargetHost is null || TargetPort is null)
                return null;

            string host = TargetHost.Contains(':') &&
                !(TargetHost.StartsWith('[') && TargetHost.EndsWith(']'))
                ? $"[{TargetHost}]"
                : TargetHost;
            return $"{host}:{TargetPort.Value}";
        }
    }
}

/// <summary>Parses additive engine connection events and maintains the bounded newest-first row list.</summary>
internal static class ClientConnectionRowCodec
{
    internal const int MaxErrorLength = 256;
    private const long MaxUnixMilliseconds = 253402300799999;

    internal static bool TryParse(
        JsonElement root,
        string? passwordEnvironmentVariable,
        string? passwordValue,
        out ClientConnectionRow row)
    {
        row = null!;
        if (!TryGetInt64(root, "id", out long id) || id <= 0 ||
            !TryGetProtocol(root, out ClientConnectionProtocol protocol) ||
            !TryGetNullableString(root, "targetHost", out string? targetHost) ||
            !TryGetNullableInt32(root, "targetPort", out int? targetPort) ||
            !TryGetTimestamp(root, "connectedAtMs", out DateTimeOffset connectedAt) ||
            !TryGetNullableTimestamp(root, "closedAtMs", out DateTimeOffset? closedAt) ||
            !TryGetInt64(root, "bytesUp", out long bytesUp) || bytesUp < 0 ||
            !TryGetInt64(root, "bytesDown", out long bytesDown) || bytesDown < 0 ||
            !TryGetState(root, out ClientConnectionRowState state) ||
            !TryGetNullableString(root, "error", out string? error))
        {
            return false;
        }

        bool hasHost = targetHost is not null;
        bool hasPort = targetPort.HasValue;
        if (hasHost != hasPort || (hasHost && (!IsSafeHost(targetHost!) || targetPort is < 1 or > 65535)))
            return false;

        if (state == ClientConnectionRowState.Open)
        {
            if (closedAt.HasValue)
                return false;
        }
        else if (!closedAt.HasValue || closedAt.Value < connectedAt)
        {
            return false;
        }

        error = error is null
            ? null
            : ClientSessionTextRedactor.Redact(error, passwordEnvironmentVariable, MaxErrorLength, passwordValue);
        if (error is { Length: 0 }) error = null;
        if (state == ClientConnectionRowState.Open && error is not null)
            return false;

        row = new ClientConnectionRow(
            id,
            protocol,
            targetHost,
            targetPort,
            connectedAt,
            closedAt,
            bytesUp,
            bytesDown,
            state,
            error);
        return true;
    }

    internal static IReadOnlyList<ClientConnectionRow> Apply(
        IReadOnlyList<ClientConnectionRow> existing,
        ClientConnectionRow row,
        int capacity)
    {
        int found = -1;
        for (int i = 0; i < existing.Count; i++)
        {
            if (existing[i].Id == row.Id)
            {
                found = i;
                break;
            }
        }

        if (found >= 0)
        {
            var updated = new ClientConnectionRow[existing.Count];
            for (int i = 0; i < existing.Count; i++) updated[i] = existing[i];
            updated[found] = row;
            return Array.AsReadOnly(updated);
        }

        int count = Math.Min(existing.Count + 1, capacity);
        var next = new ClientConnectionRow[count];
        next[0] = row;
        for (int i = 1; i < count; i++) next[i] = existing[i - 1];
        return Array.AsReadOnly(next);
    }

    private static bool TryGetProtocol(JsonElement root, out ClientConnectionProtocol protocol)
    {
        protocol = ClientConnectionProtocol.Unknown;
        if (!root.TryGetProperty("protocol", out JsonElement element) || element.ValueKind != JsonValueKind.String)
            return false;
        switch (element.GetString())
        {
            case "socks5": protocol = ClientConnectionProtocol.Socks5; return true;
            case "http-connect": protocol = ClientConnectionProtocol.HttpConnect; return true;
            case "http-plain": protocol = ClientConnectionProtocol.HttpPlain; return true;
            case "unknown": protocol = ClientConnectionProtocol.Unknown; return true;
            default: return false;
        }
    }

    private static bool TryGetState(JsonElement root, out ClientConnectionRowState state)
    {
        state = ClientConnectionRowState.Open;
        if (!root.TryGetProperty("state", out JsonElement element) || element.ValueKind != JsonValueKind.String)
            return false;
        switch (element.GetString())
        {
            case "open": state = ClientConnectionRowState.Open; return true;
            case "closed": state = ClientConnectionRowState.Closed; return true;
            case "failed": state = ClientConnectionRowState.Failed; return true;
            case "rejected": state = ClientConnectionRowState.Rejected; return true;
            default: return false;
        }
    }

    private static bool TryGetNullableString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement element)) return false;
        if (element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString();
        return value is not null;
    }

    private static bool TryGetNullableInt32(JsonElement root, string name, out int? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement element)) return false;
        if (element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int parsed)) return false;
        value = parsed;
        return true;
    }

    private static bool TryGetInt64(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out JsonElement element) &&
            element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt64(out value);
    }

    private static bool TryGetTimestamp(JsonElement root, string name, out DateTimeOffset value)
    {
        value = default;
        if (!TryGetInt64(root, name, out long ms) || ms < 0 || ms > MaxUnixMilliseconds) return false;
        value = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return true;
    }

    private static bool TryGetNullableTimestamp(JsonElement root, string name, out DateTimeOffset? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement element)) return false;
        if (element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out long ms) ||
            ms < 0 || ms > MaxUnixMilliseconds)
        {
            return false;
        }

        value = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return true;
    }

    private static bool IsSafeHost(string host)
    {
        if (host.Length == 0 || host.Length > 255) return false;
        for (int i = 0; i < host.Length; i++)
        {
            char ch = host[i];
            if (char.IsLetterOrDigit(ch) || ch is '-' or '.' or '_' or ':' or '[' or ']' or '%')
                continue;
            return false;
        }

        return true;
    }
}
