using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace TunRealExample;

/// <summary>
/// A real Linux TUN device opened with libc open("/dev/net/tun") and ioctl(TUNSETIFF).
/// Flags are IFF_TUN | IFF_NO_PI: every read/write is exactly one raw IP packet, with no
/// packet-information or virtio-net header. No offload flags are requested (no TUNSETOFFLOAD).
/// </summary>
internal sealed unsafe class LinuxTun : IDisposable
{
    private const string Libc = "libc.so.6";
    private const int ORdwr = 0x2;
    private const short IffTun = 0x0001;
    private const short IffNoPi = 0x1000;
    private const ulong TunSetIff = 0x400454CAUL; // _IOW('T', 202, int) on Linux x86_64
    private const short PollIn = 0x0001;
    private const short PollErr = 0x0008;
    private const short PollHup = 0x0010;
    private const int Eintr = 4;
    private const int Eagain = 11;

    private int _fd;

    public string Name { get; }
    public int Fd => _fd;

    private LinuxTun(int fd, string name)
    {
        _fd = fd;
        Name = name;
    }

    // struct ifreq is 40 bytes on x86_64: 16-byte name followed by a 24-byte union (ifr_flags is its first short).
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct IfReq
    {
        public fixed byte Name[16];
        public short Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport(Libc, SetLastError = true, EntryPoint = "open")]
    private static extern int OpenFd([MarshalAs(UnmanagedType.LPUTF8Str)] string pathName, int flags);

    [DllImport(Libc, SetLastError = true, EntryPoint = "ioctl")]
    private static extern int Ioctl(int fd, ulong request, ref IfReq ifr);

    [DllImport(Libc, SetLastError = true, EntryPoint = "poll")]
    private static extern int Poll(ref PollFd fds, nuint count, int timeoutMs);

    [DllImport(Libc, SetLastError = true, EntryPoint = "read")]
    private static extern nint ReadNative(int fd, byte* buffer, nuint count);

    [DllImport(Libc, SetLastError = true, EntryPoint = "write")]
    private static extern nint WriteNative(int fd, byte* buffer, nuint count);

    [DllImport(Libc, SetLastError = true, EntryPoint = "close")]
    private static extern int CloseNative(int fd);

    public static LinuxTun Open(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 15)
            throw new ArgumentException($"TUN name must be 1..15 characters, got '{name}'.", nameof(name));
        foreach (var c in name)
            if (c is '/' or ' ' or '\t' or '\n' or '\r')
                throw new ArgumentException($"TUN name contains an invalid character: '{name}'.", nameof(name));

        var fd = OpenFd("/dev/net/tun", ORdwr);
        if (fd < 0)
            throw Error("open(/dev/net/tun, O_RDWR)");
        try {
            IfReq ifr = default;
            var nameBytes = Encoding.ASCII.GetBytes(name);
            for (var i = 0; i < nameBytes.Length; i++)
                ifr.Name[i] = nameBytes[i];
            ifr.Flags = IffTun | IffNoPi;
            if (Ioctl(fd, TunSetIff, ref ifr) != 0)
                throw Error($"ioctl(TUNSETIFF, \"{name}\", IFF_TUN|IFF_NO_PI)");
            return new LinuxTun(fd, name);
        }
        catch {
            _ = CloseNative(fd);
            throw;
        }
    }

    private static IOException Error(string what)
    {
        var errno = Marshal.GetLastPInvokeError();
        return new IOException($"{what} failed: errno={errno} ({new Win32Exception(errno).Message})");
    }

    /// <summary>Waits up to <paramref name="timeoutMs"/> for the fd to become readable; false on timeout.</summary>
    public bool PollReadable(int timeoutMs)
    {
        var pfd = new PollFd { Fd = _fd, Events = PollIn };
        while (true) {
            var rc = Poll(ref pfd, 1, timeoutMs);
            if (rc > 0) {
                if ((pfd.Revents & PollIn) != 0) return true;
                if ((pfd.Revents & (PollErr | PollHup)) != 0)
                    throw new IOException($"poll(tun fd={_fd}) reported revents=0x{pfd.Revents:X}.");
                return false;
            }
            if (rc == 0) return false;
            var errno = Marshal.GetLastPInvokeError();
            if (errno == Eintr) continue;
            throw new IOException($"poll(tun fd={_fd}) failed: errno={errno} ({new Win32Exception(errno).Message})");
        }
    }

    /// <summary>Reads one raw IP packet; returns -1 and sets <paramref name="errno"/> on EAGAIN or another error.</summary>
    public int Read(byte[] buffer, out int errno)
    {
        fixed (byte* p = buffer) {
            while (true) {
                var n = ReadNative(_fd, p, (nuint)buffer.Length);
                if (n >= 0) { errno = 0; return (int)n; }
                errno = Marshal.GetLastPInvokeError();
                if (errno == Eintr) continue;
                return -1;
            }
        }
    }

    /// <summary>Writes exactly one raw IP packet in one write(2) call.</summary>
    public void Write(ReadOnlySpan<byte> packet)
    {
        fixed (byte* p = packet) {
            while (true) {
                var n = WriteNative(_fd, p, (nuint)packet.Length);
                if (n == packet.Length) return;
                if (n >= 0)
                    throw new IOException($"write(tun fd={_fd}) wrote {n} of {packet.Length} bytes for one packet.");
                var errno = Marshal.GetLastPInvokeError();
                if (errno == Eintr) continue;
                throw new IOException($"write(tun fd={_fd}, {packet.Length} bytes) failed: errno={errno} ({new Win32Exception(errno).Message})");
            }
        }
    }

    public void Dispose()
    {
        var fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0) _ = CloseNative(fd);
    }
}
