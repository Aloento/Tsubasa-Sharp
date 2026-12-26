using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.Protocol.Tests;

/// <summary>In-memory backend for exercising the CLI against the real SystemProxyManager and ledger store.</summary>
internal sealed class FakeSystemProxyBackend : ISystemProxyBackend
{
    public static WindowsProxySettings InitialSettings { get; } = new()
    {
        ProxyEnable = WindowsRegistryValue.FromDWord(0),
        ProxyServer = WindowsRegistryValue.FromString("corp-proxy.invalid:3128"),
        ProxyOverride = WindowsRegistryValue.FromString("<local>;*.internal.invalid"),
        AutoConfigUrl = WindowsRegistryValue.FromString("http://pac.invalid/proxy.pac"),
    };

    private WindowsProxySettings _settings = InitialSettings;
    private SystemProxyEndpoint? _applied;

    public string Name => "fake-backend";

    public bool IsSupported { get; set; } = true;

    public SystemProxyRole? RolesOverride { get; set; }

    public SystemProxyRole SupportedRoles => IsSupported ? RolesOverride ?? (SystemProxyRole.Http | SystemProxyRole.Https) : SystemProxyRole.None;

    public WindowsProxySettings Settings => _settings;

    public SystemProxyEndpoint? LastAppliedEndpoint { get; private set; }

    public int CaptureCount { get; private set; }

    public int ApplyCount { get; private set; }

    public int RestoreCount { get; private set; }

    public int CompareCount { get; private set; }

    public bool FailOnApply { get; set; }

    public bool FailOnRestore { get; set; }

    public bool FailOnCapture { get; set; }

    public SystemProxyOriginalSettings CaptureOriginal()
    {
        CaptureCount++;
        if (FailOnCapture)
            throw new SystemProxyException(SystemProxyErrorCode.SettingsUnavailable, "fake capture failure");
        return new SystemProxyOriginalSettings { Windows = _settings };
    }

    public SystemProxySettingsMatch CompareWithLedger(SystemProxyLedger ledger)
    {
        CompareCount++;
        if (Equals(_settings, ledger.Original.Windows))
            return SystemProxySettingsMatch.Original;
        if (_applied is not null && Equals(_settings, AppliedSettings(_applied)))
            return SystemProxySettingsMatch.Applied;
        return SystemProxySettingsMatch.Modified;
    }

    public void Apply(SystemProxyEndpoint endpoint)
    {
        ApplyCount++;
        _settings = AppliedSettings(endpoint);
        _applied = endpoint;
        LastAppliedEndpoint = endpoint;
        if (FailOnApply)
            throw new SystemProxyException(SystemProxyErrorCode.ApplyFailed, "fake apply failure");
    }

    public void Restore(SystemProxyOriginalSettings original)
    {
        RestoreCount++;
        if (FailOnRestore)
            throw new SystemProxyException(SystemProxyErrorCode.RestoreFailed, "fake restore failure");
        _settings = original.Windows ?? throw new InvalidOperationException("fake backend expects a Windows section");
        _applied = null;
    }

    /// <summary>Simulates the user changing the operating system proxy after this app applied its endpoint.</summary>
    public void SetUserSettings(string proxyServer)
    {
        _settings = new WindowsProxySettings
        {
            ProxyEnable = WindowsRegistryValue.FromDWord(1),
            ProxyServer = WindowsRegistryValue.FromString(proxyServer),
        };
        _applied = null;
    }

    /// <summary>Simulates the operating system already holding the captured original settings.</summary>
    public void SetOriginalSettings()
    {
        _settings = InitialSettings;
        _applied = null;
    }

    /// <summary>Simulates a backend that still has its proxy applied for <paramref name="endpoint"/>.</summary>
    public void SetAppliedSettings(SystemProxyEndpoint endpoint)
    {
        _settings = AppliedSettings(endpoint);
        _applied = endpoint;
        LastAppliedEndpoint = endpoint;
    }

    public static WindowsProxySettings AppliedSettings(SystemProxyEndpoint endpoint) => new()
    {
        ProxyEnable = WindowsRegistryValue.FromDWord(1),
        ProxyServer = WindowsRegistryValue.FromString($"http={endpoint};https={endpoint}"),
        ProxyOverride = WindowsRegistryValue.FromString("<local>"),
        AutoConfigUrl = null,
    };
}

internal sealed class SystemProxyTempDir : IDisposable
{
    public SystemProxyTempDir()
    {
        DirectoryPath = Directory.CreateTempSubdirectory("tsubasa-sysproxy-cli-").FullName;
    }

    public string DirectoryPath { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed record SystemProxyCliRun(int ExitCode, string Stdout, string Stderr)
{
    public JsonElement Json()
    {
        using JsonDocument document = JsonDocument.Parse(Stdout);
        return document.RootElement.Clone();
    }
}

internal static class SystemProxyCliTestHost
{
    public static async Task<SystemProxyCliRun> RunAsync(
        FakeSystemProxyBackend backend,
        string dataDirectory,
        params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exitCode = await SystemProxyCommand.RunAsync(
            args,
            stdout,
            stderr,
            CancellationToken.None,
            _ => new SystemProxyManager(backend, new SystemProxyLedgerStore(dataDirectory)));
        return new SystemProxyCliRun(exitCode, stdout.ToString(), stderr.ToString());
    }

    public static void AssertJsonPropertyNames(JsonElement element, params string[] expected)
    {
        string[] actual = element.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        string[] wanted = expected.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(wanted, actual);
    }
}

/// <summary>Write-only control-event capture for in-process socks5 sessions.</summary>
internal sealed class ControlEventCaptureStream : Stream
{
    private readonly object _sync = new();
    private readonly MemoryStream _buffer = new();

    public string Text
    {
        get
        {
            lock (_sync) return Encoding.UTF8.GetString(_buffer.GetBuffer(), 0, checked((int)_buffer.Length));
        }
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_sync) _buffer.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        lock (_sync) _buffer.Write(buffer);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }
}
