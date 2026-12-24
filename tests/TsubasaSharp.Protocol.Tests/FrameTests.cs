using System.Buffers.Binary;

namespace TsubasaSharp.Protocol.Tests;

public sealed class FrameTests
{
    [Fact]
    public void Data_RoundTrips_WithZeroPadding_AndWireLayout()
    {
        var payload = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01 };
        var frame = TunnelFrameCodec.BuildData(payload, 0x11223344u, padTo: 32);
        Assert.Equal(32, frame.Length);
        Assert.Equal((byte)TunnelFrameType.Data, frame[0]);
        Assert.Equal((ushort)payload.Length, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(1, 2)));
        Assert.Equal(0x11223344u, BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(3, 4)));
        Assert.Equal(payload, frame.AsSpan(7, payload.Length).ToArray());
        Assert.All(frame.AsSpan(7 + payload.Length).ToArray(), b => Assert.Equal(0, b));

        var parsed = TunnelFrameCodec.ParsePlaintext(frame);
        Assert.True(parsed.Success);
        Assert.Equal(FrameParseError.None, parsed.Error);
        Assert.NotNull(parsed.Split);
        Assert.NotNull(parsed.Frame);
        Assert.False(parsed.Split!.HasFields);
        Assert.False(parsed.Split.WantsReport);
        Assert.Equal(frame, parsed.Split.FrameBytes); // no flags, padding is preserved
        Assert.Empty(parsed.Split.FieldsBytes);
        Assert.Equal((byte)TunnelFrameType.Data, parsed.Frame!.Type);
        Assert.True(parsed.Frame.IsKnownType);
        Assert.Equal(0x11223344u, parsed.Frame.Seq);
        Assert.Equal(payload, parsed.Frame.Data);
        Assert.Empty(parsed.Frame.Body);

        // A frame that already meets the minimum is not truncated by a smaller padTo.
        var noPad = TunnelFrameCodec.BuildData(ReadOnlySpan<byte>.Empty, 7u, padTo: 2);
        Assert.Equal(7, noPad.Length);
        var emptyParse = TunnelFrameCodec.ParsePlaintext(noPad);
        Assert.True(emptyParse.Success);
        Assert.Empty(emptyParse.Frame!.Data);
        Assert.Equal(7u, emptyParse.Frame.Seq);
    }

    [Fact]
    public void Frag_RoundTrips_AllHeaderFieldsAndZeroPadding()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5 };
        var frame = TunnelFrameCodec.BuildFrag(0xBEEF, 0xCAFEBABEu, offset: 12, total: 100, payload, padTo: 40);
        Assert.Equal(40, frame.Length);
        Assert.Equal((byte)TunnelFrameType.Frag, frame[0]);
        Assert.Equal((ushort)0xBEEF, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(1, 2)));
        Assert.Equal(0xCAFEBABEu, BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(3, 4)));
        Assert.Equal((ushort)12, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(7, 2)));
        Assert.Equal((ushort)100, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(9, 2)));
        Assert.Equal((ushort)5, BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(11, 2)));
        Assert.Equal(payload, frame.AsSpan(13, 5).ToArray());

        var parsed = TunnelFrameCodec.ParsePlaintext(frame);
        Assert.True(parsed.Success);
        var f = parsed.Frame!;
        Assert.Equal((byte)TunnelFrameType.Frag, f.Type);
        Assert.Equal((ushort)0xBEEF, f.MessageId);
        Assert.Equal(0xCAFEBABEu, f.Seq);
        Assert.Equal((ushort)12, f.Offset);
        Assert.Equal((ushort)100, f.Total);
        Assert.Equal(payload, f.Data);

        Assert.Throws<ArgumentException>(() => TunnelFrameCodec.BuildFrag(1, 1, 95, 100, new byte[6]));
        Assert.Throws<ArgumentException>(() => TunnelFrameCodec.BuildFrag(1, 1, 0, 100, new byte[ushort.MaxValue + 1]));
    }

    [Fact]
    public void Fields_EncodeDecode_SplitAndSurviveUnknownTags()
    {
        var original = new[]
        {
            new TunnelField(0x01, new byte[] { 0xAA, 0xBB }),
            new TunnelField(0x81, Array.Empty<byte>()),
            new TunnelField(0x7F, new byte[] { 0x10, 0x20, 0x30, 0x40 }),
        };
        var encoded = FieldCodec.EncodeFields(original);
        Assert.Equal(new byte[] { 0x01, 0x02, 0xAA, 0xBB, 0x81, 0x00, 0x7F, 0x04, 0x10, 0x20, 0x30, 0x40 }, encoded);
        var decoded = FieldCodec.DecodeFields(encoded);
        Assert.True(decoded.Complete);
        Assert.Equal(encoded.Length, decoded.BytesConsumed);
        Assert.Equal(3, decoded.Fields.Count);
        Assert.Equal((byte)0x01, decoded.Fields[0].Tag);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, decoded.Fields[0].Value);
        Assert.Equal((byte)0x81, decoded.Fields[1].Tag);
        Assert.Empty(decoded.Fields[1].Value);
        Assert.Equal((byte)0x7F, decoded.Fields[2].Tag);
        Assert.Equal(new byte[] { 0x10, 0x20, 0x30, 0x40 }, decoded.Fields[2].Value);
        Assert.Equal(new byte[] { 0x7F, 0x04, 0x10, 0x20, 0x30, 0x40 }, FieldCodec.EncodeField(0x7F, new byte[] { 0x10, 0x20, 0x30, 0x40 }));

        // Fields are safe with unknown tags and ignored by DATA parsing.
        var dataFrame = TunnelFrameCodec.BuildData("payload"u8, 99u, padTo: 24, fields: encoded, wantReport: true);
        Assert.Equal(0xC1, dataFrame[0]);
        var parsed = TunnelFrameCodec.ParsePlaintext(dataFrame);
        Assert.True(parsed.Success);
        Assert.NotNull(parsed.Split);
        Assert.True(parsed.Split!.HasFields);
        Assert.True(parsed.Split.WantsReport);
        Assert.True(parsed.Frame!.WantsReport);
        Assert.Equal(encoded, parsed.Split.FieldsBytes);
        Assert.Equal(0x01, parsed.Split.FrameBytes[0]);
        Assert.Equal("payload"u8.ToArray(), parsed.Frame.Data);
        Assert.Equal((byte)TunnelFrameType.Data, parsed.Split.Type);
        Assert.Equal(99u, parsed.Frame.Seq);

        // Low-level decoder stops at a truncated TLV and preserves complete earlier fields.
        var partial = encoded.Concat(new byte[] { 0x55, 0x05, 0xAA }).ToArray();
        var partialDecoded = FieldCodec.DecodeFields(partial);
        Assert.False(partialDecoded.Complete);
        Assert.Equal(3, partialDecoded.Fields.Count);
        Assert.Equal(encoded.Length, partialDecoded.BytesConsumed);
        var cut = FieldCodec.DecodeFields(new byte[] { 0x01, 0x05 });
        Assert.False(cut.Complete);
        Assert.Empty(cut.Fields);
        Assert.Equal(0, cut.BytesConsumed);
    }

    [Fact]
    public void UnknownFrameType_IsReportedButStillAllowsFields()
    {
        var fields = FieldCodec.EncodeFields(new[] { new TunnelField(7, new byte[] { 1, 2, 3 }) });
        var plaintext = TunnelFrameCodec.JoinFields(new byte[] { 0x21, 0xDE, 0xAD, 0xBE, 0xEF }, fields, wantReport: true);
        Assert.Equal(0xE1, plaintext[0]);
        Assert.Equal(fields, plaintext.AsSpan(plaintext.Length - 2 - fields.Length, fields.Length).ToArray());

        var parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
        Assert.True(parsed.Success);
        Assert.NotNull(parsed.Split);
        Assert.True(parsed.Split!.HasFields);
        Assert.True(parsed.Split.WantsReport);
        Assert.Equal(fields, parsed.Split.FieldsBytes);
        Assert.Equal((byte)0x21, parsed.Split.Type);
        Assert.NotNull(parsed.Frame);
        Assert.False(parsed.Frame!.IsKnownType);
        Assert.Equal((byte)0x21, parsed.Frame.Type);
        Assert.True(parsed.Frame.WantsReport);
        Assert.Equal(new byte[] { 0x21, 0xDE, 0xAD, 0xBE, 0xEF }, parsed.Frame.Body);
        Assert.Empty(parsed.Frame.Data);
    }

    [Fact]
    public void NoneAndKeepalive_RoundTrip_IncludingKeepMovedSessionId()
    {
        var none = TunnelFrameCodec.BuildNone(padTo: 16);
        var parsedNone = TunnelFrameCodec.ParsePlaintext(none);
        Assert.True(parsedNone.Success);
        Assert.Equal((byte)TunnelFrameType.None, parsedNone.Frame!.Type);
        Assert.True(parsedNone.Frame.IsKnownType);
        Assert.Equal(16, parsedNone.Split!.FrameBytes.Length);

        var keep = TunnelFrameCodec.BuildKeepalive(padTo: 10);
        var parsedKeep = TunnelFrameCodec.ParsePlaintext(keep);
        Assert.True(parsedKeep.Success);
        Assert.Equal((byte)TunnelFrameType.Keepalive, parsedKeep.Frame!.Type);
        Assert.False(parsedKeep.Frame.IsKeepMoved);
        Assert.Equal(0u, parsedKeep.Frame.KeepaliveSessionId);

        var moved = TunnelFrameCodec.BuildKeepMoved(0xA1B2C3D4u);
        Assert.Equal(new byte[] { 0x03, 0x01, 0xA1, 0xB2, 0xC3, 0xD4 }, moved);
        var parsedMoved = TunnelFrameCodec.ParsePlaintext(moved);
        Assert.True(parsedMoved.Success);
        Assert.True(parsedMoved.Frame!.IsKeepMoved);
        Assert.Equal(0xA1B2C3D4u, parsedMoved.Frame.KeepaliveSessionId);

        // Short keepalive padding must not be misread as moved, and padding after moved fields is tolerated.
        Assert.False(TunnelFrameCodec.ParsePlaintext(new byte[] { 0x03, 0x01 }).Frame!.IsKeepMoved);
        var movedPadded = TunnelFrameCodec.BuildKeepMoved(9u).Concat(new byte[] { 0, 0 }).ToArray();
        var parsedPadded = TunnelFrameCodec.ParsePlaintext(movedPadded);
        Assert.True(parsedPadded.Success);
        Assert.True(parsedPadded.Frame!.IsKeepMoved);
        Assert.Equal(9u, parsedPadded.Frame.KeepaliveSessionId);
    }

    [Fact]
    public void MalformedPlaintextsAndFrames_ReturnErrorsInsteadOfThrowing()
    {
        Assert.Equal(FrameParseError.Empty, TunnelFrameCodec.ParsePlaintext(ReadOnlySpan<byte>.Empty).Error);
        Assert.Equal(FrameParseError.FieldsOutOfBounds, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x80 }).Error);
        Assert.Equal(FrameParseError.FieldsOutOfBounds, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x81, 0x00 }).Error);
        // Field length trailer larger than the bytes available before it.
        Assert.Equal(FrameParseError.FieldsOutOfBounds, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x81, 0x01, 0x02, 0x03, 0x00, 0x04 }).Error);
        Assert.Equal(FrameParseError.FieldsOutOfBounds, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x81, 0x00, 0x05, 0x01, 0x00 }).Error);

        // An empty field list still leaves the first byte as a NONE frame, so splitting succeeds.
        var noFields = TunnelFrameCodec.ParsePlaintext(new byte[] { 0x80, 0x00, 0x00 });
        Assert.True(noFields.Success);
        Assert.True(noFields.Split!.HasFields);
        Assert.Empty(noFields.Split.FieldsBytes);
        Assert.Equal(new byte[] { 0x00 }, noFields.Split.FrameBytes);
        Assert.Equal(FrameParseError.TooShort, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x01, 0x00 }).Error);
        Assert.Equal(FrameParseError.TooShort, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x01, 0x00, 0x05, 0x01, 0x02, 0x03 }).Error);
        Assert.Equal(FrameParseError.Bounds, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x01, 0x00, 0x05, 0x01, 0x02, 0x03, 0x04 }).Error);
        Assert.Equal(FrameParseError.TooShort, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x02, 0x00 }).Error);
        var badFrag = new byte[] { 0x02, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x04, 0x00, 0x05, 1, 2, 3, 4, 5 };
        Assert.Equal(FrameParseError.Bounds, TunnelFrameCodec.ParsePlaintext(badFrag).Error);
        Assert.Empty(FieldCodec.DecodeFields(Array.Empty<byte>()).Fields);
        Assert.True(FieldCodec.DecodeFields(Array.Empty<byte>()).Complete);
        Assert.Throws<ArgumentException>(() => TunnelFrameCodec.BuildData(new byte[ushort.MaxValue + 1], 1u));
    }
}
