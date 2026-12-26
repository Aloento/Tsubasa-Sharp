// CA1416: every platform-specific call below sits inside an OperatingSystem.IsLinux()/IsWindows() guard.
// The analyzer cannot see that guard through the Assert.Throws lambdas, so it is disabled for this file only.
#pragma warning disable CA1416
namespace TsubasaSharp.Tun.Tests;

/// <summary>
/// Platform-guard tests only. No test opens /dev/net/tun or requires TUN privileges; on Linux the
/// non-Linux guard path is therefore not exercised and the test body is skipped.
/// </summary>
public sealed class LinuxTunDeviceTests
{
    [Fact]
    public void Open_OnNonLinux_ThrowsPlatformNotSupportedException_WithoutTouchingTun()
    {
        if (!OperatingSystem.IsLinux())
        {
            var noName = Assert.Throws<PlatformNotSupportedException>(() => LinuxTunDevice.Open());
            Assert.Contains("Linux", noName.Message);

            var withName = Assert.Throws<PlatformNotSupportedException>(() =>
                LinuxTunDevice.Open(new TunDeviceOptions { InterfaceName = "tun0", WriteBackpressureTimeout = TimeSpan.Zero }));
            Assert.Contains("Linux", withName.Message);
        }
    }

    [Fact]
    public void Factory_OnUnsupportedPlatform_ThrowsPlatformNotSupportedException()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            var ex = Assert.Throws<PlatformNotSupportedException>(() => TunDeviceFactory.Create());
            Assert.Contains("not implemented", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Factory_IsSupported_MatchesKnownPlatforms()
    {
        Assert.Equal(OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), TunDeviceFactory.IsSupported);
    }
}
#pragma warning restore CA1416
