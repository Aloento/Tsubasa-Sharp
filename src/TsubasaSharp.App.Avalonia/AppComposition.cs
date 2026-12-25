using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Threading;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation;
using TsubasaSharp.Presentation.Localization;
#if !ANDROID
using TsubasaSharp.SystemProxy;
#endif

namespace TsubasaSharp.App.Avalonia;

/// <summary>
/// Wires the Avalonia shell to the real client controller, profile catalog, latency probe and
/// (on desktop) the system proxy manager. One instance lives for the lifetime of the application.
/// </summary>
public sealed class AppComposition : IDisposable
{
    private readonly ClientSessionCoordinatorService _session;
    private readonly ISystemProxyService? _proxyService;
    private bool _disposed;

    private AppComposition(
        ShellViewModel shell,
        FileUiPreferencesStore preferences,
        ClientSessionCoordinatorService session,
        ISystemProxyService? proxyService)
    {
        Shell = shell;
        Preferences = preferences;
        _session = session;
        _proxyService = proxyService;
    }

    public ShellViewModel Shell { get; }
    public FileUiPreferencesStore Preferences { get; }

    public static AppComposition Create()
    {
        LocalizationService loc = LocalizationService.Shared;
        FileUiPreferencesStore preferences = FileUiPreferencesStore.CreateDefault();
        UiPreferences loaded;
        try
        {
            loaded = preferences.Load();
        }
        catch (Exception)
        {
            loaded = UiPreferences.Default;
        }

        loc.SetLanguage(loaded.Language);

        // Passwords only live in this process for the current run. The provider prefers the
        // password entered in the UI and falls back to the profile's environment variable.
        var passwords = new ProfilePasswordStore();
        var options = new ClientSessionOptions { PasswordProvider = passwords.ResolveFor };
        var catalog = new ProfileCatalogService(new ClientProfileCatalog(AppPaths.ProfilesDirectory));
        var probe = new NodeLatencyProbe();
        ISystemProxyService? proxyService = null;
        ISystemProxyCapture? capture = null;
#if !ANDROID
        var systemProxy = new AvaloniaSystemProxyService(new SystemProxyManager(AppPaths.DataDirectory));
        proxyService = systemProxy;
        capture = systemProxy;
#endif
        var coordinator = new ClientSessionCoordinator(options, capture);
        var session = new ClientSessionCoordinatorService(coordinator, action => Dispatcher.UIThread.Post(action));
        // Android implicit usings bring Android.App.Application into scope; qualify Avalonia explicitly.
        string avaloniaVersion = typeof(global::Avalonia.Application).Assembly.GetName().Version?.ToString(3) ?? "—";
        var info = new AppInfo(
            GetAppVersion(),
            RuntimeInformation.FrameworkDescription,
            "Avalonia " + avaloniaVersion,
            RuntimeInformation.OSDescription);
        var shell = new ShellViewModel(
            loc,
            session,
            catalog,
            probe,
            proxyService,
            preferences,
            info,
            TimeSpan.FromSeconds(3),
            passwords);
        return new AppComposition(shell, preferences, session, proxyService);
    }

    private static string GetAppVersion()
    {
        Assembly assembly = typeof(AppComposition).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            int plus = informational.IndexOf('+', StringComparison.Ordinal);
            return plus > 0 ? informational[..plus] : informational;
        }

        return assembly.GetName().Version?.ToString(3) ?? "—";
    }

    /// <summary>Best-effort shutdown: the engine is stopped and a system proxy applied by this app is restored.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            Shell.Dispose();
        }
        catch (Exception)
        {
            // Never let UI teardown prevent the engine and proxy from being restored.
        }

        bool sessionCleaned = false;
        try
        {
            // The coordinator restores an owned OS proxy, writes the failure into its snapshot and
            // keeps the backend ledger when restoration cannot be confirmed.
            sessionCleaned = _session.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(15));
        }
        catch (Exception)
        {
            // Process exit will finish any remaining cleanup.
        }

        try
        {
            // Do not dispose the adapter gate while its coordinator cleanup may still be running.
            if (sessionCleaned && _proxyService is IDisposable disposable)
                disposable.Dispose();
        }
        catch (Exception)
        {
            // The manager records failures in its snapshot and preserves its restore ledger.
        }
    }
}
