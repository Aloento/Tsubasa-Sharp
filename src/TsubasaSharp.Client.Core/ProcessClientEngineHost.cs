using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

namespace TsubasaSharp.Client.Core;

/// <summary>
/// Production engine host backed by <see cref="Process"/>. The child is started without a shell,
/// without a window, and with redirected standard input, output, and error.
/// </summary>
[UnsupportedOSPlatform("ios")]
public sealed class ProcessClientEngineHost : IClientEngineHost
{
    /// <summary>Shared stateless instance used by <see cref="ClientSessionOptions"/>.</summary>
    public static ProcessClientEngineHost Instance { get; } = new();

    /// <inheritdoc />
    public Task<IClientEngineProcess> StartAsync(ClientEngineStartInfo startInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(startInfo.Arguments);
        cancellationToken.ThrowIfCancellationRequested();

        var processStartInfo = new ProcessStartInfo
        {
            FileName = startInfo.FileName,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in startInfo.Arguments)
        {
            processStartInfo.ArgumentList.Add(argument);
        }

        if (startInfo.PasswordValue is not null)
        {
            // Child-process only: the parent environment and the on-disk profile are unchanged.
            processStartInfo.Environment[startInfo.PasswordEnvironmentVariable] = startInfo.PasswordValue;
        }

        var process = new Process { StartInfo = processStartInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The engine process could not be started.");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return Task.FromResult<IClientEngineProcess>(new ProcessClientEngineProcess(process));
    }
}

[UnsupportedOSPlatform("ios")]
internal sealed class ProcessClientEngineProcess : IClientEngineProcess
{
    private readonly Process _process;

    internal ProcessClientEngineProcess(Process process)
    {
        _process = process;
    }

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public int? ExitCode
    {
        get
        {
            try
            {
                return _process.HasExited ? _process.ExitCode : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    public async IAsyncEnumerable<string> ReadStandardOutputLinesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            string? line = await _process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                yield break;
            }

            yield return line;
        }
    }

    public async IAsyncEnumerable<string> ReadStandardErrorLinesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            string? line = await _process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                yield break;
            }

            yield return line;
        }
    }

    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return _process.ExitCode;
    }

    public async Task StopAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
    {
        if (HasExited)
        {
            return;
        }

        // Closing stdin is the only graceful, cross-platform stop signal the JSONL contract offers.
        // Engines that ignore it are still terminated by the tree kill below.
        try
        {
            _process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }

        if (gracePeriod > TimeSpan.Zero)
        {
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            grace.CancelAfter(gracePeriod);
            try
            {
                await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
            }

            if (HasExited)
            {
                return;
            }
        }

        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            if (HasExited)
            {
                return;
            }

            throw;
        }
        catch (Win32Exception) when (HasExited)
        {
            return;
        }

        await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!HasExited)
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                }

                try
                {
                    await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        finally
        {
            _process.Dispose();
        }
    }
}
