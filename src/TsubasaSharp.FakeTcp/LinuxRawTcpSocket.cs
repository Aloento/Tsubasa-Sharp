using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// The Linux AF_INET/SOCK_RAW/IPPROTO_TCP socket with IP_HDRINCL, a destination-port
/// BPF filter, an optional local destination-address filter, and a receive thread that feeds validated segments to a callback.
/// The socket also owns its scoped RST-suppression rule for its lifetime.
/// </summary>
internal sealed unsafe class LinuxRawTcpSocket : IRawTcpSocket, IDisposable
{
    private const int ReceiveTimeoutMicroseconds = 200_000;
    private const int ReceiveBufferLength = 65535;

    private readonly object _gate = new();
    private readonly ushort _port;
    private readonly Ipv4Address? _localAddress;
    private readonly RstDropRule _rstRule;

    private int _fd;
    private int _closeStarted;
    private int _closed;
    private Thread? _rxThread;
    private Action<Ipv4Address, ushort, ReadOnlySpan<byte>>? _onPacket;
    private Action? _onClosed;
    private Exception? _rxError;
    private Exception? _cleanupError;

    private LinuxRawTcpSocket(int fd, ushort port, Ipv4Address? localAddress, RstDropRule rstRule)
    {
        _fd = fd;
        _port = port;
        _localAddress = localAddress;
        _rstRule = rstRule;
    }

    public Exception? CleanupError => Volatile.Read(ref _cleanupError);
    public Exception? ReceiveError => Volatile.Read(ref _rxError);
    public bool IsClosed => Volatile.Read(ref _closed) != 0;


    public static LinuxRawTcpSocket Open(ushort port, Ipv4Address? localAddress = null)
    {
        FakeTcpPlatform.EnsureLinuxSupported("fake-TCP raw socket");
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");

        int fd = Libc.Socket(Libc.AF_INET, Libc.SOCK_RAW | Libc.SOCK_CLOEXEC, Libc.IPPROTO_TCP);
        if (fd < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            throw new IOException(
                $"socket(AF_INET, SOCK_RAW, IPPROTO_TCP) failed: errno {errno} ({new Win32Exception(errno).Message}); " +
                "fake-TCP needs root or CAP_NET_RAW");
        }

        try
        {
            int one = 1;
            if (Libc.SetSockOpt(fd, Libc.IPPROTO_IP, Libc.IP_HDRINCL, &one, (uint)sizeof(int)) != 0)
                throw SocketError("setsockopt(IP_HDRINCL)", Marshal.GetLastPInvokeError());
            TimeVal timeout = new() { Seconds = 0, Microseconds = ReceiveTimeoutMicroseconds };
            if (Libc.SetSockOpt(fd, Libc.SOL_SOCKET, Libc.SO_RCVTIMEO, &timeout, (uint)sizeof(TimeVal)) != 0)
                throw SocketError("setsockopt(SO_RCVTIMEO)", Marshal.GetLastPInvokeError());
            SockFilter[] filter = BpfFilter.BuildPortFilter(port);
            fixed (SockFilter* filterPointer = filter)
            {
                SockFprog program = new()
                {
                    Length = (ushort)filter.Length,
                    Padding = 0,
                    Filter = (nuint)filterPointer,
                };
                if (Libc.SetSockOpt(fd, Libc.SOL_SOCKET, Libc.SO_ATTACH_FILTER, &program, (uint)sizeof(SockFprog)) != 0)
                    throw SocketError("setsockopt(SO_ATTACH_FILTER)", Marshal.GetLastPInvokeError());
            }
        }
        catch
        {
            _ = Libc.Close(fd);
            throw;
        }

        RstDropRule rstRule;
        try
        {
            rstRule = RstDropRule.Acquire(port);
        }
        catch
        {
            _ = Libc.Close(fd);
            throw;
        }
        return new LinuxRawTcpSocket(fd, port, localAddress, rstRule);
    }

    public void Start(Action<Ipv4Address, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed)
    {
        lock (_gate)
        {
            if (_rxThread is not null)
                throw new InvalidOperationException("the raw socket has already started");
            if (Volatile.Read(ref _closed) != 0)
                throw new IOException("fake-TCP raw socket is closed");
            _onPacket = onPacket;
            _onClosed = onClosed;
            _rxThread = new Thread(ReceiveLoop)
            {
                IsBackground = true,
                Name = "FakeTcpRawRx:" + _port,
            };
            _rxThread.Start();
        }
    }

    public void Send(ReadOnlySpan<byte> packet, Ipv4Address destination)
    {
        if (packet.Length < Ipv4HeaderLengthForSend || packet.Length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(packet), "not a complete IPv4 packet");
        SockAddrIn address = SockAddrIn.For(destination, 0);
        fixed (byte* pointer = packet)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _closed) != 0 || _fd < 0)
                    throw new IOException("fake-TCP raw socket is closed");
                nint sent = Libc.SendTo(_fd, pointer, (nuint)packet.Length, 0, &address, (uint)sizeof(SockAddrIn));
                if (sent < 0)
                    throw SocketError($"sendto({destination})", Marshal.GetLastPInvokeError());
                if (sent != packet.Length)
                    throw new IOException($"sendto({destination}) wrote {sent} of {packet.Length} bytes");
            }
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0)
            return;
        Volatile.Write(ref _closed, 1);

        Thread? receiver = _rxThread;
        if (receiver is not null && receiver != Thread.CurrentThread)
        {
            // Wake a blocked recvfrom. The receive loop owns closing the descriptor, so no
            // send can ever race close() and land on a reused descriptor number.
            lock (_gate)
            {
                if (_fd >= 0)
                    _ = Libc.Shutdown(_fd, Libc.SHUT_RDWR);
            }
            if (!receiver.Join(TimeSpan.FromSeconds(5)))
            {
                // Last resort; the loop's SO_RCVTIMEO is 200 ms so this is not expected.
                lock (_gate)
                {
                    if (_fd >= 0)
                    {
                        _ = Libc.Close(_fd);
                        _fd = -1;
                    }
                }
            }
        }

        CleanupRule();
        try { _onClosed?.Invoke(); } catch (Exception) { }
    }

    public void Dispose() => Close();

    private const int Ipv4HeaderLengthForSend = 20;

    private void ReceiveLoop()
    {
        byte[] buffer = GC.AllocateArray<byte>(ReceiveBufferLength, pinned: true);
        Exception? fatal = null;
        try
        {
            fixed (byte* pointer = buffer)
            {
                while (Volatile.Read(ref _closed) == 0)
                {
                    int fd = _fd;
                    if (fd < 0)
                        break;
                    nint received = Libc.RecvFrom(fd, pointer, (nuint)buffer.Length, 0, null, null);
                    if (received < 0)
                    {
                        int errno = Marshal.GetLastPInvokeError();
                        if (errno == Libc.EINTR || errno == Libc.EAGAIN)
                            continue;
                        if (Volatile.Read(ref _closed) != 0)
                            break;
                        fatal = SocketError("recvfrom", errno);
                        Volatile.Write(ref _rxError, fatal);
                        break;
                    }
                    if (received == 0)
                        continue;
                    ReadOnlySpan<byte> raw = new(pointer, (int)received);
                    if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment, out _))
                        continue;
                    if (segment.DestinationPort != _port)
                        continue;
                    if (_localAddress is Ipv4Address localAddress && segment.DestinationAddress != localAddress)
                        continue;
                    Action<Ipv4Address, ushort, ReadOnlySpan<byte>>? handler = _onPacket;
                    if (handler is null)
                        continue;
                    try
                    {
                        handler(segment.SourceAddress, segment.SourcePort, raw);
                    }
                    catch (Exception)
                    {
                        // A bad packet or callback must never stop the receive loop.
                    }
                }
            }
        }
        finally
        {
            CloseDescriptor();
            if (fatal is not null && Interlocked.Exchange(ref _closeStarted, 1) == 0)
            {
                Volatile.Write(ref _closed, 1);
                CleanupRule();
                try { _onClosed?.Invoke(); } catch (Exception) { }
            }
        }
    }

    private void CloseDescriptor()
    {
        lock (_gate)
        {
            if (_fd >= 0)
            {
                _ = Libc.Close(_fd);
                _fd = -1;
            }
        }
    }

    private void CleanupRule()
    {
        try
        {
            _rstRule.Dispose();
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _cleanupError, ex);
        }
    }

    private static IOException SocketError(string operation, int errno) =>
        new($"{operation} failed: errno {errno} ({new Win32Exception(errno).Message})");
}
