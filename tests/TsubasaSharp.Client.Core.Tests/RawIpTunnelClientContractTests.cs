using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Client.Core.Tunneling;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class RawIpTunnelClientContractTests
{
    private static RawIpTunnelClientOptions ValidOptions() => new()
    {
        Psk = new byte[32],
        Servers = new[] { new IPEndPoint(IPAddress.Parse("192.0.2.10"), 443) },
        InnerAddresses = new[] { TunnelCidr.Parse("10.9.0.2/32"), TunnelCidr.Parse("fd09::2/128") },
        TunMtu = 1380,
    };

    [Fact]
    public void Options_ValidateAcceptsDerivedKeyUdpAndHostPrefixes()
    {
        RawIpTunnelClientOptions options = ValidOptions();

        options.Validate();
        Assert.Equal(RawIpTunnelTransport.Udp, options.Transport);
        Assert.Equal(32, options.Psk.Length);
        Assert.Equal(new[] { RawIpTunnelTransport.Udp }, Enum.GetValues<RawIpTunnelTransport>());
    }

    [Fact]
    public void Options_FromPlanUsesPlanMtuAndOnlyActiveInnerHostPrefixes()
    {
        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(new TunnelInterfaceRequest
        {
            TunAddr = "10.9.0.2/24,fd09::2/64",
            Ipv6Enabled = false,
            TunMtu = 1400,
        });

        RawIpTunnelClientOptions options = RawIpTunnelClientOptions.FromPlan(
            plan,
            new[] { new IPEndPoint(IPAddress.Parse("192.0.2.10"), 443) },
            new byte[32]);

        Assert.Equal(1400, options.TunMtu);
        Assert.Equal(new[] { TunnelCidr.Parse("10.9.0.2/32") }, options.InnerAddresses);
        Assert.Equal(RawIpTunnelTransport.Udp, options.Transport);
    }

    [Fact]
    public void Options_ValidateRejectsBadKeyServersAndMtu()
    {
        Assert.Throws<ArgumentException>(() => (ValidOptions() with { Psk = new byte[31] }).Validate());
        Assert.Throws<ArgumentException>(() => (ValidOptions() with { Servers = Array.Empty<IPEndPoint>() }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (ValidOptions() with { Servers = new[] { new IPEndPoint(IPAddress.Parse("192.0.2.10"), 0) } }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (ValidOptions() with { TunMtu = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (ValidOptions() with { Transport = (RawIpTunnelTransport)99 }).Validate());
    }

    [Fact]
    public void Options_ValidateRejectsNonHostDuplicateAndMissingInnerPrefixes()
    {
        Assert.Throws<ArgumentException>(() => (ValidOptions() with { InnerAddresses = new[] { TunnelCidr.Parse("10.9.0.0/24") } }).Validate());
        Assert.Throws<ArgumentException>(() => (ValidOptions() with { InnerAddresses = new[] { TunnelCidr.Parse("10.9.0.2/32"), TunnelCidr.Parse("10.9.0.2/32") } }).Validate());
        Assert.Throws<ArgumentException>(() => (ValidOptions() with { InnerAddresses = Array.Empty<TunnelCidr>() }).Validate());
    }

    [Fact]
    public async Task Contract_CanBeImplementedForWholeRawIpPackets()
    {
        var factory = new FakeFactory();
        RawIpTunnelClientOptions options = ValidOptions();
        IRawIpTunnelClient client = factory.Create(options);
        byte[] packet = new byte[20];
        packet[0] = 0x45;

        await client.StartAsync();
        Assert.True(await client.SendPacketAsync(packet));
        int length = await client.ReceivePacketAsync(new byte[options.TunMtu]);
        Assert.Equal(20, length);
        await client.DisposeAsync();
        Assert.True(factory.Created);
    }

    private sealed class FakeFactory : IRawIpTunnelClientFactory
    {
        public bool Created { get; private set; }

        public IRawIpTunnelClient Create(RawIpTunnelClientOptions options)
        {
            options.Validate();
            Created = true;
            return new FakeClient();
        }
    }

    private sealed class FakeClient : IRawIpTunnelClient
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[]? _received;

        public bool IsActive { get; private set; }
        public Task Completion => _completion.Task;

        public ValueTask StartAsync(CancellationToken cancellationToken = default)
        {
            IsActive = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> SendPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
        {
            if (!IsActive)
                return ValueTask.FromResult(false);
            _received = packet.ToArray();
            return ValueTask.FromResult(true);
        }

        public ValueTask<int> ReceivePacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_received is null)
                return ValueTask.FromResult(0);
            _received.CopyTo(buffer);
            return ValueTask.FromResult(_received.Length);
        }

        public ValueTask DisposeAsync()
        {
            IsActive = false;
            _completion.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
