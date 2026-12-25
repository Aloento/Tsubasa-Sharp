using System.Collections;
using System.Text;
using QRCoder;
using QRCoder.Exceptions;

namespace TsubasaSharp.Qr;

/// <summary>
/// Renders a UTF-8 payload as a QR code for terminal output or as a PNG byte array.
/// </summary>
/// <remarks>
/// <para>
/// Codes use error correction level M, a standard four-module quiet zone, automatic version selection
/// (versions 1-40) and UTF-8 byte mode. The maximum payload is <see cref="MaxPayloadBytes"/> UTF-8 bytes;
/// this is the version 40-M byte-mode capacity and is below the 8192-character ShareUriCodec limit.
/// </para>
/// <para>
/// The renderer never logs the payload and does not include it in validation error messages.
/// </para>
/// </remarks>
public static class QrCodeRenderer
{
    /// <summary>
    /// Maximum accepted payload size in UTF-8 bytes: 2331, the QR version 40-M byte-mode capacity.
    /// </summary>
    public const int MaxPayloadBytes = 2331;

    /// <summary>
    /// Number of light modules surrounding each side of the symbol (standard quiet zone).
    /// </summary>
    public const int QuietZoneModules = 4;

    /// <summary>
    /// Default number of pixels per module used by <see cref="RenderPng"/> and <see cref="SavePng"/>.
    /// </summary>
    public const int DefaultPixelsPerModule = 8;

    /// <summary>
    /// Largest accepted value for the pixels-per-module argument.
    /// </summary>
    public const int MaxPixelsPerModule = 64;

    private const string AnsiBlackOnWhite = "\u001b[30;107m";
    private const string AnsiReset = "\u001b[0m";

    /// <summary>
    /// Renders <paramref name="payload"/> as a scannable terminal QR code made of Unicode half-block cells.
    /// </summary>
    /// <param name="payload">The non-empty UTF-8 text to encode, such as a short share URI.</param>
    /// <param name="style">The terminal colour strategy. The default explicitly forces black-on-white using ANSI escapes.</param>
    /// <returns>
    /// The QR code as text, one module wide per character and two modules high per terminal row. Each line is
    /// separated by <c>\n</c>; there is no trailing newline. The four-module quiet zone is included.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="payload"/> is empty, whitespace, or exceeds <see cref="MaxPayloadBytes"/> UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="style"/> is not a defined <see cref="TerminalQrStyle"/> value.</exception>
    public static string RenderTerminal(string payload, TerminalQrStyle style = TerminalQrStyle.AnsiBlackOnWhite)
    {
        if (style is not (TerminalQrStyle.AnsiBlackOnWhite or TerminalQrStyle.LightInkOnDarkBackground or TerminalQrStyle.DarkInkOnLightBackground))
        {
            throw new ArgumentOutOfRangeException(nameof(style), style, "Unknown terminal QR style.");
        }

        using QRCodeData data = CreateQrData(payload);
        List<BitArray> matrix = data.ModuleMatrix;
        int moduleColumns = matrix.Count;
        bool ansi = style == TerminalQrStyle.AnsiBlackOnWhite;
        bool inkRepresentsDarkModule = style != TerminalQrStyle.LightInkOnDarkBackground;
        int textRows = (moduleColumns + 1) / 2;
        var output = new StringBuilder((moduleColumns + 24) * textRows);

        for (int textRow = 0; textRow < textRows; textRow++)
        {
            if (ansi)
            {
                output.Append(AnsiBlackOnWhite);
            }

            int topRow = textRow * 2;
            int bottomRow = topRow + 1;
            for (int column = 0; column < moduleColumns; column++)
            {
                bool topInk = InkForModule(matrix, topRow, column, moduleColumns, inkRepresentsDarkModule);
                bool bottomInk = InkForModule(matrix, bottomRow, column, moduleColumns, inkRepresentsDarkModule);
                output.Append((topInk, bottomInk) switch
                {
                    (true, true) => '█',
                    (true, false) => '▀',
                    (false, true) => '▄',
                    _ => ' ',
                });
            }

            if (ansi)
            {
                output.Append(AnsiReset);
            }

            if (textRow + 1 < textRows)
            {
                output.Append('\n');
            }
        }

        return output.ToString();
    }

    /// <summary>
    /// Renders <paramref name="payload"/> as a black-and-white, 1-bit grayscale PNG with a four-module quiet zone.
    /// </summary>
    /// <param name="payload">The non-empty UTF-8 text to encode, such as a short share URI.</param>
    /// <param name="pixelsPerModule">Edge length in pixels of a single module, from 1 through <see cref="MaxPixelsPerModule"/>; defaults to 8.</param>
    /// <returns>A complete PNG file as a newly allocated byte array.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="payload"/> is empty, whitespace, or exceeds <see cref="MaxPayloadBytes"/> UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="pixelsPerModule"/> is outside the supported range.</exception>
    public static byte[] RenderPng(string payload, int pixelsPerModule = DefaultPixelsPerModule)
    {
        if (pixelsPerModule is < 1 or > MaxPixelsPerModule)
        {
            throw new ArgumentOutOfRangeException(nameof(pixelsPerModule), pixelsPerModule, $"Pixels per module must be between 1 and {MaxPixelsPerModule}.");
        }

        using QRCodeData data = CreateQrData(payload);
        using var renderer = new PngByteQRCode(data);
        return renderer.GetGraphic(pixelsPerModule, drawQuietZones: true);
    }

    /// <summary>
    /// Renders a PNG and writes it to <paramref name="filePath"/>. Existing files are overwritten.
    /// </summary>
    /// <param name="payload">The non-empty UTF-8 text to encode.</param>
    /// <param name="filePath">Destination file path. Directory creation and file permissions are the caller's responsibility.</param>
    /// <param name="pixelsPerModule">Edge length in pixels of a single module, from 1 through <see cref="MaxPixelsPerModule"/>; defaults to 8.</param>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> or <paramref name="filePath"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="filePath"/> is empty or whitespace, or <paramref name="payload"/> is empty, whitespace, or exceeds <see cref="MaxPayloadBytes"/> UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="pixelsPerModule"/> is outside the supported range.</exception>
    public static void SavePng(string payload, string filePath, int pixelsPerModule = DefaultPixelsPerModule)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        byte[] png = RenderPng(payload, pixelsPerModule);
        File.WriteAllBytes(filePath, png);
    }

    private static QRCodeData CreateQrData(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new ArgumentException("QR payload must not be empty or whitespace.", nameof(payload));
        }

        int byteCount = Encoding.UTF8.GetByteCount(payload);
        if (byteCount > MaxPayloadBytes)
        {
            throw new ArgumentException(
                $"QR payload is {byteCount} UTF-8 bytes, which exceeds the maximum of {MaxPayloadBytes} bytes (QR version 40, error correction M, byte mode).",
                nameof(payload));
        }

        try
        {
            return QRCodeGenerator.GenerateQrCode(
                payload,
                QRCodeGenerator.ECCLevel.M,
                forceUtf8: true,
                utf8BOM: false,
                eciMode: QRCodeGenerator.EciMode.Default,
                requestedVersion: -1);
        }
        catch (DataTooLongException ex)
        {
            throw new ArgumentException(
                $"QR payload cannot be encoded within the maximum of {MaxPayloadBytes} bytes (QR version 40, error correction M, byte mode).",
                nameof(payload),
                ex);
        }
    }

    private static bool InkForModule(List<BitArray> matrix, int row, int column, int moduleColumns, bool inkRepresentsDarkModule)
    {
        bool dark = row < moduleColumns && matrix[row][column];
        return inkRepresentsDarkModule ? dark : !dark;
    }
}
