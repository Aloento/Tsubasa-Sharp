using System.Text.Json.Nodes;

namespace TsubasaSharp.Rollout.Tests;

/// <summary>A unique scratch directory removed after the test (best effort).</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        DirectoryPath = Path.Combine(Path.GetTempPath(), "tsubasa-rollout-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
    }

    public string DirectoryPath { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Stateful service fake: tracks the running release and lets tests override any callback.</summary>
internal sealed class FakeRolloutPlatform : IRolloutPlatform
{
    public List<string> Calls { get; } = [];

    public string? RunningReleaseId { get; set; }

    public HashSet<string> UnhealthyReleases { get; } = new(StringComparer.Ordinal);

    public Func<RolloutPreflightContext, CancellationToken, Task<RolloutPreflightDecision>>? PreflightHandler { get; set; }

    public Func<RolloutDrainContext, CancellationToken, Task>? DrainHandler { get; set; }

    public Func<RolloutStartContext, CancellationToken, Task>? StartHandler { get; set; }

    public Func<RolloutHealthContext, CancellationToken, Task<RolloutHealthDecision>>? HealthHandler { get; set; }

    public List<RolloutStartContext> Starts { get; } = [];

    public List<RolloutHealthContext> HealthChecks { get; } = [];

    public void ResetCalls()
    {
        Calls.Clear();
        Starts.Clear();
        HealthChecks.Clear();
    }

    public async Task<RolloutPreflightDecision> PreflightAsync(RolloutPreflightContext context, CancellationToken cancellationToken)
    {
        Calls.Add("preflight:" + context.Operation + ":" + context.Target.ReleaseId);
        return PreflightHandler is null ? RolloutPreflightDecision.Allow : await PreflightHandler(context, cancellationToken);
    }

    public async Task DrainAsync(RolloutDrainContext context, CancellationToken cancellationToken)
    {
        Calls.Add("drain:" + context.Operation);
        if (DrainHandler is not null)
        {
            await DrainHandler(context, cancellationToken);
            return;
        }

        RunningReleaseId = null;
    }

    public async Task StartAsync(RolloutStartContext context, CancellationToken cancellationToken)
    {
        Starts.Add(context);
        Calls.Add("start:" + context.Target.ReleaseId + (context.IsRecovery ? ":recovery" : ":normal"));
        if (StartHandler is not null)
        {
            await StartHandler(context, cancellationToken);
            return;
        }

        RunningReleaseId = context.Target.ReleaseId;
    }

    public async Task<RolloutHealthDecision> HealthCheckAsync(RolloutHealthContext context, CancellationToken cancellationToken)
    {
        HealthChecks.Add(context);
        Calls.Add("health:" + context.Target.ReleaseId + (context.IsRecovery ? ":recovery" : ":normal"));
        if (HealthHandler is not null)
        {
            return await HealthHandler(context, cancellationToken);
        }

        if (!string.Equals(RunningReleaseId, context.Target.ReleaseId, StringComparison.Ordinal))
        {
            return RolloutHealthDecision.Unhealthy("release is not running");
        }

        return UnhealthyReleases.Contains(context.Target.ReleaseId)
            ? RolloutHealthDecision.Unhealthy("simulated unhealthy release")
            : RolloutHealthDecision.Ok;
    }
}

/// <summary>Builders for zip and tar.gz archives used by tests.</summary>
internal static class TestArchive
{
    public static void CreateZipFromFiles(string path, IReadOnlyDictionary<string, string> files)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in files)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(content);
        }
    }

    public static void CreateTarGzFromFiles(string path, IReadOnlyDictionary<string, string> files)
    {
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: false);
        using var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false);
        foreach (var (name, content) in files)
        {
            AddTarFile(writer, name, content);
        }
    }

    public static void AddTarFile(TarWriter writer, string name, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(bytes) };
        writer.WriteEntry(entry);
    }

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static string ReSign(string manifestJson, ECDsa key, string keyId, Action<JsonObject> mutate)
    {
        var node = JsonNode.Parse(manifestJson)!.AsObject();
        mutate(node);
        using var document = JsonDocument.Parse(node.ToJsonString());
        var canonical = ReleaseManifestJson.CanonicalizeManifestPayload(document.RootElement);
        var signature = key.SignData(canonical, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        node["signature"]!["value"] = Convert.ToBase64String(signature);
        node["signature"]!["keyId"] = keyId;
        node["signature"]!["algorithm"] = ReleaseManifestVerifier.SignatureAlgorithm;
        return node.ToJsonString();
    }
}

internal sealed record TestPackage(string ManifestPath, string ArtifactPath, ReleaseManifest Manifest, string ManifestJson);

/// <summary>A self-contained rollout workspace: temp layout, in-memory P-256 key, trust store, fake platform and artifact builders.</summary>
internal sealed class RolloutTestBench : IDisposable
{
    public const string RuntimeIdentifier = "linux-x64";
    public static readonly string[] RequiredFiles = ["tsubasa-sharp"];

    public RolloutTestBench()
    {
        Temp = new TempDirectory();
        Layout = new RolloutLayout(Path.Combine(Temp.DirectoryPath, "root"));
        SigningKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Signer = new ReleaseManifestSigner(SigningKey, "release-test");
        Trust = new ReleaseTrustStore(Signer.CreateVerificationKey());
        ArtifactsDirectory = Path.Combine(Temp.DirectoryPath, "artifacts");
        Directory.CreateDirectory(ArtifactsDirectory);
    }

    public TempDirectory Temp { get; }

    public RolloutLayout Layout { get; }

    public FakeRolloutPlatform Platform { get; } = new();

    public ECDsa SigningKey { get; }

    public ReleaseManifestSigner Signer { get; }

    public ReleaseTrustStore Trust { get; }

    public string ArtifactsDirectory { get; }

    public RolloutOrchestrator CreateOrchestrator(
        RolloutOptions? options = null,
        RolloutHooks? hooks = null,
        FakeRolloutPlatform? platform = null,
        ReleaseTrustStore? trust = null) =>
        new(
            Layout,
            platform ?? Platform,
            trust ?? Trust,
            options ?? new RolloutOptions { RuntimeIdentifier = RuntimeIdentifier, RequiredPayloadFiles = RequiredFiles },
            hooks ?? new RolloutHooks());

    public static Dictionary<string, string> PayloadFiles(string version, string? marker = null)
    {
        var suffix = marker is null ? string.Empty : ":" + marker;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tsubasa-sharp"] = "binary:" + version + suffix,
            ["share/release.txt"] = "release:" + version + suffix,
        };
    }

    /// <summary>Seeds an already installed release directly (the first installation is outside the orchestrator).</summary>
    public RolloutState SeedActive(string version, string? marker = null, IReadOnlyDictionary<string, string>? files = null)
    {
        var payload = files ?? PayloadFiles(version, marker);
        var parse = SemanticVersion.Parse(version);
        var sha256 = TestArchive.Sha256Hex("seeded-artifact:" + version + ":" + (marker ?? string.Empty));
        var releaseId = ReleaseIdentity.Create(parse, sha256);
        var directory = Layout.GetReleaseDirectory(releaseId);
        Directory.CreateDirectory(directory);
        foreach (var (relativePath, content) in payload)
        {
            var fullPath = PathRules.CombineUnderRoot(directory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
        }

        var state = new RolloutState
        {
            ActiveReleaseId = releaseId,
            ActiveVersion = version,
            ActiveSha256 = sha256,
            Generation = 1,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        new RolloutStore(Layout).WriteState(state);
        Platform.RunningReleaseId = releaseId;
        return state;
    }

    public TestPackage BuildPackage(
        string version,
        string? marker = null,
        string? minVersion = null,
        string? releaseNotes = null,
        IReadOnlyDictionary<string, string>? files = null,
        bool tarGz = false,
        string runtimeIdentifier = RuntimeIdentifier,
        ReleaseManifestSigner? signer = null,
        string? artifactFileName = null,
        DateTimeOffset? publishedAt = null,
        string? artifactPathOverride = null)
    {
        var payload = files ?? PayloadFiles(version, marker);
        var extension = tarGz ? ".tar.gz" : ".zip";
        var fileName = artifactFileName ?? $"tsubasa-sharp-{version}-{runtimeIdentifier}-{Guid.NewGuid().ToString("N")[..8]}{extension}";
        var artifactPath = Path.Combine(ArtifactsDirectory, fileName);
        if (tarGz)
        {
            TestArchive.CreateTarGzFromFiles(artifactPath, payload);
        }
        else
        {
            TestArchive.CreateZipFromFiles(artifactPath, payload);
        }

        var bytes = File.ReadAllBytes(artifactPath);
        var manifest = new ReleaseManifest
        {
            Version = SemanticVersion.Parse(version),
            RuntimeIdentifier = runtimeIdentifier,
            ArtifactPath = artifactPathOverride ?? fileName,
            Sha256 = TestArchive.Sha256Hex(bytes),
            MinVersion = minVersion is null ? null : SemanticVersion.Parse(minVersion),
            ReleaseNotes = releaseNotes,
            PublishedAt = publishedAt ?? new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero),
        };
        var manifestJson = (signer ?? Signer).Sign(manifest);
        var manifestPath = Path.Combine(ArtifactsDirectory, $"manifest-{Guid.NewGuid():N}.json");
        File.WriteAllText(manifestPath, manifestJson);
        return new TestPackage(manifestPath, artifactPath, manifest, manifestJson);
    }

    public UpgradeRequest Request(TestPackage package) => new()
    {
        ManifestFilePath = package.ManifestPath,
        ArtifactDirectory = ArtifactsDirectory,
    };

    public RolloutState ReadState() => new RolloutStore(Layout).ReadState();

    public static Dictionary<string, string> Tree(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToDictionary(
                path => Path.GetRelativePath(directory, path).Replace('\\', '/'),
                path => TestArchive.Sha256Hex(File.ReadAllBytes(path)),
                StringComparer.Ordinal);

    public static Dictionary<string, string> TreeFromFiles(IReadOnlyDictionary<string, string> files) =>
        files.ToDictionary(pair => pair.Key, pair => TestArchive.Sha256Hex(pair.Value), StringComparer.Ordinal);

    public static string[] BackupDirectories(RolloutLayout layout) =>
        Directory.Exists(layout.BackupsDirectory) ? Directory.GetDirectories(layout.BackupsDirectory).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray() : [];

    public static string[] ReleaseDirectories(RolloutLayout layout) =>
        Directory.Exists(layout.ReleasesDirectory) ? Directory.GetDirectories(layout.ReleasesDirectory).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray() : [];

    public static string[] StagingEntries(RolloutLayout layout) =>
        Directory.Exists(layout.StagingDirectory) ? Directory.GetFileSystemEntries(layout.StagingDirectory).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray() : [];

    public void Dispose()
    {
        SigningKey.Dispose();
        Temp.Dispose();
    }
}
