using System.Text.Json;

namespace TsubasaSharp.Crypto.Tests;

internal static class VectorLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static T Load<T>(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Vectors", fileName);
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? throw new InvalidDataException($"empty vector file {fileName}");
    }
}

internal sealed record MlKem768Vector(string Note, string SeedHex, string EncapsulationKeyHex, string CiphertextHex, string SharedSecretHex);

internal sealed record SessionKeyVector(
    string Note,
    string PskHex,
    string X25519SharedSecretHex,
    string EphemeralClientPublicHex,
    string EphemeralServerPublicHex,
    byte Version,
    ulong SharedCapabilities,
    string ClientToServerKeyHex,
    string ServerToClientKeyHex,
    string ChainKeyHex,
    string MlKemEncapsulationKeyHex,
    string MlKemCiphertextHex,
    string MlKemSharedSecretHex,
    string UpgradedClientToServerKeyHex,
    string UpgradedServerToClientKeyHex,
    string HybridUpgradedClientToServerKeyHex,
    string HybridUpgradedServerToClientKeyHex);
