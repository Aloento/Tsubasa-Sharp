using TsubasaSharp.App.Avalonia;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class BundledCliLocatorTests
{
    [Fact]
    public void MacDefaultInstall_ResolvesInstalledCliOutsideTheAppBundle()
    {
        using var temp = new TempLayout();
        string installed = temp.WriteFile(temp.Home, ".local", "share", "tsubasa-sharp", "tsubasa-sharp");
        string appBinaryDirectory = temp.Directory(temp.Root, "Applications", "TsubasaSharp.app", "Contents", "MacOS");

        Assert.Equal(installed, BundledCliLocator.TryFind(appBinaryDirectory, isWindows: false, isMacOS: true, temp.Home));
        Assert.Null(BundledCliLocator.TryFind(appBinaryDirectory, isWindows: false, isMacOS: false, temp.Home));
    }

    [Fact]
    public void ExtractedMacBundle_PrefersItsSiblingCliOverTheInstalledFallback()
    {
        using var temp = new TempLayout();
        temp.WriteFile(temp.Home, ".local", "share", "tsubasa-sharp", "tsubasa-sharp");
        string bundled = temp.WriteFile(temp.Root, "stage", "cli", "tsubasa-sharp");
        string appBinaryDirectory = temp.Directory(temp.Root, "stage", "TsubasaSharp.app", "Contents", "MacOS");

        Assert.Equal(bundled, BundledCliLocator.TryFind(appBinaryDirectory, isWindows: false, isMacOS: true, temp.Home));
    }

    [Fact]
    public void WindowsPayload_ResolvesBesideTheAppOrInTheSiblingCliFolder()
    {
        using var temp = new TempLayout();
        string appDirectory = temp.Directory(temp.Root, "stage", "app");
        string sibling = temp.WriteFile(temp.Root, "stage", "cli", "tsubasa-sharp.exe");
        Assert.Equal(sibling, BundledCliLocator.TryFind(appDirectory, isWindows: true, isMacOS: false, null));

        string beside = temp.WriteFile(appDirectory, "tsubasa-sharp.exe");
        Assert.Equal(beside, BundledCliLocator.TryFind(appDirectory, isWindows: true, isMacOS: false, null));
    }

    private sealed class TempLayout : IDisposable
    {
        internal TempLayout()
        {
            Root = Path.Combine(Path.GetTempPath(), "tsubasa-locator-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Root);
            Home = Directory(Root, "home");
        }

        internal string Root { get; }

        internal string Home { get; }

        internal string Directory(string parent, params string[] parts)
        {
            string path = Path.GetFullPath(Path.Combine([parent, .. parts]));
            System.IO.Directory.CreateDirectory(path);
            return path;
        }

        internal string WriteFile(string parent, params string[] parts)
        {
            string path = Path.Combine([parent, .. parts]);
            string? directory = Path.GetDirectoryName(path);
            if (directory is not null) System.IO.Directory.CreateDirectory(directory);
            File.WriteAllBytes(path, [1, 2, 3]);
            return Path.GetFullPath(path);
        }

        public void Dispose()
        {
            try { System.IO.Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
