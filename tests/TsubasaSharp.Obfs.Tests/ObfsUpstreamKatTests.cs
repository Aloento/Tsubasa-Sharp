using System.Buffers.Binary;
using System.Text.Json;
using Xunit;

namespace TsubasaSharp.Obfs.Tests;

public sealed class ObfsUpstreamKatTests
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public void KeyDerivation_MatchesUpstreamVectors()
    {
        KatFile file = Load();
        Assert.NotEmpty(file.KeyDerivation);
        foreach (KatKey vector in file.KeyDerivation)
        {
            byte[] psk = Convert.FromHexString(vector.PskHex);
            byte[] expected = Convert.FromHexString(vector.KeyHex);
            Assert.Equal(32, expected.Length);
            Assert.Equal(expected, ObfsCodec.DeriveKey(psk));
        }
    }

    [Fact]
    public void FixedNonceVectors_AreByteExact_AndUnwrapToPlaintext()
    {
        KatFile file = Load();
        Assert.NotEmpty(file.Vectors);
        foreach (KatVector vector in file.Vectors)
        {
            Assert.False(string.IsNullOrEmpty(vector.Name));
            byte[] psk = Convert.FromHexString(vector.PskHex);
            byte[] plaintext = Convert.FromHexString(vector.PlaintextHex);
            byte[] prefix = Convert.FromHexString(vector.PrefixHex);
            byte[] nonce = Convert.FromHexString(vector.NonceHex);
            byte[] expected = Convert.FromHexString(vector.WrappedHex);
            ObfsPrefixStyle style = ParseStyle(vector.PrefixStyle);

            Assert.Equal(ObfsCodec.Overhead + plaintext.Length, expected.Length);
            Assert.Equal(ObfsCodec.PrefixLength, prefix.Length);
            Assert.Equal(ObfsCodec.NonceLength, nonce.Length);
            Assert.Equal(prefix, expected.AsSpan(0, ObfsCodec.PrefixLength).ToArray());
            Assert.Equal(nonce, expected.AsSpan(ObfsCodec.PrefixLength, ObfsCodec.NonceLength).ToArray());
            if (style == ObfsPrefixStyle.TlsRecord)
            {
                Assert.Equal(0x17, prefix[0]);
                Assert.Equal(0x03, prefix[1]);
                Assert.Equal(0x03, prefix[2]);
                Assert.Equal(expected.Length - ObfsCodec.PrefixLength, BinaryPrimitives.ReadUInt16BigEndian(prefix.AsSpan(3, 2)));
            }

            using var codec = new ObfsCodec(psk, style);
            byte[] actual = codec.WrapDeterministic(plaintext, style, prefix, nonce);
            Assert.True(
                expected.AsSpan().SequenceEqual(actual),
                $"{vector.Name}: C# wrapped bytes differ from upstream ({Convert.ToHexString(actual.AsSpan(0, Math.Min(32, actual.Length)))}...)");

            Assert.True(codec.TryUnwrap(expected, out byte[] recovered), $"{vector.Name}: TryUnwrap failed");
            Assert.True(plaintext.AsSpan().SequenceEqual(recovered), $"{vector.Name}: recovered plaintext differs");
            Assert.True(plaintext.AsSpan().SequenceEqual(codec.Unwrap(expected)), $"{vector.Name}: Unwrap differs");

            // The receiver is mode-agnostic: the other style unwraps the same bytes.
            using var otherStyle = new ObfsCodec(psk, style == ObfsPrefixStyle.Random ? ObfsPrefixStyle.TlsRecord : ObfsPrefixStyle.Random);
            Assert.True(otherStyle.TryUnwrap(expected, out byte[] crossStyle));
            Assert.True(plaintext.AsSpan().SequenceEqual(crossStyle), $"{vector.Name}: cross-style unwrap differs");
        }
    }

    [Fact]
    public void LiveWrapVectors_UnwrapAndReproduceFromRecordedPrefixAndNonce()
    {
        KatFile file = Load();
        Assert.NotEmpty(file.LiveWrap);
        foreach (KatLive vector in file.LiveWrap)
        {
            Assert.False(string.IsNullOrEmpty(vector.Name));
            byte[] wrapped = Convert.FromHexString(vector.WrappedHex);
            byte[] plaintext = Convert.FromHexString(vector.PlaintextHex);
            ObfsPrefixStyle style = ParseStyle(vector.PrefixStyle);
            using var codec = new ObfsCodec(Convert.FromHexString(vector.PskHex), style);

            Assert.Equal(ObfsCodec.Overhead + plaintext.Length, wrapped.Length);
            Assert.True(codec.TryUnwrap(wrapped, out byte[] recovered), $"{vector.Name}: unwrap failed");
            Assert.True(plaintext.AsSpan().SequenceEqual(recovered), $"{vector.Name}: plaintext differs");

            // Reproducing upstream Wrap(pkt) from its recorded prefix and nonce checks its framing too.
            byte[] prefix = wrapped.AsSpan(0, ObfsCodec.PrefixLength).ToArray();
            byte[] nonce = wrapped.AsSpan(ObfsCodec.PrefixLength, ObfsCodec.NonceLength).ToArray();
            byte[] reproduced = codec.WrapDeterministic(plaintext, style, prefix, nonce);
            Assert.True(wrapped.AsSpan().SequenceEqual(reproduced), $"{vector.Name}: deterministic reproduction differs");

            if (style == ObfsPrefixStyle.TlsRecord)
            {
                Assert.Equal(0x17, prefix[0]);
                Assert.Equal(0x03, prefix[1]);
                Assert.Equal(0x03, prefix[2]);
                Assert.Equal(wrapped.Length - ObfsCodec.PrefixLength, BinaryPrimitives.ReadUInt16BigEndian(prefix.AsSpan(3, 2)));
            }
        }
    }

    private static KatFile Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Vectors", "obfs-upstream-kat.json");
        Assert.True(File.Exists(path), $"missing KAT file at {path}");
        using FileStream stream = File.OpenRead(path);
        KatFile file = JsonSerializer.Deserialize<KatFile>(stream, JsonOptions) ?? throw new InvalidDataException($"empty obfs KAT file: {path}");
        Assert.Equal(1, file.Schema);
        Assert.Equal("808c8d6b231d4e1fc29f75843717d72ce63227ff", file.UpstreamCommit);
        return file;
    }

    private static ObfsPrefixStyle ParseStyle(string style) => style switch
    {
        "random" => ObfsPrefixStyle.Random,
        "tlsRecord" => ObfsPrefixStyle.TlsRecord,
        _ => throw new InvalidDataException($"unknown obfs prefix style '{style}'"),
    };

    private sealed class KatFile
    {
        public int Schema { get; set; }
        public string UpstreamCommit { get; set; } = "";
        public List<KatKey> KeyDerivation { get; set; } = [];
        public List<KatVector> Vectors { get; set; } = [];
        public List<KatLive> LiveWrap { get; set; } = [];
    }

    private sealed class KatKey
    {
        public string Name { get; set; } = "";
        public string PskHex { get; set; } = "";
        public string KeyHex { get; set; } = "";
    }

    private sealed class KatVector
    {
        public string Name { get; set; } = "";
        public string PrefixStyle { get; set; } = "";
        public string PskHex { get; set; } = "";
        public string PlaintextHex { get; set; } = "";
        public string PrefixHex { get; set; } = "";
        public string NonceHex { get; set; } = "";
        public string WrappedHex { get; set; } = "";
    }

    private sealed class KatLive
    {
        public string Name { get; set; } = "";
        public string PrefixStyle { get; set; } = "";
        public string PskHex { get; set; } = "";
        public string PlaintextHex { get; set; } = "";
        public string WrappedHex { get; set; } = "";
    }
}
