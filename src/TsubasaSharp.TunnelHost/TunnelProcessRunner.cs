using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace TsubasaSharp.TunnelHost;

/// <summary>Captured result of one completed OS helper process.</summary>
public sealed record TunnelProcessResult(int ExitCode, string StandardOutput, string StandardError);

/// <summary>Injectable process boundary used by the Linux/Windows OS platforms and by tests.</summary>
public interface ITunnelProcessRunner
{
    ValueTask<TunnelProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Real child-process runner. It uses <see cref="ProcessStartInfo.ArgumentList"/> (never a shell),
/// captures UTF-8 output, and kills the process tree on timeout or caller cancellation.
/// </summary>
public sealed class TunnelProcessRunner : ITunnelProcessRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public TunnelProcessRunner(TimeSpan? timeout = null)
    {
        if (timeout is { } configured && configured <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout must be positive.");
        Timeout = timeout ?? DefaultTimeout;
    }

    public TimeSpan Timeout { get; }

    public async ValueTask<TunnelProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments)
        {
            ArgumentNullException.ThrowIfNull(argument);
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new Win32Exception($"Unable to start '{fileName}'.");

        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
        Task<string> standardError = process.StandardError.ReadToEndAsync();
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitCts.CancelAfter(Timeout);
        try
        {
            await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            KillQuietly(process);
            await WaitForExitAfterKillAsync(process).ConfigureAwait(false);
            throw new TimeoutException($"Process '{fileName}' did not exit within {Timeout.TotalSeconds:0.#} seconds.");
        }
        catch (OperationCanceledException)
        {
            KillQuietly(process);
            await WaitForExitAfterKillAsync(process).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(standardOutput, standardError).ConfigureAwait(false);
        return new TunnelProcessResult(
            process.ExitCode,
            standardOutput.GetAwaiter().GetResult(),
            standardError.GetAwaiter().GetResult());
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The process may have exited between the timeout and the kill request.
        }
    }

    private static async Task WaitForExitAfterKillAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
