namespace TsubasaSharp.Qr.Tests;

public sealed class QrCodeRendererValidationTests
{
    private const string DemoUri = "tsubasa://share/demo?token=fixture-not-a-secret";

    [Fact]
    public void RenderTerminal_NullPayload_ThrowsArgumentNullException()
    {
        var ex = Assert.Throws<ArgumentNullException>(() => QrCodeRenderer.RenderTerminal(null!));

        Assert.Equal("payload", ex.ParamName);
    }

    [Fact]
    public void RenderPng_NullPayload_ThrowsArgumentNullException()
    {
        var ex = Assert.Throws<ArgumentNullException>(() => QrCodeRenderer.RenderPng(null!));

        Assert.Equal("payload", ex.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\r\n")]
    public void RenderTerminal_EmptyOrWhitespacePayload_ThrowsArgumentException(string payload)
    {
        var ex = Assert.Throws<ArgumentException>(() => QrCodeRenderer.RenderTerminal(payload));

        Assert.Equal("payload", ex.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t\r\n")]
    public void RenderPng_EmptyOrWhitespacePayload_ThrowsArgumentException(string payload)
    {
        var ex = Assert.Throws<ArgumentException>(() => QrCodeRenderer.RenderPng(payload));

        Assert.Equal("payload", ex.ParamName);
    }

    [Fact]
    public void RenderTerminal_ShareUriAtCodecLimit_IsRejectedWithoutEchoingPayload()
    {
        const string prefix = "tsubasa://share/";
        string payload = prefix + new string('a', 8192 - prefix.Length);
        Assert.Equal(8192, payload.Length);

        var ex = Assert.Throws<ArgumentException>(() => QrCodeRenderer.RenderTerminal(payload));

        Assert.Equal("payload", ex.ParamName);
        Assert.Contains("8192", ex.Message, StringComparison.Ordinal);
        Assert.Contains("2331", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(prefix, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(payload, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderPng_OverlongAsciiPayload_IsRejectedWithoutEchoingPayload()
    {
        const string prefix = "tsubasa://share/";
        string payload = prefix + new string('p', 2332 - prefix.Length);
        Assert.Equal(2332, payload.Length);

        var ex = Assert.Throws<ArgumentException>(() => QrCodeRenderer.RenderPng(payload));

        Assert.Equal("payload", ex.ParamName);
        Assert.Contains("2332", ex.Message, StringComparison.Ordinal);
        Assert.Contains("2331", ex.Message, StringComparison.Ordinal);
        Assert.Contains("version 40", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(prefix, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(payload, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderPng_MultibytePayload_CountsUtf8BytesForLimit()
    {
        string payload = new string('é', 1166);
        Assert.Equal(1166, payload.Length);
        Assert.Equal(2332, Encoding.UTF8.GetByteCount(payload));

        var ex = Assert.Throws<ArgumentException>(() => QrCodeRenderer.RenderPng(payload));

        Assert.Equal("payload", ex.ParamName);
        Assert.Contains("2332", ex.Message, StringComparison.Ordinal);
        Assert.Contains("2331", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("é", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderPng_AtMaximumPayloadBytes_ProducesVersion40Symbol()
    {
        string payload = new string('A', QrCodeRenderer.MaxPayloadBytes);

        byte[] png = QrCodeRenderer.RenderPng(payload, pixelsPerModule: 1);
        PngInfo info = PngTestDecoder.Parse(png);

        Assert.Equal(185, info.Header.Width);
        Assert.Equal(185, info.Header.Height);
        QrTestAssertions.AssertValidSymbol(PngTestDecoder.DecodeModules(png, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65)]
    [InlineData(int.MaxValue)]
    public void RenderPng_PixelsPerModuleOutsideSupportedRange_Throws(int pixelsPerModule)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => QrCodeRenderer.RenderPng(DemoUri, pixelsPerModule));

        Assert.Equal("pixelsPerModule", ex.ParamName);
        Assert.Contains("64", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void RenderTerminal_UnknownStyle_ThrowsArgumentOutOfRangeException(int style)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => QrCodeRenderer.RenderTerminal(DemoUri, (TerminalQrStyle)style));

        Assert.Equal("style", ex.ParamName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void SavePng_MissingPath_ThrowsArgumentException(string? filePath)
    {
        var ex = Assert.ThrowsAny<ArgumentException>(
            () => QrCodeRenderer.SavePng(DemoUri, filePath!));

        Assert.Equal("filePath", ex.ParamName);
    }

    [Fact]
    public void SavePng_InvalidPayload_DoesNotCreateFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa-qr-tests", Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(directory, "qr.png");

        var ex = Assert.Throws<ArgumentException>(
            () => QrCodeRenderer.SavePng(string.Empty, filePath));

        Assert.Equal("payload", ex.ParamName);
        Assert.False(Directory.Exists(directory));
        Assert.False(File.Exists(filePath));
    }
}
