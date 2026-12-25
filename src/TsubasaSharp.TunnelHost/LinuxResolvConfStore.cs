using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.TunnelHost;

/// <summary>Journaled identity of the Linux resolver configuration file.</summary>
internal sealed record LinuxResolvConfState
{
    public required string Kind { get; init; }
    public string? SymlinkTarget { get; init; }
    public string? ContentBase64 { get; init; }
    public int? UnixFileMode { get; init; }
}

internal static class LinuxResolvConfKinds
{
    public const string File = "file";
    public const string Symlink = "symlink";
    public const string Absent = "absent";
}

/// <summary>Validates journaled resolver state before it is used for restore or apply.</summary>
internal static class LinuxResolvConfValidation
{
    public const int MaximumFileBytes = 256 * 1024;
    public const int MaximumLinkTargetLength = 4096;

    public static void Validate(LinuxResolvConfState? state)
    {
        if (state is null)
            throw new ArgumentException("The original resolv.conf state is missing.", nameof(state));
        switch (state.Kind)
        {
            case LinuxResolvConfKinds.File:
                if (state.SymlinkTarget is not null)
                    throw new ArgumentException("A file resolv.conf state must not contain a symlink target.", nameof(state));
                if (state.ContentBase64 is null)
                    throw new ArgumentException("A file resolv.conf state must contain its original content.", nameof(state));
                byte[] content;
                try
                {
                    content = Convert.FromBase64String(state.ContentBase64);
                }
                catch (FormatException ex)
                {
                    throw new ArgumentException("The resolv.conf snapshot content is not valid base64.", nameof(state), ex);
                }
                if (content.Length > MaximumFileBytes)
                    throw new ArgumentException("The resolv.conf snapshot exceeds the maximum supported size.", nameof(state));
                if (state.UnixFileMode is < 0 or > 0xFFF)
                    throw new ArgumentException("The resolv.conf snapshot file mode is invalid.", nameof(state));
                break;
            case LinuxResolvConfKinds.Symlink:
                if (state.ContentBase64 is not null || state.UnixFileMode is not null)
                    throw new ArgumentException("A symlink resolv.conf state must not contain file content or a file mode.", nameof(state));
                if (string.IsNullOrEmpty(state.SymlinkTarget) || state.SymlinkTarget.Length > MaximumLinkTargetLength || state.SymlinkTarget.Contains('\0'))
                    throw new ArgumentException("The resolv.conf symlink target is invalid.", nameof(state));
                break;
            case LinuxResolvConfKinds.Absent:
                if (state.SymlinkTarget is not null || state.ContentBase64 is not null || state.UnixFileMode is not null)
                    throw new ArgumentException("An absent resolv.conf state must not contain any payload.", nameof(state));
                break;
            default:
                throw new ArgumentException("The resolv.conf snapshot kind is invalid.", nameof(state));
        }
    }
}

internal interface ILinuxResolvConfStore
{
    LinuxResolvConfState Capture();
    void WriteTunnelDns(IReadOnlyList<IPAddress> nameservers);
    void Restore(LinuxResolvConfState original);
}

/// <summary>
/// Atomic file-backed resolver configuration used by the optional Linux resolvconf backend.
/// Applying temporarily replaces /etc/resolv.conf itself (never the target of a symlink) and restore
/// recreates the exact captured file, symlink target or absence. No file is touched until applied.
/// </summary>
internal sealed class LinuxResolvConfFileStore : ILinuxResolvConfStore
{
    public const string DefaultPath = "/etc/resolv.conf";
    private readonly string _path;

    public LinuxResolvConfFileStore(string path = DefaultPath)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            throw new ArgumentException("The resolv.conf path must be a non-empty path without NUL characters.", nameof(path));
        _path = Path.GetFullPath(path);
    }

    public LinuxResolvConfState Capture()
    {
        if (Directory.Exists(_path))
            throw new IOException("The resolver configuration path is a directory.");
        string? linkTarget = new FileInfo(_path).LinkTarget;
        if (linkTarget is not null)
        {
            return new LinuxResolvConfState
            {
                Kind = LinuxResolvConfKinds.Symlink,
                SymlinkTarget = linkTarget,
            };
        }
        if (File.Exists(_path))
        {
            byte[] bytes = File.ReadAllBytes(_path);
            if (bytes.Length > LinuxResolvConfValidation.MaximumFileBytes)
                throw new IOException("The resolver configuration file exceeds the maximum supported size.");
            int? mode = OperatingSystem.IsLinux() ? (int)File.GetUnixFileMode(_path) : null;
            return new LinuxResolvConfState
            {
                Kind = LinuxResolvConfKinds.File,
                ContentBase64 = Convert.ToBase64String(bytes),
                UnixFileMode = mode,
            };
        }
        return new LinuxResolvConfState { Kind = LinuxResolvConfKinds.Absent };
    }

    public void WriteTunnelDns(IReadOnlyList<IPAddress> nameservers)
    {
        ArgumentNullException.ThrowIfNull(nameservers);
        if (nameservers.Count is < 1 or > 8)
            throw new ArgumentException("Between 1 and 8 DNS servers are required.", nameof(nameservers));
        var builder = new StringBuilder();
        builder.Append("# Generated by TsubasaSharp desktop TUN; restored on stop.\n");
        foreach (IPAddress? server in nameservers)
        {
            if (server is null || server.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                throw new ArgumentException("Every tunnel DNS server must be an IPv4 or IPv6 address.", nameof(nameservers));
            builder.Append("nameserver ").Append(server).Append('\n');
        }
        WriteAtomically(Encoding.UTF8.GetBytes(builder.ToString()), mode: null);
    }

    public void Restore(LinuxResolvConfState original)
    {
        LinuxResolvConfValidation.Validate(original);
        LinuxResolvConfState current = Capture();
        switch (original.Kind)
        {
            case LinuxResolvConfKinds.Symlink:
                if (current.Kind == LinuxResolvConfKinds.Symlink
                    && string.Equals(current.SymlinkTarget, original.SymlinkTarget, StringComparison.Ordinal))
                    return;
                RestoreSymlink(original.SymlinkTarget!);
                return;
            case LinuxResolvConfKinds.File:
                if (current.Kind == LinuxResolvConfKinds.File
                    && string.Equals(current.ContentBase64, original.ContentBase64, StringComparison.Ordinal))
                {
                    ApplyOriginalMode(original.UnixFileMode);
                    return;
                }
                WriteAtomically(Convert.FromBase64String(original.ContentBase64!), original.UnixFileMode);
                return;
            case LinuxResolvConfKinds.Absent:
                if (current.Kind == LinuxResolvConfKinds.Absent)
                    return;
                File.Delete(_path);
                return;
            default:
                throw new ArgumentException("The resolv.conf snapshot kind is invalid.", nameof(original));
        }
    }

    private void ApplyOriginalMode(int? mode)
    {
        if (OperatingSystem.IsLinux() && mode is int value)
            File.SetUnixFileMode(_path, (UnixFileMode)value);
    }

    private void WriteAtomically(byte[] content, int? mode)
    {
        string directory = Path.GetDirectoryName(_path) ?? throw new IOException("The resolver configuration path must include a directory.");
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException("The resolver configuration directory does not exist.");
        string? temp = Path.Combine(directory, "." + Path.GetFileName(_path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.WriteThrough,
            };
            if (OperatingSystem.IsLinux())
                options.UnixCreateMode = mode is int originalMode ? (UnixFileMode)originalMode : DefaultTunnelFileMode;
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            if (OperatingSystem.IsLinux() && mode is int applyMode)
                File.SetUnixFileMode(temp, (UnixFileMode)applyMode);
            File.Move(temp, _path, overwrite: true);
            temp = null;
        }
        finally
        {
            if (temp is not null)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private void RestoreSymlink(string target)
    {
        string directory = Path.GetDirectoryName(_path) ?? throw new IOException("The resolver configuration path must include a directory.");
        string? temp = Path.Combine(directory, "." + Path.GetFileName(_path) + "." + Guid.NewGuid().ToString("N") + ".link");
        try
        {
            File.CreateSymbolicLink(temp, target);
            File.Move(temp, _path, overwrite: true);
            temp = null;
        }
        finally
        {
            if (temp is not null)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private const UnixFileMode DefaultTunnelFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
}
