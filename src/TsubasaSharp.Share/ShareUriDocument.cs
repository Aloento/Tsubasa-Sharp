namespace TsubasaSharp.Share;

/// <summary>
/// A generated share URI together with an explicit indication that it contains a secret. Callers should
/// show <see cref="Warning"/> before displaying or writing <see cref="Uri"/>, and must not log
/// <see cref="ToString"/> output as if it were the URI (it withholds the URI).
/// </summary>
public sealed class ShareUriDocument
{
    internal ShareUriDocument(string uri)
    {
        Uri = uri;
    }

    /// <summary>The share URI text. It embeds the server password and must be handled as a secret.</summary>
    public string Uri { get; }

    /// <summary>Always true for v1 share documents.</summary>
    public bool ContainsSecret => true;

    /// <summary>Fixed user-facing warning that the URI embeds a password.</summary>
    public string Warning => ShareUriCodec.SecretWarning;

    /// <summary>Redacted representation that withholds <see cref="Uri"/>.</summary>
    public override string ToString() =>
        "[Tsubasa-Sharp share URI withheld: contains a secret; " + ShareUriCodec.SecretWarning + "]";
}
