namespace TsubasaSharp.Share.Tests;

internal static class TestData
{
    public const string SampleMaterial = "S3cret+/=&% value with spaces 0123456789-ABCDEFG";
    public const string SampleMarker = "SentinelSecret-9f8e7d6c5b4a39281706f5e4d3c2b1a0";

    public static ShareProfile Profile() => new()
    {
        Name = "Office + Home 100% 日本",
        ServerHost = "vpn.example.com",
        ServerPort = 8443,
        FecGeneration = 16,
        FecRepairs = 8,
        Harq = true,
        Reorder = true,
        ObfsPrefix = ObfsPrefix.Tls,
        PasswordEnvironmentVariable = "WORK_PASSWORD",
        Password = SampleMaterial,
    };

    public static ShareProfile Basic() => new()
    {
        Name = "basic-share",
        ServerHost = "127.0.0.1",
        ServerPort = 443,
        FecGeneration = 16,
        FecRepairs = 8,
        Harq = false,
        Reorder = false,
        ObfsPrefix = ObfsPrefix.Off,
        Password = SampleMaterial,
    };

    public static ShareProfile Clone(
        ShareProfile source,
        string? name = null,
        string? host = null,
        int? port = null,
        int? fecGeneration = null,
        int? fecRepairs = null,
        bool? harq = null,
        bool? reorder = null,
        ObfsPrefix? obfsPrefix = null,
        CarrierSelectionMode? carrier = null,
        string? env = null,
        string? sample = null)
    {
        return new ShareProfile
        {
            Name = name ?? source.Name,
            ServerHost = host ?? source.ServerHost,
            ServerPort = port ?? source.ServerPort,
            FecGeneration = fecGeneration ?? source.FecGeneration,
            FecRepairs = fecRepairs ?? source.FecRepairs,
            Harq = harq ?? source.Harq,
            Reorder = reorder ?? source.Reorder,
            ObfsPrefix = obfsPrefix ?? source.ObfsPrefix,
            Carrier = carrier ?? source.Carrier,
            PasswordEnvironmentVariable = env ?? source.PasswordEnvironmentVariable,
            Password = sample ?? source.Password,
        };
    }

    public static string ValidUri(ShareProfile? profile = null) => ShareUriCodec.Encode(profile ?? Profile());

    public static string Query(string uri)
    {
        int question = uri.IndexOf('?');
        return uri[(question + 1)..];
    }

    /// <summary>Replaces one query parameter with raw (unencoded) text for malformed-input tests.</summary>
    public static string ReplaceRawParameter(string uri, string key, string rawValue)
    {
        int question = uri.IndexOf('?');
        string prefix = uri[..(question + 1)];
        string[] segments = uri[(question + 1)..].Split('&');
        for (int i = 0; i < segments.Length; i++)
        {
            int equals = segments[i].IndexOf('=');
            if (string.Equals(segments[i][..equals], key, StringComparison.Ordinal))
            {
                segments[i] = key + "=" + rawValue;
                break;
            }
        }

        return prefix + string.Join('&', segments);
    }

    /// <summary>Replaces one query parameter with percent-encoded text for a given decoded value.</summary>
    public static string ReplaceParameter(string uri, string key, string decodedValue)
        => ReplaceRawParameter(uri, key, Uri.EscapeDataString(decodedValue));

    public static string RemoveParameter(string uri, string key)
    {
        int question = uri.IndexOf('?');
        string prefix = uri[..(question + 1)];
        string[] segments = uri[(question + 1)..].Split('&');
        IEnumerable<string> kept = segments.Where(segment =>
            !string.Equals(segment[..segment.IndexOf('=')], key, StringComparison.Ordinal));
        return prefix + string.Join('&', kept);
    }

    public static string AppendRaw(string uri, string rawSuffix) => uri + "&" + rawSuffix;
}
