using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace TsubasaSharp.NetemBench;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                PrintUsage(Console.Error);
                return 2;
            }
            if (args[0] is "-h" or "--help")
            {
                PrintUsage(Console.Out);
                return 0;
            }
            if (args[0] == "--version")
            {
                Console.Out.WriteLine("TsubasaSharp.NetemBench " + RuntimeInformation.FrameworkDescription);
                return 0;
            }
            if (HasHelp(args))
            {
                if (args[0] == "echo") PrintEchoUsage(Console.Out);
                else PrintLoadUsage(Console.Out);
                return args[0] is "echo" or "load" ? 0 : 2;
            }
            return args[0] switch
            {
                "echo" => RunEcho(EchoOptions.Parse(args.AsSpan(1))),
                "load" => LoadRunner.Run(LoadOptions.Parse(args.AsSpan(1))),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("netem-bench: " + ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("netem-bench fatal: " + ex);
            return 1;
        }
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"netem-bench: unknown command '{command}'; expected load or echo");
        PrintUsage(Console.Error);
        return 2;
    }

    private static bool HasHelp(string[] args)
    {
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "-h" or "--help") return true;
        }
        return false;
    }

    private static int RunEcho(EchoOptions options)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.ReceiveBufferSize = 4 * 1024 * 1024;
        socket.SendBufferSize = 4 * 1024 * 1024;
        socket.Bind(options.Listen);
        var actual = (IPEndPoint)socket.LocalEndPoint!;
        Console.Out.WriteLine($"echo-ready listen={actual.Address}:{actual.Port} pid={Environment.ProcessId} framework={RuntimeInformation.FrameworkDescription}");
        Console.Out.Flush();
        var buffer = new byte[65535];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (true)
        {
            int received;
            try
            {
                received = socket.ReceiveFrom(buffer, SocketFlags.None, ref remote);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.Interrupted or SocketError.WouldBlock)
            {
                continue;
            }
            try
            {
                socket.SendTo(buffer, 0, received, SocketFlags.None, remote);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.Interrupted or SocketError.WouldBlock)
            {
                continue;
            }
        }
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: TsubasaSharp.NetemBench <load|echo> [options]");
        writer.WriteLine();
        writer.WriteLine("  echo --listen HOST:PORT");
        writer.WriteLine("  load --target HOST:PORT --report PATH [--label TEXT] [--payload-bytes N] [--pps N]");
        writer.WriteLine("       [--warmup-seconds S] [--settle-seconds S] [--duration-seconds S] [--drain-seconds S] [--phase-sync]");
        writer.WriteLine();
        writer.WriteLine("This helper generates/echoes benchmark UDP payloads only. It is not a tunnel or a product component.");
    }

    private static void PrintEchoUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: TsubasaSharp.NetemBench echo --listen HOST:PORT");
    }

    private static void PrintLoadUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: TsubasaSharp.NetemBench load --target HOST:PORT --report PATH [options]");
        writer.WriteLine("  --label TEXT            report label (default netem-load)");
        writer.WriteLine("  --payload-bytes N       application payload bytes (default 1200; 64..65507)");
        writer.WriteLine("  --pps N                 offered requests per second (default 8000)");
        writer.WriteLine("  --warmup-seconds S      warm-up send window (default 2; 0 allowed)");
        writer.WriteLine("  --settle-seconds S      quiet gap after warm-up (default 1)");
        writer.WriteLine("  --duration-seconds S    measurement send window (default 10; >0)");
        writer.WriteLine("  --drain-seconds S       wait for late echoes after the send window (default 2)");
        writer.WriteLine("  --phase-sync            after PHASE measurement_begin, wait for GO on stdin before sending");
    }
}

internal sealed class EchoOptions
{
    public required IPEndPoint Listen { get; init; }

    public static EchoOptions Parse(ReadOnlySpan<string> args)
    {
        string? listen = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--listen")
            {
                listen = NextValue(args, ref i, "--listen");
            }
            else
            {
                throw new ArgumentException("unknown echo option: " + arg);
            }
        }
        if (listen is null) throw new ArgumentException("echo: missing --listen HOST:PORT");
        return new EchoOptions { Listen = ParseEndpoint(listen, "--listen") };
    }

    internal static string NextValue(ReadOnlySpan<string> args, ref int index, string option)
    {
        if (index + 1 >= args.Length) throw new ArgumentException(option + ": missing value");
        index++;
        return args[index];
    }

    internal static IPEndPoint ParseEndpoint(string value, string option)
    {
        int colon = value.LastIndexOf(':');
        if (colon <= 0 || colon == value.Length - 1)
            throw new ArgumentException(option + ": expected IPv4 HOST:PORT, got '" + value + "'");
        if (!IPAddress.TryParse(value[..colon], out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException(option + ": expected an IPv4 address, got '" + value + "'");
        if (!int.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new ArgumentException(option + ": invalid port in '" + value + "'");
        return new IPEndPoint(address, port);
    }
}

internal sealed class LoadOptions
{
    public required IPEndPoint Target { get; init; }
    public required string ReportPath { get; init; }
    public string Label { get; init; } = "netem-load";
    public int PayloadBytes { get; init; } = 1200;
    public int Pps { get; init; } = 8000;
    public double WarmupSeconds { get; init; } = 2;
    public double SettleSeconds { get; init; } = 1;
    public double DurationSeconds { get; init; } = 10;
    public double DrainSeconds { get; init; } = 2;
    public bool PhaseSync { get; init; }

    public static LoadOptions Parse(ReadOnlySpan<string> args)
    {
        string? target = null;
        string? report = null;
        string label = "netem-load";
        int payloadBytes = 1200;
        int pps = 8000;
        double warmup = 2, settle = 1, duration = 10, drain = 2;
        bool phaseSync = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--target": target = EchoOptions.NextValue(args, ref i, arg); break;
                case "--report": report = EchoOptions.NextValue(args, ref i, arg); break;
                case "--label": label = EchoOptions.NextValue(args, ref i, arg); break;
                case "--payload-bytes": payloadBytes = ParseInt(EchoOptions.NextValue(args, ref i, arg), arg, 64, 65507); break;
                case "--pps": pps = ParseInt(EchoOptions.NextValue(args, ref i, arg), arg, 1, 1_000_000); break;
                case "--warmup-seconds": warmup = ParseSeconds(EchoOptions.NextValue(args, ref i, arg), arg, allowZero: true); break;
                case "--settle-seconds": settle = ParseSeconds(EchoOptions.NextValue(args, ref i, arg), arg, allowZero: true); break;
                case "--duration-seconds": duration = ParseSeconds(EchoOptions.NextValue(args, ref i, arg), arg, allowZero: false); break;
                case "--drain-seconds": drain = ParseSeconds(EchoOptions.NextValue(args, ref i, arg), arg, allowZero: true); break;
                case "--phase-sync": phaseSync = true; break;
                default: throw new ArgumentException("unknown load option: " + arg);
            }
        }
        if (target is null) throw new ArgumentException("load: missing --target HOST:PORT");
        if (report is null) throw new ArgumentException("load: missing --report PATH");
        if (string.IsNullOrWhiteSpace(label)) throw new ArgumentException("load: --label must not be empty");
        if (duration * pps > int.MaxValue - 2) throw new ArgumentException("load: duration * pps is too large");
        if (warmup * pps > int.MaxValue - 2) throw new ArgumentException("load: warmup * pps is too large");
        return new LoadOptions
        {
            Target = EchoOptions.ParseEndpoint(target, "--target"),
            ReportPath = report,
            Label = label,
            PayloadBytes = payloadBytes,
            Pps = pps,
            WarmupSeconds = warmup,
            SettleSeconds = settle,
            DurationSeconds = duration,
            DrainSeconds = drain,
            PhaseSync = phaseSync,
        };
    }

    private static int ParseInt(string text, string option, int min, int max)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw new ArgumentException($"{option}: expected integer in [{min},{max}], got '{text}'");
        return value;
    }

    private static double ParseSeconds(string text, string option, bool allowZero)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || double.IsNaN(value) || double.IsInfinity(value) || value < 0 || (!allowZero && value == 0) || value > 86400)
            throw new ArgumentException($"{option}: expected {(allowZero ? "non-negative" : "positive")} seconds <= 86400, got '{text}'");
        return value;
    }
}

