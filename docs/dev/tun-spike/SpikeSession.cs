using System.Net;
using VpnHood.Net.TcpStack;
using VpnHood.Net.Toolkit.Net;

namespace TunStackSpike;

/// <summary>One stack, one listener and the in-process peer for one scenario.</summary>
internal sealed class SpikeSession : IAsyncDisposable
{
    public LocalTcpStack Stack { get; }
    public LocalTcpListener Listener { get; }
    public MemoryTcpPeer Peer { get; }
    public IPAddress ServerAddress { get; }
    public int ServerPort { get; }

    private SpikeSession(
        LocalTcpStack stack, LocalTcpListener listener, MemoryTcpPeer peer,
        IPAddress serverAddress, int serverPort)
    {
        Stack = stack;
        Listener = listener;
        Peer = peer;
        ServerAddress = serverAddress;
        ServerPort = serverPort;
    }

    public static LocalTcpStackOptions DefaultOptions(int maxConnections = 64) => new() {
        MaxConnections = maxConnections,
        AcceptQueueCapacity = 64,
        IdleTimeout = TimeSpan.FromSeconds(30),
        IdleCheckInterval = TimeSpan.FromSeconds(1)
    };

    public static SpikeSession Create(
        IPAddress clientAddress, IPAddress serverAddress, int serverPort = 8080,
        int clientPort = 49152, LocalTcpStackOptions? options = null)
    {
        var stack = new LocalTcpStack(options ?? DefaultOptions());
        var peer = new MemoryTcpPeer(stack, clientAddress, serverAddress, clientPort, serverPort);
        var listener = stack.Listen(new IpEndPointValue(serverAddress, serverPort));
        return new SpikeSession(stack, listener, peer, serverAddress, serverPort);
    }

    public async Task<LocalTcpClient> ConnectAsync(uint clientIsn, ushort mss)
    {
        var acceptTask = Listener.AcceptAsync(CancellationToken.None).AsTask();
        Peer.SendSyn(clientIsn, Program.MssOption(mss));

        var synAck = await Peer.ReceiveAsync(Program.WaitTimeout);
        Program.Expect(synAck.Syn && synAck.Ack && !synAck.Reset && !synAck.Fin,
            "the first stack answer must be a SYN-ACK");
        Program.Expect(synAck.SourceAddress.Equals(ServerAddress) && synAck.SourcePort == ServerPort,
            "the SYN-ACK comes from the listened endpoint");
        Program.Expect(synAck.DestinationPort == Peer.ClientPort,
            "the SYN-ACK goes to the peer's source port");
        Program.Expect(synAck.AcknowledgmentNumber == checked(clientIsn + 1),
            "the SYN-ACK acknowledges the client's ISN");
        Program.Expect(synAck.IpChecksumValid && synAck.TcpChecksumValid,
            "the SYN-ACK has valid IP and TCP checksums");

        Peer.ServerNext = checked(synAck.SequenceNumber + 1);
        Peer.SendAck();
        return await acceptTask.WaitAsync(Program.WaitTimeout);
    }

    public async ValueTask DisposeAsync()
    {
        Listener.Dispose();
        Stack.Dispose();
        Peer.Dispose();
        await Task.CompletedTask;
    }
}
