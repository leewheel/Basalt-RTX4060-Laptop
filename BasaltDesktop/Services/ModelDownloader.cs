using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace BasaltDesktop.Services;

public enum DlState { Queued, Running, Paused, Done, Error, Canceled }

public sealed class DownloadTask
{
    public string Repo { get; set; } = "";
    public string FileName { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string? UpdateFinalPath { get; set; }   // 非空表示这是「模型更新」任务：先下到此 TargetPath，完成后原子替换到 UpdateFinalPath
    public string? RemoteRelPath { get; set; }     // 仓库内相对路径（可能含子目录，如下载 URL 拼接用）
    public string? RemoteOid { get; set; }         // 远程权重指纹（LFS sha256），下载完成后写入来源清单

    public long Total { get; set; }            // 0 = 未知
    public long Done { get; set; }
    public double SpeedBps { get; set; }
    public DlState State { get; set; } = DlState.Queued;
    public string? Error { get; set; }
    public bool CancelRequested { get; set; }
    public bool PendingManualReplace { get; set; }  // 更新包已下载完但旧文件正被引擎占用、暂未替换

    internal CancellationTokenSource? Cts;
    internal volatile bool Busy;
    internal List<Seg> Segs = new();
    internal bool SingleStream;
    internal string? Url;

    public string Folder => System.IO.Path.GetDirectoryName(TargetPath) ?? "";

    public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : 0;

    /// <summary>预计剩余秒数；未知返回 -1。</summary>
    public long EtaSeconds => Total > Done && SpeedBps > 1 ? (long)((Total - Done) / SpeedBps) : -1;
}

internal sealed class Seg
{
    public long Start;       // 起始偏移（含）
    public long End;         // 结束偏移（不含）；-1 = 未知（单流读到 EOF）
    public long Pos;         // 段内已写入字节数（相对 Start；绝对写入位置 = Start + Pos）
}

/// <summary>模型下载器：Hugging Face 直链（自动回退 hf-mirror）、4 段并行、断点续传（.download.json 边车）、暂停/继续/取消。</summary>
public sealed class ModelDownloader
{
    private sealed class SidecarData
    {
        public string repo { get; set; } = "";
        public string? remotePath { get; set; }
        public string? updateFinal { get; set; }
        public string? remoteOid { get; set; }
        public long total { get; set; }
        public bool single { get; set; }
        public long[][] segs { get; set; } = Array.Empty<long[]>();
    }

    private readonly object _gate = new();
    private HttpClient? _http;
    private string _httpKey = "";
    private readonly Dictionary<string, long> _sizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sizesRequested = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _readmeMem = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DownloadTask> _tasks = new();

    /// <summary>任一任务进度/状态或缓存更新（可能在后台线程触发）。</summary>
    public event Action? Changed;
    /// <summary>某个文件下载完成（后台线程触发）。</summary>
    public event Action<DownloadTask>? TaskCompleted;

    public IReadOnlyList<DownloadTask> Tasks
    {
        get { lock (_gate) return _tasks.ToArray(); }
    }

    public ModelDownloader()
    {
        try
        {
            if (File.Exists(AppPaths.PackSizesFile))
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(AppPaths.PackSizesFile));
                if (d != null) foreach (var kv in d) _sizes[kv.Key] = kv.Value;
            }
        }
        catch { /* ignore */ }
        LoadPartials();
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }

    // ============================================================ HTTP

    public static IReadOnlyList<string> HostCandidates() => App.Settings.DownloadSource switch
    {
        "hf" => new[] { "https://huggingface.co" },
        "mirror" => new[] { "https://hf-mirror.com" },
        _ => new[] { "https://huggingface.co", "https://hf-mirror.com" },
    };

    public static string SourceLabel => App.Settings.DownloadSource switch
    {
        "hf" => "huggingface.co",
        "mirror" => "hf-mirror.com",
        _ => "自动（huggingface.co → hf-mirror.com）",
    };

    private HttpClient Http
    {
        get
        {
            lock (_gate)
            {
                var raw = (App.Settings.ProxyUrl ?? "").Trim();
                if (_http != null && _httpKey == raw) return _http;
                var handler = new SocketsHttpHandler
                {
                    ConnectTimeout = TimeSpan.FromSeconds(12),
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                    MaxConnectionsPerServer = 64,
                    AutomaticDecompression = DecompressionMethods.None,
                    AllowAutoRedirect = true,
                };
                if (raw.Length > 0)
                {
                    var addr = raw.Contains("://") ? raw : "http://" + raw;
                    try { handler.Proxy = new WebProxy(addr); handler.UseProxy = true; } catch { }
                }
                // raw 为空：Proxy 保持 null → 使用系统代理（HttpClient.DefaultProxy ≈ Windows 系统代理设置）
                _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                _httpKey = raw;
                return _http;
            }
        }
    }

    /// <summary>设置里的代理被修改后调用；旧 HttpClient 不主动 Dispose，避免打断进行中的下载。</summary>
    public void RebuildHttpClient() { lock (_gate) { _http = null; _httpKey = ""; } }

    /// <summary>向 HF API 发送 POST JSON（用于 paths-info 批量查询文件 lfs sha256 与 lastCommit），按当前下载源顺序自动回退镜像。</summary>
    public async Task<string?> PostOnlineJsonAsync(string relativePath, string jsonBody, int timeoutSec = 20, CancellationToken ct = default)
    {
        var http = Http;
        foreach (var host in HostCandidates())
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                var url = relativePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? relativePath
                    : host.TrimEnd('/') + "/" + relativePath.TrimStart('/');
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json"),
                };
                req.Headers.TryAddWithoutValidation("User-Agent", "BasaltDesktop/1.0");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch { /* 尝试下一个源 */ }
        }
        return null;
    }

    // ============================================================ 大小缓存 / 仓库文件列表

    public long? KnownSize(string repo, string file)
    {
        lock (_gate) return _sizes.TryGetValue(repo + "|" + file, out var s) ? s : null;
    }

    public void RememberSize(string repo, string file, long size)
    {
        lock (_gate) _sizes[repo + "|" + file] = size;
        SaveSizes();
    }

    /// <summary>已缓存大小表里该仓库下所有 .basalt 文件名（来自 Hugging Face 仓库文件树）。</summary>
    public List<string> RepoBasaltFiles(string repo)
    {
        if (string.IsNullOrEmpty(repo)) return new List<string>();
        var prefix = repo + "|";
        lock (_gate)
        {
            return _sizes.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase))
                .Select(k => k[prefix.Length..])
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private void SaveSizes()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            lock (_gate) File.WriteAllText(AppPaths.PackSizesFile, JsonSerializer.Serialize(_sizes));
        }
        catch { /* ignore */ }
    }

    /// <summary>通过 Hugging Face tree API 获取仓库内文件的真实大小；本会话内每个仓库只尝试一次。</summary>
    public async Task<bool> EnsureRepoSizesAsync(string repo, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(repo)) return false;
        lock (_gate) { if (!_sizesRequested.Add(repo)) return false; }
        var http = Http;
        foreach (var host in HostCandidates())
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(25));
                var json = await http.GetStringAsync($"{host}/api/models/{repo}/tree/main?recursive=true", cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                bool changed = false;
                lock (_gate)
                {
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        if (!e.TryGetProperty("type", out var tp) || tp.GetString() != "file") continue;
                        if (!e.TryGetProperty("path", out var pth)) continue;
                        if (!e.TryGetProperty("size", out var sz) || sz.ValueKind != JsonValueKind.Number) continue;
                        var k = repo + "|" + (pth.GetString() ?? "");
                        var v = sz.GetInt64();
                        if (v <= 0) continue;
                        if (!_sizes.TryGetValue(k, out var old) || old != v) { _sizes[k] = v; changed = true; }
                    }
                }
                if (changed) SaveSizes();
                RaiseChanged();
                return changed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
            catch { /* 尝试下一个源 */ }
        }
        return false;
    }

    // ============================================================ 模型卡 / 在线目录

    public static string ReadmeCachePath(string repo) => Path.Combine(AppPaths.ModelCardsDir, repo.Replace('/', '_') + ".md");
    public static string GuideCachePath(string guide) => Path.Combine(AppPaths.ModelCardsDir, "guide_" + guide);

    public string? CachedReadme(string repo)
    {
        try { var p = ReadmeCachePath(repo); if (File.Exists(p)) return File.ReadAllText(p, Encoding.UTF8); } catch { }
        lock (_gate) return _readmeMem.TryGetValue(repo, out var mem) ? mem : null;
    }

    public async Task<(string? Text, string? Error)> GetReadmeAsync(string repo, bool refresh = false, CancellationToken ct = default)
    {
        if (!refresh && CachedReadme(repo) is { Length: > 0 } cached) return (cached, null);
        var http = Http;
        string lastErr = "";
        foreach (var host in HostCandidates())
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(25));
                var txt = await http.GetStringAsync($"{host}/{repo}/raw/main/README.md", cts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(txt)) { lastErr = "模型卡内容为空"; continue; }
                Directory.CreateDirectory(AppPaths.ModelCardsDir);
                File.WriteAllText(ReadmeCachePath(repo), txt, new UTF8Encoding(false));
                lock (_gate) _readmeMem[repo] = txt;
                return (txt, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (null, "已取消"); }
            catch (Exception ex) { lastErr = FriendlyError(ex); }
        }
        return (null, string.IsNullOrEmpty(lastErr) ? "无法连接 Hugging Face" : lastErr);
    }

    public async Task<(string? Text, string? Error)> GetGuideAsync(string guide, CancellationToken ct = default)
    {
        var local = Path.Combine(AppPaths.DocsModelsDir, guide);
        try { if (File.Exists(local)) return (File.ReadAllText(local, Encoding.UTF8), null); } catch { }
        var cache = GuideCachePath(guide);
        try { if (File.Exists(cache)) return (File.ReadAllText(cache, Encoding.UTF8), null); } catch { }
        var http = Http;
        string lastErr = "";
        var urls = new[]
        {
            $"https://raw.githubusercontent.com/FahadAlAlawi/Basalt-RTX40/main/docs/models/{guide}",
            $"https://cdn.jsdelivr.net/gh/FahadAlAlawi/Basalt-RTX40@main/docs/models/{guide}",
        };
        foreach (var u in urls)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                var txt = await http.GetStringAsync(u, cts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(txt)) continue;
                Directory.CreateDirectory(AppPaths.ModelCardsDir);
                File.WriteAllText(cache, txt, new UTF8Encoding(false));
                return (txt, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (null, "已取消"); }
            catch (Exception ex) { lastErr = FriendlyError(ex); }
        }
        return (null, string.IsNullOrEmpty(lastErr) ? "本地没有该指南，且在线获取失败" : lastErr);
    }

    /// <summary>按当前下载源顺序（自动模式 = 官方 → hf-mirror）请求一段 JSON/文本并返回，供 HF API 查询使用。</summary>
    public async Task<string?> GetOnlineTextAsync(string relativePath, int timeoutSec = 25, CancellationToken ct = default, bool singleUrlOnly = false)
    {
        var http = Http;
        string? lastErr = null;
        var hosts = singleUrlOnly ? new[] { "" } : HostCandidates();
        foreach (var host in hosts)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                var url = relativePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? relativePath
                    : host.TrimEnd('/') + "/" + relativePath.TrimStart('/');
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!req.Headers.UserAgent.TryParseAdd("BasaltDesktop/1.0")) { }
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) { lastErr = $"HTTP {(int)resp.StatusCode}"; continue; }
                return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch (Exception ex) { lastErr = FriendlyError(ex); }
        }
        return null;
    }

    public async Task<List<CatalogModel>?> RefreshCatalogOnlineAsync(CancellationToken ct = default)
    {
        var http = Http;
        var urls = new[]
        {
            "https://raw.githubusercontent.com/FahadAlAlawi/Basalt-RTX40/main/docs/models/models.json",
            "https://cdn.jsdelivr.net/gh/FahadAlAlawi/Basalt-RTX40@main/docs/models/models.json",
        };
        foreach (var u in urls)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(20));
                var json = await http.GetStringAsync(u, cts.Token).ConfigureAwait(false);
                var list = ModelCatalog.Parse(json);
                if (list is { Count: > 0 })
                {
                    Directory.CreateDirectory(AppPaths.DataDir);
                    File.WriteAllText(AppPaths.CatalogOnlineCache, json, new UTF8Encoding(false));
                    return list;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch { /* 尝试下一个地址 */ }
        }
        return null;
    }

    public static string FriendlyError(Exception ex)
    {
        if (ex is TaskCanceledException or TimeoutException or OperationCanceledException) return "连接超时（请检查网络，或在「设置 → 模型下载」中配置代理）";
        if (ex is HttpRequestException h)
        {
            var m = h.Message;
            if (m.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase) || m.Contains("reset", StringComparison.OrdinalIgnoreCase)) return "连接被重置（可能需要在设置中配置代理）";
            if (m.Contains("resolve", StringComparison.OrdinalIgnoreCase) || m.Contains("No such host", StringComparison.OrdinalIgnoreCase)) return "域名解析失败（可能需要在设置中配置代理）";
            return m;
        }
        return ex.Message;
    }

    public static string FriendlyError(string message)
    {
        if (string.IsNullOrEmpty(message)) return "未知错误";
        if (message.Contains("timed out", StringComparison.OrdinalIgnoreCase) || message.Contains("Timeout", StringComparison.OrdinalIgnoreCase)) return "连接超时（请检查网络，或在「设置 → 模型下载」中配置代理）";
        return message;
    }

    // ============================================================ 任务管理

    public static string RepoFolder(string repo)
    {
        var i = repo.IndexOf('/');
        var name = i >= 0 ? repo[(i + 1)..] : repo;
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    private static string SidecarPath(DownloadTask t) => t.TargetPath + ".download.json";

    public DownloadTask? FindTask(string targetPath)
    {
        lock (_gate) return _tasks.FirstOrDefault(t => t.TargetPath.Equals(targetPath, StringComparison.OrdinalIgnoreCase) && t.State is not DlState.Canceled);
    }

    public DownloadTask Start(string repo, string file, string modelId)
    {
        var folder = Path.Combine(AppPaths.ModelsDir, RepoFolder(repo));
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, file);
        return StartCore(repo, file, modelId, target, updateFinalPath: null, remoteOid: null);
    }

    /// <summary>启动「模型更新」下载：先下载到 finalLocalPath + ".new"（支持断点续传，不破坏旧模型），下完后自动安全替换。</summary>
    public DownloadTask StartUpdate(string repo, string remotePath, string finalLocalPath, string remoteOid)
    {
        string folder = System.IO.Path.GetDirectoryName(finalLocalPath) ?? Path.Combine(AppPaths.ModelsDir, RepoFolder(repo));
        Directory.CreateDirectory(folder);
        string tempTarget = finalLocalPath + ".new";
        return StartCore(repo, remotePath, "update:" + finalLocalPath, tempTarget, finalLocalPath, remoteOid);
    }

    /// <summary>查找针对某个本地已安装文件的进行中/可恢复更新任务。</summary>
    public DownloadTask? FindUpdateTask(string finalLocalPath)
    {
        lock (_gate) return _tasks.FirstOrDefault(t => t.UpdateFinalPath != null &&
            t.UpdateFinalPath.Equals(finalLocalPath, StringComparison.OrdinalIgnoreCase) &&
            t.State is DlState.Running or DlState.Paused or DlState.Queued or DlState.Error);
    }

    private DownloadTask StartCore(string repo, string file, string modelId, string target, string? updateFinalPath, string? remoteOid)
    {
        DownloadTask? existing;
        lock (_gate) existing = _tasks.FirstOrDefault(t => t.TargetPath.Equals(target, StringComparison.OrdinalIgnoreCase) && t.State is DlState.Paused or DlState.Error or DlState.Running or DlState.Queued);
        if (existing != null)
        {
            Resume(existing);
            return existing;
        }
        string dispName = updateFinalPath != null ? System.IO.Path.GetFileName(updateFinalPath) : file;
        var t = new DownloadTask
        {
            Repo = repo,
            FileName = dispName,
            RemoteRelPath = file.Replace('\\', '/'),
            TargetPath = target,
            ModelId = modelId,
            UpdateFinalPath = updateFinalPath,
            RemoteOid = remoteOid,
        };
        lock (_gate) _tasks.Insert(0, t);
        _ = RunAsync(t);
        return t;
    }

    public void Pause(DownloadTask t)
    {
        if (t.State != DlState.Running) return;
        t.State = DlState.Paused;
        t.SpeedBps = 0;
        try { t.Cts?.Cancel(); } catch { }
        RaiseChanged();
    }

    public void Resume(DownloadTask t)
    {
        if (t.State is not (DlState.Paused or DlState.Error)) return;
        if (t.Busy)
        {
            // 上一次运行还在收尾：等它退出后再启动
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 120 && t.Busy; i++) await Task.Delay(50).ConfigureAwait(false);
                if (t.State is DlState.Paused or DlState.Error) _ = RunAsync(t);
            });
            return;
        }
        _ = RunAsync(t);
    }

    public async Task CancelAsync(DownloadTask t)
    {
        t.CancelRequested = true;
        try { t.Cts?.Cancel(); } catch { }
        await Task.Run(async () =>
        {
            for (int i = 0; i < 200 && t.Busy; i++) await Task.Delay(50).ConfigureAwait(false);
            try { if (File.Exists(t.TargetPath)) File.Delete(t.TargetPath); } catch { }
            try { if (File.Exists(SidecarPath(t))) File.Delete(SidecarPath(t)); } catch { }
        }).ConfigureAwait(false);
        t.State = DlState.Canceled;
        t.Done = 0; t.SpeedBps = 0; t.Error = null;
        lock (_gate) _tasks.Remove(t);
        RaiseChanged();
    }

    /// <summary>退出程序前调用：暂停所有下载并等待边车写入磁盘。</summary>
    public void PauseAllAndWait(int maxMs)
    {
        var running = Tasks.Where(t => t.State == DlState.Running).ToArray();
        if (running.Length == 0) return;
        foreach (var t in running) Pause(t);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxMs && running.Any(t => t.Busy)) Thread.Sleep(40);
    }

    private void LoadPartials()
    {
        try
        {
            if (!Directory.Exists(AppPaths.ModelsDir)) return;
            foreach (var side in Directory.EnumerateFiles(AppPaths.ModelsDir, "*.download.json", SearchOption.AllDirectories))
            {
                var target = side[..^".download.json".Length];
                if (!File.Exists(target)) { try { File.Delete(side); } catch { } continue; }
                var d = JsonSerializer.Deserialize<SidecarData>(File.ReadAllText(side));
                if (d == null || d.segs.Length == 0 || string.IsNullOrEmpty(d.repo)) continue;
                var segs = new List<Seg>();
                bool valid = true;
                foreach (var a in d.segs)
                {
                    if (a.Length < 3 || a[0] < 0) { valid = false; break; }
                    long end = a[1];
                    long pos = end < 0 ? 0 : Math.Clamp(a[2], 0, end - a[0]);
                    segs.Add(new Seg { Start = a[0], End = end, Pos = pos });
                }
                if (!valid) continue;
                var t = new DownloadTask
                {
                    Repo = d.repo,
                    FileName = Path.GetFileName(target.EndsWith(".new", StringComparison.OrdinalIgnoreCase) ? target[..^4] : target),
                    RemoteRelPath = string.IsNullOrWhiteSpace(d.remotePath) ? Path.GetFileName(target) : d.remotePath,
                    UpdateFinalPath = d.updateFinal,
                    RemoteOid = d.remoteOid,
                    TargetPath = target,
                    Total = d.total,
                    Done = segs.Sum(s => s.Pos),
                    State = DlState.Paused,
                    SingleStream = d.single,
                    Segs = segs,
                };
                _tasks.Add(t);
            }
        }
        catch { /* ignore */ }
    }

    // ============================================================ 下载执行

    private sealed record ProbeResult(string Url, long Total, bool RangeOk);

    private async Task<ProbeResult?> ProbeAsync(HttpClient http, DownloadTask t, CancellationToken ct)
    {
        string lastErr = "";
        foreach (var host in HostCandidates())
        {
            // 仓库内子目录（如 CreeJee、bleachht 的 IQ3_S/xxx.basalt）要按路径分段转义，不能把 '/' 转成 %2F
            string srcRel = t.RemoteRelPath ?? t.FileName;
            string rel = string.Join("/", srcRel.Split('/').Select(Uri.EscapeDataString));
            var url = $"{host}/{t.Repo}/resolve/main/{rel}";
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(0, 0);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                var hostName = new Uri(host).Host;
                if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    long total = resp.Content.Headers.ContentRange?.Length ?? -1;
                    if (total <= 0)
                    {
                        var cr = resp.Content.Headers.GetValues("Content-Range").FirstOrDefault() ?? "";
                        var slash = cr.LastIndexOf('/');
                        if (slash >= 0) long.TryParse(cr[(slash + 1)..], out total);
                    }
                    if (total > 0) return new ProbeResult(url, total, true);
                    lastErr = $"{hostName} 未返回文件大小";
                }
                else if (resp.StatusCode == HttpStatusCode.OK)
                {
                    long total = resp.Content.Headers.ContentLength ?? 0;
                    return new ProbeResult(url, total, false);
                }
                else
                {
                    lastErr = $"{hostName} 返回 HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { lastErr = $"{new Uri(host).Host}：{FriendlyError(ex)}"; }
        }
        t.Error = string.IsNullOrEmpty(lastErr) ? "无法连接下载源" : lastErr;
        return null;
    }

    private static List<Seg> BuildSegments(long total, bool rangeOk)
    {
        if (rangeOk && total > 0)
        {
            int n = total >= 64L * 1024 * 1024 ? 12 : 1;
            var segs = new List<Seg>(n);
            for (int i = 0; i < n; i++)
                segs.Add(new Seg { Start = total * i / n, End = total * (i + 1) / n, Pos = 0 });
            return segs;
        }
        return new List<Seg> { new() { Start = 0, End = total > 0 ? total : -1, Pos = 0 } };
    }

    /// <summary>把已有分段继续二分，直到达到目标并发数（断线/续传后也能用满并发）。</summary>
    private static List<Seg> SplitSegments(List<Seg> segs, int target)
    {
        const long MinRemain = 48L * 1024 * 1024;
        while (segs.Count < target)
        {
            Seg? best = null;
            long bestRemain = MinRemain;
            foreach (var s in segs)
            {
                if (s.End <= 0 || s.End <= s.Start) continue;
                long rem = s.End - s.Start - Volatile.Read(ref s.Pos);   // 该段剩余未下载字节数
                if (rem > bestRemain) { best = s; bestRemain = rem; }
            }
            if (best == null) break;
            // Pos 是段内相对偏移：[Start, Start+Pos) 已写好；把 [Start+Pos, End) 对半切开
            long splitRel = Volatile.Read(ref best.Pos) + bestRemain / 2;
            long rightStart = best.Start + splitRel;
            segs.Add(new Seg { Start = rightStart, End = best.End, Pos = 0 });
            best.End = rightStart;
        }
        return segs;
    }

    private List<Seg>? LoadSidecar(DownloadTask t, long total, bool single)
    {
        if (single) return null; // 单流模式不支持续传，从头下载
        try
        {
            var p = SidecarPath(t);
            if (!File.Exists(p) || !File.Exists(t.TargetPath)) return null;
            var d = JsonSerializer.Deserialize<SidecarData>(File.ReadAllText(p));
            if (d == null || d.segs.Length == 0) return null;
            if (total > 0 && d.total != total) return null;
            var list = new List<Seg>();
            foreach (var a in d.segs)
            {
                if (a.Length < 3 || a[1] <= a[0]) return null;
                // Pos 为段内相对偏移，范围 [0, End-Start]
                list.Add(new Seg { Start = a[0], End = a[1], Pos = Math.Clamp(a[2], 0, a[1] - a[0]) });
            }
            if (list[0].Start != 0 || (total > 0 && list[^1].End != total)) return null;
            return list;
        }
        catch { return null; }
    }

    private void SaveSidecar(DownloadTask t)
    {
        try
        {
            var segs = t.Segs;
            if (segs == null || segs.Count == 0) return;
            var d = new SidecarData
            {
                repo = t.Repo,
                remotePath = t.RemoteRelPath,
                updateFinal = t.UpdateFinalPath,
                remoteOid = t.RemoteOid,
                total = t.Total,
                single = t.SingleStream,
                segs = segs.Select(s => new[] { s.Start, s.End, Volatile.Read(ref s.Pos) }).ToArray(),
            };
            var path = SidecarPath(t);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d));
            File.Move(tmp, path, true);
        }
        catch { /* ignore */ }
    }

    private async Task RunAsync(DownloadTask t)
    {
        if (t.Busy) return;
        t.Busy = true;
        using var cts = new CancellationTokenSource();
        t.Cts = cts;
        var ct = cts.Token;
        t.State = DlState.Running;
        t.Error = null;
        t.SpeedBps = 0;
        t.CancelRequested = false;
        RaiseChanged();
        bool completed = false;
        try
        {
            var http = Http;

            // 1) 探测：可用源、文件总大小、是否支持 Range
            var probe = await ProbeAsync(http, t, ct).ConfigureAwait(false);
            if (probe == null) throw new IOException(t.Error ?? "无法连接下载源");
            t.Url = probe.Url;
            long total = probe.Total;
            if (total > 0)
            {
                t.Total = total;
                RememberSize(t.Repo, t.FileName, total);
            }
            bool useRange = probe.RangeOk && total > 0;
            t.SingleStream = !useRange;

            // 2) 分段（优先续传边车）；续传时把已有分段继续二分，用满并发
            var segs = LoadSidecar(t, total, t.SingleStream) ?? BuildSegments(total, useRange);
            if (useRange) segs = SplitSegments(segs, 12);
            t.Segs = segs;
            t.Done = segs.Sum(s => s.Pos);

            Directory.CreateDirectory(t.Folder);
            using var handle = File.OpenHandle(t.TargetPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.None);
            if (total > 0) RandomAccess.SetLength(handle, total);
            else RandomAccess.SetLength(handle, 0);

            // 3) 并行分段下载 + 进度监控
            var workers = new List<Task>(segs.Count);
            foreach (var seg in segs)
            {
                var s = seg;
                workers.Add(Task.Run(() => DownloadSegmentAsync(http, t, handle, s, useRange, ct), CancellationToken.None));
            }
            using var monCts = new CancellationTokenSource();
            var mon = MonitorAsync(t, segs, monCts.Token);
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            finally
            {
                monCts.Cancel();
                try { await mon.ConfigureAwait(false); } catch { }
            }

            long got = segs.Sum(s => Volatile.Read(ref s.Pos));
            if (total > 0 && got != total) throw new IOException($"下载不完整（{got} / {total} 字节），请重试");
            try { File.Delete(SidecarPath(t)); } catch { }
            t.Total = got;
            t.Done = got;
            t.SpeedBps = 0;
            if (t.UpdateFinalPath != null)
            {
                // 更新包下载完成：安全替换旧模型（占用时询问是否停止引擎）
                bool replaced = await ApplyPendingUpdateCoreAsync(t.TargetPath, t.UpdateFinalPath, t.Repo, t.RemoteRelPath ?? t.FileName, t.RemoteOid ?? "", askToStopEngine: true).ConfigureAwait(false);
                if (replaced)
                {
                    t.TargetPath = t.UpdateFinalPath;
                    t.UpdateFinalPath = null;
                    t.State = DlState.Done;
                    t.Error = null;
                    t.PendingManualReplace = false;
                    completed = true;
                }
                else
                {
                    t.PendingManualReplace = true;
                    t.State = DlState.Done;
                    t.Error = "新版本已下载（保留为 .new 文件，旧模型仍在原处）";
                    completed = false;
                    RaiseChanged();
                }
            }
            else
            {
                t.State = DlState.Done;
                t.Error = null;
                completed = true;
                _ = RecordNormalDownloadOriginAsync(t.Repo, t.RemoteRelPath ?? t.FileName, t.TargetPath);
            }
        }
        catch (OperationCanceledException)
        {
            if (t.CancelRequested) t.State = DlState.Canceled;
            else
            {
                t.State = DlState.Paused;
                SaveSidecar(t);
            }
            t.SpeedBps = 0;
        }
        catch (Exception ex)
        {
            t.State = DlState.Error;
            t.Error = FriendlyError(ex);
            t.SpeedBps = 0;
            SaveSidecar(t);
        }
        finally
        {
            t.Cts = null;
            t.Busy = false;
            RaiseChanged();
            if (completed) { try { TaskCompleted?.Invoke(t); } catch { } }
        }
    }

    /// <summary>对已经下载好但尚未替换的 .new 文件执行替换（供更新卡片上的「立即替换」按钮调用，不会重复下载）。</summary>
    public async Task<bool> ApplyPendingUpdateNowAsync(string finalLocalPath, string repo, string remotePath, string remoteOid)
    {
        bool ok = await ApplyPendingUpdateCoreAsync(finalLocalPath + ".new", finalLocalPath, repo, remotePath, remoteOid, askToStopEngine: true).ConfigureAwait(false);
        if (ok)
        {
            foreach (var t in Tasks.Where(x => x.PendingManualReplace && x.UpdateFinalPath != null && x.UpdateFinalPath.Equals(finalLocalPath, StringComparison.OrdinalIgnoreCase)))
            {
                t.PendingManualReplace = false;
                t.UpdateFinalPath = null;
                t.TargetPath = finalLocalPath;
                t.Error = null;
            }
            RaiseChanged();
        }
        return ok;
    }

    private static async Task<bool> ApplyPendingUpdateCoreAsync(string newPath, string finalPath, string repo, string remotePath, string remoteOid, bool askToStopEngine)
    {
        if (!File.Exists(newPath)) return false;

        try { File.Move(newPath, finalPath, true); RecordAndReturn(repo, remotePath, remoteOid, finalPath); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        if (!askToStopEngine || App.Current == null) return false;

        bool userAgreed = await App.Current.Dispatcher.InvokeAsync(() =>
        {
            var r = System.Windows.MessageBox.Show(
                $"新版本已下载完成！\n\n但旧模型文件当前正被运行中的引擎占用，无法直接覆盖：\n{finalPath}\n\n点击「是」：先自动停止引擎并立即替换为新版（替换后可在「引擎」页重新启动加载新版）。\n点击「否」：暂不替换，新版本保留在同目录的 .new 文件中，稍后可在模型页一键替换（不会重复下载）。",
                "模型更新 · 替换确认", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
            return r == System.Windows.MessageBoxResult.Yes;
        }).Task.ConfigureAwait(false);
        if (!userAgreed) return false;

        try
        {
            if (App.Server != null) await App.Server.StopAsync().ConfigureAwait(false);
        }
        catch { }

        for (int attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(2000).ConfigureAwait(false);
            try
            {
                File.Move(newPath, finalPath, true);
                RecordAndReturn(repo, remotePath, remoteOid, finalPath);
                await App.Current.Dispatcher.InvokeAsync(() =>
                    System.Windows.MessageBox.Show("已成功替换为最新版本模型！\n\n可到「引擎」页点击「启动」加载新版权重。", "模型更新完成", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        await App.Current.Dispatcher.InvokeAsync(() =>
            System.Windows.MessageBox.Show($"替换仍未成功（文件仍被其他程序占用）：\n{finalPath}\n\n新版文件已保存在：\n{newPath}\n\n关闭占用该文件的程序后，可在模型详情页点击「立即替换已下载新版」。", "模型更新 · 稍后替换", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning));
        return false;
    }

    private static void RecordAndReturn(string repo, string remotePath, string remoteOid, string finalPath)
    {
        long len = 0; try { len = new FileInfo(finalPath).Length; } catch { }
        ModelUpdateService.RecordOrigin(finalPath, repo, remotePath, remoteOid, len);
    }

    private static async Task RecordNormalDownloadOriginAsync(string repo, string remotePath, string localPath)
    {
        try
        {
            if (!File.Exists(localPath)) return;
            // 延迟几秒让文件句柄完全释放、磁盘落盘完成，再查询远程 LFS oid 存档
            await Task.Delay(3000).ConfigureAwait(false);
            string body = JsonSerializer.Serialize(new { paths = new[] { remotePath }, expand = true });
            // 使用独立短超时的实例查询，避免影响主下载器
            var tmp = new ModelDownloader();
            string? json = await tmp.PostOnlineJsonAsync($"api/models/{repo}/paths-info/main", body, 15).ConfigureAwait(false);
            string oid = "";
            long size = 0; try { size = new FileInfo(localPath).Length; } catch { }
            if (!string.IsNullOrWhiteSpace(json))
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    var e = doc.RootElement[0];
                    if (e.TryGetProperty("lfs", out var le) && le.ValueKind == JsonValueKind.Object && le.TryGetProperty("oid", out var lo))
                        oid = lo.GetString() ?? "";
                    if (string.IsNullOrEmpty(oid) && e.TryGetProperty("oid", out var to)) oid = to.GetString() ?? "";
                }
            }
            ModelUpdateService.RecordOrigin(localPath, repo, remotePath, oid, size);
        }
        catch { }
    }

    private async Task MonitorAsync(DownloadTask t, List<Seg> segs, CancellationToken ct)
    {
        long last = segs.Sum(s => Volatile.Read(ref s.Pos));
        var sw = Stopwatch.StartNew();
        double smooth = 0;
        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            long done = 0;
            foreach (var s in segs) done += Volatile.Read(ref s.Pos);
            double dt = sw.Elapsed.TotalSeconds;
            sw.Restart();
            double inst = dt > 0.05 ? Math.Max(0, (done - last) / dt) : 0;
            smooth = smooth <= 0 ? inst : smooth * 0.6 + inst * 0.4;
            t.Done = t.Total > 0 ? Math.Min(done, t.Total) : done;
            t.SpeedBps = smooth;
            last = done;
            if ((++tick & 1) == 0) SaveSidecar(t);   // 约每秒写一次边车
            RaiseChanged();
        }
    }

    private static async Task DownloadSegmentAsync(HttpClient http, DownloadTask t, SafeFileHandle handle, Seg seg, bool useRange, CancellationToken ct)
    {
        var buf = new byte[1 << 17];
        int failures = 0;
        long len = seg.End < 0 ? -1 : seg.End - seg.Start;   // 该段总长度；-1 = 未知
        while (!ct.IsCancellationRequested && (len < 0 || seg.Pos < len))
        {
            try
            {
                var url = t.Url ?? throw new IOException("下载地址为空");
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (useRange) req.Headers.Range = new RangeHeaderValue(seg.Start + seg.Pos, seg.End - 1);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    while (true)
                    {
                        int n = await stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        if (len > 0 && seg.Pos + n > len) n = (int)(len - seg.Pos);
                        if (n <= 0) break;
                        RandomAccess.Write(handle, buf.AsSpan(0, n), seg.Start + seg.Pos);
                        Volatile.Write(ref seg.Pos, seg.Pos + n);
                        if (len > 0 && seg.Pos >= len) break;
                    }
                    failures = 0;
                    if (len > 0 && seg.Pos < len) throw new IOException("连接提前结束");
                }
                else if (resp.StatusCode == HttpStatusCode.OK)
                {
                    // 服务器忽略了 Range 或返回整文件（单流模式：Start=0，Pos 即文件绝对偏移）
                    if (useRange) throw new IOException("下载源忽略了分段请求");
                    if (seg.Pos > 0) throw new IOException("下载源不支持断点续传，请取消后重新下载");
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    while (true)
                    {
                        int n = await stream.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        RandomAccess.Write(handle, buf.AsSpan(0, n), seg.Start + seg.Pos);
                        Volatile.Write(ref seg.Pos, seg.Pos + n);
                    }
                    seg.End = seg.Start + seg.Pos;
                    len = seg.Pos;
                    break;
                }
                else
                {
                    throw new IOException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or OperationCanceledException)
            {
                if (!useRange && seg.Pos > 0)
                    throw new IOException("下载中断：" + FriendlyError(ex), ex);
                failures++;
                if (failures > 6) throw new IOException($"多次重试仍失败：{FriendlyError(ex)}", ex);
                try { await Task.Delay(Math.Min(8000, 800 * failures), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
            }
        }
    }
}