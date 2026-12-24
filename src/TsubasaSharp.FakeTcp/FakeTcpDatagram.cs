namespace TsubasaSharp.FakeTcp;

/// <summary>A datagram received by <see cref="FakeTcpListener"/> and the peer that sent it.</summary>
public sealed class FakeTcpDatagram
{
    public FakeTcpDatagram(Ipv4EndPoint remoteEndPoint, byte[] payload)
    {
        RemoteEndPoint = remoteEndPoint;
        Payload = payload;
    }

    public Ipv4EndPoint RemoteEndPoint { get; }
    public byte[] Payload { get; }
    public int Length => Payload.Length;
}

