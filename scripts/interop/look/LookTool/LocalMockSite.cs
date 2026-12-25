using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Look.Tool;

/// <summary>Deterministic filler source so the mock server reply bytes are reproducible in evidence.</summary>
internal sealed class PatternRandom : ILookRandom
{
    private readonly byte _seed;
    private long _counter;

    public PatternRandom(byte seed = 0x42) => _seed = seed;

    public void Fill(Span<byte> destination)
    {
        for (int i = 0; i < destination.Length; i++)
            destination[i] = unchecked((byte)(_seed + (_counter++ % 197)));
    }

    public int NextInt(int maxExclusive) => 0;
}

/// <summary>
/// Local loopback UDP mock site for LookTool mock-e2e. It accepts exactly two
/// client Initial datagrams, accounts 2500 received payload bytes, and replies
/// with the synthetic six-datagram 6158-byte shape built by TsubasaSharp.Look.
/// This is not a public site and not a relay integration.
/// </summary>
internal sealed class LocalMockSite : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _run;

    public LocalMockSite()
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        _run = Task.Run(() => RunAsync(_cts.Token));
    }

    public int Port { get; }
    public List<byte[]> ClientDatagrams { get; } = [];
    public List<byte[]> ServerDatagrams { get; } = [];
    public int ClientBytes { get; private set; }
    public int ServerBytes { get; private set; }
    public long RemainingBudget { get; private set; }
    public Task Completion => _run;

    public static LookFirstFlightShape PlannedShape() => new([
        new LookDatagramShape(40, [LookPacketShape.Of(QuicPacketClass.Initial, 40, acknowledges: true)]),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Initial, 1250, false, new CryptoRange(0, 0))]),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.Handshake, 1250)]),
        new LookDatagramShape(1250, [LookPacketShape.Of(QuicPacketClass.ShortHeader, 1250)]),
        new LookDatagramShape(1118, [LookPacketShape.Of(QuicPacketClass.Handshake, 1118)]),
    ]);

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var buffer = new byte[65535];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            while (ClientDatagrams.Count < 2)
            {
                SocketReceiveFromResult result = await _socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, remote, ct).ConfigureAwait(false);
                remote = result.RemoteEndPoint;
                ClientDatagrams.Add(buffer.AsSpan(0, result.ReceivedBytes).ToArray());
            }
            ClientBytes = ClientDatagrams[0].Length + ClientDatagrams[1].Length;
            byte[][] reply = BuildReply(ClientDatagrams[0]);
            foreach (byte[] datagram in reply)
            {
                await _socket.SendToAsync(datagram.AsMemory(), SocketFlags.None, remote, ct).ConfigureAwait(false);
                ServerDatagrams.Add(datagram);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException) when (ct.IsCancellationRequested)
        {
        }
    }

    private byte[][] BuildReply(byte[] clientFirst)
    {
        int p = 5;
        int dcidLength = clientFirst[p++];
        byte[] clientDcid = clientFirst.AsSpan(p, dcidLength).ToArray();
        p += dcidLength;
        int scidLength = clientFirst[p++];
        byte[] clientScid = clientFirst.AsSpan(p, scidLength).ToArray();

        byte[] serverScid = [0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8];
        byte[] hello = ToolTls.ServerHello(0x1301, 0x11ec, 1120);
        var material = new LookServerHandshakeMaterial
        {
            ServerHello = hello,
            ReplyBody = Enumerable.Range(0, 64).Select(i => unchecked((byte)(0xc0 + (i % 29)))).ToArray(),
            ClientDestinationConnectionId = clientDcid,
            ClientSourceConnectionId = clientScid,
            ServerSourceConnectionId = serverScid,
            HandshakeProtectionKey = [0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f],
            AcknowledgedPacketNumber = 1,
        };
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(ClientBytes);
        LookServerFlightResult result = new LookServerFlightBuilder(new PatternRandom()).Build(PlannedShape(), material, ledger);
        if (!result.IsComplete)
            throw new InvalidOperationException("mock reply was truncated by its own amplification ledger");
        RemainingBudget = ledger.RemainingBudget;
        ServerBytes = result.SentBytes;
        return result.Datagrams.Select(d => d.ToArray()).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            await _run.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            _socket.Dispose();
            _cts.Dispose();
        }
    }
}
