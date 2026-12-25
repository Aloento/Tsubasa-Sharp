using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace TsubasaSharp.Rollout.Tests;

/// <summary>Unix execute bits do not exist on Windows; these cases run on Linux/macOS CI hosts.</summary>
public sealed class UnixOnlyFactAttribute : FactAttribute
{
    public UnixOnlyFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Unix file modes are not available on Windows.";
    }
}

public sealed class UnixFileModePreservationTests
{
    private static readonly UnixFileMode Executable0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    [Fact]
    public void RestrictUnixFileMode_KeepsOnlyTheNinePermissionBits()
    {
        UnixFileMode all = Executable0755 | UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit;

        Assert.Equal(Executable0755, FileSystemOps.RestrictUnixFileMode(all));
    }

    [UnixOnlyFact]
    public void CopyFile_PreservesExecutableBits()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.DirectoryPath, "source-bin");
        string destination = Path.Combine(temp.DirectoryPath, "copied-bin");
        File.WriteAllText(source, "binary");
        File.SetUnixFileMode(source, Executable0755);

        FileSystemOps.CopyFile(source, destination, CancellationToken.None);

        Assert.Equal(Executable0755, File.GetUnixFileMode(destination));
        Assert.Equal("binary", File.ReadAllText(destination));
    }

    [UnixOnlyFact]
    public void CopyDirectory_PreservesExecutableFilesAndDirectoryModes()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.DirectoryPath, "source");
        string nested = Path.Combine(source, "bin");
        string destination = Path.Combine(temp.DirectoryPath, "copy");
        Directory.CreateDirectory(nested);
        string sourceBinary = Path.Combine(nested, "tsubasa-sharp");
        File.WriteAllText(sourceBinary, "binary");
        UnixFileMode directoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        File.SetUnixFileMode(source, directoryMode);
        File.SetUnixFileMode(nested, directoryMode);
        File.SetUnixFileMode(sourceBinary, Executable0755);

        FileSystemOps.CopyDirectory(source, destination, CancellationToken.None);

        Assert.Equal(Executable0755, File.GetUnixFileMode(Path.Combine(destination, "bin", "tsubasa-sharp")));
        Assert.Equal(directoryMode, File.GetUnixFileMode(Path.Combine(destination, "bin")));
        Assert.Equal(directoryMode, File.GetUnixFileMode(destination));
    }

    [UnixOnlyFact]
    public void ExtractTarGzip_PreservesExecutableMode_AndAppliesDirectoryModeAfterChildren()
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDirectory();
        string artifact = Path.Combine(temp.DirectoryPath, "release.tar.gz");
        using (var file = File.Create(artifact))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: false))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            UnixFileMode directoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "bin/") { Mode = directoryMode });
            var data = Encoding.UTF8.GetBytes("binary");
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "bin/tsubasa-sharp")
            {
                DataStream = new MemoryStream(data),
                Mode = Executable0755 | UnixFileMode.SetUser | UnixFileMode.SetGroup,
            });
        }

        string destination = Path.Combine(temp.DirectoryPath, "extracted");
        string expectedHash = TestArchive.Sha256Hex(File.ReadAllBytes(artifact));
        ReleaseArchiveExtractor.Extract(artifact, expectedHash, destination);

        UnixFileMode expectedDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        Assert.Equal(Executable0755, File.GetUnixFileMode(Path.Combine(destination, "bin", "tsubasa-sharp")));
        Assert.Equal(expectedDirectory, File.GetUnixFileMode(Path.Combine(destination, "bin")));
        Assert.Equal("binary", File.ReadAllText(Path.Combine(destination, "bin", "tsubasa-sharp")));
    }
}
