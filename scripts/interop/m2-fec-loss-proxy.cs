using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

// Local-only UDP loss injector for the M2 FEC interop proof. It never decrypts
// traffic: the single dropped datagram is selected by direction and exact wire
// length after both peers have completed their handshake and the harness has
// explicitly armed the proxy. Every post-handshake packet is logged by length.
public static class M2FecLossProxy
{
    private static bool _established;
    private static bool _armed;
    private static bool _armAfterHandshake;
    private static bool _dropped;
    private static string _dropDirection = "";
    private static int _dropLength;
    private static int _clientPostPackets;
    private static int _serverPostPackets;
    private static long _clientPostBytes;
    private static long _serverPostBytes;
    private static int _forwardedClient;
    private static int _forwardedServer;
    private static int _clientExactLength;
    private static int _serverExactLength;
    private static readonly SortedDictionary<int, int> ClientForwardedLengths = new SortedDictionary<int, int>();
    private static readonly SortedDictionary<int, int> ServerForwardedLengths = new SortedDictionary<int, int>();
    private static IPEndPoint _clientEp;

    private static void Log(string line)
    {
        Console.Out.WriteLine(line);
        Console.Out.Flush();
    }

    private static string Bool(bool value)
    {
        return value ? "true" : "false";
    }

    private static IPEndPoint ParseEndpoint(string value, string name)
    {
        int colon = value.LastIndexOf(':');
        if (colon <= 0 || colon == value.Length - 1)
            throw new ArgumentException(name + " expects HOST:PORT, got '" + value + "'");
        string host = value.Substring(0, colon).Trim('[', ']');
        int port = int.Parse(value.Substring(colon + 1));
        if (port < 0 || port > 65535)
            throw new ArgumentException(name + " port out of range: " + port);
        IPAddress address = IPAddress.Parse(host);
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException(name + " must be an IPv4 address");
        return new IPEndPoint(address, port);
    }

    private static uint FirstUInt32(byte[] buffer)
    {
        return ((uint)buffer[0] << 24) | ((uint)buffer[1] << 16) | ((uint)buffer[2] << 8) | buffer[3];
    }

    private static void CountLength(SortedDictionary<int, int> counts, int length)
    {
        int current;
        counts.TryGetValue(length, out current);
        counts[length] = current + 1;
    }

    private static string FormatLengths(SortedDictionary<int, int> counts)
    {
        if (counts.Count == 0) return "none";
        StringBuilder builder = new StringBuilder();
        foreach (KeyValuePair<int, int> item in counts)
        {
            if (builder.Length > 0) builder.Append(',');
            builder.Append(item.Key).Append(':').Append(item.Value);
        }
        return builder.ToString();
    }

    private static bool SendTo(Socket socket, byte[] buffer, int length, IPEndPoint destination, string direction, string stage)
    {
        try
        {
            socket.SendTo(buffer, 0, length, SocketFlags.None, destination);
            return true;
        }
        catch (SocketException ex)
        {
            Log("socket-error direction=" + direction + " stage=" + stage + " code=" + ex.SocketErrorCode + " message=" + ex.Message.Replace(' ', '_'));
            return false;
        }
    }

    private static void ForwardPostHandshake(string direction, byte[] buffer, int length, Socket destinationSocket, IPEndPoint destinationEp)
    {
        if (direction == "c2s")
        {
            _clientPostPackets++;
            _clientPostBytes += length;
            if (length == _dropLength) _clientExactLength++;
        }
        else
        {
            _serverPostPackets++;
            _serverPostBytes += length;
            if (length == _dropLength) _serverExactLength++;
        }
        Log("wire direction=" + direction + " bytes=" + length);

        bool target = _armed && !_dropped && direction == _dropDirection && length == _dropLength;
        if (target)
        {
            _dropped = true;
            int ordinal = direction == "c2s" ? _clientExactLength : _serverExactLength;
            Log("drop-hit direction=" + direction + " bytes=" + length + " ordinal=" + ordinal);
            return;
        }

        if (!SendTo(destinationSocket, buffer, length, destinationEp, direction, "data")) return;
        if (direction == "c2s")
        {
            _forwardedClient++;
            CountLength(ClientForwardedLengths, length);
        }
        else
        {
            _forwardedServer++;
            CountLength(ServerForwardedLengths, length);
        }
        Log("forward direction=" + direction + " bytes=" + length);
    }

    private static void LogState(string token)
    {
        Log(string.Format("STATS token={0} established={1} armed={2} dropped={3} dropDirection={4} dropLength={5} clientPostPackets={6} serverPostPackets={7} clientPostBytes={8} serverPostBytes={9} forwardedClient={10} forwardedServer={11} clientExactLength={12} serverExactLength={13} clientFwdLengths={14} serverFwdLengths={15}",
            token, Bool(_established), Bool(_armed), Bool(_dropped), _dropDirection, _dropLength,
            _clientPostPackets, _serverPostPackets, _clientPostBytes, _serverPostBytes,
            _forwardedClient, _forwardedServer, _clientExactLength, _serverExactLength,
            FormatLengths(ClientForwardedLengths), FormatLengths(ServerForwardedLengths)));
    }

    private static bool HandleControl(string command, Socket clientSocket, Socket upstreamSocket, IPEndPoint upstreamEp)
    {
        string[] parts = command.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        Log("control command=" + parts[0]);
        switch (parts[0])
        {
            case "state":
                LogState(parts.Length > 1 ? parts[1] : "");
                return false;
            case "arm":
                // Manual arming is for diagnostics. The runner normally passes
                // --arm-after-handshake, which arms on the handshake response.
                _armed = true;
                Log("arm direction=" + _dropDirection + " length=" + _dropLength + " established=" + Bool(_established));
                return false;
            case "shutdown":
                Log("shutdown");
                return true;
            default:
                Log("control-unknown command=" + parts[0]);
                return false;
        }
    }

    public static int Run(string[] args)
    {
        string listen = null;
        string upstream = null;
        string control = null;
        string dropDirection = null;
        int dropLength = 0;
        try
        {
            foreach (string arg in args)
            {
                if (arg.StartsWith("--listen=", StringComparison.Ordinal)) listen = arg.Substring(9);
                else if (arg.StartsWith("--upstream=", StringComparison.Ordinal)) upstream = arg.Substring(11);
                else if (arg.StartsWith("--control=", StringComparison.Ordinal)) control = arg.Substring(10);
                else if (arg.StartsWith("--drop-direction=", StringComparison.Ordinal)) dropDirection = arg.Substring(17);
                else if (arg.StartsWith("--drop-length=", StringComparison.Ordinal)) dropLength = int.Parse(arg.Substring(14));
                else if (arg == "--arm-after-handshake") _armAfterHandshake = true;
                else
                {
                    Console.Error.WriteLine("m2-fec-loss-proxy: unknown argument " + arg);
                    return 2;
                }
            }
            if (listen == null || upstream == null)
            {
                Console.Error.WriteLine("m2-fec-loss-proxy: --listen=HOST:PORT and --upstream=HOST:PORT are required");
                return 2;
            }
            if (dropDirection != "c2s" && dropDirection != "s2c")
            {
                Console.Error.WriteLine("m2-fec-loss-proxy: --drop-direction must be c2s or s2c");
                return 2;
            }
            if (dropLength < 1 || dropLength > 65535)
            {
                Console.Error.WriteLine("m2-fec-loss-proxy: --drop-length must be in 1..65535");
                return 2;
            }
            _dropDirection = dropDirection;
            _dropLength = dropLength;
            IPEndPoint listenEp = ParseEndpoint(listen, "listen");
            IPEndPoint upstreamEp = ParseEndpoint(upstream, "upstream");
            IPEndPoint controlEp = control == null ? new IPEndPoint(IPAddress.Loopback, 0) : ParseEndpoint(control, "control");
            using (Socket clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (Socket upstreamSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (Socket controlSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                clientSocket.Bind(listenEp);
                upstreamSocket.Bind(new IPEndPoint(IPAddress.Any, 0));
                controlSocket.Bind(controlEp);
                Log("proxy-ready listen=" + clientSocket.LocalEndPoint + " upstream=" + upstreamSocket.LocalEndPoint + " target=" + upstreamEp + " control=" + controlSocket.LocalEndPoint + " dropDirection=" + _dropDirection + " dropLength=" + _dropLength + " armed=" + Bool(_armed) + " armAfterHandshake=" + Bool(_armAfterHandshake) + " pid=" + System.Diagnostics.Process.GetCurrentProcess().Id);
                byte[] buffer = new byte[65535];
                bool running = true;
                while (running)
                {
                    if (clientSocket.Poll(0, SelectMode.SelectRead))
                    {
                        try
                        {
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n = clientSocket.ReceiveFrom(buffer, ref from);
                            _clientEp = (IPEndPoint)from;
                            bool isInit = n >= 128 && FirstUInt32(buffer) == 0;
                            if (isInit)
                            {
                                Log("forward-init bytes=" + n + " from=" + from);
                                SendTo(upstreamSocket, buffer, n, upstreamEp, "c2s", "client-init");
                                continue;
                            }
                            if (_established)
                            {
                                ForwardPostHandshake("c2s", buffer, n, upstreamSocket, upstreamEp);
                                continue;
                            }
                            SendTo(upstreamSocket, buffer, n, upstreamEp, "c2s", "client-pre-established");
                        }
                        catch (SocketException ex)
                        {
                            Log("socket-error direction=c2s code=" + ex.SocketErrorCode + " message=" + ex.Message.Replace(' ', '_'));
                            Thread.Sleep(2);
                        }
                        continue;
                    }
                    if (upstreamSocket.Poll(0, SelectMode.SelectRead))
                    {
                        try
                        {
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n = upstreamSocket.ReceiveFrom(buffer, ref from);
                            bool isInit = n >= 128 && FirstUInt32(buffer) == 0;
                            if (!_established && n >= 128 && !isInit)
                            {
                                _established = true;
                                Log("established responseBytes=" + n + " from=" + from);
                                if (_armAfterHandshake && !_armed)
                                {
                                    _armed = true;
                                    Log("arm direction=" + _dropDirection + " length=" + _dropLength + " trigger=handshake");
                                }
                                if (_clientEp != null) SendTo(clientSocket, buffer, n, _clientEp, "s2c", "handshake-response");
                                continue;
                            }
                            if (_established)
                            {
                                if (_clientEp != null) ForwardPostHandshake("s2c", buffer, n, clientSocket, _clientEp);
                                continue;
                            }
                            if (_clientEp != null) SendTo(clientSocket, buffer, n, _clientEp, "s2c", "server-pre-established");
                        }
                        catch (SocketException ex)
                        {
                            Log("socket-error direction=s2c code=" + ex.SocketErrorCode + " message=" + ex.Message.Replace(' ', '_'));
                            Thread.Sleep(2);
                        }
                        continue;
                    }
                    if (controlSocket.Poll(0, SelectMode.SelectRead))
                    {
                        try
                        {
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            int n = controlSocket.ReceiveFrom(buffer, ref from);
                            string command = Encoding.UTF8.GetString(buffer, 0, n).Trim();
                            if (HandleControl(command, clientSocket, upstreamSocket, upstreamEp)) running = false;
                        }
                        catch (SocketException ex)
                        {
                            Log("socket-error direction=control code=" + ex.SocketErrorCode + " message=" + ex.Message.Replace(' ', '_'));
                            Thread.Sleep(2);
                        }
                        continue;
                    }
                    Thread.Sleep(1);
                }
            }
            Log("proxy-stopped established=" + Bool(_established) + " dropped=" + Bool(_dropped) + " clientPostPackets=" + _clientPostPackets + " serverPostPackets=" + _serverPostPackets);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("m2-fec-loss-proxy: " + ex.Message);
            return 1;
        }
    }
}
