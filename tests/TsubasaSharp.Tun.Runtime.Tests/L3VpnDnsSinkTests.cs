using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.Dns;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class L3VpnDnsSinkTests
{
    private static byte[] Query(ushort id, string name, DnsOpCode opCode = DnsOpCode.Query)
    {
        var bytes = new List<byte>();
        bytes.Add((byte)(id >> 8));
        bytes.Add((byte)id);
        bytes.Add((byte)(((byte)opCode << 3) | 0x01));
        bytes.Add(0x00);
        bytes.Add(0);
        bytes.Add(1);
        bytes.AddRange(new byte[6]);
        foreach (string label in name.Split('.'))
        {
            bytes.Add((byte)label.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(label));
        }
        bytes.Add(0);
        bytes.Add(0);
        bytes.Add(1);
        bytes.Add(0);
        bytes.Add(1);
        return bytes.ToArray();
    }

    private static int FindQuestionEnd(byte[] message)
    {
        int index = 12;
        while (message[index] != 0) index += 1 + message[index];
        return index + 5;
    }

    [Fact]
    public async Task QueryAsync_ForwardsToConfiguredUpstream_AndAcceptsMatchingResponse()
    {
        using var upstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int upstreamPort = ((IPEndPoint)upstream.Client.LocalEndPoint!).Port;
        byte[] query = Query(0x1234, "example.com");
        byte[]? receivedByUpstream = null;
        Task responder = Task.Run(async () =>
        {
            UdpReceiveResult result = await upstream.ReceiveAsync();
            receivedByUpstream = result.Buffer;
            byte[] response = (byte[])result.Buffer.Clone();
            response[2] = 0x81;
            response[3] = 0x80;
            Array.Resize(ref response, FindQuestionEnd(result.Buffer));
            await upstream.SendAsync(response, result.RemoteEndPoint);
        });
        await using var sink = new L3VpnDnsSink(new L3VpnDnsSinkOptions
        {
            UpstreamServers = [IPAddress.Loopback],
            UpstreamPort = upstreamPort,
            Timeout = TimeSpan.FromSeconds(3),
        });

        byte[]? response = await sink.QueryAsync(query);
        await responder;

        Assert.NotNull(response);
        Assert.Equal(query, receivedByUpstream);
        Assert.True(DnsCodec.TryParse(response, out DnsMessage? parsed, out _));
        Assert.True(parsed!.IsResponse);
        Assert.Equal(0x1234, parsed.Id);
        Assert.Equal(DnsRCode.NoError, parsed.RCode);
        Assert.Single(parsed.Questions);
        Assert.Equal("example.com.", parsed.Questions[0].Name);
        L3VpnDnsSinkSnapshot snapshot = sink.GetSnapshot();
        Assert.Equal(1, snapshot.Queries);
        Assert.Equal(1, snapshot.UpstreamResponses);
        Assert.Equal(0, snapshot.ServerFailures);
    }

    [Fact]
    public async Task QueryAsync_MismatchedUpstreamResponse_EventuallyReturnsServerFailure()
    {
        using var upstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int upstreamPort = ((IPEndPoint)upstream.Client.LocalEndPoint!).Port;
        using var stop = new CancellationTokenSource();
        Task responder = Task.Run(async () =>
        {
            try
            {
                UdpReceiveResult result = await upstream.ReceiveAsync(stop.Token);
                byte[] response = (byte[])result.Buffer.Clone();
                response[0] ^= 0xFF; // mismatched transaction id must be ignored
                response[2] = 0x81;
                response[3] = 0x80;
                Array.Resize(ref response, FindQuestionEnd(result.Buffer));
                await upstream.SendAsync(response, result.RemoteEndPoint);
            }
            catch (OperationCanceledException) { }
        });
        await using var sink = new L3VpnDnsSink(new L3VpnDnsSinkOptions
        {
            UpstreamServers = [IPAddress.Loopback],
            UpstreamPort = upstreamPort,
            Timeout = TimeSpan.FromMilliseconds(300),
        });

        byte[]? response = await sink.QueryAsync(Query(0x4321, "example.com"));
        stop.Cancel();
        await responder;

        Assert.NotNull(response);
        Assert.True(DnsCodec.TryParse(response, out DnsMessage? parsed, out _));
        Assert.True(parsed!.IsResponse);
        Assert.Equal(0x4321, parsed.Id);
        Assert.Equal(DnsRCode.ServerFailure, parsed.RCode);
        L3VpnDnsSinkSnapshot snapshot = sink.GetSnapshot();
        Assert.Equal(1, snapshot.ServerFailures);
        Assert.Equal(0, snapshot.UpstreamResponses);
    }

    [Fact]
    public async Task QueryAsync_RejectsMalformedAndResponseInputs()
    {
        await using var sink = new L3VpnDnsSink(new L3VpnDnsSinkOptions
        {
            UpstreamServers = [IPAddress.Loopback],
            UpstreamPort = 5353,
            Timeout = TimeSpan.FromMilliseconds(200),
        });

        Assert.Null(await sink.QueryAsync(new byte[] { 1, 2, 3 }));
        byte[] response = Query(7, "example.com");
        response[2] |= 0x80;
        Assert.Null(await sink.QueryAsync(response));
        Assert.Equal(2, sink.GetSnapshot().MalformedQueries);
        Assert.Equal(0, sink.GetSnapshot().UpstreamResponses);
    }

    [Fact]
    public async Task QueryAsync_MultipleQuestions_ReturnsFormatError_AndNonQueryOpcodeReturnsNotImplemented()
    {
        await using var sink = new L3VpnDnsSink(new L3VpnDnsSinkOptions
        {
            UpstreamServers = [IPAddress.Loopback],
            UpstreamPort = 5353,
            Timeout = TimeSpan.FromMilliseconds(200),
        });

        byte[] single = Query(0x1111, "example.com");
        byte[] secondQuestion = Query(0, "example.net").AsSpan(12).ToArray();
        byte[] twoQuestions = new byte[single.Length + secondQuestion.Length];
        single.CopyTo(twoQuestions, 0);
        secondQuestion.CopyTo(twoQuestions, single.Length);
        BinaryPrimitives.WriteUInt16BigEndian(twoQuestions.AsSpan(4), 2);
        byte[]? formatError = await sink.QueryAsync(twoQuestions);
        Assert.NotNull(formatError);
        Assert.True(DnsCodec.TryParse(formatError, out DnsMessage? parsedFormatError, out _));
        Assert.Equal(DnsRCode.FormatError, parsedFormatError!.RCode);
        Assert.Equal(0x1111, parsedFormatError.Id);

        byte[] status = Query(0x2222, "example.com", DnsOpCode.Status);
        byte[]? notImplemented = await sink.QueryAsync(status);
        Assert.NotNull(notImplemented);
        Assert.True(DnsCodec.TryParse(notImplemented, out DnsMessage? parsedNotImplemented, out _));
        Assert.Equal(DnsRCode.NotImplemented, parsedNotImplemented!.RCode);
        Assert.Equal(0x2222, parsedNotImplemented.Id);
        Assert.Equal(1, sink.GetSnapshot().MalformedQueries);
    }
}
