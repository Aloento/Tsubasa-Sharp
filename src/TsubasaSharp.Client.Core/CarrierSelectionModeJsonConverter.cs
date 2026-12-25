using System.Text.Json;
using System.Text.Json.Serialization;
using TsubasaSharp.Carrier;

namespace TsubasaSharp.Client.Core;

/// <summary>Strict JSON mapping for carrier selection: exactly "auto", "udp", or "fake-tcp".</summary>
internal sealed class CarrierSelectionModeJsonConverter : JsonConverter<CarrierSelectionMode>
{
    private const string ErrorText = "carrier must be one of \"auto\", \"udp\", or \"fake-tcp\".";

    public override CarrierSelectionMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException(ErrorText);
        }

        return reader.GetString() switch
        {
            "auto" => CarrierSelectionMode.Auto,
            "udp" => CarrierSelectionMode.Udp,
            "fake-tcp" => CarrierSelectionMode.FakeTcp,
            _ => throw new JsonException(ErrorText),
        };
    }

    public override void Write(Utf8JsonWriter writer, CarrierSelectionMode value, JsonSerializerOptions options)
    {
        string text = value switch
        {
            CarrierSelectionMode.Auto => "auto",
            CarrierSelectionMode.Udp => "udp",
            CarrierSelectionMode.FakeTcp => "fake-tcp",
            _ => throw new JsonException("Undefined carrier value."),
        };
        writer.WriteStringValue(text);
    }
}
