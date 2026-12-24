using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TsubasaSharp.Client.Core;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ClientProfileDocument
{
    public required string Schema { get; init; }
    public required int Version { get; init; }
    public required ClientProfile Profile { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ClientProfileDocument))]
internal sealed partial class ClientCoreJsonContext : JsonSerializerContext;

public enum ProfileStoreError
{
    NotFound,
    IoFailure,
    DocumentTooLarge,
    InvalidJson,
    InvalidFormat,
    UnsupportedSchema,
    UnsupportedVersion,
    InvalidProfile,
    AlreadyExists,
}

public sealed class ProfileStoreException : Exception
{
    public ProfileStoreException(ProfileStoreError error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    public ProfileStoreError Error { get; }
}

public sealed class ProfileStore
{
    public const string Schema = "tsubasa-sharp.client-profile";
    public const int CurrentVersion = 1;
    public const int MaxDocumentBytes = 16 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public ProfileStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            FilePath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("The profile path is not valid.", nameof(path), ex);
        }
    }

    public string FilePath { get; }

    public ClientProfile Load()
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(FilePath))
            {
                throw NotFound();
            }

            var info = new FileInfo(FilePath);
            if (info.Length > MaxDocumentBytes)
            {
                throw TooLarge();
            }

            bytes = File.ReadAllBytes(FilePath);
        }
        catch (ProfileStoreException)
        {
            throw;
        }
        catch (FileNotFoundException ex)
        {
            throw NotFound(ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw NotFound(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ProfileStoreException(ProfileStoreError.IoFailure, $"Could not read profile file: {ex.Message}", ex);
        }

        if (bytes.Length > MaxDocumentBytes)
        {
            throw TooLarge();
        }

        JsonDocument parsedDocument;
        try
        {
            parsedDocument = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        }
        catch (JsonException ex)
        {
            throw new ProfileStoreException(ProfileStoreError.InvalidJson, $"The profile document is not valid JSON: {ex.Message}", ex);
        }

        using JsonDocument document = parsedDocument;
        try
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw InvalidFormat("The profile envelope must be a JSON object.");
            }

            var envelopeNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (property.Name is not ("schema" or "version" or "profile") || !envelopeNames.Add(property.Name))
                {
                    throw InvalidFormat("The envelope must contain exactly one schema, version, and profile property.");
                }
            }

            if (!root.TryGetProperty("schema", out JsonElement schemaElement) ||
                !root.TryGetProperty("version", out JsonElement versionElement) ||
                !root.TryGetProperty("profile", out JsonElement profileElement))
            {
                throw InvalidFormat("The envelope requires schema, version, and profile properties.");
            }

            if (schemaElement.ValueKind != JsonValueKind.String)
            {
                throw InvalidFormat("The envelope schema must be a string.");
            }

            if (!string.Equals(schemaElement.GetString(), Schema, StringComparison.Ordinal))
            {
                throw new ProfileStoreException(ProfileStoreError.UnsupportedSchema, $"Unsupported profile schema '{schemaElement.GetString()}'; expected '{Schema}'.");
            }

            if (versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out int version))
            {
                throw InvalidFormat("The envelope version must be an integer.");
            }

            if (version != CurrentVersion)
            {
                throw new ProfileStoreException(ProfileStoreError.UnsupportedVersion, $"Unsupported profile version {version}; expected {CurrentVersion}.");
            }

            if (profileElement.ValueKind != JsonValueKind.Object)
            {
                throw InvalidFormat("The envelope profile must be an object.");
            }

            var profileNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in profileElement.EnumerateObject())
            {
                if (!profileNames.Add(property.Name))
                {
                    throw InvalidFormat($"Profile property '{property.Name}' appears more than once.");
                }
            }

            ClientProfileDocument profileDocument = JsonSerializer.Deserialize(bytes, ClientCoreJsonContext.Default.ClientProfileDocument)
                ?? throw InvalidFormat("The profile document is empty.");
            profileDocument.Profile.Validate();
            return profileDocument.Profile;
        }
        catch (ProfileStoreException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new ProfileStoreException(ProfileStoreError.InvalidFormat, $"The profile document is not valid: {ex.Message}", ex);
        }
        catch (ClientProfileValidationException ex)
        {
            throw new ProfileStoreException(ProfileStoreError.InvalidProfile, $"The profile is invalid: {ex.Message}", ex);
        }
    }

    public void Save(ClientProfile profile, bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();

        byte[] bytes;
        try
        {
            var profileDocument = new ClientProfileDocument
            {
                Schema = Schema,
                Version = CurrentVersion,
                Profile = profile,
            };
            string json = JsonSerializer.Serialize(profileDocument, ClientCoreJsonContext.Default.ClientProfileDocument);
            bytes = Utf8NoBom.GetBytes(json + "\n");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ProfileStoreException(ProfileStoreError.InvalidProfile, $"The profile could not be serialized: {ex.Message}", ex);
        }

        if (bytes.Length > MaxDocumentBytes)
        {
            throw new ProfileStoreException(ProfileStoreError.InvalidProfile, $"The serialized profile exceeds {MaxDocumentBytes} bytes.");
        }

        if (!overwrite && File.Exists(FilePath))
        {
            throw AlreadyExists();
        }

        string? directory = Path.GetDirectoryName(FilePath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new ProfileStoreException(ProfileStoreError.IoFailure, "The profile path has no parent directory.");
        }

        string tempPath = Path.Combine(directory, $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(tempPath, FilePath, overwrite);
            }
            catch (IOException ex) when (!overwrite && File.Exists(FilePath))
            {
                throw AlreadyExists(ex);
            }
        }
        catch (ProfileStoreException)
        {
            TryDeleteTemp(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
        {
            TryDeleteTemp(tempPath);
            throw new ProfileStoreException(ProfileStoreError.IoFailure, $"Could not save profile file: {ex.Message}", ex);
        }
    }

    private static void TryDeleteTemp(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Best effort only; the target was never replaced if the move did not finish.
        }
    }

    private ProfileStoreException NotFound(Exception? innerException = null) =>
        new(ProfileStoreError.NotFound, "The profile file does not exist.", innerException);

    private static ProfileStoreException TooLarge() =>
        new(ProfileStoreError.DocumentTooLarge, $"The profile document exceeds {MaxDocumentBytes} bytes.");

    private static ProfileStoreException InvalidFormat(string message) =>
        new(ProfileStoreError.InvalidFormat, message);

    private ProfileStoreException AlreadyExists(Exception? innerException = null) =>
        new(ProfileStoreError.AlreadyExists, "The profile file already exists; pass overwrite: true to replace it explicitly.", innerException);
}
