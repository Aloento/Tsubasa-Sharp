using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TsubasaSharp.Crypto;

/// <summary>
/// One direction's AES-256-GCM key (12-byte nonce, 16-byte tag, optional AAD).
/// The key object is reusable; packet buffers belong to the caller. When the
/// x64 Intel IPsec MB library is present and passes its self-test, sealing uses
/// its multi-buffer AES-256-GCM jobs; otherwise sealing falls back to the
/// .NET built-in AesGcm. Open/decrypt uses the built-in AesGcm in M0.
/// A single key object (and its native manager) must not be used concurrently.
/// </summary>
public sealed unsafe class Aes256GcmKey : IDisposable
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const string BuiltInBackendName = "AesGcm (.NET built-in)";

    private readonly AesGcm _gcm;
    private readonly AesGcmIpsacMb? _native;

    /// <summary>Name of the backend selected for new key objects.</summary>
    public static string ActiveBackend => AesGcmIpsacMb.Available
        ? $"Intel IPsec MB {AesGcmIpsacMb.Version} ({AesGcmIpsacMb.FeatureSummary})"
        : BuiltInBackendName;

    /// <summary>Whether the native library loaded and passed its self-test and CPU feature gate.</summary>
    public static bool NativeAvailable => AesGcmIpsacMb.Available;

    /// <summary>Reason for selecting the active backend, including the loaded library path or fallback cause.</summary>
    public static string NativeBackendStatus => AesGcmIpsacMb.Diagnostic;

    /// <summary>Backend used by this key instance for sealing.</summary>
    public string BackendName => _native != null ? "Intel IPsec MB" : BuiltInBackendName;

    public Aes256GcmKey(ReadOnlySpan<byte> key) : this(key, allowNative: true) { }

    internal Aes256GcmKey(ReadOnlySpan<byte> key, bool allowNative)
    {
        if (key.Length != KeySize) throw new ArgumentException("AES-256-GCM key must be 32 bytes", nameof(key));
        _gcm = new AesGcm(key, TagSize);
        _native = allowNative ? AesGcmIpsacMb.TryCreate(key, out _) : null;
    }

    /// <summary>Seals into caller buffers. ciphertext and tag must not overlap plaintext.</summary>
    public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag, ReadOnlySpan<byte> associatedData = default)
    {
        if (nonce.Length != NonceSize) throw new ArgumentException("nonce must be 12 bytes", nameof(nonce));
        if (ciphertext.Length < plaintext.Length) throw new ArgumentException("ciphertext buffer is too small", nameof(ciphertext));
        if (tag.Length != TagSize) throw new ArgumentException("tag must be 16 bytes", nameof(tag));
        if (_native == null)
        {
            _gcm.Encrypt(nonce, plaintext, ciphertext[..plaintext.Length], tag, associatedData);
            return;
        }
        fixed (byte* noncePtr = nonce)
        fixed (byte* plaintextPtr = plaintext)
        fixed (byte* ciphertextPtr = ciphertext)
        fixed (byte* tagPtr = tag)
        fixed (byte* aadPtr = associatedData)
        {
            var item = new AesGcmBatchItem(noncePtr, plaintextPtr, ciphertextPtr, tagPtr, aadPtr, plaintext.Length, associatedData.Length);
            var items = MemoryMarshal.CreateReadOnlySpan(ref item, 1);
            _native.SealBatch(items);
        }
    }

    /// <summary>
    /// Seals a batch of packets. On the native backend the whole batch is submitted
    /// as Intel IPsec MB burst jobs; on the built-in backend each item is sealed in
    /// order with AesGcm. Pointers must stay valid for the duration of the call and
    /// buffers must not overlap within an item.
    /// </summary>
    public void SealBatch(ReadOnlySpan<AesGcmBatchItem> items)
    {
        if (items.IsEmpty) return;
        for (int i = 0; i < items.Length; i++)
        {
            ref readonly AesGcmBatchItem item = ref items[i];
            if (item.Nonce == null) throw new ArgumentException("nonce pointer is null", nameof(items));
            if (item.Tag == null) throw new ArgumentException("tag pointer is null", nameof(items));
            if (item.PlaintextLength < 0) throw new ArgumentOutOfRangeException(nameof(items), "plaintext length must be non-negative");
            if (item.AssociatedDataLength < 0) throw new ArgumentOutOfRangeException(nameof(items), "AAD length must be non-negative");
            if (item.PlaintextLength > 0 && (item.Plaintext == null || item.Ciphertext == null))
                throw new ArgumentException("plaintext and ciphertext pointers are required for non-empty plaintext", nameof(items));
            if (item.AssociatedDataLength > 0 && item.AssociatedData == null)
                throw new ArgumentException("AAD pointer is required when AAD length is positive", nameof(items));
        }
        if (_native != null)
        {
            _native.SealBatch(items);
            return;
        }
        for (int i = 0; i < items.Length; i++)
        {
            ref readonly AesGcmBatchItem item = ref items[i];
            var nonce = new ReadOnlySpan<byte>(item.Nonce, NonceSize);
            var plaintext = item.Plaintext == null ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(item.Plaintext, item.PlaintextLength);
            var ciphertext = item.Ciphertext == null ? Span<byte>.Empty : new Span<byte>(item.Ciphertext, item.PlaintextLength);
            var aad = item.AssociatedData == null ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(item.AssociatedData, item.AssociatedDataLength);
            var tag = new Span<byte>(item.Tag, TagSize);
            _gcm.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }
    }

    /// <summary>Verifies the tag and decrypts. Throws AuthenticationTagMismatchException on failure.</summary>
    public void Open(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext, ReadOnlySpan<byte> associatedData = default)
    {
        if (nonce.Length != NonceSize) throw new ArgumentException("nonce must be 12 bytes", nameof(nonce));
        if (plaintext.Length < ciphertext.Length) throw new ArgumentException("plaintext buffer is too small", nameof(plaintext));
        if (tag.Length != TagSize) throw new ArgumentException("tag must be 16 bytes", nameof(tag));
        _gcm.Decrypt(nonce, ciphertext, tag, plaintext[..ciphertext.Length], associatedData);
    }

    public void Dispose()
    {
        _native?.Dispose();
        _gcm.Dispose();
    }
}