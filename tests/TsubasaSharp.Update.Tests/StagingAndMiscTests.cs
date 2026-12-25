using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace TsubasaSharp.Update.Tests;

public sealed class SemanticVersionTests
{
    [Theory]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta", -1)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11", -1)]
    [InlineData("1.0.0-rc.1", "1.0.0-rc.1+build.5", 0)]
    [InlineData("1.0.0-alpha", "1.0.0", -1)]
    [InlineData("1.0.0", "1.0.0+build", 0)]
    [InlineData("1.10.0", "1.9.0", 1)]
    [InlineData("2.0.0", "10.0.0", -1)]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2", 1)]
    public void SemVerPrecedenceFollowsSpec(string left, string right, int expected)
    {
        UpdateSemanticVersion l = UpdateSemanticVersion.Parse(left);
        UpdateSemanticVersion r = UpdateSemanticVersion.Parse(right);
        Assert.Equal(expected, Math.Sign(l.CompareTo(r)));
        Assert.Equal(expected, Math.Sign(UpdateSemanticVersion.Parse(right).CompareTo(UpdateSemanticVersion.Parse(left))) * -1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("01.2.3")]
    [InlineData("1.02.3")]
    [InlineData("1.2.03")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3-alpha..1")]
    [InlineData("v1.2.3")]
    public void InvalidSemVerIsRejected(string value)
    {
        Assert.False(UpdateSemanticVersion.TryParse(value, out _));
        Assert.Throws<FormatException>(() => UpdateSemanticVersion.Parse(value));
    }

    [Fact]
    public void ProductVersionFallsBackFromInformationalToAssemblyVersion()
    {
        Assert.True(UpdateVersionProvider.TryParseProductVersion("1.2.3+abcdef", new Version(9, 9, 9), out UpdateSemanticVersion parsed));
        Assert.Equal("1.2.3+abcdef", parsed.ToString());
        Assert.True(UpdateVersionProvider.TryParseProductVersion("2.3.4-rc.1+meta", null, out UpdateSemanticVersion pre));
        Assert.Equal("2.3.4-rc.1+meta", pre.ToString());
        Assert.True(UpdateVersionProvider.TryParseProductVersion("not-a-version", new Version(4, 5, 6), out UpdateSemanticVersion fallback));
        Assert.Equal("4.5.6", fallback.ToString());
        Assert.False(UpdateVersionProvider.TryParseProductVersion(null, null, out _));
        Assert.True(UpdateVersionProvider.TryGetCurrentVersion(out UpdateSemanticVersion currentVersion, typeof(UpdateFeedVerifier).Assembly));
        Assert.True(currentVersion.Major >= 0);
    }

    [Fact]
    public void PlatformHelpersRoundTripAndDetectHost()
    {
        foreach (UpdatePlatform platform in Enum.GetValues<UpdatePlatform>())
        {
            Assert.True(UpdatePlatforms.TryParsePlatform(UpdatePlatforms.ToFeedValue(platform), out UpdatePlatform parsed));
            Assert.Equal(platform, parsed);
        }
        foreach (UpdateAssetKind kind in Enum.GetValues<UpdateAssetKind>())
        {
            Assert.True(UpdatePlatforms.TryParseAssetKind(UpdatePlatforms.ToFeedValue(kind), out UpdateAssetKind parsed));
            Assert.Equal(kind, parsed);
        }
        Assert.False(UpdatePlatforms.TryParsePlatform("Windows", out _));
        Assert.False(UpdatePlatforms.TryParseAssetKind("exe", out _));
        UpdatePlatform? host = UpdatePlatforms.DetectCurrentPlatform();
        Assert.NotNull(host);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(UpdatePlatform.Windows, host);
            string? rid = UpdatePlatforms.DetectRuntimeIdentifier();
            Assert.NotNull(rid);
            Assert.StartsWith("win-", rid, StringComparison.Ordinal);
        }
        Assert.Null(UpdatePlatforms.DetectRuntimeIdentifier(UpdatePlatform.Android));
    }
}

public sealed class StagingStoreAndPathTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);

    private static StagedUpdate CreateStaged(
        string root, UpdatePlatform platform, string version, UpdateAssetKind kind, string? rid, IReadOnlyList<string>? abis,
        string assetFile, byte[] content, DateTimeOffset stagedAt, string? shaOverride = null)
    {
        UpdateSemanticVersion semver = UpdateSemanticVersion.Parse(version);
        string directory = UpdateStagingPaths.GetEntryDirectory(root, platform, semver, kind, rid, abis);
        Directory.CreateDirectory(directory);
        string assetPath = Path.Combine(directory, assetFile);
        File.WriteAllBytes(assetPath, content);
        var record = new StagedUpdateRecord(
            platform, kind, semver, rid, abis, new Uri("https://updates.example.test/files/" + assetFile),
            shaOverride ?? TestSupport.Sha256Hex(content), content.LongLength, stagedAt, UpdateStageState.Staged, assetFile);
        string statePath = Path.Combine(directory, UpdateStagingPaths.StateFileName);
        File.WriteAllBytes(statePath, StagedUpdateStateJson.Serialize(record));
        return new StagedUpdate(record, assetPath, statePath);
    }

    [Fact]
    public void StagedUpdatesAreListedNewestFirstAndPrunedByAge()
    {
        using var workspace = new TestSupport.TestWorkspace();
        byte[] content = Encoding.UTF8.GetBytes("cached update bytes");
        StagedUpdate oldest = CreateStaged(workspace.Root, UpdatePlatform.Windows, "1.0.0", UpdateAssetKind.Installer, "win-x64", null, "TsubasaSharp-1.0.0-win-x64.zip", content, Now.AddDays(-30));
        StagedUpdate middle = CreateStaged(workspace.Root, UpdatePlatform.Linux, "1.1.0", UpdateAssetKind.Cli, "linux-x64", null, "TsubasaSharp-1.1.0-linux-x64.tar.gz", content, Now.AddDays(-10));
        StagedUpdate newest = CreateStaged(workspace.Root, UpdatePlatform.Windows, "1.2.0", UpdateAssetKind.Cli, "win-x64", null, "TsubasaSharp-1.2.0-win-x64.zip", content, Now.AddDays(-1));
        var store = new UpdateStagingStore(workspace.Root);

        IReadOnlyList<StagedUpdate> listed = store.GetStagedUpdates(verifyHash: true);

        Assert.Equal(3, listed.Count);
        Assert.Equal("1.2.0", listed[0].Version.ToString());
        Assert.Equal("1.1.0", listed[1].Version.ToString());
        Assert.Equal("1.0.0", listed[2].Version.ToString());
        Assert.All(listed, update => Assert.True(UpdateStagingPaths.IsPathUnderRoot(store.UpdatesRoot, update.AssetPath)));
        Assert.Equal(2, store.Prune(TimeSpan.FromDays(5), Now));
        StagedUpdate remaining = Assert.Single(store.GetStagedUpdates(verifyHash: true));
        Assert.Equal(newest.AssetPath, remaining.AssetPath);
        Assert.False(File.Exists(oldest.AssetPath));
        Assert.False(File.Exists(middle.AssetPath));
        Assert.Equal(1, store.Prune(null, Now));
        Assert.Empty(store.GetStagedUpdates(verifyHash: true));
        Assert.Empty(Directory.GetFiles(workspace.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void HashVerificationFiltersTamperedAssetsWithoutTouchingThem()
    {
        using var workspace = new TestSupport.TestWorkspace();
        byte[] content = Encoding.UTF8.GetBytes("hash verified content");
        StagedUpdate staged = CreateStaged(workspace.Root, UpdatePlatform.Windows, "1.0.0", UpdateAssetKind.Installer, "win-x64", null, "TsubasaSharp-1.0.0-win-x64.zip", content, Now);
        var store = new UpdateStagingStore(workspace.Root);
        byte[] tampered = content.ToArray();
        tampered[0] ^= 0x01;
        File.WriteAllBytes(staged.AssetPath, tampered);

        Assert.Single(store.GetStagedUpdates(verifyHash: false));
        Assert.Empty(store.GetStagedUpdates(verifyHash: true));
        Assert.True(File.Exists(staged.AssetPath));
    }

    [Fact]
    public void TamperedStateAndUnsafePathsAreRejectedAndRemoveRefusesOutsideFiles()
    {
        using var workspace = new TestSupport.TestWorkspace();
        byte[] content = Encoding.UTF8.GetBytes("state protection content");
        const string file = "TsubasaSharp-2.0.0-win-x64.zip";
        StagedUpdate staged = CreateStaged(workspace.Root, UpdatePlatform.Windows, "2.0.0", UpdateAssetKind.Installer, "win-x64", null, file, content, Now);
        var store = new UpdateStagingStore(workspace.Root);
        string stateText = File.ReadAllText(staged.StatePath);
        string outside = Path.Combine(workspace.Root, "outside.txt");
        File.WriteAllText(outside, "do not delete");

        JsonObject state = JsonNode.Parse(stateText)!.AsObject();
        state["unknown"] = true;
        File.WriteAllText(staged.StatePath, state.ToJsonString());
        Assert.Empty(store.GetStagedUpdates());
        Assert.Equal(0, store.Prune(null, Now));

        state.Remove("unknown");
        state["assetFile"] = "../outside.txt";
        File.WriteAllText(staged.StatePath, state.ToJsonString());
        Assert.Empty(store.GetStagedUpdates());
        Assert.Null(StagedUpdateStateJson.TryParse(Encoding.UTF8.GetBytes(stateText.Replace("\"state\": \"staged\",", "\"state\": \"staged\",\n  \"state\": \"staged\",", StringComparison.Ordinal))));
        Assert.Null(StagedUpdateStateJson.TryParse(new byte[40_000]));
        Assert.True(File.Exists(outside));

        var record = new StagedUpdateRecord(
            UpdatePlatform.Windows, UpdateAssetKind.Installer, UpdateSemanticVersion.Parse("2.0.0"), "win-x64", null,
            new Uri("https://updates.example.test/files/" + file), TestSupport.Sha256Hex(content), content.LongLength, Now,
            UpdateStageState.Staged, file);
        var forged = new StagedUpdate(record, outside, staged.StatePath);
        Assert.Throws<ArgumentException>(() => store.Remove(forged));
        Assert.True(File.Exists(outside));
        Assert.Equal(0, store.Prune(null, Now));
    }

    [Fact]
    public void CleanupRemovesOldTempsAndInvalidTreesButKeepsValidAndFreshFiles()
    {
        using var workspace = new TestSupport.TestWorkspace();
        DateTimeOffset oldTime = Now.AddDays(-30);
        byte[] content = Encoding.UTF8.GetBytes("valid old staged update");
        StagedUpdate valid = CreateStaged(workspace.Root, UpdatePlatform.Windows, "1.2.0", UpdateAssetKind.Cli, "win-x64", null, "TsubasaSharp-1.2.0-win-x64.zip", content, oldTime);
        string stagedRoot = UpdateStagingPaths.GetStagedRoot(workspace.Root);
        string validPartial = valid.AssetPath + ".partial";
        File.WriteAllBytes(validPartial, [1, 2, 3]);
        File.SetLastWriteTimeUtc(validPartial, oldTime.UtcDateTime);
        string scratch = Path.Combine(stagedRoot, "scratch");
        Directory.CreateDirectory(scratch);
        string oldScratch = Path.Combine(scratch, "old.partial");
        File.WriteAllBytes(oldScratch, [1]);
        File.SetLastWriteTimeUtc(oldScratch, oldTime.UtcDateTime);
        string freshScratch = Path.Combine(scratch, "fresh.partial");
        File.WriteAllBytes(freshScratch, [2]);
        string invalidDir = Path.Combine(stagedRoot, "windows", "9.9.9", "installer", "win-x64");
        Directory.CreateDirectory(invalidDir);
        string broken = Path.Combine(invalidDir, "broken.bin");
        File.WriteAllBytes(broken, [3]);
        File.SetLastWriteTimeUtc(broken, oldTime.UtcDateTime);
        Directory.SetLastWriteTimeUtc(invalidDir, oldTime.UtcDateTime);
        var store = new UpdateStagingStore(workspace.Root);

        int removed = store.CleanupIncomplete(TimeSpan.FromDays(1), Now);

        Assert.Equal(3, removed);
        Assert.False(File.Exists(oldScratch));
        Assert.True(File.Exists(freshScratch));
        Assert.False(File.Exists(validPartial));
        Assert.False(Directory.Exists(invalidDir));
        Assert.True(File.Exists(valid.AssetPath));
        Assert.Equal(valid.AssetPath, Assert.Single(store.GetStagedUpdates(verifyHash: true)).AssetPath);
    }

    [Theory]
    [InlineData("https://updates.example.test/files/TsubasaSharp-1.0.0.zip", "TsubasaSharp-1.0.0.zip")]
    [InlineData("https://updates.example.test/files/%2e%2e%2fstate.json", "_state.json")]
    [InlineData("https://updates.example.test/files/..%2f..%2fsecret.txt", "_.._secret.txt")]
    [InlineData("https://updates.example.test/files/strange%00name.bin", "strange_name.bin")]
    [InlineData("https://updates.example.test/files/", "asset.bin")]
    [InlineData("https://updates.example.test/files/state.json", "asset-state.json")]
    [InlineData("https://updates.example.test/files/state.json.tmp", "asset-state.json.tmp")]
    [InlineData("https://updates.example.test/files/foo.partial", "asset-foo.partial")]
    [InlineData("https://updates.example.test/files/CON.txt", "asset-CON.txt")]
    [InlineData("https://updates.example.test/files/caf%C3%A9.zip", "caf_.zip")]
    [InlineData("https://updates.example.test/files/Tsubasa.zip?next=../../evil", "Tsubasa.zip")]
    public void AssetFileNameIsSanitizedToSafePlainBasename(string url, string expected)
    {
        string name = UpdateStagingPaths.GetSafeAssetFileName(new Uri(url));
        Assert.Equal(expected, name);
        Assert.True(UpdateStagingPaths.IsSafePlainFileName(name));
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain('\\', name);
        Assert.True(UpdateStagingPaths.IsPathUnderRoot("/safe/root", Path.Combine("/safe/root", name)));
    }

    [Fact]
    public void LongAndUnusualFileNamesStayBoundedAndSafe()
    {
        string longName = UpdateStagingPaths.GetSafeAssetFileName(new Uri("https://updates.example.test/files/" + new string('a', 200) + ".zip"));
        Assert.True(UpdateStagingPaths.IsSafePlainFileName(longName));
        Assert.True(longName.Length <= 96);
        Assert.EndsWith(".zip", longName, StringComparison.Ordinal);
        Assert.False(UpdateStagingPaths.IsSafePlainFileName(""));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName(".."));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName("a/b"));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName("a\\b"));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName("CON"));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName("CON.txt"));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName(".hidden"));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName("trail."));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName("trail "));
        Assert.False(UpdateStagingPaths.IsSafePlainFileName(new string('a', 129)));
    }

    [Fact]
    public async Task InstallerSeamIsInertAndCarriesImmutableDescriptor()
    {
        using var workspace = new TestSupport.TestWorkspace();
        byte[] content = Encoding.UTF8.GetBytes("installer descriptor content");
        StagedUpdate staged = CreateStaged(workspace.Root, UpdatePlatform.Android, "2.1.0", UpdateAssetKind.Apk, null, ["arm64-v8a"], "TsubasaSharp-2.1.0-android-arm64.apk", content, Now);
        UpdateInstallDescriptor descriptor = staged.CreateInstallDescriptor();
        var installer = new FakeInstaller(UpdatePlatform.Android);
        var options = new UpdateInstallOptions { ExtractionDirectory = Path.Combine(workspace.Root, "extract"), InstallerArguments = ["--quiet"] };

        UpdateInstallPlan plan = installer.CreatePlan(descriptor, options);

        Assert.Same(descriptor, plan.Descriptor);
        Assert.Equal(staged.AssetPath, descriptor.AssetPath);
        Assert.Equal(staged.Sha256, descriptor.Sha256);
        Assert.Equal(staged.SizeBytes, descriptor.SizeBytes);
        Assert.Equal(staged.Version, descriptor.Version);
        Assert.Equal(UpdatePlatform.Android, descriptor.Platform);
        Assert.Equal("arm64-v8a", Assert.Single(descriptor.Abis!));
        Assert.Equal(options.ExtractionDirectory, plan.ExtractionDirectory);
        Assert.Empty(plan.InstallCommand);
        Assert.False(installer.InstallCalled);
        Assert.True(File.Exists(descriptor.AssetPath));

        await installer.InstallAsync(plan);
        Assert.True(installer.InstallCalled);
        Assert.Same(plan, installer.LastPlan);
    }

    private sealed class FakeInstaller(UpdatePlatform platform) : IUpdateInstaller
    {
        public UpdatePlatform Platform { get; } = platform;
        public bool InstallCalled { get; private set; }
        public UpdateInstallPlan? LastPlan { get; private set; }

        public UpdateInstallPlan CreatePlan(UpdateInstallDescriptor descriptor, UpdateInstallOptions options)
        {
            Assert.Equal(Platform, descriptor.Platform);
            return new UpdateInstallPlan
            {
                Descriptor = descriptor,
                ExtractionDirectory = options.ExtractionDirectory,
                Instructions = "Confirm with the user before handing off.",
            };
        }

        public Task InstallAsync(UpdateInstallPlan plan, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InstallCalled = true;
            LastPlan = plan;
            return Task.CompletedTask;
        }
    }
}
