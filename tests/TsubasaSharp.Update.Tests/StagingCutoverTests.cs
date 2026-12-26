using System.Text;
using Xunit;

namespace TsubasaSharp.Update.Tests;

public sealed class StagingCutoverTests
{
    private const string Version = "1.7.0";

    private static (VerifiedUpdateFeed Feed, VerifiedUpdateAsset Asset) CreateVerifiedFeed(TestSupport.KeyMaterial key, byte[] content, string version = Version)
    {
        string assetFile = $"TsubasaSharp-{version}-win-x64.zip";
        TestSupport.AssetSpec spec = TestSupport.Asset("windows", "installer", assetFile, content, "win-x64");
        string json = TestSupport.SignFeed(TestSupport.BuildUnsignedFeed(version, [spec]), key.Key, key.KeyId);
        VerifiedUpdateFeed feed = TestSupport.VerifyFeed(json, key);
        return (feed, feed.Assets[0]);
    }

    private static string EntryDirectory(string root, VerifiedUpdateFeed feed, VerifiedUpdateAsset asset) =>
        UpdateStagingPaths.GetEntryDirectory(root, asset.Platform, feed.Version, asset.Kind, asset.Rid, asset.Abis);

    private static string[] SortedFiles(string directory) =>
        Directory.GetFiles(directory).OrderBy(path => path, StringComparer.Ordinal).ToArray();

    private static StagedUpdateRecord MakeRecord(UpdateSemanticVersion version, Uri downloadUri, byte[] content, string assetFile) =>
        new(UpdatePlatform.Windows, UpdateAssetKind.Installer, version, "win-x64", null, downloadUri,
            TestSupport.Sha256Hex(content), content.LongLength, new DateTimeOffset(2026, 6, 21, 0, 0, 0, TimeSpan.Zero),
            UpdateStageState.Staged, assetFile);

    [Fact]
    public async Task FailedAssetMovePreservesPreviousStateAndAssetAndRemovesAttemptFiles()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] first = Encoding.UTF8.GetBytes("first verified payload");
        byte[] second = Encoding.UTF8.GetBytes("second verified payld");
        var (firstFeed, firstAsset) = CreateVerifiedFeed(key, first);
        var (secondFeed, secondAsset) = CreateVerifiedFeed(key, second);
        byte[] served = first;
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(served)));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, null, http);
        StagedUpdate staged = await downloader.DownloadAsync(firstFeed, firstAsset);
        string directory = EntryDirectory(workspace.Root, firstFeed, firstAsset);
        string[] filesBefore = SortedFiles(directory);
        byte[] stateBefore = await File.ReadAllBytesAsync(staged.StatePath);
        served = second;
        using var failing = new UpdateDownloader(workspace.Root, null, http, (_, _, _) => throw new IOException("injected asset move failure"));

        UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => failing.DownloadAsync(secondFeed, secondAsset));

        Assert.Equal(UpdateDownloadError.IoError, ex.Error);
        Assert.DoesNotContain("injected", ex.Message, StringComparison.Ordinal);
        Assert.Equal(stateBefore, await File.ReadAllBytesAsync(staged.StatePath));
        Assert.Equal(first, await File.ReadAllBytesAsync(staged.AssetPath));
        Assert.Equal(filesBefore, SortedFiles(directory));
        Assert.Single(downloader.Store.GetStagedUpdates(verifyHash: true));
        StagedUpdate? current = downloader.Store.FindStagedUpdate(firstFeed, firstAsset, verifyHash: true);
        Assert.NotNull(current);
        Assert.Equal(staged.AssetPath, current.AssetPath);
        Assert.Null(downloader.Store.FindStagedUpdate(secondFeed, secondAsset, verifyHash: true));
        Assert.Empty(Directory.GetFiles(workspace.Root, "*.partial", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(workspace.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FailedStateMovePreservesPreviousStateAndAssetAndRemovesNewAsset()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] first = Encoding.UTF8.GetBytes("older verified payload");
        byte[] second = Encoding.UTF8.GetBytes("newer verified payld");
        var (firstFeed, firstAsset) = CreateVerifiedFeed(key, first);
        var (secondFeed, secondAsset) = CreateVerifiedFeed(key, second);
        byte[] served = first;
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(served)));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, null, http);
        StagedUpdate staged = await downloader.DownloadAsync(firstFeed, firstAsset);
        string directory = EntryDirectory(workspace.Root, firstFeed, firstAsset);
        string[] filesBefore = SortedFiles(directory);
        byte[] stateBefore = await File.ReadAllBytesAsync(staged.StatePath);
        served = second;
        int moveCalls = 0;
        using var failing = new UpdateDownloader(workspace.Root, null, http, (source, destination, overwrite) =>
        {
            moveCalls++;
            if (string.Equals(Path.GetFileName(destination), UpdateStagingPaths.StateFileName, StringComparison.Ordinal))
                throw new IOException("injected state move failure");
            File.Move(source, destination, overwrite);
        });

        UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => failing.DownloadAsync(secondFeed, secondAsset));

        Assert.Equal(UpdateDownloadError.IoError, ex.Error);
        Assert.DoesNotContain("injected", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, moveCalls);
        Assert.Equal(stateBefore, await File.ReadAllBytesAsync(staged.StatePath));
        Assert.Equal(first, await File.ReadAllBytesAsync(staged.AssetPath));
        Assert.Equal(filesBefore, SortedFiles(directory));
        Assert.Single(downloader.Store.GetStagedUpdates(verifyHash: true));
        StagedUpdate? current = downloader.Store.FindStagedUpdate(firstFeed, firstAsset, verifyHash: true);
        Assert.NotNull(current);
        Assert.Equal(staged.AssetPath, current.AssetPath);
        Assert.Null(downloader.Store.FindStagedUpdate(secondFeed, secondAsset, verifyHash: true));
        Assert.Empty(Directory.GetFiles(workspace.Root, "*.partial", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(workspace.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RemovingSupersededHandle_DoesNotDeleteTheNewStagedEntry()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] first = Encoding.UTF8.GetBytes("superseded staged payload");
        byte[] second = Encoding.UTF8.GetBytes("replacement staged payld!");
        var (firstFeed, firstAsset) = CreateVerifiedFeed(key, first);
        var (secondFeed, secondAsset) = CreateVerifiedFeed(key, second);
        byte[] served = first;
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(served)));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, null, http);
        StagedUpdate oldHandle = await downloader.DownloadAsync(firstFeed, firstAsset);
        served = second;
        StagedUpdate current = await downloader.DownloadAsync(secondFeed, secondAsset);
        byte[] currentState = await File.ReadAllBytesAsync(current.StatePath);

        Assert.False(downloader.Store.Remove(oldHandle));
        Assert.Equal(currentState, await File.ReadAllBytesAsync(current.StatePath));
        Assert.Equal(second, await File.ReadAllBytesAsync(current.AssetPath));
        StagedUpdate? found = downloader.Store.FindStagedUpdate(secondFeed, secondAsset, verifyHash: true);
        Assert.NotNull(found);
        Assert.Equal(current.AssetPath, found.AssetPath);
        Assert.Equal(current.Sha256, found.Sha256);
        Assert.Single(downloader.Store.GetStagedUpdates(verifyHash: true));

        Assert.True(downloader.Store.Remove(found));
        Assert.False(File.Exists(current.StatePath));
        Assert.False(File.Exists(current.AssetPath));
        Assert.Empty(downloader.Store.GetStagedUpdates());
    }

    [Fact]
    public async Task SuccessfulRestageSurvivesBestEffortOldAssetDeletionFailure()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] first = Encoding.UTF8.GetBytes("old delete-lock payload");
        byte[] second = Encoding.UTF8.GetBytes("new delete-lock payld!");
        var (firstFeed, firstAsset) = CreateVerifiedFeed(key, first);
        var (secondFeed, secondAsset) = CreateVerifiedFeed(key, second);
        byte[] served = first;
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(served)));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, null, http);
        StagedUpdate firstStaged = await downloader.DownloadAsync(firstFeed, firstAsset);
        byte[] oldContent = await File.ReadAllBytesAsync(firstStaged.AssetPath);
        served = second;

        using (var hold = new FileStream(firstStaged.AssetPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            StagedUpdate secondStaged = await downloader.DownloadAsync(secondFeed, secondAsset);

            Assert.NotEqual(firstStaged.AssetPath, secondStaged.AssetPath);
            Assert.Equal(second, await File.ReadAllBytesAsync(secondStaged.AssetPath));
            StagedUpdate? current = downloader.Store.FindStagedUpdate(secondFeed, secondAsset, verifyHash: true);
            Assert.NotNull(current);
            Assert.Equal(secondStaged.AssetPath, current.AssetPath);
            Assert.Single(downloader.Store.GetStagedUpdates(verifyHash: true));
            if (OperatingSystem.IsWindows())
            {
                Assert.True(File.Exists(firstStaged.AssetPath));
            }
        }
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(oldContent, await File.ReadAllBytesAsync(firstStaged.AssetPath));
        }
    }

    [Fact]
    public void StateParserAcceptsLegacyAndUniqueAssetNamesButRejectsForgedNames()
    {
        byte[] content = Encoding.UTF8.GetBytes("state filename validation payload");
        UpdateSemanticVersion version = UpdateSemanticVersion.Parse("2.0.0");
        const string canonical = "TsubasaSharp-2.0.0-win-x64.zip";
        const string stem = "TsubasaSharp-2.0.0-win-x64";
        string token = new('a', UpdateStagingPaths.AttemptTokenLength);
        string unique = UpdateStagingPaths.GetAttemptAssetFileName(canonical, token);
        Assert.Equal($"{stem}-{token}.zip", unique);
        var downloadUri = new Uri("https://updates.example.test/files/" + canonical);

        Assert.NotNull(StagedUpdateStateJson.TryParse(StagedUpdateStateJson.Serialize(MakeRecord(version, downloadUri, content, canonical))));
        Assert.NotNull(StagedUpdateStateJson.TryParse(StagedUpdateStateJson.Serialize(MakeRecord(version, downloadUri, content, unique))));

        string[] invalid =
        [
            UpdateStagingPaths.StateFileName,
            UpdateStagingPaths.StateTempFileName,
            canonical + UpdateStagingPaths.PartialSuffix,
            canonical + ".tmp",
            canonical + "-" + token + ".zip",
            stem + "-" + token.ToUpperInvariant() + ".zip",
            stem + "-" + token[..^1] + ".zip",
            stem + "-" + token + "-extra.zip",
            stem + "-" + token + ".zip.partial",
            stem + "-" + token + ".tmp",
            "other.zip",
            $"../{unique}",
            $"nested/{unique}",
        ];
        foreach (string invalidAssetFile in invalid)
        {
            StagedUpdateRecord record = MakeRecord(version, downloadUri, content, invalidAssetFile);
            byte[] state = StagedUpdateStateJson.Serialize(record);
            Assert.Null(StagedUpdateStateJson.TryParse(state));
        }

        const string partialCanonical = "asset-release.partial";
        var partialUri = new Uri("https://updates.example.test/files/release.partial");
        Assert.Equal(partialCanonical, UpdateStagingPaths.GetSafeAssetFileName(partialUri));
        string partialUnique = UpdateStagingPaths.GetAttemptAssetFileName(partialCanonical, token);
        Assert.NotEqual(partialCanonical, partialUnique);
        Assert.False(partialUnique.EndsWith(UpdateStagingPaths.PartialSuffix, StringComparison.OrdinalIgnoreCase));
        Assert.True(UpdateStagingPaths.IsValidStagedAssetFileName(partialCanonical, partialUnique));
        Assert.NotNull(StagedUpdateStateJson.TryParse(StagedUpdateStateJson.Serialize(MakeRecord(version, partialUri, content, partialCanonical))));
        Assert.NotNull(StagedUpdateStateJson.TryParse(StagedUpdateStateJson.Serialize(MakeRecord(version, partialUri, content, partialUnique))));
        Assert.False(UpdateStagingPaths.IsValidStagedAssetFileName(partialCanonical, partialCanonical + UpdateStagingPaths.PartialSuffix));
    }

    [Fact]
    public void AttemptAssetNamesAreBoundedAndRejectInvalidTokensOrUnsafeCanonicalNames()
    {
        string token = new('a', UpdateStagingPaths.AttemptTokenLength);
        const string canonical = "TsubasaSharp-2.0.0-win-x64.zip";
        string unique = UpdateStagingPaths.GetAttemptAssetFileName(canonical, token);
        Assert.True(UpdateStagingPaths.IsSafePlainFileName(unique));
        Assert.True(unique.Length <= 128);
        Assert.True(UpdateStagingPaths.IsValidStagedAssetFileName(canonical, unique));
        Assert.True(UpdateStagingPaths.IsAttemptToken(token));
        Assert.False(UpdateStagingPaths.IsAttemptToken(token.ToUpperInvariant()));
        Assert.False(UpdateStagingPaths.IsAttemptToken(token[..^1]));
        Assert.False(UpdateStagingPaths.IsAttemptToken("z" + token[1..]));
        Assert.Throws<ArgumentException>(() => UpdateStagingPaths.GetAttemptAssetFileName(canonical, token.ToUpperInvariant()));
        Assert.Throws<ArgumentException>(() => UpdateStagingPaths.GetAttemptAssetFileName(canonical, token[..^1]));
        Assert.Throws<ArgumentException>(() => UpdateStagingPaths.GetAttemptAssetFileName(UpdateStagingPaths.StateFileName, token));

        Uri longUri = new("https://updates.example.test/files/CON." + new string('a', 200) + ".partial");
        string longCanonical = UpdateStagingPaths.GetSafeAssetFileName(longUri);
        Assert.True(longCanonical.Length > 103);
        Assert.True(UpdateStagingPaths.IsSafePlainFileName(longCanonical));
        string longAttempt = UpdateStagingPaths.GetAttemptAssetFileName(longCanonical, token);
        Assert.Equal(128, longAttempt.Length);
        Assert.True(UpdateStagingPaths.IsSafePlainFileName(longAttempt));
        Assert.True(UpdateStagingPaths.IsValidStagedAssetFileName(longCanonical, longAttempt));
        Assert.False(longAttempt.EndsWith(UpdateStagingPaths.PartialSuffix, StringComparison.OrdinalIgnoreCase));
        Assert.False(longAttempt.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }
}
