using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Button = Avalonia.Controls.Button;
using Application = Avalonia.Application;
using Avalonia.Styling;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.App.Avalonia;

public partial class MainShellView : UserControl
{
    private sealed record PageInfo(string Title, string Subtitle, string Kicker, string EmptyTitle, string EmptyDescription, string Chip);

    private static readonly PageInfo[] Pages =
    [
        new("仪表盘", "状态、载体与下一步。", "", "", "", ""),
        new("节点", "管理节点与配置入口。", "NETWORK / NODES", "尚无节点", "M1 接入分享 URI 与配置文件后，节点、延迟、可用性与载体将在这里列出。", "空状态 · 节点"),
        new("连接", "实时连接与规则命中。", "NETWORK / CONNECTIONS", "尚无连接", "内核启动后，这里显示实时连接、出站与规则命中；当前没有数据面。", "空状态 · 连接"),
        new("日志", "应用与内核事件。", "OBSERVABILITY / LOGS", "尚无日志", "日志源还没有接入。M1 起按级别过滤，并对敏感字段做脱敏。", "空状态 · 日志"),
        new("设置", "外观与外壳信息。", "PREFERENCES / SHELL", "", "", ""),
    ];

    private readonly Button[] _navButtons;
    private readonly Button[] _tabButtons;
    private readonly string _themeFile;
    private string _themePreference = "Light";
    private bool _hasLaidOut;

    public MainShellView()
    {
        InitializeComponent();
        _navButtons = [Nav0, Nav1, Nav2, Nav3, Nav4];
        _tabButtons = [Tab0, Tab1, Tab2, Tab3, Tab4];
        _themeFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TsubasaSharp",
            "shell-theme.txt");

        ApplyTheme(LoadThemePreference(), persist: false);
        LoadClientProfile();
        ShowPage(0);
        SizeChanged += (_, _) => ApplyResponsiveLayout(Bounds.Width < 820);
        Loaded += (_, _) => ApplyResponsiveLayout(Bounds.Width < 820);
    }

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: not null } button && int.TryParse(button.Tag.ToString(), out var index))
            ShowPage(index);
    }

    private void LoadClientProfile()
    {
        var store = new ProfileStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TsubasaSharp",
            "client-profile.json"));
        ClientProfile profile;
        try
        {
            profile = store.Load();
        }
        catch (ProfileStoreException ex) when (ex.Error == ProfileStoreError.NotFound)
        {
            profile = ClientProfile.DefaultChinaLossy;
            try { store.Save(profile); }
            catch (ProfileStoreException) { /* read-only profile: still show candidate in memory */ }
        }
        catch (ProfileStoreException ex)
        {
            ClientProfileTitle.Text = "配置不可用 · " + ex.Error;
            ClientProfileSummary.Text = "不会静默覆盖已有文件；请修复或移走本地配置后重试。引擎未启动。";
            return;
        }

        ClientProfileTitle.Text = profile.Name + " · " + profile.ServerHost + ":" + profile.ServerPort;
        ClientProfileSummary.Text = $"FEC gen={profile.FecGeneration} repairs={profile.FecRepairs}; HARQ={profile.Harq}; reorder={profile.Reorder}; obfs={profile.ObfsPrefix}. 口令仅从环境变量 {profile.PasswordEnvironmentVariable} 引用；此页不连接，也不表示已连接。此处 china-lossy-v1 是 M6 配置壳层的历史静态候选，不驱动引擎。CLI 默认先 basic 探测，触发后单向上锁 FEC gen=16 repairs=8 HARQ，对端收到 FEC 后也保护其发送方向。";
    }

    private void OnOpenPlanClick(object? sender, RoutedEventArgs e) => PlanHint.IsVisible = !PlanHint.IsVisible;

    private void OnQuickThemeClick(object? sender, RoutedEventArgs e) =>
        ApplyTheme(_themePreference == "Dark" ? "Light" : "Dark", persist: true);

    private void OnThemeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: not null } button)
            ApplyTheme(button.Tag.ToString() ?? "Light", persist: true);
    }

    private void ShowPage(int index)
    {
        if (index < 0 || index >= Pages.Length) return;
        var page = Pages[index];
        PageTitle.Text = page.Title;
        PageSubtitle.Text = page.Subtitle;
        DashboardPanel.IsVisible = index == 0;
        PlaceholderPanel.IsVisible = index is > 0 and < 4;
        SettingsPanel.IsVisible = index == 4;
        if (PlaceholderPanel.IsVisible)
        {
            PlaceholderKicker.Text = page.Kicker;
            PlaceholderTitle.Text = page.EmptyTitle;
            PlaceholderDescription.Text = page.EmptyDescription;
            PlaceholderChip.Text = page.Chip;
        }

        for (var i = 0; i < _navButtons.Length; i++)
        {
            SetSelected(_navButtons[i], i == index);
            SetSelected(_tabButtons[i], i == index);
        }
    }

    private void ApplyTheme(string preference, bool persist)
    {
        _themePreference = preference is "Dark" or "System" ? preference : "Light";
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = _themePreference switch
            {
                "Dark" => ThemeVariant.Dark,
                "System" => ThemeVariant.Default,
                _ => ThemeVariant.Light,
            };
        }

        QuickThemeButton.Content = _themePreference switch
        {
            "Dark" => "浅色",
            "Light" => "深色",
            _ => "明暗切换",
        };
        SetSelected(ThemeLightButton, _themePreference == "Light");
        SetSelected(ThemeDarkButton, _themePreference == "Dark");
        SetSelected(ThemeSystemButton, _themePreference == "System");

        if (persist) SaveThemePreference();
    }

    private string LoadThemePreference()
    {
        try
        {
            if (File.Exists(_themeFile))
            {
                var value = File.ReadAllText(_themeFile).Trim();
                if (value is "Light" or "Dark" or "System") return value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only profile must not prevent the shell from opening.
        }
        return "Light";
    }

    private void SaveThemePreference()
    {
        try
        {
            var directory = Path.GetDirectoryName(_themeFile);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(_themeFile, _themePreference);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Theme persistence is best-effort; the in-memory selection still applies.
        }
    }

    private void ApplyResponsiveLayout(bool narrow)
    {
        if (_hasLaidOut && Sidebar.IsVisible == !narrow) return;
        _hasLaidOut = true;
        RootGrid.ColumnDefinitions[0].Width = narrow ? new GridLength(0) : new GridLength(236);
        Sidebar.IsVisible = !narrow;
        BottomNav.IsVisible = narrow;
        ContentRoot.Margin = narrow ? new Thickness(18, 20, 18, 22) : new Thickness(32, 26, 32, 30);

        var columnWidth = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        MetricGrid.ColumnDefinitions[1].Width = columnWidth;
        MetricGrid.ColumnDefinitions[2].Width = columnWidth;
        Grid.SetColumn(Metric1, narrow ? 0 : 1);
        Grid.SetRow(Metric1, narrow ? 1 : 0);
        Grid.SetColumn(Metric2, narrow ? 0 : 2);
        Grid.SetRow(Metric2, narrow ? 2 : 0);
        ArrangePair(InfoGrid, Info1, narrow);
        ArrangePair(SettingsGrid, SettingsInfo1, narrow);
    }

    private static void ArrangePair(Grid grid, Control second, bool narrow)
    {
        grid.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(second, narrow ? 0 : 1);
        Grid.SetRow(second, narrow ? 1 : 0);
    }

    private static void SetSelected(Button button, bool selected)
    {
        if (selected)
        {
            if (!button.Classes.Contains("selected")) button.Classes.Add("selected");
        }
        else
        {
            button.Classes.Remove("selected");
        }
    }
}
