using System.Text;
using TsubasaSharp.Qr;

namespace TsubasaSharp.Cli;

/// <summary>Safe QR wrappers for setup and share qr. Error messages contain only sizes and labels, never payload text.</summary>
internal static class CliQr
{
    public static void EnsurePayloadFits(string payload, string tooLargeCode, string label)
    {
        int byteCount = Encoding.UTF8.GetByteCount(payload);
        if (byteCount > QrCodeRenderer.MaxPayloadBytes)
            throw TooLarge(byteCount, tooLargeCode, label);
    }

    public static string RenderTerminal(string payload, string tooLargeCode, string label)
    {
        EnsurePayloadFits(payload, tooLargeCode, label);
        try
        {
            return QrCodeRenderer.RenderTerminal(payload);
        }
        catch (ArgumentException)
        {
            throw TooLarge(Encoding.UTF8.GetByteCount(payload), tooLargeCode, label);
        }
    }

    public static byte[] RenderPng(string payload, string tooLargeCode, string label)
    {
        EnsurePayloadFits(payload, tooLargeCode, label);
        try
        {
            return QrCodeRenderer.RenderPng(payload);
        }
        catch (ArgumentException)
        {
            throw TooLarge(Encoding.UTF8.GetByteCount(payload), tooLargeCode, label);
        }
    }

    private static CliOperationException TooLarge(int byteCount, string code, string label) =>
        new(code, $"{label} is {byteCount} UTF-8 bytes and exceeds the QR maximum of {QrCodeRenderer.MaxPayloadBytes} bytes; no QR code was produced.");
}
