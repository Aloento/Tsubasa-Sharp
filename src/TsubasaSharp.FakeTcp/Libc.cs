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

/// <summary>Linux sockaddr_in6 (28 bytes). ScopeId stays zero: this library does not carry IPv6 zones.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 28)]
internal unsafe struct SockAddrIn6
{
    public ushort Family;
    public ushort Port;
    public uint FlowInfo;
    public fixed byte Address[16];
    public uint ScopeId;

    public static SockAddrIn6 For(Ipv6Address address, ushort port)
    {
        SockAddrIn6 value = default;
        value.Family = Libc.AF_INET6;
        value.Port = BinaryPrimitives.ReverseEndianness(port);
        address.WriteTo(new Span<byte>(value.Address, 16));
        return value;
    }
}

/// <summary>Linux iovec (LP64: 16 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct IoVector
{
    public void* Base;
    public nuint Length;
}

/// <summary>Linux msghdr (LP64: 56 bytes); used for IPv6 recvmsg with IPV6_PKTINFO.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct MsgHdr
{
    public void* Name;
    public uint NameLength;
    public IoVector* Vectors;
    public nuint VectorCount;
    public void* Control;
    public nuint ControlLength;
    public int Flags;
}

/// <summary>Linux cmsghdr (64-bit: 16 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CmsgHdr
{
    public nuint Length;
    public int Level;
    public int Type;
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
    internal const int AF_INET6 = 10;
    internal const int SOCK_RAW = 3;
    internal const int SOCK_CLOEXEC = 0x80000;
    internal const int IPPROTO_TCP = 6;
    internal const int IPPROTO_IP = 0;
    internal const int IPPROTO_IPV6 = 41;
    internal const int IP_HDRINCL = 3; // Linux: IP_TTL is 2; Linux IP_HDRINCL is 3 (2 is the Windows value)
    internal const int IPV6_HDRINCL = 36;
    internal const int IPV6_RECVPKTINFO = 49;
    internal const int IPV6_PKTINFO = 50;
    internal const int MSG_TRUNC = 0x20;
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

    [LibraryImport("libc", EntryPoint = "sendto", SetLastError = true)]
    internal static partial nint SendTo6(int socket, byte* buffer, nuint length, int flags, SockAddrIn6* destination, uint addressLength);

    [LibraryImport("libc", EntryPoint = "recvmsg", SetLastError = true)]
    internal static partial nint RecvMsg(int socket, MsgHdr* message, int flags);

    [LibraryImport("libc", EntryPoint = "recvfrom", SetLastError = true)]
    internal static partial nint RecvFrom(int socket, byte* buffer, nuint length, int flags, void* source, uint* sourceLength);

    [LibraryImport("libc", EntryPoint = "shutdown", SetLastError = true)]
    internal static partial int Shutdown(int socket, int how);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int descriptor);
}

