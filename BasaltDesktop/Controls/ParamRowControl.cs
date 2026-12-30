using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Text.Json.Nodes;
using BasaltDesktop.Services;

namespace BasaltDesktop.Controls;

/// <summary>配置编辑器里的一行参数：中文名 + 键名 + 说明 + 输入控件 + 恢复默认按钮。</summary>
public sealed class ParamRowControl
{
    private static Brush Res(string k) => (Brush)Application.Current.Resources[k];

    public ConfigParamDef Def { get; }
    public string Scope { get; }
    public int ModelIndex { get; }
    public FrameworkElement Root { get; }

    private readonly ComboBox? _combo;
    private readonly TextBox? _box;
    private readonly Border _badge;
    private readonly Button _resetBtn;
    private readonly List<string?> _comboValues = new();
    private readonly List<ComboBoxItem> _extraItems = new();
    private readonly TextBlock? _metaText;
    private readonly TextBlock? _descText;
    private readonly Func<ConfigDocument?> _doc;
    private readonly Action<ParamRowControl> _changed;
    private bool _loading;

    public ParamRowControl(ConfigParamDef def, string scope, int modelIndex, Func<ConfigDocument?> doc, Action<ParamRowControl> changed)
    {
        Def = def;
        Scope = scope;
        ModelIndex = modelIndex;
        _doc = doc;
        _changed = changed;

        var grid = new Grid { Margin = new Thickness(0, 7, 0, 7) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // ---------------- 左侧文字 ----------------
        var left = new StackPanel { Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(left, 0);

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var zh = new TextBlock
        {
            Text = string.IsNullOrEmpty(def.ZhLabel) ? def.Key : def.ZhLabel,
            FontSize = 13,
            Foreground = Res("TextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var key = new TextBlock
        {
            Text = def.Key,
            FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
            FontSize = 11.5,
            Foreground = Res("TextDimBrush"),
            Margin = new Thickness(8, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _badge = new Border
        {
            Background = Res("AccentSoftBrush"),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = new TextBlock { Text = "已设置", FontSize = 10.5, Foreground = Res("WarnFgBrush") },
        };
        titleRow.Children.Add(zh);
        titleRow.Children.Add(key);
        titleRow.Children.Add(_badge);
        left.Children.Add(titleRow);

        _descText = new TextBlock
        {
            Text = string.IsNullOrEmpty(def.Summary) ? "（无说明）" : def.Summary,
            FontSize = 11.5,
            Foreground = Res("TextFaintBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 0),
        };
        left.Children.Add(_descText);

        string meta = $"默认：{(string.IsNullOrEmpty(def.DefaultValue) ? "—" : def.DefaultValue)}  ·  类型：{(string.IsNullOrEmpty(def.TypeHint) ? "—" : def.TypeHint)}";
        if (def.Kind == ConfigParamKind.List) meta += "  ·  可填逗号分隔文本或 JSON 数组";
        _metaText = new TextBlock
        {
            Text = meta,
            FontSize = 10.8,
            Foreground = Res("TextFaintBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        };
        left.Children.Add(_metaText);

        string tip = (string.IsNullOrEmpty(def.Summary) ? "" : def.Summary + "\n\n") +
                     $"键名：{def.Key}\n默认：{(string.IsNullOrEmpty(def.DefaultValue) ? "—" : def.DefaultValue)}\n类型：{(string.IsNullOrEmpty(def.TypeHint) ? "—" : def.TypeHint)}\n留空 = 移除该键，使用引擎默认值。";
        ToolTipService.SetToolTip(left, tip);
        ToolTipService.SetInitialShowDelay(left, 450);
        ToolTipService.SetShowDuration(left, 60000);
        grid.Children.Add(left);

        // ---------------- 右侧控件 ----------------
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Grid.SetColumn(right, 1);

        if (def.Kind is ConfigParamKind.Bool or ConfigParamKind.Enum)
        {
            _combo = new ComboBox
            {
                Style = (Style)Application.Current.Resources["Combo"],
                Width = 224,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _comboValues.Add(null);
            _combo.Items.Add(new ComboBoxItem { Content = "未设置（使用默认）" });
            if (def.Kind == ConfigParamKind.Bool)
            {
                _comboValues.Add("true");
                _combo.Items.Add(new ComboBoxItem { Content = "true（开启）" });
                _comboValues.Add("false");
                _combo.Items.Add(new ComboBoxItem { Content = "false（关闭）" });
            }
            else
            {
                foreach (var opt in (def.Options ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (_comboValues.Contains(opt)) continue;
                    _comboValues.Add(opt);
                    _combo.Items.Add(new ComboBoxItem { Content = opt });
                }
            }
            _combo.SelectionChanged += Combo_SelectionChanged;
            right.Children.Add(_combo);
        }
        else
        {
            _box = new TextBox
            {
                Style = (Style)Application.Current.Resources["Input"],
                Width = 224,
                FontSize = 12.5,
                Padding = new Thickness(9, 6, 9, 6),
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = def.Kind == ConfigParamKind.List
                    ? new FontFamily("Consolas, Cascadia Mono, Courier New")
                    : new FontFamily("Microsoft YaHei UI, Segoe UI"),
                ToolTip = "留空 = 移除该键，使用引擎默认值。JSON 数字/布尔会按类型保存，字符串可直接填写；要强制保存为字符串请加双引号。",
            };
            _box.TextChanged += Box_TextChanged;
            right.Children.Add(_box);
        }

        _resetBtn = new Button
        {
            Content = "默认",
            Style = (Style)Application.Current.Resources["BtnGhost"],
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "移除此键，恢复引擎默认值",
        };
        _resetBtn.Click += Reset_Click;
        right.Children.Add(_resetBtn);

        string autoId = $"Cfg_{Scope}_{ModelIndex}_{Def.Key}";
        string autoName = string.IsNullOrEmpty(def.ZhLabel) ? def.Key : $"{def.ZhLabel} ({def.Key})";
        if (_combo != null)
        {
            AutomationProperties.SetAutomationId(_combo, autoId);
            AutomationProperties.SetName(_combo, autoName);
        }
        if (_box != null)
        {
            AutomationProperties.SetAutomationId(_box, autoId);
            AutomationProperties.SetName(_box, autoName);
        }
        AutomationProperties.SetAutomationId(_resetBtn, autoId + "__reset");
        AutomationProperties.SetName(_resetBtn, "恢复默认 (" + def.Key + ")");

        grid.Children.Add(right);
        Root = grid;
    }

    /// <summary>这些键即使填了纯数字也应当保存为字符串。</summary>
    private bool ForceString => Def.Key is "model" or "alias" or "base" or "vision-exe";

    public bool IsSet
    {
        get
        {
            var doc = _doc();
            return doc != null && doc.IsSet(Scope, ModelIndex, Def.Key);
        }
    }

    /// <summary>从文档刷新控件显示（不触发写回，不移动光标）。</summary>
    public void LoadFromDoc()
    {
        _loading = true;
        try
        {
            var doc = _doc();
            bool has = doc != null && doc.IsSet(Scope, ModelIndex, Def.Key);
            string value = has ? ConfigDocument.FormatValue(doc!.GetValue(Scope, ModelIndex, Def.Key)) : "";
            ApplyToEditors(has, value);
            UpdateState(has);
        }
        finally
        {
            _loading = false;
        }
    }

    private void ApplyToEditors(bool has, string text)
    {
        if (_combo != null)
        {
            // 清理上一次加载时可能添加的“当前值”额外选项
            foreach (var extra in _extraItems)
            {
                int idx = _combo.Items.IndexOf(extra);
                if (idx >= 0 && idx < _comboValues.Count) _comboValues.RemoveAt(idx);
                _combo.Items.Remove(extra);
            }
            _extraItems.Clear();

            int select = 0;
            if (has)
            {
                string match = text;
                if (Def.Kind == ConfigParamKind.Bool)
                {
                    var low = text.Trim().ToLowerInvariant();
                    match = low is "true" or "on" or "1" ? "true" : low is "false" or "off" or "0" ? "false" : low;
                }
                int idx = _comboValues.FindIndex(v => string.Equals(v, match, StringComparison.Ordinal));
                if (idx < 0)
                {
                    // 文件里是列表以外的值：追加一项显示出来，避免显示成“未设置”
                    var extra = new ComboBoxItem { Content = $"当前值：{text}" };
                    _comboValues.Add(match);
                    _combo.Items.Add(extra);
                    _extraItems.Add(extra);
                    idx = _comboValues.Count - 1;
                }
                select = idx;
            }
            _combo.SelectedIndex = select;
        }
        else if (_box != null)
        {
            if (!string.Equals(_box.Text, text, StringComparison.Ordinal)) _box.Text = text;
        }
    }

    private void UpdateState(bool has)
    {
        _badge.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        _resetBtn.IsEnabled = has;
    }

    private void Combo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        var doc = _doc();
        if (doc == null) return;
        int i = _combo!.SelectedIndex;
        string? raw = i >= 0 && i < _comboValues.Count ? _comboValues[i] : null;
        JsonNode? value = null;
        if (raw != null)
        {
            value = Def.Kind == ConfigParamKind.Bool
                ? (raw == "true" ? JsonValue.Create(true) : JsonValue.Create(false))
                : ConfigDocument.ParseValue(ConfigParamKind.Text, raw, out _);
        }
        bool changed = doc.SetValue(Scope, ModelIndex, Def.Key, value);
        UpdateState(doc.IsSet(Scope, ModelIndex, Def.Key));
        if (changed) _changed(this);
    }

    private void Box_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        var doc = _doc();
        if (doc == null) return;
        string text = _box!.Text;
        JsonNode? value;
        if (ForceString)
        {
            var trimmed = text.Trim();
            value = trimmed.Length == 0 ? null : JsonValue.Create(trimmed);
        }
        else
        {
            value = ConfigDocument.ParseValue(Def.Kind, text, out string? err);
            if (err != null) return;
        }
        bool changed = doc.SetValue(Scope, ModelIndex, Def.Key, value);
        UpdateState(doc.IsSet(Scope, ModelIndex, Def.Key));
        if (changed) _changed(this);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var doc = _doc();
        if (doc == null) return;
        bool changed = doc.Remove(Scope, ModelIndex, Def.Key);
        LoadFromDoc();
        if (changed) _changed(this);
    }
}
