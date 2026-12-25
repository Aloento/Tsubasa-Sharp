namespace TsubasaSharp.Tun.Tests;

public sealed class NativeErrorFormattingTests
{
    [Fact]
    public void LinuxError_IncludesErrnoOperationAndPermissionHint()
    {
        TunDeviceException ex = LinuxNative.Error("open(\"/dev/net/tun\")", LinuxNative.Eperm);

        Assert.Equal(LinuxNative.Eperm, ex.NativeErrorCode);
        Assert.Contains("open(\"/dev/net/tun\")", ex.Message);
        Assert.Contains("errno=1", ex.Message);
        Assert.Contains("CAP_NET_ADMIN", ex.Message);
        Assert.Contains("/dev/net/tun", ex.Message);
    }

    [Fact]
    public void LinuxError_MissingDevice_MentionsTunModule()
    {
        TunDeviceException ex = LinuxNative.Error("open(\"/dev/net/tun\")", LinuxNative.Enoent);

        Assert.Equal(LinuxNative.Enoent, ex.NativeErrorCode);
        Assert.Contains("tun kernel module", ex.Message);
    }

    [Fact]
    public void LinuxError_BusyAndInvalid_IncludeSpecificHints()
    {
        Assert.Contains("already in use", LinuxNative.Error("ioctl", LinuxNative.Ebusy).Message);
        Assert.Contains("IFF_TUN|IFF_NO_PI", LinuxNative.Error("ioctl", LinuxNative.Einval).Message);
    }

    [Fact]
    public void WintunError_IncludesOperationErrorCodeAndHint()
    {
        TunDeviceException ex = WintunNative.Error("WintunOpenAdapter(\"Tsubasa\")", 2, " No such adapter.");

        Assert.Equal(2, ex.NativeErrorCode);
        Assert.Contains("WintunOpenAdapter(\"Tsubasa\")", ex.Message);
        Assert.Contains("Windows error 2", ex.Message);
        Assert.Contains("No such adapter.", ex.Message);
    }

    [Fact]
    public void TunDeviceException_IsAnIoException_AndCarriesErrorCode()
    {
        var withCode = new TunDeviceException("boom", 13);
        var withoutCode = new TunDeviceException("plain");

        Assert.IsAssignableFrom<IOException>(withCode);
        Assert.Equal(13, withCode.NativeErrorCode);
        Assert.Equal("boom", withCode.Message);
        Assert.Equal(0, withoutCode.NativeErrorCode);
        Assert.Equal("plain", withoutCode.Message);
    }
}
