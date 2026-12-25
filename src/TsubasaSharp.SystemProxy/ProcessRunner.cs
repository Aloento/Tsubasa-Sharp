using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace TsubasaSharp.SystemProxy;

/// <summary>Captured result of a finished child process.</summary>
public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

/// <summary>
/// Abstraction over launching the platform's proxy command-line tools. Tests replace it with a fake,
/// so the Linux and macOS backends never invoke real tools in the default test suite.
/// </summary>
public interface IProcessRunner
{
    /// <summary>Runs <paramref name="fileName"/> with the given argument vector and waits for it to exit.</summary>
    ProcessResult Run(string fileName, IReadOnlyList<string> arguments);
}

/// <summary>
/// Real process runner used by the Linux and macOS backends. Uses an argument vector (never a shell),
/// captures UTF-8 stdout/stderr, and kills the process tree when it exceeds the timeout.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public ProcessRunner(TimeSpan? timeout = null)
    {
        if (timeout is { } value && value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout must be positive.");
        }

        Timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>Maximum time a child process may run before its tree is killed.</summary>
    public TimeSpan Timeout { get; }

    public ProcessResult Run(string fileName, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new Win32Exception($"Unable to start '{fileName}'.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit((int)Timeout.TotalMilliseconds))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // The process exited between the timeout and the kill.
            }

            process.WaitForExit();
            throw new TimeoutException(
                $"Process '{fileName}' did not exit within {Timeout.TotalSeconds:0.#} seconds.");
        }

        Task.WaitAll(standardOutput, standardError);
        return new ProcessResult(
            process.ExitCode,
            standardOutput.GetAwaiter().GetResult(),
            standardError.GetAwaiter().GetResult());
    }
}
