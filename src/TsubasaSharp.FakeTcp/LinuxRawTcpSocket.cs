using System.Buffers.Binary;
using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// The Linux AF_INET/SOCK_RAW/IPPROTO_TCP socket (IPv4) or AF_INET6/SOCK_RAW/IPPROTO_TCP
/// socket (IPv6) with header-include send, a destination-port BPF filter, an optional local
/// destination-address check, and a receive thread that feeds validated segments to a callback.
/// Each socket owns its scoped kernel-RST suppression rule for its lifetime.
/// </summary>
internal sealed unsafe class LinuxRawTcpSocket : IRawTcpSocket, IRawTcpSocket6, IDisposable
{
    private const int ReceiveTimeoutMicroseconds = 200_000;
    private const int ReceiveBufferLength = 65535;
    private const int Ipv6ReceiveBufferLength = Ipv6Tcp.HeaderOverhead + 65535;

    private readonly object _gate = new();
    private readonly ushort _port;
    private readonly bool _isIpv6;
    private readonly TcpAddress? _localAddress;
    private readonly RstDropRule _rstRule;

    private int _fd;
    private int _closeStarted;
    private int _closed;
    private Thread? _rxThread;
    private Action<TcpAddress, ushort, ReadOnlySpan<byte>>? _onPacket;
    private Action? _onClosed;
    private Exception? _rxError;
    private Exception? _cleanupError;

    private LinuxRawTcpSocket(int fd, ushort port, bool isIpv6, TcpAddress? localAddress, RstDropRule rstRule)
    {
        _fd = fd;
        _port = port;
        _isIpv6 = isIpv6;
        _localAddress = localAddress;
        _rstRule = rstRule;
    }

    public Exception? CleanupError => Volatile.Read(ref _cleanupError);
    public Exception? ReceiveError => Volatile.Read(ref _rxError);
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public static LinuxRawTcpSocket Open(ushort port, Ipv4Address? localAddress = null) =>
        OpenCore(port, isIpv6: false, localAddress is Ipv4Address address ? TcpAddress.From(address) : null);

    /// <summary>Opens the AF_INET6 raw TCP socket for an IPv6 datagram endpoint or listener.</summary>
    public static LinuxRawTcpSocket Open6(ushort port, Ipv6Address? localAddress = null) =>
        OpenCore(port, isIpv6: true, localAddress is Ipv6Address address ? TcpAddress.From(address) : null);

    private static LinuxRawTcpSocket OpenCore(ushort port, bool isIpv6, TcpAddress? localAddress)
    {
        FakeTcpPlatform.EnsureLinuxSupported("fake-TCP raw socket");
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");

        int domain = isIpv6 ? Libc.AF_INET6 : Libc.AF_INET;
        string domainName = isIpv6 ? "AF_INET6" : "AF_INET";
        int fd = Libc.Socket(domain, Libc.SOCK_RAW | Libc.SOCK_CLOEXEC, Libc.IPPROTO_TCP);
        if (fd < 0)
        {
            int errno = Marshal.GetLastPInvokeError();
            throw new IOException(
                $"socket({domainName}, SOCK_RAW, IPPROTO_TCP) failed: errno {errno} ({new Win32Exception(errno).Message}); " +
                "fake-TCP needs root or CAP_NET_RAW");
        }

        try
        {
            int one = 1;
            if (isIpv6)
            {
                // IPv6_HDRINCL: the codec supplies the complete 40-byte IPv6 header and segment.
                // IPv6_CHECKSUM is deliberately not set: our codec computes the pseudo-header
                // checksum on send and TryParse verifies it on receive.
                if (Libc.SetSockOpt(fd, Libc.IPPROTO_IPV6, Libc.IPV6_HDRINCL, &one, (uint)sizeof(int)) != 0)
                    throw SocketError("setsockopt(IPV6_HDRINCL)", Marshal.GetLastPInvokeError());
                if (Libc.SetSockOpt(fd, Libc.IPPROTO_IPV6, Libc.IPV6_RECVPKTINFO, &one, (uint)sizeof(int)) != 0)
                    throw SocketError("setsockopt(IPV6_RECVPKTINFO)", Marshal.GetLastPInvokeError());
            }
            else if (Libc.SetSockOpt(fd, Libc.IPPROTO_IP, Libc.IP_HDRINCL, &one, (uint)sizeof(int)) != 0)
            {
                throw SocketError("setsockopt(IP_HDRINCL)", Marshal.GetLastPInvokeError());
            }
            TimeVal timeout = new() { Seconds = 0, Microseconds = ReceiveTimeoutMicroseconds };
            if (Libc.SetSockOpt(fd, Libc.SOL_SOCKET, Libc.SO_RCVTIMEO, &timeout, (uint)sizeof(TimeVal)) != 0)
                throw SocketError("setsockopt(SO_RCVTIMEO)", Marshal.GetLastPInvokeError());
            SockFilter[] filter = isIpv6 ? BpfFilter.BuildPortFilter6(port) : BpfFilter.BuildPortFilter(port);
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
            rstRule = RstDropRule.Acquire(port, isIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, ProcessCommandRunner.Instance);
        }
        catch
        {
            _ = Libc.Close(fd);
            throw;
        }
        return new LinuxRawTcpSocket(fd, port, isIpv6, localAddress, rstRule);
    }

    public void Start(Action<Ipv4Address, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed)
    {
        EnsureFamily(isIpv6: false);
        StartCore((address, sourcePort, raw) => onPacket(address.AsIpv4, sourcePort, raw), onClosed);
    }

    void IRawTcpSocket6.Start(Action<Ipv6Address, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed)
    {
        EnsureFamily(isIpv6: true);
        StartCore((address, sourcePort, raw) => onPacket(address.AsIpv6, sourcePort, raw), onClosed);
    }

    private void StartCore(Action<TcpAddress, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed)
    {
        lock (_gate)
        {
            if (_rxThread is not null)
                throw new InvalidOperationException("the raw socket has already started");
            if (Volatile.Read(ref _closed) != 0)
                throw new IOException("fake-TCP raw socket is closed");
            _onPacket = onPacket;
            _onClosed = onClosed;
            ThreadStart loop = _isIpv6 ? ReceiveLoop6 : ReceiveLoop4;
            _rxThread = new Thread(loop)
            {
                IsBackground = true,
                Name = "FakeTcpRawRx:" + _port,
            };
            _rxThread.Start();
        }
    }

    public void Send(ReadOnlySpan<byte> packet, Ipv4Address destination)
    {
        EnsureFamily(isIpv6: false);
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

    void IRawTcpSocket6.Send(ReadOnlySpan<byte> packet, Ipv6Address destination)
    {
        EnsureFamily(isIpv6: true);
        if (packet.Length < Ipv6Tcp.HeaderOverhead || packet.Length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(packet), "not a complete IPv6/TCP packet");
        if ((packet[0] >> 4) != 6)
            throw new ArgumentException("the packet is not IPv6", nameof(packet));
        // For an AF_INET6 raw IPPROTO_TCP socket Linux treats a non-zero sin6_port as the
        // protocol selector (it must be 0 or 6), so leave it zero; the TCP ports are in the packet.
        SockAddrIn6 address = SockAddrIn6.For(destination, 0);
        fixed (byte* pointer = packet)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _closed) != 0 || _fd < 0)
                    throw new IOException("fake-TCP raw socket is closed");
                nint sent = Libc.SendTo6(_fd, pointer, (nuint)packet.Length, 0, &address, (uint)sizeof(SockAddrIn6));
                if (sent < 0)
                    throw SocketError($"sendto({destination})", Marshal.GetLastPInvokeError());
                if (sent != packet.Length)
                    throw new IOException($"sendto({destination}) wrote {sent} of {packet.Length} bytes");
            }
        }
    }

    private void EnsureFamily(bool isIpv6)
    {
        if (_isIpv6 != isIpv6)
            throw new InvalidOperationException(_isIpv6
                ? "this raw socket carries IPv6; use the IPv6 send/receive API"
                : "this raw socket carries IPv4; use the IPv4 send/receive API");
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0)
            return;
        Volatile.Write(ref _closed, 1);

        Thread? receiver = _rxThread;
        if (receiver is not null && receiver != Thread.CurrentThread)
        {
            // Wake a blocked receive. The receive loop owns closing the descriptor, so no
            // send can race close() and land on a reused descriptor number.
            lock (_gate)
            {
                if (_fd >= 0)
                    _ = Libc.Shutdown(_fd, Libc.SHUT_RDWR);
            }
            if (!receiver.Join(TimeSpan.FromSeconds(5)))
            {
                // Last resort; the loop's SO_RCVTIMEO is 200 ms so this is not expected.
                CloseDescriptor();
            }
        }
        else
        {
            // A socket that was opened for capability probing (or abandoned before Start)
            // has no receiver to own the descriptor, so release it here.
            CloseDescriptor();
        }

        CleanupRule();
        try { _onClosed?.Invoke(); } catch (Exception) { }
    }

    public void Dispose() => Close();

    private const int Ipv4HeaderLengthForSend = 20;

    private void ReceiveLoop4()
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
                    if (_localAddress is TcpAddress localAddress && !TcpAddress.From(segment.DestinationAddress).Equals(localAddress))
                        continue;
                    Action<TcpAddress, ushort, ReadOnlySpan<byte>>? handler = _onPacket;
                    if (handler is null)
                        continue;
                    try
                    {
                        handler(TcpAddress.From(segment.SourceAddress), segment.SourcePort, raw);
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

    /// <summary>
    /// Linux AF_INET6 raw TCP sockets deliver the TCP segment without its IPv6 header.
    /// recvmsg supplies the source in sockaddr_in6 and the destination via an IPV6_PKTINFO
    /// control message; a synthetic fixed header restores the wire view for the codec and
    /// callback. The TCP checksum stays unchanged and is verified over the restored header.
    /// </summary>
    private void ReceiveLoop6()
    {
        byte[] buffer = GC.AllocateArray<byte>(Ipv6ReceiveBufferLength, pinned: true);
        byte[] control = GC.AllocateArray<byte>(64, pinned: true);
        Exception? fatal = null;
        try
        {
            fixed (byte* pointer = buffer)
            fixed (byte* controlPointer = control)
            {
                while (Volatile.Read(ref _closed) == 0)
                {
                    int fd = _fd;
                    if (fd < 0)
                        break;
                    new Span<byte>(controlPointer, control.Length).Clear();
                    SockAddrIn6 from = default;
                    IoVector vector = new()
                    {
                        Base = pointer + Ipv6Tcp.HeaderOverhead,
                        Length = (nuint)(Ipv6ReceiveBufferLength - Ipv6Tcp.HeaderOverhead),
                    };
                    MsgHdr message = new()
                    {
                        Name = &from,
                        NameLength = (uint)sizeof(SockAddrIn6),
                        Vectors = &vector,
                        VectorCount = 1,
                        Control = controlPointer,
                        ControlLength = (nuint)control.Length,
                        Flags = 0,
                    };
                    nint received = Libc.RecvMsg(fd, &message, 0);
                    if (received < 0)
                    {
                        int errno = Marshal.GetLastPInvokeError();
                        if (errno == Libc.EINTR || errno == Libc.EAGAIN)
                            continue;
                        if (Volatile.Read(ref _closed) != 0)
                            break;
                        fatal = SocketError("recvmsg", errno);
                        Volatile.Write(ref _rxError, fatal);
                        break;
                    }
                    if (received == 0 || (message.Flags & Libc.MSG_TRUNC) != 0)
                        continue;
                    if (received > ushort.MaxValue || message.NameLength < (uint)sizeof(SockAddrIn6) || from.Family != Libc.AF_INET6)
                        continue;
                    if (!TryGetPktInfoDestination(controlPointer, (int)message.ControlLength, out Ipv6Address destinationAddress))
                        continue;
                    byte* fromAddress = from.Address;
                    Ipv6Address sourceAddress = Ipv6Address.FromBytes(new ReadOnlySpan<byte>(fromAddress, 16));

                    buffer[0] = 0x60;
                    buffer[1] = 0;
                    buffer[2] = 0;
                    buffer[3] = 0;
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(4, 2), (ushort)received);
                    buffer[6] = Libc.IPPROTO_TCP;
                    buffer[7] = 64; // synthetic hop limit; not present on the wire in the received API
                    sourceAddress.WriteTo(buffer.AsSpan(8, 16));
                    destinationAddress.WriteTo(buffer.AsSpan(24, 16));

                    ReadOnlySpan<byte> raw = new(pointer, Ipv6Tcp.HeaderOverhead + (int)received);
                    if (!Ipv6Tcp.TryParse(raw, out ParsedIpv6TcpPacket segment, out _))
                        continue;
                    if (segment.DestinationPort != _port)
                        continue;
                    if (_localAddress is TcpAddress localAddress && !TcpAddress.From(segment.DestinationAddress).Equals(localAddress))
                        continue;
                    Action<TcpAddress, ushort, ReadOnlySpan<byte>>? handler = _onPacket;
                    if (handler is null)
                        continue;
                    try
                    {
                        handler(TcpAddress.From(segment.SourceAddress), segment.SourcePort, raw);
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

    private static bool TryGetPktInfoDestination(byte* control, int length, out Ipv6Address destination)
    {
        destination = default;
        int offset = 0;
        while (offset + sizeof(CmsgHdr) <= length)
        {
            byte* current = control + offset;
            CmsgHdr header = *(CmsgHdr*)current;
            nuint rawLength = header.Length;
            if (rawLength < (nuint)sizeof(CmsgHdr) || rawLength > (nuint)(length - offset))
                break;
            int cmsgLength = (int)rawLength;
            if (header.Level == Libc.IPPROTO_IPV6 && header.Type == Libc.IPV6_PKTINFO &&
                cmsgLength >= sizeof(CmsgHdr) + 16)
            {
                destination = Ipv6Address.FromBytes(new ReadOnlySpan<byte>(current + sizeof(CmsgHdr), 16));
                return true;
            }
            int step = (cmsgLength + 7) & ~7;
            if (step <= 0 || step > length - offset)
                break;
            offset += step;
        }
        return false;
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
