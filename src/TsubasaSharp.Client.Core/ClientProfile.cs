using System.Text.Json;
using System.Text.Json.Serialization;
using TsubasaSharp.Carrier;

namespace TsubasaSharp.Client.Core;

[JsonConverter(typeof(ObfsPrefixJsonConverter))]
public enum ObfsPrefix
{
    Off = 0,
    Tls = 1,
    Random = 2,
}

internal sealed class ObfsPrefixJsonConverter : JsonConverter<ObfsPrefix>
{
    private const string ErrorText = "obfsPrefix must be one of \"off\", \"tls\", or \"random\".";

    public override ObfsPrefix Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException(ErrorText);
        }

        return reader.GetString() switch
        {
            "off" => ObfsPrefix.Off,
            "tls" => ObfsPrefix.Tls,
            "random" => ObfsPrefix.Random,
            _ => throw new JsonException(ErrorText),
        };
    }

    public override void Write(Utf8JsonWriter writer, ObfsPrefix value, JsonSerializerOptions options)
    {
        string text = value switch
        {
            ObfsPrefix.Off => "off",
            ObfsPrefix.Tls => "tls",
            ObfsPrefix.Random => "random",
            _ => throw new JsonException("Undefined obfsPrefix value."),
        };
        writer.WriteStringValue(text);
    }
}

public sealed class ClientProfileValidationException : ArgumentException
{
    public ClientProfileValidationException(string field, string message)
        : base(message, field)
    {
        Field = field;
    }

    public string Field { get; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ClientProfile
{
    public const int MinFecGeneration = 1;
    public const int MaxFecGeneration = 256;
    public const int MinFecRepairs = 0;
    public const int MaxFecRepairs = 256;
    public const int MinServerPort = 1;
    public const int MaxServerPort = 65535;
    public const int MaxNameLength = 64;
    public const int MaxEnvironmentVariableLength = 128;

    public required string Name { get; init; }
    public required string ServerHost { get; init; }
    public required int ServerPort { get; init; }
    public required string PasswordEnvironmentVariable { get; init; }
    public required int FecGeneration { get; init; }
    public required int FecRepairs { get; init; }
    public required bool Harq { get; init; }
    public required bool Reorder { get; init; }
    public required ObfsPrefix ObfsPrefix { get; init; }

    /// <summary>Carrier policy for the client; omitted JSON values default to <see cref="CarrierSelectionMode.Auto"/>.</summary>
    [JsonConverter(typeof(CarrierSelectionModeJsonConverter))]
    public CarrierSelectionMode Carrier { get; init; } = CarrierSelectionMode.Auto;

    /// <summary>
    /// Use the upstream Tsubasa reliable stream protocol (capability <c>0x08</c>) for relay stream
    /// sessions instead of TsubasaSharp TSMS/1 (private capability <see cref="TsubasaSharp.Crypto.ProtocolV2.CapTsm"/>). Omitted JSON values default to false.
    /// </summary>
    public bool UpstreamStreams { get; init; }

    /// <summary>
    /// When present, the client uses the QUIC look handshake over UDP and names the site the relay
    /// fronts (the SNI of the synthetic ClientHello). Omitted or null keeps the v2 handshake.
    /// A profile with a look name may not also set an obfuscation prefix or the fake-TCP carrier.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LookName { get; init; }

    // Candidate profile tuned for lossy links. It is not automatically selected
    // and is neither a global optimum nor a lossless preset.
    public static ClientProfile DefaultLossy { get; } = new()
    {
        Name = "lossy-v1",
        ServerHost = "127.0.0.1",
        ServerPort = 443,
        PasswordEnvironmentVariable = "TSUBASA_PASSWORD",
        FecGeneration = 16,
        FecRepairs = 8,
        Harq = false,
        Reorder = false,
        ObfsPrefix = ObfsPrefix.Off,
    };

    public static ClientProfile Basic { get; } = new()
    {
        Name = "basic-v1",
        ServerHost = "127.0.0.1",
        ServerPort = 443,
        PasswordEnvironmentVariable = "TSUBASA_PASSWORD",
        FecGeneration = 16,
        FecRepairs = 0,
        Harq = false,
        Reorder = false,
        ObfsPrefix = ObfsPrefix.Off,
    };

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaxNameLength || Name != Name.Trim() || Name.Any(char.IsControl))
        {
            throw new ClientProfileValidationException(nameof(Name), $"Name must be non-empty, trimmed, at most {MaxNameLength} characters, and contain no control characters.");
        }

        if (string.IsNullOrEmpty(ServerHost) || ServerHost.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new ClientProfileValidationException(nameof(ServerHost), "ServerHost must be non-empty and contain no whitespace or control characters.");
        }

        if (ServerPort is < MinServerPort or > MaxServerPort)
        {
            throw new ClientProfileValidationException(nameof(ServerPort), $"ServerPort must be in {MinServerPort}..{MaxServerPort}.");
        }

        if (!IsValidEnvironmentVariable(PasswordEnvironmentVariable))
        {
            throw new ClientProfileValidationException(nameof(PasswordEnvironmentVariable), $"PasswordEnvironmentVariable must match [A-Z][A-Z0-9_]{{0,{MaxEnvironmentVariableLength - 1}}}.");
        }

        if (FecGeneration is < MinFecGeneration or > MaxFecGeneration)
        {
            throw new ClientProfileValidationException(nameof(FecGeneration), $"FecGeneration must be in {MinFecGeneration}..{MaxFecGeneration}.");
        }

        if (FecRepairs is < MinFecRepairs or > MaxFecRepairs)
        {
            throw new ClientProfileValidationException(nameof(FecRepairs), $"FecRepairs must be in {MinFecRepairs}..{MaxFecRepairs}.");
        }

        if (Harq && FecRepairs == 0)
        {
            throw new ClientProfileValidationException(nameof(FecRepairs), "FecRepairs must be greater than 0 when Harq is enabled.");
        }

        if (!Enum.IsDefined(ObfsPrefix))
        {
            throw new ClientProfileValidationException(nameof(ObfsPrefix), "ObfsPrefix must be a defined value (Off, Tls, or Random).");
        }

        if (!Enum.IsDefined(Carrier))
        {
            throw new ClientProfileValidationException(nameof(Carrier), "Carrier must be a defined value (Auto, Udp, or FakeTcp).");
        }

        if (LookName is not null)
        {
            if (!IsValidLookName(LookName))
                throw new ClientProfileValidationException(nameof(LookName), "LookName must be a DNS host name of ASCII letters, digits, hyphens and dots, with labels of 1..63 characters, at most 253 characters overall, and must not be an IP address.");
            if (ObfsPrefix != ObfsPrefix.Off)
                throw new ClientProfileValidationException(nameof(LookName), "LookName cannot be combined with an ObfsPrefix other than Off; QUIC look replaces outer obfuscation.");
            if (Carrier == CarrierSelectionMode.FakeTcp)
                throw new ClientProfileValidationException(nameof(Carrier), "Carrier FakeTcp cannot be used with LookName; QUIC look runs over UDP only.");
        }
    }

    /// <summary>True when <paramref name="name"/> is a DNS host name usable as the QUIC look name.</summary>
    public static bool IsValidLookName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 253) return false;
        if (System.Net.IPAddress.TryParse(name, out _)) return false;
        string body = name.EndsWith('.') ? name[..^1] : name;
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

    private static bool IsValidEnvironmentVariable(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxEnvironmentVariableLength || value[0] is < 'A' or > 'Z')
        {
            return false;
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (c is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
