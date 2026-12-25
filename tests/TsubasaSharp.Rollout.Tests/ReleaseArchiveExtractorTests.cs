namespace TsubasaSharp.Rollout.Tests;

public sealed class ReleaseArchiveExtractorTests
{
    private static string Sha(string path) => TestArchive.Sha256Hex(File.ReadAllBytes(path));

    private static string WriteZip(TempDirectory temp, string name, Action<ZipArchive> write)
    {
        var path = Path.Combine(temp.DirectoryPath, name);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            write(archive);
        }

        return path;
    }

    private static string WriteTar(TempDirectory temp, string name, Action<TarWriter> write)
    {
        var path = Path.Combine(temp.DirectoryPath, name);
        using (var file = File.Create(path))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: false))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            write(writer);
        }

        return path;
    }

    private static void AddZipText(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string Destination(TempDirectory temp) => Path.Combine(temp.DirectoryPath, "extracted");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Extract_ValidArchive_ExtractsFilesAndReportsSummary(bool tarGz)
    {
        using var temp = new TempDirectory();
        var files = new Dictionary<string, string>
        {
            ["tsubasa-sharp"] = "binary",
            ["share/release.txt"] = "release notes",
            ["empty.txt"] = string.Empty,
        };
        var artifact = Path.Combine(temp.DirectoryPath, tarGz ? "release.tar.gz" : "release.zip");
        if (tarGz)
        {
            TestArchive.CreateTarGzFromFiles(artifact, files);
        }
        else
        {
            TestArchive.CreateZipFromFiles(artifact, files);
        }

        var destination = Destination(temp);
        var result = ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), destination);

        Assert.Equal(tarGz ? ReleaseArchiveFormat.TarGzip : ReleaseArchiveFormat.Zip, result.Format);
        Assert.Equal(3, result.FileCount);
        Assert.Equal(3, result.EntryCount);
        Assert.Equal(files.Values.Sum(value => (long)Encoding.UTF8.GetByteCount(value)), result.TotalBytes);
        Assert.Equal(RolloutTestBench.TreeFromFiles(files), RolloutTestBench.Tree(destination));
        Assert.Equal("binary", File.ReadAllText(Path.Combine(destination, "tsubasa-sharp")));
        Assert.Equal("release notes", File.ReadAllText(Path.Combine(destination, "share", "release.txt")));
        Assert.Equal(string.Empty, File.ReadAllText(Path.Combine(destination, "empty.txt")));
    }

    [Fact]
    public void Extract_ZipAcceptsExplicitDirectoryEntries()
    {
        using var temp = new TempDirectory();
        var artifact = WriteZip(temp, "release.zip", archive =>
        {
            var directory = archive.CreateEntry("bin/");
            directory.ExternalAttributes = 0x10;
            AddZipText(archive, "bin/tsubasa-sharp", "binary");
        });
        var destination = Destination(temp);

        var result = ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), destination);

        Assert.Equal(2, result.EntryCount);
        Assert.Equal(1, result.FileCount);
        Assert.Equal("binary", File.ReadAllText(Path.Combine(destination, "bin", "tsubasa-sharp")));
    }

    [Fact]
    public void Extract_ArtifactHashMismatch_IsRejectedBeforeAnythingIsCreated()
    {
        using var temp = new TempDirectory();
        var artifact = Path.Combine(temp.DirectoryPath, "release.zip");
        TestArchive.CreateZipFromFiles(artifact, new Dictionary<string, string> { ["tsubasa-sharp"] = "binary" });
        var destination = Destination(temp);

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, new string('0', 64), destination));

        Assert.Equal(ReleaseArtifactError.HashMismatch, ex.Error);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void Extract_TamperedArtifact_IsRejectedByDigest()
    {
        using var temp = new TempDirectory();
        var artifact = Path.Combine(temp.DirectoryPath, "release.zip");
        TestArchive.CreateZipFromFiles(artifact, new Dictionary<string, string> { ["tsubasa-sharp"] = "original payload" });
        var expected = Sha(artifact);
        var bytes = File.ReadAllBytes(artifact);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(artifact, bytes);

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, expected, Destination(temp)));

        Assert.Equal(ReleaseArtifactError.HashMismatch, ex.Error);
        Assert.False(Directory.Exists(Destination(temp)));
    }

    [Fact]
    public void Extract_MissingArtifact_IsReportedAsNotFound()
    {
        using var temp = new TempDirectory();
        var ex = Assert.Throws<ReleaseArtifactException>(() =>
            ReleaseArchiveExtractor.Extract(Path.Combine(temp.DirectoryPath, "nope.zip"), new string('a', 64), Destination(temp)));
        Assert.Equal(ReleaseArtifactError.ArtifactNotFound, ex.Error);
    }

    [Fact]
    public void Extract_UnsupportedOrMismatchedFormat_IsRejected()
    {
        using var temp = new TempDirectory();
        var text = Path.Combine(temp.DirectoryPath, "release.zip");
        File.WriteAllText(text, "this is not an archive");
        Assert.Equal(ReleaseArtifactError.UnsupportedFormat, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(text, Sha(text), Destination(temp))).Error);

        var zipNamedTar = Path.Combine(temp.DirectoryPath, "release.tar.gz");
        TestArchive.CreateZipFromFiles(zipNamedTar, new Dictionary<string, string> { ["tsubasa-sharp"] = "binary" });
        Assert.Equal(ReleaseArtifactError.FormatMismatch, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(zipNamedTar, Sha(zipNamedTar), Destination(temp))).Error);

        var tarNamedZip = Path.Combine(temp.DirectoryPath, "release.zip");
        TestArchive.CreateTarGzFromFiles(tarNamedZip, new Dictionary<string, string> { ["tsubasa-sharp"] = "binary" });
        Assert.Equal(ReleaseArtifactError.FormatMismatch, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(tarNamedZip, Sha(tarNamedZip), Destination(temp))).Error);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("a\\b.txt")]
    [InlineData("a//b.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("C:evil.txt")]
    [InlineData("./ok.txt")]
    [InlineData("trailing-dot.")]
    [InlineData("nul")]
    public void Extract_ZipUnsafeEntryPath_IsRejectedWithoutEscapingOrLeavingFiles(string name)
    {
        using var temp = new TempDirectory();
        var artifact = WriteZip(temp, "release.zip", archive =>
        {
            AddZipText(archive, "ok.txt", "fine");
            AddZipText(archive, name, "evil");
        });
        var destination = Destination(temp);

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), destination));

        Assert.Equal(ReleaseArtifactError.InvalidEntryPath, ex.Error);
        Assert.Equal(name, ex.EntryName);
        Assert.False(Directory.Exists(destination));
        Assert.False(File.Exists(Path.Combine(temp.DirectoryPath, "evil.txt")));
    }

    [Fact]
    public void Extract_ZipSymlinkEntry_IsRejected()
    {
        using var temp = new TempDirectory();
        var artifact = WriteZip(temp, "release.zip", archive =>
        {
            var link = archive.CreateEntry("link");
            link.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
            using (var writer = new StreamWriter(link.Open()))
            {
                writer.Write("/etc/passwd");
            }
        });

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), Destination(temp)));

        Assert.Equal(ReleaseArtifactError.DisallowedEntryType, ex.Error);
        Assert.False(Directory.Exists(Destination(temp)));
    }

    [Fact]
    public void Extract_ZipDuplicateFileAndFileAsDirectory_AreRejected()
    {
        using var temp = new TempDirectory();
        var duplicate = WriteZip(temp, "duplicate.zip", archive =>
        {
            AddZipText(archive, "same.txt", "one");
            AddZipText(archive, "same.txt", "two");
        });
        Assert.Equal(ReleaseArtifactError.DuplicateEntry, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(duplicate, Sha(duplicate), Destination(temp))).Error);

        var conflict = WriteZip(temp, "conflict.zip", archive =>
        {
            AddZipText(archive, "data", "file");
            AddZipText(archive, "data/child.txt", "child");
        });
        Assert.Equal(ReleaseArtifactError.DuplicateEntry, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(conflict, Sha(conflict), Destination(temp))).Error);
        Assert.False(Directory.Exists(Destination(temp)));
    }

    [Theory]
    [InlineData(TarEntryType.SymbolicLink)]
    [InlineData(TarEntryType.HardLink)]
    [InlineData(TarEntryType.CharacterDevice)]
    [InlineData(TarEntryType.BlockDevice)]
    [InlineData(TarEntryType.Fifo)]
    public void Extract_TarLinksDevicesAndFifos_AreRejected(TarEntryType type)
    {
        using var temp = new TempDirectory();
        var artifact = WriteTar(temp, "release.tar.gz", writer =>
        {
            TestArchive.AddTarFile(writer, "ok.txt", "fine");
            var entry = new PaxTarEntry(type, "special");
            if (type is TarEntryType.SymbolicLink or TarEntryType.HardLink)
            {
                entry.LinkName = "ok.txt";
            }

            writer.WriteEntry(entry);
        });

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), Destination(temp)));

        Assert.Equal(ReleaseArtifactError.DisallowedEntryType, ex.Error);
        Assert.Equal("special", ex.EntryName);
        Assert.False(Directory.Exists(Destination(temp)));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("a\\b.txt")]
    [InlineData("a//b.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("trailing-dot.")]
    public void Extract_TarUnsafeEntryPath_IsRejected(string name)
    {
        using var temp = new TempDirectory();
        var artifact = WriteTar(temp, "release.tar.gz", writer =>
        {
            TestArchive.AddTarFile(writer, "ok.txt", "fine");
            TestArchive.AddTarFile(writer, name, "evil");
        });
        var destination = Destination(temp);

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), destination));

        Assert.Equal(ReleaseArtifactError.InvalidEntryPath, ex.Error);
        Assert.False(Directory.Exists(destination));
        Assert.False(File.Exists(Path.Combine(temp.DirectoryPath, "evil.txt")));
    }

    [Fact]
    public void Extract_EntryLimit_IsEnforced()
    {
        using var temp = new TempDirectory();
        var artifact = Path.Combine(temp.DirectoryPath, "release.zip");
        TestArchive.CreateZipFromFiles(artifact, new Dictionary<string, string> { ["a"] = "1", ["b"] = "2", ["c"] = "3" });
        var limits = new ReleaseArchiveLimits { MaxEntries = 2 };

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), Destination(temp), limits));

        Assert.Equal(ReleaseArtifactError.TooManyEntries, ex.Error);
        Assert.False(Directory.Exists(Destination(temp)));
    }

    [Fact]
    public void Extract_EntryAndTotalSizeLimits_AreEnforcedForZipAndTar()
    {
        using var temp = new TempDirectory();
        var large = new Dictionary<string, string> { ["big.bin"] = new string('x', 200) };
        var zip = Path.Combine(temp.DirectoryPath, "large.zip");
        TestArchive.CreateZipFromFiles(zip, large);
        var perEntry = new ReleaseArchiveLimits { MaxEntryBytes = 100, MaxTotalBytes = 1000 };
        Assert.Equal(ReleaseArtifactError.EntryTooLarge, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(zip, Sha(zip), Destination(temp), perEntry)).Error);

        var tar = Path.Combine(temp.DirectoryPath, "large.tar.gz");
        TestArchive.CreateTarGzFromFiles(tar, large);
        Assert.Equal(ReleaseArtifactError.EntryTooLarge, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(tar, Sha(tar), Destination(temp), perEntry)).Error);

        var twoFiles = new Dictionary<string, string> { ["a.bin"] = new string('x', 80), ["b.bin"] = new string('y', 80) };
        var zipTwo = Path.Combine(temp.DirectoryPath, "two.zip");
        TestArchive.CreateZipFromFiles(zipTwo, twoFiles);
        var total = new ReleaseArchiveLimits { MaxEntryBytes = 100, MaxTotalBytes = 120 };
        Assert.Equal(ReleaseArtifactError.ArchiveTooLarge, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(zipTwo, Sha(zipTwo), Destination(temp), total)).Error);
        var tarTwo = Path.Combine(temp.DirectoryPath, "two.tar.gz");
        TestArchive.CreateTarGzFromFiles(tarTwo, twoFiles);
        Assert.Equal(ReleaseArtifactError.ArchiveTooLarge, Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(tarTwo, Sha(tarTwo), Destination(temp), total)).Error);
        Assert.False(Directory.Exists(Destination(temp)));
    }

    [Fact]
    public void Extract_CorruptArchiveWithMatchingHash_IsRejectedAsCorrupt()
    {
        using var temp = new TempDirectory();
        var artifact = WriteZip(temp, "broken.zip", archive => AddZipText(archive, "file.txt", new string('x', 500)));
        var bytes = File.ReadAllBytes(artifact);
        File.WriteAllBytes(artifact, bytes[..(bytes.Length / 2)]);

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), Destination(temp)));

        Assert.Equal(ReleaseArtifactError.CorruptArchive, ex.Error);
        Assert.False(Directory.Exists(Destination(temp)));
    }

    [Fact]
    public void Extract_ExistingDestination_IsRejected()
    {
        using var temp = new TempDirectory();
        var artifact = Path.Combine(temp.DirectoryPath, "release.zip");
        TestArchive.CreateZipFromFiles(artifact, new Dictionary<string, string> { ["file"] = "x" });
        var destination = Destination(temp);
        Directory.CreateDirectory(destination);

        var ex = Assert.Throws<ReleaseArtifactException>(() => ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), destination));

        Assert.Equal(ReleaseArtifactError.InvalidDestination, ex.Error);
    }

    [Fact]
    public void Extract_PreCancelled_ThrowsWithoutCreatingDestination()
    {
        using var temp = new TempDirectory();
        var artifact = Path.Combine(temp.DirectoryPath, "release.zip");
        TestArchive.CreateZipFromFiles(artifact, new Dictionary<string, string> { ["file"] = "x" });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), Destination(temp), cancellationToken: cancellation.Token));
        Assert.False(Directory.Exists(Destination(temp)));
    }

    [Fact]
    public void Extract_InvalidLimits_AreRejected()
    {
        using var temp = new TempDirectory();
        var artifact = Path.Combine(temp.DirectoryPath, "release.zip");
        TestArchive.CreateZipFromFiles(artifact, new Dictionary<string, string> { ["file"] = "x" });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), Destination(temp), new ReleaseArchiveLimits { MaxEntries = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ReleaseArchiveExtractor.Extract(artifact, Sha(artifact), Destination(temp), new ReleaseArchiveLimits { MaxEntryBytes = 100, MaxTotalBytes = 50 }));
        Assert.Throws<ArgumentException>(() =>
            ReleaseArchiveExtractor.Extract(artifact, "not-a-digest", Destination(temp)));
    }
}
