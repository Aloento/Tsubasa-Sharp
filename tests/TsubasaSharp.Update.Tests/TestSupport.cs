using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TsubasaSharp.Update.Tests;

internal static class TestSupport
{
    public const string KeyId = "test-update-key-2026";
    public const string WindowsFile = "TsubasaSharp-1.4.0-win-x64.zip";
    public static readonly Uri DefaultFeedUri = new("https://updates.example.test/channels/stable/latest.json");
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    internal sealed class KeyMaterial : IDisposable
    {
        public KeyMaterial(string keyId, ECDsa key)
        {
            KeyId = keyId;
            Key = key;
            Trust = new UpdateTrustStore([UpdateVerificationKey.FromKey(keyId, key)]);
        }

        public string KeyId { get; }
        public ECDsa Key { get; }
        public UpdateTrustStore Trust { get; }
        public void Dispose() => Key.Dispose();
    }

    public static KeyMaterial NewKey(string keyId = KeyId)
    {
        ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new KeyMaterial(keyId, key);
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    internal sealed record AssetSpec(
        string Platform, string Kind, string File, string Sha256, long SizeBytes, string? Rid, IReadOnlyList<string>? Abis = null)
    {
        public JsonObject ToJson()
        {
            var asset = new JsonObject
            {
                ["platform"] = Platform,
                ["kind"] = Kind,
                ["file"] = File,
                ["sha256"] = Sha256,
                ["size"] = SizeBytes,
            };
            if (Rid is not null) asset["rid"] = Rid;
            if (Abis is not null)
            {
                var array = new JsonArray();
                foreach (string abi in Abis) array.Add(abi);
                asset["abis"] = array;
            }
            return asset;
        }
    }

    public static AssetSpec Asset(string platform, string kind, string file, byte[] content, string? rid, IReadOnlyList<string>? abis = null) =>
        new(platform, kind, file, Sha256Hex(content), content.LongLength, rid, abis);

    public static AssetSpec WindowsAsset(byte[] content, string file = WindowsFile, string kind = "installer", string rid = "win-x64") =>
        Asset("windows", kind, file, content, rid);

    public static IReadOnlyList<AssetSpec> DefaultAssets(string version = "1.4.0") =>
    [
        new("windows", "installer", $"TsubasaSharp-{version}-win-x64.zip", Sha256Hex($"checker-fixture-windows-{version}"), 1024, "win-x64"),
        new("linux", "cli", $"TsubasaSharp-{version}-linux-x64.tar.gz", Sha256Hex($"checker-fixture-linux-{version}"), 1024, "linux-x64"),
        new("macos", "desktop", $"TsubasaSharp-{version}-osx-arm64.zip", Sha256Hex($"checker-fixture-macos-{version}"), 1024, "osx-arm64"),
        new("android", "apk", $"TsubasaSharp-{version}-android-arm64.apk", Sha256Hex($"checker-fixture-android-{version}"), 1024, null, ["arm64-v8a"]),
    ];

    public static JsonObject BuildUnsignedFeed(
        string version, IEnumerable<AssetSpec> assets, string channel = "stable", string? minVersion = null, string? releaseNotes = null)
    {
        var array = new JsonArray();
        foreach (AssetSpec asset in assets) array.Add(asset.ToJson());
        var feed = new JsonObject
        {
            ["schema"] = UpdateLimits.FeedSchema,
            ["schemaVersion"] = UpdateLimits.FeedSchemaVersion,
            ["channel"] = channel,
            ["version"] = version,
            ["commit"] = "0123456789abcdef0123456789abcdef01234567",
            ["publishedAt"] = "2026-06-01T12:00:00Z",
            ["generatedAt"] = "2026-06-01T12:05:00+00:00",
            ["assets"] = array,
        };
        if (minVersion is not null) feed["minVersion"] = minVersion;
        if (releaseNotes is not null) feed["releaseNotes"] = releaseNotes;
        return feed;
    }

    public static string SignFeed(JsonObject feed, ECDsa key, string keyId = KeyId)
    {
        feed.Remove("signature");
        using JsonDocument document = JsonDocument.Parse(feed.ToJsonString());
        byte[] payload = UpdateFeedJson.CanonicalizePayload(document.RootElement);
        byte[] signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        feed["signature"] = new JsonObject
        {
            ["algorithm"] = UpdateLimits.SignatureAlgorithm,
            ["keyId"] = keyId,
            ["value"] = Convert.ToBase64String(signature),
        };
        return feed.ToJsonString(PrettyJson);
    }

    public static string CreateSignedFeed(
        KeyMaterial key, string version = "1.4.0", IEnumerable<AssetSpec>? assets = null,
        string channel = "stable", string? minVersion = null, string? releaseNotes = null)
    {
        if (releaseNotes is null && minVersion is null)
        {
            return SignFeed(BuildUnsignedFeed(version, assets ?? DefaultAssets(version), channel), key.Key, key.KeyId);
        }
        return SignFeed(BuildUnsignedFeed(version, assets ?? DefaultAssets(version), channel, minVersion, releaseNotes), key.Key, key.KeyId);
    }

    public static VerifiedUpdateFeed VerifyFeed(string json, KeyMaterial key, Uri? feedUri = null, bool allowInsecureLoopbackForTests = false) =>
        UpdateFeedVerifier.Verify(json, key.Trust, feedUri ?? DefaultFeedUri, allowInsecureLoopbackForTests);

    public static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Accept);

    internal sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        private readonly List<RecordedRequest> _requests = [];

        public IReadOnlyList<RecordedRequest> Requests
        {
            get { lock (_requests) return _requests.ToArray(); }
        }

        public int RequestCount => Requests.Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_requests)
                _requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Accept.ToString()));
            HttpResponseMessage response = await handler(request, cancellationToken).ConfigureAwait(false);
            response.RequestMessage ??= request;
            return response;
        }
    }

    public static HttpResponseMessage OkJson(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    public static HttpResponseMessage Status(HttpStatusCode status, string body = "") => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/plain"),
    };

    public static HttpResponseMessage OkBytesWithLength(byte[] data) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(data),
    };

    public static HttpResponseMessage OkChunkedBytes(byte[] data) => OkStream(new NonSeekableStream(new MemoryStream(data)));

    public static HttpResponseMessage OkStream(Stream stream) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(stream),
    };

    public static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    internal sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class BlockingAfterPrefixStream(byte[] prefix) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < prefix.Length)
            {
                int count = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return count;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    internal sealed class TestWorkspace : IDisposable
    {
        public TestWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "TsubasaSharp.Update.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of the per-test temp directory.
            }
        }
    }
}
