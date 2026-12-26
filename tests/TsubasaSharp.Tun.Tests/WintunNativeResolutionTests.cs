namespace TsubasaSharp.Tun.Tests;

public sealed class WintunNativeResolutionTests
{
    [Fact]
    public void FindBundledLibrary_ReturnsNull_WhenDirectoryHasNoLibrary()
    {
        string directory = CreateTempDirectory();
        try
        {
            Assert.Null(WintunNative.FindBundledLibrary(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FindBundledLibrary_FindsLibraryInSuppliedDirectory()
    {
        string directory = CreateTempDirectory();
        try
        {
            string expected = Path.GetFullPath(Path.Combine(directory, WintunNative.DefaultLibraryName));
            File.WriteAllBytes(expected, [0x4d, 0x5a]);

            Assert.Equal(expected, WintunNative.FindBundledLibrary(directory));
            Assert.Equal(expected, WintunNative.FindBundledLibrary(directory + Path.DirectorySeparatorChar));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FindBundledLibrary_WithoutArgument_ProbesApplicationBaseDirectory()
    {
        string bundled = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, WintunNative.DefaultLibraryName));
        string? expected = File.Exists(bundled) ? bundled : null;

        Assert.Equal(expected, WintunNative.FindBundledLibrary());
    }

    private static string CreateTempDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa-wintun-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
