using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Share;

/// <summary>Stable error codes for verifying a secret-free share export document.</summary>
public enum ShareExportError
{
    /// <summary>The document is valid and its integrity checksum matches.</summary>
    None = 0,
    /// <summary>The document text is null, empty, or whitespace only.</summary>
    EmptyInput,
    /// <summary>The document text exceeds <see cref="ShareExport.MaxDocumentLength"/> characters.</summary>
    TooLarge,
    /// <summary>The text is not a JSON object within the allowed shape.</summary>
    InvalidJson,
    /// <summary>An object contains a property that is not part of the export schema.</summary>
    UnexpectedProperty,
    /// <summary>An object contains the same property more than once.</summary>
    DuplicateProperty,
    /// <summary>An object is missing a required property.</summary>
    MissingProperty,
    /// <summary>The schema name is not <see cref="ShareExport.Schema"/>.</summary>
    InvalidSchema,
    /// <summary>The schemaVersion is not <see cref="ShareExport.SchemaVersion"/>.</summary>
    UnsupportedVersion,
    /// <summary>The containsSecret flag is true; a secret-free export must set it to false.</summary>
    ContainsSecret,
    /// <summary>The encrypted flag is true; this format is explicitly unencrypted.</summary>
    EncryptedFlag,
    /// <summary>A field has the wrong JSON type or an invalid value, or the warning text differs.</summary>
    InvalidField,
    /// <summary>The stored SHA-256 checksum does not match the profile content.</summary>
    IntegrityMismatch,
}

/// <summary>
/// Secret-free local export of a share profile. The JSON and text forms contain no password and no
/// password-derived digest. The JSON document is versioned and carries an unkeyed SHA-256 checksum that
/// only detects accidental modification: it provides no confidentiality, is not a signature or MAC, and
/// the document is explicitly not an encrypted backup.
/// </summary>
public static class ShareExport
{
    /// <summary>Schema name written to and required by the JSON export.</summary>
    public const string Schema = "tsubasa-sharp.share.export";

    /// <summary>Schema version written to and required by the JSON export.</summary>
    public const int SchemaVersion = 1;

    /// <summary>Maximum accepted JSON export length in UTF-16 code units.</summary>
    public const int MaxDocumentLength = 16 * 1024;

    /// <summary>Warning embedded in exports: secret-free, unencrypted, diagnostic only.</summary>
    public const string Warning =
        "Secret-free diagnostic export: the password is not included. This is not an encrypted backup.";

    private static readonly string[] RootProperties =
    [
        "schema", "schemaVersion", "containsSecret", "encrypted", "warning", "profile", "integritySha256",
    ];

    private static readonly string[] ProfileProperties =
    [
        "name", "host", "port", "fecGeneration", "fecRepairs", "harq", "reorder", "obfsPrefix", "passwordEnvironmentVariable",
    ];

    /// <summary>
    /// Produces a versioned, secret-free JSON export with an unkeyed SHA-256 integrity checksum. The input
    /// profile is validated first (throwing <see cref="ShareUriException"/> on failure); its password is
    /// never written, hashed into the document, or otherwise represented.
    /// </summary>
    public static string ToJson(ShareProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ExportedProfile exported = ExportedProfile.FromShareProfile(profile.NormalizeAndValidate());
        byte[] profileJson = WriteProfileJson(exported);
        byte[] digest = SHA256.HashData(profileJson);

        byte[] jsonBytes;
        using (var stream = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", Schema);
                writer.WriteNumber("schemaVersion", SchemaVersion);
                writer.WriteBoolean("containsSecret", false);
                writer.WriteBoolean("encrypted", false);
                writer.WriteString("warning", Warning);
                writer.WritePropertyName("profile");
                writer.WriteRawValue(profileJson, skipInputValidation: true);
                writer.WriteString("integritySha256", Convert.ToHexString(digest).ToLowerInvariant());
                writer.WriteEndObject();
            }

            jsonBytes = stream.ToArray();
        }

        // Normalize indentation newlines so the document is byte-identical across operating systems.
        return Encoding.UTF8.GetString(jsonBytes).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>
    /// Produces a secret-free, human-readable diagnostic description. The password line is always redacted.
    /// The input profile is validated first (throwing <see cref="ShareUriException"/> on failure).
    /// </summary>
    public static string ToText(ShareProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ShareProfile normalized = profile.NormalizeAndValidate();
        string[] lines =
        [
            "Tsubasa-Sharp share profile (secret-free)",
            "Name: " + normalized.Name,
            "Server: " + normalized.FormatServerEndpoint(),
            $"FEC: generation={normalized.FecGeneration}, repairs={normalized.FecRepairs}, harq={(normalized.Harq ? "true" : "false")}",
            "Reorder: " + (normalized.Reorder ? "true" : "false"),
            "ObfsPrefix: " + ShareRules.ToText(normalized.ObfsPrefix),
            "Password environment variable: " + normalized.PasswordEnvironmentVariable,
            "Password: <redacted>",
            "Notice: " + Warning,
        ];
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Verifies a JSON export produced by <see cref="ToJson"/>: schema, version, explicit non-secret/
    /// non-encrypted flags, warning, field types and ranges, canonical host, and the SHA-256 checksum.
    /// Unknown, duplicate, and missing properties are rejected. No password field is accepted.
    /// One leading UTF-8 BOM (U+FEFF) is tolerated for documents loaded from files.
    /// </summary>
    public static bool TryVerifyJson(string? json, out ShareExportError error)
    {
        if (json is not null && json.Length > 0 && json[0] == '\uFEFF')
        {
            json = json[1..];
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            error = ShareExportError.EmptyInput;
            return false;
        }

        if (json.Length > MaxDocumentLength)
        {
            error = ShareExportError.TooLarge;
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
        }
        catch (JsonException)
        {
            error = ShareExportError.InvalidJson;
            return false;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = ShareExportError.InvalidJson;
                return false;
            }

            var rootValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            error = ReadProperties(root, RootProperties, rootValues);
            if (error != ShareExportError.None)
            {
                return false;
            }

            if (rootValues["schema"].ValueKind != JsonValueKind.String ||
                !string.Equals(rootValues["schema"].GetString(), Schema, StringComparison.Ordinal))
            {
                error = ShareExportError.InvalidSchema;
                return false;
            }

            if (rootValues["schemaVersion"].ValueKind != JsonValueKind.Number ||
                !rootValues["schemaVersion"].TryGetInt32(out int version))
            {
                error = ShareExportError.InvalidField;
                return false;
            }

            if (version != SchemaVersion)
            {
                error = ShareExportError.UnsupportedVersion;
                return false;
            }

            if (rootValues["containsSecret"].ValueKind != JsonValueKind.False)
            {
                error = rootValues["containsSecret"].ValueKind == JsonValueKind.True
                    ? ShareExportError.ContainsSecret
                    : ShareExportError.InvalidField;
                return false;
            }

            if (rootValues["encrypted"].ValueKind != JsonValueKind.False)
            {
                error = rootValues["encrypted"].ValueKind == JsonValueKind.True
                    ? ShareExportError.EncryptedFlag
                    : ShareExportError.InvalidField;
                return false;
            }

            if (rootValues["warning"].ValueKind != JsonValueKind.String ||
                !string.Equals(rootValues["warning"].GetString(), Warning, StringComparison.Ordinal))
            {
                error = ShareExportError.InvalidField;
                return false;
            }

            if (rootValues["profile"].ValueKind != JsonValueKind.Object)
            {
                error = ShareExportError.InvalidField;
                return false;
            }

            var profileValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            error = ReadProperties(rootValues["profile"], ProfileProperties, profileValues);
            if (error != ShareExportError.None)
            {
                return false;
            }

            error = ShareExportError.InvalidField;
            if (!TryReadString(profileValues, "name", out string name) || ShareRules.ValidateName(name) != ShareUriError.None)
            {
                return false;
            }

            if (!TryReadString(profileValues, "host", out string hostText) ||
                !ShareHost.TryNormalize(hostText, out string host) ||
                !string.Equals(host, hostText, StringComparison.Ordinal))
            {
                return false;
            }

            if (!TryReadInt(profileValues, "port", out int port) ||
                port is < ShareProfile.MinServerPort or > ShareProfile.MaxServerPort)
            {
                return false;
            }

            if (!TryReadInt(profileValues, "fecGeneration", out int fecGeneration) ||
                fecGeneration is < ShareProfile.MinFecGeneration or > ShareProfile.MaxFecGeneration)
            {
                return false;
            }

            if (!TryReadInt(profileValues, "fecRepairs", out int fecRepairs) ||
                fecRepairs is < ShareProfile.MinFecRepairs or > ShareProfile.MaxFecRepairs)
            {
                return false;
            }

            if (!TryReadBool(profileValues, "harq", out bool harq) ||
                !TryReadBool(profileValues, "reorder", out bool reorder) ||
                (harq && fecRepairs == 0))
            {
                return false;
            }

            if (!TryReadString(profileValues, "obfsPrefix", out string prefixText) ||
                !ShareRules.TryParseObfsPrefix(prefixText, out ObfsPrefix obfsPrefix))
            {
                return false;
            }

            if (!TryReadString(profileValues, "passwordEnvironmentVariable", out string environmentVariable) ||
                !ShareRules.IsValidEnvironmentVariable(environmentVariable))
            {
                return false;
            }

            error = ShareExportError.IntegrityMismatch;
            if (!TryReadString(rootValues, "integritySha256", out string integrity) || integrity.Length != 64)
            {
                return false;
            }

            byte[] expected;
            try
            {
                expected = Convert.FromHexString(integrity);
            }
            catch (FormatException)
            {
                return false;
            }

            if (expected.Length != 32)
            {
                return false;
            }

            var exported = new ExportedProfile
            {
                Name = name,
                Host = host,
                Port = port,
                FecGeneration = fecGeneration,
                FecRepairs = fecRepairs,
                Harq = harq,
                Reorder = reorder,
                ObfsPrefix = obfsPrefix,
                PasswordEnvironmentVariable = environmentVariable,
            };
            byte[] actual = SHA256.HashData(WriteProfileJson(exported));
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            {
                return false;
            }

            error = ShareExportError.None;
            return true;
        }
    }

    private static ShareExportError ReadProperties(
        JsonElement element,
        string[] allowed,
        Dictionary<string, JsonElement> values)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (Array.IndexOf(allowed, property.Name) < 0)
            {
                return ShareExportError.UnexpectedProperty;
            }

            if (!values.TryAdd(property.Name, property.Value))
            {
                return ShareExportError.DuplicateProperty;
            }
        }

        foreach (string name in allowed)
        {
            if (!values.ContainsKey(name))
            {
                return ShareExportError.MissingProperty;
            }
        }

        return ShareExportError.None;
    }

    private static bool TryReadString(Dictionary<string, JsonElement> values, string name, out string value)
    {
        JsonElement element = values[name];
        if (element.ValueKind != JsonValueKind.String)
        {
            value = string.Empty;
            return false;
        }

        string? text = element.GetString();
        if (text is null)
        {
            value = string.Empty;
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryReadInt(Dictionary<string, JsonElement> values, string name, out int value)
    {
        JsonElement element = values[name];
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out value))
        {
            value = 0;
            return false;
        }

        return true;
    }

    private static bool TryReadBool(Dictionary<string, JsonElement> values, string name, out bool value)
    {
        JsonElement element = values[name];
        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        value = false;
        return false;
    }

    private static byte[] WriteProfileJson(ExportedProfile profile)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("name", profile.Name);
            writer.WriteString("host", profile.Host);
            writer.WriteNumber("port", profile.Port);
            writer.WriteNumber("fecGeneration", profile.FecGeneration);
            writer.WriteNumber("fecRepairs", profile.FecRepairs);
            writer.WriteBoolean("harq", profile.Harq);
            writer.WriteBoolean("reorder", profile.Reorder);
            writer.WriteString("obfsPrefix", ShareRules.ToText(profile.ObfsPrefix));
            writer.WriteString("passwordEnvironmentVariable", profile.PasswordEnvironmentVariable);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private sealed class ExportedProfile
    {
        public required string Name { get; init; }
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required int FecGeneration { get; init; }
        public required int FecRepairs { get; init; }
        public required bool Harq { get; init; }
        public required bool Reorder { get; init; }
        public required ObfsPrefix ObfsPrefix { get; init; }
        public required string PasswordEnvironmentVariable { get; init; }

        public static ExportedProfile FromShareProfile(ShareProfile profile) => new()
        {
            Name = profile.Name,
            Host = profile.ServerHost,
            Port = profile.ServerPort,
            FecGeneration = profile.FecGeneration,
            FecRepairs = profile.FecRepairs,
            Harq = profile.Harq,
            Reorder = profile.Reorder,
            ObfsPrefix = profile.ObfsPrefix,
            PasswordEnvironmentVariable = profile.PasswordEnvironmentVariable,
        };
    }
}
