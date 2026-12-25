namespace TsubasaSharp.Tun.Tests;

public sealed class TunDeviceOptionsTests
{
    [Fact]
    public void Defaults_AreValid_AndSelectOpenExisting()
    {
        var options = new TunDeviceOptions();

        options.Validate();

        Assert.Null(options.InterfaceName);
        Assert.Null(options.WintunDllPath);
        Assert.Null(options.WintunRequestedGuid);
        Assert.Equal(WintunAdapterMode.OpenExisting, options.WintunMode);
        Assert.Equal("TsubasaSharp", options.WintunTunnelType);
        Assert.Equal(0x400000, options.WintunRingCapacity);
        Assert.Equal(0x400000, TunDeviceOptions.DefaultWintunRingCapacity);
        Assert.Equal(0x20000, TunDeviceOptions.WintunMinRingCapacity);
        Assert.Equal(0x4000000, TunDeviceOptions.WintunMaxRingCapacity);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.WriteBackpressureTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(250), TunDeviceOptions.DefaultWriteBackpressureTimeout);
    }

    [Theory]
    [InlineData(0x20000)]
    [InlineData(0x40000)]
    [InlineData(0x400000)]
    [InlineData(0x4000000)]
    public void RingCapacity_PowerOfTwoWithinRange_IsAccepted(int capacity)
    {
        new TunDeviceOptions { WintunRingCapacity = capacity }.Validate();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(0x10000)]
    [InlineData(0x20001)]
    [InlineData(0x30000)]
    [InlineData(0x8000000)]
    [InlineData(int.MaxValue)]
    public void RingCapacity_OutsideRangeOrNotPowerOfTwo_IsRejected(int capacity)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => new TunDeviceOptions { WintunRingCapacity = capacity }.Validate());

        Assert.Equal("WintunRingCapacity", ex.ParamName);
    }

    [Fact]
    public void WriteBackpressureTimeout_ZeroAndPositive_AreAccepted()
    {
        new TunDeviceOptions { WriteBackpressureTimeout = TimeSpan.Zero }.Validate();
        new TunDeviceOptions { WriteBackpressureTimeout = TimeSpan.FromSeconds(5) }.Validate();
    }

    [Fact]
    public void WriteBackpressureTimeout_Negative_IsRejected()
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TunDeviceOptions { WriteBackpressureTimeout = TimeSpan.FromMilliseconds(-1) }.Validate());

        Assert.Equal("WriteBackpressureTimeout", ex.ParamName);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(99)]
    public void UndefinedWintunMode_IsRejected(int mode)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new TunDeviceOptions { WintunMode = (WintunAdapterMode)mode }.Validate());

        Assert.Equal("WintunMode", ex.ParamName);
    }

    [Fact]
    public void BothDefinedWintunModes_AreAccepted()
    {
        new TunDeviceOptions { WintunMode = WintunAdapterMode.OpenExisting }.Validate();
        new TunDeviceOptions { WintunMode = WintunAdapterMode.Create, WintunRequestedGuid = Guid.NewGuid() }.Validate();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\nname")]
    public void InterfaceName_Malformed_IsRejected(string name)
    {
        var ex = Assert.Throws<ArgumentException>(() => new TunDeviceOptions { InterfaceName = name }.Validate());

        Assert.Equal("InterfaceName", ex.ParamName);
    }

    [Fact]
    public void InterfaceName_TooLong_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => new TunDeviceOptions { InterfaceName = new string('a', 128) }.Validate());

        Assert.Equal("InterfaceName", ex.ParamName);
    }

    [Fact]
    public void InterfaceName_UpToWindowsMaximum_IsAccepted()
    {
        new TunDeviceOptions { InterfaceName = new string('a', 127) }.Validate();
        new TunDeviceOptions { InterfaceName = "Tsubasa TUN" }.Validate();
    }

    [Fact]
    public void WintunTunnelType_MalformedOrTooLong_IsRejected()
    {
        var empty = Assert.Throws<ArgumentException>(() => new TunDeviceOptions { WintunTunnelType = " " }.Validate());
        Assert.Equal("WintunTunnelType", empty.ParamName);

        var control = Assert.Throws<ArgumentException>(() => new TunDeviceOptions { WintunTunnelType = "bad\ttype" }.Validate());
        Assert.Equal("WintunTunnelType", control.ParamName);

        var tooLong = Assert.Throws<ArgumentException>(() => new TunDeviceOptions { WintunTunnelType = new string('t', 128) }.Validate());
        Assert.Equal("WintunTunnelType", tooLong.ParamName);
    }

    [Fact]
    public void WintunDllPath_Malformed_IsRejected()
    {
        var empty = Assert.Throws<ArgumentException>(() => new TunDeviceOptions { WintunDllPath = "" }.Validate());
        Assert.Equal("WintunDllPath", empty.ParamName);

        var whitespace = Assert.Throws<ArgumentException>(() => new TunDeviceOptions { WintunDllPath = "   " }.Validate());
        Assert.Equal("WintunDllPath", whitespace.ParamName);

        var nul = Assert.Throws<ArgumentException>(() => new TunDeviceOptions { WintunDllPath = "C:\\wintun\0.dll" }.Validate());
        Assert.Equal("WintunDllPath", nul.ParamName);

        new TunDeviceOptions { WintunDllPath = "C:\\Tools\\wintun\\wintun.dll" }.Validate();
    }
}
