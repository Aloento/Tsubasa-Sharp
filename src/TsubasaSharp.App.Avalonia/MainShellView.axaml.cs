using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TsubasaSharp.Presentation;

namespace TsubasaSharp.App.Avalonia;

public partial class MainShellView : UserControl
{
    private const double NarrowBreakpoint = 820;
    private ShellViewModel? _shell;
    private ShellViewModel? _initializedShell;
    private CancellationTokenSource? _copyFeedbackCts;
    private bool _narrowLayoutApplied;

    public MainShellView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ApplyResponsiveLayout(e.NewSize.Width);
        AttachedToVisualTree += (_, _) =>
        {
            ApplyResponsiveLayout(Bounds.Width);
            _ = EnsureInitializedAsync();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty)
            AttachShell(DataContext as ShellViewModel);
    }

    private void AttachShell(ShellViewModel? shell)
    {
        if (ReferenceEquals(_shell, shell))
            return;

        if (_shell is not null)
        {
            _shell.PropertyChanged -= OnShellPropertyChanged;
            _shell.Logs.FilteredLogs.CollectionChanged -= OnLogsCollectionChanged;
            _shell.Logs.PropertyChanged -= OnLogsPropertyChanged;
        }

        _shell = shell;
        if (shell is null)
            return;

        shell.PropertyChanged += OnShellPropertyChanged;
        shell.Logs.FilteredLogs.CollectionChanged += OnLogsCollectionChanged;
        shell.Logs.PropertyChanged += OnLogsPropertyChanged;
        if (IsLoaded || VisualRoot is not null)
            _ = EnsureInitializedAsync();
    }

    private async Task EnsureInitializedAsync()
    {
        ShellViewModel? shell = _shell;
        if (shell is null || ReferenceEquals(_initializedShell, shell))
            return;
        _initializedShell = shell;
        try
        {
            await shell.InitializeAsync();
        }
        catch (Exception)
        {
            // Initialization is best-effort; each page exposes its own localized error state.
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.CurrentPageViewModel) or nameof(ShellViewModel.CurrentPage))
        {
            // The new page template is applied during the next layout pass; scroll afterwards.
            Dispatcher.UIThread.Post(TryScrollLogsToEnd, DispatcherPriority.Background);
        }
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueLogScroll();

    private void OnLogsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LogsViewModel.AutoScroll))
            QueueLogScroll();
    }

    private void QueueLogScroll()
    {
        if (_shell is null || !_shell.Logs.AutoScroll)
            return;
        Dispatcher.UIThread.Post(TryScrollLogsToEnd, DispatcherPriority.Background);
    }

    private void TryScrollLogsToEnd()
    {
        if (_shell is null || !_shell.Logs.AutoScroll)
            return;
        int count = _shell.Logs.FilteredLogs.Count;
        if (count == 0)
            return;

        ListBox? list = this.GetVisualDescendants()
            .OfType<ListBox>()
            .FirstOrDefault(control => string.Equals(control.Name, "LogsList", StringComparison.Ordinal));
        if (list is not null)
            list.ScrollIntoView(count - 1);
    }

    private async void OnCopyEndpointClick(object? sender, RoutedEventArgs e)
    {
        if (_shell is null)
            return;

        DashboardViewModel dashboard = _shell.Dashboard;
        bool copied = false;
        try
        {
            IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null && dashboard.HasEndpoint)
            {
                await clipboard.SetTextAsync(dashboard.EndpointText);
                copied = true;
            }
        }
        catch (Exception)
        {
            copied = false;
        }

        dashboard.ReportCopyResult(copied);
        _copyFeedbackCts?.Cancel();
        _copyFeedbackCts?.Dispose();
        var cts = new CancellationTokenSource();
        _copyFeedbackCts = cts;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
            dashboard.ClearCopyFeedback();
        }
        catch (OperationCanceledException)
        {
            // A newer copy result replaces this one.
        }
    }

    private void ApplyResponsiveLayout(double width)
    {
        bool narrow = width > 0 && width < NarrowBreakpoint;
        if (_narrowLayoutApplied == narrow)
            return;
        _narrowLayoutApplied = narrow;

        Sidebar.IsVisible = !narrow;
        BottomNav.IsVisible = narrow;
        RootGrid.ColumnDefinitions[0].Width = narrow ? new GridLength(0) : new GridLength(236);
        ContentRoot.Margin = narrow ? new Thickness(16, 18, 16, 22) : new Thickness(32, 26, 32, 30);
    }
}
