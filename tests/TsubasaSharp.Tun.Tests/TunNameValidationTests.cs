namespace TsubasaSharp.Tun.Tests;

public sealed class TunNameValidationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("tun0")]
    [InlineData("tun15")]
    [InlineData("tsubasa-m0tun")]
    [InlineData("abcdefghijklmno")]
    public void LinuxName_Valid_IsAccepted(string? name)
    {
        TunNameValidation.ValidateLinuxInterfaceName(name);
    }

    [Fact]
    public void LinuxName_SixteenCharacters_IsRejected()
    {
        var ex = Assert.Throws<ArgumentException>(() => TunNameValidation.ValidateLinuxInterfaceName("abcdefghijklmnop"));

        Assert.Contains("15", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("tun 0")]
    [InlineData("tun\t0")]
    [InlineData("tun/0")]
    [InlineData("tun:0")]
    [InlineData("tün")]
    [InlineData("tun\n")]
    public void LinuxName_Invalid_IsRejected(string name)
    {
        var ex = Assert.Throws<ArgumentException>(() => TunNameValidation.ValidateLinuxInterfaceName(name));

        Assert.Equal("interfaceName", ex.ParamName);
    }

    [Theory]
    [InlineData("Tsubasa")]
    [InlineData("Tsubasa TUN")]
    [InlineData("tsubasa-tun-0")]
    public void WindowsName_Valid_IsAccepted(string name)
    {
        TunNameValidation.ValidateWindowsName(name, "name");
    }

    [Fact]
    public void WindowsName_MaximumLength_IsAccepted_AndOneMore_IsRejected()
    {
        TunNameValidation.ValidateWindowsName(new string('x', 127), "name");

        var ex = Assert.Throws<ArgumentException>(() => TunNameValidation.ValidateWindowsName(new string('x', 128), "name"));
        Assert.Contains("127", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\tname")]
    [InlineData("bad\nname")]
    public void WindowsName_Invalid_IsRejected(string name)
    {
        Assert.Throws<ArgumentException>(() => TunNameValidation.ValidateWindowsName(name, "name"));
    }
}
