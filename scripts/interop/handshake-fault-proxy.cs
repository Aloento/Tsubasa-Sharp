using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

// Local-only UDP fault injector used by run-handshake-negative.ps1. It never decrypts
// traffic: drop and replay decisions are based on datagram length and direction.
public static class HandshakeFaultProxy
{
    private static readonly HashSet<string> ForwardedInitEphs = new HashSet<string>(StringComparer.Ordinal);
    private static bool _dropFirstInit;
    private static bool _dropFirstResponse;
    private static bool _initDropped;
    private static bool _responseDropped;
    private static bool _established;
    private static int _forwardedInits;
    private static int _forwardedResponses;
    private static int _clientPackets;
    private static int _serverPackets;
    private static int _replayClient;
    private static int _replayServer;
    private static byte[] _clientData;
    private static byte[] _serverData;
    private static IPEndPoint _clientEp;

    private static void Log(string line)
    {
        Console.Out.WriteLine(line);
        Console.Out.Flush();
    }

    private static IPEndPoint ParseEndpoint(string value, string name)
    {
        int colon = value.LastIndexOf(':');
        if (colon <= 0 || colon == value.Length - 1) throw new ArgumentException(name + " expects HOST:PORT, got '" + value + "'");
        string host = value.Substring(0, colon).Trim('[', ']');
        int port = int.Parse(value.Substring(colon + 1));
        if (port < 0 || port > 65535) throw new ArgumentException(name + " port out of range: " + port);
        IPAddress address = IPAddress.Parse(host);
        if (address.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException(name + " must be an IPv4 address");
        return new IPEndPoint(address, port);
    }

    private static uint FirstUInt32(byte[] buffer)
    {
        return ((uint)buffer[0] << 24) | ((uint)buffer[1] << 16) | ((uint)buffer[2] << 8) | buffer[3];
    }

    private static string InitFingerprint(byte[] buffer, int length)
    {
        if (length < 40) return "";
        StringBuilder sb = new StringBuilder(16);
        for (int i = 4; i < 12; i++) sb.Append(buffer[i].ToString("x2"));
        return sb.ToString();
    }

    private static byte[] CopyOf(byte[] buffer, int length)
    {
        byte[] copy = new byte[length];
        Array.Copy(buffer, 0, copy, 0, length);
        return copy;
    }

    private static void SendTo(Socket socket, byte[] buffer, int length, IPEndPoint destination, string stage)
    {
        try
        {
            socket.SendTo(buffer, 0, length, SocketFlags.None, destination);
        }
        catch (SocketException ex)
        {
            Log("socket-error stage=" + stage + " code=" + ex.SocketErrorCode + " message=" + ex.Message.Replace(' ', '_'));
        }
    }

    private static void LogState(string token)
    {
        Log(string.Format("STATS token={0} initDropped={1} responseDropped={2} established={3} forwardedInits={4} distinctForwardedInits={5} forwardedResponses={6} clientPackets={7} serverPackets={8} clientDataLen={9} serverDataLen={10} replayClient={11} replayServer={12}",
            token, _initDropped ? 1 : 0, _responseDropped ? 1 : 0, _established ? "true" : "false",
            _forwardedInits, ForwardedInitEphs.Count, _forwardedResponses, _clientPackets, _serverPackets,
            _clientData == null ? 0 : _clientData.Length, _serverData == null ? 0 : _serverData.Length, _replayClient, _replayServer));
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
            case "capture-next-client":
                // Let the harness arm capture after startup chatter, so the replayable
                // datagram is the encrypted application echo request, not a control frame.
                _clientData = null;
                Log("capture-next-client armed");
                return false;
            case "replay-client":
                if (_clientData == null || _clientEp == null)
                {
                    Log("replay-client-unavailable");
                    return false;
                }
                SendTo(upstreamSocket, _clientData, _clientData.Length, upstreamEp, "replay-client");
                _replayClient++;
                Log("replay-client bytes=" + _clientData.Length);
                return false;
            case "replay-server":
                if (_serverData == null || _clientEp == null)
                {
                    Log("replay-server-unavailable");
                    return false;
                }
                SendTo(clientSocket, _serverData, _serverData.Length, _clientEp, "replay-server");
                _replayServer++;
                Log("replay-server bytes=" + _serverData.Length);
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
                else if (arg == "--drop-first-init") _dropFirstInit = true;
                else if (arg == "--drop-first-response") _dropFirstResponse = true;
                else { Console.Error.WriteLine("handshake-fault-proxy: unknown argument " + arg); return 2; }
            }
            if (listen == null || upstream == null)
            {
                Console.Error.WriteLine("handshake-fault-proxy: --listen=HOST:PORT and --upstream=HOST:PORT are required");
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
                Log("proxy-ready listen=" + clientSocket.LocalEndPoint + " upstream=" + upstreamSocket.LocalEndPoint + " target=" + upstreamEp + " control=" + controlSocket.LocalEndPoint + " dropFirstInit=" + (_dropFirstInit ? "true" : "false") + " dropFirstResponse=" + (_dropFirstResponse ? "true" : "false") + " pid=" + System.Diagnostics.Process.GetCurrentProcess().Id);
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
                                if (_dropFirstInit && !_initDropped)
                                {
                                    _initDropped = true;
                                    Log("drop-init bytes=" + n + " ephC=" + InitFingerprint(buffer, n));
                                    continue;
                                }
                                if (!_established)
                                {
                                    _forwardedInits++;
                                    string fp = InitFingerprint(buffer, n);
                                    if (fp.Length > 0) ForwardedInitEphs.Add(fp);
                                    Log("forward-init bytes=" + n + " ephC=" + fp);
                                }
                                SendTo(upstreamSocket, buffer, n, upstreamEp, "client-init");
                                continue;
                            }
                            if (_established)
                            {
                                if (n >= 28)
                                {
                                    _clientPackets++;
                                    if (_clientData == null)
                                    {
                                        _clientData = CopyOf(buffer, n);
                                        Log("capture-client-data bytes=" + n);
                                    }
                                }
                            }
                            SendTo(upstreamSocket, buffer, n, upstreamEp, "client-data");
                        }
                        catch (SocketException ex)
                        {
                            Log("socket-error side=client code=" + ex.SocketErrorCode + " message=" + ex.Message.Replace(' ', '_'));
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
                                if (_dropFirstResponse && !_responseDropped)
                                {
                                    _responseDropped = true;
                                    Log("drop-response bytes=" + n + " from=" + from);
                                    continue;
                                }
                                _forwardedResponses++;
                                _established = true;
                                Log("forward-response bytes=" + n + " from=" + from);
                                Log("established");
                                SendTo(clientSocket, buffer, n, _clientEp, "server-response");
                                continue;
                            }
                            if (_established)
                            {
                                if (n >= 28)
                                {
                                    _serverPackets++;
                                    if (_serverData == null)
                                    {
                                        _serverData = CopyOf(buffer, n);
                                        Log("capture-server-data bytes=" + n);
                                    }
                                }
                            }
                            SendTo(clientSocket, buffer, n, _clientEp, "server-data");
                        }
                        catch (SocketException ex)
                        {
                            Log("socket-error side=upstream code=" + ex.SocketErrorCode + " message=" + ex.Message.Replace(' ', '_'));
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
                            Log("socket-error side=control code=" + ex.SocketErrorCode + " message=" + ex.Message.Replace(' ', '_'));
                            Thread.Sleep(2);
                        }
                        continue;
                    }
                    Thread.Sleep(1);
                }
            }
            Log("proxy-stopped");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("handshake-fault-proxy: " + ex.Message);
            return 1;
        }
    }
}
