using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Protocol;
using TsubasaSharp.UpstreamStreams;

namespace M5FakeTcpHarness;

/// <summary>
/// Test-only Linux harness for the M5 fake-TCP slice.
///   self-echo: one process with a raw FakeTcpListener and FakeTcpConnection echoing datagrams on loopback.
///   upstream:  FakeTcpConnection carrying the existing v2 handshake + Session datagrams to an upstream
///              tsubasa-server -transport faketcp, which decodes DATA tunnel frames from the decrypted
///              plaintext and forwards their payloads to a UDP echo.
/// It is not referenced by the solution and is not product code.
/// </summary>
internal static class Program
{
    private static readonly Ipv4Address Loopback = Ipv4Address.Parse("127.0.0.1");

    public static async Task<int> Main(string[] args)
    {
        try
        {
            string mode = args.Length > 0 ? args[0] : "self-echo";
            Options options = ParseOptions(args);
            return mode switch
            {
                "self-echo" => await SelfEchoAsync(options).ConfigureAwait(false),
                "upstream" => await UpstreamAsync(options).ConfigureAwait(false),
                "dump-syn" => DumpSyn(options),
                _ => throw new ArgumentException("mode must be self-echo, upstream, or dump-syn"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"M5 HARNESS FAIL: {ex}");
            return 1;
        }
    }

    private sealed class Options
    {
        public ushort Port { get; set; } = 45123;
        public ushort ClientPort { get; set; } = 45124;
        public string Password { get; set; } = string.Empty;
    }

    private static Options ParseOptions(string[] args)
    {
        Options options = new();
        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i];
            if (i + 1 >= args.Length)
                throw new ArgumentException("missing value for " + name);
            string value = args[++i];
            switch (name)
            {
                case "--port":
                    options.Port = ushort.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "--client-port":
                    options.ClientPort = ushort.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "--password":
                    options.Password = value;
                    break;
                default:
                    throw new ArgumentException("unknown option " + name);
            }
        }
        return options;
    }

    /// <summary>Prints the client SYN for the loopback test identity, for comparison with wire captures/other stacks.</summary>
    private static int DumpSyn(Options options)
    {
        Endpoint endpoint = new(Loopback, options.ClientPort, Loopback, options.Port, 0x12345678, isServer: false);
        byte[] syn = endpoint.Open() ?? throw new InvalidOperationException("client Open returned no SYN");
        Console.WriteLine(Convert.ToHexString(syn).ToLowerInvariant());
        return 0;
    }

    private static byte[] Pattern(int size, int seed)
    {
        byte[] data = new byte[size];
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)((i * 31 + seed * 17 + (i >> 8) * 7 + 0x5A) & 0xFF);
        return data;
    }

    private static string Sha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static async Task<int> SelfEchoAsync(Options options)
    {
        Console.WriteLine($"self-echo platform_supported={FakeTcpPlatform.IsSupported} os={Environment.OSVersion.VersionString} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} port={options.Port} client_port={options.ClientPort}");
        if (!FakeTcpPlatform.IsSupported)
            throw new PlatformNotSupportedException("self-echo needs the Linux x64 raw transport");
        if (options.Port == options.ClientPort)
            throw new ArgumentException("--port and --client-port must differ");

        using CancellationTokenSource echoCts = new();
        int[] echoed = [0];
        using FakeTcpListener listener = FakeTcpListener.Bind(options.Port, 0x50000000);
        Task echoLoop = Task.Run(async () =>
        {
            try
            {
                while (!echoCts.IsCancellationRequested)
                {
                    FakeTcpDatagram datagram = await listener.ReceiveAsync(echoCts.Token).ConfigureAwait(false);
                    int sent = listener.SendTo(datagram.RemoteEndPoint, datagram.Payload);
                    Interlocked.Increment(ref echoed[0]);
                    Console.WriteLine($"listener-echo peer={datagram.RemoteEndPoint} bytes={sent}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException) when (echoCts.IsCancellationRequested)
            {
            }
        });

        using FakeTcpConnection client = FakeTcpConnection.Dial(
            Loopback, options.ClientPort, new Ipv4EndPoint(Loopback, options.Port), 0x12345678, TimeSpan.FromSeconds(15));
        Console.WriteLine($"dial-ok local={client.LocalEndPoint} remote={client.RemoteEndPoint} state={client.State}");

        // Includes payloads above a typical Ethernet MTU to exercise sequence/window growth and large raw packets on loopback.
        int[] sizes = [1, 37, 137, 1200, 1400, 1460, 8192, 65495];
        int passed = 0;
        foreach (int size in sizes)
        {
            byte[] payload = Pattern(size, size + 1);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
            int sent = await client.SendAsync(payload, cts.Token).ConfigureAwait(false);
            byte[] received = await client.ReceiveDatagramAsync(cts.Token).ConfigureAwait(false);
            bool equal = received.AsSpan().SequenceEqual(payload);
            Console.WriteLine($"self-echo size={payload.Length} sent={sent} recv={received.Length} equal={(equal ? "true" : "false")} sha256={Sha256Hex(received)}");
            if (!equal)
                throw new InvalidOperationException($"self-echo mismatch at size {payload.Length}");
            passed++;
        }

        echoCts.Cancel();
        client.Dispose();
        await echoLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        listener.Dispose();
        if (client.CleanupError is not null)
            throw new InvalidOperationException("client RST-rule cleanup failed", client.CleanupError);
        if (listener.CleanupError is not null)
            throw new InvalidOperationException("listener RST-rule cleanup failed", listener.CleanupError);
        Console.WriteLine($"SELF-ECHO PASS payload_count={passed} listener_echoed={echoed[0]} cleanup=ok scope=loopback-single-flow");
        return 0;
    }

    private static async Task<int> UpstreamAsync(Options options)
    {
        if (string.IsNullOrEmpty(options.Password))
            throw new ArgumentException("--password is required for the upstream mode (must match TSUBASA_PASSWORD of tsubasa-server)");
        byte[] psk = PasswordKeyDerivation.DerivePsk(options.Password);
        Console.WriteLine($"upstream psk_derived={psk.Length} bytes client_port={options.ClientPort} server_port={options.Port}");

        using FakeTcpConnection connection = FakeTcpConnection.Dial(
            Loopback, options.ClientPort, new Ipv4EndPoint(Loopback, options.Port), 0x12345678, TimeSpan.FromSeconds(15));
        Console.WriteLine($"dial-ok local={connection.LocalEndPoint} remote={connection.RemoteEndPoint} state={connection.State}");

        Session? session = null;
        Stopwatch overall = Stopwatch.StartNew();
        int attempts = 0;
        while (session is null)
        {
            if (overall.Elapsed > TimeSpan.FromSeconds(20))
                throw new TimeoutException("v2 handshake over fake-TCP did not complete within 20s");
            attempts++;
            HandshakeInitiator initiator = new(psk, ProtocolConstants.Version, ProtocolConstants.Version, StreamProtocol.CapStream);
            byte[] init = initiator.CreateInit();
            using CancellationTokenSource sendCts = new(TimeSpan.FromSeconds(5));
            await connection.SendAsync(init, sendCts.Token).ConfigureAwait(false);
            Stopwatch attempt = Stopwatch.StartNew();
            while (attempt.Elapsed < TimeSpan.FromMilliseconds(1500))
            {
                TimeSpan remaining = TimeSpan.FromMilliseconds(1500) - attempt.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    break;
                using CancellationTokenSource receiveCts = new(remaining);
                byte[] reply;
                try
                {
                    reply = await connection.ReceiveDatagramAsync(receiveCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                HandshakeInitiatorResult result = initiator.Finish(reply);
                if (result.Succeeded && result.Session is not null)
                {
                    session = result.Session;
                    break;
                }
                if (result.IsRefusal)
                    throw new InvalidOperationException($"handshake refused: peer versions {result.PeerMinVersion}..{result.PeerMaxVersion}");
            }
        }
        Console.WriteLine($"handshake-ok attempts={attempts} version={session.Version} negotiated=0x{session.NegotiatedCapabilities:x}");

        // DATA header is 7 bytes; 1150 + 7 stays inside the 1157-byte inner-frame budget (and 1200-byte wire).
        int[] sizes = [8, 17, 300, 1150];
        int passed = 0;
        uint seq = 1;
        foreach (int size in sizes)
        {
            byte[] payload = Pattern(size, size + 3);
            byte[] frame = TunnelFrameCodec.BuildData(payload, seq++);
            byte[] wire = session.Send(frame);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            int sent = await connection.SendAsync(wire, cts.Token).ConfigureAwait(false);
            while (true)
            {
                byte[] received = await connection.ReceiveDatagramAsync(cts.Token).ConfigureAwait(false);
                SessionOpenResult opened = session.Open(received);
                if (!opened.Success)
                {
                    Console.WriteLine($"upstream-echo awaiting-payload dropped_datagram={received.Length} status={opened.Status}");
                    continue;
                }
                ParsedPlaintext? parsed = opened.Plaintext is null ? null : TunnelFrameCodec.ParsePlaintext(opened.Plaintext);
                byte[]? echoed = parsed?.Frame?.Data;
                bool equal = parsed is not null && parsed.Error == FrameParseError.None && parsed.Frame is not null && parsed.Frame.Type == (byte)TunnelFrameType.Data && echoed is not null && echoed.AsSpan().SequenceEqual(payload);
                Console.WriteLine($"upstream-echo payload={payload.Length} inner_frame={frame.Length} session_wire={wire.Length} fake_tcp_payload_sent={sent} reply_datagram={received.Length} reply_plaintext={opened.Plaintext?.Length ?? -1} frame_error={parsed?.Error} status={opened.Status} equal={(equal ? "true" : "false")} sha256={Sha256Hex(received)}");
                if (!equal)
                    throw new InvalidOperationException($"upstream echo mismatch at payload size {size}");
                break;
            }
            passed++;
        }

        connection.Dispose();
        if (connection.CleanupError is not null)
            throw new InvalidOperationException("client RST-rule cleanup failed", connection.CleanupError);
        Console.WriteLine($"UPSTREAM INTEROP PASS payload_count={passed} direction=CSharp-client-to-upstream-faketcp-server-to-UDP-echo-and-back scope=loopback-single-flow-not-full-L4-G2-G7-G8");
        return 0;
    }
}
