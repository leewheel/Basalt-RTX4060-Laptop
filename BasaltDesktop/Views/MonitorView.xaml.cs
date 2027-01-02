using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BasaltDesktop.Models;
using BasaltDesktop.Services;

namespace BasaltDesktop.Views;

public partial class MonitorView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private readonly DispatcherTimer _pulse = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private bool _busy;
    private double _pulseVal;
    private bool _subscribed;

    public MonitorView()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => await RefreshLiveAsync();
        _pulse.Tick += (_, _) =>
        {
            if (LoadBar.Visibility != Visibility.Visible) return;
            _pulseVal += 6;
            if (_pulseVal > 100) _pulseVal = 0;
            LoadBar.Value = _pulseVal;
        };
        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                _subscribed = true;
                App.Server.StateChanged += OnServerStateChanged;
                UpstreamUpdateService.Changed += OnUpstreamChanged;
            }
            UpdateConfigText();
            RefreshStateSection();
            RefreshUpstreamCard();
            _timer.Start();
            _pulse.Start();
            _ = RefreshLiveAsync();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { App.ReloadConfigs(); UpdateConfigText(); RefreshStateSection(); RefreshUpstreamCard(); _ = RefreshLiveAsync(); }
        };
        // 下载完成时如果停在引擎页，也及时把新模型放进配置下拉
        App.Downloader.TaskCompleted += _ => Dispatcher.BeginInvoke(new Action(() =>
        {
            App.ReloadConfigs();
            UpdateConfigText();
        }));
        App.CudaChanged += () => Dispatcher.BeginInvoke(new Action(RefreshCudaSection));
        RefreshCudaSection();
    }

    private void RefreshCudaSection()
    {
        try
        {
            var r = App.CudaReport;
            CudaProgressText.Text = App.CudaBusy && !string.IsNullOrEmpty(App.CudaProgressText) ? App.CudaProgressText : (string.IsNullOrEmpty(App.CudaProgressText) ? "" : App.CudaProgressText);
            CudaRecheckBtn.IsEnabled = !App.CudaBusy;
            CudaRepairBtn.IsEnabled = !App.CudaBusy;
            if (r == null)
            {
                CudaSummaryText.Text = "尚未检测 CUDA 运行环境。";
                CudaDetailText.Text = "";
                CudaDot.Fill = Res("TextFaintBrush");
                CudaStatusBadge.Text = "";
                return;
            }
            CudaSummaryText.Text = r.StatusSummary;
            CudaDot.Fill = r.AllOk ? Res("GreenBrush") : (r.RuntimeOk ? Res("YellowBrush") : Res("RedBrush"));
            CudaStatusBadge.Text = r.AllOk ? "正常" : (r.RuntimeOk ? "驱动需升级" : "运行库待补齐");
            string gpuLine = string.IsNullOrEmpty(r.GpuName) ? "" : $"GPU：{r.GpuName}    ";
            CudaDetailText.Text = $"{gpuLine}驱动版本：{(string.IsNullOrEmpty(r.DriverVersion) ? "未知" : r.DriverVersion)}    驱动支持 CUDA：{r.DriverCudaText}    运行库目录：{r.EngineBinDir}";
        }
        catch { }
    }

    private async void CudaRecheck_Click(object sender, RoutedEventArgs e)
    {
        await App.RunCudaCheckAsync(false);
        RefreshCudaSection();
    }

    private async void CudaRepair_Click(object sender, RoutedEventArgs e)
    {
        await App.RunCudaCheckAsync(true);
        RefreshCudaSection();
    }

    private void CudaDriver_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(CudaCheckService.DriverDownloadUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private void OnServerStateChanged()
    {
        Dispatcher.BeginInvoke(new Action(RefreshStateSection));
    }

    public void NotifyVersionChanged() => RefreshStateSection();

    private Brush Res(string key) => (Brush)FindResource(key);

    private void OnUpstreamChanged()
    {
        try { Dispatcher.BeginInvoke(new Action(RefreshUpstreamCard)); } catch { }
    }

    public void RefreshUpstreamCard()
    {
        if (UpstreamCard == null || !IsLoaded) return;
        try
        {
            var s = UpstreamUpdateService.Current;
            bool busy = UpstreamUpdateService.IsChecking;
            bool hasErr = !string.IsNullOrEmpty(s.Error) && !s.HasUpdate;

            if (s.HasUpdate)
            {
                UpstreamCard.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD2, 0x99, 0x22));
                UpstreamCard.BorderThickness = new Thickness(1.5);
                UpdBadge.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x1C, 0x10));
                UpdBadgeText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xB0, 0x20));
                UpdBadgeText.Text = s.AheadCount > 1 ? $"↑ 有 {s.AheadCount} 个新提交" : "↑ 有新提交";
            }
            else
            {
                UpstreamCard.BorderThickness = new Thickness(1);
                UpstreamCard.ClearValue(Border.BorderBrushProperty);
                UpdBadge.Background = Res("Panel2Brush");
                UpdBadgeText.Foreground = hasErr ? Res("YellowBrush") : Res("GreenBrush");
                UpdBadgeText.Text = busy ? "正在检查…" : (hasErr ? "检查未成功" : (s.CheckedAt == default ? "尚未检查" : "✓ 已是最新"));
            }

            string baseText = $"本地已合并基线：{s.LocalShortSha}（目录 {UpstreamUpdateService.LocalUpstreamDir}）";
            string remoteText = string.IsNullOrEmpty(s.RemoteShortSha) ? "" : $"   ·   上游最新：{s.RemoteShortSha}";
            string latestLine = string.IsNullOrEmpty(s.LatestTitle) ? "" : $"\n最新提交：{s.LatestTitle}" + (s.LatestDateText.Length > 0 ? $"（{s.LatestDateText}）" : "");
            string stateLine = s.HasUpdate
                ? $"上游有 {s.AheadCount} 个提交尚未合并到本地。\n"
                : (s.CheckedAt == default ? "正在准备首次检查上游最新提交…\n" : "当前本地基线与上游最新提交一致（无待合并新提交）。\n");
            UpdSummaryText.Text = baseText + remoteText + "\n" + stateLine + latestLine.TrimStart('\n') + "\n" + s.CheckedText +
                                  (!string.IsNullOrEmpty(s.Error) ? $"\n提示：{s.Error}" : "");

            UpstreamCommitsPanel.Children.Clear();
            if (s.HasUpdate && s.RecentNewCommits.Count > 0)
            {
                var head = new TextBlock
                {
                    Text = $"最近 {Math.Min(s.RecentNewCommits.Count, s.AheadCount)} 条新提交（新 → 旧）：",
                    Foreground = Res("TextDimBrush"),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 4, 0, 4),
                };
                UpstreamCommitsPanel.Children.Add(head);
                foreach (var c in s.RecentNewCommits.Take(10))
                {
                    var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                    sp.Children.Add(new TextBlock { Text = c.ShortSha, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xB0, 0x20)), FontSize = 12, Width = 56 });
                    sp.Children.Add(new TextBlock { Text = c.DateText, Foreground = Res("TextDimBrush"), FontSize = 12, Width = 86 });
                    sp.Children.Add(new TextBlock { Text = c.Title, Foreground = Res("TextBrush"), FontSize = 12.3, TextWrapping = TextWrapping.Wrap });
                    UpstreamCommitsPanel.Children.Add(sp);
                    if (!string.IsNullOrWhiteSpace(c.Body))
                    {
                        UpstreamCommitsPanel.Children.Add(new TextBlock
                        {
                            Text = c.Body,
                            Foreground = Res("TextDimBrush"),
                            FontSize = 11.5,
                            LineHeight = 16.5,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(142, 0, 0, 3),
                        });
                    }
                }
            }

            UpdCheckBtn.IsEnabled = !busy;
            UpdCheckBtn.Content = busy ? "正在检查…" : "立即检查";
            UpdOpenDirBtn.IsEnabled = Directory.Exists(UpstreamUpdateService.LocalUpstreamDir);
            UpdHintText.Text = "数据来源：https://github.com/FahadAlAlawi/Basalt-RTX40（main 分支，对比本地 Basalt40-Origin\\Basalt-RTX40 的 HEAD）。有更新时顶栏会同步显示橙色提醒徽标；提示仅作通知，不会自动修改或合并你的代码。自动检查频率：每 30 分钟一次。";
        }
        catch { }
    }

    private async void UpstreamCheck_Click(object sender, RoutedEventArgs e)
    {
        RefreshUpstreamCard();
        await UpstreamUpdateService.CheckAsync(true);
    }

    private void UpstreamOpenGitHub_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpstreamUpdateService.RepoWebUrl + "/commits/main") { UseShellExecute = true }); } catch { }
    }

    private void UpstreamOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = UpstreamUpdateService.LocalUpstreamDir;
            if (Directory.Exists(dir))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
        }
        catch { }
    }

    private void UpdateConfigText()
    {
        var cfg = App.Configs.FirstOrDefault(c => c.FileName == App.Settings.ConfigFile) ?? App.Configs.FirstOrDefault();
        ConfigBtnText.Text = cfg == null ? "未找到配置文件" : cfg.Display;
    }

    public void RefreshStateSection()
    {
        var srv = App.Server;
        var h = srv.Health;
        string text, detail;
        Brush dot;
        bool busy = srv.State is EngineState.Starting or EngineState.Loading or EngineState.Stopping;
        switch (srv.State)
        {
            case EngineState.Ready:
                text = "已加载 · 就绪";
                dot = Res("GreenBrush");
                detail = h != null && !string.IsNullOrEmpty(h.Model) ? $"{h.Model}  ·  上下文 {h.MaxContext:N0} tokens" : "";
                break;
            case EngineState.Starting:
                text = "正在启动…"; dot = Res("YellowBrush"); detail = srv.StatusDetail; break;
            case EngineState.Loading:
                text = "正在加载模型…"; dot = Res("YellowBrush"); detail = srv.StatusDetail; break;
            case EngineState.Stopping:
                text = "正在停止…"; dot = Res("YellowBrush"); detail = srv.StatusDetail; break;
            case EngineState.Error:
                text = "启动失败"; dot = Res("RedBrush"); detail = srv.StatusDetail; break;
            default:
                text = "未启动"; dot = Res("TextFaintBrush"); detail = "引擎未运行"; break;
        }
        StateDot.Fill = dot;
        StateText.Text = text;
        StateDetail.Text = detail;
        LoadBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!busy) { _pulseVal = 0; LoadBar.Value = 0; }

        StartBtn.IsEnabled = srv.State is EngineState.Stopped or EngineState.Error;
        StopBtn.IsEnabled = srv.State is EngineState.Starting or EngineState.Loading or EngineState.Ready;
        RestartBtn.IsEnabled = srv.State is not EngineState.Stopping;
        ConfigBtn.IsEnabled = srv.State is EngineState.Stopped or EngineState.Error;

        var engineVer = BasaltServer.FormatEngineVersion(srv.Version);
        VersionText.Text = BasaltServer.BrandName + (string.IsNullOrEmpty(engineVer) ? "" : $"   ·   引擎 {engineVer}") + $"   ·   端口 {App.Api.Port}";

        if (srv.State == EngineState.Ready && h != null)
        {
            InfoStrip.Visibility = Visibility.Visible;
            InfoText.Text = $"当前模型：{h.Model}    ·    上下文：{h.MaxContext:N0} tokens    ·    图像输入：{(h.Images ? "支持" : "不支持")}    ·    API 密钥：{(h.ApiKey ? "已启用" : "未设置")}"
                            + (srv.External ? "    ·    已接管外部启动的引擎进程" : "");
        }
        else
        {
            InfoStrip.Visibility = Visibility.Collapsed;
        }
        RefreshApiInfo();
    }

    // ---------------------------------------------------------------- API 接入信息（地址 / API Key / 一键复制）

    private List<LanOption> _lanOptions = new();
    private string _selectedLanIp = "";
    private bool _lanInfoBusy;

    private void RefreshApiInfo()
    {
        string baseUrl = $"http://127.0.0.1:{App.Api.Port}";
        string key = AppPaths.ReadApiKey();
        ApiUrlBox.Text = baseUrl + "/v1";
        bool hasKey = key.Length > 0;
        ApiKeyBox.Text = hasKey ? key : "（未设置：根目录 api_key.txt 不存在，引擎以无密钥模式运行）";
        ApiKeyBox.Foreground = hasKey ? (Brush)FindResource("WarnFgBrush") : (Brush)FindResource("TextFaintBrush");
        CopyApiKeyBtn.IsEnabled = hasKey;
        var h = App.Server.Health;
        bool ready = App.Server.State == EngineState.Ready;
        ApiStatusText.Text = ready
            ? (h != null && h.ApiKey ? "引擎已就绪 · 密钥校验已开启" : "引擎已就绪 · 无密钥模式")
            : (App.Server.State is EngineState.Starting or EngineState.Loading ? "引擎加载中…（启动完成后生效）" : "引擎未启动（启动后以下信息生效）");
        _ = RefreshLanInfoAsync(false);
    }

    private async Task RefreshLanInfoAsync(bool forceFirewall)
    {
        if (_lanInfoBusy) return;
        _lanInfoBusy = true;
        try
        {
            var cfg = CurrentConfig();
            var options = LanConnectHelper.GetLanOptions();
            string sig = string.Join("|", options.Select(o => o.Ip));
            string oldSig = string.Join("|", _lanOptions.Select(o => o.Ip));
            if (sig != oldSig)
            {
                _lanOptions = options;
                LanNicCombo.ItemsSource = _lanOptions;
            }
            if (string.IsNullOrEmpty(_selectedLanIp) || !_lanOptions.Any(o => o.Ip == _selectedLanIp))
                _selectedLanIp = LanConnectHelper.PickDefaultIp(_lanOptions);
            var sel = _lanOptions.FirstOrDefault(o => o.Ip == _selectedLanIp);
            LanNicCombo.SelectedItem = sel;

            int port = LanConnectHelper.ResolvePort(cfg);
            string model = LanConnectHelper.ResolveModelName(cfg);
            LanPortBox.Text = port.ToString();
            ApiModelBox.Text = model;
            UpdateLanUrlBoxes();

            var ls = LanConnectHelper.GetListenerStatus(port);
            string host = LanConnectHelper.ReadServerHost(cfg?.FullPath);
            bool hostLanOk = host is "0.0.0.0" or "::" or "*";
            bool needLanListen = (!ls.ListenAny && ls.ListenLoopback && ls.PortListening) || (!hostLanOk);
            EnableLanHostBtn.Visibility = needLanListen ? Visibility.Visible : Visibility.Collapsed;
            EnableLanHostBtn.Content = needLanListen ? "开启局域网监听 (0.0.0.0)" : "开启局域网监听";

            string listenText = ls.ListenAny
                ? $"监听 0.0.0.0:{port}（局域网可达）"
                : (ls.PortListening ? $"仅监听本机回环 :{port}（局域网暂不可达）" : $"端口 {port} 暂未监听（引擎未启动）");

            var fw = await LanConnectHelper.CheckFirewallAsync(port, forceFirewall);
            LanNetStatusText.Text = $"{listenText}  ·  {fw.Text}";
            LanNetStatusText.Foreground = (ls.ListenAny && fw.Allowed)
                ? (Brush)FindResource("GreenBrush")
                : (Brush)FindResource("WarnFgBrush");
        }
        finally { _lanInfoBusy = false; }
    }

    private int CurrentPortValue()
        => int.TryParse(LanPortBox.Text, out var p) && p > 0 ? p : App.Api.Port;

    private void UpdateLanUrlBoxes()
    {
        if (string.IsNullOrEmpty(_selectedLanIp)) return;
        int port = CurrentPortValue();
        string root = $"http://{_selectedLanIp}:{port}";
        LanUrlBox.Text = root + "/v1";
        var opt = _lanOptions.FirstOrDefault(o => o.Ip == _selectedLanIp);
        if (opt != null) LanUrlBox.ToolTip = opt.Hint + "（" + opt.Display + "）";
        LanNicCombo.ToolTip = opt?.Hint ?? "切换局域网网卡";
        ApiHintText.Text = $"局域网其它设备填「局域网地址」（{root}）；OpenAI 兼容 Base URL 需含 /v1（POST {root}/v1/chat/completions），Anthropic 兼容填根地址（POST {root}/v1/messages）。请求头 Authorization: Bearer <API Key>（Anthropic 用 x-api-key）  ·  控制台 {root}/";
    }

    private void LanNicCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanNicCombo.SelectedItem is LanOption opt)
        {
            _selectedLanIp = opt.Ip;
            UpdateLanUrlBoxes();
        }
    }

    private void ShowApiCopied(string msg)
    {
        ApiCopiedText.Text = msg;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        t.Tick += (_, _) => { t.Stop(); if (ApiCopiedText.Text == msg) ApiCopiedText.Text = ""; };
        t.Start();
    }

    private void TryCopy(string text, string what)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); ShowApiCopied($"已复制{what} ✓"); }
        catch
        {
            try { Clipboard.SetDataObject(text, true); ShowApiCopied($"已复制{what} ✓"); }
            catch { ShowApiCopied("复制失败，请手动选中文本后按 Ctrl+C"); }
        }
    }

    private void CopyApiUrl_Click(object sender, RoutedEventArgs e) => TryCopy(ApiUrlBox.Text, "本机接口地址");

    private void CopyLanUrl_Click(object sender, RoutedEventArgs e) => TryCopy(LanUrlBox.Text, "局域网接口地址");

    private void CopyPort_Click(object sender, RoutedEventArgs e) => TryCopy(LanPortBox.Text, "端口");

    private void CopyModel_Click(object sender, RoutedEventArgs e) => TryCopy(ApiModelBox.Text, "模型名称");

    private void CopyAllInfo_Click(object sender, RoutedEventArgs e)
        => TryCopy(LanConnectHelper.FormatFullInfo(_selectedLanIp, CurrentPortValue(), ApiModelBox.Text, AppPaths.ReadApiKey()), "全部连接信息");

    private void CopyPy_Click(object sender, RoutedEventArgs e)
        => TryCopy(LanConnectHelper.FormatPython(_selectedLanIp, CurrentPortValue(), ApiModelBox.Text, AppPaths.ReadApiKey()), " Python 示例");

    private void RefreshNetInfo_Click(object sender, RoutedEventArgs e)
    {
        _ = RefreshLanInfoAsync(true);
        ShowApiCopied(" 已刷新网络信息");
    }

    private void EnableLanHost_Click(object sender, RoutedEventArgs e)
    {
        var cfg = CurrentConfig();
        if (cfg == null || !File.Exists(cfg.FullPath)) { ShowApiCopied("未找到当前配置文件"); return; }
        try
        {
            LanConnectHelper.SetServerHostLan(cfg.FullPath);
            App.ReloadConfigs();
            LanNetStatusText.Text = "已把配置 server.host 改为 0.0.0.0 ✓ 请点击上方「重启」使局域网监听生效";
            LanNetStatusText.Foreground = (Brush)FindResource("GreenBrush");
            EnableLanHostBtn.Visibility = Visibility.Collapsed;
            ShowApiCopied(" 已开启局域网监听配置（重启引擎后生效）");
        }
        catch (Exception ex) { ShowApiCopied("修改配置失败：" + ex.Message); }
    }

    private async void FixFirewall_Click(object sender, RoutedEventArgs e)
    {
        int port = CurrentPortValue();
        FixFirewallBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await LanConnectHelper.AllowFirewallAsync(port);
            ShowApiCopied(" " + msg);
            LanNetStatusText.Text = msg;
            LanNetStatusText.Foreground = ok ? (Brush)FindResource("GreenBrush") : (Brush)FindResource("TextFaintBrush");
        }
        finally { FixFirewallBtn.IsEnabled = true; }
    }

    private async void FixProxyLan_Click(object sender, RoutedEventArgs e)
    {
        int port = CurrentPortValue();
        FixProxyLanBtn.IsEnabled = false;
        try
        {
            ShowApiCopied(" 正在修复代理与局域网共存…");
            var (ok, msg) = await LanConnectHelper.FixProxyLanCoexistAsync(port);
            LanNetStatusText.Text = ok ? "代理共存已配置 ✓（代理保持开启）" : "代理共存修复未完成";
            LanNetStatusText.Foreground = ok ? (Brush)FindResource("GreenBrush") : (Brush)FindResource("WarnFgBrush");
            MessageBox.Show(msg + "\n\n提示：若对方电脑自身也开了代理，请在对方电脑的代理绕过（NO_PROXY）里加上本机局域网地址 " + _selectedLanIp + "。",
                "局域网与代理共存", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { FixProxyLanBtn.IsEnabled = true; }
    }

    private void CopyApiKey_Click(object sender, RoutedEventArgs e) => TryCopy(AppPaths.ReadApiKey(), " API Key");

    private void CopyCurl_Click(object sender, RoutedEventArgs e)
    {
        TryCopy(LanConnectHelper.FormatCurl(_selectedLanIp, CurrentPortValue(), ApiModelBox.Text, AppPaths.ReadApiKey()), " curl 示例（局域网地址）");
    }

    private void CopyAddrKey_Click(object sender, RoutedEventArgs e)
    {
        string localBase = $"http://127.0.0.1:{CurrentPortValue()}";
        string key = AppPaths.ReadApiKey();
        string text = $"模型名称: {ApiModelBox.Text}\n局域网 Base URL (OpenAI): {LanUrlBox.Text}\n本机 Base URL (OpenAI): {localBase}/v1\nAPI Key: {(key.Length > 0 ? key : "（未设置）")}";
        TryCopy(text, " 地址 + Key");
    }

    private async Task RefreshLiveAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var gpuTask = GpuMonitor.QueryGpuAsync();
            EngineMetrics? m = null;
            if (App.Server.State == EngineState.Ready)
            {
                try { m = await App.Api.GetMetricsAsync(); } catch { }
            }
            var gpu = await gpuTask;
            var ram = GpuMonitor.QueryRam();

            if (gpu != null && gpu.Valid)
            {
                GpuUtilVal.Text = $"{gpu.Util:F0}%";
                GpuUtilSub.Text = string.IsNullOrEmpty(gpu.Name) ? "" : gpu.Name.Replace("NVIDIA ", "");
                VramVal.Text = $"{gpu.MemUsedMiB / 1024.0:F1} GB";
                VramSub.Text = $"共 {gpu.MemTotalMiB / 1024.0:F1} GB";
                GpuTempVal.Text = $"{gpu.TempC:F0}°C";
                GpuTempSub.Text = gpu.PowerLimitW > 0 ? $"功耗 {gpu.PowerW:F0} W / {gpu.PowerLimitW:F0} W" : $"功耗 {gpu.PowerW:F0} W";
            }
            else
            {
                GpuUtilVal.Text = "—";
                GpuUtilSub.Text = "未检测到 nvidia-smi";
                VramVal.Text = "—";
                VramSub.Text = "";
                GpuTempVal.Text = "—";
                GpuTempSub.Text = "";
            }

            RamVal.Text = $"{ram.Percent:F0}%";
            RamSub.Text = $"{ram.UsedMiB / 1024.0:F1} / {ram.TotalMiB / 1024.0:F0} GB";

            if (m != null && m.Available)
            {
                SpeedVal.Text = m.LiveTokPerSec is double ts ? ts.ToString("F1") : "—";
                SpeedSub.Text = $"实时 tok/s · {TranslateLive(m.LiveState)} · 已生成 {m.LiveGenerated} tokens";
                if (m.KvCapacityTokens > 0)
                    KvVal.Text = $"{m.KvUsedTokens:N0} / {m.KvCapacityTokens:N0}";
                else
                    KvVal.Text = "—";
                KvSub.Text = $"tokens · 专家缓存 {m.ExpertCacheMiB:F0} MiB · 空闲显存 {m.VramFreeMiB:F0} MiB";
            }
            else
            {
                SpeedVal.Text = "—";
                SpeedSub.Text = App.Server.State == EngineState.Ready ? "实时 tok/s" : "引擎未启动";
                KvVal.Text = "—";
                KvSub.Text = "—";
            }

            if (App.Server.State == EngineState.Ready)
            {
                List<RequestRecord> reqs;
                try { reqs = await App.Api.GetMonitorAsync(); } catch { reqs = new List<RequestRecord>(); }
                UpdateRequests(reqs);
            }
            else
            {
                ReqRows.Children.Clear();
                ReqEmpty.Visibility = Visibility.Visible;
                ReqEmpty.Text = "引擎未启动，暂无请求记录。";
                ReqSummary.Text = "";
            }
        }
        catch { /* ignore */ }
        finally { _busy = false; }
    }

    private static string TranslateLive(string s) => s switch
    {
        "idle" => "空闲",
        "prefill" => "预填充",
        "decode" => "生成中",
        "generating" => "生成中",
        "" => "—",
        _ => s,
    };

    private void UpdateRequests(List<RequestRecord> reqs)
    {
        ReqRows.Children.Clear();
        if (reqs.Count == 0)
        {
            ReqEmpty.Visibility = Visibility.Visible;
            ReqEmpty.Text = "暂无请求记录。在「对话」里发一条消息试试。";
            ReqSummary.Text = "";
            return;
        }
        ReqEmpty.Visibility = Visibility.Collapsed;
        ReqSummary.Text = $"共 {reqs.Count} 条";
        var take = reqs.AsEnumerable().Reverse().Take(12).ToList();
        foreach (var r in take)
        {
            var g = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            double[] widths = { 70, 72, 110, 86, 86, 92, 66, 66 };
            for (int i = 0; i < widths.Length; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(widths[i]) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dim = Res("TextDimBrush");
            var txt = Res("TextBrush");
            TextBlock Cell(int col, string text, HorizontalAlignment align, Brush? fg = null, string weight = "Normal")
            {
                var tb = new TextBlock
                {
                    Text = text,
                    FontSize = 12,
                    Foreground = fg ?? txt,
                    HorizontalAlignment = align,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (weight == "Semi") tb.FontWeight = FontWeights.SemiBold;
                Grid.SetColumn(tb, col);
                g.Children.Add(tb);
                return tb;
            }
            Cell(0, r.StartedAt == default ? "—" : r.StartedAt.ToString("HH:mm:ss"), HorizontalAlignment.Left, dim);
            Cell(1, string.IsNullOrEmpty(r.Model) ? "—" : r.Model, HorizontalAlignment.Left);
            Cell(2, string.IsNullOrEmpty(r.ShortPath) ? "—" : r.ShortPath, HorizontalAlignment.Left, dim);
            Cell(3, r.PromptTokens > 0 ? r.PromptTokens.ToString("N0") : "—", HorizontalAlignment.Right);
            Cell(4, r.CompletionTokens > 0 ? r.CompletionTokens.ToString("N0") : "—", HorizontalAlignment.Right);
            Cell(5, r.DecodeTokPerSec > 0 ? r.DecodeTokPerSec.ToString("F1") : "—", HorizontalAlignment.Right, r.DecodeTokPerSec > 0 ? Res("AccentBrush") : dim, "Semi");
            Cell(6, r.FirstTokenSec > 0 ? r.FirstTokenSec.ToString("F1") : "—", HorizontalAlignment.Right, dim);
            Cell(7, r.WallSec > 0 ? r.WallSec.ToString("F1") : "—", HorizontalAlignment.Right, dim);
            if (!string.IsNullOrEmpty(r.State) && r.State != "done" && r.State != "completed")
                Cell(8, r.State, HorizontalAlignment.Right, Res("YellowBrush"));

            ReqRows.Children.Add(g);
            ReqRows.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("LineSoftBrush") });
        }
    }

    private void ConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        App.ReloadConfigs();
        var menu = new ContextMenu();
        if (App.Configs.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "未找到 basalt_config*.json", IsEnabled = false });
        }
        foreach (var c in App.Configs)
        {
            var mi = new MenuItem { Header = (c.FileName == App.Settings.ConfigFile ? "●  " : "     ") + c.Display };
            var captured = c;
            mi.Click += (_, _) =>
            {
                App.Settings.ConfigFile = captured.FileName;
                App.SettingsStore.Save();
                UpdateConfigText();
                RefreshStateSection();
                NotifyMainWindow();
            };
            menu.Items.Add(mi);
        }
        if (App.UnconfiguredModels.Count > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = $"已下载 · 尚未配置的模型（{App.UnconfiguredModels.Count}）— 点击即自动创建配置并切换",
                IsEnabled = false,
            });
            foreach (var u in App.UnconfiguredModels)
            {
                var captured = u;
                var mi = new MenuItem
                {
                    Header = "＋ 使用  " + captured.Alias + "  ·  " + captured.ModelFile,
                    ToolTip = "生成一个新的 basalt_config_*.json 并切换过去（模型：" + captured.ModelRelPath + "）",
                };
                mi.Click += (_, _) => UseUnconfiguredModel(captured);
                menu.Items.Add(mi);
            }
        }
        menu.Items.Add(new Separator());
        var refresh = new MenuItem
        {
            Header = "↻ 刷新配置与模型列表",
            ToolTip = "重新扫描根目录的 basalt_config*.json 和 models 目录里已下载的模型",
        };
        refresh.Click += (_, _) =>
        {
            App.ReloadConfigs();
            UpdateConfigText();
            RefreshStateSection();
            ConfigBtn.ToolTip = $"已刷新（{DateTime.Now:HH:mm:ss}）：配置文件 {App.Configs.Count} 个，已下载未配置模型 {App.UnconfiguredModels.Count} 个";
            Dispatcher.BeginInvoke(new Action(() => { if (ConfigBtn.IsEnabled) ConfigBtn_Click(ConfigBtn, new RoutedEventArgs()); }), DispatcherPriority.Background);
        };
        menu.Items.Add(refresh);
        menu.PlacementTarget = ConfigBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void UseUnconfiguredModel(ConfigOption u)
    {
        var created = AppPaths.CreateConfigForModel(u);
        if (created == null)
        {
            MessageBox.Show("自动创建配置文件失败，请检查 D:\\0.Basalt 目录是否可写。", "Basalt 桌面", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        App.ReloadConfigs();
        App.Settings.ConfigFile = created.FileName;
        App.SettingsStore.Save();
        UpdateConfigText();
        RefreshStateSection();
        ConfigBtn.ToolTip = $"已创建 {created.FileName} 并切换过去，点「启动」即可加载 {created.ModelFile}";
        NotifyMainWindow();
    }

    private void NotifyMainWindow()
    {
        if (Window.GetWindow(this) is MainWindow mw) mw.NotifyVersionChanged();
    }

    private ConfigOption? CurrentConfig() =>
        App.Configs.FirstOrDefault(c => c.FileName == App.Settings.ConfigFile) ?? App.Configs.FirstOrDefault();

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        var cfg = CurrentConfig();
        if (cfg == null) { StateDetail.Text = "未找到 basalt_config*.json 配置文件"; return; }
        if (App.CudaReport == null || !App.CudaReport.RuntimeOk)
            await App.RunCudaCheckAsync(true);
        if (App.CudaReport != null && !App.CudaReport.RuntimeOk)
        {
            StateDetail.Text = "缺少 CUDA 运行库，已尝试自动下载补齐；请点击「下载/修复运行库」查看详情。";
            MessageBox.Show(App.CudaProgressText.Length > 0 ? App.CudaProgressText : App.CudaReport.StatusSummary, "CUDA 运行环境未就绪", MessageBoxButton.OK, MessageBoxImage.Warning);
            RefreshCudaSection();
            return;
        }
        await App.Server.StartAsync(cfg);
    }

    private async void Restart_Click(object sender, RoutedEventArgs e)
    {
        var cfg = CurrentConfig();
        if (cfg == null) { StateDetail.Text = "未找到 basalt_config*.json 配置文件"; return; }
        if (App.CudaReport == null || !App.CudaReport.RuntimeOk)
            await App.RunCudaCheckAsync(true);
        await App.Server.RestartAsync(cfg);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _ = App.Server.StopAsync();
    }
}