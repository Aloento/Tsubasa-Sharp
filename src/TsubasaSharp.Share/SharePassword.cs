using System.Buffers.Text;
using System.Security.Cryptography;

namespace TsubasaSharp.Share;

/// <summary>Cryptographically secure password generation for setup and share links.</summary>
public static class SharePassword
{
    /// <summary>Minimum random byte count, also the default.</summary>
    public const int MinimumBytes = ShareProfile.MinPasswordBytes;

    /// <summary>Maximum random byte count.</summary>
    public const int MaximumBytes = ShareProfile.MaxPasswordBytes;

    /// <summary>Default random byte count (32 bytes = 256 bits).</summary>
    public const int DefaultBytes = MinimumBytes;

    /// <summary>
    /// Generates <paramref name="byteCount"/> cryptographically random bytes with
    /// <see cref="RandomNumberGenerator.GetBytes(int)"/> and returns them as unpadded base64url text
    /// (43 characters for the 32-byte default). The random buffer is zeroed after encoding.
    /// </summary>
    public static string Generate(int byteCount = DefaultBytes)
    {
        if (byteCount is < MinimumBytes or > MaximumBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(byteCount),
                byteCount,
                $"Random password size must be in {MinimumBytes}..{MaximumBytes} bytes.");
        }

        byte[] random = RandomNumberGenerator.GetBytes(byteCount);
        try
        {
            return Base64Url.EncodeToString(random);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(random);
        }
    }
}
