using TsubasaSharp.App.Avalonia.Platforms.iOS.Extension;
using TsubasaSharp.App.Avalonia.Platforms.iOS;
using TsubasaSharp.Client.Core.Tunneling;
using Xunit;

namespace TsubasaSharp.App.iOS.Tests;

public sealed class IosTunnelClientRegistryTests
{
    private static IosTunnelConfiguration CreateConfiguration() => new()
    {
        SchemaVersion = 2,
        ProfileId = "profile-1",
        ProfileName = "Tokyo relay",
        ServerHost = "relay.example.com",
        ServerPort = 8443,
        FecGeneration = 16,
        FecRepairs = 8,
        Harq = true,
        Reorder = true,
        ObfsPrefix = 0,
        TunAddr = "10.111.222.1/30,fd74:7375:6261::1/64",
        Ipv6Enabled = true,
        Mtu = 1380,
    };

    private sealed class UnusedFactory : IRawIpTunnelClientFactory
    {
        public IRawIpTunnelClient Create(RawIpTunnelClientOptions options) =>
            throw new InvalidOperationException("The factory is not invoked by registry tests.");
    }

    [Fact]
    public void ResolveFactory_IsNullUntilAnExtensionCompositionRegisters()
    {
        IosTunnelConfiguration configuration = CreateConfiguration();

        Assert.Null(IosTunnelClientRegistry.ResolveFactory(configuration));

        var factory = new UnusedFactory();
        using (IosTunnelClientRegistry.RegisterFactory(factory))
        {
            Assert.Same(factory, IosTunnelClientRegistry.ResolveFactory(configuration));
        }

        Assert.Null(IosTunnelClientRegistry.ResolveFactory(configuration));
    }

    [Fact]
    public void RegisterFactory_ThrowsForADuplicateRegistrationAndProviderReceivesProfileTuning()
    {
        IosTunnelConfiguration configuration = CreateConfiguration();
        var factory = new UnusedFactory();
        IosTunnelConfiguration? observed = null;

        using (IosTunnelClientRegistry.RegisterFactory(profile =>
        {
            observed = profile;
            return factory;
        }))
        {
            Assert.Same(factory, IosTunnelClientRegistry.ResolveFactory(configuration));
            Assert.Equal(16, observed!.FecGeneration);
            Assert.Equal(8, observed.FecRepairs);
            Assert.True(observed.Harq);
            Assert.True(observed.Reorder);
            Assert.Throws<InvalidOperationException>(() => IosTunnelClientRegistry.RegisterFactory(_ => factory));
        }

        Assert.Null(IosTunnelClientRegistry.ResolveFactory(configuration));
    }

    [Fact]
    public void RegisterFactory_RejectsNullProviders()
    {
        Assert.Throws<ArgumentNullException>(() => IosTunnelClientRegistry.RegisterFactory((Func<IosTunnelConfiguration, IRawIpTunnelClientFactory?>)(null!)));
        Assert.Throws<ArgumentNullException>(() => IosTunnelClientRegistry.RegisterFactory((IRawIpTunnelClientFactory)(null!)));
        Assert.Throws<ArgumentNullException>(() => IosTunnelClientRegistry.ResolveFactory(null!));
    }
}
