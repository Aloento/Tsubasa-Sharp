using System.Diagnostics;

namespace TsubasaSharp.Cli;

/// <summary>
/// Writes the strict v1 service-state document consumed by <see cref="StatusCommand"/>.
/// Running state carries the live PID and process start identity plus a short-lived timestamp;
/// health stays unknown because the state writer does not probe the listener. Stopped state omits PID identity.
/// </summary>
internal static class ServiceStateFile
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);

    public static void WriteRunning(string path, string listen)
    {
        using Process process = Process.GetCurrentProcess();
        DateTimeOffset started = new(process.StartTime.ToUniversalTime());
        string updatedAt = CliJson.UtcTimestamp(DateTimeOffset.UtcNow);
        string json = CliJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", StatusCommand.StateSchema);
            writer.WriteNumber("version", StatusCommand.StateVersion);
            writer.WriteString("state", "running");
            writer.WriteString("updatedAt", updatedAt);
            writer.WriteNumber("pid", Environment.ProcessId);
            writer.WriteString("processStartTimeUtc", CliJson.UtcTimestamp(started));
            writer.WriteString("listen", listen);
            writer.WriteString("health", "unknown");
            writer.WriteEndObject();
        });
        Write(path, json);
    }

    public static void WriteStopped(string path, string? listen = null)
    {
        string updatedAt = CliJson.UtcTimestamp(DateTimeOffset.UtcNow);
        string json = CliJson.Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("schema", StatusCommand.StateSchema);
            writer.WriteNumber("version", StatusCommand.StateVersion);
            writer.WriteString("state", "stopped");
            writer.WriteString("updatedAt", updatedAt);
            if (listen is not null) writer.WriteString("listen", listen);
            writer.WriteString("health", "unknown");
            writer.WriteEndObject();
        });
        Write(path, json);
    }

    private static void Write(string path, string json)
    {
        try
        {
            CliSecureFile.WriteAtomic(path, json + "\n", overwrite: true, aclPolicy: CliFileAclPolicy.ServiceState);
        }
        catch (CliOperationException ex)
        {
            throw new CliOperationException("E_STATE_WRITE_FAILED", $"service state file could not be written: {ex.Message}");
        }
    }
}
