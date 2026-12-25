using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using TsubasaSharp.Presentation;
using Application = Avalonia.Application;

namespace TsubasaSharp.App.Avalonia;

public partial class App : Application
{
    private AppComposition? _composition;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        AppComposition composition = AppComposition.Create();
        _composition = composition;
        ShellViewModel shell = composition.Shell;
        ApplyTheme(shell.Settings.SelectedTheme);
        shell.ThemeChanged += (_, _) => ApplyTheme(shell.Settings.SelectedTheme);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow { DataContext = shell };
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
