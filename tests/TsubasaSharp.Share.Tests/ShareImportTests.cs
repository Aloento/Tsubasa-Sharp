namespace TsubasaSharp.Share.Tests;

public sealed class ShareImportTests : IDisposable
{
    private readonly string _tempDirectory;

    public ShareImportTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "tsubasa-share-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string WriteFile(string name, byte[] bytes)
    {
        string path = Path.Combine(_tempDirectory, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string WriteFile(string name, string text) => WriteFile(name, Encoding.UTF8.GetBytes(text));

    [Fact]
    public void ImportText_ValidUri_ReturnsDecodedProfile()
    {
        ShareImportResult result = ShareImport.ImportText(TestData.ValidUri());

        Assert.True(result.Success);
        Assert.Equal(ShareImportError.None, result.Error);
        Assert.Equal(ShareUriError.None, result.UriError);
        Assert.Equal(TestData.Profile(), result.Profile);
        Assert.DoesNotContain(TestData.SampleMaterial, result.ToString());
        Assert.DoesNotContain(TestData.SampleMaterial, result.Message);
        Assert.DoesNotContain("tsubasa-sharp://", result.ToString());
    }

    [Fact]
    public void ImportText_TrimsLeadingBomAsciiWhitespaceAndLineEndings()
    {
        string text = "\uFEFF \t\r\n" + TestData.ValidUri() + "\r\n\t ";

        ShareImportResult result = ShareImport.ImportText(text);

        Assert.True(result.Success);
        Assert.Equal(TestData.Profile(), result.Profile);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t")]
    [InlineData("\uFEFF")]
    [InlineData("\uFEFF \r\n\t")]
    public void ImportText_EmptyInput_ReturnsEmptyInput(string? text)
    {
        ShareImportResult result = ShareImport.ImportText(text);

        Assert.False(result.Success);
        Assert.Null(result.Profile);
        Assert.Equal(ShareImportError.EmptyInput, result.Error);
        Assert.Equal(ShareUriError.None, result.UriError);
    }

    [Fact]
    public void ImportText_LimitAppliesAfterTrimming()
    {
        string text = new string(' ', 5000) + TestData.ValidUri(TestData.Basic()) + new string(' ', 5000);
        Assert.True(text.Length > ShareImport.DefaultMaxTextChars);

        ShareImportResult result = ShareImport.ImportText(text);

        Assert.True(result.Success);
        Assert.Equal(TestData.Basic(), result.Profile);
    }

    [Fact]
    public void ImportText_UsesCustomMaxChars()
    {
        string uri = TestData.ValidUri();

        ShareImportResult tooLong = ShareImport.ImportText(uri, uri.Length - 1);
        Assert.False(tooLong.Success);
        Assert.Null(tooLong.Profile);
        Assert.Equal(ShareImportError.TextTooLarge, tooLong.Error);

        Assert.True(ShareImport.ImportText(uri, uri.Length).Success);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ImportText_NonPositiveMaxChars_Throws(int maxChars)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ShareImport.ImportText(TestData.ValidUri(), maxChars));
    }

    [Fact]
    public void ImportText_TextBeyondDefaultLimit_ReturnsTextTooLarge()
    {
        string text = TestData.ValidUri() + new string('a', ShareImport.DefaultMaxTextChars);
        Assert.True(text.Length > ShareImport.DefaultMaxTextChars);

        ShareImportResult result = ShareImport.ImportText(text);

        Assert.False(result.Success);
        Assert.Null(result.Profile);
        Assert.Equal(ShareImportError.TextTooLarge, result.Error);
        Assert.Equal(ShareUriError.None, result.UriError);
        Assert.Equal(ShareImport.DefaultMaxTextChars, ShareUriCodec.MaxUriLength);
    }

    [Fact]
    public void ImportText_InvalidUri_PropagatesSpecificUriError_WithoutLeakingSecret()
    {
        string sentinelUri = TestData.ValidUri(TestData.Clone(TestData.Profile(), sample: TestData.SampleMarker));
        string[] bad =
        [
            sentinelUri + "\nextra",
            sentinelUri.Replace("://v1/", "://v2/"),
            TestData.ReplaceRawParameter(sentinelUri, "port", "0"),
            TestData.ReplaceRawParameter(sentinelUri, "name", "%00"),
            sentinelUri + "#fragment",
            "not a share uri " + TestData.SampleMarker,
        ];

        Assert.All(bad, text =>
        {
            ShareImportResult result = ShareImport.ImportText(text);
            Assert.False(result.Success);
            Assert.Null(result.Profile);
            Assert.Equal(ShareImportError.InvalidUri, result.Error);
            Assert.NotEqual(ShareUriError.None, result.UriError);
            Assert.DoesNotContain(TestData.SampleMarker, result.Message);
            Assert.DoesNotContain(TestData.SampleMarker, result.ToString());
        });

        Assert.Equal(ShareUriError.ControlCharacter, ShareImport.ImportText(bad[0]).UriError);
        Assert.Equal(ShareUriError.UnsupportedVersion, ShareImport.ImportText(bad[1]).UriError);
        Assert.Equal(ShareUriError.InvalidPort, ShareImport.ImportText(bad[2]).UriError);
        Assert.Equal(ShareUriError.ControlCharacter, ShareImport.ImportText(bad[3]).UriError);
        Assert.Equal(ShareUriError.FragmentNotAllowed, ShareImport.ImportText(bad[4]).UriError);
        Assert.Equal(ShareUriError.InvalidScheme, ShareImport.ImportText(bad[5]).UriError);
    }

    [Fact]
    public void ImportFile_ValidUtf8WithBomAndTrailingNewline_Succeeds()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] body = Encoding.UTF8.GetBytes(TestData.ValidUri() + "\r\n");
        byte[] content = [.. bom, .. body];
        string path = WriteFile("valid-uri.txt", content);

        ShareImportResult result = ShareImport.ImportFile(path);

        Assert.True(result.Success);
        Assert.Equal(ShareImportError.None, result.Error);
        Assert.Equal(ShareUriError.None, result.UriError);
        Assert.Equal(TestData.Profile(), result.Profile);
    }

    [Fact]
    public void ImportFile_EmptyOrWhitespaceFile_ReturnsEmptyInput()
    {
        string empty = WriteFile("empty.txt", Array.Empty<byte>());
        Assert.Equal(ShareImportError.EmptyInput, ShareImport.ImportFile(empty).Error);

        string whitespace = WriteFile("whitespace.txt", "\uFEFF \r\n\t");
        ShareImportResult result = ShareImport.ImportFile(whitespace);
        Assert.False(result.Success);
        Assert.Null(result.Profile);
        Assert.Equal(ShareImportError.EmptyInput, result.Error);
    }

    [Fact]
    public void ImportFile_ExactSizeLimit_Succeeds_AndOneByteOver_ReturnsFileTooLarge()
    {
        string uri = TestData.ValidUri(TestData.Basic());
        byte[] exact = Encoding.UTF8.GetBytes(uri + new string(' ', 10));
        int limit = exact.Length;
        string exactPath = WriteFile("exact.txt", exact);

        ShareImportResult ok = ShareImport.ImportFile(exactPath, maxBytes: limit);
        Assert.True(ok.Success);
        Assert.Equal(TestData.Basic(), ok.Profile);

        byte[] over = [.. exact, (byte)' '];
        string overPath = WriteFile("over.txt", over);
        ShareImportResult tooLarge = ShareImport.ImportFile(overPath, maxBytes: limit);
        Assert.False(tooLarge.Success);
        Assert.Null(tooLarge.Profile);
        Assert.Equal(ShareImportError.FileTooLarge, tooLarge.Error);
        Assert.Equal(ShareUriError.None, tooLarge.UriError);
    }

    [Fact]
    public void ImportFile_DefaultLimitRejectsMoreThan64KiB()
    {
        Assert.Equal(64 * 1024, ShareImport.DefaultMaxFileBytes);
        string path = WriteFile("huge.txt", new byte[ShareImport.DefaultMaxFileBytes + 1]);

        ShareImportResult result = ShareImport.ImportFile(path);

        Assert.False(result.Success);
        Assert.Null(result.Profile);
        Assert.Equal(ShareImportError.FileTooLarge, result.Error);
    }

    [Fact]
    public void ImportFile_InvalidUtf8_ReturnsInvalidUtf8()
    {
        string invalid = WriteFile("invalid-utf8.txt", new byte[] { 0xFF, 0xFE, 0x41 });
        ShareImportResult result = ShareImport.ImportFile(invalid);
        Assert.Equal(ShareImportError.InvalidUtf8, result.Error);
        Assert.Null(result.Profile);

        UnicodeEncoding utf16 = new(bigEndian: false, byteOrderMark: true);
        byte[] withBom = [.. utf16.GetPreamble(), .. utf16.GetBytes(TestData.ValidUri())];
        string utf16Path = WriteFile("utf16.txt", withBom);
        Assert.Equal(ShareImportError.InvalidUtf8, ShareImport.ImportFile(utf16Path).Error);

        // BOM-less UTF-16 ASCII happens to be valid UTF-8 (with NUL bytes), so it is rejected by URI validation.
        string bomless = WriteFile("utf16-bomless.txt", Encoding.Unicode.GetBytes(TestData.ValidUri()));
        ShareImportResult bomlessResult = ShareImport.ImportFile(bomless);
        Assert.Equal(ShareImportError.InvalidUri, bomlessResult.Error);
        Assert.Equal(ShareUriError.ControlCharacter, bomlessResult.UriError);
    }

    [Fact]
    public void ImportFile_MultipleLinesOrExtraText_ReturnsInvalidUri()
    {
        string path = WriteFile("multi.txt", "\n" + TestData.ValidUri() + "\nextra");

        ShareImportResult result = ShareImport.ImportFile(path);

        Assert.False(result.Success);
        Assert.Null(result.Profile);
        Assert.Equal(ShareImportError.InvalidUri, result.Error);
        Assert.Equal(ShareUriError.ControlCharacter, result.UriError);
    }

    [Fact]
    public void ImportFile_TextOverUriLimitWithinByteLimit_ReturnsTextTooLarge()
    {
        string content = "tsubasa-sharp://" + new string('a', ShareUriCodec.MaxUriLength);
        string path = WriteFile("long-text.txt", content);

        ShareImportResult result = ShareImport.ImportFile(path, maxBytes: ShareImport.DefaultMaxFileBytes);

        Assert.False(result.Success);
        Assert.Null(result.Profile);
        Assert.Equal(ShareImportError.TextTooLarge, result.Error);
    }

    [Fact]
    public void ImportFile_MissingFileDirectoryOrEmptyPath_ReturnsIoFailure()
    {
        string missing = Path.Combine(_tempDirectory, "does-not-exist.txt");
        ShareImportResult missingResult = ShareImport.ImportFile(missing);
        Assert.False(missingResult.Success);
        Assert.Null(missingResult.Profile);
        Assert.Equal(ShareImportError.IoFailure, missingResult.Error);
        Assert.DoesNotContain(missing, missingResult.Message);

        ShareImportResult directoryResult = ShareImport.ImportFile(_tempDirectory);
        Assert.Equal(ShareImportError.IoFailure, directoryResult.Error);

        Assert.Equal(ShareImportError.IoFailure, ShareImport.ImportFile("  ").Error);
        Assert.Equal(ShareImportError.IoFailure, ShareImport.ImportFile(null).Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ImportFile_NonPositiveMaxBytes_Throws(int maxBytes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ShareImport.ImportFile("whatever.txt", maxBytes));
    }

    [Fact]
    public void ImportText_ErrorMessage_DoesNotContainRawTrimmedText()
    {
        string raw = "tsubasa-sharp://v1/share?secret" + "=" + TestData.SampleMarker + "&port=not-a-port";
        ShareImportResult result = ShareImport.ImportText(raw);

        Assert.False(result.Success);
        Assert.Equal(ShareImportError.InvalidUri, result.Error);
        Assert.Equal(ShareUriError.MissingParameter, result.UriError);
        Assert.DoesNotContain(TestData.SampleMarker, result.Message);
        Assert.DoesNotContain("not-a-port", result.Message);
        Assert.DoesNotContain(TestData.SampleMarker, result.ToString());
        Assert.Contains("InvalidUri", result.ToString());
        Assert.Contains("MissingParameter", result.ToString());
    }
}
