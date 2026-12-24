using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

// Local loopback reorder injector. Opaque to the tunnel: it forwards both
// directions except for one explicitly armed batch of large datagrams in the
// selected direction. The batch arrives as 0,1,2,...,N-1 on the listener and
// leaves as 1,2,...,N-1,0 so the receiver sees a missing head datagram and must
// hold everything behind it until the head arrives.
public static class M2ReorderProxy
{
    private static readonly List<byte[]> Held = new List<byte[]>();
    private static bool _established;
    private static bool _armed;
    private static bool _armAfterHandshake;
    private static string _direction = "c2s";
    private static int _batch = 3;
    private static int _minBytes = 1;
    private static int _clientPostPackets;
    private static int _serverPostPackets;
    private static int _ignoredSmall;
    private static int _heldPackets;
    private static int _releasedPackets;
    private static int _batches;
    private static IPEndPoint _clientEp;

    private static void Log(string line)
    {
        Console.Out.WriteLine(line);
        Console.Out.Flush();
    }

    private static string Bool(bool value) { return value ? "true" : "false"; }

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

    private static void SendHeld(int index, int position, Socket destination, IPEndPoint destinationEp)
    {
        byte[] payload = Held[index];
        Log("release direction=" + _direction + " ordinal=" + (index + 1) + "/" + _batch + " position=" + (position + 1) + " bytes=" + payload.Length + " reordered=true");
        if (SendTo(destination, payload, payload.Length, destinationEp, _direction, "reordered"))
            _releasedPackets++;
    }

    private static void ReleaseBatch(Socket destination, IPEndPoint destinationEp)
    {
        _armed = false;
        _batches++;
        Log("reorder-batch direction=" + _direction + " size=" + Held.Count + " order=1.." + (Held.Count - 1) + ",0");
        for (int i = 1; i < Held.Count; i++) SendHeld(i, i - 1, destination, destinationEp);
        SendHeld(0, Held.Count - 1, destination, destinationEp);
        Held.Clear();
    }

    private static void ForwardTarget(string direction, byte[] buffer, int n, Socket destination, IPEndPoint destinationEp)
    {
        if (direction == "c2s") _clientPostPackets++;
        else _serverPostPackets++;
        Log("wire direction=" + direction + " bytes=" + n);
        if (_armed && direction == _direction)
        {
            if (n < _minBytes)
            {
                _ignoredSmall++;
                Log("forward direction=" + direction + " bytes=" + n + " stage=below-min-bytes");
                SendTo(destination, buffer, n, destinationEp, direction, "below-min-bytes");
                return;
            }
            byte[] copy = new byte[n];
            Buffer.BlockCopy(buffer, 0, copy, 0, n);
            Held.Add(copy);
            _heldPackets++;
            Log("hold direction=" + direction + " ordinal=" + Held.Count + "/" + _batch + " bytes=" + n);
            if (Held.Count >= _batch) ReleaseBatch(destination, destinationEp);
            return;
        }
        Log("forward direction=" + direction + " bytes=" + n + " stage=normal");
        SendTo(destination, buffer, n, destinationEp, direction, "normal");
    }

    private static void LogState(string token)
    {
        Log(string.Format("STATS token={0} established={1} armed={2} direction={3} batch={4} minBytes={5} held={6} batches={7} heldPackets={8} releasedPackets={9} ignoredSmall={10} clientPostPackets={11} serverPostPackets={12}",
            token, Bool(_established), Bool(_armed), _direction, _batch, _minBytes, Held.Count, _batches, _heldPackets, _releasedPackets, _ignoredSmall, _clientPostPackets, _serverPostPackets));
    }

    private static bool HandleControl(string command)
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
                Held.Clear();
                _armed = true;
                _batches = 0;
                _heldPackets = 0;
                _releasedPackets = 0;
                _ignoredSmall = 0;
                Log("arm direction=" + _direction + " batch=" + _batch + " minBytes=" + _minBytes + " established=" + Bool(_established) + " token=" + (parts.Length > 1 ? parts[1] : ""));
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
        try
        {
            foreach (string arg in args)
            {
                if (arg.StartsWith("--listen=", StringComparison.Ordinal)) listen = arg.Substring(9);
                else if (arg.StartsWith("--upstream=", StringComparison.Ordinal)) upstream = arg.Substring(11);
                else if (arg.StartsWith("--control=", StringComparison.Ordinal)) control = arg.Substring(10);
                else if (arg.StartsWith("--direction=", StringComparison.Ordinal)) _direction = arg.Substring(12);
                else if (arg.StartsWith("--batch=", StringComparison.Ordinal)) _batch = int.Parse(arg.Substring(8));
                else if (arg.StartsWith("--min-bytes=", StringComparison.Ordinal)) _minBytes = int.Parse(arg.Substring(12));
                else if (arg == "--arm-after-handshake") _armAfterHandshake = true;
                else
                {
                    Console.Error.WriteLine("m2-reorder-proxy: unknown argument " + arg);
                    return 2;
                }
            }
            if (listen == null || upstream == null)
            {
                Console.Error.WriteLine("m2-reorder-proxy: --listen=HOST:PORT and --upstream=HOST:PORT are required");
                return 2;
            }
            if (_direction != "c2s" && _direction != "s2c")
            {
                Console.Error.WriteLine("m2-reorder-proxy: --direction must be c2s or s2c");
                return 2;
            }
            if (_batch < 2 || _batch > 64)
            {
                Console.Error.WriteLine("m2-reorder-proxy: --batch must be in 2..64");
                return 2;
            }
            if (_minBytes < 1 || _minBytes > 65535)
            {
                Console.Error.WriteLine("m2-reorder-proxy: --min-bytes must be in 1..65535");
                return 2;
            }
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
                Log("proxy-ready listen=" + clientSocket.LocalEndPoint + " upstream=" + upstreamSocket.LocalEndPoint + " target=" + upstreamEp + " control=" + controlSocket.LocalEndPoint + " direction=" + _direction + " batch=" + _batch + " minBytes=" + _minBytes + " armAfterHandshake=" + Bool(_armAfterHandshake) + " pid=" + System.Diagnostics.Process.GetCurrentProcess().Id);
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
                                ForwardTarget("c2s", buffer, n, upstreamSocket, upstreamEp);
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
                                if (_armAfterHandshake)
                                {
                                    Held.Clear();
                                    _armed = true;
                                    _batches = 0; _heldPackets = 0; _releasedPackets = 0; _ignoredSmall = 0;
                                    Log("arm direction=" + _direction + " batch=" + _batch + " minBytes=" + _minBytes + " trigger=handshake");
                                }
                                if (_clientEp != null) SendTo(clientSocket, buffer, n, _clientEp, "s2c", "handshake-response");
                                continue;
                            }
                            if (_established)
                            {
                                if (_clientEp != null) ForwardTarget("s2c", buffer, n, clientSocket, _clientEp);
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
                            if (HandleControl(command)) running = false;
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
            Log("proxy-stopped batches=" + _batches + " heldPackets=" + _heldPackets + " releasedPackets=" + _releasedPackets);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("m2-reorder-proxy: " + ex.Message);
            return 1;
        }
    }
}