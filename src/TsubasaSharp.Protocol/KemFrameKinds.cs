namespace TsubasaSharp.Protocol;

/// <summary>Kinds carried by a KEM (0x0E) frame of the post-quantum exchange.</summary>
public static class KemFrameKinds
{
    /// <summary>Source symbol Idx of N of the initiator's ML-KEM encapsulation key.</summary>
    public const byte KeySource = 1;
    /// <summary>Repair symbol over the encapsulation key sources, coefficients from Seed.</summary>
    public const byte KeyRepair = 2;
    /// <summary>Source symbol Idx of N of the responder's ML-KEM ciphertext.</summary>
    public const byte CiphertextSource = 3;
    /// <summary>Repair symbol over the ciphertext sources, coefficients from Seed.</summary>
    public const byte CiphertextRepair = 4;
    /// <summary>The initiator holds N ciphertext symbols; Idx counts its askings.</summary>
    public const byte Have = 5;
}
