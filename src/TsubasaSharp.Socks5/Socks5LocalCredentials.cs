using System.Security.Cryptography;
using System.Text;

namespace TsubasaSharp.Socks5;

/// <summary>Expected credentials for optional local RFC 1929 username/passphrase authentication.</summary>
internal sealed class Socks5LocalCredentials
{
    private readonly byte[] _username;
    private readonly byte[] _passphrase;

    private Socks5LocalCredentials(byte[] username, byte[] passphrase)
    {
        _username = username;
        _passphrase = passphrase;
    }

    internal static Socks5LocalCredentials Create(string username, string passphrase)
    {
        byte[] userBytes = Encoding.UTF8.GetBytes(username);
        byte[] passBytes = Encoding.UTF8.GetBytes(passphrase);
        if (userBytes.Length is 0 or > 255)
            throw new ArgumentException("ProxyUsername must contain 1 to 255 UTF-8 bytes.", nameof(username));
        if (passBytes.Length is 0 or > 255)
            throw new ArgumentException("ProxyPassphrase must contain 1 to 255 UTF-8 bytes.", nameof(passphrase));
        return new Socks5LocalCredentials(userBytes, passBytes);
    }

    internal bool Matches(ReadOnlySpan<byte> username, ReadOnlySpan<byte> passphrase) =>
        CryptographicOperations.FixedTimeEquals(username, _username) &&
        CryptographicOperations.FixedTimeEquals(passphrase, _passphrase);
}
