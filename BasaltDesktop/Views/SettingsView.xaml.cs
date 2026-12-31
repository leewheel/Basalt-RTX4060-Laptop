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
        _ = RefreshRemoteCardAsync(false);
    }

    private List<LanOption> _remoteOptions = new();
    private string _remoteSelectedIp = "";
    private bool _remoteBusy;

    private async System.Threading.Tasks.Task RefreshRemoteCardAsync(bool forceFirewall)
    {
        if (_remoteBusy) return;
        _remoteBusy = true;
        try
        {
            var cfg = App.Configs.FirstOrDefault(c => c.FileName == App.Settings.ConfigFile) ?? App.Configs.FirstOrDefault();
            var options = LanConnectHelper.GetLanOptions();
            string sig = string.Join("|", options.Select(o => o.Ip));
            string oldSig = string.Join("|", _remoteOptions.Select(o => o.Ip));
            if (sig != oldSig)
            {
                _remoteOptions = options;
                RemoteNicCombo.ItemsSource = _remoteOptions;
            }
            if (string.IsNullOrEmpty(_remoteSelectedIp) || !_remoteOptions.Any(o => o.Ip == _remoteSelectedIp))
                _remoteSelectedIp = LanConnectHelper.PickDefaultIp(_remoteOptions);
            RemoteNicCombo.SelectedItem = _remoteOptions.FirstOrDefault(o => o.Ip == _remoteSelectedIp);

            int port = LanConnectHelper.ResolvePort(cfg);
            string model = LanConnectHelper.ResolveModelName(cfg);
            string key = AppPaths.ReadApiKey();
            RemotePortBox.Text = port.ToString();
            RemoteModelBox.Text = model;
            RemoteKeyBox.Text = key.Length > 0 ? key : "（未设置 API Key）";
            RemoteKeyBox.Foreground = key.Length > 0 ? (System.Windows.Media.Brush)FindResource("WarnFgBrush") : (System.Windows.Media.Brush)FindResource("TextFaintBrush");
            UpdateRemoteUrlBoxes();

            var ls = LanConnectHelper.GetListenerStatus(port);
            string host = LanConnectHelper.ReadServerHost(cfg?.FullPath);
            bool hostLanOk = host is "0.0.0.0" or "::" or "*";
            bool needLanListen = (!ls.ListenAny && ls.ListenLoopback && ls.PortListening) || (!hostLanOk);
            RemoteEnableLanBtn.Visibility = needLanListen ? Visibility.Visible : Visibility.Collapsed;

            string listenText = ls.ListenAny
                ? $"监听状态：0.0.0.0:{port}（已对所有网卡开放，局域网可连接）"
                : (ls.PortListening ? $"监听状态：仅本机回环 :{port}（其它电脑连不上，请点下方「开启局域网监听」后重启引擎）" : $"监听状态：端口 {port} 暂未监听（引擎未启动，启动后即可远程连接）");
            var fw = await LanConnectHelper.CheckFirewallAsync(port, forceFirewall);
            RemoteNetStatusText.Text = $"{listenText}  ·  {fw.Text}";
            RemoteNetStatusText.Foreground = (ls.ListenAny || !ls.PortListening) && fw.Allowed
                ? (System.Windows.Media.Brush)FindResource("TextFaintBrush")
                : (System.Windows.Media.Brush)FindResource("WarnFgBrush");
        }
        finally { _remoteBusy = false; }
    }

    private int RemotePortValue() => int.TryParse(RemotePortBox.Text, out var p) && p > 0 ? p : App.Api.Port;

    private void UpdateRemoteUrlBoxes()
    {
        if (string.IsNullOrEmpty(_remoteSelectedIp)) return;
        string root = $"http://{_remoteSelectedIp}:{RemotePortValue()}";
        RemoteBaseUrlBox.Text = root + "/v1";
        RemoteAnthropicBox.Text = root;
    }

    private void RemoteNicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RemoteNicCombo.SelectedItem is LanOption opt)
        {
            _remoteSelectedIp = opt.Ip;
            UpdateRemoteUrlBoxes();
        }
    }

    private void ShowRemoteCopied(string msg)
    {
        RemoteCopiedText.Text = msg;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        t.Tick += (_, _) => { t.Stop(); if (RemoteCopiedText.Text == msg) RemoteCopiedText.Text = ""; };
        t.Start();
    }

    private void TryCopyRemote(string text, string what)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); ShowRemoteCopied($"已复制{what} ✓"); }
        catch
        {
            try { Clipboard.SetDataObject(text, true); ShowRemoteCopied($"已复制{what} ✓"); }
            catch { ShowRemoteCopied("复制失败，请手动选中文本后按 Ctrl+C"); }
        }
    }

    private void RefreshRemoteInfo_Click(object sender, RoutedEventArgs e)
    {
        _ = RefreshRemoteCardAsync(true);
        ShowRemoteCopied("已刷新网络信息 ✓");
    }

    private void CopyRemoteUrl_Click(object sender, RoutedEventArgs e) => TryCopyRemote(RemoteBaseUrlBox.Text, "接口地址");

    private void CopyRemotePort_Click(object sender, RoutedEventArgs e) => TryCopyRemote(RemotePortBox.Text, "端口");

    private void CopyRemoteAnthropic_Click(object sender, RoutedEventArgs e) => TryCopyRemote(RemoteAnthropicBox.Text, " Anthropic 根地址");

    private void CopyRemoteModel_Click(object sender, RoutedEventArgs e) => TryCopyRemote(RemoteModelBox.Text, "模型名称");

    private void CopyRemoteKey_Click(object sender, RoutedEventArgs e) => TryCopyRemote(AppPaths.ReadApiKey(), " API Key");

    private void CopyRemoteAll_Click(object sender, RoutedEventArgs e)
        => TryCopyRemote(LanConnectHelper.FormatFullInfo(_remoteSelectedIp, RemotePortValue(), RemoteModelBox.Text, AppPaths.ReadApiKey()), "全部连接信息");

    private void CopyRemoteCurl_Click(object sender, RoutedEventArgs e)
        => TryCopyRemote(LanConnectHelper.FormatCurl(_remoteSelectedIp, RemotePortValue(), RemoteModelBox.Text, AppPaths.ReadApiKey()), " curl 示例");

    private void CopyRemotePy_Click(object sender, RoutedEventArgs e)
        => TryCopyRemote(LanConnectHelper.FormatPython(_remoteSelectedIp, RemotePortValue(), RemoteModelBox.Text, AppPaths.ReadApiKey()), " Python 示例");

    private void RemoteEnableLan_Click(object sender, RoutedEventArgs e)
    {
        var cfg = App.Configs.FirstOrDefault(c => c.FileName == App.Settings.ConfigFile) ?? App.Configs.FirstOrDefault();
        if (cfg == null || !File.Exists(cfg.FullPath)) { ShowRemoteCopied("未找到当前配置文件"); return; }
        try
        {
            LanConnectHelper.SetServerHostLan(cfg.FullPath);
            App.ReloadConfigs();
            RemoteEnableLanBtn.Visibility = Visibility.Collapsed;
            RemoteNetStatusText.Text = "已把当前配置的 server.host 改为 0.0.0.0 并保存 ✓ 请前往「引擎」页点击「重启」使监听生效。";
            RemoteNetStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GreenBrush");
            ShowRemoteCopied("已写入局域网监听配置 ✓");
        }
        catch (Exception ex) { ShowRemoteCopied("修改配置失败：" + ex.Message); }
    }

    private async void RemoteFixFw_Click(object sender, RoutedEventArgs e)
    {
        RemoteFixFwBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await LanConnectHelper.AllowFirewallAsync(RemotePortValue());
            ShowRemoteCopied(" " + msg);
            RemoteNetStatusText.Text = msg;
            RemoteNetStatusText.Foreground = ok ? (System.Windows.Media.Brush)FindResource("GreenBrush") : (System.Windows.Media.Brush)FindResource("WarnFgBrush");
        }
        finally { RemoteFixFwBtn.IsEnabled = true; }
    }

    private async void RemoteFixProxyLan_Click(object sender, RoutedEventArgs e)
    {
        RemoteFixProxyLanBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await LanConnectHelper.FixProxyLanCoexistAsync(RemotePortValue());
            RemoteNetStatusText.Text = ok ? "代理与局域网共存已配置 ✓（系统代理保持开启，不影响外网代理）" : "代理共存修复未完成";
            RemoteNetStatusText.Foreground = (System.Windows.Media.Brush)FindResource(ok ? "GreenBrush" : "WarnFgBrush");
            ShowRemoteCopied(ok ? "代理共存修复完成 ✓" : "代理共存修复未完成");
            MessageBox.Show(msg + "\n\n提示：若对方电脑自身也开了代理，请在对方电脑的代理绕过（NO_PROXY）里加上本机局域网地址 " + _remoteSelectedIp + "。",
                "局域网与代理共存", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { RemoteFixProxyLanBtn.IsEnabled = true; }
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