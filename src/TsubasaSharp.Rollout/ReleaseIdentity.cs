namespace TsubasaSharp.Rollout;

internal static class ReleaseIdentity
{
    /// <summary>Content-addressed release directory name: normalized version without build metadata plus 12 hex digits of the artifact digest.</summary>
    public static string Create(SemanticVersion version, string sha256)
    {
        var text = version.ToString();
        var plus = text.IndexOf('+');
        if (plus >= 0)
        {
            text = text[..plus];
        }

        return text + "-" + sha256[..12];
    }
}

/// <summary>Carries a structured failure out of payload preparation.</summary>
internal sealed class ReleasePayloadException(RolloutFailureCode code, string message) : Exception(message)
{
    public RolloutFailureCode Code { get; } = code;
}
