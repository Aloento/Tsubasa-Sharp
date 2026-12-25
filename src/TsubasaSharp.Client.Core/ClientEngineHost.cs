using System.Text;

namespace TsubasaSharp.Client.Core;

/// <summary>Describes one engine launch without invoking a shell.</summary>
/// <param name="FileName">Executable or dotnet host to start.</param>
/// <param name="Arguments">Literal arguments passed through an argument list.</param>
/// <param name="ProfilePath">Temporary profile envelope written for this launch.</param>
/// <param name="PasswordEnvironmentVariable">Environment variable from which the engine reads the password reference.</param>
public sealed record ClientEngineStartInfo(
    string FileName,
    IReadOnlyList<string> Arguments,
    string ProfilePath,
    string PasswordEnvironmentVariable)
{
    /// <summary>
    /// Optional password supplied by the controller for this launch only. When non-null,
    /// <see cref="ProcessClientEngineHost"/> sets the environment variable named by
    /// <see cref="PasswordEnvironmentVariable"/> in the child process before it starts. The value
    /// is never written to the profile envelope and is never printed by <see cref="ToString"/>.
    /// </summary>
    public string? PasswordValue { get; init; }

    // Replaces the compiler-generated member so record printing can never reveal PasswordValue.
    // The remaining launch metadata keeps its generated-style formatting.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("FileName = ").Append(FileName);
        builder.Append(", Arguments = ").Append(Arguments);
        builder.Append(", ProfilePath = ").Append(ProfilePath);
        builder.Append(", PasswordEnvironmentVariable = ").Append(PasswordEnvironmentVariable);
        builder.Append(", PasswordValue = ").Append(PasswordValue is null ? "<null>" : "[REDACTED]");
        return true;
    }
}

/// <summary>Starts client engine processes. Inject a fake implementation for deterministic tests.</summary>
public interface IClientEngineHost
{
    /// <summary>Starts one engine process.</summary>
    /// <param name="startInfo">Executable, literal arguments, and profile metadata.</param>
    /// <param name="cancellationToken">Cancels a launch that has not yet returned a process.</param>
    /// <returns>The running engine process abstraction.</returns>
    Task<IClientEngineProcess> StartAsync(ClientEngineStartInfo startInfo, CancellationToken cancellationToken = default);
}

/// <summary>
/// Abstraction of a running engine process: ordered line streams, exit observation, and tree
/// termination. Implementations must not expose or require a concrete <see cref="System.Diagnostics.Process"/>.
/// </summary>
public interface IClientEngineProcess : IAsyncDisposable
{
    /// <summary>True once the process has exited.</summary>
    bool HasExited { get; }

    /// <summary>Exit code once the process has exited, otherwise null.</summary>
    int? ExitCode { get; }

    /// <summary>Reads JSONL control lines from standard output until end of stream or cancellation.</summary>
    /// <param name="cancellationToken">Stops reading when cancelled.</param>
    IAsyncEnumerable<string> ReadStandardOutputLinesAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads diagnostic lines from standard error until end of stream or cancellation.</summary>
    /// <param name="cancellationToken">Stops reading when cancelled.</param>
    IAsyncEnumerable<string> ReadStandardErrorLinesAsync(CancellationToken cancellationToken = default);

    /// <summary>Waits for process exit and returns its exit code.</summary>
    /// <param name="cancellationToken">Stops waiting when cancelled; the process keeps running.</param>
    Task<int> WaitForExitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the whole process tree. A host may use <paramref name="gracePeriod"/> to shut down
    /// gracefully and then must kill the tree. Cancellation must not leave the process running.
    /// </summary>
    /// <param name="gracePeriod">Maximum graceful period before a forced tree kill.</param>
    /// <param name="cancellationToken">Optional cancellation for the graceful phase.</param>
    Task StopAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default);
}
