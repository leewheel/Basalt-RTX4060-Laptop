using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BasaltDesktop.Models;
using BasaltDesktop.Services;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace BasaltDesktop;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private WinForms.NotifyIcon? _tray;
    private bool _exiting;
    private bool _dashBusy;
    private readonly DispatcherTimer _dashTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    private readonly string _initialNav;
    private bool _rebuildingTheme;

    public MainWindow(string initialNav = "chat")
    {
        _initialNav = initialNav;
        InitializeComponent();
        try
        {
            // 显式用 WPF BitmapFrame 赋窗口图标（任务栏 / 标题栏 / Alt+Tab），避免相对路径或单文件发布基址导致回退默认图标
            var icoSri = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (icoSri != null)
            {
                using var decMs = new System.IO.MemoryStream();
                icoSri.Stream.CopyTo(decMs);
                decMs.Position = 0;
                var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(decMs, System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                var best = dec.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 48)).FirstOrDefault() ?? dec.Frames[0];
                Icon = best;
            }
        }
        catch { }
        SourceInitialized += (_, _) =>
        {
            try { AppIconService.ApplyToWindow(this); } catch { }
        };
        ContentRendered += (_, _) =>
        {
            try { AppIconService.ApplyToWindow(this); } catch { }
        };
        SetupTray();
        ThemeManager.Changed += OnThemeChanged;
        App.Server.StateChanged += OnServerStateChanged;
        App.Downloader.TaskCompleted += OnDownloadCompleted;
        UpstreamUpdateService.Changed += OnUpstreamChanged;
        _dashTimer.Tick += async (_, _) => await UpdateDashboardAsync();
        Loaded += OnLoaded;
        // WPF 会在窗口启动完成后异步用内部合成的 BitmapFrame HICON 覆盖 Win32 图标（任务栏渲染该合成句柄会回退灰框），
        // 这里定时检测窗口 HICON 是否被替换，一旦被覆盖立即重发原生 LoadImage 图标句柄。
        var iconGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        iconGuardTimer.Tick += (_, _) =>
        {
            try { AppIconService.ApplyToWindow(this); } catch { }
        };
        iconGuardTimer.Start();
        Closed += (_, _) => iconGuardTimer.Stop();
        Closed += OnClosed;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _dashTimer.Stop();
        ThemeManager.Changed -= OnThemeChanged;
        App.Server.StateChanged -= OnServerStateChanged;
        App.Downloader.TaskCompleted -= OnDownloadCompleted;
        UpstreamUpdateService.Changed -= OnUpstreamChanged;
        DisposeTray();
    }

    private string ActiveNavTag()
    {
        if (NavModels.IsChecked == true) return "models";
        if (NavConsole.IsChecked == true) return "console";
        if (NavEngine.IsChecked == true) return "engine";
        if (NavLogs.IsChecked == true) return "logs";
        if (NavConfig.IsChecked == true) return "config";
        if (NavSettings.IsChecked == true) return "settings";
        return "chat";
    }

    private void OnDownloadCompleted(DownloadTask t)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { _tray?.ShowBalloonTip(5000, "模型下载完成", t.FileName + " 已保存到 " + t.Folder, WinForms.ToolTipIcon.Info); } catch { }
            if (ModelsPage.IsLoaded) ModelsPage.OnShown();
        }));
    }

    private void OnServerStateChanged()
    {
        Dispatcher.BeginInvoke(new Action(UpdateServerUi));
    }

    public void NotifyVersionChanged()
    {
        Dispatcher.BeginInvoke(new Action(UpdateServerUi));
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 句柄与 WPF Icon 属性都应用完成后再固化一次任务栏图标属性，防止被 WPF 默认图标覆盖
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { AppIconService.ApplyToWindow(this); } catch { }
        }), System.Windows.Threading.DispatcherPriority.ContextIdle);
        var initNav = _initialNav switch
        {
            "models" => (System.Windows.Controls.Primitives.ToggleButton)NavModels,
            "console" => NavConsole,
            "engine" => NavEngine,
            "logs" => NavLogs,
            "config" => NavConfig,
            "settings" => NavSettings,
            _ => null,
        };
        if (initNav != null) initNav.IsChecked = true;
        ApplyWindowTheme();
        UpdateServerUi();
        UpdateUpstreamIndicator();
        _dashTimer.Start();
        if (App.Server.State is EngineState.Stopped or EngineState.Error)
        {
            var cfg = CurrentConfig();
            if (cfg != null)
            {
                // 已有引擎在运行（例如手动启动或上次桌面程序留下的进程）：直接接管，
                // 这样状态栏和「保存并重启引擎」都能识别到真实运行状态。
                var h = await App.Api.GetHealthAsync();
                if ((h?.Ok ?? false) || App.Settings.AutoStartServer)
                    await App.Server.StartAsync(cfg);
            }
        }
        await UpdateDashboardAsync();
    }

    private ConfigOption? CurrentConfig() =>
        App.Configs.FirstOrDefault(c => c.FileName == App.Settings.ConfigFile) ?? App.Configs.FirstOrDefault();

    private Brush Res(string key) => (Brush)FindResource(key);

    private void UpdateServerUi()
    {
        var srv = App.Server;
        Brush dot;
        string text, sub, btn;
        bool enabled = true;
        switch (srv.State)
        {
            case EngineState.Ready:
                dot = Res("GreenBrush");
                text = "已加载 · 就绪";
                sub = (srv.Health?.Model ?? "") + (srv.Health != null && srv.Health.MaxContext > 0 ? $" · {srv.Health.MaxContext:N0} ctx" : "");
                btn = "停止引擎";
                break;
            case EngineState.Starting:
                dot = Res("YellowBrush"); text = "正在启动…"; sub = srv.StatusDetail; btn = "正在启动…"; enabled = false; break;
            case EngineState.Loading:
                dot = Res("YellowBrush"); text = "正在加载模型"; sub = srv.StatusDetail; btn = "正在加载…"; enabled = false; break;
            case EngineState.Stopping:
                dot = Res("YellowBrush"); text = "正在停止…"; sub = srv.StatusDetail; btn = "正在停止…"; enabled = false; break;
            case EngineState.Error:
                dot = Res("RedBrush"); text = "启动失败"; sub = srv.StatusDetail; btn = "重新启动"; break;
            default:
                dot = Res("TextFaintBrush"); text = "未启动"; sub = "引擎未运行"; btn = "启动引擎"; break;
        }
        SideDot.Fill = dot;
        SideStateText.Text = text;
        SideStateSub.Text = sub;
        SideToggleBtn.Content = btn;
        SideToggleBtn.IsEnabled = enabled;
        SideToggleBtn.Style = (Style)FindResource(srv.State == EngineState.Ready ? "BtnDanger" : "Btn");
        var engineVer = BasaltServer.FormatEngineVersion(srv.Version);
        TopVersion.Text = BasaltServer.BrandName + $" · :{App.Api.Port}";
        TopVersion.ToolTip = $"项目：{BasaltServer.BrandName}   ·   引擎版本：{(string.IsNullOrEmpty(engineVer) ? "未知" : engineVer)}";

        ChatPage.RefreshServerUi();
        ConsolePage.RefreshServerUi();
        MonitorPage.RefreshStateSection();
        if (SettingsPage.IsLoaded) SettingsPage.RefreshView();
        if (ModelsPage.IsLoaded) ModelsPage.OnShown();
    }

    private void SideToggle_Click(object sender, RoutedEventArgs e)
    {
        switch (App.Server.State)
        {
            case EngineState.Ready:
                _ = App.Server.StopAsync();
                break;
            case EngineState.Stopped:
            case EngineState.Error:
                var cfg = CurrentConfig();
                if (cfg != null) _ = App.Server.StartAsync(cfg);
                break;
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is not RadioButton rb) return;
        string tag = rb.Tag as string ?? "chat";
        ChatPage.Visibility = tag == "chat" ? Visibility.Visible : Visibility.Collapsed;
        ModelsPage.Visibility = tag == "models" ? Visibility.Visible : Visibility.Collapsed;
        ConsolePage.Visibility = tag == "console" ? Visibility.Visible : Visibility.Collapsed;
        MonitorPage.Visibility = tag == "engine" ? Visibility.Visible : Visibility.Collapsed;
        LogsPage.Visibility = tag == "logs" ? Visibility.Visible : Visibility.Collapsed;
        ConfigPage.Visibility = tag == "config" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = tag switch
        {
            "chat" => "对话",
            "models" => "模型",
            "console" => "控制台",
            "engine" => "引擎",
            "logs" => "日志",
            "config" => "配置（全部参数）",
            "settings" => "设置",
            _ => "",
        };
        TopRefreshModelsBtn.Visibility = tag == "models" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "models") ModelsPage.OnShown();
        if (tag == "config") ConfigPage.OnShown();
        if (tag == "settings") SettingsPage.RefreshView();
        if (tag == "engine") { MonitorPage.RefreshStateSection(); MonitorPage.RefreshUpstreamCard(); }
        if (tag == "console") ConsolePage.RefreshServerUi();
    }

    private void TopRefreshModels_Click(object sender, RoutedEventArgs e)
    {
        ModelsPage.TriggerManualRefresh();
    }

    private void OnUpstreamChanged()
    {
        try { Dispatcher.BeginInvoke(new Action(UpdateUpstreamIndicator)); } catch { }
    }

    private void UpdateUpstreamIndicator()
    {
        var s = UpstreamUpdateService.Current;
        bool show = s.HasUpdate;
        TopUpstreamBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        NavEngineUpdDot.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            TopUpstreamText.Text = s.AheadCount > 1 ? $"↑ 上游有 {s.AheadCount} 个新提交" : "↑ 上游有新提交";
            TopUpstreamBtn.ToolTip = $"上游 {UpstreamUpdateService.RepoOwnerName} 有新提交尚未合并\n" +
                                     $"最新：{s.RemoteShortSha} {s.LatestTitle}（{s.LatestDateText}）\n" +
                                     $"本地基线：{s.LocalShortSha}   ·   {s.CheckedText}\n点击前往「引擎」页查看详情";
        }
    }

    private void TopUpstream_Click(object sender, RoutedEventArgs e)
    {
        NavEngine.IsChecked = true;
        MonitorPage.RefreshUpstreamCard();
    }

    private async Task UpdateDashboardAsync()
    {
        if (_dashBusy) return;
        _dashBusy = true;
        try
        {
            if (App.Server.State == EngineState.Ready)
            {
                var m = await App.Api.GetMetricsAsync();
                TopTok.Text = m.Available && m.LiveTokPerSec is double t ? $"解码 {t:F1} tok/s" : "";
            }
            else
            {
                TopTok.Text = "";
            }
            var gpu = await GpuMonitor.QueryGpuAsync();
            TopVram.Text = gpu is { Valid: true }
                ? $"显存 {gpu.MemUsedMiB / 1024.0:F1} / {gpu.MemTotalMiB / 1024.0:F1} GB · GPU {gpu.Util:F0}%"
                : "";
        }
        catch { /* ignore */ }
        finally { _dashBusy = false; }
    }

    // ============================================================ 窗口 / 托盘

    private void OnThemeChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_rebuildingTheme) return;
            _rebuildingTheme = true;
            try
            {
                var tag = ActiveNavTag();
                var wasMax = WindowState == WindowState.Maximized;
                var restore = wasMax ? RestoreBounds : new Rect(Left, Top, Width, Height);
                var oldMode = Application.Current.ShutdownMode;
                Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                _exiting = true;
                _dashTimer.Stop();
                DisposeTray();

                var next = new MainWindow(tag)
                {
                    Left = restore.Left,
                    Top = restore.Top,
                    Width = restore.Width,
                    Height = restore.Height,
                };
                Application.Current.MainWindow = next;
                next.Show();
                if (wasMax) next.WindowState = WindowState.Maximized;
                next.Activate();
                Close();
                Application.Current.ShutdownMode = oldMode;
            }
            catch
            {
                _rebuildingTheme = false;
            }
        }), DispatcherPriority.Send);
    }

    private static int Bgr(Drawing.Color c) => c.R | (c.G << 8) | (c.B << 16);
    private static Drawing.Color ToDrawing(System.Windows.Media.Color c) => Drawing.Color.FromArgb(c.A, c.R, c.G, c.B);
    private static Drawing.Color ResColor(string key) => ((SolidColorBrush)ThemeManager.Brush(key)).Color is var c ? ToDrawing(c) : Drawing.Color.Empty;

    private void ApplyWindowTheme()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = ThemeManager.Current.IsLight ? 0 : 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));   // DWMWA_USE_IMMERSIVE_DARK_MODE
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));   // 旧版 Win10
            int caption = Bgr(ResColor("SidebarBrush"));
            int border = Bgr(ResColor("BorderBrush"));
            int text = Bgr(ResColor("TextBrush"));
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));  // DWMWA_BORDER_COLOR
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));    // DWMWA_TEXT_COLOR
        }
        catch { /* ignore */ }
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        ApplyWindowTheme();
    }

    private void SetupTray()
    {
        try
        {
            var bg = ResColor("Panel2Brush");
            var fg = ResColor("TextBrush");
            var menu = new WinForms.ContextMenuStrip { Renderer = new WinForms.ToolStripProfessionalRenderer(new TrayColors(bg, ResColor("BorderStrongBrush"), ResColor("Panel3Brush"), ResColor("AccentBrush"))), BackColor = bg };
            void AddItem(string text, Action act)
            {
                var it = new WinForms.ToolStripMenuItem(text) { ForeColor = fg };
                it.Click += (_, _) => act();
                menu.Items.Add(it);
            }
            AddItem("显示主窗口", ShowFromTray);
            menu.Items.Add(new WinForms.ToolStripSeparator());
            AddItem("启动引擎", () => { var cfg = CurrentConfig(); if (cfg != null) _ = App.Server.StartAsync(cfg); });
            AddItem("停止引擎", () => _ = App.Server.StopAsync());
            menu.Items.Add(new WinForms.ToolStripSeparator());
            AddItem("退出", ExitApp);
            menu.Padding = new WinForms.Padding(2, 4, 2, 4);

            _tray = new WinForms.NotifyIcon { Text = "Basalt 桌面", ContextMenuStrip = menu, Visible = true };
            try
            {
                var sri = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
                if (sri != null) _tray.Icon = new Drawing.Icon(sri.Stream, new Drawing.Size(32, 32));
            }
            catch { _tray.Icon = Drawing.SystemIcons.Application; }
            _tray.MouseDoubleClick += (_, _) => ShowFromTray();
        }
        catch { /* ignore */ }
    }

    private void ShowFromTray()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }));
    }

    private void ExitApp()
    {
        _exiting = true;
        DisposeTray();
        Dispatcher.BeginInvoke(new Action(Close));
    }

    private void DisposeTray()
    {
        try { _tray?.Dispose(); } catch { }
        _tray = null;
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_exiting && App.Settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _exiting = true;
        DisposeTray();
    }

    private sealed class TrayColors : WinForms.ProfessionalColorTable
    {
        private readonly Drawing.Color _bg, _border, _sel, _accent;
        public TrayColors(Drawing.Color bg, Drawing.Color border, Drawing.Color sel, Drawing.Color accent)
        {
            _bg = bg; _border = border; _sel = sel; _accent = accent;
        }
        public override Drawing.Color ToolStripDropDownBackground => _bg;
        public override Drawing.Color ImageMarginGradientBegin => _bg;
        public override Drawing.Color ImageMarginGradientMiddle => _bg;
        public override Drawing.Color ImageMarginGradientEnd => _bg;
        public override Drawing.Color MenuBorder => _border;
        public override Drawing.Color MenuItemBorder => _accent;
        public override Drawing.Color MenuItemSelected => _sel;
        public override Drawing.Color MenuItemSelectedGradientBegin => _sel;
        public override Drawing.Color MenuItemSelectedGradientEnd => _sel;
        public override Drawing.Color SeparatorDark => _border;
        public override Drawing.Color SeparatorLight => _border;
    }
}