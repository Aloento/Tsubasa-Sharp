using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace TsubasaSharp.Crypto;

/// <summary>
/// The v2 password-to-PSK step: Argon2id, RFC 9106 second recommended option
/// (t=3, m=64 MiB, p=4), 32-byte output, fixed UTF-8 salt "tsubasa-psk-v1\0\0".
/// These parameters are part of the wire protocol; changing them breaks every peer.
/// </summary>
public static class PasswordKeyDerivation
{
    public const int OutputSize = 32;
    public const int Iterations = 3;
    public const int MemoryKiB = 64 * 1024;
    public const int Parallelism = 4;

    private static readonly byte[] Salt = "tsubasa-psk-v1\0\0"u8.ToArray();

    /// <summary>Derives the 32-byte PSK for a password, encoded as UTF-8.</summary>
    public static byte[] DerivePsk(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        return DerivePsk(Encoding.UTF8.GetBytes(password));
    }

    /// <summary>Derives the 32-byte PSK for raw UTF-8 password bytes.</summary>
    public static byte[] DerivePsk(ReadOnlySpan<byte> passwordUtf8)
    {
        var parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithIterations(Iterations)
            .WithMemoryAsKB(MemoryKiB)
            .WithParallelism(Parallelism)
            .WithSalt(Salt)
            .Build();

        var generator = new Argon2BytesGenerator();
        generator.Init(parameters);
        var output = new byte[OutputSize];
        generator.GenerateBytes(passwordUtf8.ToArray(), output);
        return output;
    }
}
