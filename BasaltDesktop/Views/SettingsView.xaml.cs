using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BasaltDesktop.Services;

namespace BasaltDesktop.Views;

public partial class SettingsView : UserControl
{
    private bool _loaded;
    private readonly DispatcherTimer _savedTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Dictionary<string, (Border Root, TextBlock Check)> _themeTiles = new();

    public SettingsView()
    {
        InitializeComponent();
        BuildThemeTiles();
        _savedTimer.Tick += (_, _) =>
        {
            _savedTimer.Stop();
            SavedText.Text = "所有更改都会自动保存";
            SavedText.Foreground = (System.Windows.Media.Brush)FindResource("TextFaintBrush");
        };
        Loaded += (_, _) => RefreshView();
        IsVisibleChanged += (_, _) => { if (IsVisible && _loaded) RefreshView(); };
    }

    private static SolidColorBrush Fixed(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private void BuildThemeTiles()
    {
        ThemeGrid.Children.Clear();
        _themeTiles.Clear();
        foreach (var p in ThemeManager.Palettes)
        {
            var preview = new Border
            {
                Height = 46,
                CornerRadius = new CornerRadius(7),
                Background = Fixed(p.Bg),
                BorderBrush = Fixed(p.Border),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Margin = new Thickness(0, 0, 0, 9),
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var side = new Border { Background = Fixed(p.Sidebar) };
            Grid.SetColumn(side, 0);
            grid.Children.Add(side);
            var panel = new Border { Background = Fixed(p.Panel), BorderBrush = Fixed(p.Border), BorderThickness = new Thickness(1, 0, 1, 0) };
            Grid.SetColumn(panel, 1);
            var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
            lines.Children.Add(new Border { Height = 4, Width = 48, CornerRadius = new CornerRadius(2), Background = Fixed(p.Accent), HorizontalAlignment = HorizontalAlignment.Left });
            lines.Children.Add(new Border { Height = 4, Width = 68, CornerRadius = new CornerRadius(2), Background = Fixed(p.TextDim), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 0), Opacity = 0.8 });
            lines.Children.Add(new Border { Height = 4, Width = 36, CornerRadius = new CornerRadius(2), Background = Fixed(p.TextFaint), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 0), Opacity = 0.65 });
            panel.Child = lines;
            Grid.SetColumn(panel, 1);
            grid.Children.Add(panel);
            var dotWrap = new Border { Background = Fixed(p.Panel2), Padding = new Thickness(8, 0, 8, 0) };
            var dot = new System.Windows.Shapes.Ellipse { Width = 12, Height = 12, Fill = Fixed(p.Accent), VerticalAlignment = VerticalAlignment.Center };
            dotWrap.Child = dot;
            Grid.SetColumn(dotWrap, 2);
            grid.Children.Add(dotWrap);
            preview.Child = grid;

            var nameRow = new DockPanel();
            var check = new TextBlock { Text = "", FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(check, Dock.Right);
            nameRow.Children.Add(check);
            nameRow.Children.Add(new TextBlock { Text = p.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = ThemeManager.Brush("TextBrush"), VerticalAlignment = VerticalAlignment.Center });
            var desc = new TextBlock { Text = p.Desc, FontSize = 11.5, Foreground = ThemeManager.Brush("TextFaintBrush"), Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };

            var stack = new StackPanel();
            stack.Children.Add(preview);
            stack.Children.Add(nameRow);
            stack.Children.Add(desc);

            var tile = new Border
            {
                Child = stack,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 10, 10),
                Background = ThemeManager.Brush("ControlBgBrush"),
                BorderThickness = new Thickness(1.5),
                Tag = p.Id,
            };
            var btn = new Button
            {
                Content = tile,
                Tag = p.Id,
                Style = (Style)FindResource("ThemeTileButton"),
            };
            AutomationProperties.SetAutomationId(btn, $"ThemeTile_{p.Id}");
            AutomationProperties.SetName(btn, $"{p.Name} 主题");
            btn.Click += ThemeTile_Click;
            ThemeGrid.Children.Add(btn);
            _themeTiles[p.Id] = (tile, check);
        }
        UpdateThemeSelection();
    }

    private void UpdateThemeSelection()
    {
        foreach (var (id, (root, check)) in _themeTiles)
        {
            bool sel = id == ThemeManager.CurrentId;
            root.BorderBrush = ThemeManager.Brush(sel ? "AccentBrush" : "BorderBrush");
            root.Background = ThemeManager.Brush(sel ? "AccentSoftBrush" : "ControlBgBrush");
            check.Text = sel ? "✓ 已选" : "";
            check.Foreground = ThemeManager.Brush("AccentBrush");
        }
    }

    private void ThemeTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string id) return;
        if (id == ThemeManager.CurrentId) return;
        App.Settings.ThemeId = id;
        App.SettingsStore.Save();
        ThemeManager.Apply(id);
    }

    public void RefreshView()
    {
        var s = App.Settings;
        _loaded = false;
        AutoStartCheck.IsChecked = s.AutoStartServer;
        StopOnExitCheck.IsChecked = s.StopServerOnExit;
        MinTrayCheck.IsChecked = s.MinimizeToTray;
        ThinkDefaultCheck.IsChecked = s.Think;
        SrcAuto.IsChecked = s.DownloadSource is not ("hf" or "mirror");
        SrcHf.IsChecked = s.DownloadSource == "hf";
        SrcMirror.IsChecked = s.DownloadSource == "mirror";
        ProxyBox.Text = s.ProxyUrl ?? "";

        RootText.Text = AppPaths.RootDir;
        ExeText.Text = AppPaths.ExePath + (File.Exists(AppPaths.ExePath) ? "" : "  （未找到）");
        var cfg = App.Configs.FirstOrDefault(c => c.FileName == s.ConfigFile) ?? App.Configs.FirstOrDefault();
        ConfigText.Text = cfg == null ? "未找到配置文件" : cfg.FullPath;
        var key = AppPaths.ReadApiKey();
        KeyText.Text = File.Exists(AppPaths.ApiKeyFile)
            ? (key.Length > 0 ? key : "（api_key.txt 为空）") + "  ·  " + AppPaths.ApiKeyFile
            : "未找到 api_key.txt（引擎将以无密钥模式启动）";

        var ver = App.Server.Version;
        var engineVer = BasaltServer.FormatEngineVersion(ver);
        AboutEngineText.Text = $"项目：{BasaltServer.BrandName}  ·  引擎版本：{(string.IsNullOrEmpty(engineVer) ? "未知" : engineVer)}  ·  当前端口 {App.Api.Port}";
        UpdateThemeSelection();
        _loaded = true;
    }

    private void CopyKey_Click(object sender, RoutedEventArgs e)
    {
        var key = AppPaths.ReadApiKey();
        if (key.Length == 0) { SavedText.Text = "没有可复制的 API Key（api_key.txt 不存在或为空）"; return; }
        try { Clipboard.SetText(key); }
        catch { try { Clipboard.SetDataObject(key, true); } catch { SavedText.Text = "复制失败"; return; } }
        SavedText.Text = "API Key 已复制到剪贴板 ✓";
        SavedText.Foreground = (System.Windows.Media.Brush)FindResource("GreenBrush");
        _savedTimer.Stop();
        _savedTimer.Start();
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        var s = App.Settings;
        s.AutoStartServer = AutoStartCheck.IsChecked == true;
        s.StopServerOnExit = StopOnExitCheck.IsChecked == true;
        s.MinimizeToTray = MinTrayCheck.IsChecked == true;
        s.Think = ThinkDefaultCheck.IsChecked == true;
        App.SettingsStore.Save();
        SavedText.Text = "已保存 ✓";
        SavedText.Foreground = (System.Windows.Media.Brush)FindResource("GreenBrush");
        _savedTimer.Stop();
        _savedTimer.Start();
    }

    private void Source_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        App.Settings.DownloadSource = SrcHf.IsChecked == true ? "hf" : SrcMirror.IsChecked == true ? "mirror" : "auto";
        App.SettingsStore.Save();
        App.Downloader?.RebuildHttpClient();
        SavedText.Text = "已保存 ✓ · 新下载将使用该下载源";
        SavedText.Foreground = (System.Windows.Media.Brush)FindResource("GreenBrush");
        _savedTimer.Stop();
        _savedTimer.Start();
    }

    private void ProxyBox_LostFocus(object sender, RoutedEventArgs e) => ApplyProxy();
    private void ProxyBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) ApplyProxy();
    }

    private void ApplyProxy()
    {
        if (!_loaded) return;
        var v = (ProxyBox.Text ?? "").Trim();
        if (v == (App.Settings.ProxyUrl ?? "")) return;
        App.Settings.ProxyUrl = v;
        App.SettingsStore.Save();
        App.Downloader?.RebuildHttpClient();
        SavedText.Text = "已保存 ✓ · 代理设置已更新";
        SavedText.Foreground = (System.Windows.Media.Brush)FindResource("GreenBrush");
        _savedTimer.Stop();
        _savedTimer.Start();
    }

    private static void OpenPath(string path)
    {
        try
        {
            if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = false });
            else if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenInNotepad(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = false });
        }
        catch { }
    }

    private void OpenRoot_Click(object sender, RoutedEventArgs e) => OpenPath(AppPaths.RootDir);
    private void OpenBin_Click(object sender, RoutedEventArgs e) => OpenPath(Path.GetDirectoryName(AppPaths.ExePath) ?? AppPaths.RootDir);
    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        OpenPath(AppPaths.DataDir);
    }

    private void OpenConfig_Click(object sender, RoutedEventArgs e)
    {
        var cfg = App.Configs.FirstOrDefault(c => c.FileName == App.Settings.ConfigFile) ?? App.Configs.FirstOrDefault();
        if (cfg != null) OpenInNotepad(cfg.FullPath);
    }
}