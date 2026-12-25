namespace TsubasaSharp.Qr.Tests;

public sealed class QrCodeRendererTerminalTests
{
    private const string DemoUri = "tsubasa://share/demo?token=fixture-not-a-secret";

    [Fact]
    public void RenderTerminal_Default_IsAnsiHalfBlockQrWithStandardQuietZone()
    {
        string output = QrCodeRenderer.RenderTerminal(DemoUri);

        Assert.NotEmpty(output);
        Assert.DoesNotContain("\r", output, StringComparison.Ordinal);
        Assert.DoesNotContain(DemoUri, output, StringComparison.Ordinal);
        bool[,] modules = TerminalTestDecoder.Decode(output, TerminalQrStyle.AnsiBlackOnWhite);
        QrTestAssertions.AssertValidSymbol(modules, hasTerminalHalfRowPadding: true);
    }

    [Fact]
    public void RenderTerminal_Default_ForcesBlackOnWhiteAndResetsEachLine()
    {
        string output = QrCodeRenderer.RenderTerminal(DemoUri);
        bool[,] modules = TerminalTestDecoder.Decode(output, TerminalQrStyle.AnsiBlackOnWhite);
        int expectedColumns = modules.GetLength(1);
        string[] lines = output.Split('\n');

        Assert.Equal((expectedColumns + 1) / 2, lines.Length);
        foreach (string line in lines)
        {
            Assert.StartsWith("\u001b[30;107m", line);
            Assert.EndsWith("\u001b[0m", line);
            string visible = line["\u001b[30;107m".Length..^"\u001b[0m".Length];
            Assert.Equal(expectedColumns, visible.Length);
            Assert.DoesNotContain("\u001b", visible, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(TerminalQrStyle.DarkInkOnLightBackground)]
    [InlineData(TerminalQrStyle.LightInkOnDarkBackground)]
    public void RenderTerminal_PlainStyles_EmitNoAnsiAndRemainValidQrs(TerminalQrStyle style)
    {
        string output = QrCodeRenderer.RenderTerminal(DemoUri, style);

        Assert.NotEmpty(output);
        Assert.DoesNotContain("\u001b", output, StringComparison.Ordinal);
        bool[,] modules = TerminalTestDecoder.Decode(output, style);
        QrTestAssertions.AssertValidSymbol(modules, hasTerminalHalfRowPadding: true);
    }

    [Fact]
    public void RenderTerminal_AllStyles_EncodeIdenticalModuleMatrix()
    {
        bool[,] reference = TerminalTestDecoder.Decode(
            QrCodeRenderer.RenderTerminal(DemoUri),
            TerminalQrStyle.AnsiBlackOnWhite);

        foreach (TerminalQrStyle style in Enum.GetValues<TerminalQrStyle>())
        {
            bool[,] modules = TerminalTestDecoder.Decode(QrCodeRenderer.RenderTerminal(DemoUri, style), style);
            QrTestAssertions.AssertSameMatrix(reference, modules);
        }
    }

    [Fact]
    public void RenderTerminal_DefaultStyle_IsAnsiBlackOnWhite()
    {
        Assert.Equal(
            QrCodeRenderer.RenderTerminal(DemoUri, TerminalQrStyle.AnsiBlackOnWhite),
            QrCodeRenderer.RenderTerminal(DemoUri));
    }

    [Fact]
    public void RenderTerminal_SamePayload_IsIdenticalText()
    {
        Assert.Equal(QrCodeRenderer.RenderTerminal(DemoUri), QrCodeRenderer.RenderTerminal(DemoUri));
    }

    [Theory]
    [InlineData("x")]
    [InlineData("tsubasa://share/demo")]
    [InlineData("https://example.test/a?b=c#d")]
    [InlineData("Tsubasa-Sharp / 分享 QR 测试")]
    public void RenderTerminal_AnyShortPayload_HasStandardGeometryAndQuietZone(string payload)
    {
        string output = QrCodeRenderer.RenderTerminal(payload);

        Assert.DoesNotContain(payload, output, StringComparison.Ordinal);
        bool[,] modules = TerminalTestDecoder.Decode(output, TerminalQrStyle.AnsiBlackOnWhite);
        QrTestAssertions.AssertValidSymbol(modules, hasTerminalHalfRowPadding: true);
    }
}
