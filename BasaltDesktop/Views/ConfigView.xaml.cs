using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BasaltDesktop.Controls;
using BasaltDesktop.Models;
using BasaltDesktop.Services;

namespace BasaltDesktop.Views;

/// <summary>
/// 图形化参数编辑器：覆盖引擎接受的全部 basalt_config*.json 参数
/// （models 每个条目、engine、server 以及原始 JSON），保存前调用引擎自带的 config check。
/// </summary>
public partial class ConfigView : UserControl
{
    private static readonly string[] EntryGroupOrder =
        { "model", "context", "vision", "sampling", "reasoning", "memory", "spec", "cache", "vectors", "diag", "bench", "other" };
    private static readonly string[] ServerGroupOrder =
        { "network", "image", "sampling", "stats", "mock", "other" };

    private static readonly string[] QuickEntryKeys =
    {
        "model", "alias", "gpu", "kv", "max-context", "max-running",
        "vision", "vision-cache-mib", "media-cache",
        "temperature", "top-p", "top-k", "reasoning-effort", "reasoning-budget-tokens",
    };
    private static readonly string[] QuickEngineKeys =
    {
        "resident-experts", "resident-cpu-experts", "ple-io", "fit-max-tokens",
        "vram-reserve-mib", "ram-reserve-mib", "expert-cache", "pool-workers",
        "prefill", "drafter", "spec",
    };
    private static readonly string[] QuickServerKeys =
    {
        "host", "port", "web-host", "web-port", "allowed-host", "cors-origin",
        "max-payload-mib", "max-queue", "queue-timeout", "max-loaded-models", "lazy",
        "more-samplers", "thinking-temperature",
    };

    private sealed class GroupInfo
    {
        public Border Card = null!;
        public TextBlock Count = null!;
        public int Total;
        public List<ParamRowControl> Rows = new();
    }

    private sealed class PanelInfo
    {
        public StackPanel Panel = null!;
        public List<ParamRowControl> Rows = new();
        public List<GroupInfo> Groups = new();
        public TextBlock? EmptyHint;
    }

    private ConfigDocument? _doc;
    private JsonNode? _originalRoot;
    private string _file = "";
    private int _selectedModel;
    private int _diffCount;
    private bool _ready;
    private bool _initialized;
    private bool _busy;
    private bool _loadingCombo;
    private string _activeTab = "quick";
    private string _query = "";
    private bool _onlySet;

    private readonly Dictionary<string, PanelInfo> _panels = new();
    private readonly Dictionary<(string Scope, int Model, string Key), List<ParamRowControl>> _rowsByKey = new();
    private int _panelsModelIndex = -1;

    public ConfigView()
    {
        InitializeComponent();
        _ready = true;
        Loaded += (_, _) => { if (!_initialized) Initialize(); };
        App.Server.StateChanged += OnServerStateChanged;
    }

    // ============================================================ 初始化 / 对外入口

    private void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        string want = App.Settings.ConfigFile;
        string? selected = RefreshFileCombo(want);
        if (!string.IsNullOrEmpty(selected)) LoadFile(selected);
        else
        {
            _doc = null;
            NoDocHint.Visibility = Visibility.Visible;
            UpdateModelPickerVisibility();
            UpdateHeader();
            UpdateEngineStatus();
        }
    }

    /// <summary>切换到本页时由 MainWindow 调用。</summary>
    public void OnShown()
    {
        if (!_initialized) { Initialize(); return; }
        // 其他页面或外部工具可能新建/删除了配置文件：刷新列表，但不重载当前文档
        App.ReloadConfigs();
        string? selected = RefreshFileCombo(_file);
        if (_doc == null && !string.IsNullOrEmpty(selected)) LoadFile(selected);
        else if (_doc != null && !string.IsNullOrEmpty(selected) &&
                 !string.Equals(selected, _file, StringComparison.OrdinalIgnoreCase))
        {
            // 当前文件被外部删除：切到列表里的第一个
            LoadFile(selected);
        }
        UpdateHeader();
        UpdateEngineStatus();
    }

    private void OnServerStateChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_initialized) return;
            UpdateEngineStatus();
            UpdateHeader();
        }));
    }

    // ============================================================ 文件选择与加载

    private string? SelectedFile() => (FileCombo.SelectedItem as ComboBoxItem)?.Tag as string;

    /// <summary>刷新配置文件下拉列表，返回最终选中的文件名。</summary>
    private string? RefreshFileCombo(string? want)
    {
        _loadingCombo = true;
        try
        {
            FileCombo.Items.Clear();
            var configs = App.Configs.Where(c => !c.IsModelOnly).ToList();
            int sel = -1, i = 0;
            foreach (var c in configs)
            {
                var item = new ComboBoxItem { Content = $"{c.FileName}   ·   端口 {c.Port}", Tag = c.FileName };
                FileCombo.Items.Add(item);
                if (string.Equals(c.FileName, want, StringComparison.OrdinalIgnoreCase)) sel = i;
                i++;
            }
            if (sel < 0 && FileCombo.Items.Count > 0) sel = 0;
            FileCombo.SelectedIndex = sel;
            return sel >= 0 ? SelectedFile() : null;
        }
        finally
        {
            _loadingCombo = false;
        }
    }

    private void LoadFile(string fileName)
    {
        var cfg = App.Configs.FirstOrDefault(c => !c.IsModelOnly && c.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
        if (cfg == null)
        {
            _doc = null; _file = "";
            ClearPanels();
            NoDocHint.Visibility = Visibility.Visible;
            NoDocHint.Text = "没有找到可编辑的 basalt_config*.json 配置文件。请先在「模型」页创建配置，或点击右上角「重新加载」。";
            UpdateModelPickerVisibility();
            UpdateHeader();
            UpdateEngineStatus();
            return;
        }

        try
        {
            var doc = ConfigDocument.Load(cfg.FullPath);
            _doc = doc;
            _file = cfg.FileName;
            _originalRoot = Snapshot(doc.Root);
            _selectedModel = 0;
            _diffCount = 0;
            HideResult();
            NoDocHint.Visibility = Visibility.Collapsed;
            ClearPanels();
            RebuildModelCombo();
            if (_activeTab == "raw")
            {
                RawBox.Text = doc.ToJsonText();
                UpdateModelPickerVisibility();
            }
            else
            {
                EnsureActivePanel();
                FormScroll.ScrollToTop();
            }
            UpdateHeader();
            UpdateEngineStatus();
        }
        catch (Exception ex)
        {
            _doc = null;
            _file = cfg.FileName;
            ClearPanels();
            RebuildModelCombo();
            NoDocHint.Visibility = Visibility.Visible;
            NoDocHint.Text = $"读取 {cfg.FileName} 失败：{ex.Message}";
            ShowResult(false, new[] { ex.Message }, $"✗ 无法读取 {cfg.FileName}");
            UpdateModelPickerVisibility();
            UpdateHeader();
            UpdateEngineStatus();
        }
    }

    private static JsonNode Snapshot(JsonObject root) => JsonNode.Parse(root.ToJsonString())!;

    private void FileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCombo || !_ready) return;
        string? file = SelectedFile();
        if (string.IsNullOrEmpty(file) || string.Equals(file, _file, StringComparison.OrdinalIgnoreCase)) return;
        if (_doc != null && _doc.Dirty && _diffCount > 0)
        {
            var r = MessageBox.Show("当前配置有未保存的修改，切换文件将丢弃这些修改。\n是否继续？", "切换配置文件",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes)
            {
                RefreshFileCombo(_file);
                return;
            }
        }
        LoadFile(file);
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_doc != null && _doc.Dirty && _diffCount > 0)
        {
            var r = MessageBox.Show("当前配置有未保存的修改，重新加载将丢弃这些修改。\n是否继续？", "重新加载配置",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
        }
        App.ReloadConfigs();
        string want = string.IsNullOrEmpty(_file) ? App.Settings.ConfigFile : _file;
        string? selected = RefreshFileCombo(want);
        if (!string.IsNullOrEmpty(selected)) LoadFile(selected);
    }

    // ============================================================ 模型条目选择

    private void RebuildModelCombo()
    {
        _loadingCombo = true;
        try
        {
            ModelCombo.Items.Clear();
            int count = _doc?.ModelCount ?? 0;
            if (_doc != null)
            {
                for (int i = 0; i < count; i++)
                {
                    var obj = _doc.PeekContainer("entry", i);
                    string alias = obj != null && obj.TryGetPropertyValue("alias", out var a) ? ConfigDocument.FormatValue(a) : "";
                    string model = obj != null && obj.TryGetPropertyValue("model", out var m) ? ConfigDocument.FormatValue(m) : "";
                    string baseAlias = obj != null && obj.TryGetPropertyValue("base", out var b) ? ConfigDocument.FormatValue(b) : "";
                    string desc = baseAlias.Length > 0
                        ? $"适配器 → {baseAlias}"
                        : (model.Length > 0 ? Path.GetFileName(model.Replace('/', '\\')) : "（未填写 model）");
                    ModelCombo.Items.Add(new ComboBoxItem { Content = $"models[{i}] · {(alias.Length > 0 ? alias : "未命名")} · {desc}" });
                }
            }
            if (count > 0)
            {
                if (_selectedModel >= count) _selectedModel = count - 1;
                if (_selectedModel < 0) _selectedModel = 0;
                ModelCombo.SelectedIndex = _selectedModel;
            }
        }
        finally { _loadingCombo = false; }
        UpdateModelPickerVisibility();
    }

    private void UpdateModelPickerVisibility()
    {
        bool show = _doc != null && _activeTab is "quick" or "model";
        ModelPickerCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (_doc != null) RemoveModelBtn.IsEnabled = _doc.ModelCount > 1;
    }

    private void ModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCombo || !_ready || _doc == null) return;
        int idx = ModelCombo.SelectedIndex;
        if (idx < 0 || idx == _selectedModel) return;
        _selectedModel = idx;
        ClearPanels();
        if (_activeTab != "raw")
        {
            EnsureActivePanel();
            FormScroll.ScrollToTop();
        }
        UpdateHeader();
    }

    private void AddModelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        int idx = _doc.AddModelEntry(new JsonObject
        {
            ["model"] = "models/请替换为模型路径.basalt",
            ["alias"] = $"new-model-{_doc.ModelCount + 1}",
        });
        _selectedModel = idx;
        ClearPanels();
        RebuildModelCombo();
        if (_activeTab == "raw") RawBox.Text = _doc.ToJsonText();
        else { EnsureActivePanel(); }
        RefreshGroupCounts();
        UpdateHeader();
        ShowResult(true, null, $"已添加 models[{idx}]（内存中）：请先填写 model 路径，再校验并保存。");
    }

    private void RemoveModelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        if (_doc.ModelCount <= 1)
        {
            ShowResult(false, new[] { "至少需要保留一个模型条目。" }, "无法删除");
            return;
        }
        var r = MessageBox.Show($"确定删除 models[{_selectedModel}] 吗？\n保存前可点「重新加载」放弃。", "删除模型条目",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (r != MessageBoxResult.Yes) return;
        int removed = _selectedModel;
        if (!_doc.RemoveModelEntry(removed)) return;
        if (_selectedModel >= _doc.ModelCount) _selectedModel = _doc.ModelCount - 1;
        ClearPanels();
        RebuildModelCombo();
        if (_activeTab == "raw") RawBox.Text = _doc.ToJsonText();
        else { EnsureActivePanel(); }
        RefreshGroupCounts();
        UpdateHeader();
        ShowResult(true, null, $"已删除 models[{removed}]（内存中），点击「保存」写入磁盘。");
    }

    // ============================================================ 面板构建

    private void ClearPanels()
    {
        RowsHost.Children.Clear();
        _panels.Clear();
        _rowsByKey.Clear();
        _panelsModelIndex = -1;
    }

    private void EnsurePanel(string tag)
    {
        if (_doc == null) return;
        if (_panelsModelIndex != _selectedModel)
        {
            RowsHost.Children.Clear();
            _panels.Clear();
            _rowsByKey.Clear();
            _panelsModelIndex = _selectedModel;
        }
        if (_panels.ContainsKey(tag)) return;
        BuildPanel(tag);
    }

    private void EnsureActivePanel()
    {
        if (_doc == null)
        {
            NoDocHint.Visibility = Visibility.Visible;
            UpdateModelPickerVisibility();
            return;
        }
        if (_activeTab == "raw") return;
        EnsurePanel(_activeTab);
        foreach (var kv in _panels)
            kv.Value.Panel.Visibility = kv.Key == _activeTab ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter();
        UpdateModelPickerVisibility();
    }

    private void BuildPanel(string tag)
    {
        if (_doc == null) return;
        var info = new PanelInfo { Panel = new StackPanel() };
        switch (tag)
        {
            case "quick":
                if (_doc.ModelCount > 0)
                    AddQuickGroup(info, $"模型条目 models[{_selectedModel}] 常用参数", "entry", _selectedModel, QuickEntryKeys);
                else
                    AddPlainHint(info, "当前配置的 models 数组为空，请切换到「模型条目」页点击「添加模型条目」。");
                AddQuickGroup(info, "引擎参数（engine · 所有模型共享）", "engine", 0, QuickEngineKeys);
                AddQuickGroup(info, "服务器（server）", "server", 0, QuickServerKeys);
                break;
            case "model":
                if (_doc.ModelCount == 0)
                    AddPlainHint(info, "当前配置的 models 数组为空，请点击上方「添加模型条目」。");
                else
                    AddGroupedCards(info, ConfigCatalog.ForScope("entry").ToList(), "entry", _selectedModel, EntryGroupOrder);
                break;
            case "engine":
                AddGroupedCards(info, ConfigCatalog.ForScope("engine").ToList(), "engine", 0, EntryGroupOrder);
                break;
            case "server":
                AddGroupedCards(info, ConfigCatalog.ForScope("server").ToList(), "server", 0, ServerGroupOrder);
                break;
        }

        info.EmptyHint = new TextBlock
        {
            Text = "没有匹配的参数。可以清空搜索框，或取消「仅看已设置」。",
            Style = (Style)FindResource("Faint"),
            Margin = new Thickness(6, 12, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        info.Panel.Children.Add(info.EmptyHint);
        info.Panel.Visibility = tag == _activeTab ? Visibility.Visible : Visibility.Collapsed;
        RowsHost.Children.Add(info.Panel);
        _panels[tag] = info;
    }

    private void AddPlainHint(PanelInfo info, string text)
    {
        var card = new Border
        {
            Style = (Style)FindResource("Card"),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 12),
            Child = new TextBlock { Text = text, Style = (Style)FindResource("Dim"), TextWrapping = TextWrapping.Wrap },
        };
        info.Panel.Children.Add(card);
    }

    private void AddQuickGroup(PanelInfo info, string title, string scope, int modelIndex, IEnumerable<string> keys)
    {
        var defs = new List<ConfigParamDef>();
        foreach (var k in keys)
        {
            var d = ConfigCatalog.Find(scope, k);
            if (d != null) defs.Add(d);
        }
        if (defs.Count == 0) return;
        AddGroupCard(info, title, defs, scope, modelIndex);
    }

    private void AddGroupedCards(PanelInfo info, List<ConfigParamDef> defs, string scope, int modelIndex, string[] groupOrder)
    {
        var order = new List<string>();
        foreach (var g in groupOrder)
            if (defs.Any(d => d.Group == g)) order.Add(g);
        foreach (var d in defs)
            if (!order.Contains(d.Group)) order.Add(d.Group);

        foreach (var gid in order)
        {
            var subset = defs.Where(d => d.Group == gid).ToList();
            if (subset.Count == 0) continue;
            AddGroupCard(info, string.IsNullOrEmpty(subset[0].GroupTitle) ? gid : subset[0].GroupTitle, subset, scope, modelIndex);
        }
    }

    private void AddGroupCard(PanelInfo info, string title, List<ConfigParamDef> defs, string scope, int modelIndex)
    {
        if (defs.Count == 0) return;
        var card = new Border
        {
            Style = (Style)FindResource("Card"),
            Padding = new Thickness(16, 12, 16, 10),
            Margin = new Thickness(0, 0, 0, 12),
        };
        var stack = new StackPanel();

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        var gi = new GroupInfo { Card = card, Total = defs.Count };
        gi.Count = new TextBlock { Style = (Style)FindResource("Faint"), VerticalAlignment = VerticalAlignment.Center, Text = "" };
        DockPanel.SetDock(gi.Count, Dock.Right);
        var titleTb = new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("TextBrush") };
        head.Children.Add(gi.Count);
        head.Children.Add(titleTb);
        stack.Children.Add(head);
        stack.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("BorderBrush"), Margin = new Thickness(0, 7, 0, 2) });

        foreach (var def in defs)
        {
            var row = new ParamRowControl(def, scope, modelIndex, () => _doc, OnRowChanged);
            row.LoadFromDoc();
            gi.Rows.Add(row);
            info.Rows.Add(row);
            var regKey = (scope, modelIndex, def.Key);
            if (!_rowsByKey.TryGetValue(regKey, out var list))
            {
                list = new List<ParamRowControl>();
                _rowsByKey[regKey] = list;
            }
            list.Add(row);
            stack.Children.Add(row.Root);
        }

        card.Child = stack;
        info.Panel.Children.Add(card);
        info.Groups.Add(gi);
        UpdateGroupCount(gi);
    }

    private static void UpdateGroupCount(GroupInfo g)
    {
        int set = g.Rows.Count(r => r.IsSet);
        g.Count.Text = $"共 {g.Total} 项 · 已设置 {set} 项";
    }

    private void RefreshGroupCounts()
    {
        foreach (var p in _panels.Values)
            foreach (var g in p.Groups)
                UpdateGroupCount(g);
    }

    private void OnRowChanged(ParamRowControl source)
    {
        if (_doc == null) return;
        var key = (source.Scope, source.ModelIndex, source.Def.Key);
        if (_rowsByKey.TryGetValue(key, out var list))
        {
            foreach (var r in list)
                if (!ReferenceEquals(r, source)) r.LoadFromDoc();
        }
        RefreshGroupCounts();
        UpdateHeader();
        UpdateEngineStatus();
    }

    // ============================================================ 标签页 / 筛选

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (sender is RadioButton rb && rb.Tag is string tag) SetActiveTab(tag);
    }

    private void SetActiveTab(string tag)
    {
        _activeTab = tag;
        if (!_ready) return;
        bool raw = tag == "raw";
        RawPanel.Visibility = raw ? Visibility.Visible : Visibility.Collapsed;
        FormScroll.Visibility = raw ? Visibility.Collapsed : Visibility.Visible;
        SearchBox.IsEnabled = !raw;
        OnlySetCheck.IsEnabled = !raw;
        if (raw)
        {
            RawBox.Text = _doc?.ToJsonText() ?? "";
            UpdateModelPickerVisibility();
        }
        else
        {
            EnsureActivePanel();
            FormScroll.ScrollToTop();
        }
        UpdateHeader();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _query = SearchBox.Text ?? "";
        if (_activeTab != "raw") ApplyFilter();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _onlySet = OnlySetCheck.IsChecked == true;
        if (_activeTab != "raw") ApplyFilter();
    }

    private void ApplyFilter()
    {
        if (!_panels.TryGetValue(_activeTab, out var info)) return;
        var tokens = _query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int visibleTotal = 0;
        foreach (var g in info.Groups)
        {
            int vis = 0;
            foreach (var row in g.Rows)
            {
                bool ok = true;
                if (_onlySet && !row.IsSet) ok = false;
                if (ok && tokens.Length > 0)
                {
                    var d = row.Def;
                    string hay = $"{d.ZhLabel} {d.Key} {d.Summary} {d.DefaultValue} {d.TypeHint} {d.Options} {d.GroupTitle}".ToLowerInvariant();
                    foreach (var t in tokens)
                    {
                        if (!hay.Contains(t, StringComparison.Ordinal)) { ok = false; break; }
                    }
                }
                row.Root.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
                if (ok) vis++;
            }
            g.Card.Visibility = vis > 0 ? Visibility.Visible : Visibility.Collapsed;
            visibleTotal += vis;
        }
        if (info.EmptyHint != null)
            info.EmptyHint.Visibility = visibleTotal == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ============================================================ 原始 JSON

    private void RawRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        RawBox.Text = _doc.ToJsonText();
        ShowResult(true, null, "已用当前内存中的配置刷新文本（未保存的修改仍在内存中，尚未写入磁盘）。");
    }

    private void RawApply_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null) return;
        string? err = _doc.ApplyJsonText(RawBox.Text);
        if (err != null)
        {
            ShowResult(false, new[] { err }, "✗ JSON 解析失败，未应用");
            return;
        }
        if (_selectedModel >= _doc.ModelCount) _selectedModel = Math.Max(0, _doc.ModelCount - 1);
        ClearPanels();
        RebuildModelCombo();
        RefreshGroupCounts();
        UpdateHeader();
        ShowResult(true, null, "✓ 文本已应用到内存中的表单；请点击顶部「保存」写入磁盘。");
    }

    // ============================================================ 校验 / 保存 / 重启

    private async void Validate_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _busy) return;
        var doc = _doc;
        _busy = true;
        UpdateHeader();
        ShowResult(true, null, "正在校验配置…");
        try
        {
            var res = await ConfigDocument.ValidateTextAsync(AppPaths.ExePath, doc.FilePath, doc.Serialize(), AppPaths.RootDir);
            if (res.Ok)
                ShowResult(true, null, "✓ 校验通过（basalt config check）" + (doc.Dirty ? " · 修改尚未保存" : ""));
            else
                ShowResult(false, res.Errors.Select(x => x.Display), $"✗ 配置校验失败，共 {res.Errors.Count} 项问题" + (doc.Dirty ? "（尚未保存）" : ""));
        }
        finally
        {
            _busy = false;
            UpdateHeader();
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        await SaveAsync();
    }

    private async Task<bool> SaveAsync()
    {
        if (_doc == null || _busy) return false;
        var doc = _doc;
        // 没有实际改动时不重复备份/重写文件（例如直接点「保存并重启引擎」）
        if (_diffCount == 0 && _originalRoot != null && ConfigDocument.CountDifferences(_originalRoot, doc.Root) == 0)
            return true;
        _busy = true;
        UpdateHeader();
        ShowResult(true, null, "正在校验并保存…");
        try
        {
            var res = await ConfigDocument.ValidateTextAsync(AppPaths.ExePath, doc.FilePath, doc.Serialize(), AppPaths.RootDir);
            if (!res.Ok)
            {
                ShowResult(false, res.Errors.Select(x => x.Display), $"✗ 校验失败，未保存（共 {res.Errors.Count} 项问题）");
                return false;
            }
            doc.Save();
            _originalRoot = Snapshot(doc.Root);
            App.ReloadConfigs();
            RefreshFileCombo(_file);
            RebuildModelCombo();
            RefreshGroupCounts();
            string bak = string.IsNullOrEmpty(doc.LastBackupPath) ? "" : $" · 已备份为 {Path.GetFileName(doc.LastBackupPath)}";
            string tail = IsCurrentConfigRunning() ? " · 重启引擎后生效" : "";
            ShowResult(true, null, $"✓ 已保存到 {doc.FileName}{bak}{tail}");
            return true;
        }
        catch (Exception ex)
        {
            ShowResult(false, new[] { ex.Message }, "✗ 保存失败");
            return false;
        }
        finally
        {
            _busy = false;
            UpdateHeader();
            UpdateEngineStatus();
        }
    }

    private bool IsCurrentConfigRunning()
    {
        var srv = App.Server;
        return srv.State is EngineState.Ready or EngineState.Loading or EngineState.Starting
               && string.Equals(srv.CurrentConfig?.FileName ?? "", _file, StringComparison.OrdinalIgnoreCase);
    }

    private async void SaveRestart_Click(object sender, RoutedEventArgs e)
    {
        if (_doc == null || _busy) return;
        string file = _file;
        bool saved = await SaveAsync();
        if (!saved) return;

        if (!string.Equals(App.Settings.ConfigFile, file, StringComparison.OrdinalIgnoreCase))
        {
            App.Settings.ConfigFile = file;
            App.SettingsStore.Save();
        }
        App.ReloadConfigs();
        var cfg = App.Configs.FirstOrDefault(c => !c.IsModelOnly && c.FileName.Equals(file, StringComparison.OrdinalIgnoreCase));
        if (cfg == null)
        {
            ShowResult(false, new[] { "配置列表中找不到 " + file }, "✗ 无法重启引擎");
            return;
        }

        _busy = true;
        UpdateHeader();
        ShowResult(true, null, $"配置已保存，正在重启引擎（{file}）…");
        try
        {
            await App.Server.RestartAsync(cfg);
            UpdateEngineStatus();
            ShowResult(true, null, $"✓ 已保存并重启引擎：{file}。模型加载完成后左侧状态会变为「已加载 · 就绪」。");
        }
        catch (Exception ex)
        {
            ShowResult(false, new[] { ex.Message }, "✗ 重启引擎失败");
        }
        finally
        {
            _busy = false;
            UpdateHeader();
            UpdateEngineStatus();
        }
    }

    // ============================================================ 状态显示

    private void UpdateHeader()
    {
        var doc = _doc;
        if (doc != null)
        {
            _diffCount = _originalRoot == null ? 0 : ConfigDocument.CountDifferences(_originalRoot, doc.Root);
            if (_diffCount > 0)
            {
                DirtyText.Text = $"● 已修改 {_diffCount} 项（未保存）";
                DirtyText.Foreground = (Brush)FindResource("YellowBrush");
            }
            else
            {
                DirtyText.Text = doc.Dirty ? "✓ 与磁盘一致" : "✓ 与磁盘同步";
                DirtyText.Foreground = (Brush)FindResource("GreenBrush");
            }
            FileInfoText.Text = $"{doc.FilePath}  ·  {doc.ModelCount} 个模型条目  ·  保存前自动备份并由 basalt config check 校验";
        }
        else
        {
            _diffCount = 0;
            DirtyText.Text = "";
            FileInfoText.Text = "";
        }

        bool busy = _busy;
        FileCombo.IsEnabled = !busy && FileCombo.Items.Count > 0;
        ReloadBtn.IsEnabled = !busy;
        ValidateBtn.IsEnabled = !busy && doc != null;
        SaveBtn.IsEnabled = !busy && doc != null && _diffCount > 0;
        SaveRestartBtn.IsEnabled = !busy && doc != null;
        AddModelBtn.IsEnabled = !busy && doc != null;
        RemoveModelBtn.IsEnabled = !busy && doc != null && doc.ModelCount > 1;
    }

    private void UpdateEngineStatus()
    {
        var srv = App.Server;
        string state = srv.State switch
        {
            EngineState.Ready => "运行中 · 就绪",
            EngineState.Starting => "正在启动",
            EngineState.Loading => "正在加载模型",
            EngineState.Stopping => "正在停止",
            EngineState.Error => "启动失败",
            _ => "未运行",
        };
        string cfg = srv.CurrentConfig?.FileName ?? App.Settings.ConfigFile;
        string tail = _diffCount > 0 && string.Equals(cfg, _file, StringComparison.OrdinalIgnoreCase) ? "  ·  有未保存修改" : "";
        EngineStatusText.Text = $"引擎：{state}  ·  当前配置 {cfg}  ·  端口 {App.Api.Port}{tail}";
    }

    private void HideResult() => ResultPanel.Visibility = Visibility.Collapsed;

    private void ShowResult(bool ok, IEnumerable<string>? lines, string title)
    {
        ResultPanel.Visibility = Visibility.Visible;
        if (ok)
        {
            ResultPanel.Background = (Brush)FindResource("GreenSoftBrush");
            ResultPanel.BorderBrush = (Brush)FindResource("GreenBorderBrush");
            ResultTitle.Foreground = (Brush)FindResource("GreenBrush");
        }
        else
        {
            ResultPanel.Background = (Brush)FindResource("DangerBgBrush");
            ResultPanel.BorderBrush = (Brush)FindResource("DangerBorderBrush");
            ResultTitle.Foreground = (Brush)FindResource("DangerFgBrush");
        }
        ResultTitle.Text = title;
        var list = lines?.Where(l => !string.IsNullOrWhiteSpace(l)).ToList() ?? new List<string>();
        ResultList.ItemsSource = list;
        ResultList.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
