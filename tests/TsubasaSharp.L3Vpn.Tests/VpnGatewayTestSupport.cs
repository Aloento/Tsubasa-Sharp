using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.Vpn;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

internal static class VpnTestKit
{
    public static readonly IPAddress AliceV4 = IPAddress.Parse("10.9.0.2");
    public static readonly IPAddress BobV4 = IPAddress.Parse("10.9.0.3");
    public static readonly IPAddress CarolV4 = IPAddress.Parse("10.9.0.4");
    public static readonly IPAddress AliceV6 = IPAddress.Parse("fd00::2");
    public static readonly IPAddress BobV6 = IPAddress.Parse("fd00::3");
    public static readonly IPAddress GatewayDest = IPAddress.Parse("198.51.100.7");
    public static readonly IPAddress GatewayDest6 = IPAddress.Parse("2001:db8::7");

    /// <summary>A distinct 32-byte key per index; never reused by two clients in a directory.</summary>
    public static byte[] Key(int index)
    {
        var key = new byte[VpnPeer.PskSize];
        key[0] = (byte)(index >> 8);
        key[1] = (byte)index;
        key[2] = 0xA5;
        for (int i = 3; i < key.Length; i++) key[i] = (byte)(index + i);
        return key;
    }

    public static L3VpnCidr Prefix(string text)
    {
        Assert.True(L3VpnCidr.TryParse(text, out L3VpnCidr? parsed), $"bad test prefix {text}");
        return parsed!;
    }

    public static VpnPeer Peer(string name, int keyIndex, params string[] prefixes) =>
        new(name, Key(keyIndex), prefixes.Length == 0 ? null : [.. Array.ConvertAll(prefixes, Prefix)]);

    public static VpnPeer StreamsOnly(string name, int keyIndex) => new(name, Key(keyIndex), null, streamsOnly: true);

    /// <summary>Builds a gateway from peers plus an optional shared credential (identified by key index).</summary>
    public static VpnGatewayCore CreateCore(
        VpnGatewayPolicy policy,
        IEnumerable<VpnPeer>? peers = null,
        int? sharedKey = null,
        IVpnGatewayForwarder? forwarder = null,
        TimeProvider? time = null,
        bool streamsEnabled = true)
    {
        ReadOnlySpan<byte> shared = sharedKey is null ? default : Key(sharedKey.Value);
        VpnPeerDirectory directory = VpnPeerDirectory.Create(peers, shared, streamsEnabled);
        return new VpnGatewayCore(policy, directory, forwarder, time);
    }

    public static VpnPeer Credential(VpnGatewayCore core, int keyIndex)
    {
        Assert.True(core.Directory.TryAuthenticate(Key(keyIndex), out VpnPeer? credential));
        return credential!;
    }

    public static byte[] Reply(IPAddress destination, string text = "reply") =>
        destination.AddressFamily == AddressFamily.InterNetwork
            ? L3VpnTestPackets.Udp(GatewayDest, 53, destination, 40000, Encoding.UTF8.GetBytes(text))
            : L3VpnTestPackets.Udp(GatewayDest6, 53, destination, 40000, Encoding.UTF8.GetBytes(text));
}

internal sealed class RecordingSink : IVpnGatewaySessionSink
{
    private readonly object _gate = new();
    private readonly List<byte[]> _packets = [];
    private readonly List<VpnSessionCloseReason> _closes = [];

    public Exception? SendFailure { get; set; }
    public Exception? CloseFailure { get; set; }

    public IReadOnlyList<byte[]> Packets
    {
        get
        {
            lock (_gate) return [.. _packets];
        }
    }

    public IReadOnlyList<VpnSessionCloseReason> Closes
    {
        get
        {
            lock (_gate) return [.. _closes];
        }
    }

    public ValueTask SendInnerPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        if (SendFailure is not null) throw SendFailure;
        lock (_gate) _packets.Add(packet.ToArray());
        return ValueTask.CompletedTask;
    }

    public ValueTask CloseAsync(VpnSessionCloseReason reason, CancellationToken cancellationToken)
    {
        lock (_gate) _closes.Add(reason);
        if (CloseFailure is not null) throw CloseFailure;
        return ValueTask.CompletedTask;
    }
}

internal sealed class RecordingForwarder : IVpnGatewayForwarder
{
    private readonly object _gate = new();
    private readonly List<byte[]> _packets = [];

    public Exception? Failure { get; set; }

    public IReadOnlyList<byte[]> Packets
    {
        get
        {
            lock (_gate) return [.. _packets];
        }
    }

    public ValueTask ForwardAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken)
    {
        if (Failure is not null) throw Failure;
        lock (_gate) _packets.Add(packet.ToArray());
        return ValueTask.CompletedTask;
    }
}

internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private long _ticks;

    public override DateTimeOffset GetUtcNow() => _now;
    public override long GetTimestamp() => _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public void Advance(TimeSpan duration)
    {
        _now += duration;
        _ticks += duration.Ticks;
    }
}

internal sealed class TempPeersFolder : IDisposable
{
    private readonly string _root;

    public TempPeersFolder()
    {
        _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tsubasa-vpn-peers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public string PathOf(string name) => System.IO.Path.Combine(_root, name);

    public string Write(string name, string text)
    {
        string path = PathOf(name);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    public string WriteBytes(string name, byte[] bytes)
    {
        string path = PathOf(name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
