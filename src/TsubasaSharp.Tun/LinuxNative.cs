using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TsubasaSharp.Tun;

/// <summary>Linux ifreq layout for TUNSETIFF: 16-byte name followed by short flags at offset 16 (size 40).</summary>
[StructLayout(LayoutKind.Sequential, Size = 40)]
internal unsafe struct IfReq
{
    public fixed byte Name[16];
    public short Flags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PollFd
{
    public int Fd;
    public short Events;
    public short Revents;
}

/// <summary>
/// Source-generated libc bindings (no runtime marshalling, AOT/trim friendly). Only the Linux x64
/// and arm64 values shared by these calls are used; the ABI of each call is architecture-neutral.
/// </summary>
internal static unsafe partial class LinuxNative
{
    internal const int ORdwr = 0x2;
    internal const int ONonblock = 0x800;
    internal const int OCloexec = 0x80000;

    internal const short IffTun = 0x0001;
    internal const short IffNoPi = 0x1000;
    internal const nuint TunSetIff = 0x400454CA;

    internal const short PollIn = 0x0001;
    internal const short PollErr = 0x0008;
    internal const short PollHup = 0x0010;
    internal const short PollNval = 0x0020;

    internal const int Eperm = 1;
    internal const int Enoent = 2;
    internal const int Eintr = 4;
    internal const int Eacces = 13;
    internal const int Ebusy = 16;
    internal const int Einval = 22;
    internal const int Eagain = 11;

    internal const int EfdNonblock = 0x800;
    internal const int EfdCloexec = 0x80000;

    /// <summary>Maximum IPv6 packet size including IP header (65535 bytes payload + 40-byte header).</summary>
    internal const int MaxPacketLength = 65575;

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int Open(string pathname, int flags);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    internal static partial int Ioctl(int fd, nuint request, IfReq* ifreq);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    internal static partial nint Read(int fd, byte* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    internal static partial nint Write(int fd, byte* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    internal static partial int Poll(PollFd* fds, nuint count, int timeoutMilliseconds);

    [LibraryImport("libc", EntryPoint = "eventfd", SetLastError = true)]
    internal static partial int EventFd(uint initialValue, int flags);

    internal static TunDeviceException Error(string operation, int errno)
    {
        string message;
        try
        {
            message = new Win32Exception(errno).Message;
        }
        catch
        {
            message = "unknown error";
        }

        string hint = errno switch
        {
            Eperm or Eacces => " Creating or opening a TUN device requires root or CAP_NET_ADMIN and read/write access to /dev/net/tun.",
            Enoent => " /dev/net/tun is missing; the tun kernel module may not be loaded or the container has no TUN device.",
            Ebusy => " The requested TUN interface name is already in use.",
            Einval => " The kernel rejected the TUN flags or interface name (expected IFF_TUN|IFF_NO_PI and a valid name).",
            _ => string.Empty,
        };

        return new TunDeviceException($"{operation} failed: errno={errno} ({message}).{hint}", errno);
    }
}
