namespace TsubasaSharp.Socks5.Tests;

public sealed class TcpSocks5ConnectionTests
{
    [Fact]
    public async Task ConnectAsyncValidatesPortAddressTypeAndAddressFamily()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await TcpSocks5Connection.ConnectAsync(new Socks5Target(0x01, "127.0.0.1", 0));
        });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await TcpSocks5Connection.ConnectAsync(new Socks5Target(0x02, "127.0.0.1", 80));
        });
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await TcpSocks5Connection.ConnectAsync(new Socks5Target(0x01, "::1", 80));
        });
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await TcpSocks5Connection.ConnectAsync(new Socks5Target(0x03, "bad\0host", 80));
        });
    }
}
