using System.Buffers.Binary;
using System.IO.Compression;

namespace TsubasaSharp.Qr.Tests;

internal sealed record PngHeader(
    int Width,
    int Height,
    byte BitDepth,
    byte ColorType,
    byte Compression,
    byte Filter,
    byte Interlace);

internal sealed record PngInfo(PngHeader Header, IReadOnlyList<string> ChunkTypes, byte[] IdatData);

/// <summary>
/// Minimal PNG structure parser and 1-bit grayscale pixel reader used only by tests.
/// </summary>
internal static class PngTestDecoder
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static PngInfo Parse(byte[] png)
    {
        Assert.NotNull(png);
        Assert.True(png.Length >= Signature.Length + 25 + 12, "PNG is too short to contain IHDR and IEND.");
        Assert.True(png.AsSpan(0, Signature.Length).SequenceEqual(Signature), "Invalid PNG signature.");

        int offset = Signature.Length;
        PngHeader? header = null;
        var chunkTypes = new List<string>();
        using var idat = new MemoryStream();
        bool sawEnd = false;

        while (offset < png.Length)
        {
            Assert.True(png.Length - offset >= 12, $"Truncated PNG chunk at offset {offset}.");
            uint lengthValue = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
            Assert.True(lengthValue <= int.MaxValue, $"PNG chunk length is too large at offset {offset}.");
            int length = (int)lengthValue;
            string type = Encoding.ASCII.GetString(png, offset + 4, 4);
            int dataStart = offset + 8;
            Assert.True(length <= png.Length - dataStart - 4, $"PNG chunk {type} at offset {offset} is truncated.");

            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(dataStart + length, 4));
            uint computedCrc = ComputeCrc32(png.AsSpan(offset + 4, length + 4));
            Assert.True(storedCrc == computedCrc, $"PNG chunk {type} at offset {offset} has an invalid CRC.");
            chunkTypes.Add(type);

            if (type == "IHDR")
            {
                Assert.Null(header);
                Assert.Equal(Signature.Length, offset);
                Assert.Equal(13, length);
                ReadOnlySpan<byte> data = png.AsSpan(dataStart, length);
                header = new PngHeader(
                    checked((int)BinaryPrimitives.ReadUInt32BigEndian(data[..4])),
                    checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4))),
                    data[8],
                    data[9],
                    data[10],
                    data[11],
                    data[12]);
            }
            else if (type == "IDAT")
            {
                idat.Write(png, dataStart, length);
            }
            else if (type == "IEND")
            {
                Assert.Equal(0, length);
                sawEnd = true;
                offset = dataStart + length + 4;
                break;
            }

            offset = dataStart + length + 4;
        }

        Assert.True(sawEnd, "PNG is missing IEND.");
        Assert.Equal(png.Length, offset);
        Assert.NotNull(header);
        Assert.Equal("IHDR", chunkTypes[0]);
        Assert.Contains("IDAT", chunkTypes);
        Assert.Equal("IEND", chunkTypes[^1]);
        return new PngInfo(header!, chunkTypes, idat.ToArray());
    }

    /// <summary>Decodes a 1-bit grayscale PNG into modules; true means dark.</summary>
    public static bool[,] DecodeModules(byte[] png, int pixelsPerModule)
    {
        PngInfo info = Parse(png);
        PngHeader header = info.Header;
        Assert.Equal(1, header.BitDepth);
        Assert.Equal(0, header.ColorType);
        Assert.Equal(0, header.Compression);
        Assert.Equal(0, header.Filter);
        Assert.Equal(0, header.Interlace);
        Assert.InRange(pixelsPerModule, 1, int.MaxValue);
        Assert.Equal(0, header.Width % pixelsPerModule);
        Assert.Equal(0, header.Height % pixelsPerModule);

        int bytesPerRow = (header.Width + 7) / 8;
        int stride = bytesPerRow + 1;
        byte[] scanlines;
        using (var compressed = new MemoryStream(info.IdatData, writable: false))
        using (var zlib = new ZLibStream(compressed, CompressionMode.Decompress))
        using (var inflated = new MemoryStream())
        {
            zlib.CopyTo(inflated);
            scanlines = inflated.ToArray();
        }

        Assert.Equal(stride * header.Height, scanlines.Length);
        int moduleRows = header.Height / pixelsPerModule;
        int moduleColumns = header.Width / pixelsPerModule;
        var modules = new bool[moduleRows, moduleColumns];

        for (int moduleRow = 0; moduleRow < moduleRows; moduleRow++)
        {
            int firstPixelRow = moduleRow * pixelsPerModule;
            for (int pixelRow = firstPixelRow; pixelRow < firstPixelRow + pixelsPerModule; pixelRow++)
            {
                Assert.Equal(0, scanlines[pixelRow * stride]);
            }

            for (int moduleColumn = 0; moduleColumn < moduleColumns; moduleColumn++)
            {
                int firstPixelColumn = moduleColumn * pixelsPerModule;
                bool expectedDark = IsDarkAt(scanlines, stride, bytesPerRow, firstPixelRow, firstPixelColumn);
                for (int pixelRow = firstPixelRow; pixelRow < firstPixelRow + pixelsPerModule; pixelRow++)
                {
                    for (int pixelColumn = firstPixelColumn; pixelColumn < firstPixelColumn + pixelsPerModule; pixelColumn++)
                    {
                        bool dark = IsDarkAt(scanlines, stride, bytesPerRow, pixelRow, pixelColumn);
                        Assert.True(dark == expectedDark, $"Module ({moduleColumn},{moduleRow}) has inconsistent pixel colours at ({pixelColumn},{pixelRow}).");
                    }
                }

                modules[moduleRow, moduleColumn] = expectedDark;
            }
        }

        return modules;
    }

    private static bool IsDarkAt(byte[] scanlines, int stride, int bytesPerRow, int y, int x)
    {
        byte value = scanlines[(y * stride) + 1 + (x / 8)];
        bool white = (value & (0x80 >> (x % 8))) != 0;
        return !white;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
