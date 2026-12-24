using System.Runtime.InteropServices;

namespace TsubasaSharp.Crypto;

/// <summary>
/// One AES-256-GCM packet description for <see cref="Aes256GcmKey.SealBatch"/>.
/// Nonce (12 bytes), tag (16 bytes) and all buffers are caller-owned and must remain
/// pinned for the duration of the batch call. A null data pointer is permitted only
/// when its corresponding length is zero.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly unsafe struct AesGcmBatchItem
{
    public readonly byte* Nonce;
    public readonly byte* Plaintext;
    public readonly byte* Ciphertext;
    public readonly byte* Tag;
    public readonly byte* AssociatedData;
    public readonly int PlaintextLength;
    public readonly int AssociatedDataLength;

    public AesGcmBatchItem(byte* nonce, byte* plaintext, byte* ciphertext, byte* tag, byte* associatedData, int plaintextLength, int associatedDataLength)
    {
        Nonce = nonce;
        Plaintext = plaintext;
        Ciphertext = ciphertext;
        Tag = tag;
        AssociatedData = associatedData;
        PlaintextLength = plaintextLength;
        AssociatedDataLength = associatedDataLength;
    }
}