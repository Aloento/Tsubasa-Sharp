using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace TsubasaSharp.FakeTcp;

internal readonly record struct CommandResult(int ExitCode, string StandardOutput, string StandardError, bool NotFound)
{
    public bool Succeeded => ExitCode == 0;

    public string Describe()
    {
        if (NotFound)
            return string.IsNullOrEmpty(StandardError) ? "executable not found" : StandardError;
        string text = StandardError.Trim();
        if (text.Length == 0)
            text = StandardOutput.Trim();
        return string.Create(CultureInfo.InvariantCulture, $"exit code {ExitCode}: {text}");
    }
}

internal interface ICommandRunner
{
    CommandResult Run(string fileName, IReadOnlyList<string> arguments);
}

internal sealed class ProcessCommandRunner : ICommandRunner
{
    public static readonly ProcessCommandRunner Instance = new();
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    public CommandResult Run(string fileName, IReadOnlyList<string> arguments)
    {
        ProcessStartInfo info = new()
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);

        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            return new CommandResult(-1, string.Empty, ex.Message, true);
        }
        if (process is null)
            return new CommandResult(-1, string.Empty, "could not start " + fileName, true);

        using (process)
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)CommandTimeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                try { process.WaitForExit(1000); } catch (Exception) { }
                return new CommandResult(-1, SafeResult(stdout), SafeResult(stderr) + " (timed out after 10s)", false);
            }
            process.WaitForExit();
            return new CommandResult(process.ExitCode, SafeResult(stdout), SafeResult(stderr), false);
        }
    }

    private static string SafeResult(Task<string> task)
    {
        try
        {
            return task.Wait(TimeSpan.FromSeconds(1)) && task.Status == TaskStatus.RanToCompletion ? task.Result : string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}

