namespace TsubasaSharp.Qr.Tests;

internal static class QrTestAssertions
{
    private const int QuietZone = 4;

    public static void AssertValidSymbol(bool[,] matrix, bool hasTerminalHalfRowPadding = false)
    {
        int height = matrix.GetLength(0);
        int width = matrix.GetLength(1);
        Assert.Equal(hasTerminalHalfRowPadding ? width + 1 : width, height);
        Assert.InRange(width, 29, 185);
        Assert.Equal(1, width % 4);

        for (int y = 0; y < QuietZone; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Assert.False(matrix[y, x], $"Top quiet zone is dark at ({x},{y}).");
            }
        }

        for (int y = width - QuietZone; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Assert.False(matrix[y, x], $"Bottom quiet zone is dark at ({x},{y}).");
            }
        }

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < QuietZone; x++)
            {
                Assert.False(matrix[y, x], $"Left quiet zone is dark at ({x},{y}).");
            }

            for (int x = width - QuietZone; x < width; x++)
            {
                Assert.False(matrix[y, x], $"Right quiet zone is dark at ({x},{y}).");
            }
        }

        AssertFinderPattern(matrix, QuietZone, QuietZone);
        AssertFinderPattern(matrix, QuietZone, width - QuietZone - 7);
        AssertFinderPattern(matrix, width - QuietZone - 7, QuietZone);
    }

    public static void AssertSameMatrix(bool[,] expected, bool[,] actual)
    {
        Assert.Equal(expected.GetLength(0), actual.GetLength(0));
        Assert.Equal(expected.GetLength(1), actual.GetLength(1));
        for (int y = 0; y < expected.GetLength(0); y++)
        {
            for (int x = 0; x < expected.GetLength(1); x++)
            {
                Assert.True(expected[y, x] == actual[y, x], $"Module ({x},{y}) differs.");
            }
        }
    }

    private static void AssertFinderPattern(bool[,] matrix, int top, int left)
    {
        for (int row = 0; row < 7; row++)
        {
            for (int column = 0; column < 7; column++)
            {
                bool expectedDark = row is 0 or 6 || column is 0 or 6
                    || (row is >= 2 and <= 4 && column is >= 2 and <= 4);
                Assert.True(
                    matrix[top + row, left + column] == expectedDark,
                    $"Finder pattern mismatch at ({left + column},{top + row}).");
            }
        }
    }
}
