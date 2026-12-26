namespace TsubasaSharp.Update;

/// <summary>HTTPS-only policy shared by feed verification, redirect handling and asset downloads.</summary>
internal static class UpdateUriPolicy
{
    /// <summary>
    /// HTTPS is always accepted. Plain HTTP is accepted only for loopback URIs when the explicit test option is
    /// enabled, and never as the target of a redirect away from HTTPS.
    /// </summary>
    public static bool IsAllowedFetchUri(Uri uri, bool allowInsecureLoopbackForTests, Uri? previousUri = null)
    {
        if (!uri.IsAbsoluteUri) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        if (uri.Scheme != Uri.UriSchemeHttp || !allowInsecureLoopbackForTests || !uri.IsLoopback) return false;
        if (previousUri is { IsAbsoluteUri: true } && previousUri.Scheme == Uri.UriSchemeHttps) return false;
        return true;
    }

    public static bool TryResolveAssetUri(Uri feedUri, string relativeFile, bool allowInsecureLoopbackForTests, out Uri resolved)
    {
        resolved = null!;
        if (!feedUri.IsAbsoluteUri || !UpdateFeedValidation.IsValidRelativePath(relativeFile)) return false;
        try
        {
            resolved = new Uri(feedUri, relativeFile);
        }
        catch (UriFormatException)
        {
            return false;
        }
        if (resolved.Query.Length != 0 || resolved.Fragment.Length != 0)
        {
            resolved = null!;
            return false;
        }
        if (!IsAllowedFetchUri(resolved, allowInsecureLoopbackForTests, previousUri: null))
        {
            resolved = null!;
            return false;
        }
        Uri directory = new(feedUri, ".");
        if (!resolved.AbsolutePath.StartsWith(directory.AbsolutePath, StringComparison.Ordinal))
        {
            resolved = null!;
            return false;
        }
        return true;
    }
}
