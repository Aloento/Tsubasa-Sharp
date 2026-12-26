namespace TsubasaSharp.Look;

/// <summary>Explicit server reply flights for look mode.</summary>
public static class QuicLookServerShapes
{
    /// <summary>
    /// Built-in reply shape when no probed site calibration is configured: one
    /// 1250-byte Initial carrying ACK plus the whole ServerHello, and one
    /// 1250-byte Handshake carrying the encrypted hybrid reply. This mirrors the
    /// reference server's fallback flight and is a fixed padding choice, not a
    /// measured site fingerprint.
    /// </summary>
    public static LookFirstFlightShape Default { get; } = new([
        new LookDatagramShape(1250, [
            LookPacketShape.Of(QuicPacketClass.Initial, 1250, acknowledges: true, new CryptoRange(0, 0)),
        ]),
        new LookDatagramShape(1250, [
            LookPacketShape.Of(QuicPacketClass.Handshake, 1250),
        ]),
    ]);
}
