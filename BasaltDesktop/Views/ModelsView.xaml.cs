using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using BasaltDesktop.Controls;
using BasaltDesktop.Models;
using BasaltDesktop.Services;

namespace BasaltDesktop.Views;

public sealed class ModelItem
{
    public CatalogModel Model { get; init; } = null!;
    public string Name { get; init; } = "";
    public string Sub { get; set; } = "";
    public string BadgeText { get; set; } = "";
    public Visibility BadgeVis { get; set; } = Visibility.Collapsed;
    public Brush BadgeFg { get; set; } = Brushes.Gray;
    public Brush BadgeBg { get; set; } = Brushes.Transparent;
    public override string ToString() => Name;
}

public partial class ModelsView : UserControl
{
    private sealed class PackRow
    {
        public PackEntry Entry = null!;
        public Border Root = null!;
        public TextBlock SubText = null!;
        public StackPanel ProgPanel = null!;
        public ProgressBar Bar = null!;
        public TextBlock ProgText = null!;
        public TextBlock ErrText = null!;
        public StackPanel Actions = null!;
        public Border MiniBadge = null!;
        public TextBlock MiniBadgeText = null!;
        public Border AdvicePanel = null!;
        public StackPanel AdviceBody = null!;
        public DownloadTask? Task;
        public long? RemoteSize;
        public bool Installed;
        public string? LocalPath;
        public string SubSig = "";
        public string ActSig = "";
        public string MiniBadgeSig = "";
    }

    private sealed class TaskRowUi
    {
        public DownloadTask Task = null!;
        public Border Root = null!;
        public ProgressBar Bar = null!;
        public TextBlock Info = null!;
        public TextBlock StateText = null!;
    }

    private ModelDownloader _downloader = null!;
    private bool _inited;
    private volatile bool _dirty;
    private bool _suppressSel;

    private List<CatalogModel> _all = new();
    private bool _fromOnlineCache;
    private string _listMode = "all";
    private static bool IsRankedMode(string m) => m is "latest" or "downloads" or "likes";
    private readonly Dictionary<string, List<RecentModelRecord>> _modeItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _modeFetchedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadingModes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _modeCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _modeRunIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _modeErrors = new(StringComparer.OrdinalIgnoreCase);
    private List<HfPoolRecord> _hfPool = new();
    private readonly Dictionary<string, List<RecentModelRecord>> _familyResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _familyLoading = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _familyStatus = new(StringComparer.OrdinalIgnoreCase);
    private string _selectedFamily = "";
    private string _familySig = "";
    private bool _suppressFamily;
    private bool _catalogLoading;
    private List<RecentModelRecord> _recentModels = new();
    private DateTimeOffset _recentFetchedAt = DateTimeOffset.MinValue;
    private string _recentError = "";
    private CatalogModel? _selected;
    private int _reqId;

    private Dictionary<string, string> _localFiles = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _configInUse = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sizesPending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本机 models 目录里实际存在的 .basalt 文件（含目录未收录的社区模型）。</summary>
    private sealed class LocalModelInfo
    {
        public string File = "";
        public string Folder = "";
        public string FullPath = "";
        public long Size;
        public string ConfigAlias = "";
        public string ConfigFile = "";
        public bool Active;
        public CatalogModel? Base;
        public ModelIntro? Intro;
    }
    private List<LocalModelInfo> _localModels = new();
    private bool _localAdviceMode;

    private readonly List<PackRow> _packRows = new();
    private readonly List<TaskRowUi> _taskRows = new();
    private string _taskSig = "";

    // 本机适配评估（科学建议）
    private MachineProfile? _machine;
    private ModelAdvice? _modelAdvice;
    private Dictionary<string, PackAdvice> _adviceMap = new(StringComparer.OrdinalIgnoreCase);
    private PackRow? _selectedPack;
    private ModelIntro? _intro;
    private IReadOnlyList<PackEntry> _packs = Array.Empty<PackEntry>();
    private string _advSig = "";

    // 对比当前运行模型
    private CurrentModelBaseline? _baseline;
    private string _baselineKey = "";
    private string _compareSig = "";

    // 文档状态（当前选中的模型）
    private bool _cardLoaded, _guideLoaded;
    private string? _cardText, _cardErr, _guideText, _guideErr;
    private FrameworkElement? _cardEl, _guideEl;
    private CancellationTokenSource? _zhCts;
    private string _zhRepoKey = "";
    private string? _zhReadme;
    private int _zhRunId;

    private DateTime _lastDirInfo = DateTime.MinValue;
    private string _updatesSig = "";
    private string _updateCardSig = "";
    private readonly List<(ProgressBar Bar, TextBlock Txt, string LocalPath)> _updateProgRefs = new();

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(320) };

    public ModelsView()
    {
        InitializeComponent();
        SearchBox.GotKeyboardFocus += (_, _) => SearchHint.Visibility = Visibility.Collapsed;
        SearchBox.LostKeyboardFocus += (_, _) => UpdateSearchHint();
        TextCompositionManager.AddPreviewTextInputStartHandler(SearchBox, (_, _) => SearchHint.Visibility = Visibility.Collapsed);
        _timer.Tick += (_, _) =>
        {
            string bKey = BuildBaselineKey();
            if (bKey != _baselineKey)
            {
                _baseline = null; _baselineKey = bKey; _compareSig = "";
                if (_machine != null && _selected != null && IsVisible) RecomputeAdvisor(true);
                else RenderComparison();
            }
            if (!_dirty) return;
            _dirty = false;
            if (IsVisible) RefreshDynamic();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _inited)
            {
                _dirty = false;
                ScanLocalFiles();
                RefreshListBadges();
                RefreshDynamic(true);
            }
        };
    }

    // ============================================================ 初始化

    public void OnShown()
    {
        if (!_inited) { Init(); return; }
        ScanLocalFiles();
        RefreshListBadges();
        RefreshDynamic(true);
    }

    private void Init()
    {
        _inited = true;
        _downloader = App.Downloader;
        RecentModelService.AttachDownloader(_downloader);
        _downloader.Changed += () => _dirty = true;
        _downloader.TaskCompleted += _ => Dispatcher.BeginInvoke(new Action(() =>
        {
            ScanLocalFiles();
            RefreshListBadges();
            _dirty = true;
            if (IsVisible) RefreshDynamic(true);
        }));
        ScanLocalFiles();
        var (models, fromCache) = ModelCatalog.Load();
        _all = models;
        _fromOnlineCache = fromCache;
        ModelUpdateService.Changed += OnModelUpdatesChanged;
        _updatesSig = UpdateSetSig();
        UpdateModelUpdateBanner();
        foreach (var rk in new[] { "latest", "downloads", "likes" })
        {
            var (cachedRanked, rankedAt) = RecentModelService.LoadCache(rk);
            if (cachedRanked.Count > 0)
            {
                _modeItems[rk] = cachedRanked;
                _modeFetchedAt[rk] = rankedAt;
                RecentModelService.Register(cachedRanked, _all);
            }
        }
        if (_modeItems.TryGetValue("latest", out var latestCached))
        {
            _recentModels = latestCached;
            _recentFetchedAt = _modeFetchedAt.GetValueOrDefault("latest", DateTimeOffset.MinValue);
        }
        try { _hfPool = RecentModelService.LoadPoolCache(); } catch { _hfPool = new(); }
        UpdateCatalogTooltip();
        UpdateRefreshBtn();
        _timer.Start();
        RefreshDirInfo();
        RefreshListBadges(selectFirst: true);
        _ = RefreshFamilyPoolAsync(manual: false);
        _ = PrefetchSizesAsync();
    }

    /// <summary>启动时就把所有尚未缓存大小的模型仓库大小拉一遍，保证切到任何模型都能立刻给出本机适配评估。</summary>
    private async Task PrefetchSizesAsync()
    {
        try
        {
            var repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in _all)
                foreach (var p in ModelCatalog.GetPacks(m))
                    if (_downloader.KnownSize(p.Repo, p.File) == null) repos.Add(p.Repo);
            foreach (var repo in repos)
            {
                try { await _downloader.EnsureRepoSizesAsync(repo).ConfigureAwait(true); } catch { }
                _dirty = true;
            }
        }
        catch { /* ignore */ }
    }

    private void UpdateCatalogTooltip()
    {
        RefreshCatalogBtn.ToolTip = _fromOnlineCache
            ? "当前使用在线刷新过的模型目录缓存（data\\models-online.json）。点击重新从官方仓库拉取。"
            : "当前使用引擎自带的本地目录（basalt\\docs\\models\\models.json）。点击从官方仓库在线刷新。";
        if (_listMode == "all") CatalogTitle.Text = $"全部模型（{_all.Count + LocalOnlyModels().Count}）";
    }

    private void ScanLocalFiles()
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var infos = new Dictionary<string, LocalModelInfo>(StringComparer.OrdinalIgnoreCase);
        string root = Path.GetFullPath(AppPaths.ModelsDir).TrimEnd('\\') + "\\";
        try
        {
            if (Directory.Exists(AppPaths.ModelsDir))
                foreach (var p in Directory.EnumerateFiles(AppPaths.ModelsDir, "*.basalt", SearchOption.AllDirectories))
                {
                    // 带 .download.json 边车的是未下载完的文件，不算“已下载”
                    if (File.Exists(p + ".download.json")) continue;
                    var fn = Path.GetFileName(p);
                    files[fn] = p;
                    long len = 0;
                    try { len = new FileInfo(p).Length; } catch { }
                    var full = Path.GetFullPath(p);
                    var rel = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full[root.Length..] : full;
                    var folder = rel.Contains('\\') ? rel[..rel.LastIndexOf('\\')] : "";
                    infos[fn] = new LocalModelInfo { File = fn, Folder = folder, FullPath = full, Size = len };
                }
        }
        catch { /* ignore */ }
        _localFiles = files;

        // 配置引用：哪些配置文件在用哪个模型（按文件名）
        var inUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in App.Configs)
        {
            if (string.IsNullOrEmpty(c.ModelFile)) continue;
            var fname = c.ModelFile + ".basalt";
            inUse.Add(fname);
            if (infos.TryGetValue(fname, out var li))
            {
                if (li.ConfigAlias.Length == 0) { li.ConfigAlias = c.Alias; li.ConfigFile = c.FileName; }
                if (c.FileName.Equals(App.Settings.ConfigFile, StringComparison.OrdinalIgnoreCase)) li.Active = true;
            }
        }
        _configInUse = inUse;
        _localModels = infos.Values.OrderBy(x => x.File, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---------------------------------------------------------------- 本机已安装（含目录未收录）

    private static HashSet<string> CatalogPackFiles(List<CatalogModel> all)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in all)
            foreach (var p in ModelCatalog.GetPacks(m))
                set.Add(p.File);
        return set;
    }

    /// <summary>据文件名里的模型代号（如 Qwen4-35B-A3B）匹配目录里的同系列基础模型，用来推断类型 / 参数量 / 上下文。</summary>
    private static CatalogModel? MatchBase(List<CatalogModel> all, string file)
    {
        string norm = Regex.Replace(file, "[-_. ]", "").ToLowerInvariant();
        CatalogModel? best = null; int bestLen = 0;
        foreach (var m in all)
        {
            string idn = Regex.Replace(m.Id, "[-_. ]", "").ToLowerInvariant();
            if (idn.Length >= 4 && norm.Contains(idn, StringComparison.Ordinal) && idn.Length > bestLen) { best = m; bestLen = idn.Length; }
        }
        return best;
    }

    private static string PrettyLocalName(string file)
    {
        var stem = Path.GetFileNameWithoutExtension(file);
        return stem.Replace('-', ' ').Replace('_', ' ').Trim();
    }

    private CatalogModel MakeLocalCatalogModel(LocalModelInfo l)
    {
        var b = l.Base;
        return new CatalogModel
        {
            Id = "local:" + l.File,
            Name = PrettyLocalName(l.File),
            Type = b?.Type ?? "",
            MaxContext = b?.MaxContext ?? 0,
            Input = b != null ? new List<string>(b.Input) : new List<string> { "text" },
            MaxGpus = b?.MaxGpus ?? 1,
            ExpertsInRam = b?.ExpertsInRam ?? false,
            Pack = null,
            Packs = new List<string>(),
            Guide = null,
            Recommend = b?.Recommend,
        };
    }

    private ModelItem BuildLocalItem(LocalModelInfo l, CatalogModel cm)
    {
        string badge; Brush fg = ChipFg, bg = ChipBg;
        if (l.Active) { badge = "★ 当前配置在用"; fg = Brush("#FFC48A"); bg = Brush("#2A1C10"); }
        else if (l.ConfigAlias.Length > 0) { badge = $"✓ 已安装 · 配置 {l.ConfigAlias} 引用"; fg = Brush("#3FB950"); bg = Brush("#12261A"); }
        else { badge = "✓ 本机已安装"; fg = Brush("#3FB950"); bg = Brush("#12261A"); }
        string typeTxt = l.Base == null ? "社区/未收录权重" : (l.Base.Type.ToLowerInvariant() == "dense" ? "稠密" : "MoE") + " · 同系参考已匹配";
        string sub = $"本机已安装 · {FmtSize(l.Size)} · {typeTxt}";
        var upd = ModelUpdateService.GetUpdateForFile(l.File);
        if (upd != null)
        {
            badge = "↑ 有更新版本";
            fg = Brush("#1A1004"); bg = Brush("#F5A623");
            sub += $" · 远程 {upd.RemoteTimeText} 已重新发布";
        }
        return new ModelItem
        {
            Model = cm,
            Name = cm.Name,
            Sub = sub,
            BadgeText = badge,
            BadgeVis = Visibility.Visible,
            BadgeFg = fg,
            BadgeBg = bg,
        };
    }

    private List<LocalModelInfo> LocalOnlyModels()
    {
        // 只看“官方目录包”是否覆盖：被列为社区包 / 补充包（如 Qwen4 的 Unbound、Swift Heretic）的文件仍作为本机模型置顶，
        // 这样既能从基础模型页的完整文件列表里看到它，也不会从模型列表里消失。
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _all)
            foreach (var f in m.Packs)
                set.Add(f);
        foreach (var l in _localModels)
        {
            l.Base = MatchBase(_all, l.File);
            l.Intro = l.Base != null ? ModelCatalog.GetIntro(l.Base.Id) : null;
        }
        return _localModels.Where(l => !set.Contains(l.File)).ToList();
    }

    private string? FindLocalFile(string file)
    {
        if (_localFiles.TryGetValue(file, out var p)) return p;
        var fn = Path.GetFileName(file.Replace('/', '\\'));
        return _localFiles.TryGetValue(fn, out var p2) ? p2 : null;
    }

    // ============================================================ 格式化

    private static Brush Brush(string hex) => ThemeManager.BrushFromLegacy(hex);

    private static Brush ChipBg => (Brush)Application.Current.Resources["Panel2Brush"];
    private static Brush ChipFg => (Brush)Application.Current.Resources["TextDimBrush"];
    private static Brush ChipAccentBg => (Brush)Application.Current.Resources["AccentSoftBrush"];
    private static Brush ChipAccentFg => (Brush)Application.Current.Resources["AccentBrush"];

    private static string FmtSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        const double g = 1024.0 * 1024 * 1024, m = 1024.0 * 1024, k = 1024.0;
        if (bytes >= g) return $"{bytes / g:F2} GiB";
        if (bytes >= m) return $"{bytes / m:F1} MiB";
        if (bytes >= k) return $"{bytes / k:F0} KiB";
        return $"{bytes} B";
    }

    private static string FmtSpeed(double bps)
    {
        if (bps <= 0) return "0 KB/s";
        if (bps >= 1024 * 1024) return $"{bps / (1024 * 1024):F1} MB/s";
        return $"{bps / 1024:F0} KB/s";
    }

    private static string FmtEta(long sec)
    {
        if (sec < 0) return "";
        if (sec < 60) return $"{sec} 秒";
        if (sec < 3600) return $"{sec / 60} 分 {sec % 60} 秒";
        return $"{sec / 3600} 小时 {(sec % 3600) / 60} 分";
    }

    private static string FormatCtx(int c)
    {
        if (c >= 1048576 && c % 1048576 == 0) return $"{c / 1048576}M";
        if (c >= 1024 && c % 1024 == 0) return $"{c / 1024}K";
        return c.ToString("N0");
    }

    // ============================================================ 左侧列表

    private static List<RecentModelRecord> FilterRecent48h(List<RecentModelRecord> list)
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(RecentModelService.Window);
        return list.Where(r => r.UpdatedAt >= cutoff).OrderByDescending(r => r.UpdatedAt).ToList();
    }

    private void ModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_inited || ModeComboBox.SelectedItem is not ComboBoxItem cbi) return;
        string mode = (cbi.Tag as string) ?? "all";
        if (string.IsNullOrEmpty(mode)) mode = "all";
        _listMode = mode;
        RecentScopeText.Visibility = mode == "all" ? Visibility.Collapsed : Visibility.Visible;
        if (mode == "installed") ScanLocalFiles();
        UpdateRefreshBtn();
        UpdateScopeTextForMode(mode);
        RefreshListBadges(selectFirst: true);
        if (IsRankedMode(mode) && !_loadingModes.Contains(mode) &&
            (!_modeItems.TryGetValue(mode, out var cached) || cached.Count == 0 ||
             !_modeFetchedAt.TryGetValue(mode, out var fa) || fa == DateTimeOffset.MinValue ||
             (DateTimeOffset.UtcNow - fa).TotalMinutes > 20))
            _ = RefreshRankedAsync(mode, false);
    }

    private void FamilyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFamily || !_inited) return;
        if (FamilyComboBox.SelectedItem is ComboBoxItem cbi)
        {
            string tag = cbi.Tag as string ?? "";
            if (!string.Equals(tag, _selectedFamily, StringComparison.Ordinal))
            {
                _selectedFamily = tag;
                // 在“全部”模式下选具体家族时切到“按下载量”，避免只显示官方目录里那两三个模型而漏掉 HF 上该家族的大量模型
                if (_selectedFamily.Length > 0 && _listMode == "all")
                {
                    foreach (var item in ModeComboBox.Items)
                    {
                        if (item is ComboBoxItem mcbi && (mcbi.Tag as string) == "downloads")
                        {
                            ModeComboBox.SelectedItem = mcbi;
                            break;
                        }
                    }
                }
                RefreshListBadges(selectFirst: true);
                if (_selectedFamily.Length > 0) _ = RefreshFamilyModelsAsync(_selectedFamily, restart: false);
            }
        }
    }

    private async Task RefreshFamilyPoolAsync(bool manual)
    {
        if (_poolBusy) return;
        _poolBusy = true;
        try
        {
            var progress = new Progress<string>(msg =>
            {
                if (_selectedFamily.Length == 0 && _listMode != "all" && _listMode != "installed")
                    RecentScopeText.Text = msg;
            });
            var (items, err) = await RecentModelService.FetchFamilyPoolAsync(_downloader, progress, _familyPoolCts.Token).ConfigureAwait(true);
            if (items.Count > 0) _hfPool = items;
            RefreshListBadges();
        }
        catch { }
        finally { _poolBusy = false; }
    }
    private bool _poolBusy;
    private readonly CancellationTokenSource _familyPoolCts = new();

    private async Task RefreshFamilyModelsAsync(string familyKey, bool restart)
    {
        if (string.IsNullOrEmpty(familyKey)) return;
        if (_familyLoading.Contains(familyKey) && !restart) return;
        var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromSeconds(90));
        _familyLoading.Add(familyKey);
        _familyStatus[familyKey] = "";
        UpdateFamilyScopeStatus(familyKey);
        if (_selectedFamily == familyKey) RefreshListBadges();
        try
        {
            var result = await RecentModelService.FetchFamilyModelsAsync(_downloader, _all, familyKey, _hfPool, cts.Token).ConfigureAwait(true);
            _familyResults[familyKey] = result.Items;
            if (result.Error != null && result.Items.Count == 0) _familyStatus[familyKey] = result.Error;
            else _familyStatus[familyKey] = "";
            if (_selectedFamily == familyKey)
            {
                RefreshListBadges(selectFirst: true);
                UpdateFamilyScopeStatus(familyKey);
            }
        }
        catch (OperationCanceledException)
        {
            if (_selectedFamily == familyKey) UpdateFamilyScopeStatus(familyKey, timedOut: true);
        }
        catch (Exception ex)
        {
            _familyStatus[familyKey] = ex.Message;
            if (_selectedFamily == familyKey) UpdateFamilyScopeStatus(familyKey);
        }
        finally
        {
            _familyLoading.Remove(familyKey);
            if (_selectedFamily == familyKey) RefreshListBadges();
        }
    }

    private void UpdateFamilyScopeStatus(string fam, bool timedOut = false)
    {
        if (RecentScopeText == null || _selectedFamily != fam) return;
        if (_familyLoading.Contains(fam))
            RecentScopeText.Text = $"模型家族「{fam}」：正在从 Hugging Face 汇总该家族全部 Basalt 模型并核验 .basalt 权重文件…";
        else if (timedOut)
            RecentScopeText.Text = $"模型家族「{fam}」：在线核验超时，当前显示已确认的结果。可切一下家族或点右上角刷新重试。";
    }

    private void SyncFamilyCombo()
    {
        if (FamilyComboBox == null) return;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // 以 HF 实时仓库池为主统计每个家族的真实仓库数
        foreach (var r in _hfPool)
        {
            string k = RecentModelService.FamilyKeyOf(r.Repo, r.Tags);
            counts[k] = counts.GetValueOrDefault(k) + 1;
        }
        // 官方目录中即使没进 HF 池的模型，也保证其家族出现在列表里（计数至少 +1）
        foreach (var m in _all)
        {
            string k = RecentModelService.FamilyKeyOf(m.Id, null);
            if (!counts.ContainsKey(k)) counts[k] = 1;
        }

        var ordered = counts.Keys
            .GroupBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(k => k == "其他") // “其他”固定垫底
            .ThenByDescending(k => counts[k])
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();

        string sig = string.Join("|", ordered.Select(k => k + ":" + counts[k])) + "#" + _selectedFamily;
        if (sig != _familySig && !FamilyComboBox.IsDropDownOpen)
        {
            _suppressFamily = true;
            try
            {
                string prev = _selectedFamily;
                FamilyComboBox.Items.Clear();
                FamilyComboBox.Items.Add(new ComboBoxItem { Content = $"全部家族（{(_hfPool.Count > 0 ? _hfPool.Count : _all.Count)} 个 HF 仓库）", Tag = "" });
                foreach (var k in ordered)
                    FamilyComboBox.Items.Add(new ComboBoxItem { Content = $"{k}（{counts[k]}）", Tag = k });

                _selectedFamily = prev.Length == 0 || ordered.Contains(prev) ? prev : "";
                for (int i = 0; i < FamilyComboBox.Items.Count; i++)
                {
                    if (FamilyComboBox.Items[i] is ComboBoxItem it && string.Equals(it.Tag as string ?? "", _selectedFamily, StringComparison.Ordinal))
                    {
                        FamilyComboBox.SelectedIndex = i;
                        break;
                    }
                }
                if (FamilyComboBox.SelectedIndex < 0) FamilyComboBox.SelectedIndex = 0;
                _familySig = sig;
            }
            finally { _suppressFamily = false; }
        }

        if (_selectedFamily.Length > 0 && !ordered.Contains(_selectedFamily))
        {
            _suppressFamily = true;
            try { _selectedFamily = ""; FamilyComboBox.SelectedIndex = 0; } finally { _suppressFamily = false; }
        }
    }

    private static string ModeLabel(string mode) => mode switch
    {
        "installed" => "已安装",
        "downloads" => "按下载量",
        "likes" => "按星标",
        "latest" => "按最新",
        _ => "全部",
    };

    private static string FmtMetric(long n) => n >= 10000 ? $"{n / 10000.0:F1}万" : n.ToString("N0");

    private void UpdateScopeTextForMode(string mode)
    {
        if (mode == "all")
        {
            RecentScopeText.Visibility = Visibility.Collapsed;
            return;
        }
        RecentScopeText.Visibility = Visibility.Visible;
        if (mode == "installed")
        {
            RecentScopeText.Text = $"本机 models 目录下已下载完成的 .basalt 权重（不含下载中临时文件），共 {_localModels.Count} 个，当前配置在用优先置顶";
            return;
        }
        if (_loadingModes.Contains(mode)) return; // 由刷新进度回调更新
        _modeItems.TryGetValue(mode, out var list);
        var at = _modeFetchedAt.GetValueOrDefault(mode, DateTimeOffset.MinValue);
        int count = list?.Count ?? 0;
        string basis = mode switch
        {
            "downloads" => "按仓库累计下载量从高到低",
            "likes" => "按 Hugging Face 星标（Likes）从高到低",
            _ => "按仓库最近更新时间从新到旧（不限 48 小时，含经典模型）",
        };
        string timeTxt = at == DateTimeOffset.MinValue ? "尚未在线拉取" : at.ToLocalTime().ToString("MM-dd HH:mm") + " 更新";
        RecentScopeText.Text = $"{basis} · 已核验 .basalt 文件的真实仓库 {count} 个（{timeTxt}，右上角按钮在线刷新）";
    }

    private void UpdateRefreshBtn()
    {
        if (RefreshCatalogBtn == null) return;
        RefreshCatalogBtn.IsEnabled = true;
        bool busyHere = _listMode == "installed" ? false : (_listMode == "all" ? _catalogLoading : _loadingModes.Contains(_listMode));
        RefreshCatalogBtn.Content = busyHere ? "⟳ 正在刷新…" : _listMode switch
        {
            "installed" => "⟳ 刷新已安装",
            "downloads" or "likes" => "⟳ 刷新榜单",
            "latest" => "⟳ 刷新最新",
            _ => "⟳ 刷新目录",
        };
        RefreshCatalogBtn.ToolTip = _listMode switch
        {
            "installed" => "重新扫描本机 models 目录下已下载完成的 .basalt 文件（不访问网络）",
            "all" => "立即从官方仓库在线刷新模型目录（显示实时进度）",
            _ => "立即从 Hugging Face 按「" + ModeLabel(_listMode) + "」在线拉取并核验 .basalt 权重（最长 75 秒）",
        };
    }

    public void TriggerManualRefresh()
    {
        if (!_inited) Init();
        _ = RefreshFamilyPoolAsync(manual: true);
        if (_selectedFamily.Length > 0) _ = RefreshFamilyModelsAsync(_selectedFamily, restart: true);
        if (IsRankedMode(_listMode)) _ = RefreshRankedAsync(_listMode, true, restart: true);
        else if (_listMode == "installed")
        {
            ScanLocalFiles();
            UpdateScopeTextForMode("installed");
            RefreshListBadges(selectFirst: true);
            _ = ModelUpdateService.CheckAsync(true);
        }
        else _ = RefreshCatalogOnlineSafeAsync(restart: true);
    }

    private async void RefreshRecent_Click()
    {
        await RefreshRankedAsync("latest", true, restart: true);
    }

    private async Task RefreshRankedAsync(string mode, bool force, bool restart = false)
    {
        if (!IsRankedMode(mode)) return;
        bool busy = _loadingModes.Contains(mode);
        if (busy && !restart) return;

        if (_modeCts.TryGetValue(mode, out var oldCts))
        {
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
        }
        var cts = new CancellationTokenSource();
        _modeCts[mode] = cts;
        int runId = _modeRunIds.GetValueOrDefault(mode) + 1;
        _modeRunIds[mode] = runId;

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        overallCts.CancelAfter(TimeSpan.FromSeconds(90));

        _loadingModes.Add(mode);
        _modeErrors[mode] = "";
        UpdateRefreshBtn();
        if (_listMode == mode)
        {
            RecentScopeText.Visibility = Visibility.Visible;
            RecentScopeText.Text = $"正在连接 Hugging Face，按「{ModeLabel(mode)}」查询候选仓库…";
            RefreshListBadges(selectFirst: _selected == null);
        }

        var progress = new Progress<string>(msg =>
        {
            if (_modeRunIds.GetValueOrDefault(mode) == runId && _listMode == mode) RecentScopeText.Text = msg;
        });

        try
        {
            var result = await RecentModelService.FetchRankedAsync(_downloader, _all, mode, progress, overallCts.Token).ConfigureAwait(true);
            if (_modeRunIds.GetValueOrDefault(mode) != runId) return;
            if (result.Items.Count > 0)
            {
                _modeItems[mode] = result.Items;
                _modeFetchedAt[mode] = result.FetchedAt;
                RecentModelService.Register(result.Items, _all);
            }
            string errMsg = result.Error ?? "";
            _modeErrors[mode] = errMsg;

            if (_listMode == mode)
            {
                if (string.IsNullOrEmpty(errMsg))
                {
                    string basis = mode switch
                    {
                        "downloads" => "按下载量降序",
                        "likes" => "按星标（Likes）降序",
                        _ => "按最近更新降序（不限 48 小时）",
                    };
                    var listNow = _modeItems.TryGetValue(mode, out var l0) ? l0 : new List<RecentModelRecord>();
                    long topDl = listNow.Count > 0 ? listNow.Max(x => x.Downloads) : 0;
                    long topLk = listNow.Count > 0 ? listNow.Max(x => x.Likes) : 0;
                    RecentScopeText.Text = $"{basis} · 共 {listNow.Count} 个已核验 .basalt 仓库（最高下载 {FmtMetric(topDl)} · 最高星标 {topLk}）· 更新于 {DateTime.Now:HH:mm:ss}";
                }
                else
                {
                    int cnt = _modeItems.TryGetValue(mode, out var lc) ? lc.Count : 0;
                    RecentScopeText.Text = $"在线刷新提示：{errMsg} · 当前显示 {cnt} 个模型。点右上角「⟳ 刷新榜单」可重试。";
                }
                RefreshListBadges(selectFirst: true);
            }
        }
        catch (OperationCanceledException)
        {
            if (_modeRunIds.GetValueOrDefault(mode) != runId) return;
            if (_listMode == mode)
            {
                int cnt = _modeItems.TryGetValue(mode, out var c) ? c.Count : 0;
                RecentScopeText.Text = $"本次在线刷新超时（90 秒），已停止等待并保留当前 {cnt} 个结果。点右上角刷新按钮可重试。";
                RefreshListBadges();
            }
        }
        catch (Exception ex)
        {
            if (_modeRunIds.GetValueOrDefault(mode) != runId) return;
            _modeErrors[mode] = ex.Message;
            if (_listMode == mode)
            {
                RecentScopeText.Text = "在线刷新失败：" + ex.Message + "（点右上角刷新按钮可重试）";
                RefreshListBadges();
            }
        }
        finally
        {
            if (_modeRunIds.GetValueOrDefault(mode) == runId)
            {
                _loadingModes.Remove(mode);
                UpdateRefreshBtn();
                if (_listMode == mode) RefreshListBadges();
            }
        }
    }

    private ModelItem BuildRecentItem(RecentModelRecord r, string mode)
    {
        var cm = RecentModelService.BuildCatalogModel(r, _all);
        var intro = ModelCatalog.GetIntro(cm.Id);
        var item = BuildItem(cm, intro);
        string age = RecentModelService.AgeText(r.UpdatedAt);
        string ageSeg = r.UpdatedAt > DateTimeOffset.MinValue ? $" · {age}" : "";
        item.Sub = mode switch
        {
            "downloads" => $"↓ 下载 {FmtMetric(r.Downloads)} · ★ 星标 {r.Likes}{ageSeg} · {r.Files.Count} 个权重包",
            "likes" => $"★ 星标 {r.Likes} · ↓ 下载 {FmtMetric(r.Downloads)}{ageSeg} · {r.Files.Count} 个权重包",
            _ => $"{age} · ↓ 下载 {FmtMetric(r.Downloads)} · ★ 星标 {r.Likes} · {r.Files.Count} 个权重包",
        };
        if (item.BadgeVis != Visibility.Visible)
        {
            if (mode == "latest" && r.UpdatedAt >= DateTimeOffset.UtcNow.Subtract(RecentModelService.Window))
            {
                item.BadgeText = r.CreatedAt >= DateTimeOffset.UtcNow.Subtract(RecentModelService.Window) ? "✦ 2天内新建" : "↻ 2天内有更新";
                item.BadgeFg = Brush("#58A6FF");
                item.BadgeBg = Brush("#13202E");
                item.BadgeVis = Visibility.Visible;
            }
        }
        return item;
    }
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchHint();
        if (!_inited) return;
        RefreshListBadges(selectFirst: true);
    }

    private void UpdateSearchHint()
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) && !SearchBox.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool Matches(CatalogModel m, ModelIntro? intro, string q)
    {
        bool Has(string? s) => !string.IsNullOrEmpty(s) && s.Contains(q, StringComparison.OrdinalIgnoreCase);
        return Has(m.Name) || Has(m.Id) || Has(m.Repo) || Has(intro?.Tagline) || Has(intro?.Summary);
    }

    private ModelItem BuildItem(CatalogModel m, ModelIntro? intro)
    {
        var packs = ModelCatalog.GetPacks(m);
        var inUsePack = packs.FirstOrDefault(p => _configInUse.Contains(p.File));
        bool inUse = inUsePack != null;
        bool downloaded = packs.Any(p => FindLocalFile(p.File) != null);
        bool downloading = packs.Any(p =>
        {
            var t = _downloader.FindTask(Path.Combine(AppPaths.ModelsDir, ModelDownloader.RepoFolder(p.Repo), p.File));
            return t != null && t.State is DlState.Running or DlState.Paused or DlState.Queued;
        });
        var updPack = packs.FirstOrDefault(p => ModelUpdateService.HasUpdate(Path.GetFileName(p.File)));
        string badge = "";
        Brush fg = ChipFg, bg = ChipBg;
        if (updPack != null)
        {
            badge = "↑ 有更新版本";
            fg = Brush("#1A1004"); bg = Brush("#F5A623");
        }
        else if (inUse)
        {
            if (inUsePack!.Official) { badge = "★ 当前配置在用"; }
            else
            {
                var li = _localModels.FirstOrDefault(x => x.File.Equals(inUsePack.File, StringComparison.OrdinalIgnoreCase));
                string al = li != null && li.ConfigAlias.Length > 0 ? li.ConfigAlias : "社区版";
                badge = li != null && li.Active ? $"★ 当前配置在用 · {al}" : $"★ 配置 {al} 引用";
            }
            fg = Brush("#FFC48A"); bg = Brush("#2A1C10");
        }
        else if (downloaded) { badge = "✓ 已下载"; fg = Brush("#3FB950"); bg = Brush("#12261A"); }
        else if (downloading) { badge = "↓ 下载中"; fg = Brush("#58A6FF"); bg = Brush("#13202E"); }
        else if (m.IsDeprecated) { badge = "已弃用 · 建议改用 " + m.Successor; fg = Brush("#D29922"); bg = Brush("#2A2110"); }

        // 列表宽度有限：用紧凑写法，中文用短标签，模态用 “文本/图像/视频”，避免单个字换行
        var typeShort = m.Type.ToLowerInvariant() == "dense" ? "稠密" : ModelCatalog.TypeLabel(m.Type);
        var sub = $"{typeShort} · {FormatCtx(m.MaxContext)} 上下文 · {ModelCatalog.Modality(m.Input).Replace(" / ", "/")}";
        if (!string.IsNullOrEmpty(m.Repo) && ModelCatalog.RepoCreated.TryGetValue(m.Repo, out var cDate))
            sub += " · 发布 " + cDate;
        if (m.IsDeprecated && !badge.StartsWith("已弃用")) sub = "已弃用 · " + sub;
        if (updPack != null) sub += " · 已下载权重有新版可更新";
        return new ModelItem
        {
            Model = m,
            Name = string.IsNullOrEmpty(m.Name) ? m.Id : m.Name,
            Sub = sub,
            BadgeText = badge,
            BadgeVis = badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
            BadgeFg = fg,
            BadgeBg = bg,
        };
    }

    private void RefreshListBadges(bool selectFirst = false)
    {
        if (!_inited) return;
        string keepId = _selected?.Id ?? "";
        var q = (SearchBox.Text ?? "").Trim();
        SyncFamilyCombo();
        string fam = _selectedFamily;
        string famSuffix = fam.Length > 0 ? $" · {fam}" : "";
        var items = new List<ModelItem>();

        if (_listMode == "installed")
        {
            var instItems = new List<ModelItem>();
            foreach (var l in _localModels.OrderByDescending(l => ModelUpdateService.HasUpdate(l.File)).ThenByDescending(l => l.Active).ThenByDescending(l => l.ConfigAlias.Length > 0).ThenBy(l => l.File, StringComparer.OrdinalIgnoreCase))
            {
                var cm = MakeLocalCatalogModel(l);
                l.Base = MatchBase(_all, l.File);
                if (fam.Length > 0 && RecentModelService.FamilyKeyOf(l.File, null) != fam) continue;
                if (q.Length > 0 && !(cm.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || l.File.Contains(q, StringComparison.OrdinalIgnoreCase)
                                      || l.ConfigAlias.Contains(q, StringComparison.OrdinalIgnoreCase)
                                      || (l.Base != null && (l.Base.Id.Contains(q, StringComparison.OrdinalIgnoreCase) || l.Base.Name.Contains(q, StringComparison.OrdinalIgnoreCase))))) continue;
                instItems.Add(BuildLocalItem(l, cm));
            }
            CatalogTitle.Text = $"已安装{famSuffix}（{instItems.Count}）";
            ShowListItems(instItems, keepId, selectFirst);
            if (instItems.Count == 0)
                SetEmptyListHint(q.Length > 0 && _localModels.Count > 0
                    ? "没有匹配当前搜索关键词的已安装模型。\n可清空搜索框查看全部已安装模型。"
                    : "本机 models 目录下还没有已下载完成的 .basalt 模型。\n可切到「按下载量」或「按星标」挑选合适的模型下载。");
            return;
        }

        if (IsRankedMode(_listMode))
        {
            _modeItems.TryGetValue(_listMode, out var baseList);
            List<RecentModelRecord>? rlist = baseList;
            if (fam.Length > 0)
            {
                // 合并：当前榜单中属于该家族的 + 已从 HF 专项核验完该家族的完整结果
                var merged = new Dictionary<string, RecentModelRecord>(StringComparer.OrdinalIgnoreCase);
                if (baseList != null)
                    foreach (var r in baseList)
                        if (RecentModelService.FamilyKeyOf(r.Repo, r.Tags) == fam) merged[r.Repo] = r;
                if (_familyResults.TryGetValue(fam, out var full) && full != null)
                    foreach (var r in full) merged[r.Repo] = r;
                rlist = merged.Values.ToList();
            }
            IEnumerable<RecentModelRecord> seq = rlist ?? Enumerable.Empty<RecentModelRecord>();
            seq = _listMode switch
            {
                "downloads" => seq.OrderByDescending(r => r.Downloads).ThenByDescending(r => r.Likes),
                "likes" => seq.OrderByDescending(r => r.Likes).ThenByDescending(r => r.Downloads),
                _ => seq.OrderByDescending(r => r.UpdatedAt),
            };
            var rankedItems = new List<ModelItem>();
            foreach (var r in seq)
            {
                var cm = RecentModelService.BuildCatalogModel(r, _all);
                var intro = ModelCatalog.GetIntro(cm.Id);
                if (q.Length > 0 && !(cm.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || cm.Repo.Contains(q, StringComparison.OrdinalIgnoreCase)
                                      || Matches(cm, intro, q) || r.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)))) continue;
                rankedItems.Add(BuildRecentItem(r, _listMode));
            }
            CatalogTitle.Text = $"{ModeLabel(_listMode)}{famSuffix}（{rankedItems.Count}）";
            ShowListItems(rankedItems, keepId, selectFirst);
            if (fam.Length > 0)
            {
                string basisTxt = _listMode == "downloads" ? "按下载量降序" : _listMode == "likes" ? "按星标降序" : "按最新更新降序";
                if (_familyLoading.Contains(fam))
                    RecentScopeText.Text = $"家族「{fam}」：当前先显示 {rankedItems.Count} 个已确认模型；正在从 Hugging Face 汇总并核验该家族全部仓库…";
                else if (_familyStatus.TryGetValue(fam, out var fErr) && fErr.Length > 0 && rankedItems.Count == 0)
                    RecentScopeText.Text = $"家族「{fam}」：{fErr}。可切换家族或点右上角刷新重试。";
                else if (_familyResults.ContainsKey(fam))
                    RecentScopeText.Text = $"家族「{fam}」（数据来自 Hugging Face 实时归纳）· {basisTxt} · 已核验含 .basalt 权重的模型 {rankedItems.Count} 个";
            }
            if (rankedItems.Count == 0)
            {
                bool busyHere = _loadingModes.Contains(_listMode);
                string mErr = _modeErrors.TryGetValue(_listMode, out var me) ? me : "";
                string msg = q.Length > 0 && (rlist?.Count ?? 0) > 0
                    ? "当前列表中没有匹配搜索关键词的模型。\n可清空搜索框查看完整榜单。"
                    : busyHere
                        ? $"正在从 Hugging Face 按「{ModeLabel(_listMode)}」拉取并核验模型权重…"
                        : (mErr.Length > 0
                            ? $"暂时无法在线获取模型：\n{mErr}\n\n可点右上角刷新按钮重试（或在设置里检查代理）。"
                            : "当前列表为空，点右上角刷新按钮在线拉取。");
                SetEmptyListHint(msg);
            }
            return;
        }

        // 先列本机已安装但模型目录未收录的 .basalt 文件（当前配置在用的排最前）
        var localOnly = LocalOnlyModels().OrderByDescending(l => l.Active).ThenBy(l => l.File, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var l in localOnly)
        {
            var cm = MakeLocalCatalogModel(l);
            if (fam.Length > 0 && RecentModelService.FamilyKeyOf(l.File, null) != fam) continue;
            if (q.Length > 0 && !(cm.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || l.File.Contains(q, StringComparison.OrdinalIgnoreCase)
                                  || (l.Base != null && l.Base.Id.Contains(q, StringComparison.OrdinalIgnoreCase)))) continue;
            items.Add(BuildLocalItem(l, cm));
        }

        foreach (var m in _all)
        {
            if (fam.Length > 0 && RecentModelService.FamilyKeyOf(m.Id, null) != fam) continue;
            var intro = ModelCatalog.GetIntro(m.Id);
            if (q.Length > 0 && !Matches(m, intro, q)) continue;
            items.Add(BuildItem(m, intro));
        }
        CatalogTitle.Text = $"全部模型{famSuffix}（{items.Count}）";
        ShowListItems(items, keepId, selectFirst);
        if (items.Count == 0 && fam.Length > 0)
            SetEmptyListHint($"官方目录中暂未收录「{fam}」家族的模型。\n可切换到「按下载量」或「按星标」再选该家族，即可从 Hugging Face 拉取全部该家族模型。");
    }

    private void ShowListItems(List<ModelItem> items, string keepId, bool selectFirst)
    {
        _suppressSel = true;
        ModelList.ItemsSource = items;
        var pick = items.FirstOrDefault(i => i.Model.Id == keepId) ?? items.FirstOrDefault();
        ModelList.SelectedItem = pick;
        _suppressSel = false;
        if (pick != null) ShowModel(pick.Model);
        else
        {
            _selected = null;
            DetailPanel.Visibility = Visibility.Collapsed;
            EmptyHint.Visibility = Visibility.Visible;
            EmptyHint.Text = _all.Count == 0 ? "未找到模型目录（basalt\\docs\\models\\models.json）" : "没有匹配的模型";
        }
    }

    private void SetEmptyListHint(string message)
    {
        _selected = null;
        DetailPanel.Visibility = Visibility.Collapsed;
        EmptyHint.Visibility = Visibility.Visible;
        EmptyHint.Text = message;
    }

    private void ModelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSel) return;
        if (ModelList.SelectedItem is ModelItem item && item.Model != _selected) ShowModel(item.Model);
    }

    // ============================================================ 模型详情

    /// <summary>下载列表里的社区分组标题：一组一个，带数量与一句话说明。</summary>
    private static FrameworkElement BuildGroupHeader(string group, int count)
    {
        (string title, string desc, string accent) = group switch
        {
            "stq" => ("STQ 社区量化", "florian862-art 等社区作者的分级 STQ 量化（按位宽 / 显存档位调优）", "#E3A83A"),
            "unbound" => ("Unbound 家族 · 社区无审查微调", "nokeepai 的无审查微调原作（4 档）+ 社区衍生量化（GPTQ 校准、Q8_0 / Q6_K / Q5_K_M、EXL3、QB2、混合精度等）", "#FF8A2A"),
            "swift" => ("Swift 家族 · 社区高效推理微调", "ukisai 原版 Swift / Swift-1.5（省思考 token 蒸馏）及其 Heretic / 多语言修复 / GSQ-RCO 等衍生量化", "#58A6FF"),
            "uncensored" => ("去审查 / 无审查微调家族", "社区 Heretic / Uncensored / Abliterated / Unbound / OBLITERATED / LiberShift 等去审查微调及其量化版本", "#F87171"),
            "quant" => ("社区量化档 · 同款基座模型", "官方目录之外的独立量化 / 重打包（GSQ-RCO、IQ、EXL3、FITQ、FP8、NVFP4 变体、混合精度等）", "#34D399"),
            "finetune" => ("其他社区微调衍生", "ThinkingCap / Coder / RP 角色扮演 / 风格微调 / 蒸馏等社区微调版本（非官方目录）", "#A78BFA"),
            _ => (group, "", "#AEB9C9"),
        };
        var sp = new StackPanel { Margin = new Thickness(2, 18, 0, 2) };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        var bar = new Border { Width = 3, Height = 15, CornerRadius = new CornerRadius(2), Background = Brush(accent), Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(bar);
        head.Children.Add(new TextBlock { Text = title, FontSize = 14.2, FontWeight = FontWeights.SemiBold, Foreground = Brush("#E8EDF3"), VerticalAlignment = VerticalAlignment.Center });
        var chip = new Border
        {
            Background = Brush("#1B222D"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 1.5, 8, 1.5),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = $"{count} 个包", FontSize = 11.5, Foreground = Brush(accent) },
        };
        head.Children.Add(chip);
        sp.Children.Add(head);
        sp.Children.Add(new TextBlock { Text = desc, FontSize = 12, Foreground = Brush("#7E8A9E"), TextWrapping = TextWrapping.Wrap, LineHeight = 18, Margin = new Thickness(11, 4, 0, 0) });
        var root = new Border { Child = sp };
        System.Windows.Automation.AutomationProperties.SetAutomationId(root, $"GroupHeader_{group}");
        return root;
    }

    private void AddChip(string text, bool accent = false)
    {
        var b = new Border
        {
            Background = accent ? ChipAccentBg : ChipBg,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 6),
            Child = new TextBlock { Text = text, FontSize = 11.8, Foreground = accent ? ChipAccentFg : ChipFg },
        };
        SpecChips.Children.Add(b);
    }

    private static FrameworkElement BuildBullet(string text)
    {
        var dp = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var dot = new TextBlock { Text = "•", Foreground = Brush("#FF8A2A"), FontSize = 13, Width = 14, VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(dot, Dock.Left);
        dp.Children.Add(dot);
        dp.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20.5, Foreground = Brush("#C9D2DE") });
        return dp;
    }

    private void BuildChips(CatalogModel m)
    {
        SpecChips.Children.Clear();
        AddChip(ModelCatalog.TypeLabel(m.Type), accent: true);
        if (m.MaxContext > 0) AddChip(m.ContextIsReference ? $"上下文参考 {m.MaxContext:N0}（同基座）" : $"上下文 {m.MaxContext:N0} tokens");
        if (m.Input.Count > 0) AddChip("输入：" + ModelCatalog.Modality(m.Input));
        if (m.MaxGpus > 1) AddChip($"多卡：最多 {m.MaxGpus} 张"); else if (m.MaxGpus == 1) AddChip("单卡");
        if (m.Type.Equals("moe", StringComparison.OrdinalIgnoreCase))
            AddChip(m.ExpertsInRam ? "专家可驻留系统内存" : "专家需驻留显存");
        if (m.Recommend != null)
        {
            if (m.Recommend.Kv.Count > 0) AddChip("推荐 --kv：" + string.Join(" / ", m.Recommend.Kv));
            if (m.Recommend.Context > 0) AddChip($"推荐上下文 {m.Recommend.Context:N0}");
        }
        var packs = ModelCatalog.GetPacks(m);
        if (packs.Count > 0) AddChip($"{packs.Count} 个可下载包");
    }

    private void ShowModel(CatalogModel m)
    {
        _selected = m;
        _reqId++;
        _selectedPack = null;
        _modelAdvice = null;
        _adviceMap = new Dictionary<string, PackAdvice>(StringComparer.OrdinalIgnoreCase);
        _advSig = "";
        _compareSig = "";

        EmptyHint.Visibility = Visibility.Collapsed;
        DetailPanel.Visibility = Visibility.Visible;

        // 本机已安装但模型目录未收录的 .basalt（本地详情页）
        if (m.Id.StartsWith("local:", StringComparison.Ordinal))
        {
            ShowLocalModel(m);
            return;
        }
        _localAdviceMode = false;
        AdvLocalPanel.Visibility = Visibility.Collapsed;
        AdvLocalPanel.Children.Clear();
        PacksCard.Visibility = Visibility.Visible;
        DocsCard.Visibility = Visibility.Visible;

        var intro = ModelCatalog.GetIntro(m.Id);
        _intro = intro;
        DetailName.Text = string.IsNullOrEmpty(m.Name) ? m.Id : m.Name;
        DetailTagline.Text = intro?.Tagline ?? "";
        DetailTagline.Visibility = string.IsNullOrEmpty(DetailTagline.Text) ? Visibility.Collapsed : Visibility.Visible;
        DetailId.Text = string.IsNullOrEmpty(m.Repo)
            ? m.Id
            : (ModelCatalog.RepoDateLabel(m.Repo) is { Length: > 0 } dl ? $"{m.Id}   ·   {m.Repo}   ·   {dl}" : $"{m.Id}   ·   {m.Repo}");
        BuildChips(m);
        DetailSummary.Text = intro?.Summary is { Length: > 0 } s
            ? s
            : "（该模型暂无人工整理的中文介绍，下方可切换查看 Hugging Face 模型卡与 Basalt 官方指南。）";

        HighlightPanel.Children.Clear();
        if (intro != null && intro.Highlights.Count > 0)
        {
            HighlightCard.Visibility = Visibility.Visible;
            foreach (var h in intro.Highlights) HighlightPanel.Children.Add(BuildBullet(h));
        }
        else HighlightCard.Visibility = Visibility.Collapsed;

        var notes = new List<string>();
        if (m.IsDeprecated) notes.Add($"已弃用：官方建议改用 {m.Successor}。");
        if (!string.IsNullOrEmpty(intro?.Note)) notes.Add(intro!.Note);
        DetailNote.Text = string.Join("\n", notes);
        NoteCard.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // ----- 可下载文件
        PackRows.Children.Clear();
        _packRows.Clear();
        var packs = ModelCatalog.GetPacks(m);
        _packs = packs;
        if (packs.Count == 0)
        {
            AdvisorCard.Visibility = Visibility.Collapsed;
            AdviceHint.Visibility = Visibility.Collapsed;
            PacksHint.Text = "";
            PacksSub.Text = "该模型目前没有已发布的 .basalt 包，无法在线下载。可以查看下方「Basalt 官方指南」，里面说明了如何从 GGUF 自行转换。";
            PacksFooter.Visibility = Visibility.Collapsed;
        }
        else
        {
            AdvisorCard.Visibility = Visibility.Visible;
            AdviceHint.Visibility = Visibility.Visible;
            AdvBadge.Background = Brush("#1B222D");
            AdvBadgeText.Foreground = Brush("#AEB9C9");
            AdvBadgeText.Text = "评估中…";
            AdvMachine.Text = "";
            AdvHeadline.Text = "正在读取本机硬件信息并评估各量化档位…";
            AdvDetail.Text = "";
            PacksHint.Text = $"{packs.Count} 个文件 · 下载源：{ModelDownloader.SourceLabel}";
            PacksSub.Text = "按显存和速度选一档下载即可（下方每行右侧会标出本机能不能跑）。默认 12 段并行 + 自动重试，可暂停 / 断点续传，下载中可自由切换页面。";
            PacksFooter.Visibility = Visibility.Visible;
            PacksFooter.Text = "文件保存到  " + AppPaths.ModelsDir + "\\<仓库名>\\<文件名>。下载完成后到「引擎」页点「模型配置」→「＋ 使用 …」一键创建配置并切换，再点「启动」即可（也可手动改 basalt_config*.json 的 models[0].model）。";
            string lastGroup = "\u0000";
            foreach (var e in packs)
            {
                if (!e.Group.Equals(lastGroup, StringComparison.Ordinal))
                {
                    lastGroup = e.Group;
                    if (e.Group.Length > 0)
                        PackRows.Children.Add(BuildGroupHeader(e.Group, packs.Count(x => x.Group == e.Group)));
                }
                var row = BuildPackRow(e);
                _packRows.Add(row);
                PackRows.Children.Add(row.Root);
            }
            foreach (var row in _packRows) RefreshPackRow(row, force: true);
            _ = RefreshAdvisorAsync(m, _reqId);
        }

        // ----- 顶部按钮
        bool hasRepo = !string.IsNullOrEmpty(m.Repo);
        OpenHfBtn.IsEnabled = hasRepo;
        OpenHfBtn.Content = hasRepo ? "在 Hugging Face 查看 ↗" : "无 Hugging Face 仓库";

        // ----- 文档
        _cardLoaded = _guideLoaded = false;
        _cardText = _cardErr = _guideText = _guideErr = null;
        _cardEl = _guideEl = null;
        _zhCts?.Cancel();
        _zhCts?.Dispose();
        _zhCts = new CancellationTokenSource();
        _zhRepoKey = m.Repo ?? "";
        _zhReadme = null;
        _zhRunId++;
        if (string.IsNullOrEmpty(_zhRepoKey))
        {
            ZhCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            ZhCard.Visibility = Visibility.Visible;
            ZhHost.Content = null;
            ZhStatus.Text = "正在拉取 Hugging Face README 原文…";
            TranslateZhBtn.IsEnabled = false;
        }
        ShowDocTab();
        _ = LoadCardAsync(m, _reqId);
        _ = LoadGuideAsync(m, _reqId);

        DetailScroll.ScrollToTop();
        RefreshTaskPanel();
        RenderComparison();
    }

    private void ShowLocalModel(CatalogModel m)
    {
        _zhCts?.Cancel();
        _zhCts = null;
        _zhRepoKey = "";
        ZhCard.Visibility = Visibility.Collapsed;
        var l = _localModels.FirstOrDefault(x => ("local:" + x.File).Equals(m.Id, StringComparison.OrdinalIgnoreCase));
        if (l == null)
        {
            DetailPanel.Visibility = Visibility.Collapsed;
            EmptyHint.Visibility = Visibility.Visible;
            EmptyHint.Text = "该本地模型文件已不在 models 目录中，点击左上角「刷新目录」更新列表。";
            return;
        }
        var b = l.Base; var intro = l.Intro;
        var hostModel = _all.FirstOrDefault(mm => ModelCatalog.GetPacks(mm).Any(pp => pp.File.Equals(l.File, StringComparison.OrdinalIgnoreCase)));
        var hostPack = hostModel == null ? null : ModelCatalog.GetPacks(hostModel).FirstOrDefault(pp => pp.File.Equals(l.File, StringComparison.OrdinalIgnoreCase));
        var qi = Advisor.ParseQuant(l.File, hostPack?.Note);
        DetailName.Text = m.Name;
        DetailTagline.Text = l.Active
            ? $"本机已安装 · 当前生效配置 {l.ConfigFile}（alias {l.ConfigAlias}）正在使用此文件"
            : l.ConfigAlias.Length > 0
                ? $"本机已安装 · 配置文件 {l.ConfigFile}（alias {l.ConfigAlias}）引用了此文件；当前生效配置是 {App.Settings.ConfigFile}，要启用请在「设置」页切换配置并重启引擎"
                : "本机已安装 · 模型目录未收录的社区 / 自备模型";
        DetailTagline.Visibility = Visibility.Visible;
        DetailId.Text = l.FullPath;

        SpecChips.Children.Clear();
        AddChip("本机已安装", accent: true);
        AddChip(FmtSize(l.Size));
        AddChip(qi.Name);
        if (b != null)
        {
            AddChip(ModelCatalog.TypeLabel(b.Type), accent: true);
            if (b.MaxContext > 0) AddChip($"上下文 {b.MaxContext:N0} tokens");
            if (b.Input.Count > 0) AddChip("输入：" + ModelCatalog.Modality(b.Input));
            if (b.Type.Equals("moe", StringComparison.OrdinalIgnoreCase) && b.ExpertsInRam) AddChip("专家可驻留系统内存");
        }
        if (l.ConfigAlias.Length > 0) AddChip((l.Active ? "★ 当前配置：" : "配置引用：") + l.ConfigFile + "（" + l.ConfigAlias + "）");

        var sum = new List<string>();
        string inListTxt = hostModel != null
            ? $"已收录在「{(string.IsNullOrEmpty(hostModel.Name) ? hostModel.Id : hostModel.Name)}」模型页下载列表的社区分组里，标有「✓ 已下载」"
            : "不在任何模型页的下载列表里";
        sum.Add($"该文件实际存在于本机 models 目录（{(l.Folder.Length > 0 ? l.Folder + "\\" : "")}{l.File}，{FmtSize(l.Size)}），Basalt 自带 / 在线的官方模型目录没有单独收录它——它来自社区微调仓库，{inListTxt}。");
        if (b != null)
            sum.Add($"按文件名的型号代号匹配到目录里的同系列基础模型「{(string.IsNullOrEmpty(b.Name) ? b.Id : b.Name)}」：{ModelCatalog.TypeLabel(b.Type)}" +
                    (intro != null && intro.ParamsB > 0 ? $"（总参数约 {intro.ParamsB:0.#}B，每 token 激活约 {intro.ActiveB:0.#}B）" : "") +
                    $"。下面的本机适配评估沿用该型号的结构与参数量，量化档位按文件名识别为 {qi.Name}。");
        else
            sum.Add("文件名里没有匹配到目录中的型号代号，类型与参数量未知，下面的速度评估按稠密模型粗估。");
        DetailSummary.Text = string.Join(" ", sum);

        HighlightPanel.Children.Clear();
        HighlightCard.Visibility = Visibility.Visible;
        HighlightPanel.Children.Add(BuildBullet($"文件：{(l.Folder.Length > 0 ? l.Folder + "\\" : "")}{l.File}（{FmtSize(l.Size)}）"));
        HighlightPanel.Children.Add(BuildBullet($"量化：{qi.QualityLine}"));
        if (hostPack != null && ModelCatalog.RepoDateLabel(hostPack.Repo) is { Length: > 0 } hdl)
            HighlightPanel.Children.Add(BuildBullet($"来源仓库 {hostPack.Repo}：{hdl}"));
        if (l.Active) HighlightPanel.Children.Add(BuildBullet($"正在使用：{l.ConfigFile} 的 {l.ConfigAlias} 指向本文件，引擎当前加载的就是它"));
        else if (l.ConfigAlias.Length > 0) HighlightPanel.Children.Add(BuildBullet($"被 {l.ConfigFile}（{l.ConfigAlias}）引用：在「设置」页切换成该配置并重启引擎即可启用"));
        else HighlightPanel.Children.Add(BuildBullet($"没有配置文件引用它：到「引擎」页点「模型配置」→「＋ 使用 …」会自动创建配置并切换，再点「启动」；也可手动把 basalt_config*.json 的 models[0].model 改成 models\\{(l.Folder.Length > 0 ? l.Folder + "\\" : "")}{l.File}"));
        if (hostModel != null && hostModel.Id == "Qwen4-35B-A3B")
        {
            bool isSwift = l.File.Contains("Swift", StringComparison.OrdinalIgnoreCase);
            bool isUnbound = l.File.Contains("Unbound", StringComparison.OrdinalIgnoreCase);
            if (isSwift || isUnbound)
            {
                string grp = isSwift ? "swift" : "unbound";
                int n = ModelCatalog.GetPacks(hostModel).Count(p => p.Group == grp);
                string fam = isSwift ? "Swift" : "Unbound";
                if (n > 0)
                    HighlightPanel.Children.Add(BuildBullet($"{fam} 家族在 Hugging Face 上实际含 .basalt 文件的仓库共有 {n} 个量化包（不只是本机这一档）：在左侧点「Qwen4 35B A3B」，滚到「{fam} 家族」分组，就能逐档看到能否运行、预计速度与量化质量，并直接下载。"));
            }
        }

        DetailNote.Text = "";
        NoteCard.Visibility = Visibility.Collapsed;

        _intro = intro;
        _packs = new List<PackEntry> { new PackEntry(l.Folder.Length > 0 ? l.Folder : "本机", l.File, hostPack?.Note ?? "", false, false, hostPack?.Group ?? "") };
        PackRows.Children.Clear();
        _packRows.Clear();
        PacksCard.Visibility = Visibility.Collapsed;
        DocsCard.Visibility = Visibility.Collapsed;

        _localAdviceMode = true;
        AdvisorCard.Visibility = Visibility.Visible;
        AdvLocalPanel.Visibility = Visibility.Visible;
        AdvLocalPanel.Children.Clear();
        AdvBadge.Background = Brush("#1B222D");
        AdvBadgeText.Foreground = Brush("#AEB9C9");
        AdvBadgeText.Text = "评估中…";
        AdvMachine.Text = "";
        AdvHeadline.Text = "正在评估这个本机文件能不能跑、预计速度多少…";
        AdvDetail.Text = "";

        OpenHfBtn.IsEnabled = false;
        OpenHfBtn.Content = "目录未收录 · 无仓库链接";

        _ = RefreshAdvisorAsync(m, _reqId);
        DetailScroll.ScrollToTop();
        RefreshTaskPanel();
        RenderComparison();
        RefreshDetailUpdateCard(true);
    }

    private void OpenHf_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null || string.IsNullOrEmpty(_selected.Repo)) return;
        try { Process.Start(new ProcessStartInfo($"https://huggingface.co/{_selected.Repo}") { UseShellExecute = true }); } catch { }
    }

    // ============================================================ 包列表行

    private static FrameworkElement MakeInfoText(string text) => new TextBlock
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 13,
        LineHeight = 21,
        Foreground = Brush("#8B95A7"),
        Margin = new Thickness(0, 6, 0, 2),
    };

    private PackRow BuildPackRow(PackEntry e)
    {
        var row = new PackRow { Entry = e };
        var root = new Border
        {
            Background = Brush("#0F141C"),
            BorderBrush = Brush("#1E2632"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 8, 0, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        root.MouseLeftButtonUp += (_, args) => { SelectPack(row); args.Handled = true; };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel();
        row.MiniBadge = new Border
        {
            Background = Brush("#1B222D"),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
        };
        DockPanel.SetDock(row.MiniBadge, Dock.Right);
        row.MiniBadgeText = new TextBlock { Text = "", Foreground = Brush("#AEB9C9"), FontSize = 11.2 };
        row.MiniBadge.Child = row.MiniBadgeText;
        var head = new DockPanel { LastChildFill = true };
        head.Children.Add(row.MiniBadge);
        head.Children.Add(new TextBlock
        {
            Text = e.File,
            FontFamily = MarkdownView.MonoFont,
            FontSize = 12.6,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("#E8EDF3"),
            TextWrapping = TextWrapping.Wrap,
        });
        left.Children.Add(head);
        row.SubText = new TextBlock { Style = (Style)FindResource("Faint"), Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 18 };
        left.Children.Add(row.SubText);

        row.ProgPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        row.Bar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100 };
        row.ProgPanel.Children.Add(row.Bar);
        row.ProgText = new TextBlock { Style = (Style)FindResource("Faint"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        row.ProgPanel.Children.Add(row.ProgText);
        left.Children.Add(row.ProgPanel);

        row.ErrText = new TextBlock { Foreground = Brush("#FF8179"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
        left.Children.Add(row.ErrText);

        // 内联适配建议面板（选中该行时展开）
        row.AdviceBody = new StackPanel();
        row.AdvicePanel = new Border
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 10, 0, 1),
            Padding = new Thickness(13, 11, 13, 7),
            CornerRadius = new CornerRadius(8),
            Background = Brush("#0B121B"),
            BorderBrush = Brush("#24364D"),
            BorderThickness = new Thickness(1),
            Child = row.AdviceBody,
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(row.AdvicePanel, $"PackAdvice_{e.File}");
        left.Children.Add(row.AdvicePanel);
        grid.Children.Add(left);

        row.Actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(row.Actions, 1);
        grid.Children.Add(row.Actions);

        root.Child = grid;
        row.Root = root;
        return row;
    }

    private void AddAction(PackRow row, string text, string kind, bool primary, bool ghost = false)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12.5,
            Padding = new Thickness(13, 5, 13, 5),
            Margin = new Thickness(6, 0, 0, 0),
            MinWidth = 60,
            Style = (Style)FindResource(ghost ? "BtnGhost" : primary ? "BtnPrimary" : "Btn"),
        };
        b.Click += (_, _) => OnPackAction(row, kind);
        System.Windows.Automation.AutomationProperties.SetAutomationId(b, $"Pack_{kind}_{row.Entry.File}");
        row.Actions.Children.Add(b);
    }

    private void AddAdviceButton(PackRow row)
    {
        var b = new Button
        {
            Content = "适配建议",
            FontSize = 12.5,
            Padding = new Thickness(11, 5, 11, 5),
            Margin = new Thickness(6, 0, 0, 0),
            Style = (Style)FindResource("BtnGhost"),
            ToolTip = "查看该量化版本在本机能不能跑、预计速度和量化质量",
        };
        b.Click += (_, _) => SelectPack(row);
        System.Windows.Automation.AutomationProperties.SetAutomationId(b, $"AdviceBtn_{row.Entry.File}");
        row.Actions.Children.Add(b);
    }

    // ============================================================ 科学建议（本机适配评估）

    private async Task RefreshAdvisorAsync(CatalogModel m, int req)
    {
        if (_machine == null)
        {
            try { _machine = await Advisor.DetectMachineAsync().ConfigureAwait(true); }
            catch { _machine = new MachineProfile(); }
            _baseline = null;
        }
        if (req != _reqId || _selected != m) return;
        RecomputeAdvisor(force: true);
        if (_localAdviceMode) return;

        // 默认选中「推荐」档（本机首选），没有则选第一行
        if (_selectedPack == null && _packRows.Count > 0)
        {
            PackRow? pick = null;
            if (_modelAdvice?.BestFile is { Length: > 0 } bf)
                pick = _packRows.FirstOrDefault(r => r.Entry.File.Equals(bf, StringComparison.OrdinalIgnoreCase));
            pick ??= _packRows[0];
            SelectPack(pick);
        }
    }

    /// <summary>拿仓库文件树（已缓存的大小表）和当前列出的包做对照：仓库里存在但目录漏列的 .basalt 自动补进列表。</summary>
    private bool EnsureDiscoveredPacks()
    {
        var m = _selected;
        if (m == null || _localAdviceMode || _downloader == null) return false;
        var known = new HashSet<string>(_packs.Select(p => p.File), StringComparer.OrdinalIgnoreCase);
        var added = new List<PackEntry>();
        var repos = new HashSet<string>(_packs.Select(p => p.Repo).Where(r => r.Length > 0), StringComparer.OrdinalIgnoreCase);
        foreach (var repo in repos)
        {
            foreach (var file in _downloader.RepoBasaltFiles(repo))
            {
                if (!known.Add(file)) continue;
                added.Add(new PackEntry(repo, file, "官方模型目录未列出 · 由 Hugging Face 仓库文件树自动发现", false, false));
            }
        }
        if (added.Count == 0) return false;
        var list = _packs.ToList();
        list.AddRange(added);
        _packs = list;
        foreach (var e in added)
        {
            var row = BuildPackRow(e);
            _packRows.Add(row);
            PackRows.Children.Add(row.Root);
        }
        foreach (var row in _packRows) RefreshPackRow(row, force: true);
        PacksHint.Text = $"{_packs.Count} 个文件 · 下载源：{ModelDownloader.SourceLabel}";
        return true;
    }

    private string BuildBaselineKey()
    {
        var h = App.Server?.Health;
        var cfg = App.Configs.FirstOrDefault(c =>
            (h is { Loaded: true } && c.Alias.Equals(h.Model, StringComparison.OrdinalIgnoreCase)) ||
            c.FileName.Equals(App.Settings.ConfigFile, StringComparison.OrdinalIgnoreCase));
        long ticks = 0;
        try { if (cfg != null && File.Exists(cfg.FullPath)) ticks = File.GetLastWriteTimeUtc(cfg.FullPath).Ticks; } catch { }
        return $"{h?.Loaded}|{h?.Model}|{h?.MaxContext}|{App.Settings.ConfigFile}|{cfg?.ModelFile}|{ticks}|{_machine?.GpuName}|{_machine?.VramGb:F2}|{_machine?.RamGb:F0}";
    }

    private CurrentModelBaseline EnsureBaseline()
    {
        string key = BuildBaselineKey();
        if (_baseline == null || key != _baselineKey)
        {
            _baseline = ModelCompareService.BuildBaseline(_all, _machine);
            _baselineKey = key;
            _compareSig = "";
        }
        return _baseline;
    }

    private void RenderComparison()
    {
        if (_selected == null || CompareCard == null) return;
        var b = EnsureBaseline();
        PackEntry? bestPack = null;
        PackAdvice? bestAdvice = null;
        if (_localAdviceMode && _packs.Count > 0)
        {
            bestPack = _packs[0];
            _adviceMap.TryGetValue(bestPack.File, out bestAdvice);
        }
        else
        {
            if (_modelAdvice?.BestFile is { Length: > 0 } bf)
            {
                bestPack = _packs.FirstOrDefault(p => p.File.Equals(bf, StringComparison.OrdinalIgnoreCase));
                if (bestPack != null) _adviceMap.TryGetValue(bestPack.File, out bestAdvice);
            }
            if (bestPack == null)
            {
                // 当没有「可运行首选」时（例如全部超出内存），拿已算出体积的最小包作代表，确保顶部明确写出跑不动
                foreach (var p in _packs)
                    if (_adviceMap.TryGetValue(p.File, out var a) && a.WeightGiB > 0 && (bestAdvice == null || a.WeightGiB < bestAdvice.WeightGiB))
                    { bestPack = p; bestAdvice = a; }
            }
            bestPack ??= _packs.FirstOrDefault();
            if (bestPack != null && bestAdvice == null) _adviceMap.TryGetValue(bestPack.File, out bestAdvice);
        }

        bool isCurrent = false;
        if (_localAdviceMode)
        {
            var l = _localModels.FirstOrDefault(x => ("local:" + x.File).Equals(_selected.Id, StringComparison.OrdinalIgnoreCase));
            isCurrent = l != null && (l.Active || (!string.IsNullOrEmpty(b.FullPath) && string.Equals(Path.GetFullPath(l.FullPath), Path.GetFullPath(b.FullPath), StringComparison.OrdinalIgnoreCase)));
        }

        var result = ModelCompareService.CompareModel(b, _selected, _intro, bestPack, bestAdvice, _all, isCurrent);
        string sig = result.Signature() + "|" + b.Alias + "|" + b.ConfiguredContext;
        CompareCard.Visibility = Visibility.Visible;
        CompareBadge.Background = Brush(result.BadgeBg);
        CompareBadgeText.Foreground = Brush(result.BadgeFg);
        CompareBadgeText.Text = result.Badge;
        CompareBaseline.Text = $"当前运行模型：{b.Alias} · {b.QuantName} · 配置上下文 {b.ConfiguredContext:N0} tokens · 输入 {b.InputText}";
        CompareHeadline.Text = result.Headline;
        CompareFootnote.Text = result.Footnote;
        if (sig == _compareSig) return;
        _compareSig = sig;

        CompareRows.Children.Clear();
        for (int i = 0; i < result.Rows.Count; i++)
        {
            var (label, value, fg) = result.Rows[i];
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, Foreground = (Brush)Application.Current.Resources["TextDimBrush"], FontSize = 12.4, Margin = new Thickness(0, 0, 8, 0) };
            var v = new TextBlock { Text = value, Foreground = Brush(fg), FontSize = 12.9, TextWrapping = TextWrapping.Wrap, LineHeight = 20.5 };
            Grid.SetColumn(l, 0); Grid.SetColumn(v, 1);
            grid.Children.Add(l); grid.Children.Add(v);
            System.Windows.Automation.AutomationProperties.SetAutomationId(v, $"CompareRow_{i}");
            CompareRows.Children.Add(grid);
        }
    }

    private void RecomputeAdvisor(bool force = false)
    {
        if (_selected == null || _machine == null || _packs.Count == 0 || AdvisorCard.Visibility != Visibility.Visible) return;
        _machine.DiskFreeGb = Advisor.GetDiskFreeGb();

        if (!_localAdviceMode) EnsureDiscoveredPacks();

        long? SizeOf(PackEntry p)
        {
            if (_localAdviceMode) return _localModels.FirstOrDefault(x => x.File.Equals(p.File, StringComparison.OrdinalIgnoreCase))?.Size;
            var s = _downloader.KnownSize(p.Repo, p.File);
            if (s != null) return s;
            var lp = FindLocalFile(p.File);
            try { if (lp != null && File.Exists(lp)) return new FileInfo(lp).Length; } catch { }
            return null;
        }
        bool Installed(PackEntry p) => _localFiles.ContainsKey(p.File);

        var ma = Advisor.AssessModel(_selected, _intro, _packs, SizeOf, _machine, Installed, out var map);
        _adviceMap = map;
        _modelAdvice = ma;

        // 本机已安装模型：头卡文案改成针对“已在本机”的说法，提示改成启用方式
        if (_localAdviceMode && map.TryGetValue(_packs[0].File, out var la0))
        {
            ma.Badge = la0.Kind == FitKind.TooBig || la0.Kind == FitKind.NoDisk ? "当前放不下" : la0.Kind == FitKind.Slow ? "能跑但偏慢" : "本机能跑";
            ma.BadgeFg = la0.BadgeFg; ma.BadgeBg = la0.BadgeBg;
            ma.Headline = la0.Headline;
            var l = _localModels.FirstOrDefault(x => x.File.Equals(_packs[0].File, StringComparison.OrdinalIgnoreCase));
            if (l != null)
            {
                la0.Tip = l.Active
                    ? $"该文件正是当前生效配置 {l.ConfigFile}（alias {l.ConfigAlias}）加载的模型，无需任何操作。"
                    : l.ConfigAlias.Length > 0
                        ? $"已有配置 {l.ConfigFile}（alias {l.ConfigAlias}）引用它：到「设置」页切换成该配置并重启引擎即可启用。"
                        : "还没有配置引用它：到「引擎」页点「模型配置」→「＋ 使用 …」会自动创建配置并切换过去；也可手动把某个 basalt_config*.json 的 models[0].model 改成 models\\" + (l.Folder.Length > 0 ? l.Folder + "\\" : "") + l.File + "，再点「启动」即可启用。";
            }
        }

        // 只在显示内容变化时重绘（磁盘剩余只在跨阈值时才会改变文案，不进签名）
        var sig = ma.Badge + "|" + ma.Headline + "|" + ma.Detail + "|" + (_localAdviceMode ? "L" : "C") + "|" +
                  string.Join(";", _packs.Select(p =>
                  {
                      map.TryGetValue(p.File, out var a);
                      return a == null ? "?" : $"{p.File}:{a.Kind}/{a.Badge}/{a.Headline}/{a.Resource}/{a.Speed}/{a.Tip}";
                  }));
        if (!force && sig == _advSig) return;
        _advSig = sig;

        AdvBadge.Background = Brush(ma.BadgeBg);
        AdvBadgeText.Foreground = Brush(ma.BadgeFg);
        AdvBadgeText.Text = ma.Badge;
        AdvMachine.Text = ma.MachineLine;
        AdvHeadline.Text = ma.Headline;
        AdvDetail.Text = ma.Detail;

        RenderComparison();

        if (_localAdviceMode)
        {
            AdvLocalPanel.Children.Clear();
            if (_adviceMap.TryGetValue(_packs[0].File, out var la))
                AdvLocalPanel.Children.Add(BuildAdviceBlock(la, "local", includeHeadline: false));
            return;
        }

        foreach (var r in _packRows) RefreshPackAdvice(r);
        UpdateSelectedAdviceUI();
    }

    private static (string Text, string Fg, string Bg) MiniOf(PackAdvice a) => a.Kind switch
    {
        FitKind.Best => ("★ 推荐", a.BadgeFg, a.BadgeBg),
        FitKind.Good => ("能跑", a.BadgeFg, a.BadgeBg),
        FitKind.Slow => ("能跑但慢", a.BadgeFg, a.BadgeBg),
        FitKind.TooBig => ("不能跑", a.BadgeFg, a.BadgeBg),
        FitKind.NoDisk => ("磁盘不足", a.BadgeFg, a.BadgeBg),
        _ => ("评估中…", "#AEB9C9", "#1B222D"),
    };

    private void RefreshPackAdvice(PackRow row)
    {
        if (row.MiniBadge == null) return;
        PackAdvice? a = _adviceMap.TryGetValue(row.Entry.File, out var found) ? found : null;
        var m = a == null ? ("评估中…", "#AEB9C9", "#1B222D") : MiniOf(a);
        var s = m.Item1 + "|" + m.Item2 + "|" + m.Item3 + "|" + a?.Headline;
        if (s == row.MiniBadgeSig) return;
        row.MiniBadgeSig = s;
        row.MiniBadge.Visibility = Visibility.Visible;
        row.MiniBadge.Background = Brush(m.Item3);
        row.MiniBadgeText.Foreground = Brush(m.Item2);
        row.MiniBadgeText.Text = m.Item1;
        row.MiniBadge.ToolTip = a?.Headline;
    }

    private void SelectPack(PackRow row)
    {
        if (!_packRows.Contains(row)) return;
        _selectedPack = row;
        foreach (var r in _packRows)
        {
            bool sel = ReferenceEquals(r, row);
            r.Root.Background = Brush(sel ? "#101B29" : "#0F141C");
            r.Root.BorderBrush = Brush(sel ? "#3E5E86" : "#1E2632");
            r.AdvicePanel.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateSelectedAdviceUI();
    }

    private void UpdateSelectedAdviceUI()
    {
        var row = _selectedPack;
        if (row == null || _localAdviceMode) return;
        row.AdviceBody.Children.Clear();

        if (!_adviceMap.TryGetValue(row.Entry.File, out var a))
        {
            row.AdviceBody.Children.Add(MakeInfoText("正在获取文件大小并评估本机适配…"));
            return;
        }
        row.AdviceBody.Children.Add(BuildAdviceBlock(a, row.Entry.File, includeHeadline: true));
    }

    /// <summary>渲染一个量化档的建议块：结论徽标 + 一句话结论 + 显存/内存、预计速度、量化质量、提示。</summary>
    private FrameworkElement BuildAdviceBlock(PackAdvice a, string idSuffix, bool includeHeadline)
    {
        var body = new StackPanel();
        if (includeHeadline)
        {
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            var badge = new Border
            {
                Background = Brush(a.BadgeBg),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 2.5, 9, 2.5),
                Margin = new Thickness(0, 1, 10, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = a.Badge, Foreground = Brush(a.BadgeFg), FontSize = 11.8, FontWeight = FontWeights.SemiBold },
            };
            DockPanel.SetDock(badge, Dock.Left);
            head.Children.Add(badge);
            var headline = new TextBlock
            {
                Text = a.Headline,
                Foreground = Brush("#E6EDF5"),
                FontSize = 13.2,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(headline, $"AdviceHeadline_{idSuffix}");
            head.Children.Add(headline);
            body.Children.Add(head);
        }

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        void AddRow(string label, string value, string fg, string? autoId = null)
        {
            int i = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, Foreground = Brush("#7E8A9E"), FontSize = 12.4, Margin = new Thickness(0, 0, 10, 5) };
            var v = new TextBlock { Text = value, Foreground = Brush(fg), FontSize = 12.8, TextWrapping = TextWrapping.Wrap, LineHeight = 19.5, Margin = new Thickness(0, 0, 0, 5) };
            if (autoId != null) System.Windows.Automation.AutomationProperties.SetAutomationId(v, autoId);
            Grid.SetRow(l, i); Grid.SetColumn(l, 0);
            Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            grid.Children.Add(l); grid.Children.Add(v);
        }

        var cmpPack = _packs.FirstOrDefault(p => p.File.Equals(idSuffix, StringComparison.OrdinalIgnoreCase)) ?? (_packs.Count > 0 ? _packs[0] : null);
        if (_selected != null && cmpPack != null)
            AddRow("相对当前", ModelCompareService.ComparePackLine(EnsureBaseline(), _selected, _intro, cmpPack, a), "#FFC48A", $"AdviceVsCurrent_{idSuffix}");
        AddRow("显存 / 内存", a.Resource, "#C9D2DE");
        AddRow("预计速度", a.Speed, "#C9D2DE", $"AdviceSpeed_{idSuffix}");
        AddRow("量化质量", a.Quality, "#C9D2DE");
        if (!string.IsNullOrEmpty(a.Tip)) AddRow("提示", a.Tip, "#E3C07A");
        body.Children.Add(grid);
        return body;
    }

    private void RefreshPackRow(PackRow row, bool force = false)
    {
        if (row.Entry == null || _downloader == null) return;
        var e = row.Entry;
        var target = Path.Combine(AppPaths.ModelsDir, ModelDownloader.RepoFolder(e.Repo), e.File);
        var local = FindLocalFile(e.File);
        var task = _downloader.FindTask(target);
        bool installed = local != null || (task != null && task.State == DlState.Done && File.Exists(target));
        if (installed && local == null) { _localFiles[e.File] = target; local = target; }
        long? remote = _downloader.KnownSize(e.Repo, e.File);
        if (remote == null && !installed && _sizesPending.Add(e.Repo))
            _ = FetchSizesAsync(e.Repo);

        row.Installed = installed;
        row.RemoteSize = remote;
        row.LocalPath = installed ? local : null;
        row.Task = installed ? null : task;

        // ----- 副标题
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(e.Note)) parts.Add(e.Note);
        bool fromRecentRepo = (_selected?.Id.StartsWith("hf:", StringComparison.Ordinal) ?? false) || ModelCatalog.IsDynamicRepo(e.Repo);
        string originLabel = fromRecentRepo ? "HF 仓库实测文件" : (e.Official ? "官方目录收录" : "社区补充收录");
        parts.Add(originLabel + " · " + e.Repo);
        if (ModelCatalog.RepoDateLabel(e.Repo) is { Length: > 0 } dateLbl) parts.Add(dateLbl);
        if (remote.HasValue && (string.IsNullOrEmpty(e.Note) || !e.Note.Contains(FmtSize(remote.Value), StringComparison.Ordinal))) parts.Add("大小 " + FmtSize(remote.Value));
        else if (installed && local != null) { try { parts.Add("大小 " + FmtSize(new FileInfo(local).Length)); } catch { } }
        else parts.Add("大小获取中…");
        if (installed)
        {
            parts.Add("✓ 已下载");
            if (ModelUpdateService.HasUpdate(e.File)) parts.Add("↑ HF 上有更新版本（见上方橙色更新卡）");
            if (local != null && _configInUse.Contains(e.File))
            {
                var li = _localModels.FirstOrDefault(x => x.File.Equals(e.File, StringComparison.OrdinalIgnoreCase));
                if (li != null && li.Active) parts.Add($"★ 当前配置在用（{li.ConfigFile} · {li.ConfigAlias}）");
                else if (li != null && li.ConfigAlias.Length > 0) parts.Add($"配置 {li.ConfigAlias} 引用");
                else parts.Add("有配置引用");
            }
        }
        var sub = string.Join("  ·  ", parts);
        if (sub != row.SubSig) { row.SubSig = sub; row.SubText.Text = sub; }

        // ----- 动作按钮
        string actKey = installed ? (ModelUpdateService.HasUpdate(e.File) ? "update" : "installed")
            : task == null || task.State is DlState.Canceled or DlState.Done ? "none"
            : task.State switch { DlState.Running => "running", DlState.Paused => "paused", DlState.Error => "error", DlState.Queued => "queued", _ => "none" };
        if (force || actKey != row.ActSig)
        {
            row.ActSig = actKey;
            row.Actions.Children.Clear();
            AddAdviceButton(row);
            switch (actKey)
            {
                case "none": AddAction(row, "下载", "download", primary: true); break;
                case "running": AddAction(row, "暂停", "pause", primary: false); AddAction(row, "取消", "cancel", primary: false, ghost: true); break;
                case "paused": AddAction(row, "继续", "resume", primary: true); AddAction(row, "取消", "cancel", primary: false, ghost: true); break;
                case "queued": AddAction(row, "取消", "cancel", primary: false, ghost: true); break;
                case "error": AddAction(row, "重试", "retry", primary: true); AddAction(row, "取消", "cancel", primary: false, ghost: true); break;
                case "installed": AddAction(row, "打开位置", "open", primary: false, ghost: true); AddAction(row, "删除", "delete", primary: false, ghost: true); break;
                case "update": AddAction(row, "↓ 下载更新版本", "update", primary: true); AddAction(row, "打开位置", "open", primary: false, ghost: true); AddAction(row, "删除", "delete", primary: false, ghost: true); break;
            }
        }

        // ----- 进度
        if (!installed && task != null && actKey is "running" or "paused" or "error" or "queued")
        {
            row.ProgPanel.Visibility = Visibility.Visible;
            row.Bar.Value = task.Fraction * 100;
            string totalStr = task.Total > 0 ? FmtSize(task.Total) : "?";
            string line;
            switch (task.State)
            {
                case DlState.Running:
                    line = $"{FmtSize(task.Done)} / {totalStr} · {task.Fraction * 100:F0}% · {FmtSpeed(task.SpeedBps)}";
                    var eta = task.EtaSeconds;
                    if (eta >= 0) line += " · 剩余 " + FmtEta(eta);
                    break;
                case DlState.Paused:
                    line = $"已暂停 · {FmtSize(task.Done)} / {totalStr} · {task.Fraction * 100:F0}%";
                    break;
                case DlState.Error:
                    line = $"已停止于 {FmtSize(task.Done)} / {totalStr} · {task.Fraction * 100:F0}%";
                    break;
                default:
                    line = "准备中…";
                    break;
            }
            if (row.ProgText.Text != line) row.ProgText.Text = line;
            bool showErr = task.State == DlState.Error && !string.IsNullOrEmpty(task.Error);
            row.ErrText.Visibility = showErr ? Visibility.Visible : Visibility.Collapsed;
            if (showErr && row.ErrText.Text != "错误：" + task.Error) row.ErrText.Text = "错误：" + task.Error;
        }
        else
        {
            row.ProgPanel.Visibility = Visibility.Collapsed;
            row.ErrText.Visibility = Visibility.Collapsed;
        }
    }

    private async Task FetchSizesAsync(string repo)
    {
        try { await _downloader.EnsureRepoSizesAsync(repo).ConfigureAwait(true); }
        catch { /* ignore */ }
        _dirty = true;
    }

    private bool EnsureDiskSpace(long need)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ModelsDir);
            var root = Path.GetPathRoot(Path.GetFullPath(AppPaths.ModelsDir)) ?? "D:\\";
            var di = new DriveInfo(root);
            long free = di.AvailableFreeSpace;
            if (free >= need + 256L * 1024 * 1024) return true;
            var r = MessageBox.Show(
                $"磁盘空间可能不足：\n\n需要约 {FmtSize(need)}\n{di.Name.TrimEnd('\\')} 盘剩余 {FmtSize(free)}\n\n仍要开始下载吗？",
                "模型下载", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            return r == MessageBoxResult.Yes;
        }
        catch { return true; }
    }

    private async void OnPackAction(PackRow row, string kind)
    {
        try
        {
            var e = row.Entry;
            switch (kind)
            {
                case "download":
                case "resume":
                case "retry":
                {
                    long need = row.RemoteSize ?? _downloader.KnownSize(e.Repo, e.File) ?? 0;
                    if (need > 0 && !EnsureDiskSpace(need)) return;
                    _downloader.Start(e.Repo, e.File, _selected?.Id ?? "");
                    break;
                }
                case "update":
                {
                    var u = ModelUpdateService.GetUpdateForFile(e.File);
                    if (u == null) break;
                    if (u.DownloadPendingReplace)
                    {
                        bool ok = await _downloader.ApplyPendingUpdateNowAsync(u.LocalPath, u.Repo, u.RemotePath, u.RemoteOid);
                        if (ok) { ScanLocalFiles(); RefreshListBadges(); }
                        RefreshDetailUpdateCard(true);
                    }
                    else
                    {
                        if (!EnsureDiskSpace(u.RemoteSize)) break;
                        _downloader.StartUpdate(u.Repo, u.RemotePath, u.LocalPath, u.RemoteOid);
                        RefreshDetailUpdateCard(true);
                    }
                    break;
                }
                case "pause":
                    if (row.Task != null) _downloader.Pause(row.Task);
                    break;
                case "cancel":
                    if (row.Task != null) await CancelTaskAsync(row.Task);
                    break;
                case "delete":
                    if (row.LocalPath != null && File.Exists(row.LocalPath))
                    {
                        var fi = new FileInfo(row.LocalPath);
                        var modelRoot = Path.GetFullPath(AppPaths.ModelsDir).TrimEnd('\\') + "\\";
                        if (!fi.FullName.StartsWith(modelRoot, StringComparison.OrdinalIgnoreCase)) break; // 只允许删除模型目录里的文件
                        var r = MessageBox.Show(
                            $"删除已下载的模型文件？\n\n{fi.Name}\n{fi.FullName}\n大小 {FmtSize(fi.Length)}\n\n删除后需要重新下载。",
                            "删除模型文件", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                        if (r != MessageBoxResult.Yes) return;
                        try { fi.Delete(); }
                        catch (Exception ex)
                        {
                            MessageBox.Show("删除失败：" + ex.Message + "\n\n如果该文件正被引擎加载，请先在「引擎」页停止引擎。", "删除模型文件", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }
                        ScanLocalFiles();
                        RefreshListBadges();
                    }
                    break;
                case "open":
                    if (row.LocalPath != null && File.Exists(row.LocalPath))
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.LocalPath}\"") { UseShellExecute = false });
                    else
                    {
                        Directory.CreateDirectory(AppPaths.ModelsDir);
                        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.ModelsDir}\"") { UseShellExecute = false });
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("操作失败：" + ex.Message, "模型下载", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshDynamic(true);
        RefreshListBadges();
    }

    private async Task CancelTaskAsync(DownloadTask task)
    {
        var msg = $"取消下载并删除已下载的部分数据？\n\n{task.FileName}\n已下载 {FmtSize(task.Done)}";
        if (MessageBox.Show(msg, "取消下载", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await _downloader.CancelAsync(task);
        ScanLocalFiles();
        RefreshListBadges();
    }

    // ============================================================ 下载任务面板

    private void RefreshTaskPanel()
    {
        if (_downloader == null) return;
        var active = _downloader.Tasks
            .Where(t => t.State is DlState.Running or DlState.Paused or DlState.Error or DlState.Queued)
            .OrderBy(t => t.State == DlState.Running ? 0 : 1)
            .ToList();
        if (active.Count == 0)
        {
            TasksCard.Visibility = Visibility.Collapsed;
            if (_taskRows.Count > 0) { _taskRows.Clear(); TaskRows.Children.Clear(); _taskSig = ""; }
            return;
        }
        TasksCard.Visibility = Visibility.Visible;
        int running = active.Count(t => t.State == DlState.Running);
        double totalSpeed = active.Where(t => t.State == DlState.Running).Sum(t => t.SpeedBps);
        TasksSummary.Text = $"{active.Count} 个任务 · {running} 个下载中 · 总速度 {FmtSpeed(totalSpeed)}";
        var sig = string.Join(";", active.Select(t => $"{t.GetHashCode()}:{(int)t.State}"));
        if (sig != _taskSig)
        {
            _taskSig = sig;
            _taskRows.Clear();
            TaskRows.Children.Clear();
            foreach (var t in active)
            {
                var ui = BuildTaskRow(t);
                _taskRows.Add(ui);
                TaskRows.Children.Add(ui.Root);
            }
        }
        foreach (var ui in _taskRows) UpdateTaskRow(ui);
    }

    private TaskRowUi BuildTaskRow(DownloadTask t)
    {
        var ui = new TaskRowUi { Task = t };
        var root = new Border
        {
            Background = Brush("#10151D"),
            BorderBrush = Brush("#1E2632"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(12, 9, 8, 9),
            Margin = new Thickness(0, 8, 0, 0),
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        ui.StateText = new TextBlock { Style = (Style)FindResource("Faint"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0) };
        DockPanel.SetDock(ui.StateText, Dock.Right);
        head.Children.Add(ui.StateText);
        head.Children.Add(new TextBlock
        {
            Text = t.FileName,
            FontFamily = MarkdownView.MonoFont,
            FontSize = 12.2,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brush("#E8EDF3"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        left.Children.Add(head);
        ui.Bar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100 };
        left.Children.Add(ui.Bar);
        ui.Info = new TextBlock { Style = (Style)FindResource("Faint"), Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
        left.Children.Add(ui.Info);
        grid.Children.Add(left);

        var act = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(act, 1);
        Button Make(string text, bool primary, Action click)
        {
            var b = new Button
            {
                Content = text,
                FontSize = 12,
                Padding = new Thickness(11, 4, 11, 4),
                Margin = new Thickness(6, 0, 0, 0),
                Style = (Style)FindResource(primary ? "BtnPrimary" : "BtnGhost"),
            };
            b.Click += (_, _) => click();
            System.Windows.Automation.AutomationProperties.SetAutomationId(b, $"TaskBtn_{text}_{t.FileName}");
            return b;
        }
        var task = t;
        if (t.State == DlState.Running) act.Children.Add(Make("暂停", false, () => { _downloader.Pause(task); _dirty = true; }));
        else if (t.State is DlState.Paused or DlState.Error) act.Children.Add(Make(t.State == DlState.Error ? "重试" : "继续", true, () => { _downloader.Resume(task); _taskSig = ""; _dirty = true; }));
        if (t.State is not (DlState.Queued or DlState.Done)) act.Children.Add(Make("取消", false, async () => { await CancelTaskAsync(task); RefreshDynamic(true); }));
        grid.Children.Add(act);

        root.Child = grid;
        ui.Root = root;
        return ui;
    }

    private static void UpdateTaskRow(TaskRowUi ui)
    {
        var t = ui.Task;
        ui.Bar.Value = t.Fraction * 100;
        string totalStr = t.Total > 0 ? FmtSize(t.Total) : "?";
        string state, info;
        switch (t.State)
        {
            case DlState.Running:
                state = $"下载中 {t.Fraction * 100:F0}%";
                var eta = t.EtaSeconds;
                info = $"{FmtSize(t.Done)} / {totalStr} · {FmtSpeed(t.SpeedBps)}" + (eta >= 0 ? " · 剩余 " + FmtEta(eta) : "");
                break;
            case DlState.Paused:
                state = "已暂停";
                info = $"{FmtSize(t.Done)} / {totalStr} · {t.Fraction * 100:F0}% · 点「继续」从断点续传";
                break;
            case DlState.Error:
                state = "已中断";
                info = (string.IsNullOrEmpty(t.Error) ? "下载失败" : t.Error) + $" · 已下载 {FmtSize(t.Done)}";
                break;
            default:
                state = "准备中";
                info = "";
                break;
        }
        if (ui.StateText.Text != state) ui.StateText.Text = state;
        if (ui.Info.Text != info) ui.Info.Text = info;
    }

    // ============================================================ 动态刷新

    private void RefreshDynamic(bool force = false)
    {
        if (!IsVisible) { _dirty = true; return; }
        foreach (var row in _packRows) RefreshPackRow(row, force);
        RefreshTaskPanel();
        RefreshDirInfo();
        RecomputeAdvisor();
        UpdateModelUpdateBanner();
        RefreshDetailUpdateCard(force);
    }

    // ============================================================ HF 模型更新提示与下载更新

    private string UpdateSetSig()
    {
        var items = ModelUpdateService.Current.Items;
        return string.Join("|", items.OrderBy(x => x.FileName).Select(x => x.FileName + ":" + x.RemoteOid + ":" + x.DownloadPendingReplace));
    }

    private void OnModelUpdatesChanged()
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateModelUpdateBanner();
                RefreshDetailUpdateCard();
                foreach (var row in _packRows) RefreshPackRow(row, false);
                string sig = UpdateSetSig();
                if (sig != _updatesSig)
                {
                    _updatesSig = sig;
                    RefreshListBadges();
                }
            }));
        }
        catch { }
    }

    private void UpdateModelUpdateBanner()
    {
        if (ModelUpdateBanner == null) return;
        try
        {
            var s = ModelUpdateService.Current;
            bool checking = ModelUpdateService.IsChecking;
            BannerCheckBtn.IsEnabled = !checking;
            BannerCheckBtn.Content = checking ? "检查中…" : "检查更新";
            DetailModelCheckBtn.IsEnabled = !checking;
            DetailModelCheckBtn.Content = checking ? "正在检查…" : "重新检查更新";
            ModelUpdateStatusText.Text = checking
                ? "正在联网检查本机已下载模型是否有新版…"
                : (s.CheckedAt == default
                    ? "模型更新检测：启动后自动检查一次，此后每小时自动检查"
                    : $"HF 更新检测：{s.CheckedAt.ToLocalTime():MM-dd HH:mm} 检查 · {s.StatusText}");

            if (s.Items.Count == 0)
            {
                ModelUpdateBanner.Visibility = Visibility.Collapsed;
                return;
            }
            ModelUpdateBanner.Visibility = Visibility.Visible;
            ModelUpdateBannerHead.Text = $"↑ {s.Items.Count} 个已下载模型有新版本";
            var first = s.Items[0];
            string more = s.Items.Count > 1 ? $" 等 {s.Items.Count} 个文件" : "";
            ModelUpdateBannerSub.Text = first.FileName + more + " 在 Hugging Face 上已有新版本权重。点下方按钮一键定位并下载更新。";
        }
        catch { }
    }

    private List<ModelFileUpdateItem> CurrentModelUpdates()
    {
        var all = ModelUpdateService.Current.Items;
        if (_selected == null || all.Count == 0) return new List<ModelFileUpdateItem>();
        if (_selected.Id.StartsWith("local:", StringComparison.Ordinal))
        {
            string fn = _selected.Id["local:".Length..];
            return all.Where(u => u.FileName.Equals(fn, StringComparison.OrdinalIgnoreCase) ||
                                  Path.GetFileName(u.LocalPath).Equals(fn, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var packFiles = new HashSet<string>(_packs.Select(p => Path.GetFileName(p.File)), StringComparer.OrdinalIgnoreCase);
        string repo = _selected.Repo ?? "";
        return all.Where(u =>
            (!string.IsNullOrEmpty(repo) && u.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase)) ||
            packFiles.Contains(u.FileName)).GroupBy(u => u.FileName, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
    }

    private void RefreshDetailUpdateCard(bool force = false)
    {
        if (ModelUpdateCard == null) return;
        if (_selected == null || DetailPanel.Visibility != Visibility.Visible)
        {
            ModelUpdateCard.Visibility = Visibility.Collapsed;
            return;
        }
        var list = CurrentModelUpdates();
        if (list.Count == 0)
        {
            ModelUpdateCard.Visibility = Visibility.Collapsed;
            _updateCardSig = "";
            return;
        }

        // 签名只包含结构状态（不包含实时进度百分比），避免下载中重建按钮导致点不动
        string sig = string.Join("|", list.Select(u =>
        {
            var ut = _downloader?.FindUpdateTask(u.LocalPath);
            string st = ut == null ? "none" : ut.State.ToString();
            return $"{u.FileName}:{u.RemoteOid}:{st}:{u.DownloadPendingReplace}:{u.SummaryStatus}:{(u.SummaryZh?.Length ?? 0)}:{u.ReadmeNotesEn.Length}:{u.RecentCommitsText.Length}";
        }));

        if (force || sig != _updateCardSig)
        {
            _updateCardSig = sig;
            ModelUpdateCard.Visibility = Visibility.Visible;
            ModelUpdateItemsPanel.Children.Clear();
            _updateProgRefs.Clear();
            ModelUpdateCardSub.Text = $"检测到你已下载的 {list.Count} 个模型文件在 Hugging Face 上发布了新版本。可直接下载更新版本，下载完成后替换旧文件：";

            foreach (var u in list)
            {
                var card = new Border
                {
                    Background = Brush("#160F05"),
                    BorderBrush = Brush("#5C3D15"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 8, 0, 0),
                };
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock
                {
                    Text = u.FileName,
                    FontFamily = MarkdownView.MonoFont,
                    FontSize = 13.2,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brush("#FFF1DC"),
                    TextWrapping = TextWrapping.Wrap,
                });
                string sizeLine = u.RemoteSize != u.LocalSize && u.RemoteSize > 0
                    ? $"大小变化：{FmtSize(u.LocalSize)} → {FmtSize(u.RemoteSize)}"
                    : $"大小不变（{FmtSize(u.LocalSize)}，权重内容已重新构建）";
                sp.Children.Add(new TextBlock
                {
                    Text = $"{u.Reason}\n{sizeLine}\n远程最后提交：{u.RemoteTimeText}   ·   本地下载时间：{u.LocalTimeText}\n来源仓库：{u.Repo}",
                    Foreground = Brush("#E3CFAF"),
                    FontSize = 12.2,
                    LineHeight = 19,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                });
                if (!string.IsNullOrWhiteSpace(u.RemoteCommitTitle))
                {
                    sp.Children.Add(new TextBlock
                    {
                        Text = "最新提交标题：" + u.RemoteCommitTitle + (u.CommitSha.Length >= 7 ? $"（commit {u.CommitSha[..7]}）" : ""),
                        Foreground = Brush("#FFB020"),
                        FontSize = 12.2,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 4, 0, 0),
                    });
                }

                // ---- 这次更新改了什么：中文解读（本机模型总结） ----
                sp.Children.Add(new TextBlock
                {
                    Text = "这次更新改了什么（中文解读）：",
                    Foreground = Brush("#FFB020"),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12.6,
                    Margin = new Thickness(0, 10, 0, 0),
                });
                bool summarizing = ModelUpdateService.IsSummarizing(u.FileName);
                sp.Children.Add(new TextBlock
                {
                    Text = !string.IsNullOrWhiteSpace(u.SummaryZh)
                        ? u.SummaryZh
                        : (summarizing && string.IsNullOrEmpty(u.SummaryStatus) ? "正在由本机模型生成中文解读…" : u.SummaryStatus),
                    Foreground = !string.IsNullOrWhiteSpace(u.SummaryZh) ? Brush("#FFF3DC") : Brush("#CDB894"),
                    FontSize = 12.8,
                    LineHeight = 20.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                });

                // ---- 作者更新日志与提交正文（完整原文，默认直接展开显示） ----
                var notesSb = new System.Text.StringBuilder();
                if (!string.IsNullOrWhiteSpace(u.CommitBody))
                {
                    notesSb.AppendLine("【权重提交正文】");
                    notesSb.AppendLine(u.CommitBody.Trim());
                }
                if (!string.IsNullOrWhiteSpace(u.RecentCommitsText))
                {
                    if (notesSb.Length > 0) notesSb.AppendLine();
                    notesSb.AppendLine("【本地下载之后作者的提交记录】");
                    notesSb.AppendLine(u.RecentCommitsText.Trim());
                }
                if (!string.IsNullOrWhiteSpace(u.ReadmeNotesEn))
                {
                    if (notesSb.Length > 0) notesSb.AppendLine();
                    notesSb.AppendLine(u.ReadmeNotesEn.Trim());
                }
                string origNotes = notesSb.Length > 0
                    ? notesSb.ToString().Trim()
                    : "（作者在提交中未附详细文字说明，可点击下方「在 HF 查看更新详情」查看仓库完整提交与讨论。）";

                sp.Children.Add(new TextBlock
                {
                    Text = "作者更新日志 / 提交说明（原文）：",
                    Foreground = Brush("#E2C38B"),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12.3,
                    Margin = new Thickness(0, 11, 0, 0),
                });
                sp.Children.Add(new Border
                {
                    Background = Brush("#0E0903"),
                    BorderBrush = Brush("#4A3214"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(11, 8, 11, 8),
                    Margin = new Thickness(0, 4, 0, 0),
                    Child = new TextBlock
                    {
                        Text = origNotes,
                        Foreground = Brush("#D9CEBB"),
                        FontSize = 12,
                        LineHeight = 18.5,
                        TextWrapping = TextWrapping.Wrap,
                    },
                });

                var utask = _downloader?.FindUpdateTask(u.LocalPath);
                if (utask != null)
                {
                    var bar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, Value = utask.Fraction * 100, Margin = new Thickness(0, 10, 0, 4) };
                    var txt = new TextBlock { FontSize = 12, Foreground = Brush("#F5DDB8") };
                    sp.Children.Add(bar);
                    sp.Children.Add(txt);
                    _updateProgRefs.Add((bar, txt, u.LocalPath));

                    var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 9, 0, 0) };
                    if (utask.State == DlState.Running)
                        btnRow.Children.Add(MakeUpdBtn("暂停更新下载", () => _downloader.Pause(utask)));
                    else if (utask.State is DlState.Paused or DlState.Error)
                        btnRow.Children.Add(MakeUpdBtn("继续下载", () => _downloader.Resume(utask), primary: true));
                    btnRow.Children.Add(MakeUpdBtn("取消更新", async () => { await _downloader.CancelAsync(utask); RefreshDetailUpdateCard(true); }, ghost: true));
                    sp.Children.Add(btnRow);
                    UpdateOneUpdateProg(txt, bar, utask);
                }
                else
                {
                    var btnRow = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
                    if (u.DownloadPendingReplace)
                    {
                        sp.Children.Add(new TextBlock { Text = "新版已下载完成，等待替换旧文件。", Foreground = Brush("#FFB020"), FontSize = 12.3, Margin = new Thickness(0, 8, 0, 0) });
                        btnRow.Children.Add(MakeUpdBtn("立即替换已下载新版", async () =>
                        {
                            bool ok = await _downloader.ApplyPendingUpdateNowAsync(u.LocalPath, u.Repo, u.RemotePath, u.RemoteOid);
                            if (ok) { ScanLocalFiles(); RefreshListBadges(); }
                            RefreshDetailUpdateCard(true);
                        }, primary: true));
                    }
                    else
                    {
                        btnRow.Children.Add(MakeUpdBtn("↓ 下载更新版本", async () =>
                        {
                            if (!EnsureDiskSpace(u.RemoteSize)) return;
                            _downloader.StartUpdate(u.Repo, u.RemotePath, u.LocalPath, u.RemoteOid);
                            RefreshDetailUpdateCard(true);
                        }, primary: true, tag: "DownloadModelUpdate_" + u.FileName));
                    }
                    btnRow.Children.Add(MakeUpdBtn("打开文件位置", () =>
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{u.LocalPath}\"") { UseShellExecute = false }); } catch { }
                    }, ghost: true));
                    btnRow.Children.Add(MakeUpdBtn("生成中文说明", async () =>
                    {
                        await ModelUpdateService.RegenerateSummaryAsync(u.FileName);
                    }, primary: false));
                    btnRow.Children.Add(MakeUpdBtn("在 HF 查看更新详情 ↗", () =>
                    {
                        string url = !string.IsNullOrEmpty(u.WebUrl) ? u.WebUrl : $"https://huggingface.co/{u.Repo}";
                        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                    }, ghost: true));
                    btnRow.Children.Add(MakeUpdBtn("忽略本次更新", () =>
                    {
                        var r = MessageBox.Show($"本次忽略 {u.FileName} 的这个更新版本（{u.RemoteTimeText} 的提交）？\n\n以后远程再次发布新提交时仍会正常提醒。", "忽略本次模型更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (r == MessageBoxResult.Yes) ModelUpdateService.IgnoreCurrentVersion(u.FileName);
                    }, ghost: true));
                    sp.Children.Add(btnRow);
                }

                card.Child = sp;
                ModelUpdateItemsPanel.Children.Add(card);
            }
        }

        ModelUpdateCard.Visibility = Visibility.Visible;
        // 无结构变化时只刷新进行中的进度条数值
        foreach (var (bar, txt, localPath) in _updateProgRefs)
        {
            var ut = _downloader?.FindUpdateTask(localPath);
            if (ut != null) UpdateOneUpdateProg(txt, bar, ut);
        }
    }

    private static void UpdateOneUpdateProg(TextBlock txt, ProgressBar bar, DownloadTask ut)
    {
        bar.Value = ut.Fraction * 100;
        string st = ut.State switch
        {
            DlState.Running => "正在下载更新包",
            DlState.Paused => "已暂停",
            DlState.Error => "下载中断（可点继续断点续传）",
            DlState.Queued => "排队中",
            _ => "处理中",
        };
        string totalStr = ut.Total > 0 ? FmtSize(ut.Total) : "?";
        string line = $"{st} · {FmtSize(ut.Done)} / {totalStr} · {ut.Fraction * 100:F1}%";
        if (ut.State == DlState.Running)
        {
            line += " · " + FmtSpeed(ut.SpeedBps);
            if (ut.EtaSeconds >= 0) line += " · 剩余 " + FmtEta(ut.EtaSeconds);
        }
        if (ut.State == DlState.Error && !string.IsNullOrEmpty(ut.Error)) line += "\n" + ut.Error;
        txt.Text = line;
    }

    private Button MakeUpdBtn(string text, Func<Task> act, bool primary = false, bool ghost = false, string? tag = null)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12.3,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Padding = new Thickness(13, 5, 13, 5),
            Margin = new Thickness(0, 0, 8, 6),
            Cursor = Cursors.Hand,
        };
        if (primary)
        {
            b.Background = Brush("#FFB020");
            b.Foreground = Brush("#1A1206");
            b.BorderBrush = Brush("#D29922");
            b.BorderThickness = new Thickness(1);
        }
        else
        {
            b.Style = (Style)FindResource(ghost ? "BtnGhost" : "Btn");
            b.Foreground = Brush("#F5DDB8");
            b.Background = Brush("#2C1E0D");
            b.BorderBrush = Brush("#6E4B1C");
        }
        if (tag != null) System.Windows.Automation.AutomationProperties.SetAutomationId(b, tag);
        b.Click += async (_, _) => { try { await act(); } catch (Exception ex) { MessageBox.Show("操作失败：" + ex.Message, "模型更新"); } };
        return b;
    }

    private Button MakeUpdBtn(string text, Action act, bool primary = false, bool ghost = false) =>
        MakeUpdBtn(text, () => { act(); return Task.CompletedTask; }, primary, ghost);

    private void BannerViewUpdates_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in ModeComboBox.Items)
        {
            if (item is ComboBoxItem cbi && (cbi.Tag as string) == "installed")
            { ModeComboBox.SelectedItem = cbi; break; }
        }
        ScanLocalFiles();
        RefreshListBadges(selectFirst: false);

        var upd0 = ModelUpdateService.Current.Items.FirstOrDefault();
        if (upd0 == null) return;
        ModelItem? target = null;
        foreach (var obj in ModelList.Items)
        {
            if (obj is not ModelItem mi) continue;
            string fid = mi.Model.Id.StartsWith("local:", StringComparison.Ordinal) ? mi.Model.Id["local:".Length..] : "";
            if (fid.Equals(upd0.FileName, StringComparison.OrdinalIgnoreCase)) { target = mi; break; }
            if (ModelCatalog.GetPacks(mi.Model).Any(p => Path.GetFileName(p.File).Equals(upd0.FileName, StringComparison.OrdinalIgnoreCase)))
            { target ??= mi; }
        }
        if (target != null)
        {
            _suppressSel = true;
            ModelList.SelectedItem = target;
            _suppressSel = false;
            ShowModel(target.Model);
        }
        // 详情更新卡位于详情页顶部，确保滚动条回到顶部让用户第一眼看到
        DetailScroll.ScrollToTop();
    }

    private async void BannerCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdateModelUpdateBanner();
        await ModelUpdateService.CheckAsync(true);
        UpdateModelUpdateBanner();
        RefreshDetailUpdateCard(true);
    }

    private void RefreshDirInfo()
    {
        if ((DateTime.Now - _lastDirInfo).TotalSeconds < 4) return;
        _lastDirInfo = DateTime.Now;
        DirText.Text = "下载到 " + AppPaths.ModelsDir;
        try
        {
            Directory.CreateDirectory(AppPaths.ModelsDir);
            var root = Path.GetPathRoot(Path.GetFullPath(AppPaths.ModelsDir)) ?? "D:\\";
            var di = new DriveInfo(root);
            DirFreeText.Text = $"{di.Name.TrimEnd('\\')} 盘剩余 {FmtSize(di.AvailableFreeSpace)}";
        }
        catch { DirFreeText.Text = ""; }
    }

    // ============================================================ 目录 / 文档

    private void RefreshCatalog_Click(object sender, RoutedEventArgs e)
    {
        TriggerManualRefresh();
    }

    private async Task RefreshCatalogOnlineSafeAsync(bool restart = false)
    {
        if (_catalogLoading && !restart) return;
        if (_catalogLoading && restart) return; // 目录接口本身最多约 40 秒，避免并发重复拉
        _catalogLoading = true;
        UpdateRefreshBtn();
        try
        {
            var list = await _downloader.RefreshCatalogOnlineAsync().ConfigureAwait(true);
            if (list is { Count: > 0 })
            {
                _all = list;
                _fromOnlineCache = true;
                UpdateCatalogTooltip();
                RefreshListBadges();
                RefreshDynamic(true);
                _ = PrefetchSizesAsync();
            }
            else
            {
                MessageBox.Show("无法从官方仓库获取最新模型目录（网络不可用或超时）。\n当前显示的是" + (_fromOnlineCache ? "上次在线缓存的目录。" : "引擎自带的本地目录。"),
                    "模型目录", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("刷新目录失败：" + ex.Message, "模型目录", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _catalogLoading = false;
            UpdateRefreshBtn();
        }
    }

    private void OpenModelsDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ModelsDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.ModelsDir}\"") { UseShellExecute = false });
        }
        catch { }
    }

    private void DetailTab_Changed(object sender, RoutedEventArgs e) => ShowDocTab();

    private void ShowDocTab()
    {
        if (_selected == null || DetailPanel.Visibility != Visibility.Visible) return;
        bool card = TabCard.IsChecked == true;
        if (card)
        {
            if (_cardText != null)
            {
                _cardEl ??= MarkdownView.Build(CleanCard(_cardText));
                DocHost.Content = _cardEl;
                DocStatus.Text = "来自 Hugging Face 模型卡 · 已缓存";
            }
            else if (_cardErr != null)
            {
                DocHost.Content = MakeInfoText("无法加载模型卡：" + _cardErr);
                DocStatus.Text = "";
            }
            else
            {
                DocHost.Content = MakeInfoText("正在加载 Hugging Face 模型卡…");
                DocStatus.Text = "加载中…";
            }
        }
        else
        {
            if (_guideText != null)
            {
                _guideEl ??= MarkdownView.Build(_guideText);
                DocHost.Content = _guideEl;
                DocStatus.Text = "引擎自带 docs/models 官方指南（英文）";
            }
            else if (_guideErr != null)
            {
                DocHost.Content = MakeInfoText("无法加载官方指南：" + _guideErr);
                DocStatus.Text = "";
            }
            else
            {
                DocHost.Content = MakeInfoText("正在加载 Basalt 官方指南…");
                DocStatus.Text = "加载中…";
            }
        }
    }

    private async Task LoadCardAsync(CatalogModel m, int req)
    {
        if (string.IsNullOrEmpty(m.Repo))
        {
            _cardLoaded = true; _cardErr = "该模型没有关联的 Hugging Face 仓库";
            if (req == _reqId && TabCard.IsChecked == true) ShowDocTab();
            return;
        }
        string? text = null, err = null;
        try { (text, err) = await _downloader.GetReadmeAsync(m.Repo).ConfigureAwait(true); }
        catch (Exception ex) { err = ex.Message; }
        if (req != _reqId) return;
        _cardLoaded = true; _cardText = text; _cardErr = err; _cardEl = null;
        if (TabCard.IsChecked == true) ShowDocTab();
        HandleReadmeForZhIntro(m, req, text, err);
    }

    // ================= 基于 README 原文的深度中文介绍 + 全文译版 =================

    private void HandleReadmeForZhIntro(CatalogModel m, int req, string? text, string? err)
    {
        if (string.IsNullOrEmpty(m.Repo) || ZhCard == null) return;
        if (req != _reqId || !string.Equals(_zhRepoKey, m.Repo, StringComparison.OrdinalIgnoreCase)) return;

        if (string.IsNullOrWhiteSpace(text))
        {
            ZhStatus.Text = "未获取到 README 原文：" + (string.IsNullOrWhiteSpace(err) ? "该仓库可能未提供 README 文件" : err);
            if (m.Id.StartsWith("hf:", StringComparison.OrdinalIgnoreCase))
            {
                DetailSummary.Text = "未能读取该仓库的 Hugging Face 模型卡（README）原文（" + (string.IsNullOrWhiteSpace(err) ? "仓库可能无 README 或镜像请求失败" : err) + "）。为了不误导你，这里不再输出按名称猜测的模板介绍；请点右上角「在 Hugging Face 查看」直接核实原仓库。";
            }
            return;
        }

        _zhReadme = text;
        bool isRecentDynamic = m.Id.StartsWith("hf:", StringComparison.OrdinalIgnoreCase);
        if (isRecentDynamic)
        {
            try
            {
                var recent = _modeItems.Values.SelectMany(x => x).Concat(_recentModels).FirstOrDefault(r => string.Equals(r.Repo, m.Repo, StringComparison.OrdinalIgnoreCase));
                var analysis = ModelCardAnalysisService.Analyze(m.Repo, text, m, recent, App.Server?.Version ?? "", _machine, _intro);
                var newIntro = ModelCardAnalysisService.ApplyToCatalogModel(m, _intro, analysis);
                ModelCatalog.DynamicIntros[m.Id] = newIntro;
                _intro = newIntro;
                DetailTagline.Text = newIntro.Tagline;
                DetailSummary.Text = newIntro.Summary;
                HighlightPanel.Children.Clear();
                foreach (var h in newIntro.Highlights) HighlightPanel.Children.Add(BuildBullet(h));
                HighlightCard.Visibility = newIntro.Highlights.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                DetailNote.Text = newIntro.Note;
                NoteCard.Visibility = string.IsNullOrWhiteSpace(newIntro.Note) ? Visibility.Collapsed : Visibility.Visible;
                BuildChips(m);
                RenderComparison();
            }
            catch (Exception ex)
            {
                ZhStatus.Text = "模型卡本地解析出现异常（不影响下方原文）：" + ex.Message;
            }
        }

        if (_zhCts == null) return;
        var token = _zhCts.Token;
        int runId = ++_zhRunId;
        _ = RunZhTranslationSafeAsync(m.Repo, text, allowBusy: false, req, runId, token);
    }

    private async Task RunZhTranslationSafeAsync(string repo, string readme, bool allowBusy, int req, int runId, CancellationToken token)
    {
        try
        {
            await ModelCardTranslator.RunTranslationAsync(repo, readme, allowBusy,
                (md, status, done, total, all) =>
                {
                    return Dispatcher.InvokeAsync(() =>
                    {
                        if (token.IsCancellationRequested || runId != _zhRunId || req != _reqId ||
                            !string.Equals(_zhRepoKey, repo, StringComparison.OrdinalIgnoreCase)) return;
                        ZhHost.Content = string.IsNullOrWhiteSpace(md) ? null : MarkdownView.Build(md);
                        ZhStatus.Text = status;
                        TranslateZhBtn.Content = done > 0 && !all ? $"立即翻译剩余（{done}/{total}）" : "立即翻译全文";
                        TranslateZhBtn.IsEnabled = true;
                    }).Task;
                }, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                ZhStatus.Text = "翻译任务异常中断（已完成的段落已缓存）：" + ex.Message + " 可点击按钮重试。";
        }
    }

    private void TranslateZhNow_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_zhRepoKey) || string.IsNullOrEmpty(_zhReadme) || _selected == null) return;
        _zhCts?.Cancel();
        _zhCts?.Dispose();
        _zhCts = new CancellationTokenSource();
        int runId = ++_zhRunId;
        TranslateZhBtn.IsEnabled = false;
        ZhStatus.Text = "手动模式：开始逐段翻译模型卡（已缓存的段落直接复用，不重复翻译）…";
        _ = RunZhTranslationSafeAsync(_zhRepoKey, _zhReadme, allowBusy: true, _reqId, runId, _zhCts.Token);
    }

    private async Task LoadGuideAsync(CatalogModel m, int req)
    {
        if (string.IsNullOrEmpty(m.Guide))
        {
            _guideLoaded = true; _guideErr = "该模型没有官方指南";
            if (req == _reqId && TabGuide.IsChecked == true) ShowDocTab();
            return;
        }
        string? text = null, err = null;
        try { (text, err) = await _downloader.GetGuideAsync(m.Guide).ConfigureAwait(true); }
        catch (Exception ex) { err = ex.Message; }
        if (req != _reqId) return;
        _guideLoaded = true; _guideText = text; _guideErr = err; _guideEl = null;
        if (TabGuide.IsChecked == true) ShowDocTab();
    }

    private static readonly Regex ReBadgeLink = new(@"\[!\[[^\]]*\]\([^)]*\)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex ReImage = new(@"!\[[^\]]*\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex ReHtmlTag = new(@"</?[a-zA-Z][^>]*>", RegexOptions.Compiled);
    private static readonly Regex ReBlank = new(@"\n{3,}", RegexOptions.Compiled);

    /// <summary>去掉模型卡里的徽章图片、HTML 标签与 YAML 头，保留可读的 Markdown。</summary>
    private static string CleanCard(string md)
    {
        md = md.Replace("\r\n", "\n").Replace('\r', '\n');
        var fm = Regex.Match(md, @"\A---\n.*?\n---\n", RegexOptions.Singleline);
        if (fm.Success) md = md[fm.Length..];
        md = ReBadgeLink.Replace(md, "");
        md = ReImage.Replace(md, "");
        md = ReHtmlTag.Replace(md, "");
        md = md.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&times;", "×").Replace("&rarr;", "→");
        md = ReBlank.Replace(md, "\n\n");
        return md.Trim();
    }
}