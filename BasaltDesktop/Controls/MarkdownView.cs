using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace BasaltDesktop.Controls;

/// <summary>把模型输出的 Markdown 渲染成 WPF 元素（标题、代码块、列表、表格、引用、行内格式）。</summary>
public static class MarkdownView
{
    private static readonly FontFamily BodyFont = new("Microsoft YaHei UI, Segoe UI");
    public static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    private static readonly Regex InlineRx = new(
        @"(?<code>`+)(?<codetext>[^`\n]+?)\k<code>" +
        @"|(?<bold>\*\*)(?<boldtext>.+?)\*\*" +
        @"|(?<bold2>__)(?<boldtext2>.+?)__" +
        @"|(?<strike>~~)(?<striketext>.+?)~~" +
        @"|(?<link>)\[(?<ltext>[^\]]+)\]\((?<lurl>https?://[^)\s]+)\)" +
        @"|(?<italic>\*)(?<italtext>[^\s*][^*\n]*?)\*(?!\*)",
        RegexOptions.Compiled);

    private static readonly Regex ListRx = new(@"^(\s*)([-*+]|\d+[.)])\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex HeadingRx = new(@"^\s{0,3}(#{1,6})\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex HrRx = new(@"^\s{0,3}((-\s*){3,}|(\*\s*){3,}|(_\s*){3,})$", RegexOptions.Compiled);
    private static readonly Regex TableSepRx = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$", RegexOptions.Compiled);

    public static FrameworkElement Build(string? markdown)
    {
        var root = new StackPanel();
        try
        {
            RenderInto(root, markdown ?? "");
        }
        catch
        {
            root.Children.Add(new TextBlock { Text = markdown ?? "", TextWrapping = TextWrapping.Wrap, Foreground = Res("TextBrush") });
        }
        return root;
    }

    private static bool IsBlockStart(string[] lines, int i)
    {
        var line = lines[i];
        var t = line.TrimStart();
        if (t.StartsWith("```")) return true;
        if (HeadingRx.IsMatch(line)) return true;
        if (HrRx.IsMatch(line)) return true;
        if (t.StartsWith(">")) return true;
        if (ListRx.IsMatch(line)) return true;
        if (t.StartsWith('|') && i + 1 < lines.Length && TableSepRx.IsMatch(lines[i + 1])) return true;
        return false;
    }

    private static void RenderInto(StackPanel panel, string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            // 代码块
            if (trimmed.StartsWith("```"))
            {
                string lang = trimmed.Substring(3).Trim();
                var sb = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```"))
                {
                    sb.Append(lines[i]).Append('\n');
                    i++;
                }
                if (i < lines.Length) i++;
                panel.Children.Add(BuildCodeBlock(lang, sb.ToString().TrimEnd('\n')));
                continue;
            }

            if (string.IsNullOrWhiteSpace(line)) { i++; continue; }

            // 标题
            var hm = HeadingRx.Match(line);
            if (hm.Success)
            {
                int level = hm.Groups[1].Value.Length;
                double size = level == 1 ? 20 : level == 2 ? 17.5 : level == 3 ? 15.5 : 14;
                var tb = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Res("TextBrush"),
                    FontWeight = FontWeights.Bold,
                    FontSize = size,
                    Margin = new Thickness(0, level <= 2 ? 10 : 8, 0, 4),
                };
                AddInlines(tb.Inlines, hm.Groups[2].Value.Trim());
                panel.Children.Add(tb);
                i++;
                continue;
            }

            // 分割线
            if (HrRx.IsMatch(line))
            {
                panel.Children.Add(new Border { Height = 1, Background = Res("BorderBrush"), Margin = new Thickness(0, 8, 0, 8) });
                i++;
                continue;
            }

            // 表格
            if (trimmed.StartsWith('|') && i + 1 < lines.Length && TableSepRx.IsMatch(lines[i + 1]))
            {
                var rows = new List<string[]> { SplitCells(line) };
                i += 2;
                while (i < lines.Length && lines[i].TrimStart().StartsWith('|'))
                {
                    rows.Add(SplitCells(lines[i]));
                    i++;
                }
                panel.Children.Add(BuildTable(rows));
                continue;
            }

            // 引用
            if (trimmed.StartsWith(">"))
            {
                var sb = new StringBuilder();
                while (i < lines.Length && lines[i].TrimStart().StartsWith(">"))
                {
                    var q = lines[i].TrimStart();
                    q = q.Length > 0 ? q.Substring(1) : q;
                    if (q.StartsWith(" ")) q = q.Substring(1);
                    sb.AppendLine(q);
                    i++;
                }
                var quoteText = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Res("TextDimBrush"),
                    FontSize = 13,
                    LineHeight = 21,
                };
                AddInlines(quoteText.Inlines, sb.ToString().TrimEnd());
                panel.Children.Add(new Border
                {
                    BorderBrush = Res("BorderStrongBrush"),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 2, 0, 2),
                    Margin = new Thickness(0, 4, 0, 4),
                    Child = quoteText,
                });
                continue;
            }

            // 列表
            var lm = ListRx.Match(line);
            if (lm.Success)
            {
                var listPanel = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
                while (i < lines.Length)
                {
                    var m = ListRx.Match(lines[i]);
                    if (!m.Success) break;
                    string indent = m.Groups[1].Value;
                    string marker = m.Groups[2].Value;
                    string content = m.Groups[3].Value;
                    i++;
                    // 续行（缩进、非列表）
                    var extra = new StringBuilder();
                    while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && !ListRx.IsMatch(lines[i]) && !IsBlockStart(lines, i) && char.IsWhiteSpace(lines[i][0]))
                    {
                        extra.Append(' ').Append(lines[i].Trim());
                        i++;
                    }
                    if (extra.Length > 0) content += extra.ToString();

                    bool ordered = char.IsDigit(marker[0]);
                    var row = new DockPanel { Margin = new Thickness(indent.Length * 6 + 4, 2, 0, 2) };
                    var bullet = new TextBlock
                    {
                        Text = ordered ? marker : "•",
                        Foreground = ordered ? Res("TextDimBrush") : Res("AccentBrush"),
                        FontSize = 13.5,
                        Width = ordered ? 26 : 16,
                        Margin = new Thickness(0, 0, 2, 0),
                        VerticalAlignment = VerticalAlignment.Top,
                    };
                    DockPanel.SetDock(bullet, Dock.Left);
                    row.Children.Add(bullet);
                    var body = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = Res("TextBrush"),
                        FontSize = 13.5,
                        LineHeight = 22,
                    };
                    AddInlines(body.Inlines, content);
                    row.Children.Add(body);
                    listPanel.Children.Add(row);
                }
                panel.Children.Add(listPanel);
                continue;
            }

            // 普通段落
            var para = new List<string>();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && (para.Count == 0 || !IsBlockStart(lines, i)))
            {
                para.Add(lines[i]);
                i++;
            }
            var ptb = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Foreground = Res("TextBrush"),
                FontSize = 13.5,
                LineHeight = 22,
                Margin = new Thickness(0, 3, 0, 3),
            };
            AddInlines(ptb.Inlines, string.Join("\n", para));
            panel.Children.Add(ptb);
        }
    }

    private static string[] SplitCells(string line)
    {
        var t = line.Trim();
        if (t.StartsWith('|')) t = t.Substring(1);
        if (t.EndsWith('|')) t = t.Substring(0, t.Length - 1);
        return t.Split('|').Select(s => s.Trim()).ToArray();
    }

    private static FrameworkElement BuildTable(List<string[]> rows)
    {
        int cols = rows.Max(r => r.Length);
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cells = rows[r];
            for (int c = 0; c < cols; c++)
            {
                bool header = r == 0;
                var tb = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12.5,
                    FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = header ? Res("TextBrush") : Res("TextDimBrush"),
                    Margin = new Thickness(8, 5, 8, 5),
                };
                AddInlines(tb.Inlines, c < cells.Length ? cells[c] : "");
                var border = new Border
                {
                    Background = header ? Res("CodeHeaderBrush") : Brushes.Transparent,
                    BorderBrush = Res("BorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, r == rows.Count - 1 ? 1 : 0.5),
                    Child = tb,
                };
                Grid.SetRow(border, r);
                Grid.SetColumn(border, c);
                grid.Children.Add(border);
            }
        }
        var outer = new Border
        {
            BorderBrush = Res("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = grid,
            Margin = new Thickness(0, 2, 0, 2),
        };
        return outer;
    }

    private static FrameworkElement BuildCodeBlock(string lang, string code)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var copyBtn = new Button
        {
            Content = "复制",
            Style = (Style)Application.Current.Resources["BtnGhost"],
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 11.5,
            ToolTip = "复制代码",
        };
        copyBtn.Click += (_, _) =>
        {
            try { Clipboard.SetText(code); } catch { }
        };

        var header = new DockPanel { Margin = new Thickness(12, 5, 5, 0) };
        DockPanel.SetDock(copyBtn, Dock.Right);
        header.Children.Add(copyBtn);
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(lang) ? "code" : lang,
            FontSize = 11,
            Foreground = Res("TextFaintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = MonoFont,
        });
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        var box = new TextBox
        {
            Text = code,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            AcceptsReturn = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Res("TextBrush"),
            FontFamily = MonoFont,
            FontSize = 12.5,
            Padding = new Thickness(12, 4, 12, 11),
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsTabStop = false,
            SelectionBrush = Res("SelectionBrush"),
        };
        // 去掉默认 TextBox 模板的边框/背景
        var tpl = new ControlTemplate(typeof(TextBox));
        var sv = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        sv.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        sv.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        sv.SetValue(ScrollViewer.FocusableProperty, false);
        sv.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
        tpl.VisualTree = sv;
        box.Template = tpl;
        Grid.SetRow(box, 1);
        grid.Children.Add(box);

        return new Border
        {
            Background = Res("CodeBgBrush"),
            BorderBrush = Res("BorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 5, 0, 5),
            Child = grid,
        };
    }

    private static void AddInlines(InlineCollection inlines, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        int pos = 0;
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (Match m in InlineRx.Matches(normalized))
        {
            if (m.Index > pos) AddPlain(inlines, normalized.Substring(pos, m.Index - pos));
            if (m.Groups["code"].Success)
            {
                inlines.Add(new Run(m.Groups["codetext"].Value)
                {
                    FontFamily = MonoFont,
                    FontSize = 12,
                    Background = Res("CodeInlineBgBrush"),
                    Foreground = Res("WarnFgBrush"),
                });
            }
            else if (m.Groups["bold"].Success)
            {
                inlines.Add(new Run(m.Groups["boldtext"].Value) { FontWeight = FontWeights.Bold });
            }
            else if (m.Groups["bold2"].Success)
            {
                inlines.Add(new Run(m.Groups["boldtext2"].Value) { FontWeight = FontWeights.Bold });
            }
            else if (m.Groups["strike"].Success)
            {
                inlines.Add(new Run(m.Groups["striketext"].Value) { TextDecorations = TextDecorations.Strikethrough });
            }
            else if (m.Groups["italic"].Success)
            {
                inlines.Add(new Run(m.Groups["italtext"].Value) { FontStyle = FontStyles.Italic });
            }
            else if (m.Groups["lurl"].Success)
            {
                var url = m.Groups["lurl"].Value;
                var link = new Hyperlink(new Run(m.Groups["ltext"].Value))
                {
                    Foreground = Res("BlueBrush"),
                    ToolTip = url,
                };
                try { link.NavigateUri = new Uri(url); } catch { }
                link.RequestNavigate += (_, e) =>
                {
                    try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
                };
                inlines.Add(link);
            }
            pos = m.Index + m.Length;
        }
        if (pos < normalized.Length) AddPlain(inlines, normalized.Substring(pos));
    }

    private static void AddPlain(InlineCollection inlines, string text)
    {
        var parts = text.Split('\n');
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) inlines.Add(new LineBreak());
            if (parts[i].Length > 0) inlines.Add(new Run(parts[i]));
        }
    }
}