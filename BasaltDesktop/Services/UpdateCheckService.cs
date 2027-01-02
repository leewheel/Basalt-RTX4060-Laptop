using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BasaltDesktop.Services;

// ============================================================================
// 1. 上游代码更新检测（严格跟踪 https://github.com/FahadAlAlawi/Basalt-RTX40）
// ============================================================================

public sealed class UpstreamCommitItem
{
    public string Sha { get; set; } = "";
    public string ShortSha => Sha.Length >= 7 ? Sha[..7] : Sha;
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Author { get; set; } = "";
    public DateTimeOffset DateUtc { get; set; }
    public string DateText => DateUtc == DateTimeOffset.MinValue ? "" : DateUtc.ToLocalTime().ToString("MM-dd HH:mm");
}

public sealed class UpstreamStatusSnapshot
{
    public string LocalSha { get; set; } = "";
    public string LocalShortSha => LocalSha.Length >= 7 ? LocalSha[..7] : (LocalSha.Length > 0 ? LocalSha : "未知");
    public string RemoteSha { get; set; } = "";
    public string RemoteShortSha => RemoteSha.Length >= 7 ? RemoteSha[..7] : "";
    public string Branch { get; set; } = "main";
    public int AheadCount { get; set; }
    public bool HasUpdate => AheadCount > 0;
    public string LatestTitle { get; set; } = "";
    public string LatestDateText { get; set; } = "";
    public List<UpstreamCommitItem> RecentNewCommits { get; set; } = new();
    public DateTimeOffset CheckedAt { get; set; }
    public string Error { get; set; } = "";

    public string CheckedText => CheckedAt == default ? "尚未在线检查" : CheckedAt.ToLocalTime().ToString("MM-dd HH:mm:ss") + " 检查";
}

public static class UpstreamUpdateService
{
    public const string RepoOwnerName = "FahadAlAlawi/Basalt-RTX40";
    public const string RepoWebUrl = "https://github.com/FahadAlAlawi/Basalt-RTX40";

    private static readonly object _gate = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static UpstreamStatusSnapshot _current = new();
    private static bool _isChecking;
    private static bool _started;
    private static Timer? _timer;
    private static string? _cachedLocalSha;
    private static DateTimeOffset _localShaFetchedAt;

    public static event Action? Changed;
    public static UpstreamStatusSnapshot Current { get { lock (_gate) return _current; } }
    public static bool IsChecking { get { lock (_gate) return _isChecking; } }

    public static string LocalUpstreamDir
    {
        get
        {
            var cand = Path.Combine(AppPaths.RootDir, "Basalt40-Origin", "Basalt-RTX40");
            if (Directory.Exists(Path.Combine(cand, ".git"))) return cand;
            var fallback = Path.Combine(AppPaths.RootDir, "Basalt-RTX40-upstream");
            if (Directory.Exists(Path.Combine(fallback, ".git"))) return fallback;
            return cand;
        }
    }

    private static string CacheFile => Path.Combine(AppPaths.DataDir, "upstream-status.json");

    static UpstreamUpdateService()
    {
        try
        {
            if (File.Exists(CacheFile))
            {
                var s = JsonSerializer.Deserialize<UpstreamStatusSnapshot>(File.ReadAllText(CacheFile), JsonOpts);
                if (s != null) lock (_gate) _current = s;
            }
        }
        catch { }
    }

    public static void StartAuto()
    {
        if (_started) return;
        _started = true;
        _timer = new Timer(_ => { _ = CheckAsync(false); }, null, TimeSpan.FromSeconds(7), TimeSpan.FromMinutes(30));
    }

    private static void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    public static async Task<UpstreamStatusSnapshot> CheckAsync(bool manual)
    {
        lock (_gate)
        {
            if (_isChecking && !manual) return _current;
            if (_isChecking && manual) return _current;
            _isChecking = true;
        }
        RaiseChanged();
        try
        {
            string localSha = await GetLocalUpstreamShaAsync().ConfigureAwait(false);
            string remoteJson = await FetchGitHubJsonAsync($"/repos/{RepoOwnerName}/commits/{Uri.EscapeDataString("main")}").ConfigureAwait(false);
            using var rdoc = JsonDocument.Parse(remoteJson);
            var root = rdoc.RootElement;
            string remoteSha = root.GetProperty("sha").GetString() ?? "";
            string latestTitle = "", latestDateText = "";
            DateTimeOffset latestDate = DateTimeOffset.MinValue;
            if (root.TryGetProperty("commit", out var ce))
            {
                latestTitle = FirstLine(ce.TryGetProperty("message", out var me) ? me.GetString() ?? "" : "");
                if (ce.TryGetProperty("committer", out var co) && co.TryGetProperty("date", out var de) &&
                    DateTimeOffset.TryParse(de.GetString(), out var dt))
                {
                    latestDate = dt;
                    latestDateText = dt.ToLocalTime().ToString("MM-dd HH:mm");
                }
            }

            var snap = new UpstreamStatusSnapshot
            {
                LocalSha = localSha,
                RemoteSha = remoteSha,
                LatestTitle = latestTitle,
                LatestDateText = latestDateText,
                CheckedAt = DateTimeOffset.Now,
            };

            // 本地基线有效时，用 compare API 精确计算上游领先了多少个我们尚未合并的提交
            if (!string.IsNullOrWhiteSpace(localSha) && localSha.Length == 40)
            {
                try
                {
                    string cmpJson = await FetchGitHubJsonAsync($"/repos/{RepoOwnerName}/compare/{localSha}...{remoteSha}").ConfigureAwait(false);
                    using var cdoc = JsonDocument.Parse(cmpJson);
                    var croot = cdoc.RootElement;
                    if (croot.TryGetProperty("ahead_by", out var ab) && ab.ValueKind == JsonValueKind.Number)
                        snap.AheadCount = ab.GetInt32();
                    if (croot.TryGetProperty("commits", out var carr) && carr.ValueKind == JsonValueKind.Array)
                    {
                        var list = new List<UpstreamCommitItem>();
                        foreach (var item in carr.EnumerateArray())
                        {
                            string sha = item.TryGetProperty("sha", out var se) ? se.GetString() ?? "" : "";
                            string title = "", body = "";
                            DateTimeOffset d = DateTimeOffset.MinValue;
                            if (item.TryGetProperty("commit", out var ic))
                            {
                                string fullMsg = ic.TryGetProperty("message", out var im) ? im.GetString() ?? "" : "";
                                fullMsg = fullMsg.Replace("\r\n", "\n");
                                title = FirstLine(fullMsg);
                                int nl = fullMsg.IndexOf('\n');
                                if (nl >= 0) body = fullMsg[(nl + 1)..].Trim();
                                if (body.Length > 320) body = body[..320] + "…";
                                if (ic.TryGetProperty("committer", out var ico) && ico.TryGetProperty("date", out var ide) &&
                                    DateTimeOffset.TryParse(ide.GetString(), out var idt)) d = idt;
                            }
                            list.Add(new UpstreamCommitItem { Sha = sha, Title = title, Body = body, DateUtc = d });
                        }
                        // 最新的提交排在最前，最多展示最近 12 条
                        snap.RecentNewCommits = list.OrderByDescending(x => x.DateUtc).Take(12).ToList();
                    }
                }
                catch (Exception ex)
                {
                    // compare 失败（例如本地 sha 不在上游历史中返回 404）：退回用最新 commit 时间与本地 HEAD 比较
                    if (!string.Equals(localSha, remoteSha, StringComparison.OrdinalIgnoreCase))
                    {
                        snap.AheadCount = 1;
                        snap.Error = "提交对比接口受限（" + ModelDownloader.FriendlyError(ex) + "），已按最新提交提示";
                    }
                    else snap.Error = ModelDownloader.FriendlyError(ex);
                }
            }
            else
            {
                // 拿不到本地 git HEAD：若本地没有已知的同步 sha，按远端最新一条提示用户查看（不瞎报数字）
                if (!string.Equals(localSha, remoteSha, StringComparison.OrdinalIgnoreCase))
                {
                    snap.AheadCount = 1;
                    snap.RecentNewCommits.Add(new UpstreamCommitItem { Sha = remoteSha, Title = latestTitle, DateUtc = latestDate });
                }
            }

            lock (_gate) _current = snap;
            try
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                File.WriteAllText(CacheFile, JsonSerializer.Serialize(snap, JsonOpts), new UTF8Encoding(false));
            }
            catch { }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _current.Error = ModelDownloader.FriendlyError(ex);
                _current.CheckedAt = DateTimeOffset.Now;
            }
        }
        finally
        {
            lock (_gate) _isChecking = false;
            RaiseChanged();
        }
        return Current;
    }

    private static string FirstLine(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var line = s.Split('\n')[0].Trim();
        return line.Length > 140 ? line[..140] + "…" : line;
    }

    private static async Task<string> GetLocalUpstreamShaAsync()
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(_cachedLocalSha) && (DateTimeOffset.UtcNow - _localShaFetchedAt).TotalMinutes < 2)
                return _cachedLocalSha;
        }
        string dir = LocalUpstreamDir;
        string sha = "";
        if (Directory.Exists(Path.Combine(dir, ".git")))
        {
            string gitExe = @"C:\Program Files\Git\cmd\git.exe";
            if (!File.Exists(gitExe)) gitExe = "git.exe";
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = gitExe,
                    Arguments = $"-C \"{dir}\" rev-parse HEAD",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                using var p = Process.Start(psi);
                if (p != null)
                {
                    var readTask = p.StandardOutput.ReadToEndAsync();
                    var waitTask = p.WaitForExitAsync();
                    var done = await Task.WhenAny(waitTask, Task.Delay(5000)).ConfigureAwait(false);
                    if (ReferenceEquals(done, waitTask))
                    {
                        string outTxt = await readTask.ConfigureAwait(false);
                        outTxt = outTxt.Trim();
                        if (outTxt.Length == 40) sha = outTxt;
                    }
                    else { try { p.Kill(true); } catch { } }
                }
            }
            catch { }
        }
        if (!string.IsNullOrEmpty(sha))
        {
            lock (_gate) { _cachedLocalSha = sha; _localShaFetchedAt = DateTimeOffset.UtcNow; }
        }
        return sha;
    }

    private static async Task<string> FetchGitHubJsonAsync(string path)
    {
        string url = "https://api.github.com" + path;
        // 先直连（GitHub API 直连通常最快且不消耗代理带宽），失败再走系统代理
        foreach (bool useProxy in new[] { false, true })
        {
            try
            {
                var handler = new SocketsHttpHandler
                {
                    ConnectTimeout = TimeSpan.FromSeconds(8),
                    UseProxy = useProxy,
                    Proxy = useProxy ? null : new WebProxy(),
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                };
                if (!useProxy) handler.UseProxy = false;
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(18) };
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", "BasaltDesktop-UpdateCheck");
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return body;
                // 404 代表本地 commit 不在上游对象库（例如是合并提交或本地独有提交），直接抛出让上层兜底
                throw new HttpRequestException($"GitHub HTTP {(int)resp.StatusCode}");
            }
            catch (HttpRequestException) when (useProxy == false)
            {
                // 直连失败再试系统代理；若 404 也重试一次意义不大，但开销极小
            }
            catch
            {
                if (useProxy) throw;
            }
        }
        throw new HttpRequestException("无法连接 GitHub API");
    }
}

// ============================================================================
// 2. 已下载模型在 Hugging Face 上的更新检测（不读取本地大文件内容，秒级判定）
// ============================================================================

public sealed class ModelFileUpdateItem
{
    public string FileName { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public string Repo { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public long LocalSize { get; set; }
    public long RemoteSize { get; set; }
    public DateTimeOffset LocalWriteUtc { get; set; }
    public DateTimeOffset RemoteCommitUtc { get; set; }
    public string RemoteCommitTitle { get; set; } = "";
    public string CommitSha { get; set; } = "";
    public string CommitBody { get; set; } = "";        // commit message 正文（不含首行标题）
    public string RecentCommitsText { get; set; } = ""; // 本地下载之后该仓库的相关提交列表
    public string ReadmeNotesEn { get; set; } = "";     // README 中官方更新说明段落（纯文本）
    public string SummaryZh { get; set; } = "";         // 由本机模型总结的中文更新说明（缓存）
    public string SummaryStatus { get; set; } = "";     // 中文摘要生成状态提示
    public string WebUrl { get; set; } = "";            // HF 提交或 PR 页面链接
    public string RemoteOid { get; set; } = "";
    public string Reason { get; set; } = "";
    public bool Ignored { get; set; }
    public bool DownloadPendingReplace { get; set; }   // 新版已下到 .new，但旧文件正被占用待替换

    [JsonIgnore]
    public string RemoteTimeText => RemoteCommitUtc == DateTimeOffset.MinValue ? "" : RemoteCommitUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    [JsonIgnore]
    public string LocalTimeText => LocalWriteUtc == DateTimeOffset.MinValue ? "" : LocalWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public sealed class ModelUpdateSnapshot
{
    public List<ModelFileUpdateItem> Items { get; set; } = new();   // 仅包含有更新（或待替换）的条目
    public int CheckedFileCount { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public string StatusText { get; set; } = "尚未检查模型更新";
}

internal sealed class LocalOriginRecord
{
    public string FileName { get; set; } = "";
    public string Repo { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public string Oid { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
    public string IgnoredOid { get; set; } = "";
    public string PendingNewPath { get; set; } = "";
}

public static class ModelUpdateService
{
    private static readonly object _gate = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static ModelUpdateSnapshot _snapshot = new();
    private static Dictionary<string, LocalOriginRecord> _origins = new(StringComparer.OrdinalIgnoreCase);
    private static bool _originsLoaded;
    private static ModelDownloader? _dl;
    private static Func<List<CatalogModel>>? _catalogGetter;
    private static Timer? _timer;
    private static bool _isChecking;
    private static readonly HashSet<string> _summarizingFiles = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, List<string>>? _packSizeIndex;
    private static DateTimeOffset _packSizeIndexBuiltAt = DateTimeOffset.MinValue;

    public static event Action? Changed;
    public static ModelUpdateSnapshot Current { get { lock (_gate) return _snapshot; } }
    public static bool IsChecking { get { lock (_gate) return _isChecking; } }

    private static string OriginManifestPath => Path.Combine(AppPaths.DataDir, "model-origin-manifest.json");
    private static string SnapshotCachePath => Path.Combine(AppPaths.DataDir, "model-update-cache.json");

    public static void Start(ModelDownloader dl, Func<List<CatalogModel>> catalogGetter)
    {
        _dl = dl;
        _catalogGetter = catalogGetter;
        EnsureLoaded();
        _timer?.Dispose();
        // 启动 14 秒后静默检查一次，此后每小时自动检查一次；不阻塞 UI，不读本地权重内容
        _timer = new Timer(_ => { _ = CheckAsync(false); }, null, TimeSpan.FromSeconds(14), TimeSpan.FromHours(1));
    }

    private static void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_originsLoaded) return;
            _originsLoaded = true;
            try
            {
                if (File.Exists(OriginManifestPath))
                    _origins = JsonSerializer.Deserialize<Dictionary<string, LocalOriginRecord>>(File.ReadAllText(OriginManifestPath), JsonOpts)
                               ?? new Dictionary<string, LocalOriginRecord>(StringComparer.OrdinalIgnoreCase);
            }
            catch { _origins = new Dictionary<string, LocalOriginRecord>(StringComparer.OrdinalIgnoreCase); }
            try
            {
                if (File.Exists(SnapshotCachePath))
                {
                    var s = JsonSerializer.Deserialize<ModelUpdateSnapshot>(File.ReadAllText(SnapshotCachePath), JsonOpts);
                    if (s != null) _snapshot = s;
                }
            }
            catch { }
        }
    }

    private static void SaveOriginsLocked()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(OriginManifestPath, JsonSerializer.Serialize(_origins, JsonOpts), new UTF8Encoding(false));
        }
        catch { }
    }

    private static void SaveSnapshotLocked()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(SnapshotCachePath, JsonSerializer.Serialize(_snapshot, JsonOpts), new UTF8Encoding(false));
        }
        catch { }
    }

    private static void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>查询某个文件名是否有已检测到的 HF 更新版本（不触发网络）。</summary>
    public static ModelFileUpdateItem? GetUpdateForFile(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        string fn = Path.GetFileName(fileName.Replace('/', '\\'));
        lock (_gate)
        {
            return _snapshot.Items.FirstOrDefault(i =>
                i.FileName.Equals(fn, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(i.LocalPath).Equals(fn, StringComparison.OrdinalIgnoreCase));
        }
    }

    public static bool IsSummarizing(string fileName)
    {
        lock (_gate) return _summarizingFiles.Contains(Path.GetFileName(fileName));
    }

    public static bool HasUpdate(string fileName) => GetUpdateForFile(fileName) != null;

    /// <summary>记录一次下载完成后来源与版本指纹，保证以后精确比对 LFS oid。</summary>
    public static void RecordOrigin(string localFilePath, string repo, string remotePath, string oid, long size)
    {
        if (string.IsNullOrEmpty(localFilePath) || string.IsNullOrEmpty(repo)) return;
        lock (_gate)
        {
            EnsureLoaded();
            var rec = new LocalOriginRecord
            {
                FileName = Path.GetFileName(localFilePath),
                Repo = repo,
                RemotePath = string.IsNullOrEmpty(remotePath) ? Path.GetFileName(localFilePath) : remotePath,
                Oid = oid,
                Size = size,
                RecordedAtUtc = DateTimeOffset.UtcNow,
            };
            _origins[rec.FileName] = rec;
            SaveOriginsLocked();
            // 若该文件当前在更新列表里，下载完成后先移除（下次 Check 会按新文件状态复核）
            _snapshot.Items.RemoveAll(i => i.FileName.Equals(rec.FileName, StringComparison.OrdinalIgnoreCase));
            SaveSnapshotLocked();
        }
        RaiseChanged();
    }

    private sealed record RemoteFileMeta(string Path, long Size, string LfsOid, DateTimeOffset CommitUtc, string CommitTitle);

    private sealed class CommitHistoryEntry
    {
        public string Sha = "";
        public string Title = "";
        public string Message = "";
        public DateTimeOffset DateUtc;
    }

    public static async Task<ModelUpdateSnapshot> CheckAsync(bool manual)
    {
        if (_dl == null) return Current;
        lock (_gate)
        {
            if (_isChecking) return _snapshot;
            _isChecking = true;
        }
        RaiseChanged();
        try
        {
            EnsureLoaded();
            // 1. 收集本地已下载完成的 .basalt 文件
            var localFiles = new List<FileInfo>();
            if (Directory.Exists(AppPaths.ModelsDir))
            {
                foreach (var p in Directory.EnumerateFiles(AppPaths.ModelsDir, "*.basalt", SearchOption.AllDirectories))
                {
                    if (File.Exists(p + ".download.json")) continue;          // 正在下载/暂停续传
                    if (File.Exists(p + ".new.download.json")) continue;
                    try { localFiles.Add(new FileInfo(p)); } catch { }
                }
            }

            // 2. 把本地文件分组解析到 HF 来源仓库
            var resolved = new List<(FileInfo File, string Repo, string RemotePath)>();
            var unresolved = new List<FileInfo>();
            foreach (var fi in localFiles)
            {
                var r = await ResolveSourceRepoAsync(fi).ConfigureAwait(false);
                if (r.Repo.Length > 0) resolved.Add((fi, r.Repo, r.RemotePath));
                else unresolved.Add(fi);
            }

            // 3. 按仓库分组批量调用 paths-info（拿 LFS sha256、精确大小、该文件最后提交时间）
            var updates = new List<ModelFileUpdateItem>();
            var byRepo = resolved.GroupBy(x => x.Repo, StringComparer.OrdinalIgnoreCase).ToList();
            int okRepos = 0;
            foreach (var grp in byRepo)
            {
                var paths = grp.Select(g => g.RemotePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var metas = await FetchPathsInfoAsync(grp.Key, paths).ConfigureAwait(false);
                if (metas == null || metas.Count == 0) continue;
                okRepos++;

                List<CommitHistoryEntry>? commitHist = null;
                string? readmeNotesCache = null;
                bool readmeFetched = false;

                foreach (var item in grp)
                {
                    var meta = metas.FirstOrDefault(m => m.Path.Equals(item.RemotePath, StringComparison.OrdinalIgnoreCase))
                               ?? metas.FirstOrDefault(m => Path.GetFileName(m.Path).Equals(item.File.Name, StringComparison.OrdinalIgnoreCase));
                    if (meta == null) continue;

                    bool hasUpdate = false;
                    string reason = "";
                    string manifestOid = GetManifestOid(item.File.Name);
                    string ignoredOid = GetIgnoredOid(item.File.Name);

                    if (!string.IsNullOrEmpty(manifestOid) && !string.IsNullOrEmpty(meta.LfsOid))
                    {
                        if (!manifestOid.Equals(meta.LfsOid, StringComparison.OrdinalIgnoreCase))
                        {
                            // 指纹不同，再核对是否确实是本机文件落后于远程（排除刚手动替换过新文件但还没重新检查的情况）
                            if (item.File.Length != meta.Size || item.File.LastWriteTimeUtc < meta.CommitUtc.AddMinutes(-5))
                            {
                                hasUpdate = true;
                                reason = "权重指纹（SHA256）已变更：作者重新发布了该文件";
                            }
                            else
                            {
                                // 本地文件其实已经是新的，只是 manifest 未更新：顺手刷新 manifest 指纹
                                RecordOrigin(item.File.FullName, item.Repo, item.RemotePath, meta.LfsOid, meta.Size);
                                manifestOid = meta.LfsOid;
                            }
                        }
                    }
                    if (!hasUpdate && manifestOid != meta.LfsOid) // manifest 无记录时的兜底判定
                    {
                        if (item.File.Length != meta.Size && meta.Size > 0)
                        {
                            hasUpdate = true;
                            reason = $"文件大小不一致（本地 {FmtGiB(item.File.Length)} → 新版 {FmtGiB(meta.Size)}）";
                        }
                        else if (meta.CommitUtc != DateTimeOffset.MinValue && item.File.LastWriteTimeUtc < meta.CommitUtc.AddMinutes(-5))
                        {
                            hasUpdate = true;
                            reason = $"远程权重在本地下载后重新发布过（同大小重新构建权重也会触发）";
                        }
                    }

                    if (!hasUpdate) continue;
                    if (!string.IsNullOrEmpty(ignoredOid) && ignoredOid.Equals(meta.LfsOid, StringComparison.OrdinalIgnoreCase))
                        continue; // 用户已明确忽略该版本

                    // 拉取更新日志素材：commit 正文 + 本地下载以来的提交历史 + README 官方说明（每个仓库只取一次）
                    commitHist ??= await FetchCommitHistoryAsync(item.Repo).ConfigureAwait(false);
                    var matchedCommit = commitHist?.FirstOrDefault(c =>
                        c.Title.Equals(meta.CommitTitle, StringComparison.OrdinalIgnoreCase) &&
                        (meta.CommitUtc == DateTimeOffset.MinValue || Math.Abs((c.DateUtc - meta.CommitUtc).TotalMinutes) < 15))
                        ?? commitHist?.FirstOrDefault(c => c.Title.Equals(meta.CommitTitle, StringComparison.OrdinalIgnoreCase));

                    string commitSha = matchedCommit?.Sha ?? "";
                    string commitBody = ExtractBody(matchedCommit?.Message ?? "", meta.CommitTitle);
                    string recentText = BuildRecentCommitsText(commitHist, item.File.LastWriteTimeUtc, meta.CommitUtc);
                    string readmeNotes = "";
                    if (!readmeFetched)
                    {
                        readmeFetched = true;
                        readmeNotesCache = await FetchReadmeNotesAsync(item.Repo).ConfigureAwait(false) ?? "";
                    }
                    readmeNotes = readmeNotesCache ?? "";

                    string prevZh = "";
                    lock (_gate)
                    {
                        var prev = _snapshot.Items.FirstOrDefault(o => o.FileName.Equals(item.File.Name, StringComparison.OrdinalIgnoreCase) &&
                                                                       o.RemoteOid.Equals(meta.LfsOid, StringComparison.OrdinalIgnoreCase));
                        if (prev != null) prevZh = prev.SummaryZh ?? "";
                    }

                    string webUrl = !string.IsNullOrEmpty(commitSha)
                        ? $"https://huggingface.co/{item.Repo}/commit/{commitSha}"
                        : $"https://huggingface.co/{item.Repo}/commits/main";
                    var prMatch = System.Text.RegularExpressions.Regex.Match(meta.CommitTitle, @"\(#(\d+)\)\s*$");
                    string prUrl = prMatch.Success ? $"https://huggingface.co/{item.Repo}/discussions/{prMatch.Groups[1].Value}" : "";

                    updates.Add(new ModelFileUpdateItem
                    {
                        FileName = item.File.Name,
                        LocalPath = item.File.FullName,
                        Repo = item.Repo,
                        RemotePath = meta.Path,
                        LocalSize = item.File.Length,
                        RemoteSize = meta.Size,
                        LocalWriteUtc = item.File.LastWriteTimeUtc,
                        RemoteCommitUtc = meta.CommitUtc,
                        RemoteCommitTitle = meta.CommitTitle,
                        CommitSha = commitSha,
                        CommitBody = commitBody,
                        RecentCommitsText = recentText,
                        ReadmeNotesEn = readmeNotes,
                        SummaryZh = prevZh,
                        SummaryStatus = prevZh.Length > 0 ? "" : "英文更新日志原文如下，中文要点解读正在后台准备中…",
                        WebUrl = prUrl.Length > 0 ? prUrl : webUrl,
                        RemoteOid = meta.LfsOid,
                        Reason = reason,
                    });
                }
            }

            // 4. 检查是否有「新版已下载到 .new 但上次未替换成功」的待替换文件
            foreach (var u in updates.ToList())
            {
                string pending = u.LocalPath + ".new";
                if (File.Exists(pending) && !File.Exists(pending + ".download.json"))
                {
                    try
                    {
                        if (new FileInfo(pending).Length == u.RemoteSize && u.RemoteSize > 0)
                            u.DownloadPendingReplace = true;
                    }
                    catch { }
                }
            }

            int checkedCount = resolved.Count;
            string status;
            if (updates.Count > 0)
                status = $"已检查 {checkedCount} 个本地模型：发现 {updates.Count} 个在 Hugging Face 有更新版本";
            else if (okRepos == byRepo.Count || byRepo.Count == 0)
                status = unresolved.Count > 0
                    ? $"已检查 {checkedCount} 个本地模型（{unresolved.Count} 个未匹配到 HF 来源仓库），已匹配项均为最新"
                    : $"已检查 {checkedCount} 个本地模型，全部是最新版本";
            else
                status = $"已检查 {checkedCount} 个本地模型（部分仓库网络请求未成功，已显示已确认结果）";

            lock (_gate)
            {
                _snapshot = new ModelUpdateSnapshot
                {
                    Items = updates.OrderBy(u => u.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
                    CheckedFileCount = localFiles.Count,
                    CheckedAt = DateTimeOffset.Now,
                    StatusText = status,
                };
                SaveSnapshotLocked();
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _snapshot.StatusText = "模型更新检查出错：" + ModelDownloader.FriendlyError(ex);
                _snapshot.CheckedAt = DateTimeOffset.Now;
            }
        }
        finally
        {
            lock (_gate) _isChecking = false;
            RaiseChanged();
        }
        // 后台生成中文解读（优先等引擎空闲，避免抢占用户正在跑的推理）
        ScheduleMissingSummaries(manualNow: false);
        return Current;
    }

    private static void ScheduleMissingSummaries(bool manualNow)
    {
        List<string> targets;
        lock (_gate)
        {
            targets = _snapshot.Items
                .Where(u => string.IsNullOrWhiteSpace(u.SummaryZh) && !_summarizingFiles.Contains(u.FileName))
                .Select(u => u.FileName).ToList();
        }
        foreach (var fn in targets)
        {
            _ = SummarizeOneAsync(fn, manualNow);
        }
    }

    /// <summary>手动触发某个文件的中文更新说明生成（立即执行，不等引擎空闲）。</summary>
    public static async Task RegenerateSummaryAsync(string fileName)
    {
        await SummarizeOneAsync(fileName, manualNow: true, forceRefresh: true).ConfigureAwait(false);
    }

    private static async Task SummarizeOneAsync(string fileName, bool manualNow, bool forceRefresh = false)
    {
        string key = Path.GetFileName(fileName);
        ModelFileUpdateItem? item;
        lock (_gate)
        {
            if (_summarizingFiles.Contains(key)) return;
            item = _snapshot.Items.FirstOrDefault(u => u.FileName.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (item == null) return;
            if (!forceRefresh && !string.IsNullOrWhiteSpace(item.SummaryZh)) return;
            _summarizingFiles.Add(key);
            if (item.SummaryZh.Length == 0)
                item.SummaryStatus = manualNow ? "正在由本机模型生成中文解读…" : "正在等待引擎空闲窗口生成中文解读（也可点下方按钮立即生成）…";
        }
        RaiseChanged();

        try
        {
            string rawMaterial = BuildMaterialText(item);
            if (string.IsNullOrWhiteSpace(rawMaterial))
            {
                lock (_gate) { item.SummaryStatus = "作者未提供文字版更新说明，仅有英文提交标题（见上方）。可点下方按钮在 Hugging Face 查看原始提交与讨论。"; }
                return;
            }

            int port = App.Api?.Port ?? 8090;
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMinutes(10));
            // 自动模式：等引擎空闲窗口再跑，避免和用户 Agent 抢槽位（手动点击则立即执行）
            if (!manualNow)
            {
                var deadline = DateTime.UtcNow.AddMinutes(8);
                while (DateTime.UtcNow < deadline)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    bool idle = await ModelCardTranslator.IsEngineIdleAsync(port, cts.Token).ConfigureAwait(false);
                    if (idle) break;
                    await Task.Delay(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false);
                }
            }

            string? modelId = App.Server?.Health?.Model;
            var handler = new HttpClientHandler { UseProxy = false }; // 本机 127.0.0.1 一律直连，不走代理
            using var httpLocal = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
            if (string.IsNullOrEmpty(modelId))
            {
                using var mreq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/models");
                string k0 = AppPaths.ReadApiKey();
                if (k0.Length > 0) mreq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", k0);
                using var mresp = await httpLocal.SendAsync(mreq, cts.Token).ConfigureAwait(false);
                if (mresp.IsSuccessStatusCode)
                {
                    using var mdoc = JsonDocument.Parse(await mresp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
                    if (mdoc.RootElement.TryGetProperty("data", out var da) && da.ValueKind == JsonValueKind.Array && da.GetArrayLength() > 0)
                        modelId = da[0].GetProperty("id").GetString();
                }
            }
            if (string.IsNullOrEmpty(modelId))
            {
                lock (_gate) { item.SummaryStatus = "本机推理引擎未就绪，暂未能生成中文解读。上方英文原文已可直接阅读，引擎空闲后可点「生成中文说明」。"; }
                return;
            }

            string? summary = await CallLocalSummarizerAsync(httpLocal, port, modelId, rawMaterial, cts.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    item.SummaryZh = summary.Trim();
                    item.SummaryStatus = "";
                }
                else
                {
                    item.SummaryStatus = "自动中文解读暂未返回（可能引擎正忙）。作者英文更新日志原文如下，可点「生成中文说明」重试。";
                }
                SaveSnapshotLocked();
            }
        }
        catch
        {
            lock (_gate) { if (item.SummaryZh.Length == 0) item.SummaryStatus = "中文解读暂未生成，可直接阅读下方英文更新日志原文，或点「生成中文说明」重试。"; SaveSnapshotLocked(); }
        }
        finally
        {
            lock (_gate) _summarizingFiles.Remove(key);
            RaiseChanged();
        }
    }

    private static string BuildMaterialText(ModelFileUpdateItem u)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"模型仓库：{u.Repo}");
        sb.AppendLine($"权重文件名：{u.FileName}");
        sb.AppendLine($"本地旧版下载时间：{u.LocalTimeText}，远程权重最新提交：{u.RemoteTimeText}");
        sb.AppendLine($"权重最新提交标题：{u.RemoteCommitTitle}");
        if (u.CommitBody.Length > 0) { sb.AppendLine("该提交正文："); sb.AppendLine(u.CommitBody); }
        if (u.RecentCommitsText.Length > 0) { sb.AppendLine("本地旧版下载之后该仓库的提交记录："); sb.AppendLine(u.RecentCommitsText); }
        if (u.ReadmeNotesEn.Length > 0) { sb.AppendLine("模型卡 README 中的更新说明原文："); sb.AppendLine(u.ReadmeNotesEn); }
        string s = sb.ToString();
        return s.Length > 6500 ? s[..6500] : s;
    }

    private static async Task<string?> CallLocalSummarizerAsync(HttpClient http, int port, string modelId, string material, CancellationToken ct)
    {
        var payload = new
        {
            model = modelId,
            stream = true,
            max_tokens = 850,
            temperature = 0.2,
            chat_template_kwargs = new { enable_thinking = false },
            messages = new object[]
            {
                new
                {
                    role = "system",
                    content = "你是大模型权重更新日志解读助手。请根据用户给出的 Hugging Face 模型仓库更新材料（commit 正文、更新期间提交记录、README 官方说明），用简体中文总结「这次更新具体改了什么、指标有什么变化、是否值得更新」。要求：1) 输出 3~6 个要点，每条单独一行并以「• 」开头；2) 只写材料中明确提到的事实，不编造数字，关键指标数字、revision 短哈希、量化格式名原样保留；3) 英文术语顺带解释成通俗中文（例如 dodge=回避/绕弯子、Hard Refusal Index=严格拒答指数、perplexity=困惑度、KL=KL散度）；4) 不要使用 Markdown 加粗符号（**），不要写开场白。"
                },
                new { role = "user", content = material }
            }
        };
        string json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        string key = AppPaths.ReadApiKey();
        if (key.Length > 0) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sb = new StringBuilder();
        string finish = "";
        while (true)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") break;
            if (data.Length == 0) continue;
            try
            {
                using var d = JsonDocument.Parse(data);
                if (!d.RootElement.TryGetProperty("choices", out var ch) || ch.GetArrayLength() == 0) continue;
                var c0 = ch[0];
                if (c0.TryGetProperty("delta", out var del) && del.ValueKind == JsonValueKind.Object &&
                    del.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                    sb.Append(c.GetString());
                if (c0.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String) finish = fr.GetString() ?? "";
            }
            catch { }
        }
        string txt = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"<think>[\s\S]*?</think>", "").Trim();
        txt = txt.Replace("**", "");
        return txt.Length < 8 ? null : txt;
    }

    private static string CleanMdToPlain(string md)
    {
        if (string.IsNullOrWhiteSpace(md)) return "";
        var s = ModelCardTranslator.CleanReadmeMarkdown(md);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\[([^\]]+)\]\(([^)]+)\)", "$1");
        s = s.Replace("**", "").Replace("__", "").Replace("`", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\[\^?\d*\]", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[ \t]+\n", "\n");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    private static string ExtractBody(string message, string title)
    {
        if (string.IsNullOrWhiteSpace(message)) return "";
        string m = message.Replace("\r\n", "\n");
        int idx = m.IndexOf('\n');
        string body = idx >= 0 ? m[(idx + 1)..] : "";
        body = CleanMdToPlain(body);
        return body.Length > 1500 ? body[..1500] + "…" : body;
    }

    private static string BuildRecentCommitsText(List<CommitHistoryEntry>? hist, DateTimeOffset localWriteUtc, DateTimeOffset weightCommitUtc)
    {
        if (hist == null || hist.Count == 0) return "";
        // 只列出比本地旧版下载更晚的所有提交，让用户看到权重重发前后作者还改过哪些内容（如后续指标修订）
        var newer = hist.Where(c => localWriteUtc == DateTimeOffset.MinValue || c.DateUtc > localWriteUtc)
                        .OrderBy(c => c.DateUtc).ToList();
        if (newer.Count == 0)
            newer = hist.OrderByDescending(c => c.DateUtc).Take(5).OrderBy(c => c.DateUtc).ToList();
        var lines = new List<string>();
        foreach (var c in newer.Take(18))
        {
            string line = $"• {c.DateUtc.ToLocalTime():MM-dd HH:mm}  {c.Title}";
            string body = ExtractBody(c.Message, c.Title);
            if (body.Length > 0 && body.Length < 600) line += "\n    " + body.Replace("\n", "\n    ");
            lines.Add(line);
        }
        return string.Join("\n", lines);
    }

    private static async Task<List<CommitHistoryEntry>> FetchCommitHistoryAsync(string repo)
    {
        var list = new List<CommitHistoryEntry>();
        string? json = await _dl!.GetOnlineTextAsync($"api/models/{repo}/commits/main?limit=30", 20).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                string sha = e.TryGetProperty("id", out var ie) ? ie.GetString() ?? "" : "";
                string title = e.TryGetProperty("title", out var te) ? te.GetString() ?? "" : "";
                string msg = e.TryGetProperty("message", out var me) ? me.GetString() ?? "" : "";
                DateTimeOffset d = DateTimeOffset.MinValue;
                if (e.TryGetProperty("date", out var de) && de.ValueKind == JsonValueKind.String) DateTimeOffset.TryParse(de.GetString(), out d);
                list.Add(new CommitHistoryEntry { Sha = sha, Title = title, Message = msg, DateUtc = d });
            }
        }
        catch { }
        return list;
    }

    private static async Task<string?> FetchReadmeNotesAsync(string repo)
    {
        // README 通过 raw 地址获取；GetOnlineTextAsync 会自动在官方站与镜像站之间回退
        string? raw = await _dl!.GetOnlineTextAsync($"{repo}/raw/main/README.md", 20).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string clean = ModelCardTranslator.CleanReadmeMarkdown(raw);

        var sb = new StringBuilder();
        var lines = clean.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string l = lines[i].TrimStart();
            if (!l.StartsWith(">", StringComparison.Ordinal)) continue;
            var block = new StringBuilder();
            int j = i;
            while (j < lines.Length)
            {
                string lj = lines[j].TrimStart();
                if (!lj.StartsWith(">", StringComparison.Ordinal)) break;
                string textLine = lj.TrimStart('>', ' ').Trim();
                if (!textLine.StartsWith("[!")) block.AppendLine(textLine);
                j++;
            }
            string b = block.ToString().Trim();
            if (b.Length > 40 && (b.Contains("Rebuilt", StringComparison.OrdinalIgnoreCase) ||
                                  b.Contains("Rebuild", StringComparison.OrdinalIgnoreCase) ||
                                  b.Contains("Update", StringComparison.OrdinalIgnoreCase) ||
                                  b.Contains("Changelog", StringComparison.OrdinalIgnoreCase) ||
                                  lines[i].Contains("[!IMPORTANT]", StringComparison.OrdinalIgnoreCase)))
            {
                string headSample = b[..Math.Min(80, b.Length)];
                if (!sb.ToString().Contains(headSample, StringComparison.Ordinal))
                {
                    sb.AppendLine("【官方重点说明】");
                    sb.AppendLine(CleanMdToPlain(b));
                    sb.AppendLine();
                }
            }
            i = j - 1;
        }

        var mSec = System.Text.RegularExpressions.Regex.Match(clean, @"(?ms)^#{2,3}\s*(?:Changelog|Updates?|What'?s New|Release Notes)\s*\r?\n(.*?)(?=^#{1,3}\s|\z)");
        if (mSec.Success)
        {
            sb.AppendLine("【更新日志小节】");
            sb.AppendLine(CleanMdToPlain(mSec.Groups[1].Value));
        }

        string result = sb.ToString().Trim();
        if (result.Length > 3800) result = result[..3800] + "\n…（后文见 HF 原始 README）";
        return result;
    }

    private static string? GetManifestOid(string fileName)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _origins.TryGetValue(fileName, out var r) ? r.Oid : null;
        }
    }

    private static string GetIgnoredOid(string fileName)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _origins.TryGetValue(fileName, out var r) ? r.IgnoredOid : "";
        }
    }

    public static void IgnoreCurrentVersion(string fileName)
    {
        var item = GetUpdateForFile(fileName);
        if (item == null) return;
        lock (_gate)
        {
            EnsureLoaded();
            if (!_origins.TryGetValue(fileName, out var rec))
            {
                rec = new LocalOriginRecord { FileName = fileName, Repo = item.Repo, RemotePath = item.RemotePath };
                _origins[fileName] = rec;
            }
            rec.IgnoredOid = item.RemoteOid;
            SaveOriginsLocked();
            _snapshot.Items.RemoveAll(i => i.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            SaveSnapshotLocked();
        }
        RaiseChanged();
    }

    private static string FmtGiB(long bytes) => $"{bytes / 1024.0 / 1024 / 1024:F2} GiB";

    // ------------------------------------------------------------ 来源仓库解析

    private static async Task<(string Repo, string RemotePath)> ResolveSourceRepoAsync(FileInfo fi)
    {
        // A. manifest 已有权威记录
        lock (_gate)
        {
            EnsureLoaded();
            if (_origins.TryGetValue(fi.Name, out var rec) && !string.IsNullOrEmpty(rec.Repo))
                return (rec.Repo, string.IsNullOrEmpty(rec.RemotePath) ? fi.Name : rec.RemotePath);
        }

        string folderName = fi.Directory?.Name ?? "";
        // B. 本地已缓存的 pack-sizes（repo|file → size）：文件夹名与仓库名完全相等最可信
        var idx = BuildPackSizeIndex();
        if (idx.TryGetValue(fi.Name, out var repoCandidates) && repoCandidates.Count > 0)
        {
            string? exact = repoCandidates.FirstOrDefault(r =>
                r[(r.IndexOf('/') + 1)..].Equals(folderName, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return (exact, fi.Name);
            if (repoCandidates.Count == 1 && folderName.Equals("models", StringComparison.OrdinalIgnoreCase))
                return (repoCandidates[0], fi.Name);
        }

        // C. 官方/目录里的 PackEntry.Repo 匹配
        if (_catalogGetter != null)
        {
            try
            {
                foreach (var m in _catalogGetter())
                {
                    foreach (var p in ModelCatalog.GetPacks(m))
                    {
                        if (Path.GetFileName(p.File.Replace('/', '\\')).Equals(fi.Name, StringComparison.OrdinalIgnoreCase) &&
                            p.Repo.Length > 0)
                        {
                            if (p.Repo[(p.Repo.IndexOf('/') + 1)..].Equals(folderName, StringComparison.OrdinalIgnoreCase) ||
                                folderName.Equals("models", StringComparison.OrdinalIgnoreCase))
                                return (p.Repo, p.File.Replace('\\', '/'));
                        }
                    }
                }
            }
            catch { }
        }

        // D. 用 HF 搜索 API 按文件夹名（例如 Swift-Qwen4-35B-A3B-LiberShift-Basalt）找同名仓库
        var dl = _dl!;
        string searchTerm = folderName.Length >= 4 && !folderName.Equals("models", StringComparison.OrdinalIgnoreCase)
            ? folderName
            : fi.Name.Replace(".basalt", "", StringComparison.OrdinalIgnoreCase);
        string? json = await dl.GetOnlineTextAsync($"api/models?search={Uri.EscapeDataString(searchTerm)}&limit=30", 15).ConfigureAwait(false);
        // 若直连搜索超时，dl 内部已自动回退镜像站，此处无需额外处理
        if (!string.IsNullOrEmpty(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    string? foundRepo = null;
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        if (!e.TryGetProperty("id", out var ie)) continue;
                        string id = ie.GetString() ?? "";
                        int slash = id.IndexOf('/');
                        string tail = slash >= 0 ? id[(slash + 1)..] : id;
                        if (tail.Equals(folderName, StringComparison.OrdinalIgnoreCase) || tail.Equals(searchTerm, StringComparison.OrdinalIgnoreCase))
                        { foundRepo = id; break; }
                    }
                    // 如果文件夹名是仓库名的一部分，但搜索首条仓库里确认存在同名文件也接受
                    if (foundRepo == null)
                    {
                        foreach (var e in doc.RootElement.EnumerateArray())
                        {
                            string id = e.TryGetProperty("id", out var ie) ? ie.GetString() ?? "" : "";
                            if (id.Length == 0) continue;
                            string? treeJson = await dl.GetOnlineTextAsync($"api/models/{id}/tree/main?recursive=true", 10).ConfigureAwait(false);
                            if (treeJson != null && treeJson.Contains(fi.Name, StringComparison.OrdinalIgnoreCase))
                            { foundRepo = id; break; }
                        }
                    }
                    if (foundRepo != null)
                    {
                        string remotePath = fi.Name;
                        // 若缓存的候选 repo 指向其他子目录路径，优先用候选里的相对路径
                        if (idx.TryGetValue(fi.Name, out var cands))
                        {
                            var match = cands.FirstOrDefault(r => r.Equals(foundRepo, StringComparison.OrdinalIgnoreCase));
                            if (match != null)
                            {
                                // 从 pack-sizes 原键提取完整相对路径
                                string? rel = FindRelativePathInPackSizes(foundRepo, fi.Name);
                                if (!string.IsNullOrEmpty(rel)) remotePath = rel;
                            }
                        }
                        // 写回 manifest 避免每次重复搜索
                        RecordOriginPreservingFile(fi.FullName, foundRepo, remotePath);
                        return (foundRepo, remotePath);
                    }
                }
            }
            catch { }
        }

        // E. 候选 repo 兜底（取第一个候选并用 tree 验证文件确实存在）
        if (idx.TryGetValue(fi.Name, out var fallbackRepos))
        {
            foreach (var repo in fallbackRepos.Take(3))
            {
                string? rel = FindRelativePathInPackSizes(repo, fi.Name) ?? fi.Name;
                string? treeJson = await dl.GetOnlineTextAsync($"api/models/{repo}/tree/main?recursive=true", 10).ConfigureAwait(false);
                if (treeJson != null && treeJson.Contains(fi.Name, StringComparison.OrdinalIgnoreCase))
                {
                    RecordOriginPreservingFile(fi.FullName, repo, rel);
                    return (repo, rel);
                }
            }
        }

        return ("", "");
    }

    private static void RecordOriginPreservingFile(string fullPath, string repo, string remotePath)
    {
        try
        {
            long size = 0; try { size = new FileInfo(fullPath).Length; } catch { }
            lock (_gate)
            {
                EnsureLoaded();
                _origins[Path.GetFileName(fullPath)] = new LocalOriginRecord
                {
                    FileName = Path.GetFileName(fullPath),
                    Repo = repo,
                    RemotePath = remotePath,
                    Size = size,
                    RecordedAtUtc = DateTimeOffset.UtcNow,
                    Oid = "", // 暂不填 Oid，避免把旧版指纹当成新版指纹；首次下载完成才写 Oid
                };
                SaveOriginsLocked();
            }
        }
        catch { }
    }

    private static Dictionary<string, List<string>> BuildPackSizeIndex()
    {
        if (_packSizeIndex != null && (DateTimeOffset.UtcNow - _packSizeIndexBuiltAt).TotalMinutes < 30) return _packSizeIndex;
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(AppPaths.PackSizesFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(AppPaths.PackSizesFile));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        string key = prop.Name; // repo|file
                        int bar = key.IndexOf('|');
                        if (bar <= 0) continue;
                        string repo = key[..bar];
                        string rel = key[(bar + 1)..];
                        if (!rel.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase)) continue;
                        string fn = rel.Replace('/', '\\').Split('\\').Last();
                        if (!map.TryGetValue(fn, out var list)) map[fn] = list = new List<string>();
                        if (!list.Contains(repo, StringComparer.OrdinalIgnoreCase)) list.Add(repo);
                    }
                }
            }
        }
        catch { }
        _packSizeIndex = map;
        _packSizeIndexBuiltAt = DateTimeOffset.UtcNow;
        return map;
    }

    private static string? FindRelativePathInPackSizes(string repo, string fileName)
    {
        try
        {
            if (!File.Exists(AppPaths.PackSizesFile)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(AppPaths.PackSizesFile));
            string prefix = repo + "|";
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!prop.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string rel = prop.Name[(prefix.Length)..];
                if (rel.Replace('/', '\\').Split('\\').Last().Equals(fileName, StringComparison.OrdinalIgnoreCase))
                    return rel;
            }
        }
        catch { }
        return null;
    }

    private static async Task<List<RemoteFileMeta>?> FetchPathsInfoAsync(string repo, string[] paths)
    {
        var dl = _dl!;
        string body = JsonSerializer.Serialize(new { paths, expand = true });
        string rel = $"api/models/{repo}/paths-info/main";
        string? json = await dl.PostOnlineJsonAsync(rel, body, 20).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;
        var result = new List<RemoteFileMeta>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                string path = e.TryGetProperty("path", out var pe) ? pe.GetString() ?? "" : "";
                long size = e.TryGetProperty("size", out var se) && se.ValueKind == JsonValueKind.Number ? se.GetInt64() : 0;
                string oid = "";
                if (e.TryGetProperty("lfs", out var le) && le.ValueKind == JsonValueKind.Object && le.TryGetProperty("oid", out var lo))
                    oid = lo.GetString() ?? "";
                if (string.IsNullOrEmpty(oid) && e.TryGetProperty("oid", out var te)) oid = te.GetString() ?? "";
                DateTimeOffset cdate = DateTimeOffset.MinValue;
                string ctitle = "";
                if (e.TryGetProperty("lastCommit", out var lc) && lc.ValueKind == JsonValueKind.Object)
                {
                    if (lc.TryGetProperty("date", out var cde) && cde.ValueKind == JsonValueKind.String)
                        DateTimeOffset.TryParse(cde.GetString(), out cdate);
                    if (lc.TryGetProperty("title", out var cte) && cte.ValueKind == JsonValueKind.String)
                        ctitle = cte.GetString() ?? "";
                }
                if (!string.IsNullOrEmpty(path)) result.Add(new RemoteFileMeta(path, size, oid, cdate, ctitle));
            }
            return result;
        }
        catch { return null; }
    }
}
