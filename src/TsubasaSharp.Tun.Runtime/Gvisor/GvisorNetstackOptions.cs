using System.Runtime.InteropServices;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>TCP termination stack for a TUN data plane.</summary>
public enum TunNetstack
{
    /// <summary>gVisor netstack sidecar terminates TCP; UDP and DNS stay in the C# pipeline.</summary>
    Gvisor = 0,

    /// <summary>In-process managed TCP terminator (VpnHood). Must be requested explicitly.</summary>
    Managed = 1,
}

/// <summary>Inputs for launching and supervising the gVisor TCP helper process.</summary>
public sealed class GvisorNetstackOptions
{
    /// <summary>Explicit helper executable path. When null the locator searches environment, output directory, repository native/ and PATH.</summary>
    public string? HelperPath { get; init; }

    /// <summary>MTU passed to the helper netstack. Must match the TUN device MTU. Range 576..65535.</summary>
    public int Mtu { get; init; } = 1400;

    /// <summary>Optional helper diagnostic log file. Logs never go to the packet stream.</summary>
    public string? LogPath { get; init; }

    /// <summary>Maximum number of helper stderr characters retained for error messages.</summary>
    public int MaxDiagnosticsChars { get; init; } = 4096;

    internal void Validate()
    {
        if (Mtu is < 576 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(Mtu), Mtu, "Mtu must be in 576..65535.");
        if (MaxDiagnosticsChars is < 256 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(MaxDiagnosticsChars), MaxDiagnosticsChars, "MaxDiagnosticsChars must be in 256..65536.");
    }
}

/// <summary>The gVisor helper executable could not be located or started.</summary>
public sealed class GvisorHelperUnavailableException : Exception
{
    public GvisorHelperUnavailableException(string message) : base(message) { }
    public GvisorHelperUnavailableException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The gVisor helper exited or failed after it was started.</summary>
public sealed class GvisorHelperFailedException : Exception
{
    public GvisorHelperFailedException(string message, string diagnostics) : base(message)
    {
        Diagnostics = diagnostics;
    }

    /// <summary>Bounded, sanitized helper stderr retained for the error message.</summary>
    public string Diagnostics { get; }
}

/// <summary>Finds the gVisor helper executable for the current process architecture.</summary>
public static class GvisorHelperLocator
{
    public const string EnvironmentVariable = "TSUBASA_GVISOR_HELPER";
    public const string BaseName = "gvisor-helper";

    public static string ExecutableName => OperatingSystem.IsWindows() ? BaseName + ".exe" : BaseName;

    /// <summary>Runtime identifier used by the native/ asset layout (for example win-x64 or osx-arm64).</summary>
    public static string CurrentRuntimeIdentifier()
    {
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            Architecture.S390x => "s390x",
            Architecture.LoongArch64 => "loongarch64",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        };
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        return os + "-" + arch;
    }

    /// <summary>Candidate paths in lookup order. Explicit paths are never merged with implicit candidates.</summary>
    public static IReadOnlyList<string> CandidatePaths(string? explicitPath = null)
    {
        string fileName = ExecutableName;
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            candidates.Add(Path.GetFullPath(explicitPath));
            return candidates;
        }

        string? fromEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            candidates.Add(fromEnvironment);

        string baseDirectory = AppContext.BaseDirectory;
        string rid = CurrentRuntimeIdentifier();
        candidates.Add(Path.Combine(baseDirectory, fileName));
        candidates.Add(Path.Combine(baseDirectory, "native", rid, fileName));

        DirectoryInfo? directory = new(baseDirectory);
        for (int depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            candidates.Add(Path.Combine(directory.FullName, "native", rid, fileName));
            candidates.Add(Path.Combine(directory.FullName, "native", "gvisor-helper", "bin", rid, fileName));
        }

        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVariable))
        {
            foreach (string entry in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                candidates.Add(Path.Combine(entry.Trim().Trim('"'), fileName));
            }
        }

        return candidates;
    }

    /// <summary>Returns the first existing helper executable, or null when none exists.</summary>
    public static string? Resolve(string? explicitPath = null)
    {
        foreach (string candidate in CandidatePaths(explicitPath))
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    /// <summary>Returns the helper executable or throws an explanatory unavailable exception.</summary>
    public static string ResolveRequired(string? explicitPath = null)
    {
        string? resolved = Resolve(explicitPath);
        if (resolved is not null)
            return resolved;

        string tried = string.Join(Environment.NewLine, CandidatePaths(explicitPath).Take(6).Select(static p => "  " + p));
        string message = explicitPath is not null
            ? $"The gVisor helper was not found at the requested path '{explicitPath}'. Install the helper for {CurrentRuntimeIdentifier()} or pass --gvisor-helper <path>."
            : $"The gVisor helper ({ExecutableName}) for {CurrentRuntimeIdentifier()} was not found. Install the native helper beside the application, set {EnvironmentVariable}, or pass --gvisor-helper <path>. Looked in:{Environment.NewLine}{tried}";
        throw new GvisorHelperUnavailableException(message);
    }
}
