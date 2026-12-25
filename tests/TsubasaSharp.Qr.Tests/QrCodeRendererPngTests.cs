namespace TsubasaSharp.Qr.Tests;

public sealed class QrCodeRendererPngTests
{
    private const string DemoUri = "tsubasa://share/demo?token=fixture-not-a-secret";

    [Fact]
    public void RenderPng_Default_IsValidOneBitGrayscalePngWithIend()
    {
        byte[] png = QrCodeRenderer.RenderPng(DemoUri);

        Assert.True(png.Length > 33);
        Assert.Equal("89504E470D0A1A0A", Convert.ToHexString(png, 0, 8));
        PngInfo info = PngTestDecoder.Parse(png);
        Assert.Equal(new[] { "IHDR", "IDAT", "IEND" }, info.ChunkTypes);
        Assert.Equal(1, info.Header.BitDepth);
        Assert.Equal(0, info.Header.ColorType);
        Assert.Equal(0, info.Header.Compression);
        Assert.Equal(0, info.Header.Filter);
        Assert.Equal(0, info.Header.Interlace);
        Assert.Equal(info.Header.Width, info.Header.Height);
        Assert.Equal(0, info.Header.Width % 8);
        Assert.InRange(info.Header.Width / 8, 29, 185);
        Assert.Equal(1, (info.Header.Width / 8) % 4);
        QrTestAssertions.AssertValidSymbol(PngTestDecoder.DecodeModules(png, 8));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(13)]
    [InlineData(64)]
    public void RenderPng_PixelsPerModule_ScalesEveryModuleWithoutChangingMatrix(int pixelsPerModule)
    {
        byte[] reference = QrCodeRenderer.RenderPng(DemoUri, 1);
        bool[,] referenceModules = PngTestDecoder.DecodeModules(reference, 1);
        int modulesPerSide = referenceModules.GetLength(0);

        byte[] png = QrCodeRenderer.RenderPng(DemoUri, pixelsPerModule);
        PngInfo info = PngTestDecoder.Parse(png);

        Assert.Equal(modulesPerSide * pixelsPerModule, info.Header.Width);
        Assert.Equal(modulesPerSide * pixelsPerModule, info.Header.Height);
        bool[,] scaledModules = PngTestDecoder.DecodeModules(png, pixelsPerModule);
        QrTestAssertions.AssertSameMatrix(referenceModules, scaledModules);
        QrTestAssertions.AssertValidSymbol(scaledModules);
    }

    [Fact]
    public void RenderPng_DefaultPixelsPerModuleIsEight()
    {
        Assert.Equal(8, QrCodeRenderer.DefaultPixelsPerModule);
        Assert.Equal(QrCodeRenderer.RenderPng(DemoUri, 8), QrCodeRenderer.RenderPng(DemoUri));
    }

    [Fact]
    public void RenderPng_SamePayload_IsByteForByteDeterministic()
    {
        Assert.Equal(QrCodeRenderer.RenderPng(DemoUri), QrCodeRenderer.RenderPng(DemoUri));
    }

    [Theory]
    [InlineData("tsubasa://share/demo?token=fixture-not-a-secret")]
    [InlineData("Tsubasa-Sharp QR / 分享 URI")]
    public void PngAndDefaultTerminal_RepresentTheSameModuleMatrix(string payload)
    {
        const int pixelsPerModule = 4;
        byte[] png = QrCodeRenderer.RenderPng(payload, pixelsPerModule);
        bool[,] pngModules = PngTestDecoder.DecodeModules(png, pixelsPerModule);
        bool[,] terminalModules = TerminalTestDecoder.Decode(
            QrCodeRenderer.RenderTerminal(payload),
            TerminalQrStyle.AnsiBlackOnWhite);
        int width = pngModules.GetLength(0);

        Assert.Equal(width, terminalModules.GetLength(1));
        Assert.Equal(width + 1, terminalModules.GetLength(0));
        for (int y = 0; y < width; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Assert.True(
                    pngModules[y, x] == terminalModules[y, x],
                    $"Module ({x},{y}) differs between PNG and terminal output.");
            }
        }

        for (int x = 0; x < width; x++)
        {
            Assert.False(terminalModules[width, x], $"Terminal padding module at column {x} must be light.");
        }

        QrTestAssertions.AssertValidSymbol(pngModules);
        QrTestAssertions.AssertValidSymbol(terminalModules, hasTerminalHalfRowPadding: true);
    }

    [Fact]
    public void SavePng_WritesSameBytesAsRenderPng()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa-qr-tests", Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(directory, "qr.png");
        Directory.CreateDirectory(directory);
        try
        {
            QrCodeRenderer.SavePng(DemoUri, filePath, pixelsPerModule: 5);

            byte[] expected = QrCodeRenderer.RenderPng(DemoUri, 5);
            Assert.Equal(expected, File.ReadAllBytes(filePath));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
