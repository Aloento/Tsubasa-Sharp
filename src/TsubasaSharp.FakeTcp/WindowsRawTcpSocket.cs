using System.Buffers.Binary;
using System.ComponentModel;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Windows x64 raw IPv4/TCP and IPv6/TCP transport backed by the WinDivert 2.2.2 network layer.
/// A receive-only handle intercepts inbound and loopback packets for the local port; a
/// higher-priority send-only handle injects outbound packets to local and remote peers.
/// Captured packets are consumed rather than re-injected.
/// </summary>
internal sealed class WindowsRawTcpSocket : IRawTcpSocket, IRawTcpSocket6, IDisposable
{
    internal const short ReceivePriority = 0;
    internal const short SendPriority = 1;
    // IPv6 allows a 40-byte header plus a 65535-byte payload (65575 bytes total).
    private const int ReceiveBufferLength = Ipv6Tcp.Ipv6HeaderLength + ushort.MaxValue;
    private const int Ipv4HeaderLengthForSend = 20;

    private readonly object _gate = new();
    private readonly IWinDivertApi _api;
    private readonly ushort _port;
    private readonly bool _isIpv6;
    private readonly TcpAddress? _localAddress;

    private nint _receiveHandle;
    private nint _sendHandle;
    private int _closeStarted;
    private int _closed;
    private Thread? _rxThread;
    private Action<TcpAddress, ushort, ReadOnlySpan<byte>>? _onPacket;
    private Action? _onClosed;
    private Exception? _rxError;
    private Exception? _cleanupError;

    private WindowsRawTcpSocket(IWinDivertApi api, nint receiveHandle, nint sendHandle, ushort port, bool isIpv6, TcpAddress? localAddress)
    {
        _api = api;
        _receiveHandle = receiveHandle;
        _sendHandle = sendHandle;
        _port = port;
        _isIpv6 = isIpv6;
        _localAddress = localAddress;
    }

    public Exception? CleanupError => Volatile.Read(ref _cleanupError);
    public Exception? ReceiveError => Volatile.Read(ref _rxError);
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public static WindowsRawTcpSocket Open(ushort port, Ipv4Address? localAddress = null) =>
        Open(WinDivertApi.Instance, port, localAddress);

    internal static WindowsRawTcpSocket Open(IWinDivertApi api, ushort port, Ipv4Address? localAddress = null)
    {
        string filter = WinDivertFilter.Build(port, localAddress);
        return OpenCore(api, port, isIpv6: false, localAddress is Ipv4Address address ? TcpAddress.From(address) : null, filter);
    }

    /// <summary>Opens an IPv6/TCP WinDivert socket: receive filter scoped by IPv6 destination and port.</summary>
    public static WindowsRawTcpSocket Open6(ushort port, Ipv6Address? localAddress = null) =>
        Open6(WinDivertApi.Instance, port, localAddress);

    internal static WindowsRawTcpSocket Open6(IWinDivertApi api, ushort port, Ipv6Address? localAddress = null)
    {
        string filter = WinDivertFilter.Build6(port, localAddress);
        return OpenCore(api, port, isIpv6: true, localAddress is Ipv6Address address ? TcpAddress.From(address) : null, filter);
    }

    private static WindowsRawTcpSocket OpenCore(IWinDivertApi api, ushort port, bool isIpv6, TcpAddress? localAddress, string filter)
    {
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        nint receiveHandle = OpenHandle(api, filter, ReceivePriority, WinDivertNative.FlagReceiveOnly, "receive/RST filter");
        try
        {
            nint sendHandle = OpenHandle(api, "false", SendPriority, WinDivertNative.FlagSendOnly, "packet injection");
            return new WindowsRawTcpSocket(api, receiveHandle, sendHandle, port, isIpv6, localAddress);
        }
        catch
        {
            try { _ = api.Close(receiveHandle); } catch (Exception) { }
            throw;
        }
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
            _rxThread = new Thread(ReceiveLoop)
            {
                IsBackground = true,
                Name = "FakeTcpWinDivertRx:" + _port,
            };
            _rxThread.Start();
        }
    }

    public void Send(ReadOnlySpan<byte> packet, Ipv4Address destination)
    {
        EnsureFamily(isIpv6: false);
        SendCore(packet);
    }

    void IRawTcpSocket6.Send(ReadOnlySpan<byte> packet, Ipv6Address destination)
    {
        EnsureFamily(isIpv6: true);
        SendCore(packet);
    }

    private void EnsureFamily(bool isIpv6)
    {
        if (_isIpv6 != isIpv6)
            throw new InvalidOperationException(_isIpv6
                ? "this raw socket carries IPv6; use the IPv6 send/receive API"
                : "this raw socket carries IPv4; use the IPv4 send/receive API");
    }

    private void SendCore(ReadOnlySpan<byte> packet)
    {
        if (_isIpv6)
        {
            if (packet.Length < Ipv6Tcp.HeaderOverhead || packet.Length > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(packet), "not a complete IPv6/TCP packet");
            if ((packet[0] >> 4) != 6)
                throw new ArgumentException("the packet is not IPv6", nameof(packet));
        }
        else if (packet.Length < Ipv4HeaderLengthForSend || packet.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), "not a complete IPv4 packet");
        }

        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0 || _sendHandle == 0)
                throw new IOException("fake-TCP raw socket is closed");
            WinDivertAddress address = _isIpv6
                ? WinDivertAddress.ForOutboundInjection6()
                : WinDivertAddress.ForOutboundInjection();
            if (!_api.Send(_sendHandle, packet, out int sent, ref address))
            {
                int error = _api.LastError;
                throw new IOException($"WinDivertSend failed with Win32 error {error} ({new Win32Exception(error).Message}).");
            }
            if (sent != packet.Length)
                throw new IOException($"WinDivertSend injected {sent} of {packet.Length} bytes.");
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closeStarted, 1) != 0)
            return;
        Volatile.Write(ref _closed, 1);

        Thread? receiver = Volatile.Read(ref _rxThread);
        if (receiver is not null && receiver != Thread.CurrentThread)
        {
            nint receiveHandle;
            lock (_gate)
                receiveHandle = _receiveHandle;
            if (receiveHandle != 0)
            {
                try { _ = _api.Shutdown(receiveHandle, WinDivertNative.ShutdownReceive); } catch (Exception) { }
            }
            _ = receiver.Join(TimeSpan.FromSeconds(5));
        }

        CleanupHandles();
        try { _onClosed?.Invoke(); } catch (Exception) { }
    }

    public void Dispose() => Close();

    private void ReceiveLoop()
    {
        byte[] buffer = GC.AllocateArray<byte>(ReceiveBufferLength, pinned: true);
        bool failed = false;
        try
        {
            while (Volatile.Read(ref _closed) == 0)
            {
                nint handle = _receiveHandle;
                if (handle == 0)
                    break;

                bool receivedOk;
                int received;
                WinDivertAddress address;
                try
                {
                    receivedOk = _api.Receive(handle, buffer, out received, out address);
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref _closed) != 0)
                        break;
                    failed = true;
                    Volatile.Write(ref _rxError, new IOException("WinDivertRecv failed: " + ex.Message, ex));
                    break;
                }
                if (!receivedOk)
                {
                    int error = _api.LastError;
                    if (Volatile.Read(ref _closed) != 0)
                        break;
                    failed = true;
                    Volatile.Write(ref _rxError, new IOException(
                        $"WinDivertRecv failed with Win32 error {error} ({new Win32Exception(error).Message})."));
                    break;
                }
                if (received <= 0)
                    continue;

                Span<byte> raw = buffer.AsSpan(0, received);
                // Loopback packets captured after injection can have a valid-checksum flag
                // while still carrying incomplete checksum fields. Repair by parsing the
                // packet contents, never by trusting the offload metadata alone.
                CompleteCapturedChecksums(raw);
                TcpAddress sourceAddress;
                ushort sourcePort;
                TcpAddress destinationAddress;
                ushort destinationPort;
                if (_isIpv6)
                {
                    if (!Ipv6Tcp.TryParse(raw, out ParsedIpv6TcpPacket segment6, out _))
                        continue;
                    sourceAddress = TcpAddress.From(segment6.SourceAddress);
                    sourcePort = segment6.SourcePort;
                    destinationAddress = TcpAddress.From(segment6.DestinationAddress);
                    destinationPort = segment6.DestinationPort;
                }
                else
                {
                    if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment4, out _))
                        continue;
                    sourceAddress = TcpAddress.From(segment4.SourceAddress);
                    sourcePort = segment4.SourcePort;
                    destinationAddress = TcpAddress.From(segment4.DestinationAddress);
                    destinationPort = segment4.DestinationPort;
                }
                if (destinationPort != _port)
                    continue;
                if (_localAddress is TcpAddress localAddress && !destinationAddress.Equals(localAddress))
                    continue;
                Action<TcpAddress, ushort, ReadOnlySpan<byte>>? handler = _onPacket;
                if (handler is null)
                    continue;
                try
                {
                    handler(sourceAddress, sourcePort, raw);
                }
                catch (Exception)
                {
                    // A bad packet or callback must never stop the receive loop.
                }
            }
        }
        finally
        {
            if (failed && Interlocked.Exchange(ref _closeStarted, 1) == 0)
            {
                Volatile.Write(ref _closed, 1);
                CleanupHandles();
                try { _onClosed?.Invoke(); } catch (Exception) { }
            }
        }
    }

    private void CleanupHandles()
    {
        lock (_gate)
        {
            nint receiveHandle = _receiveHandle;
            nint sendHandle = _sendHandle;
            _receiveHandle = 0;
            _sendHandle = 0;
            CloseHandle(receiveHandle, "receive handle");
            CloseHandle(sendHandle, "send handle");
        }
    }

    private void CloseHandle(nint handle, string role)
    {
        if (handle == 0)
            return;
        try
        {
            if (_api.Close(handle))
                return;
            int error = _api.LastError;
            Volatile.Write(ref _cleanupError, new IOException(
                $"WinDivertClose for the {role} failed with Win32 error {error} ({new Win32Exception(error).Message})."));
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _cleanupError, ex);
        }
    }

    /// <summary>
    /// Recompute the IPv4 and TCP checksum fields in the private receive buffer before parsing.
    /// Packets with checksum offload can carry incomplete checksum fields even when WinDivert's
    /// address flags mark them valid; loopback packet injection can exhibit the same behavior.
    /// The consumed packet is repaired in place and is never re-injected.
    /// </summary>
    private static void CompleteCapturedChecksums(Span<byte> packet)
    {
        if (packet.Length == 0)
            return;
        if ((packet[0] >> 4) == 6)
        {
            CompleteCapturedIpv6Checksums(packet);
            return;
        }
        if (packet.Length < Ipv4HeaderLengthForSend || (packet[0] >> 4) != 4 || packet[9] != 6)
            return;
        int ipHeaderLength = (packet[0] & 0x0F) * 4;
        if (ipHeaderLength < Ipv4HeaderLengthForSend || packet.Length < ipHeaderLength + 20)
            return;
        int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (totalLength < ipHeaderLength + 20 || totalLength > packet.Length)
            return;
        Span<byte> tcp = packet.Slice(ipHeaderLength, totalLength - ipHeaderLength);
        int tcpHeaderLength = (tcp[12] >> 4) * 4;
        if (tcpHeaderLength < 20 || tcpHeaderLength > tcp.Length)
            return;

        packet[10] = 0;
        packet[11] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(packet[10..], Ipv4Tcp.InternetChecksum(packet[..ipHeaderLength]));

        Ipv4Address source = new(packet[12], packet[13], packet[14], packet[15]);
        Ipv4Address destination = new(packet[16], packet[17], packet[18], packet[19]);
        tcp[16] = 0;
        tcp[17] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(tcp[16..], Ipv4Tcp.TcpChecksum(source, destination, tcp));
    }

    /// <summary>
    /// Recomputes the TCP checksum for a captured IPv6 packet using the IPv6 pseudo-header.
    /// IPv6 has no header checksum, and the consumed packet is never re-injected.
    /// </summary>
    private static void CompleteCapturedIpv6Checksums(Span<byte> packet)
    {
        if (packet.Length < Ipv6Tcp.HeaderOverhead || packet[6] != 6)
            return;
        int payloadLength = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        if (payloadLength < 20 || 40 + payloadLength > packet.Length)
            return;
        Span<byte> tcp = packet.Slice(40, payloadLength);
        int tcpHeaderLength = (tcp[12] >> 4) * 4;
        if (tcpHeaderLength < 20 || tcpHeaderLength > tcp.Length)
            return;

        Ipv6Address source = Ipv6Address.FromBytes(packet.Slice(8, 16));
        Ipv6Address destination = Ipv6Address.FromBytes(packet.Slice(24, 16));
        tcp[16] = 0;
        tcp[17] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(tcp[16..], Ipv6Tcp.TcpChecksum(source, destination, tcp));
    }

    private static nint OpenHandle(IWinDivertApi api, string filter, short priority, ulong flags, string role)
    {
        nint handle;
        try
        {
            handle = api.Open(filter, priority, flags);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new IOException(
                "Could not load WinDivert.dll. WinDivert 2.2.2 x64 requires WinDivert.dll and WinDivert64.sys next to the executable.", ex);
        }

        if (handle != 0 && handle != WinDivertNative.InvalidHandleValue)
            return handle;

        int error = api.LastError;
        string guidance = error switch
        {
            5 => "access denied: run the process elevated as Administrator so WinDivert can install or open its signed driver.",
            87 => "the filter, layer, priority, or flags were rejected.",
            _ => "WinDivert could not install or open its signed driver.",
        };
        throw new IOException(
            $"WinDivertOpen for {role} failed with Win32 error {error} ({new Win32Exception(error).Message}). " +
            guidance + " WinDivert 2.2.2 x64 requires WinDivert.dll and WinDivert64.sys next to the executable.");
    }
}
