using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BasaltDesktop.Controls;
using BasaltDesktop.Models;
using BasaltDesktop.Services;

namespace BasaltDesktop.Views;

public partial class ChatView : UserControl
{
    private Conversation? _current;
    private bool _streaming;
    private bool _suppressList;
    private bool _suppressParams;
    private bool _stickBottom = true;
    private CancellationTokenSource? _cts;
    private ChatMessage? _liveMsg;
    private MessageView? _liveView;
    private volatile bool _streamDirty;
    private readonly Stopwatch _sw = new();
    private readonly DispatcherTimer _tick;
    private bool _initialized;

    public ChatView()
    {
        InitializeComponent();
        InputBox.GotKeyboardFocus += (_, _) => Placeholder.Visibility = Visibility.Collapsed;
        InputBox.LostKeyboardFocus += (_, _) => UpdatePlaceholder();
        TextCompositionManager.AddPreviewTextInputStartHandler(InputBox, (_, _) => Placeholder.Visibility = Visibility.Collapsed);
        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _tick.Tick += Tick_Tick;
        Loaded += (_, _) => EnsureInit();
    }

    private void EnsureInit()
    {
        if (_initialized) return;
        _initialized = true;
        ApplySettingsToControls();
        var ordered = App.Convos.Conversations.OrderByDescending(c => c.UpdatedAt).ToList();
        _current = ordered.FirstOrDefault();
        ReloadConvList();
        RenderConversation();
        RefreshServerUi();
    }

    // ============================================================ 服务器状态

    public void RefreshServerUi()
    {
        if (!_initialized) return;
        var srv = App.Server;
        bool ready = srv.State == EngineState.Ready;
        var h = srv.Health;

        if (h != null && !string.IsNullOrEmpty(h.Model))
        {
            ModelPill.Visibility = Visibility.Visible;
            ModelPillText.Text = $"{h.Model} · {h.MaxContext:N0} ctx";
            ModelDot.Fill = ready ? (Brush)FindResource("GreenBrush") : (Brush)FindResource("YellowBrush");
        }
        else
        {
            ModelPill.Visibility = Visibility.Collapsed;
        }

        InputBorder.Opacity = ready ? 1.0 : 0.55;
        SendBtn.IsEnabled = ready && !_streaming;

        switch (srv.State)
        {
            case EngineState.Ready:
                WelcomeHint.Text = "";
                WelcomeStartBtn.Visibility = Visibility.Collapsed;
                break;
            case EngineState.Starting:
            case EngineState.Loading:
                WelcomeHint.Text = string.IsNullOrEmpty(srv.StatusDetail) ? "引擎正在启动，模型加载完成后即可开始对话…" : srv.StatusDetail;
                WelcomeStartBtn.Visibility = Visibility.Collapsed;
                break;
            case EngineState.Stopping:
                WelcomeHint.Text = "正在停止引擎…";
                WelcomeStartBtn.Visibility = Visibility.Collapsed;
                break;
            case EngineState.Error:
                WelcomeHint.Text = "引擎异常：" + srv.StatusDetail;
                WelcomeStartBtn.Visibility = Welcome.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
                break;
            default:
                WelcomeHint.Text = "引擎未启动，点击下方按钮启动，或到左侧「引擎」页切换模型配置。";
                WelcomeStartBtn.Visibility = Welcome.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
        if (!_streaming && ready) HintText.Text = "内容由本地模型生成，重要信息请自行核实";
    }

    private void WelcomeStart_Click(object sender, RoutedEventArgs e)
    {
        var cfg = App.Configs.FirstOrDefault(c => c.FileName == App.Settings.ConfigFile) ?? App.Configs.FirstOrDefault();
        if (cfg == null)
        {
            WelcomeHint.Text = "未找到 basalt_config*.json 配置文件";
            return;
        }
        _ = App.Server.StartAsync(cfg);
    }

    // ============================================================ 会话列表

    private void ReloadConvList()
    {
        _suppressList = true;
        try
        {
            ConvList.Items.Clear();
            foreach (var c in App.Convos.Conversations.OrderByDescending(x => x.UpdatedAt))
            {
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(c.Title) ? "新对话" : c.Title,
                    FontSize = 12.8,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("TextBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                var preview = c.Preview;
                if (!string.IsNullOrEmpty(preview))
                {
                    sp.Children.Add(new TextBlock
                    {
                        Text = preview,
                        FontSize = 11.2,
                        Foreground = (Brush)FindResource("TextDimBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(0, 2, 0, 0),
                    });
                }
                var item = new ListBoxItem { Content = sp, Tag = c };
                ConvList.Items.Add(item);
                if (ReferenceEquals(c, _current)) ConvList.SelectedItem = item;
            }
        }
        finally { _suppressList = false; }
    }

    private void ConvList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressList) return;
        if (ConvList.SelectedItem is ListBoxItem { Tag: Conversation c })
        {
            if (_streaming) { ReloadConvList(); return; }
            if (ReferenceEquals(c, _current)) return;
            _current = c;
            RenderConversation();
        }
    }

    private void ConvList_RightClick(object sender, MouseButtonEventArgs e)
    {
        var item = ItemsControl.ContainerFromElement(ConvList, (DependencyObject)e.OriginalSource) as ListBoxItem;
        if (item?.Tag is not Conversation c) return;
        var menu = new ContextMenu();
        var rename = new MenuItem { Header = "重命名" };
        rename.Click += (_, _) =>
        {
            var dlg = new Window { Owner = Window.GetWindow(this) };
            var box = new TextBox { Text = c.Title, Style = (Style)FindResource("Input"), Margin = new Thickness(16, 16, 16, 10) };
            var ok = new Button { Content = "保存", Style = (Style)FindResource("BtnPrimary"), Width = 84, Margin = new Thickness(0, 0, 16, 16), HorizontalAlignment = HorizontalAlignment.Right };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = "重命名对话", Margin = new Thickness(16, 14, 16, 0), FontSize = 13.5, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(box);
            panel.Children.Add(ok);
            dlg.Content = panel;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            dlg.ResizeMode = ResizeMode.NoResize;
            dlg.Width = 360; dlg.SizeToContent = SizeToContent.Height;
            dlg.Background = (Brush)FindResource("PanelBrush");
            dlg.WindowStyle = WindowStyle.ToolWindow;
            ok.Click += (_, _) =>
            {
                var t = box.Text.Trim();
                if (t.Length > 0) { c.Title = t.Length > 40 ? t[..40] : t; App.Convos.Save(); ReloadConvList(); }
                dlg.Close();
            };
            box.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { ok.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); } };
            dlg.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
            dlg.ShowDialog();
        };
        var del = new MenuItem { Header = "删除对话" };
        del.Click += (_, _) =>
        {
            if (_streaming && ReferenceEquals(c, _current)) return;
            App.Convos.Conversations.Remove(c);
            if (ReferenceEquals(c, _current)) _current = App.Convos.Conversations.OrderByDescending(x => x.UpdatedAt).FirstOrDefault();
            App.Convos.Save();
            ReloadConvList();
            RenderConversation();
        };
        menu.Items.Add(rename);
        menu.Items.Add(del);
        menu.IsOpen = true;
    }

    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        if (_streaming) return;
        if (_current != null && _current.Messages.Count == 0)
        {
            InputBox.Focus();
            return;
        }
        _current = new Conversation();
        App.Convos.Conversations.Insert(0, _current);
        App.Convos.Save();
        ReloadConvList();
        RenderConversation();
        InputBox.Focus();
    }

    // ============================================================ 消息渲染

    private void RenderConversation()
    {
        MsgPanel.Children.Clear();
        _liveView = null;
        _stickBottom = true;
        var msgs = _current?.Messages;
        if (msgs == null || msgs.Count == 0)
        {
            Welcome.Visibility = Visibility.Visible;
            RefreshServerUi();
            return;
        }
        Welcome.Visibility = Visibility.Collapsed;
        bool lastStreaming = _streaming && msgs.Count > 0 && ReferenceEquals(msgs[^1], _liveMsg);
        for (int i = 0; i < msgs.Count; i++)
        {
            bool isLive = lastStreaming && i == msgs.Count - 1;
            var view = new MessageView(msgs[i], isLive);
            MsgPanel.Children.Add(view.Root);
            if (isLive) _liveView = view;
        }
        Scroll.UpdateLayout();
        Scroll.ScrollToEnd();
    }

    private void Scroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0)
        {
            if (_stickBottom) Scroll.ScrollToEnd();
        }
        else if (e.VerticalChange != 0)
        {
            _stickBottom = Scroll.VerticalOffset >= Scroll.ScrollableHeight - 80;
        }
    }

    // ============================================================ 发送 / 流式

    private void Send_Click(object sender, RoutedEventArgs e) => _ = SendAsync();

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            if (IsImeComposing()) return;   // 正在选拼音候选字时，回车交给输入法确认，不直接发送
            e.Handled = true;
            if (!_streaming) _ = SendAsync();
        }
    }

    [DllImport("imm32.dll")] private static extern IntPtr ImmGetContext(IntPtr hWnd);
    [DllImport("imm32.dll")] private static extern int ImmGetCompositionStringW(IntPtr hIMC, int dwIndex, IntPtr lpBuf, int dwBufLen);
    [DllImport("imm32.dll")] private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    private bool IsImeComposing()
    {
        try
        {
            var win = Window.GetWindow(this);
            if (win == null) return false;
            IntPtr hwnd = new WindowInteropHelper(win).Handle;
            IntPtr imc = ImmGetContext(hwnd);
            if (imc == IntPtr.Zero) return false;
            try { return ImmGetCompositionStringW(imc, 0x0008 /* GCS_COMPSTR */, IntPtr.Zero, 0) > 0; }
            finally { ImmReleaseContext(hwnd, imc); }
        }
        catch { return false; }
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e) => UpdatePlaceholder();

    private void UpdatePlaceholder()
    {
        bool empty = string.IsNullOrEmpty(InputBox.Text);
        Placeholder.Visibility = empty && !InputBox.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        HintText.Text = "正在停止…";
    }

    private async Task SendAsync()
    {
        if (_streaming) return;
        var srv = App.Server;
        if (srv.State != EngineState.Ready)
        {
            HintText.Text = "引擎尚未就绪，请等待模型加载完成";
            return;
        }
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;

        string model = srv.Health?.Model ?? "unbound";
        if (_current == null)
        {
            _current = new Conversation();
            App.Convos.Conversations.Insert(0, _current);
        }
        var conv = _current;
        if (conv.Messages.Count == 0)
        {
            conv.Title = text.Replace('\n', ' ').Trim();
            if (conv.Title.Length > 24) conv.Title = conv.Title[..24] + "…";
        }
        conv.Messages.Add(new ChatMessage { Role = "user", Content = text });
        var am = new ChatMessage { Role = "assistant", Content = "", Reasoning = "", Model = model };
        conv.Messages.Add(am);
        conv.UpdatedAt = DateTimeOffset.Now;
        _liveMsg = am;
        _streaming = true;
        _streamDirty = false;
        InputBox.Text = "";
        RenderConversation();
        UpdateStreamingUi(true);

        var s = App.Settings;
        var req = new ChatRequest
        {
            Model = model,
            Think = s.Think,
            Temperature = s.Temperature,
            TopP = s.TopP,
            MaxTokens = s.MaxTokens,
        };
        if (!string.IsNullOrWhiteSpace(s.SystemPrompt)) req.Messages.Add(("system", s.SystemPrompt.Trim()));
        foreach (var m in conv.Messages)
        {
            if (ReferenceEquals(m, am)) break;
            if (string.IsNullOrEmpty(m.Content)) continue;
            req.Messages.Add((m.Role, m.Content));
        }

        _sw.Restart();
        _tick.Start();
        _cts = new CancellationTokenSource();
        ChatResult? res = null;
        string? err = null;
        try
        {
            res = await App.Api.StreamChatAsync(req, d =>
            {
                lock (am)
                {
                    if (d.Content != null) am.Content += d.Content;
                    if (d.Reasoning != null) am.Reasoning = (am.Reasoning ?? "") + d.Reasoning;
                }
                _streamDirty = true;
            }, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            am.Stopped = true;
        }
        catch (Exception ex)
        {
            err = ex.Message;
        }
        finally
        {
            _tick.Stop();
        }

        if (err != null) am.Error = err;
        else if (res != null)
        {
            if (!string.IsNullOrEmpty(res.Error)) am.Error = res.Error;
            am.Stats = new MessageStats
            {
                PromptTokens = res.PromptTokens,
                CompletionTokens = res.CompletionTokens,
                ReasoningTokens = res.ReasoningTokens,
                DecodeTokPerSec = res.PredictedPerSec,
                PromptTokPerSec = res.PromptPerSec,
                TtftSec = res.TtftSec,
                TotalSec = res.TotalSec,
                FinishReason = res.FinishReason,
            };
            if (string.IsNullOrEmpty(am.Content) && string.IsNullOrEmpty(am.Error) && !am.Stopped)
            {
                am.Content = res.Content;
                am.Reasoning = res.Reasoning;
            }
        }

        _streaming = false;
        _liveMsg = null;
        _liveView = null;
        _cts?.Dispose();
        _cts = null;
        conv.UpdatedAt = DateTimeOffset.Now;
        App.Convos.Save();
        ReloadConvList();
        RenderConversation();
        UpdateStreamingUi(false);
    }

    private void UpdateStreamingUi(bool streaming)
    {
        SendBtn.Visibility = streaming ? Visibility.Collapsed : Visibility.Visible;
        StopBtn.Visibility = streaming ? Visibility.Visible : Visibility.Collapsed;
        SendBtn.IsEnabled = !streaming && App.Server.State == EngineState.Ready;
        HintText.Text = streaming ? "模型正在生成回复…" : "内容由本地模型生成，重要信息请自行核实";
    }

    private void Tick_Tick(object? sender, EventArgs e)
    {
        if (_liveMsg == null || _liveView == null) return;
        if (!_streamDirty) return;
        _streamDirty = false;
        string content, reasoning;
        lock (_liveMsg)
        {
            content = _liveMsg.Content ?? "";
            reasoning = _liveMsg.Reasoning ?? "";
        }
        _liveView.UpdateStreaming(content, reasoning, _sw.Elapsed.TotalSeconds);
    }

    // ============================================================ 参数设置

    private void ApplySettingsToControls()
    {
        _suppressParams = true;
        try
        {
            var s = App.Settings;
            ThinkChip.IsChecked = s.Think;
            TempSlider.Value = Math.Clamp(s.Temperature, 0, 2);
            TopPSlider.Value = Math.Clamp(s.TopP, 0.1, 1.0);
            MaxTokensBox.Text = s.MaxTokens.ToString();
            SysPromptBox.Text = s.SystemPrompt ?? "";
            TempVal.Text = s.Temperature.ToString("0.00");
            TopPVal.Text = s.TopP.ToString("0.00");
        }
        finally { _suppressParams = false; }
    }

    private void ThinkChip_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.Think = ThinkChip.IsChecked == true;
        App.SettingsStore.Save();
    }

    private void ParamsBtn_Click(object sender, RoutedEventArgs e)
    {
        ParamsPopup.IsOpen = true;
    }

    private void TempSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressParams) return;
        var v = Math.Round(e.NewValue, 2);
        TempVal.Text = v.ToString("0.00");
        App.Settings.Temperature = v;
    }

    private void TopPSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressParams) return;
        var v = Math.Round(e.NewValue, 2);
        TopPVal.Text = v.ToString("0.00");
        App.Settings.TopP = v;
        App.SettingsStore.Save();
    }

    private void ParamsPopup_Closed(object? sender, EventArgs e)
    {
        var s = App.Settings;
        if (int.TryParse(MaxTokensBox.Text.Trim(), out var mt) && mt >= 0) s.MaxTokens = mt;
        s.SystemPrompt = SysPromptBox.Text ?? "";
        App.SettingsStore.Save();
    }

    private void ResetParams_Click(object sender, RoutedEventArgs e)
    {
        var s = App.Settings;
        s.Temperature = 1.0;
        s.TopP = 0.95;
        s.MaxTokens = 0;
        ApplySettingsToControls();
        App.SettingsStore.Save();
    }
}