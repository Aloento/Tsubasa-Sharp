using System.Buffers.Binary;
using Xunit;

namespace TsubasaSharp.Transport.Tests;

public sealed class FieldReportTests
{
    [Fact]
    public void Report_UsesUpstreamLayout_AndFlagsWantSurvivesFieldsTrailer()
    {
        byte[] value = FieldCodec.BuildReport(0, 0x0102030405060708, 0x1112131415161718, 0x2122232425262728, 0x3132333435363738, 0x41424344);
        Assert.Equal(37, value.Length);
        Assert.Equal(0, value[0]);
        Assert.Equal(0x0102030405060708UL, BinaryPrimitives.ReadUInt64BigEndian(value.AsSpan(1)));
        Assert.Equal(0x1112131415161718UL, BinaryPrimitives.ReadUInt64BigEndian(value.AsSpan(9)));
        Assert.Equal(0x2122232425262728UL, BinaryPrimitives.ReadUInt64BigEndian(value.AsSpan(17)));
        Assert.Equal(0x3132333435363738UL, BinaryPrimitives.ReadUInt64BigEndian(value.AsSpan(25)));
        Assert.Equal(0x41424344u, BinaryPrimitives.ReadUInt32BigEndian(value.AsSpan(33)));

        var fields = new List<byte>();
        FieldCodec.Append(fields, FieldTags.Report, value);
        byte[] plaintext = FrameCodec.JoinFields(FrameCodec.BuildNone(), fields.ToArray(), wantsReport: true);
        Assert.Equal((byte)(FrameTypes.FlagFields | FrameTypes.FlagWant), plaintext[0]);
        Assert.True(FrameCodec.TrySplitPlaintext(plaintext, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> trailer));
        bool wantsReport = (plaintext[0] & FrameTypes.FlagWant) != 0;
        Assert.True(wantsReport);
        Assert.True(FrameCodec.TryParse(body, wantsReport, shortAllowed: true, dataAnchor: 0, fecAnchor: 0, out ParsedFrame? frame));
        Assert.NotNull(frame);
        Assert.Equal(FrameKind.None, frame!.Kind);
        Assert.True(frame.WantsReport);
        var items = new List<FieldItem>();
        Assert.True(FieldCodec.TryReadAll(trailer, items));
        FieldItem report = Assert.Single(items);
        Assert.Equal(FieldTags.Report, report.Tag);
        Assert.Equal(value, report.Value);
        Assert.Equal(0, FrameCodec.JoinFields(FrameCodec.BuildNone(), fields.ToArray(), wantsReport: false)[0] & FrameTypes.FlagWant);
    }

    [Fact]
    public void FlagWant_OnADataFrame_IsReportedWithoutChangingItsTypeOrPayload()
    {
        byte[] payload = { 0x45, 0x00, 0x00, 0x1C, 1, 2, 3, 4 };
        byte[] data = FrameCodec.BuildData(42, payload, shortForm: true);
        byte[] plaintext = FrameCodec.JoinFields(data, new byte[] { FieldTags.Report, 0 }, wantsReport: true);
        Assert.True(FrameCodec.TrySplitPlaintext(plaintext, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> trailer));
        bool wantsReport = (plaintext[0] & FrameTypes.FlagWant) != 0;
        Assert.True(wantsReport);
        Assert.True(FrameCodec.TryParse(body, wantsReport, shortAllowed: true, dataAnchor: 42, fecAnchor: 0, out ParsedFrame? frame));
        Assert.Equal(FrameKind.Data, frame!.Kind);
        Assert.Equal(42u, frame.Seq);
        Assert.Equal(payload, frame.Data);
        Assert.True(frame.WantsReport);
        Assert.Equal(new byte[] { FieldTags.Report, 0 }, trailer.ToArray());
    }
}
