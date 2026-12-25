// CA1416: every platform-specific call below sits inside an OperatingSystem.IsWindows() guard.
// The analyzer cannot see that guard through the Assert.Throws lambdas, so it is disabled for this file only.
#pragma warning disable CA1416
namespace TsubasaSharp.Tun.Tests;

/// <summary>
/// Failure-path tests that never load a real wintun.dll, create an adapter or touch the network.
/// They are skipped on non-Windows hosts, so the Windows-only paths they cover are not exercised there.
/// </summary>
public sealed class WindowsWintunDeviceTests
{
    private static string NonexistentDllPath()
        => Path.Combine(Path.GetTempPath(), "tsubasa-missing-wintun-" + Guid.NewGuid().ToString("N"), "wintun.dll");

    [Fact]
    public void Open_MissingExplicitDll_ThrowsFileNotFoundWithActionableMessage()
    {
        if (OperatingSystem.IsWindows())
        {
            string path = NonexistentDllPath();
            var ex = Assert.Throws<FileNotFoundException>(() =>
                WindowsWintunDevice.Open(new TunDeviceOptions { InterfaceName = "TsubasaTest", WintunDllPath = path }));

            Assert.Equal(path, ex.FileName);
            Assert.Contains(path, ex.Message);
            Assert.Contains("WintunDllPath", ex.Message);
        }
    }

    [Fact]
    public void Open_MissingAdapterName_ThrowsArgumentException_BeforeLoadingTheDll()
    {
        if (OperatingSystem.IsWindows())
        {
            // WintunDllPath is left null: this must fail on the name check and never probe for wintun.dll.
            var ex = Assert.Throws<ArgumentException>(() => WindowsWintunDevice.Open(new TunDeviceOptions()));
            Assert.Contains("InterfaceName", ex.Message);
        }
    }

    [Fact]
    public void Open_RelativeDllPath_ThrowsArgumentException()
    {
        if (OperatingSystem.IsWindows())
        {
            var ex = Assert.Throws<ArgumentException>(() =>
                WindowsWintunDevice.Open(new TunDeviceOptions { InterfaceName = "TsubasaTest", WintunDllPath = "wintun.dll" }));

            Assert.Contains("absolute", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Factory_OnWindows_WithoutAdapterName_ThrowsArgumentException()
    {
        if (OperatingSystem.IsWindows())
        {
            var ex = Assert.Throws<ArgumentException>(() => TunDeviceFactory.Create());
            Assert.Contains("InterfaceName", ex.Message);
        }
    }

    [Fact]
    public void Factory_OnWindows_MissingExplicitDll_PropagatesFileNotFound()
    {
        if (OperatingSystem.IsWindows())
        {
            string path = NonexistentDllPath();
            var ex = Assert.Throws<FileNotFoundException>(() =>
                TunDeviceFactory.Create(new TunDeviceOptions { InterfaceName = "TsubasaTest", WintunDllPath = path }));

            Assert.Equal(path, ex.FileName);
        }
    }

    [Fact]
    public void Factory_OnWindows_InvalidName_ThrowsArgumentException()
    {
        if (OperatingSystem.IsWindows())
        {
            var ex = Assert.Throws<ArgumentException>(() =>
                TunDeviceFactory.Create(new TunDeviceOptions { InterfaceName = "bad\tname", WintunDllPath = NonexistentDllPath() }));

            Assert.Equal("InterfaceName", ex.ParamName);
        }
    }
}
#pragma warning restore CA1416
