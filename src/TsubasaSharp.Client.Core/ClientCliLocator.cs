namespace TsubasaSharp.Client.Core;

/// <summary>Location and leading arguments needed to launch the CLI.</summary>
public sealed record ClientCliExecutable
{
    /// <summary>Executable to start (the CLI apphost or the dotnet host for a .dll).</summary>
    public required string FileName { get; init; }

    /// <summary>Arguments that precede the engine command (for example the path of a .dll).</summary>
    public required IReadOnlyList<string> LeadingArguments { get; init; }

    /// <summary>Full path of the located CLI executable or .dll.</summary>
    public required string ResolvedPath { get; init; }

    /// <summary>Builds the literal argument list for <c>socks5 --profile ... --listen 127.0.0.1:0 --protocol mixed|http|socks5 --control</c>.</summary>
    /// <param name="profilePath">Temporary profile path; passed as one argument even when it contains spaces.</param>
    public IReadOnlyList<string> BuildEngineArguments(string profilePath, ClientProxyProtocol protocol = ClientProxyProtocol.Mixed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        var arguments = new List<string>(LeadingArguments.Count + 8);
        arguments.AddRange(LeadingArguments);
        arguments.Add("socks5");
        arguments.Add("--profile");
        arguments.Add(profilePath);
        arguments.Add("--listen");
        arguments.Add("127.0.0.1:0");
        arguments.Add("--protocol");
        arguments.Add(ClientProxyProtocolRules.ToCliToken(protocol));
        arguments.Add("--control");
        return arguments.AsReadOnly();
    }
}

/// <summary>Inputs for <see cref="ClientCliLocator.Locate(ClientCliSearchContext)"/>. Kept explicit for tests.</summary>
public sealed record ClientCliSearchContext
{
    /// <summary>Highest-precedence explicit path (session options override).</summary>
    public string? ExplicitCliPath { get; init; }

    /// <summary>Value of <c>TSUBASA_CLI_PATH</c>, or null when it is not set.</summary>
    public string? EnvironmentCliPath { get; init; }

    /// <summary>Directory searched first and from which repository outputs are discovered by walking up.</summary>
    public string? BaseDirectory { get; init; }

    /// <summary>Dotnet host used when the CLI is a .dll; null resolves DOTNET_HOST_PATH, DOTNET_ROOT, PATH, then ~/.dotnet.</summary>
    public string? DotnetHostPath { get; init; }

    /// <summary>Whether parents are searched for <c>src/TsubasaSharp.Cli/bin</c>. Defaults to true.</summary>
    public bool SearchRepositoryTree { get; init; } = true;
}

/// <summary>
/// Locates the tsubasa-sharp CLI. Precedence: explicit override, <c>TSUBASA_CLI_PATH</c>, files next
/// to the application, then repository build output walking up from the application directory.
/// In each directory <c>tsubasa-sharp(.exe/.dll)</c> is preferred; the repository's existing
/// <c>TsubasaSharp.Cli(.exe/.dll)</c> build output is accepted as a lower-priority fallback.
/// </summary>
public static class ClientCliLocator
{
    /// <summary>Environment variable that overrides the CLI path.</summary>
    public const string EnvironmentVariable = "TSUBASA_CLI_PATH";

    /// <summary>Base file name of the CLI executable.</summary>
    public const string ExecutableName = "tsubasa-sharp";

    /// <summary>Stable message used when no CLI candidate exists.</summary>
    public const string MissingMessage =
        "The tsubasa-sharp CLI was not found. Set TSUBASA_CLI_PATH, place tsubasa-sharp(.exe) next to the application, or build src/TsubasaSharp.Cli.";

    private static readonly string[] NextToApplicationNames =
    [
        "tsubasa-sharp.exe",
        "tsubasa-sharp",
        "tsubasa-sharp.dll",
    ];

    // Existing scripts and CI build/invoke the CLI assembly under this name. These are
    // lower-priority fallbacks so the canonical tsubasa-sharp name above always wins.
    private static readonly string[] AssemblyNameFallbacks =
    [
        "TsubasaSharp.Cli.exe",
        "TsubasaSharp.Cli",
        "TsubasaSharp.Cli.dll",
    ];

    private static readonly string[] RepositoryConfigurations = ["Release", "Debug"];

    /// <summary>Locates the CLI using the process environment and <see cref="AppContext.BaseDirectory"/>.</summary>
    /// <exception cref="ClientCliNotFoundException">No candidate was found.</exception>
    public static ClientCliExecutable Locate() =>
        Locate(new ClientCliSearchContext
        {
            EnvironmentCliPath = Environment.GetEnvironmentVariable(EnvironmentVariable),
            BaseDirectory = AppContext.BaseDirectory,
        });

    /// <summary>Locates the CLI using an explicit search context.</summary>
    /// <param name="context">Directories and overrides to search.</param>
    /// <exception cref="ClientCliNotFoundException">No candidate was found, or a configured path does not exist.</exception>
    public static ClientCliExecutable Locate(ClientCliSearchContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!string.IsNullOrWhiteSpace(context.ExplicitCliPath))
        {
            string raw = NormalizeConfiguredPath(context.ExplicitCliPath);
            string? fullPath = TryGetFullPath(raw);
            if (fullPath is null || !File.Exists(fullPath))
            {
                throw new ClientCliNotFoundException(
                    $"The tsubasa-sharp CLI was not found at the configured path: '{fullPath ?? raw}'.");
            }

            return CreateExecutable(fullPath, context);
        }

        if (!string.IsNullOrWhiteSpace(context.EnvironmentCliPath))
        {
            string raw = NormalizeConfiguredPath(context.EnvironmentCliPath);
            string? fullPath = TryGetFullPath(raw);
            if (fullPath is null || !File.Exists(fullPath))
            {
                throw new ClientCliNotFoundException(
                    $"The tsubasa-sharp CLI was not found at the path configured by {EnvironmentVariable}: '{fullPath ?? raw}'.");
            }

            return CreateExecutable(fullPath, context);
        }

        string baseDirectory =
            (!string.IsNullOrWhiteSpace(context.BaseDirectory) ? TryGetFullPath(context.BaseDirectory) : null)
            ?? TryGetFullPath(AppContext.BaseDirectory)
            ?? AppContext.BaseDirectory;

        foreach (string name in NextToApplicationNames.Concat(AssemblyNameFallbacks))
        {
            string candidate = Path.Combine(baseDirectory, name);
            if (File.Exists(candidate))
            {
                return CreateExecutable(candidate, context);
            }
        }

        if (context.SearchRepositoryTree)
        {
            for (string? directory = baseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
            {
                foreach (string configuration in RepositoryConfigurations)
                {
                    string outputDirectory = Path.Combine(
                        directory,
                        "src",
                        "TsubasaSharp.Cli",
                        "bin",
                        configuration,
                        "net11.0");
                    foreach (string name in NextToApplicationNames.Concat(AssemblyNameFallbacks))
                    {
                        string candidate = Path.Combine(outputDirectory, name);
                        if (File.Exists(candidate))
                        {
                            return CreateExecutable(candidate, context);
                        }
                    }
                }
            }
        }

        throw new ClientCliNotFoundException(MissingMessage);
    }

    private static ClientCliExecutable CreateExecutable(string fullPath, ClientCliSearchContext context)
    {
        if (fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return new ClientCliExecutable
            {
                FileName = ResolveDotnetHost(context.DotnetHostPath),
                LeadingArguments = Array.AsReadOnly(new[] { fullPath }),
                ResolvedPath = fullPath,
            };
        }

        return new ClientCliExecutable
        {
            FileName = fullPath,
            LeadingArguments = Array.Empty<string>(),
            ResolvedPath = fullPath,
        };
    }

    private static string NormalizeConfiguredPath(string rawPath)
    {
        string text = rawPath.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            text = text[1..^1].Trim();
        }

        return Environment.ExpandEnvironmentVariables(text);
    }

    private static string? TryGetFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string ResolveDotnetHost(string? explicitHost)
    {
        if (!string.IsNullOrWhiteSpace(explicitHost))
        {
            return explicitHost.Trim();
        }

        string executableName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(hostPath) && File.Exists(hostPath))
        {
            return hostPath;
        }

        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string candidate = Path.Combine(dotnetRoot, executableName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileName(processPath), executableName, StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVariable))
        {
            foreach (string entry in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = entry.Trim().Trim('"');
                if (trimmed.Length == 0)
                {
                    continue;
                }

                string candidate;
                try
                {
                    candidate = Path.Combine(trimmed, executableName);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string candidate = Path.Combine(userProfile, ".dotnet", executableName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return executableName;
    }
}
