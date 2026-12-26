using System.Text.Json.Nodes;
using TsubasaSharp.Carrier;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class ProfileStoreTests : IDisposable
{
    private static readonly string ValidDocument = """
        {
          "schema": "tsubasa-sharp.client-profile",
          "version": 1,
          "profile": {
            "name": "lossy-v1",
            "serverHost": "127.0.0.1",
            "serverPort": 443,
            "passwordEnvironmentVariable": "TSUBASA_PASSWORD",
            "fecGeneration": 16,
            "fecRepairs": 8,
            "harq": true,
            "reorder": false,
            "obfsPrefix": "off"
          }
        }
        """.Replace("\r\n", "\n");

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    public static TheoryData<string> InvalidEnvelopeCases => new()
    {
        ValidDocument.Replace("  \"schema\": \"tsubasa-sharp.client-profile\",\n", string.Empty),
        ValidDocument.Replace("  \"version\": 1,\n", string.Empty),
        """{"schema":"tsubasa-sharp.client-profile","version":1}""",
        ValidDocument.Replace("\"schema\":", "\"extra\": true,\n  \"schema\":"),
        ValidDocument.Replace("\"schema\":", "\"schema\": \"tsubasa-sharp.client-profile\",\n  \"schema\":"),
        ValidDocument.Replace("\"schema\": \"tsubasa-sharp.client-profile\"", "\"schema\": 1"),
    };

    public static TheoryData<string> InvalidProfileShapeCases => new()
    {
        ValidDocument.Replace("\"obfsPrefix\": \"off\"", "\"obfsPrefix\": \"off\",\n    \"password\": \"plaintext\""),
        ValidDocument.Replace("\"name\": \"lossy-v1\"", "\"name\": \"lossy-v1\",\n    \"name\": \"duplicate\""),
        ValidDocument.Replace(",\n    \"obfsPrefix\": \"off\"", string.Empty),
        ValidDocument.Replace("\"serverPort\": 443", "\"serverPort\": \"443\""),
        ValidDocument.Replace("\"obfsPrefix\": \"off\"", "\"obfsPrefix\": \"quic\""),
        ValidDocument.Replace("\"obfsPrefix\": \"off\"", "\"obfsPrefix\": 0"),
        ValidDocument.Replace("\"obfsPrefix\": \"off\"", "\"obfsPrefix\": \"off\",\n    \"carrier\": \"quic\""),
        ValidDocument.Replace("\"obfsPrefix\": \"off\"", "\"obfsPrefix\": \"off\",\n    \"carrier\": 1"),
    };

    public static TheoryData<string, string> InvalidProfileValueCases => new()
    {
        { ValidDocument.Replace("\"fecRepairs\": 8", "\"fecRepairs\": 0"), nameof(ClientProfile.FecRepairs) },
        { ValidDocument.Replace("\"serverHost\": \"127.0.0.1\"", "\"serverHost\": \"bad host\""), nameof(ClientProfile.ServerHost) },
    };

    [Fact]
    public void SaveThenLoad_RoundTripsProfile_AndWritesVersionedEnvelope()
    {
        var store = new ProfileStore(_temp.File("nested", "profiles", "demo.json"));
        ClientProfile profile = ClientProfile.DefaultLossy with
        {
            Name = "Résumé 中文",
            ServerHost = "2001:db8::1",
            ServerPort = 65535,
            PasswordEnvironmentVariable = "CUSTOM_PASSWORD_2",
            FecGeneration = 1,
            FecRepairs = 0,
            Harq = false,
            Reorder = true,
            ObfsPrefix = ObfsPrefix.Tls,
        };

        store.Save(profile);

        Assert.Equal(profile, store.Load());
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(store.FilePath));
        JsonElement root = document.RootElement;
        Assert.Equal(ProfileStore.Schema, root.GetProperty("schema").GetString());
        Assert.Equal(ProfileStore.CurrentVersion, root.GetProperty("version").GetInt32());
        Assert.Equal(3, root.EnumerateObject().Count());
        JsonElement embedded = root.GetProperty("profile");
        Assert.Equal(11, embedded.EnumerateObject().Count());
        Assert.Equal("auto", embedded.GetProperty("carrier").GetString());
        Assert.False(embedded.GetProperty("upstreamStreams").GetBoolean());
        Assert.Equal("tls", embedded.GetProperty("obfsPrefix").GetString());
        Assert.Equal("CUSTOM_PASSWORD_2", embedded.GetProperty("passwordEnvironmentVariable").GetString());
        Assert.False(embedded.TryGetProperty("password", out _));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(store.FilePath)!));
    }

    [Theory]
    [InlineData(ObfsPrefix.Off, "off")]
    [InlineData(ObfsPrefix.Tls, "tls")]
    [InlineData(ObfsPrefix.Random, "random")]
    public void SaveThenLoad_SerializesObfsPrefixAsString(ObfsPrefix value, string expected)
    {
        var store = new ProfileStore(_temp.File($"obfs-{expected}.json"));
        ClientProfile profile = ClientProfile.DefaultLossy with { ObfsPrefix = value };

        store.Save(profile);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(store.FilePath));
        Assert.Equal(expected, document.RootElement.GetProperty("profile").GetProperty("obfsPrefix").GetString());
        Assert.Equal(profile, store.Load());
    }

    [Fact]
    public void Load_MissingFile_ThrowsNotFound()
    {
        var store = new ProfileStore(_temp.File("does-not-exist.json"));

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.NotFound, error.Error);
        Assert.False(File.Exists(store.FilePath));
    }

    [Theory]
    [InlineData(CarrierSelectionMode.Auto, "auto")]
    [InlineData(CarrierSelectionMode.Udp, "udp")]
    [InlineData(CarrierSelectionMode.FakeTcp, "fake-tcp")]
    public void SaveThenLoad_SerializesCarrierAsString(CarrierSelectionMode value, string expected)
    {
        var store = new ProfileStore(_temp.File($"carrier-{expected}.json"));
        ClientProfile profile = ClientProfile.DefaultLossy with { Carrier = value };

        store.Save(profile);

        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(store.FilePath));
        Assert.Equal(expected, document.RootElement.GetProperty("profile").GetProperty("carrier").GetString());
        Assert.Equal(value, store.Load().Carrier);
    }

    [Fact]
    public void Load_ProfileWithoutCarrier_DefaultsToAuto()
    {
        var store = new ProfileStore(_temp.File("legacy.json"));
        WriteRaw(store, ValidDocument);

        ClientProfile profile = store.Load();

        Assert.Equal(CarrierSelectionMode.Auto, profile.Carrier);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("not json")]
    [InlineData("{}{}")]
    [InlineData("{\"schema\":\"tsubasa-sharp.client-profile\",\"version\":1,}")]
    public void Load_MalformedJson_ThrowsInvalidJson_AndLeavesFileUntouched(string json)
    {
        var store = new ProfileStore(_temp.File("bad.json"));
        WriteRaw(store, json);
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.InvalidJson, error.Error);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    public void Load_NonObjectRoot_ThrowsInvalidFormat(string json)
    {
        var store = new ProfileStore(_temp.File("bad-root.json"));
        WriteRaw(store, json);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.InvalidFormat, error.Error);
    }

    [Fact]
    public void Load_UnsupportedSchema_Throws_AndKeepsFile()
    {
        var store = new ProfileStore(_temp.File("schema.json"));
        WriteRaw(store, ValidDocument.Replace("tsubasa-sharp.client-profile", "other-schema"));
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.UnsupportedSchema, error.Error);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-1)]
    public void Load_UnsupportedVersion_Throws_AndKeepsFile(int version)
    {
        var store = new ProfileStore(_temp.File("version.json"));
        WriteRaw(store, ValidDocument.Replace("\"version\": 1", $"\"version\": {version}"));
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.UnsupportedVersion, error.Error);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
    }

    [Theory]
    [InlineData("\"1\"")]
    [InlineData("1.5")]
    [InlineData("null")]
    public void Load_NonIntegerVersion_ThrowsInvalidFormat(string versionJson)
    {
        var store = new ProfileStore(_temp.File("version-shape.json"));
        WriteRaw(store, ValidDocument.Replace("\"version\": 1", $"\"version\": {versionJson}"));

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.InvalidFormat, error.Error);
    }

    [Theory]
    [MemberData(nameof(InvalidEnvelopeCases))]
    public void Load_InvalidEnvelopeShape_ThrowsInvalidFormat_AndKeepsFile(string json)
    {
        var store = new ProfileStore(_temp.File("envelope.json"));
        WriteRaw(store, json);
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.InvalidFormat, error.Error);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
    }

    [Theory]
    [MemberData(nameof(InvalidProfileShapeCases))]
    public void Load_InvalidProfileShape_ThrowsInvalidFormat_AndKeepsFile(string json)
    {
        var store = new ProfileStore(_temp.File("profile-shape.json"));
        WriteRaw(store, json);
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.InvalidFormat, error.Error);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
    }

    [Theory]
    [MemberData(nameof(InvalidProfileValueCases))]
    public void Load_InvalidProfileValue_ThrowsInvalidProfile_WithValidationCause(string json, string field)
    {
        var store = new ProfileStore(_temp.File("profile-value.json"));
        WriteRaw(store, json);
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.InvalidProfile, error.Error);
        ClientProfileValidationException cause = Assert.IsType<ClientProfileValidationException>(error.InnerException);
        Assert.Equal(field, cause.Field);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
    }

    [Fact]
    public void Load_TooLargeDocument_ThrowsDocumentTooLarge_AndKeepsFile()
    {
        var store = new ProfileStore(_temp.File("large.json"));
        WriteRaw(store, new string(' ', ProfileStore.MaxDocumentBytes + 1));
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Load());

        Assert.Equal(ProfileStoreError.DocumentTooLarge, error.Error);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
    }

    [Fact]
    public void Save_DefaultRefusesToOverwriteExistingValidFile()
    {
        var store = new ProfileStore(_temp.File("existing.json"));
        ClientProfile first = ClientProfile.DefaultLossy;
        ClientProfile second = ClientProfile.Basic;
        store.Save(first);
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Save(second));

        Assert.Equal(ProfileStoreError.AlreadyExists, error.Error);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
        Assert.Equal(first, store.Load());
        Assert.Single(Directory.GetFiles(_temp.Root));
    }

    [Fact]
    public void Save_DefaultRefusesToOverwriteExistingInvalidFile()
    {
        var store = new ProfileStore(_temp.File("invalid.json"));
        WriteRaw(store, "{ broken");
        byte[] original = File.ReadAllBytes(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Save(ClientProfile.DefaultLossy));

        Assert.Equal(ProfileStoreError.AlreadyExists, error.Error);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
        Assert.Single(Directory.GetFiles(_temp.Root));
    }

    [Fact]
    public void Save_ExplicitOverwrite_ReplacesExistingFileAtomically()
    {
        var store = new ProfileStore(_temp.File("existing.json"));
        store.Save(ClientProfile.DefaultLossy);
        ClientProfile replacement = ClientProfile.Basic;

        store.Save(replacement, overwrite: true);

        Assert.Equal(replacement, store.Load());
        Assert.Single(Directory.GetFiles(_temp.Root));
    }

    [Fact]
    public void Save_InvalidProfile_DoesNotTouchExistingInvalidFile()
    {
        var store = new ProfileStore(_temp.File("invalid.json"));
        WriteRaw(store, "{ broken");
        byte[] original = File.ReadAllBytes(store.FilePath);
        ClientProfile invalid = ClientProfile.DefaultLossy with { FecRepairs = 0, Harq = true };

        ClientProfileValidationException error = Assert.Throws<ClientProfileValidationException>(() => store.Save(invalid, overwrite: true));

        Assert.Equal(nameof(ClientProfile.FecRepairs), error.Field);
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
        Assert.Single(Directory.GetFiles(_temp.Root));
    }

    [Fact]
    public void Save_InvalidProfile_DoesNotCreateTargetFile()
    {
        var store = new ProfileStore(_temp.File("invalid.json"));
        ClientProfile invalid = ClientProfile.DefaultLossy with { ServerPort = 0 };

        Assert.Throws<ClientProfileValidationException>(() => store.Save(invalid));

        Assert.False(File.Exists(store.FilePath));
        Assert.Empty(Directory.GetFiles(_temp.Root));
    }

    [Fact]
    public void Save_WhenMoveFails_CleansTempFile_AndThrowsIoFailure()
    {
        var store = new ProfileStore(_temp.File("occupied"));
        Directory.CreateDirectory(store.FilePath);

        ProfileStoreException error = Assert.Throws<ProfileStoreException>(() => store.Save(ClientProfile.DefaultLossy));

        Assert.Equal(ProfileStoreError.IoFailure, error.Error);
        Assert.True(Directory.Exists(store.FilePath));
        Assert.Empty(Directory.GetFiles(_temp.Root));
    }

    private static void WriteRaw(ProfileStore store, string json) =>
        File.WriteAllText(store.FilePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "TsubasaSharp.Client.Core.Tests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string File(params string[] parts) => Path.Combine([Root, .. parts]);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Test cleanup is best effort; each test uses a unique directory.
        }
    }
}
