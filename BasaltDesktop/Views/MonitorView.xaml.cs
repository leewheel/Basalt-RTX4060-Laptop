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
            }
            UpdateConfigText();
            RefreshStateSection();
            _timer.Start();
            _pulse.Start();
            _ = RefreshLiveAsync();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { App.ReloadConfigs(); UpdateConfigText(); RefreshStateSection(); _ = RefreshLiveAsync(); }
        };
        // 下载完成时如果停在引擎页，也及时把新模型放进配置下拉
        App.Downloader.TaskCompleted += _ => Dispatcher.BeginInvoke(new Action(() =>
        {
            App.ReloadConfigs();
            UpdateConfigText();
        }));
    }

    private void OnServerStateChanged()
    {
        Dispatcher.BeginInvoke(new Action(RefreshStateSection));
    }

    public void NotifyVersionChanged() => RefreshStateSection();

    private Brush Res(string key) => (Brush)FindResource(key);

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
        ApiHintText.Text = $"OpenAI 兼容：POST {baseUrl}/v1/chat/completions  ·  Anthropic 兼容：POST {baseUrl}/v1/messages  ·  请求头 Authorization: Bearer <API Key>（Anthropic 用 x-api-key）  ·  控制台 / 统计：{baseUrl}/";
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

    private void CopyApiUrl_Click(object sender, RoutedEventArgs e) => TryCopy(ApiUrlBox.Text, "接口地址");

    private void CopyApiKey_Click(object sender, RoutedEventArgs e) => TryCopy(AppPaths.ReadApiKey(), " API Key");

    private void CopyCurl_Click(object sender, RoutedEventArgs e)
    {
        string baseUrl = $"http://127.0.0.1:{App.Api.Port}";
        string key = AppPaths.ReadApiKey();
        var cfg = CurrentConfig();
        string alias = !string.IsNullOrEmpty(App.Server.Health?.Model)
            ? App.Server.Health!.Model
            : (cfg != null && !string.IsNullOrEmpty(cfg.Alias) ? cfg.Alias : "default");
        string auth = key.Length > 0 ? $"-H \"Authorization: Bearer {key}\" " : "";
        string curl = $"curl {baseUrl}/v1/chat/completions -H \"Content-Type: application/json\" {auth}-d \"{{\\\"model\\\":\\\"{alias}\\\",\\\"messages\\\":[{{\\\"role\\\":\\\"user\\\",\\\"content\\\":\\\"你好\\\"}}]}}\"";
        TryCopy(curl, " curl 示例");
    }

    private void CopyAddrKey_Click(object sender, RoutedEventArgs e)
    {
        string baseUrl = $"http://127.0.0.1:{App.Api.Port}";
        string key = AppPaths.ReadApiKey();
        string text = $"Base URL (OpenAI): {baseUrl}/v1\nBase URL (Anthropic): {baseUrl}\nAPI Key: {(key.Length > 0 ? key : "（未设置）")}";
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

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        var cfg = CurrentConfig();
        if (cfg == null) { StateDetail.Text = "未找到 basalt_config*.json 配置文件"; return; }
        _ = App.Server.StartAsync(cfg);
    }

    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        var cfg = CurrentConfig();
        if (cfg == null) { StateDetail.Text = "未找到 basalt_config*.json 配置文件"; return; }
        _ = App.Server.RestartAsync(cfg);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _ = App.Server.StopAsync();
    }
}