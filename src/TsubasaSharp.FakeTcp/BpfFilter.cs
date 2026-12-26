using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>One classic BPF instruction as Linux's struct sock_filter lays it out (8 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SockFilter
{
    public ushort Code;
    public byte Jt;
    public byte Jf;
    public uint K;
}

internal static class BpfFilter
{
    internal const ushort BpfLoadByteAbsolute = 0x30; // BPF_LD | BPF_B | BPF_ABS
    internal const ushort BpfLoadHalfAbsolute = 0x28; // BPF_LD | BPF_H | BPF_ABS
    internal const ushort BpfAndConstant = 0x54;      // BPF_ALU | BPF_AND | BPF_K
    internal const ushort BpfShiftLeftConstant = 0x64; // BPF_ALU | BPF_LSH | BPF_K
    internal const ushort BpfTax = 0x07;              // BPF_MISC | BPF_TAX
    internal const ushort BpfLoadHalfIndirect = 0x48; // BPF_LD | BPF_H | BPF_IND
    internal const ushort BpfJumpEqualConstant = 0x15; // BPF_JMP | BPF_JEQ | BPF_K
    internal const ushort BpfReturnConstant = 0x06;   // BPF_RET | BPF_K
    internal const uint AcceptAll = 0xFFFFFFFF;

    /// <summary>
    /// Classic BPF narrowing a raw IPv4/TCP socket to segments whose destination port
    /// is localPort: X = IHL*4; A = halfword at X+2; accept iff A == localPort. The
    /// peer address and the protocol/checksum are left to user-space parsing, as in upstream.
    /// </summary>
    internal static SockFilter[] BuildPortFilter(ushort localPort) =>
    [
        new() { Code = BpfLoadByteAbsolute, K = 0 },              // A = IP[0]
        new() { Code = BpfAndConstant, K = 0x0F },                // A &= 0x0f
        new() { Code = BpfShiftLeftConstant, K = 2 },             // A <<= 2 (IHL * 4)
        new() { Code = BpfTax, K = 0 },                           // X = A
        new() { Code = BpfLoadHalfIndirect, K = 2 },              // A = [X + 2] (TCP destination port)
        new() { Code = BpfJumpEqualConstant, Jt = 0, Jf = 1, K = localPort },
        new() { Code = BpfReturnConstant, K = AcceptAll },        // accept the whole packet
        new() { Code = BpfReturnConstant, K = 0 },                // drop
    ];

    /// <summary>
    /// Classic BPF for a raw IPv6/TCP socket: Linux delivers an IPv6 raw TCP segment starting
    /// at its TCP header (no IPv6 header), so the destination port is the fixed halfword at
    /// offset 2. Address-family, checksum and local-address checks remain in user space.
    /// </summary>
    internal static SockFilter[] BuildPortFilter6(ushort localPort) =>
    [
        new() { Code = BpfLoadHalfAbsolute, K = 2 },          // A = TCP destination port
        new() { Code = BpfJumpEqualConstant, Jt = 0, Jf = 1, K = localPort },
        new() { Code = BpfReturnConstant, K = AcceptAll },    // accept the whole segment
        new() { Code = BpfReturnConstant, K = 0 },            // drop
    ];
}

