using System.Buffers.Binary;

namespace TsubasaSharp.Protocol.Tests;

public sealed class HandshakeBehaviorTests
{
    private static readonly byte[] Psk = TestData.Fill(0x5A, 32);

    private static (byte[] Private, byte[] Public) NewKeyPair()
    {
        var privateKey = new byte[32];
        var publicKey = new byte[32];
        X25519Agreement.GenerateKeyPair(privateKey, publicKey);
        return (privateKey, publicKey);
    }

    [Fact]
    public void NegotiatesHighestCommonVersion_AndIntersectsCapabilities()
    {
        const ulong initCaps = 0xF0F0_0000_0000_00FF;
        const ulong respCaps = 0x0FF0_0000_0000_001F;
        using var pair = TestData.Handshake(Psk, initMin: 1, initMax: 4, respMin: 2, respMax: 6, initCaps: initCaps, respCaps: respCaps);
        Assert.True(pair.Accepted.Succeeded);
        Assert.True(pair.Finished.Succeeded);
        Assert.NotNull(pair.Client);
        Assert.NotNull(pair.Server);
        Assert.Equal(4, pair.Accepted.Session!.Version);
        Assert.Equal(4, pair.Client!.Version);
        Assert.True(pair.Finished.ChosenVersion == 4);
        Assert.Equal(initCaps & respCaps, pair.Client.NegotiatedCapabilities);
        Assert.Equal(initCaps & respCaps, pair.Server!.NegotiatedCapabilities);
        Assert.Equal(initCaps, pair.Client.LocalCapabilities);
        Assert.Equal(respCaps, pair.Client.PeerCapabilities);
        Assert.Equal(respCaps, pair.Server.LocalCapabilities);
        Assert.Equal(initCaps, pair.Server.PeerCapabilities);
        Assert.True(pair.Client.Has(0x10));
        Assert.False(pair.Client.Has(0x20));
        Assert.True(pair.Client.PeerAnnounced(0x01));
        Assert.False(pair.Client.PeerAnnounced(0x20));
    }

    [Theory]
    [InlineData(3, 5, 1, 3, 3)]
    [InlineData(1, 2, 2, 4, 2)]
    [InlineData(2, 2, 2, 2, 2)]
    [InlineData(4, 8, 3, 5, 5)]
    public void SelectedVersion_IsMinOfBothMaxima_WhenRangesOverlap(byte iMin, byte iMax, byte rMin, byte rMax, byte expected)
    {
        using var pair = TestData.Handshake(Psk, iMin, iMax, rMin, rMax);
        Assert.True(pair.Finished.Succeeded);
        Assert.Equal(expected, pair.Client!.Version);
        Assert.Equal(expected, pair.Server!.Version);
    }

    [Fact]
    public void NoCommonVersion_ReturnsAuthenticatedRefusal_WithResponderRange()
    {
        using var pair = TestData.Handshake(Psk, 3, 4, 1, 2, 0x1234, 0x5678);
        Assert.Equal(HandshakeError.NoCommonVersion, pair.Accepted.Error);
        Assert.True(pair.Accepted.IsRefusal);
        Assert.NotNull(pair.Accepted.Response);
        Assert.Null(pair.Server);
        Assert.Equal(3, pair.Accepted.PeerMinVersion);
        Assert.Equal(4, pair.Accepted.PeerMaxVersion);
        Assert.Equal(1, pair.Accepted.LocalMinVersion);
        Assert.Equal(2, pair.Accepted.LocalMaxVersion);
        Assert.Equal(HandshakeError.NoCommonVersion, pair.Finished.Error);
        Assert.True(pair.Finished.IsRefusal);
        Assert.Null(pair.Client);
        Assert.Equal(1, pair.Finished.PeerMinVersion);
        Assert.Equal(2, pair.Finished.PeerMaxVersion);
        Assert.Equal(3, pair.Finished.LocalMinVersion);
        Assert.Equal(4, pair.Finished.LocalMaxVersion);

        Assert.Equal(HandshakeError.None, HandshakeCodec.TryParseResponse(pair.Accepted.Response!, Psk, pair.Initiator.EphemeralPublicKey, out var message));
        Assert.NotNull(message);
        Assert.Equal(0u, message!.SessionId);
        Assert.Equal(new byte[] { 1, 2 }, message.VersionsField);
        Assert.Equal(0x5678UL, message.Capabilities);
        // Refusal is still authenticated: a different PSK cannot validate it.
        var wrongPsk = (byte[])Psk.Clone();
        wrongPsk[0] ^= 1;
        Assert.Equal(HandshakeError.AuthFailed, HandshakeCodec.TryParseResponse(pair.Accepted.Response!, wrongPsk, pair.Initiator.EphemeralPublicKey, out var wrongMessage));
        Assert.Null(wrongMessage);
    }

    [Fact]
    public void TimestampSkew_IsRejectedBeyond120Seconds_OnInitiatorAndResponderSides()
    {
        foreach (var delta in new[] { 120L, -120L, 121L, -121L, 1000L })
        {
            using (var pair = TestData.Handshake(Psk, now: TestData.Now, responseDeltaSeconds: delta))
            {
                if (Math.Abs(delta) <= 120)
                {
                    Assert.True(pair.Finished.Succeeded, $"initiator should accept delta {delta}");
                    Assert.NotNull(pair.Client);
                }
                else
                {
                    Assert.True(pair.Finished.Error == HandshakeError.StaleTimestamp, $"initiator should reject delta {delta}");
                    Assert.Null(pair.Client);
                }
            }

            var initiator = new HandshakeInitiator(
                Psk, TestData.Fill(0x91, 32), TestData.Fill(0x92, 12), TestData.Now + delta, 180);
            var responder = new HandshakeResponder(Psk);
            var accepted = responder.Accept(initiator.CreateInit(), TestData.Now);
            if (Math.Abs(delta) <= 120)
            {
                Assert.True(accepted.Succeeded, $"responder should accept delta {delta}");
                accepted.Session!.Dispose();
            }
            else
            {
                Assert.True(accepted.Error == HandshakeError.StaleTimestamp, $"responder should reject delta {delta}");
                Assert.Null(accepted.Response);
                Assert.Null(accepted.Session);
            }
        }
    }

    [Fact]
    public void ResponderAntiReplay_BlocksSameEphC_For240Seconds_ThenAllowsAfterPrune()
    {
        var now = TestData.Now;
        var responder = new HandshakeResponder(Psk);
        var first = new HandshakeInitiator(Psk, TestData.Fill(0x77, 32), TestData.Fill(0x11, 12), now, 180);
        var accepted = responder.Accept(first.CreateInit(), now);
        Assert.True(accepted.Succeeded);
        accepted.Session!.Dispose();
        Assert.Equal(1, responder.ReplayCacheCount);

        var duplicate = new HandshakeInitiator(Psk, TestData.Fill(0x77, 32), TestData.Fill(0x22, 12), now + 240, 180);
        var replayed = responder.Accept(duplicate.CreateInit(), now + 240);
        Assert.Equal(HandshakeError.Replay, replayed.Error);
        Assert.Null(replayed.Response);
        Assert.Null(replayed.Session);
        Assert.Equal(1, responder.ReplayCacheCount);

        var fresh = new HandshakeInitiator(Psk, TestData.Fill(0x77, 32), TestData.Fill(0x33, 12), now + 241, 180);
        var afterLifetime = responder.Accept(fresh.CreateInit(), now + 241);
        Assert.True(afterLifetime.Succeeded);
        afterLifetime.Session!.Dispose();
        Assert.Equal(1, responder.ReplayCacheCount);
    }

    [Fact]
    public void AuthenticatedFailures_DoNotConsumeReplayEntryOrPoisonResponder()
    {
        var responder = new HandshakeResponder(Psk);
        var correct = new HandshakeInitiator(Psk, TestData.Fill(0x88, 32), TestData.Fill(0x44, 12), TestData.Now, 180);
        var wrongPsk = (byte[])Psk.Clone();
        wrongPsk[^1] ^= 0x80;
        var wrong = new HandshakeInitiator(wrongPsk, TestData.Fill(0x88, 32), TestData.Fill(0x44, 12), TestData.Now, 180);
        Assert.Equal(TestData.HexLower(correct.EphemeralPublicKey), TestData.HexLower(wrong.EphemeralPublicKey));

        var failed = responder.Accept(wrong.CreateInit(), TestData.Now);
        Assert.Equal(HandshakeError.AuthFailed, failed.Error);
        Assert.Null(failed.Response);
        Assert.Null(failed.Session);
        Assert.Equal(0, responder.ReplayCacheCount);

        var accepted = responder.Accept(correct.CreateInit(), TestData.Now);
        Assert.True(accepted.Succeeded);
        accepted.Session!.Dispose();
        Assert.Equal(1, responder.ReplayCacheCount);
    }

    [Fact]
    public void HandshakeFields_SkipUnknown_AcceptShortAndLongCaps_AndIgnoreTruncatedTails()
    {
        // Unknown TLVs before/between/after, a 3-byte caps value (zero-extended little-endian),
        // and a truncated tail that must be ignored rather than throw.
        var fields = new byte[]
        {
            0x09, 0x02, 0xDE, 0xAD,
            0x02, 0x03, 0x19, 0x00, 0x00,
            0x01, 0x02, 0x02, 0x02,
            0x0A, 0x01, 0x77,
            0x0C, 0x10, 0x01,
        };
        var (_, publicKey) = NewKeyPair();
        var init = BuildCustomInit(Psk, publicKey, TestData.Now, fields);
        var responder = new HandshakeResponder(Psk, 2, 2, ulong.MaxValue);
        var accepted = responder.Accept(init, TestData.Now);
        Assert.True(accepted.Succeeded);
        Assert.Equal(0x19UL, accepted.Session!.NegotiatedCapabilities);
        Assert.Equal(0x19UL, accepted.Session.PeerCapabilities);
        Assert.Equal(ulong.MaxValue, accepted.Session.LocalCapabilities);
        Assert.Equal(HandshakeError.None, HandshakeCodec.TryParseResponse(accepted.Response!, Psk, publicKey, out var response));
        Assert.NotNull(response);
        Assert.Equal(new byte[] { 2 }, response!.VersionsField);
        Assert.Equal(ulong.MaxValue, response.Capabilities);
        accepted.Session.Dispose();

        // A caps TLV longer than 8 bytes uses only its first 8 bytes; unknown bytes remain ignored.
        var longFields = new byte[14 + 3 + 4];
        var o = 0;
        longFields[o++] = 0x02; longFields[o++] = 12;
        BinaryPrimitives.WriteUInt64LittleEndian(longFields.AsSpan(o, 8), 0xFEDCBA9876543210UL);
        o += 8;
        longFields[o++] = 0xAA; longFields[o++] = 0xBB; longFields[o++] = 0xCC; longFields[o++] = 0xDD;
        longFields[o++] = 0x0B; longFields[o++] = 0x01; longFields[o++] = 0x55;
        longFields[o++] = 0x01; longFields[o++] = 0x02; longFields[o++] = 0x02; longFields[o++] = 0x02;
        var (_, publicKey2) = NewKeyPair();
        var responder2 = new HandshakeResponder(Psk, 2, 2, ulong.MaxValue);
        var accepted2 = responder2.Accept(BuildCustomInit(Psk, publicKey2, TestData.Now, longFields), TestData.Now);
        Assert.True(accepted2.Succeeded);
        Assert.Equal(0xFEDCBA9876543210UL, accepted2.Session!.NegotiatedCapabilities);
        accepted2.Session.Dispose();
    }

    [Fact]
    public void ReceiverAcceptsDatagramsLargerThanSenderMaximum280()
    {
        var (_, publicKey) = NewKeyPair();
        var fields = HandshakeCodec.BuildHandshakeFields(new byte[] { 2, 2 }, 0x42);
        var init = BuildCustomInit(Psk, publicKey, TestData.Now, fields, totalLength: 600);
        Assert.Equal(600, init.Length);
        var responder = new HandshakeResponder(Psk, 2, 2, 0xFF);
        var accepted = responder.Accept(init, TestData.Now);
        Assert.True(accepted.Succeeded);
        Assert.Equal(0x42UL, accepted.Session!.NegotiatedCapabilities);
        accepted.Session.Dispose();

        using var pair = TestData.Handshake(Psk, responseLength: 600);
        Assert.True(pair.Finished.Succeeded);
        Assert.Equal(600, pair.Accepted.Response!.Length);
    }

    [Fact]
    public void InvalidOrNonOfferedVersionShapes_ReturnMalformed()
    {
        var (_, serverPublic) = NewKeyPair();
        var probeInitiator = new HandshakeInitiator(Psk, TestData.Fill(0x30, 32), TestData.Fill(0x31, 12), TestData.Now, 180);
        var ephC = probeInitiator.EphemeralPublicKey.ToArray();
        var wrongVersion = BuildCustomResponse(Psk, ephC, serverPublic, TestData.Now, 7, new byte[] { 0x01, 0x09 });
        var lenTwoNormal = BuildCustomResponse(Psk, ephC, serverPublic, TestData.Now, 7, new byte[] { 0x01, 0x02, 0x02, 0x02 });
        var lenOneRefusal = BuildCustomResponse(Psk, ephC, serverPublic, TestData.Now, 0, new byte[] { 0x01, 0x01, 0x02 });
        var emptyNormal = BuildCustomResponse(Psk, ephC, serverPublic, TestData.Now, 7, Array.Empty<byte>());

        foreach (var response in new[] { wrongVersion, lenTwoNormal, lenOneRefusal, emptyNormal })
        {
            var initiator = new HandshakeInitiator(Psk, TestData.Fill(0x30, 32), TestData.Fill(0x31, 12), TestData.Now, 180);
            var finished = initiator.Finish(response, TestData.Now);
            Assert.Equal(HandshakeError.Malformed, finished.Error);
            Assert.Null(finished.Session);
            Assert.False(finished.Succeeded);
            Assert.False(finished.IsRefusal);
        }
    }

    [Fact]
    public void ZeroEphemeralPublicKeys_FailWithInvalidEphemeralKey()
    {
        var initiator = new HandshakeInitiator(Psk, TestData.Fill(0x30, 32), TestData.Fill(0x31, 12), TestData.Now, 180);
        var zeroResponse = BuildCustomResponse(Psk, initiator.EphemeralPublicKey.ToArray(), new byte[32], TestData.Now, 7, new byte[] { 0x01, 0x01, 0x02 });
        var finished = initiator.Finish(zeroResponse, TestData.Now);
        Assert.Equal(HandshakeError.InvalidEphemeralKey, finished.Error);
        Assert.Null(finished.Session);

        var zeroInit = HandshakeCodec.BuildInit(Psk, new byte[32], TestData.Fill(0x41, 12), TestData.Now, 2, 2, 0, 180);
        var responder = new HandshakeResponder(Psk);
        var accepted = responder.Accept(zeroInit, TestData.Now);
        Assert.Equal(HandshakeError.InvalidEphemeralKey, accepted.Error);
        Assert.Null(accepted.Response);
        Assert.Null(accepted.Session);
    }

    [Fact]
    public void TruncatedAndWrongTypeInputs_AreClassifiedWithoutExceptions()
    {
        Assert.Equal(HandshakeError.TooShort, HandshakeCodec.TryParseInit(ReadOnlySpan<byte>.Empty, Psk, out _));
        Assert.Equal(HandshakeError.TooShort, HandshakeCodec.TryParseInit(new byte[127], Psk, out var noMessage));
        Assert.Null(noMessage);

        var wrongType = new byte[160];
        BinaryPrimitives.WriteUInt32BigEndian(wrongType, 1);
        Assert.Equal(HandshakeError.NotHandshakeInit, HandshakeCodec.TryParseInit(wrongType, Psk, out _));
        Assert.Equal(HandshakeError.NotHandshakeInit, new HandshakeResponder(Psk).Accept(wrongType, TestData.Now).Error);

        var random = new byte[400];
        new Random(1234).NextBytes(random);
        Array.Clear(random, 0, 4); // looks like an init but fails authentication
        Assert.Equal(HandshakeError.AuthFailed, HandshakeCodec.TryParseInit(random, Psk, out _));
        Assert.Equal(HandshakeError.TooShort, HandshakeCodec.TryParseResponse(new byte[127], Psk, TestData.Fill(1, 32), out _));
        Assert.Equal(HandshakeError.AuthFailed, HandshakeCodec.TryParseResponse(random, Psk, TestData.Fill(1, 32), out _));
    }

    [Fact]
    public void TamperedDatagrams_FailAuthenticationInBothRoles()
    {
        var now = TestData.Now;
        var initiator = new HandshakeInitiator(Psk, TestData.Fill(0x30, 32), TestData.Fill(0x31, 12), now, 180);
        var initWire = initiator.CreateInit();
        var responder = new HandshakeResponder(Psk);
        using var pair = TestData.Handshake(Psk, seed: 0x50, now: now);
        var responseWire = pair.Accepted.Response!;

        foreach (var position in new[] { 4, 36, 50, initWire.Length - 1 })
        {
            var tampered = (byte[])initWire.Clone();
            tampered[position] ^= 0x01;
            var accepted = responder.Accept(tampered, now);
            Assert.Equal(HandshakeError.AuthFailed, accepted.Error);
            Assert.Null(accepted.Response);
            Assert.Null(accepted.Session);
        }

        foreach (var position in new[] { 0, 32, 46, responseWire.Length - 1 })
        {
            var tampered = (byte[])responseWire.Clone();
            tampered[position] ^= 0x01;
            var freshInitiator = new HandshakeInitiator(Psk, TestData.Fill(0x30, 32), TestData.Fill(0x31, 12), now, 180);
            var finished = freshInitiator.Finish(tampered, now);
            Assert.Equal(HandshakeError.AuthFailed, finished.Error);
            Assert.Null(finished.Session);
        }
    }

    [Fact]
    public void LocalBuildInputs_EnforceSizesAndRanges()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HandshakeInitiator(
            Psk, TestData.Fill(1, 32), TestData.Fill(2, 12), TestData.Now, 127));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HandshakeInitiator(
            Psk, TestData.Fill(1, 32), TestData.Fill(2, 12), TestData.Now, 281));
        Assert.Throws<ArgumentException>(() => new HandshakeInitiator(
            Psk, TestData.Fill(1, 32), TestData.Fill(2, 12), TestData.Now, 180, minVersion: 3, maxVersion: 2));
        Assert.Throws<ArgumentException>(() => HandshakeCodec.TryParseInit(new byte[160], new byte[31], out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => HandshakeCodec.BuildInit(
            Psk, TestData.Fill(1, 32), TestData.Fill(2, 12), TestData.Now, 2, 2, 0, 127));
        Assert.Throws<ArgumentOutOfRangeException>(() => HandshakeCodec.BuildInit(
            Psk, TestData.Fill(1, 32), TestData.Fill(2, 12), TestData.Now, 2, 2, 0, 65536));
    }

    private static byte[] BuildCustomInit(byte[] psk, byte[] ephemeralClientPublic, long timestamp, byte[] fields, int totalLength = 180)
    {
        var plaintext = new byte[totalLength - 64];
        BinaryPrimitives.WriteInt64BigEndian(plaintext.AsSpan(0, 8), timestamp);
        fields.CopyTo(plaintext.AsSpan(8));
        return HandshakeCodec.SealInitDatagram(psk, ephemeralClientPublic, TestData.Fill(0x44, 12), plaintext);
    }

    private static byte[] BuildCustomResponse(byte[] psk, byte[] ephemeralClientPublic, byte[] ephemeralServerPublic, long timestamp, uint sessionId, byte[] fields, int totalLength = 160)
    {
        var plaintext = new byte[totalLength - 60];
        BinaryPrimitives.WriteInt64BigEndian(plaintext.AsSpan(0, 8), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(8, 4), sessionId);
        fields.CopyTo(plaintext.AsSpan(12));
        return HandshakeCodec.SealResponseDatagram(
            psk, ephemeralClientPublic, ephemeralServerPublic, TestData.Fill(0x55, 12), plaintext);
    }
}
