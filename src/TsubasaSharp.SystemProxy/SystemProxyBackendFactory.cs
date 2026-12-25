namespace TsubasaSharp.SystemProxy;

/// <summary>Selects the backend for the current operating system and environment.</summary>
public static class SystemProxyBackendFactory
{
    /// <summary>
    /// Returns the Windows, GNOME gsettings, or macOS networksetup backend when the current environment
    /// supports it, otherwise an <see cref="UnsupportedSystemProxyBackend"/>. Never throws for an
    /// unsupported environment.
    /// </summary>
    public static ISystemProxyBackend CreateDefault()
    {
        if (OperatingSystem.IsWindows())
        {
            var backend = new WindowsSystemProxyBackend();
            if (backend.IsSupported)
            {
                return backend;
            }

            return new UnsupportedSystemProxyBackend("No usable Windows registry backend is available.");
        }

        if (OperatingSystem.IsLinux())
        {
            var backend = new GsettingsSystemProxyBackend();
            if (backend.IsSupported)
            {
                return backend;
            }

            return new UnsupportedSystemProxyBackend(
                "The GNOME proxy schema is not available (gsettings is missing, has no session bus, or org.gnome.system.proxy could not be read).");
        }

        if (OperatingSystem.IsMacOS())
        {
            var backend = new MacOsSystemProxyBackend();
            if (backend.IsSupported)
            {
                return backend;
            }

            return new UnsupportedSystemProxyBackend("The macOS networksetup tool is not available.");
        }

        return new UnsupportedSystemProxyBackend("This operating system has no system proxy backend.");
    }
}

/// <summary>Backend used when the current environment cannot manage the system proxy.</summary>
public sealed class UnsupportedSystemProxyBackend : ISystemProxyBackend
{
    public const string BackendName = "unsupported";

    public UnsupportedSystemProxyBackend(string? reason = null)
    {
        Reason = string.IsNullOrWhiteSpace(reason)
            ? "No usable system proxy backend is available in this environment."
            : reason;
    }

    /// <summary>Human-readable explanation of why no backend is available.</summary>
    public string Reason { get; }

    public string Name => BackendName;

    public bool IsSupported => false;

    public SystemProxyRole SupportedRoles => SystemProxyRole.None;

    public SystemProxyOriginalSettings CaptureOriginal() => throw CreateException();

    public SystemProxySettingsMatch CompareWithLedger(SystemProxyLedger ledger) => throw CreateException();

    public void Apply(SystemProxyEndpoint endpoint) => throw CreateException();

    public void Restore(SystemProxyOriginalSettings original) => throw CreateException();

    private SystemProxyException CreateException() => new(SystemProxyErrorCode.Unsupported, Reason);
}
