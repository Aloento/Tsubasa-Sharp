using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using TsubasaSharp.Presentation;
using Application = Avalonia.Application;

namespace TsubasaSharp.App.Avalonia;

public partial class App : Application
{
    private AppComposition? _composition;
    internal static DesktopElevationHandoffClient? PendingElevationHandoff { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        IClassicDesktopStyleApplicationLifetime? desktop = ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        // The unelevated instance stays open while the OS prompt is pending. Only after the elevated
        // clone proves its window opened does the original retire, avoiding two interactive controllers.
        AppComposition composition = AppComposition.Create(desktop is null ? null : () => Dispatcher.UIThread.Post(() => desktop.Shutdown()));
        _composition = composition;
        ShellViewModel shell = composition.Shell;
        ApplyTheme(shell.Settings.SelectedTheme);
        shell.ThemeChanged += (_, _) => ApplyTheme(shell.Settings.SelectedTheme);

        if (desktop is not null)
        {
            var window = new MainWindow { DataContext = shell };
            if (PendingElevationHandoff is { } handoff)
            {
                PendingElevationHandoff = null;
                window.Opened += (_, _) => handoff.TrySignalReady();
            }
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => composition.Dispose();
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activity)
        {
            activity.MainViewFactory = () => new MainShellView { DataContext = shell };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = new MainShellView { DataContext = shell };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Applies the persisted theme preference to the app; System follows the OS setting.</summary>
    public static void ApplyTheme(ThemePreference preference)
    {
        if (Current is not { } app)
            return;
        app.RequestedThemeVariant = preference switch
        {
            ThemePreference.Dark => ThemeVariant.Dark,
            ThemePreference.System => ThemeVariant.Default,
            _ => ThemeVariant.Light,
        };
    }
}
