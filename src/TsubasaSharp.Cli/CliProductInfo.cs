using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace TsubasaSharp.Cli;

internal static class CliProductInfo
{
    private const string Unknown = "unknown";
    private static readonly Assembly CliAssembly = typeof(CliProductInfo).Assembly;

    public static string Version { get; } = ReadVersion();
    public static string BuildCommit { get; } = ReadCommit();

    // NativeAOT reports that dynamic code is unsupported. The CLI has no Mono or
    // other hosted runtime variant, so these two forms cover the published shapes.
    public static string RuntimeForm => RuntimeFeature.IsDynamicCodeSupported ? "CoreCLR" : "NativeAOT";
    public static string RuntimeVersion => RuntimeInformation.FrameworkDescription;
    public static string RuntimeIdentifier => RuntimeInformation.RuntimeIdentifier;
    public static string OperatingSystemName => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "unknown";
    public static string ArchitectureName => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    private static string? InformationalVersion =>
        CliAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    private static string ReadVersion()
    {
        string? informational = InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            int plus = informational.IndexOf('+');
            string version = (plus >= 0 ? informational[..plus] : informational).Trim();
            if (version.Length > 0) return version;
        }

        Version? assemblyVersion = CliAssembly.GetName().Version;
        return assemblyVersion is null ? Unknown : assemblyVersion.ToString(3);
    }

    private static string ReadCommit()
    {
        string? informational = InformationalVersion;
        if (informational is { Length: > 0 })
        {
            int plus = informational.IndexOf('+');
            if (plus >= 0 && plus + 1 < informational.Length) return informational[(plus + 1)..];
        }
        return Unknown;
    }
}

internal static class CliVersionCommand
{
    public static int Run(ReadOnlySpan<string> args, TextWriter stdout)
    {
        bool json = false;
        foreach (string arg in args)
        {
            int equals = arg.IndexOf('=');
            string name = equals >= 0 ? arg[..equals] : arg;
            string? inline = equals >= 0 ? arg[(equals + 1)..] : null;
            if (name == "--json")
            {
                if (inline is not null) throw new CommandLineException("--json takes no value");
                json = true;
                continue;
            }
            throw new CommandLineException(name.StartsWith('-') ? $"unknown option '{name}' for version" : "unexpected argument for version");
        }

        if (json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", "tsubasa-sharp.version");
                writer.WriteNumber("v", 1);
                writer.WriteString("version", CliProductInfo.Version);
                writer.WriteString("buildCommit", CliProductInfo.BuildCommit);
                writer.WriteString("runtime", CliProductInfo.RuntimeForm);
                writer.WriteString("runtimeVersion", CliProductInfo.RuntimeVersion);
                writer.WriteString("runtimeIdentifier", CliProductInfo.RuntimeIdentifier);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine($"version: {CliProductInfo.Version}");
            stdout.WriteLine($"buildCommit: {CliProductInfo.BuildCommit}");
            stdout.WriteLine($"runtime: {CliProductInfo.RuntimeForm}");
            stdout.WriteLine($"runtimeVersion: {CliProductInfo.RuntimeVersion}");
            stdout.WriteLine($"runtimeIdentifier: {CliProductInfo.RuntimeIdentifier}");
        }
        return 0;
    }

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp version [--json]");
        writer.WriteLine("       tsubasa-sharp --version [--json]");
        writer.WriteLine("");
        writer.WriteLine("Prints the build version, source commit, runtime form (CoreCLR or NativeAOT),");
        writer.WriteLine("runtime version and runtime identifier (RID).");
        writer.WriteLine("With --json, prints one UTF-8 JSON object:");
        writer.WriteLine("  {\"schema\":\"tsubasa-sharp.version\",\"v\":1,\"version\":\"...\",\"buildCommit\":\"...\",\"runtime\":\"CoreCLR|NativeAOT\",\"runtimeVersion\":\"...\",\"runtimeIdentifier\":\"...\"}");
        writer.WriteLine("Text output uses the same field names, one per line.");
        writer.WriteLine("Exit codes: 0 success; 2 usage error.");
    }
}
