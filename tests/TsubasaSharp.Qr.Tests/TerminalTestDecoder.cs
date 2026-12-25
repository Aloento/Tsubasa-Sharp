namespace TsubasaSharp.Qr.Tests;

/// <summary>
/// Decodes the renderer's terminal output back into logical dark/light modules so tests can verify
/// polarity, quiet zones, finder patterns and geometry without a QR decoder dependency.
/// </summary>
internal static class TerminalTestDecoder
{
    public const string AnsiPrefix = "\u001b[30;107m";
    public const string AnsiReset = "\u001b[0m";

    private static readonly char[] AllowedGlyphs = [' ', '▀', '▄', '█'];

    /// <summary>Returns a matrix where true means a dark module.</summary>
    public static bool[,] Decode(string output, TerminalQrStyle style)
    {
        Assert.NotEmpty(output);
        Assert.DoesNotContain("\r", output, StringComparison.Ordinal);

        string[] rawLines = output.Split('\n');
        var visibleLines = new string[rawLines.Length];
        int width = -1;

        for (int lineIndex = 0; lineIndex < rawLines.Length; lineIndex++)
        {
            string line = rawLines[lineIndex];
            if (style == TerminalQrStyle.AnsiBlackOnWhite)
            {
                Assert.StartsWith(AnsiPrefix, line);
                Assert.EndsWith(AnsiReset, line);
                line = line[AnsiPrefix.Length..^AnsiReset.Length];
            }

            Assert.DoesNotContain("\u001b", line, StringComparison.Ordinal);
            Assert.NotEmpty(line);
            Assert.All(line, glyph => Assert.Contains(glyph, AllowedGlyphs));

            if (width < 0)
            {
                width = line.Length;
            }
            else
            {
                Assert.Equal(width, line.Length);
            }

            visibleLines[lineIndex] = line;
        }

        Assert.True(width > 0);
        bool inkRepresentsDarkModule = style != TerminalQrStyle.LightInkOnDarkBackground;
        var matrix = new bool[visibleLines.Length * 2, width];

        for (int textRow = 0; textRow < visibleLines.Length; textRow++)
        {
            string line = visibleLines[textRow];
            for (int column = 0; column < width; column++)
            {
                (bool topInk, bool bottomInk) = line[column] switch
                {
                    '█' => (true, true),
                    '▀' => (true, false),
                    '▄' => (false, true),
                    ' ' => (false, false),
                    _ => throw new InvalidOperationException("Unexpected terminal QR glyph."),
                };

                matrix[textRow * 2, column] = topInk == inkRepresentsDarkModule;
                matrix[(textRow * 2) + 1, column] = bottomInk == inkRepresentsDarkModule;
            }
        }

        return matrix;
    }
}
