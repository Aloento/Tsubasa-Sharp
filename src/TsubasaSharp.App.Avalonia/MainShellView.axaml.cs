using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TsubasaSharp.Presentation;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.App.Avalonia;

public partial class MainShellView : UserControl
{
    private const double NarrowBreakpoint = 820;
    private ShellViewModel? _shell;
    private ShellViewModel? _initializedShell;
    private CancellationTokenSource? _copyFeedbackCts;
    private CancellationTokenSource? _logsCopyFeedbackCts;
    private CancellationTokenSource? _logsExportFeedbackCts;
    private CancellationTokenSource? _shareCopyFeedbackCts;
    private LogExportWorkflow? _logExportWorkflow;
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
            _shell.ShareImport.PropertyChanged -= OnShareImportPropertyChanged;
            _shell.Nodes.Export.PropertyChanged -= OnProfileExportPropertyChanged;
        }

        _shell = shell;
        _logExportWorkflow = null;
        if (shell is null)
            return;

        shell.PropertyChanged += OnShellPropertyChanged;
        shell.Logs.FilteredLogs.CollectionChanged += OnLogsCollectionChanged;
        shell.Logs.PropertyChanged += OnLogsPropertyChanged;
        shell.ShareImport.PropertyChanged += OnShareImportPropertyChanged;
        shell.Nodes.Export.PropertyChanged += OnProfileExportPropertyChanged;
        if (IsLoaded || VisualRoot is not null)
            _ = EnsureInitializedAsync();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape)
            return;
        if (_shell?.Nodes.Export.IsOpen == true)
        {
            e.Handled = true;
            _shell.Nodes.Export.Close();
        }
        else if (_shell?.ShareImport.IsOpen == true)
        {
            e.Handled = true;
            _shell.ShareImport.Close();
        }
    }

    private void OnShareImportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShareImportViewModel.IsOpen) && _shell?.ShareImport.IsOpen == true)
            Dispatcher.UIThread.Post(FocusShareImportInput, DispatcherPriority.ContextIdle);
    }

    private void OnProfileExportPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProfileExportViewModel.IsOpen) && _shell?.Nodes.Export.IsOpen == true)
            Dispatcher.UIThread.Post(FocusProfileExportDialog, DispatcherPriority.ContextIdle);
    }

    private void FocusProfileExportDialog()
    {
        if (_shell?.Nodes.Export.IsOpen != true)
            return;
        TextBox? box = this.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(control => string.Equals(control.Name, "ProfileExportPreviewTextBox", StringComparison.Ordinal));
        box?.Focus();
    }

    private void FocusShareImportInput()
    {
        if (_shell?.ShareImport.IsOpen != true)
            return;
        TextBox? box = this.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(control => string.Equals(control.Name, "ShareUriTextBox", StringComparison.Ordinal));
        box?.Focus();
    }

    private void OnOpenShareImportClick(object? sender, RoutedEventArgs e) => _shell?.ShareImport.Open();

    private void OnCreateFirstProfileClick(object? sender, RoutedEventArgs e) => _shell?.BeginFirstRunProfileSetup();

    private async void OnPickShareFileClick(object? sender, RoutedEventArgs e)
    {
        ShareImportViewModel? share = _shell?.ShareImport;
        if (share is null || share.IsBusy || share.HasPendingOverwrite)
            return;
        try
        {
            IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null)
            {
                share.ReportFilePickerUnavailable();
                return;
            }

            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = _shell!.Localization[LocKeys.SharePanelImportFile],
                AllowMultiple = false,
                FileTypeFilter = new[] { FilePickerFileTypes.All },
            });
            if (files.Count == 0)
                return;
            string? path = files[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
            {
                share.ReportFilePickerUnavailable();
                return;
            }
            await share.ImportFileAsync(path);
        }
        catch (Exception)
        {
            share.ReportFilePickerUnavailable();
        }
    }

    private async void OnCopyShareUriClick(object? sender, RoutedEventArgs e)
    {
        if (_shell is null)
            return;
        DashboardViewModel dashboard = _shell.Dashboard;
        string? uri = dashboard.BuildShareUri();
        bool copied = false;
        try
        {
            IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null && !string.IsNullOrEmpty(uri))
            {
                await clipboard.SetTextAsync(uri);
                copied = true;
            }
        }
        catch (Exception)
        {
            copied = false;
        }
        finally
        {
            uri = null;
        }

        dashboard.ReportShareCopyResult(copied);
        _shareCopyFeedbackCts?.Cancel();
        _shareCopyFeedbackCts?.Dispose();
        var cts = new CancellationTokenSource();
        _shareCopyFeedbackCts = cts;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), cts.Token);
            dashboard.ClearShareCopyFeedback();
        }
        catch (OperationCanceledException)
        {
            // A newer copy result replaces this one.
        }
    }

    private async void OnCopySecretFreeExportClick(object? sender, RoutedEventArgs e)
    {
        ProfileExportViewModel? export = _shell?.Nodes.Export;
        if (export is null)
            return;
        string text = export.SecretFreeOutput;
        bool copied = await TryCopyToClipboardAsync(text);
        export.ReportSecretFreeCopyResult(copied);
    }

    private async void OnCopyProfileShareUriClick(object? sender, RoutedEventArgs e)
    {
        ProfileExportViewModel? export = _shell?.Nodes.Export;
        if (export is null)
            return;
        string text = export.ShareUriOutput;
        bool copied = await TryCopyToClipboardAsync(text);
        export.ReportShareUriCopyResult(copied);
    }

    private async void OnSaveSecretFreeExportClick(object? sender, RoutedEventArgs e)
    {
        if (_shell?.Nodes.Export is { } export)
            await PickAndSaveProfileExportAsync(export, shareUri: false);
    }

    private async void OnSaveProfileShareUriClick(object? sender, RoutedEventArgs e)
    {
        if (_shell?.Nodes.Export is { } export)
            await PickAndSaveProfileExportAsync(export, shareUri: true);
    }

    private async Task<bool> TryCopyToClipboardAsync(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        try
        {
            IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
                return false;
            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task PickAndSaveProfileExportAsync(ProfileExportViewModel export, bool shareUri)
    {
        if (_shell is null || export.IsBusy)
            return;
        bool json = !shareUri && export.SelectedFormat.Value == ProfileExportFormat.Json;
        string extension = json ? ".json" : ".txt";
        IStorageFile? file;
        try
        {
            IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null)
            {
                export.ReportFilePickerUnavailable();
                return;
            }
            string filterName = _shell.Localization[json ? LocKeys.ProfileExportFormatJson : LocKeys.ProfileExportFormatText];
            file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = _shell.Localization[shareUri ? LocKeys.ProfileExportShareTitle : LocKeys.ProfileExportTitle],
                SuggestedFileName = shareUri ? export.SuggestedShareUriFileName : export.SuggestedSecretFreeFileName,
                DefaultExtension = extension.TrimStart('.'),
                FileTypeChoices = new[]
                {
                    new FilePickerFileType(filterName)
                    {
                        Patterns = new[] { "*" + extension },
                        MimeTypes = new[] { json ? "application/json" : "text/plain" },
                    },
                },
            });
        }
        catch (Exception)
        {
            export.ReportFilePickerUnavailable();
            return;
        }
        if (file is null)
            return;
        string? path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            export.ReportFilePickerUnavailable();
            return;
        }
        if (shareUri)
            await export.SaveShareUriAsync(path);
        else
            await export.SaveSecretFreeAsync(path);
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

    private async void OnCopyLogsClick(object? sender, RoutedEventArgs e)
    {
        if (_shell is null)
            return;

        LogsViewModel logs = _shell.Logs;
        string text = logs.BuildCopyText();
        int count = logs.FilteredLogs.Count;
        bool copied = false;
        if (count > 0)
        {
            try
            {
                IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is not null)
                {
                    await clipboard.SetTextAsync(text);
                    copied = true;
                }
            }
            catch (Exception)
            {
                copied = false;
            }
        }

        logs.ReportCopyResult(copied, count);
        _logsCopyFeedbackCts?.Cancel();
        _logsCopyFeedbackCts?.Dispose();
        var cts = new CancellationTokenSource();
        _logsCopyFeedbackCts = cts;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
            logs.ClearCopyFeedback();
        }
        catch (OperationCanceledException)
        {
            // A newer copy result replaces this one.
        }
    }

    private async void OnSaveLogsClick(object? sender, RoutedEventArgs e)
    {
        if (_shell is null)
            return;

        LogsViewModel logs = _shell.Logs;
        LogExportWorkflow workflow = _logExportWorkflow ??= new LogExportWorkflow(logs, PickLogExportStreamAsync);
        LogExportResult result = await workflow.SaveAsync(_shell.Localization[LocKeys.LogsExport], DateTimeOffset.Now);
        if (!result.HasFeedback)
            return;

        _logsExportFeedbackCts?.Cancel();
        _logsExportFeedbackCts?.Dispose();
        var cts = new CancellationTokenSource();
        _logsExportFeedbackCts = cts;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), cts.Token);
            logs.ClearExportFeedback();
        }
        catch (OperationCanceledException)
        {
            // A newer save result replaces this one.
        }
    }

    private async Task<Stream?> PickLogExportStreamAsync(string title, string suggestedFileName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IStorageProvider? storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
            throw new InvalidOperationException("The platform save dialog is unavailable.");

        IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = "txt",
            FileTypeChoices = new[]
            {
                new FilePickerFileType(title)
                {
                    Patterns = new[] { "*.txt" },
                    MimeTypes = new[] { "text/plain" },
                },
            },
        });
        if (file is null)
            return null;

        string? path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
            throw new IOException("The chosen save location is not a local file.");
        return LogExportWorkflow.OpenFileForOverwrite(path);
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
