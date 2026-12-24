using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 16)]
internal struct SockAddrIn
{
    public ushort Family;
    public ushort Port;
    public byte A;
    public byte B;
    public byte C;
    public byte D;
    public ulong Zero;

    public static SockAddrIn For(Ipv4Address address, ushort port) => new()
    {
        Family = Libc.AF_INET,
        Port = BinaryPrimitives.ReverseEndianness(port),
        A = address.A,
        B = address.B,
        C = address.C,
        D = address.D,
        Zero = 0,
    };
}

[StructLayout(LayoutKind.Sequential)]
internal struct SockFprog
{
    public ushort Length;
    public ushort Padding;
    public nuint Filter;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TimeVal
{
    public nint Seconds;
    public nint Microseconds;
}

internal static unsafe partial class Libc
{
    internal const int AF_INET = 2;
    internal const int SOCK_RAW = 3;
    internal const int SOCK_CLOEXEC = 0x80000;
    internal const int IPPROTO_TCP = 6;
    internal const int IPPROTO_IP = 0;
    internal const int IP_HDRINCL = 3; // Linux: IP_TTL is 2; Linux IP_HDRINCL is 3 (2 is the Windows value)
    internal const int SOL_SOCKET = 1;
    internal const int SO_RCVTIMEO = 20;
    internal const int SO_ATTACH_FILTER = 26;
    internal const int SHUT_RDWR = 2;
    internal const int EINTR = 4;
    internal const int EAGAIN = 11;

    [LibraryImport("libc", EntryPoint = "socket", SetLastError = true)]
    internal static partial int Socket(int domain, int type, int protocol);

    [LibraryImport("libc", EntryPoint = "setsockopt", SetLastError = true)]
    internal static partial int SetSockOpt(int socket, int level, int optionName, void* optionValue, uint optionLength);

    [LibraryImport("libc", EntryPoint = "sendto", SetLastError = true)]
    internal static partial nint SendTo(int socket, byte* buffer, nuint length, int flags, SockAddrIn* destination, uint addressLength);

    [LibraryImport("libc", EntryPoint = "recvfrom", SetLastError = true)]
    internal static partial nint RecvFrom(int socket, byte* buffer, nuint length, int flags, void* source, uint* sourceLength);

    [LibraryImport("libc", EntryPoint = "shutdown", SetLastError = true)]
    internal static partial int Shutdown(int socket, int how);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int descriptor);
}

