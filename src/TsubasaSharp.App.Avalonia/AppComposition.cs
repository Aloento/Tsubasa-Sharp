using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Threading;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation;
using TsubasaSharp.Presentation.Localization;
#if !ANDROID && !IOS
using TsubasaSharp.SystemProxy;
#endif
#if ANDROID
using TsubasaSharp.App.Avalonia.Platforms.Android;
#endif
#if IOS
using TsubasaSharp.App.Avalonia.Platforms.iOS;
#endif

namespace TsubasaSharp.App.Avalonia;

/// <summary>
/// Wires the Avalonia shell to the real client controller, profile catalog, latency probe and
/// (on desktop) the system proxy manager. Android projects the VpnService lifecycle through the
/// Android session adapter, and iOS drives the packet-tunnel Network Extension (its separate extension
/// process carries the data plane) through the iOS session adapter. One instance lives for the
/// lifetime of the application.
/// </summary>
public sealed class AppComposition : IDisposable
{
    private readonly IClientSessionService _session;
    private readonly ISystemProxyService? _proxyService;
#if ANDROID
    private readonly IDisposable _passwordProviderRegistration;
#endif
    private bool _disposed;

    private AppComposition(
        ShellViewModel shell,
        FileUiPreferencesStore preferences,
        IClientSessionService session,
        ISystemProxyService? proxyService
#if ANDROID
        , IDisposable passwordProviderRegistration
#endif
        )
    {
        Shell = shell;
        Preferences = preferences;
        _session = session;
        _proxyService = proxyService;
#if ANDROID
        _passwordProviderRegistration = passwordProviderRegistration;
#endif
    }

    public ShellViewModel Shell { get; }
    public FileUiPreferencesStore Preferences { get; }

    public static AppComposition Create(Action? onElevatedHandoffCompleted = null)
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
        var catalog = new ProfileCatalogService(new ClientProfileCatalog(AppPaths.ProfilesDirectory));
        var probe = new NodeLatencyProbe();
        ISystemProxyService? proxyService = null;
        IClientSessionService session;
#if ANDROID
        // The desktop session service hosts a CLI child process that is not shipped in the APK. Android
        // starts through VpnService consent and publishes updates from the foreground service instead.
        TsubasaVpnAndroidHost.EnsureInitialized();
        session = new TsubasaVpnSessionService(
            action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            },
            static () => MainActivity.Current,
            static () => MainActivity.Current?.ApplicationContext ?? global::Android.App.Application.Context);
#elif IOS
        // iOS starts its own packet-tunnel Network Extension through NETunnelProviderManager; the adapter
        // keeps the shared UI session model in sync with the system VPN status. Like Android it never
        // launches the desktop CLI child process.
        session = new IosSessionService(
            action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            },
            passwords);
#else
        // Prefer the CLI bundled with the desktop payload (app/../cli, cli/, or the macOS bundle sibling)
        // so TUN and the engine work in packaged installs; an explicit TSUBASA_CLI_PATH still wins.
        string? bundledCli = BundledCliLocator.TryFind();
        string? cliOverride = bundledCli is not null && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ClientCliLocator.EnvironmentVariable))
            ? bundledCli
            : null;
        CaptureModeSessionService? captureService = null;
        CapturePreferences capturePreferences = CapturePreferences.Default;
        var options = new ClientSessionOptions
        {
            PasswordProvider = passwords.ResolveFor,
            CliPath = cliOverride,
            // Evaluate the listener role at each launch so a preference change applies to the next session.
            ProxyProtocolProvider = () => captureService?.Preferences.ProxyProtocol ?? capturePreferences.ProxyProtocol,
        };
        // Capture method and TUN options persist across restarts; TUN is the fresh-install default only on platforms with a TUN host.
        FileCapturePreferencesStore captureStore = FileCapturePreferencesStore.CreateDefault();
        try
        {
            capturePreferences = captureStore.Load().NormalizeForPlatform(CapturePreferences.CurrentPlatform);
        }
        catch (Exception)
        {
            // A broken or unreadable capture preferences file displays the platform default here; CaptureModeSessionService
            // separately records the invalid file and refuses to launch capture until the user saves valid settings.
        }
        var elevation = new DesktopElevationService();
        var systemProxy = new AvaloniaSystemProxyService(new SystemProxyManager(AppPaths.DataDirectory));
        proxyService = systemProxy;
        ISystemProxyCapture? capture = systemProxy;
        var coordinator = new ClientSessionCoordinator(
            options,
            capture,
            capturePreferences.Mode == ClientCaptureMode.SystemProxy ? ClientCaptureMode.SystemProxy : ClientCaptureMode.None);
        var coordinatorService = new ClientSessionCoordinatorService(coordinator, action => Dispatcher.UIThread.Post(action));
        var tunService = new DesktopTunSessionService(new DesktopTunSessionOptions
        {
            SessionOptions = options,
            IsElevated = () => elevation.IsElevated,
            PreferencesProvider = () => captureService?.Preferences ?? capturePreferences,
            TempDirectoryRoot = options.TempDirectoryRoot,
        });
        captureService = new CaptureModeSessionService(
            coordinatorService,
            coordinatorService,
            tunService,
            captureStore,
            elevation,
            action => Dispatcher.UIThread.Post(action),
            onElevationHandoffCompleted: onElevatedHandoffCompleted);
        session = captureService;
#endif
        // Android implicit usings bring Android.App.Application into scope; qualify Avalonia explicitly.
        string avaloniaVersion = typeof(global::Avalonia.Application).Assembly.GetName().Version?.ToString(3) ?? "—";
        var info = new AppInfo(
            GetAppVersion(),
            RuntimeInformation.FrameworkDescription,
            "Avalonia " + avaloniaVersion,
            RuntimeInformation.OSDescription);
        IUpdateService? updateService = null;
#if !ANDROID && !IOS
        // Desktop only: mobile heads compile Presentation as source and do not reference the Update library.
        updateService = AvaloniaUpdateService.CreateDefault(info.Version);
#endif
        var shell = new ShellViewModel(
            loc,
            session,
            catalog,
            probe,
            proxyService,
            preferences,
            info,
            TimeSpan.FromSeconds(3),
            passwords,
            updateService);
#if ANDROID
        // Share the exact in-memory store owned by the shell and password prompt with the VPN engine host.
        IDisposable passwordProviderRegistration = TsubasaVpnAndroidHost.RegisterPasswordProvider(
            (profileId, profile) => passwords.ResolveFor(profileId, profile));
        return new AppComposition(shell, preferences, session, proxyService, passwordProviderRegistration);
#else
        return new AppComposition(shell, preferences, session, proxyService);
#endif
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
#if ANDROID
            sessionCleaned = _session is IAsyncDisposable androidSession &&
                androidSession.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(15));
#elif IOS
            sessionCleaned = _session is IAsyncDisposable iosSession &&
                iosSession.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(15));
#else
            sessionCleaned = _session is IAsyncDisposable desktopSession &&
                desktopSession.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(15));
#endif
        }
        catch (Exception)
        {
            // Process exit will finish any remaining cleanup.
        }

#if ANDROID
        try
        {
            // Release the process-memory password store from the VPN host even if session teardown failed.
            _passwordProviderRegistration.Dispose();
        }
        catch (Exception)
        {
            // Registration is process-local; a failed release must not prevent the rest of shutdown.
        }
#elif !IOS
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
#endif
    }
}
