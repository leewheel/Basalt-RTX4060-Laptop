using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BasaltDesktop.Models;

namespace BasaltDesktop.Controls;

/// <summary>一条聊天消息的视觉元素（用户气泡 / 助手卡片），支持流式刷新。</summary>
public sealed class MessageView
{
    private static Brush Res(string k) => (Brush)Application.Current.Resources[k];
    private static Style St(string k) => (Style)Application.Current.Resources[k];

    public ChatMessage Msg { get; }
    public FrameworkElement Root { get; }

    private Border? _bodyHost;
    private Border? _reasonWrap;
    private TextBox? _reasonText;
    private ToggleButton? _reasonToggle;
    private TextBlock? _statsText;
    private TextBlock? _liveText;
    private TextBlock? _errText;
    private string _renderedContent = "";
    private string _renderedReason = "";
    private bool _reasonAutoCollapsed;

    public MessageView(ChatMessage msg, bool streaming = false)
    {
        Msg = msg;
        Root = msg.Role == "user" ? BuildUser() : BuildAssistant();
        if (msg.Role == "assistant")
        {
            if (streaming) ShowLive("正在连接模型…");
            else RefreshFinal();
        }
    }

    // ------------------------------------------------------------ user

    private FrameworkElement BuildUser()
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 780, Margin = new Thickness(48, 8, 0, 8) };
        var bubble = new Border
        {
            Background = Res("UserBubbleBrush"),
            BorderBrush = Res("UserBubbleBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14, 14, 4, 14),
            Padding = new Thickness(14, 10, 14, 10),
        };
        var tb = new TextBox
        {
            Text = Msg.Content,
            Style = St("Selectable"),
            Foreground = Res("TextBrush"),
        };
        bubble.Child = tb;
        stack.Children.Add(bubble);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 3, 4, 0) };
        footer.Children.Add(new TextBlock { Text = Msg.Time.ToString("HH:mm"), FontSize = 11, Foreground = Res("TextFaintBrush"), VerticalAlignment = VerticalAlignment.Center });
        footer.Children.Add(MakeCopyButton(Msg.Content, "复制"));
        stack.Children.Add(footer);
        return stack;
    }

    // ------------------------------------------------------------ assistant

    private FrameworkElement BuildAssistant()
    {
        var outer = new Border
        {
            Background = Res("PanelBrush"),
            BorderBrush = Res("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 11, 16, 12),
            Margin = new Thickness(0, 8, 44, 8),
        };
        var stack = new StackPanel();

        var header = new DockPanel();
        var copy = MakeCopyButton(Msg.Content, "复制", () => Msg.Content);
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = Res("AccentBrush"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        left.Children.Add(new TextBlock { Text = "Basalt", FontWeight = FontWeights.SemiBold, FontSize = 12.5, Foreground = Res("TextBrush"), VerticalAlignment = VerticalAlignment.Center });
        if (!string.IsNullOrEmpty(Msg.Model))
        {
            left.Children.Add(new TextBlock { Text = " · " + Msg.Model, FontSize = 11.5, Foreground = Res("TextDimBrush"), VerticalAlignment = VerticalAlignment.Center });
        }
        header.Children.Add(left);
        stack.Children.Add(header);

        // 思考过程
        _reasonWrap = new Border
        {
            Background = Res("AssistantBubbleBrush"),
            BorderBrush = Res("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 5, 10, 8),
            Margin = new Thickness(0, 8, 0, 4),
            Visibility = Visibility.Collapsed,
        };
        var rsp = new StackPanel();
        _reasonToggle = new ToggleButton
        {
            Style = St("FoldButton"),
            Content = "思考过程",
            IsChecked = false,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _reasonToggle.Checked += (_, _) => { if (_reasonText != null) _reasonText.Visibility = Visibility.Visible; };
        _reasonToggle.Unchecked += (_, _) => { if (_reasonText != null) _reasonText.Visibility = Visibility.Collapsed; };
        _reasonText = new TextBox
        {
            Style = St("Selectable"),
            Foreground = Res("TimestampBrush"),
            FontSize = 12.2,
            Margin = new Thickness(4, 4, 2, 0),
            Visibility = Visibility.Collapsed,
        };
        rsp.Children.Add(_reasonToggle);
        rsp.Children.Add(_reasonText);
        _reasonWrap.Child = rsp;
        stack.Children.Add(_reasonWrap);

        // 正文
        _bodyHost = new Border { Margin = new Thickness(0, 3, 0, 0) };
        stack.Children.Add(_bodyHost);

        // 错误
        _errText = new TextBlock
        {
            Foreground = Res("RedBrush"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        stack.Children.Add(_errText);

        // 实时状态
        _liveText = new TextBlock
        {
            Foreground = Res("TextDimBrush"),
            FontSize = 12,
            Margin = new Thickness(1, 5, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        stack.Children.Add(_liveText);

        // 统计
        _statsText = new TextBlock
        {
            Foreground = Res("TextFaintBrush"),
            FontSize = 11.3,
            Margin = new Thickness(1, 7, 0, 0),
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
        };
        stack.Children.Add(_statsText);

        outer.Child = stack;
        return outer;
    }

    private static string friendlyFinish(string? fr) => fr switch
    {
        "length" => "，结束原因：达到最大输出长度上限（length），可增大最大输出 tokens",
        "stop" => "，结束原因：模型直接结束（stop）",
        null or "" => "，且未收到结束原因",
        _ => $"，结束原因：{fr}",
    };

    private Button MakeCopyButton(string text, string label, Func<string>? getText = null)
    {
        var btn = new Button
        {
            Content = label,
            Style = St("BtnGhost"),
            FontSize = 11.3,
            Padding = new Thickness(7, 2, 7, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) =>
        {
            try
            {
                var t = getText != null ? getText() : text;
                if (!string.IsNullOrEmpty(t)) Clipboard.SetText(t);
                btn.Content = "已复制";
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.3) };
                timer.Tick += (_, _) => { timer.Stop(); btn.Content = label; };
                timer.Start();
            }
            catch { }
        };
        return btn;
    }

    // ------------------------------------------------------------ streaming / final

    public void ShowLive(string text)
    {
        if (_liveText == null) return;
        _liveText.Text = text;
        _liveText.Visibility = Visibility.Visible;
        if (_statsText != null) _statsText.Visibility = Visibility.Collapsed;
        if (_errText != null) _errText.Visibility = Visibility.Collapsed;
    }

    public void UpdateStreaming(string content, string reasoning, double elapsed)
    {
        if (_reasonWrap != null && _reasonToggle != null && _reasonText != null)
        {
            if (!string.IsNullOrEmpty(reasoning))
            {
                if (_reasonWrap.Visibility != Visibility.Visible)
                {
                    _reasonWrap.Visibility = Visibility.Visible;
                    _reasonToggle.IsChecked = true;   // 思考时默认展开
                }
                if (reasoning.Length != _renderedReason.Length || !string.Equals(reasoning, _renderedReason, StringComparison.Ordinal))
                {
                    _renderedReason = reasoning;
                    _reasonText.Text = reasoning;
                    _reasonToggle.Content = $"思考过程 · {reasoning.Length} 字";
                }
            }
            bool hasContent = !string.IsNullOrEmpty(content);
            if (hasContent && !_reasonAutoCollapsed && _reasonToggle.IsChecked == true)
            {
                _reasonAutoCollapsed = true;
                _reasonToggle.IsChecked = false;  // 开始输出正文后自动收起
            }
        }

        if (!string.IsNullOrEmpty(content) && content != _renderedContent && _bodyHost != null)
        {
            _renderedContent = content;
            _bodyHost.Child = MarkdownView.Build(content);
        }

        if (_liveText != null)
        {
            _liveText.Visibility = Visibility.Visible;
            _liveText.Text = string.IsNullOrEmpty(content)
                ? $"正在思考… {elapsed:F1}s"
                : $"正在生成… 已输出 {content.Length} 字 · {elapsed:F1}s";
        }
    }

    /// <summary>生成结束（正常/停止/出错）后做一次完整渲染。</summary>
    public void RefreshFinal()
    {
        var content = Msg.Content ?? "";
        if (_bodyHost != null)
        {
            if (content.Length > 0 && content != _renderedContent)
            {
                _renderedContent = content;
                _bodyHost.Child = MarkdownView.Build(content);
            }
            else if (content.Length == 0 && _bodyHost.Child == null && string.IsNullOrEmpty(Msg.Error))
            {
                _bodyHost.Child = new TextBlock
                {
                    Text = !string.IsNullOrEmpty(Msg.Reasoning)
                        ? "（模型只输出了思考内容，未给出正文；可展开上方「思考过程」查看，或在「参数」里调大最大输出 tokens 后重试。）"
                        : (Msg.Stopped ? "（已停止，未输出正文）" : $"（未收到正文回复{friendlyFinish(Msg.Stats?.FinishReason)}）"),
                    Foreground = Res("TextDimBrush"),
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                };
            }
        }
        if (_reasonWrap != null && _reasonText != null && _reasonToggle != null)
        {
            var reason = Msg.Reasoning ?? "";
            if (reason.Length > 0)
            {
                _reasonWrap.Visibility = Visibility.Visible;
                if (reason != _renderedReason)
                {
                    _renderedReason = reason;
                    _reasonText.Text = reason;
                }
                _reasonToggle.Content = $"思考过程 · {reason.Length} 字";
                _reasonToggle.IsChecked = false;
            }
            else
            {
                _reasonWrap.Visibility = Visibility.Collapsed;
            }
        }
        if (_liveText != null) _liveText.Visibility = Visibility.Collapsed;

        if (_errText != null)
        {
            if (!string.IsNullOrEmpty(Msg.Error)) { _errText.Text = "出错：" + Msg.Error; _errText.Visibility = Visibility.Visible; }
            else _errText.Visibility = Visibility.Collapsed;
        }

        if (_statsText != null)
        {
            var parts = new List<string>();
            var s = Msg.Stats;
            if (s != null)
            {
                if (s.PromptTokens > 0) parts.Add($"输入 {s.PromptTokens} tokens");
                if (s.CompletionTokens > 0)
                    parts.Add($"输出 {s.CompletionTokens}" + (s.ReasoningTokens > 0 ? $"（思考 {s.ReasoningTokens}）" : "") + " tokens");
                if (s.DecodeTokPerSec > 0) parts.Add($"解码 {s.DecodeTokPerSec:F1} tok/s");
                if (s.TtftSec > 0) parts.Add($"首字 {s.TtftSec:F2}s");
                if (s.TotalSec > 0) parts.Add($"用时 {s.TotalSec:F1}s");
                if (!string.IsNullOrEmpty(s.FinishReason) && s.FinishReason != "stop" && s.FinishReason != "length") parts.Add($"结束：{s.FinishReason}");
            }
            if (Msg.Stopped) parts.Add("已手动停止");
            if (parts.Count > 0)
            {
                _statsText.Text = string.Join("  ·  ", parts);
                _statsText.Visibility = Visibility.Visible;
            }
            else _statsText.Visibility = Visibility.Collapsed;
        }
    }
}