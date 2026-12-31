using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BasaltDesktop.Services;

public sealed class HfPoolRecord
{
    public string Repo { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Downloads { get; set; }
    public long Likes { get; set; }
    public List<string> Tags { get; set; } = new();
}

public sealed class RecentModelRecord
{
    public string Repo { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Downloads { get; set; }
    public long Likes { get; set; }
    public List<string> Tags { get; set; } = new();
    public List<RecentWeightFile> Files { get; set; } = new();
}

public sealed class RecentWeightFile
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
}

public sealed class RecentFetchResult
{
    public List<RecentModelRecord> Items = new();
    public DateTimeOffset FetchedAt;
    public int CandidateCount;
    public int InspectedCount;
    public string? Error;
}

/// <summary>Hugging Face 近 48 小时 Basalt 模型仓库抓取、真实 .basalt 文件核验与中文详细说明生成。</summary>
public static class RecentModelService
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(48);
    private const string CacheFileName = "recent-models.json";
    private static string CacheFileNameFor(string mode) => mode switch
    {
        "downloads" => "ranked-models-downloads.json",
        "likes" => "ranked-models-likes.json",
        _ => CacheFileName,
    };
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static string CachePath => Path.Combine(AppPaths.DataDir, CacheFileName);

    public static (List<RecentModelRecord> Items, DateTimeOffset FetchedAt) LoadCache(string mode = "latest")
    {
        try
        {
            string path = Path.Combine(AppPaths.DataDir, CacheFileNameFor(mode));
            if (!File.Exists(path)) return (new(), DateTimeOffset.MinValue);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var at = root.TryGetProperty("fetchedAt", out var fa) ? fa.GetDateTimeOffset() : DateTimeOffset.MinValue;
            var items = root.TryGetProperty("items", out var ia) ? ia.Deserialize<List<RecentModelRecord>>(JsonOpts) : null;
            return (items ?? new(), at);
        }
        catch { return (new(), DateTimeOffset.MinValue); }
    }

    private static void SaveCache(List<RecentModelRecord> items, DateTimeOffset fetchedAt, string mode = "latest")
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var json = JsonSerializer.Serialize(new { fetchedAt, items }, JsonOpts);
            File.WriteAllText(Path.Combine(AppPaths.DataDir, CacheFileNameFor(mode)), json, new UTF8Encoding(false));
        }
        catch { }
    }

    // ============================================================ 动态模型家族（全部从 Hugging Face 实时归纳）

    private static string PoolCacheFile => Path.Combine(AppPaths.DataDir, "hf-family-pool.json");

    public static List<HfPoolRecord> LoadPoolCache()
    {
        try
        {
            if (!File.Exists(PoolCacheFile)) return new();
            using var doc = JsonDocument.Parse(File.ReadAllText(PoolCacheFile));
            var root = doc.RootElement;
            if (root.TryGetProperty("items", out var ia))
                return ia.Deserialize<List<HfPoolRecord>>(JsonOpts) ?? new();
        }
        catch { }
        return new();
    }

    private static void SavePoolCache(List<HfPoolRecord> items)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(PoolCacheFile, JsonSerializer.Serialize(new { fetchedAt = DateTimeOffset.UtcNow, items }, JsonOpts), new UTF8Encoding(false));
        }
        catch { }
    }

    private static bool IsModifierToken(string tok)
    {
        // 通用量化格式/微调修饰词，不作为家族名；不写任何具体模型家族名
        return Regex.IsMatch(tok, @"^(?:\d.*|nvfp\d*|fp\d+|bf\d+|mxfp\d*|int\d+|q\d+[a-z0-9.]*|iq\d[a-z0-9.]*|stq|gsq|fitq|ftq|trellis|awq|gptq|quant\w*|uncensored|abliterated|heretic|unbound|swift|chat|instruct|basalt|native|mtp|dflash\d*|gguf|it|preview|base)$", RegexOptions.IgnoreCase);
    }

    /// <summary>从模型本名或 HF base_model 标签中按通用规则提取字母词根作为家族键（如 Qwen4→Qwen、Muse→Muse、DeepSeek→DeepSeek、Hy4→Hy4）。</summary>
    public static string FamilyKeyOf(string repoOrName, IEnumerable<string>? tags = null)
    {
        var candidates = new List<string>();
        if (tags != null)
        {
            foreach (var t in tags)
            {
                if (t == null || !t.StartsWith("base_model:", StringComparison.OrdinalIgnoreCase)) continue;
                string b = t["base_model:".Length..].Replace("quantized:", "", StringComparison.OrdinalIgnoreCase);
                int sp = b.LastIndexOf('/');
                b = sp >= 0 && sp < b.Length - 1 ? b[(sp + 1)..] : b;
                if (b.Length > 0 && !candidates.Contains(b)) candidates.Add(b);
            }
        }
        string raw = repoOrName ?? "";
        int lastSlash = raw.LastIndexOf('/');
        string tail = lastSlash >= 0 && lastSlash < raw.Length - 1 ? raw[(lastSlash + 1)..] : raw;
        tail = tail.Replace(".basalt", "", StringComparison.OrdinalIgnoreCase);
        if (tail.Length > 0 && !candidates.Contains(tail)) candidates.Add(tail);

        foreach (var c in candidates)
        {
            var tokens = c.Split(new[] { '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var tok0 in tokens)
            {
                string tok = tok0.Trim('.');
                if (tok.Length == 0 || IsModifierToken(tok)) continue;
                var m = Regex.Match(tok, @"^([A-Za-z]+)(\d+)?(?:\.\d+)?.*$");
                if (!m.Success) continue;
                string letters = m.Groups[1].Value;
                string digits = m.Groups[2].Success ? m.Groups[2].Value : "";
                if (letters.Length < 3 && !(letters.Length == 2 && digits.Length == 1)) continue;
                string key = letters.Length >= 3 ? letters : letters + digits;
                // 小写全拼词根转成首字母大写显示；全大写缩写（GLM/ERNIE）保持大写
                if (key.All(char.IsLower)) key = char.ToUpperInvariant(key[0]) + key.Substring(1);
                return key;
            }
        }
        return "其他";
    }

    /// <summary>从 Hugging Face 实时拉取 Basalt 仓库池（多路排序各取前 300 去重），用于动态归纳家族列表。带磁盘缓存。</summary>
    public static async Task<(List<HfPoolRecord> Items, string? Error)> FetchFamilyPoolAsync(ModelDownloader downloader, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        const string expand = "expand[]=lastModified&expand[]=createdAt&expand[]=tags&expand[]=downloads&expand[]=likes";
        var queries = new[]
        {
            $"api/models?filter=basalt&sort=downloads&direction=-1&limit=300&{expand}",
            $"api/models?filter=basalt&sort=likes&direction=-1&limit=300&{expand}",
            $"api/models?filter=basalt&sort=lastModified&direction=-1&limit=300&{expand}",
            $"api/models?search=basalt&sort=downloads&direction=-1&limit=300&{expand}",
        };

        var map = new Dictionary<string, HfPoolRecord>(StringComparer.OrdinalIgnoreCase);
        int okQueries = 0;
        string? lastErr = null;
        for (int qi = 0; qi < queries.Length; qi++)
        {
            progress?.Report($"正在从 Hugging Face 获取模型家族分布（{qi + 1}/{queries.Length}）…");
            string? text;
            try { text = await FetchHostOrderedTextAsync(downloader, queries[qi], 15, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            if (string.IsNullOrWhiteSpace(text)) { lastErr = "部分 Hugging Face 查询失败"; continue; }
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                okQueries++;
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    string id = Str(e, "id");
                    if (id.Length == 0) continue;
                    DateTimeOffset lm = DateTimeOffset.MinValue, ca = DateTimeOffset.MinValue;
                    if (e.TryGetProperty("lastModified", out var lme) && lme.ValueKind == JsonValueKind.String) DateTimeOffset.TryParse(lme.GetString(), out lm);
                    if (e.TryGetProperty("createdAt", out var cae) && cae.ValueKind == JsonValueKind.String) DateTimeOffset.TryParse(cae.GetString(), out ca);
                    long dl = Num(e, "downloads"), lk = Num(e, "likes");
                    var tags = new List<string>();
                    if (e.TryGetProperty("tags", out var te) && te.ValueKind == JsonValueKind.Array)
                        foreach (var x in te.EnumerateArray()) { var s = x.GetString(); if (!string.IsNullOrWhiteSpace(s)) tags.Add(s); }

                    if (map.TryGetValue(id, out var exist))
                    {
                        if (dl > exist.Downloads) exist.Downloads = dl;
                        if (lk > exist.Likes) exist.Likes = lk;
                        if (lm > exist.UpdatedAt) exist.UpdatedAt = lm;
                        foreach (var tg in tags) if (!exist.Tags.Contains(tg)) exist.Tags.Add(tg);
                    }
                    else
                    {
                        map[id] = new HfPoolRecord { Repo = id, Downloads = dl, Likes = lk, UpdatedAt = lm, CreatedAt = ca, Tags = tags };
                    }
                }
            }
            catch { lastErr = "Hugging Face 家族数据解析失败"; }
        }

        var list = map.Values.OrderByDescending(r => r.Downloads).ToList();
        if (list.Count > 0)
        {
            SavePoolCache(list);
            return (list, okQueries < queries.Length ? lastErr : null);
        }
        return (LoadPoolCache(), lastErr ?? "未能从 Hugging Face 获取家族列表");
    }

    private static string FamilyCacheFile(string fam)
    {
        string safe = Regex.Replace(fam, @"[^A-Za-z0-9._-]", "_");
        return Path.Combine(AppPaths.DataDir, $"hf-family-{safe}.json");
    }

    public static List<RecentModelRecord> LoadFamilyCache(string fam)
    {
        try
        {
            string p = FamilyCacheFile(fam);
            if (!File.Exists(p)) return new();
            using var doc = JsonDocument.Parse(File.ReadAllText(p));
            if (doc.RootElement.TryGetProperty("items", out var ia))
                return ia.Deserialize<List<RecentModelRecord>>(JsonOpts) ?? new();
        }
        catch { }
        return new();
    }

    private static void SaveFamilyCache(string fam, List<RecentModelRecord> items)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(FamilyCacheFile(fam), JsonSerializer.Serialize(new { fetchedAt = DateTimeOffset.UtcNow, items }, JsonOpts), new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>针对某个家族，从 HF 仓库池 + 实时 search 合并候选，核验真实 .basalt 文件并按当前排序指标返回完整模型列表。</summary>
    public static async Task<RecentFetchResult> FetchFamilyModelsAsync(ModelDownloader downloader, List<CatalogModel> baseCatalog, string familyKey, List<HfPoolRecord> pool, CancellationToken ct = default)
    {
        var candMap = new Dictionary<string, HfPoolRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in pool)
            if (FamilyKeyOf(r.Repo, r.Tags) == familyKey)
                candMap[r.Repo] = r;

        // 再从 HF 直接 search 一次该家族关键词，覆盖不在池前 300 里的同家族仓库
        const string expand = "expand[]=lastModified&expand[]=createdAt&expand[]=tags&expand[]=downloads&expand[]=likes";
        string? searchText = null;
        try { searchText = await FetchHostOrderedTextAsync(downloader, $"api/models?filter=basalt&search={Uri.EscapeDataString(familyKey)}&sort=downloads&direction=-1&limit=100&{expand}", 12, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            try
            {
                using var doc = JsonDocument.Parse(searchText);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        string id = Str(e, "id");
                        if (id.Length == 0) continue;
                        var tags = new List<string>();
                        if (e.TryGetProperty("tags", out var te) && te.ValueKind == JsonValueKind.Array)
                            foreach (var x in te.EnumerateArray()) { var s = x.GetString(); if (!string.IsNullOrWhiteSpace(s)) tags.Add(s); }
                        if (FamilyKeyOf(id, tags) != familyKey) continue; // 只保留真正属于该词根家族的模型，排除名字里顺带提及的其它家族
                        DateTimeOffset lm = DateTimeOffset.MinValue, ca = DateTimeOffset.MinValue;
                        if (e.TryGetProperty("lastModified", out var lme) && lme.ValueKind == JsonValueKind.String) DateTimeOffset.TryParse(lme.GetString(), out lm);
                        if (e.TryGetProperty("createdAt", out var cae) && cae.ValueKind == JsonValueKind.String) DateTimeOffset.TryParse(cae.GetString(), out ca);
                        candMap[id] = new HfPoolRecord { Repo = id, Downloads = Num(e, "downloads"), Likes = Num(e, "likes"), UpdatedAt = lm, CreatedAt = ca, Tags = tags };
                    }
                }
            }
            catch { }
        }

        var ordered = candMap.Values.OrderByDescending(x => x.Downloads).ThenByDescending(x => x.Likes).Take(70).ToList();
        var results = new List<RecentModelRecord>();
        var gate = new SemaphoreSlim(6);
        int done = 0;
        var tasks = ordered.Select(async r =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var files = await FetchRepoBasaltFilesAsync(downloader, r.Repo, ct).ConfigureAwait(false);
                if (files.Count > 0)
                {
                    lock (results)
                    {
                        results.Add(new RecentModelRecord
                        {
                            Repo = r.Repo, CreatedAt = r.CreatedAt, UpdatedAt = r.UpdatedAt,
                            Downloads = r.Downloads, Likes = r.Likes, Tags = r.Tags, Files = files,
                        });
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            finally { gate.Release(); Interlocked.Increment(ref done); }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var items = results.OrderByDescending(r => r.Downloads).ToList();
        if (items.Count > 0)
        {
            SaveFamilyCache(familyKey, items);
            Register(items, baseCatalog);
            return new RecentFetchResult { Items = items, FetchedAt = DateTimeOffset.UtcNow, CandidateCount = candMap.Count, InspectedCount = ordered.Count };
        }
        var cached = LoadFamilyCache(familyKey);
        return new RecentFetchResult { Items = cached, FetchedAt = cached.Count > 0 ? DateTimeOffset.Now : DateTimeOffset.MinValue, CandidateCount = candMap.Count, InspectedCount = ordered.Count, Error = "在线核验未完成，已回退缓存" };
    }

    /// <summary>按指定维度（latest / downloads / likes）从 Hugging Face 拉取仓库并核验真实 .basalt 文件，不限 48 小时窗口。</summary>
    public static async Task<RecentFetchResult> FetchRankedAsync(ModelDownloader downloader, List<CatalogModel> baseCatalog, string mode, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var candidates = new Dictionary<string, (DateTimeOffset Created, DateTimeOffset Updated, long Downloads, long Likes, List<string> Tags)>(StringComparer.OrdinalIgnoreCase);
        string hfSort = mode switch
        {
            "downloads" => "downloads",
            "likes" => "likes",
            _ => "lastModified",
        };
        string modeLabel = mode switch
        {
            "downloads" => "按下载量",
            "likes" => "按星标",
            _ => "按最新更新",
        };

        const string expand = "expand[]=lastModified&expand[]=createdAt&expand[]=tags&expand[]=downloads&expand[]=likes";
        var queries = new[]
        {
            $"api/models?filter=basalt&sort={hfSort}&direction=-1&limit=100&{expand}",
            $"api/models?search=basalt&sort={hfSort}&direction=-1&limit=100&{expand}",
        };
        string? listError = null;
        for (int qi = 0; qi < queries.Length; qi++)
        {
            var q = queries[qi];
            progress?.Report($"[{modeLabel}] 正在拉取 Hugging Face 候选列表（{qi + 1}/{queries.Length}）…");
            string? text;
            try { text = await FetchHostOrderedTextAsync(downloader, q, 12, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            if (string.IsNullOrWhiteSpace(text)) { listError = "部分 Hugging Face 搜索请求失败（超时或限流）"; continue; }
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    var id = Str(e, "id");
                    if (id.Length == 0) continue;
                    DateTimeOffset lm = DateTimeOffset.MinValue;
                    if (e.TryGetProperty("lastModified", out var lmEl) && lmEl.ValueKind == JsonValueKind.String)
                        DateTimeOffset.TryParse(lmEl.GetString(), out lm);
                    if (mode == "latest" && lm == DateTimeOffset.MinValue) continue;
                    DateTimeOffset created = DateTimeOffset.MinValue;
                    if (DateTimeOffset.TryParse(Str(e, "createdAt"), out var ca)) created = ca;
                    long downloads = Num(e, "downloads"), likes = Num(e, "likes");
                    var tags = new List<string>();
                    if (e.TryGetProperty("tags", out var te) && te.ValueKind == JsonValueKind.Array)
                        foreach (var t in te.EnumerateArray()) { var s = t.GetString(); if (!string.IsNullOrWhiteSpace(s)) tags.Add(s); }
                    candidates[id] = (created, lm, downloads, likes, tags);
                }
            }
            catch { listError = "Hugging Face 返回的列表格式无法解析"; }
        }

        IEnumerable<KeyValuePair<string, (DateTimeOffset Created, DateTimeOffset Updated, long Downloads, long Likes, List<string> Tags)>> orderedEnum = mode switch
        {
            "downloads" => candidates.OrderByDescending(kv => kv.Value.Downloads).ThenByDescending(kv => kv.Value.Likes),
            "likes" => candidates.OrderByDescending(kv => kv.Value.Likes).ThenByDescending(kv => kv.Value.Downloads),
            _ => candidates.OrderByDescending(kv => kv.Value.Updated),
        };
        var ordered = orderedEnum.Take(80).ToList();
        var results = new List<RecentModelRecord>();
        var gate = new SemaphoreSlim(6);
        int doneCount = 0;
        var tasks = ordered.Select(async kv =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var repo = kv.Key;
                var files = await FetchRepoBasaltFilesAsync(downloader, repo, ct).ConfigureAwait(false);
                if (files.Count > 0)
                {
                    lock (results)
                    {
                        results.Add(new RecentModelRecord
                        {
                            Repo = repo, CreatedAt = kv.Value.Created, UpdatedAt = kv.Value.Updated,
                            Downloads = kv.Value.Downloads, Likes = kv.Value.Likes, Tags = kv.Value.Tags, Files = files,
                        });
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            finally
            {
                gate.Release();
                var d = Interlocked.Increment(ref doneCount);
                if (d % 4 == 0 || d == ordered.Count)
                    progress?.Report($"[{modeLabel}] 正在核验各仓库真实 .basalt 权重文件：{d}/{ordered.Count} 已检查（已确认 {results.Count} 个）…");
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var items = mode switch
        {
            "downloads" => results.OrderByDescending(r => r.Downloads).ThenByDescending(r => r.Likes).ToList(),
            "likes" => results.OrderByDescending(r => r.Likes).ThenByDescending(r => r.Downloads).ToList(),
            _ => results.OrderByDescending(r => r.UpdatedAt).ToList(),
        };
        if (items.Count > 0)
        {
            SaveCache(items, now, mode);
            Register(items, baseCatalog);
            return new RecentFetchResult { Items = items, FetchedAt = now, CandidateCount = candidates.Count, InspectedCount = ordered.Count };
        }
        var (cached, cachedAt) = LoadCache(mode);
        return new RecentFetchResult { Items = cached, FetchedAt = cachedAt, CandidateCount = candidates.Count, InspectedCount = ordered.Count, Error = listError ?? "未获取到在线结果" };
    }

    private static string? _preferredHost;

    /// <summary>按当前网络下实测更快的源优先请求；一旦某源成功就记住它，后续几十个仓库不再在慢源上逐个等超时。</summary>
    private static async Task<string?> FetchHostOrderedTextAsync(ModelDownloader downloader, string relativePath, int timeoutSec, CancellationToken ct)
    {
        var hosts = ModelDownloader.HostCandidates().ToList();
        if (_preferredHost != null && hosts.Contains(_preferredHost))
        {
            hosts.Remove(_preferredHost);
            hosts.Insert(0, _preferredHost);
        }
        foreach (var host in hosts)
        {
            ct.ThrowIfCancellationRequested();
            var fullUrl = host.TrimEnd('/') + "/" + relativePath.TrimStart('/');
            var text = await downloader.GetOnlineTextAsync(fullUrl, timeoutSec, ct, singleUrlOnly: true).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text))
            {
                _preferredHost = host;
                return text;
            }
        }
        return null;
    }

    public static async Task<RecentFetchResult> FetchAsync(ModelDownloader downloader, List<CatalogModel> baseCatalog, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.Subtract(Window);
        var candidates = new Dictionary<string, (DateTimeOffset Created, DateTimeOffset Updated, long Downloads, long Likes, List<string> Tags)>(StringComparer.OrdinalIgnoreCase);

        var queries = new[]
        {
            "api/models?filter=basalt&sort=lastModified&direction=-1&limit=100",
            "api/models?search=basalt&sort=lastModified&direction=-1&limit=100",
        };
        string? listError = null;
        for (int qi = 0; qi < queries.Length; qi++)
        {
            var q = queries[qi];
            progress?.Report($"正在拉取 Hugging Face 候选列表（{qi + 1}/{queries.Length}）…");
            string? text;
            try { text = await FetchHostOrderedTextAsync(downloader, q, 12, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            if (string.IsNullOrWhiteSpace(text)) { listError = "部分 Hugging Face 搜索请求失败（超时或限流）"; continue; }
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    var id = Str(e, "id");
                    if (id.Length == 0 || !e.TryGetProperty("lastModified", out var lmEl)) continue;
                    if (!DateTimeOffset.TryParse(lmEl.GetString(), out var lm)) continue;
                    if (lm < cutoff) continue; // 已按更新时间倒序，超出 48h 后跳过
                    DateTimeOffset created = now;
                    if (DateTimeOffset.TryParse(Str(e, "createdAt"), out var ca)) created = ca;
                    long downloads = Num(e, "downloads"), likes = Num(e, "likes");
                    var tags = new List<string>();
                    if (e.TryGetProperty("tags", out var te) && te.ValueKind == JsonValueKind.Array)
                        foreach (var t in te.EnumerateArray()) { var s = t.GetString(); if (!string.IsNullOrWhiteSpace(s)) tags.Add(s); }
                    candidates[id] = (created, lm, downloads, likes, tags);
                }
            }
            catch { listError = "Hugging Face 返回的列表格式无法解析"; }
        }

        var ordered = candidates.OrderByDescending(kv => kv.Value.Updated).Take(120).ToList();
        var results = new List<RecentModelRecord>();
        var gate = new SemaphoreSlim(12);
        int doneCount = 0;
        var tasks = ordered.Select(async kv =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var repo = kv.Key;
                var files = await FetchRepoBasaltFilesAsync(downloader, repo, ct).ConfigureAwait(false);
                if (files.Count > 0)
                {
                    lock (results)
                    {
                        results.Add(new RecentModelRecord
                        {
                            Repo = repo, CreatedAt = kv.Value.Created, UpdatedAt = kv.Value.Updated,
                            Downloads = kv.Value.Downloads, Likes = kv.Value.Likes, Tags = kv.Value.Tags, Files = files,
                        });
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            finally
            {
                gate.Release();
                var d = Interlocked.Increment(ref doneCount);
                if (d % 4 == 0 || d == ordered.Count)
                    progress?.Report($"正在核验各仓库真实 .basalt 权重文件：{d}/{ordered.Count} 已检查（已确认 {results.Count} 个）…");
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var items = results.OrderByDescending(r => r.UpdatedAt).ToList();
        if (items.Count > 0)
        {
            SaveCache(items, now);
            Register(items, baseCatalog);
            return new RecentFetchResult { Items = items, FetchedAt = now, CandidateCount = candidates.Count, InspectedCount = ordered.Count };
        }
        // 在线整体失败时退回缓存，但明确告知用户缓存时间，绝不冒充实时结果
        var (cached, cachedAt) = LoadCache();
        return new RecentFetchResult { Items = cached, FetchedAt = cachedAt, CandidateCount = candidates.Count, InspectedCount = ordered.Count, Error = listError ?? "未获取到在线结果" };
    }

    private static async Task<List<RecentWeightFile>> FetchRepoBasaltFilesAsync(ModelDownloader downloader, string repo, CancellationToken ct)
    {
        var text = await FetchHostOrderedTextAsync(downloader, $"api/models/{repo}/tree/main?recursive=true", 10, ct).ConfigureAwait(false);
        var files = new List<RecentWeightFile>();
        if (string.IsNullOrWhiteSpace(text)) return files;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return files;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var p = Str(e, "path");
                if (!p.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase)) continue;
                long size = Num(e, "size");
                files.Add(new RecentWeightFile { Path = p, Size = size });
            }
        }
        catch { }
        return files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static long Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    // ============================================================ 注册到模型目录

    public static void Register(IEnumerable<RecentModelRecord> items, List<CatalogModel> baseCatalog)
    {
        foreach (var r in items)
        {
            foreach (var f in r.Files)
                if (f.Size > 0) RememberSizeSafe(r.Repo, f.Path, f.Size);
            var cm = BuildCatalogModel(r, baseCatalog);
            ModelCatalog.DynamicIntros[cm.Id] = BuildIntro(r, cm, baseCatalog);
            ModelCatalog.RegisterDynamicRepo(r.Repo);
            if (ModelCatalog.RepoCreated is IDictionary<string, string> dc && r.CreatedAt > DateTimeOffset.MinValue)
                dc[r.Repo] = r.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd");
            if (ModelCatalog.RepoUpdated is IDictionary<string, string> du && r.UpdatedAt > DateTimeOffset.MinValue)
                du[r.Repo] = r.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd");
        }
    }

    private static ModelDownloader? _sizeSink;
    public static void AttachDownloader(ModelDownloader d) => _sizeSink = d;
    private static void RememberSizeSafe(string repo, string file, long size) => _sizeSink?.RememberSize(repo, file, size);

    public static CatalogModel BuildCatalogModel(RecentModelRecord r, List<CatalogModel> baseCatalog)
    {
        var baseM = MatchBase(baseCatalog, r.Repo);
        var tags = string.Join(" ", r.Tags).ToLowerInvariant();
        var nameLower = r.Repo.ToLowerInvariant();
        var type = baseM?.Type ?? "";
        if (type.Length == 0)
        {
            if (tags.Contains("moe") || nameLower.Contains("moe") || Regex.IsMatch(nameLower, @"\d+b-a\d+b")) type = "moe";
            else type = "dense";
        }
        var input = baseM != null ? new List<string>(baseM.Input) : new List<string> { "text" };
        if (tags.Contains("image-text-to-text") || tags.Contains("multimodal"))
        {
            if (!input.Contains("image")) input.Add("image");
        }
        int ctx = baseM?.MaxContext ?? 0;
        var ctxMatch = Regex.Match(r.Repo, @"\b(128K|256K|512K|1M)\b", RegexOptions.IgnoreCase);
        if (ctx == 0 && ctxMatch.Success) ctx = ctxMatch.Value.ToUpperInvariant() == "1M" ? 1048576 : int.Parse(ctxMatch.Value.TrimEnd('K')) * 1024;

        return new CatalogModel
        {
            Id = "hf:" + r.Repo,
            Name = r.Repo.Split('/').Last().Replace(".basalt", "", StringComparison.OrdinalIgnoreCase),
            Type = type,
            MaxContext = ctx,
            ContextIsReference = ctx > 0,
            Input = input,
            MaxGpus = baseM?.MaxGpus ?? 1,
            ExpertsInRam = baseM?.ExpertsInRam ?? true,
            Pack = "https://huggingface.co/" + r.Repo,
            Packs = r.Files.Select(f => f.Path).ToList(),
            Guide = baseM?.Guide,
            Recommend = baseM?.Recommend,
        };
    }

    public static CatalogModel? MatchBase(List<CatalogModel> all, string text)
    {
        string norm = Regex.Replace(text, "[-_. /]", "").ToLowerInvariant();
        CatalogModel? best = null; int bestLen = 0;
        foreach (var m in all)
        {
            string idn = Regex.Replace(m.Id, "[-_. /]", "").ToLowerInvariant();
            if (idn.Length >= 4 && norm.Contains(idn, StringComparison.Ordinal) && idn.Length > bestLen) { best = m; bestLen = idn.Length; }
        }
        return best;
    }

    public static string AgeText(DateTimeOffset at)
    {
        if (at == DateTimeOffset.MinValue) return "时间未标注";
        var span = DateTimeOffset.UtcNow - at;
        if (span.TotalMinutes < 1) return "刚刚更新";
        if (span.TotalHours < 1) return $"{Math.Max(1, (int)span.TotalMinutes)} 分钟前更新";
        if (span.TotalHours < 48) return $"{(int)span.TotalHours} 小时前更新";
        return at.ToLocalTime().ToString("MM-dd HH:mm") + " 更新";
    }

    private static ModelIntro BuildIntro(RecentModelRecord r, CatalogModel m, List<CatalogModel> baseCatalog)
    {
        var baseM = MatchBase(baseCatalog, r.Repo);
        ModelIntro? baseIntro = null;
        if (baseM != null) ModelCatalog.Intros.TryGetValue(baseM.Id, out baseIntro);

        bool isNewRepo = r.CreatedAt >= DateTimeOffset.UtcNow.Subtract(Window);
        bool recent48 = r.UpdatedAt >= DateTimeOffset.UtcNow.Subtract(Window);
        string kind = recent48 ? (isNewRepo ? "近 48 小时新创建的仓库" : "近 48 小时内更新的既有仓库") : "已核验 .basalt 权重的社区仓库";
        string shortRepo = r.Repo.Split('/').Last();
        string tagsText = r.Tags.Where(t => !t.StartsWith("region:") && !t.StartsWith("base_model:")).Take(14).ToList() is { Count: > 0 } tl
            ? string.Join(" / ", tl) : "未填写标签";

        // 架构特征识别
        var features = new List<string>();
        string low = (r.Repo + " " + tagsText).ToLowerInvariant();
        void Feat(bool cond, string s) { if (cond && !features.Contains(s)) features.Add(s); }
        Feat(low.Contains("uncensored") || low.Contains("heretic") || low.Contains("abliterated") || low.Contains("unbound") || low.Contains("libershift"), "无审查 / 去审查倾向微调（拒绝回答限制更少，但安全和事实可靠性需要自行评估）");
        Feat(low.Contains("swift") || low.Contains("thinking") || low.Contains("reasoning"), "偏推理 / 思考链风格（通常思考 token 更多或强调推理过程）");
        Feat(low.Contains("moe") || low.Contains("moe") || Regex.IsMatch(low, @"\d+b-a\d+b"), "MoE 混合专家架构（每次只激活部分专家，若引擎支持专家驻留内存，可借助大内存运行）");
        Feat(low.Contains("vision") || low.Contains("multimodal") || low.Contains("vl") || m.Input.Contains("image"), "带视觉 / 多模态能力或标签（能否加载视觉模块取决于仓库说明与引擎支持）");
        Feat(low.Contains("mamba") || low.Contains("nemotron"), "Nemotron / 混合状态空间架构标签（对 Basalt 内核支持要求更高，务必先核对引擎版本）");
        Feat(low.Contains("dflash") || low.Contains("draft") || low.Contains("spec"), "带草稿 / 推测解码相关标签（可能内置草稿器以加速解码）");

        var quantKinds = new List<string>();
        foreach (var f in r.Files)
        {
            var fn = f.Path;
            var qi = Advisor.ParseQuant(fn, null);
            string q = DescribeQuant(fn, qi);
            if (!quantKinds.Contains(q)) quantKinds.Add(q);
        }

        string totalText = r.Files.Count > 0 ? $"{r.Files.Count} 个 .basalt 权重文件，单文件 {SizeText(r.Files.Min(f => f.Size))} ~ {SizeText(r.Files.Max(f => f.Size))}" : "暂未读到 .basalt 文件";
        string createdFull = r.CreatedAt > DateTimeOffset.MinValue ? r.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "未标注";
        string updatedFull = r.UpdatedAt > DateTimeOffset.MinValue ? r.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "未标注";
        string updatedShort = r.UpdatedAt > DateTimeOffset.MinValue ? r.UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm") + " 更新" : "时间未标注";
        var sb = new StringBuilder();
        sb.AppendLine($"仓库 {r.Repo}：首次创建 {createdFull}，最后更新 {updatedFull}（{AgeText(r.UpdatedAt)}）。");
        sb.AppendLine("提示：Hugging Face 的 lastModified 只代表仓库最后一次提交时间（改权重或改 README 都会刷新），不等同于新模型发布。");
        sb.AppendLine($"已核验仓库内存在 {totalText}。{tagsText}");
        sb.AppendLine();
        sb.AppendLine("正在拉取该仓库的 Hugging Face 模型卡（README）原文… 读取完成后，这里会自动替换为基于模型卡逐层格式表、上游血缘、引擎版本要求、实测数据和未测声明的深度中文分析；下方同步展示模型卡原文的完整中文译版（不再使用按名称猜测的模板介绍）。");

        var highlights = new List<string>
        {
            $"更新状态：{kind} · 首次上传 {createdFull} · 最近更新 {updatedFull} · 下载 {r.Downloads:N0} · 点赞 {r.Likes:N0}",
            $"真实包核验：仓库文件树中实测存在 {r.Files.Count} 个 .basalt 文件（已排除只有 basalt 标签、没有 Basalt 权重文件的仓库）",
            "量化与格式：" + (quantKinds.Count > 0 ? string.Join("；", quantKinds.Take(6)) : "见各文件适配建议"),
        };
        if (baseM != null) highlights.Add($"同系列参考：{baseM.Name}（{ModelCatalog.TypeLabel(m.Type)}，输入 {ModelCatalog.Modality(m.Input)}）");
        var minSize = r.Files.Count > 0 ? r.Files.Min(f => f.Size) / 1024.0 / 1024 / 1024 : 0;
        highlights.Add(minSize switch
        {
            0 => "体积提示：仓库文件大小暂未返回，请点「适配建议」重新拉取文件大小。",
            < 8 => $"体积提示：最小单包约 {minSize:F1} GiB，属于小模型/小档位，8GB 显存较容易承载（仍需预留 KV 缓存）。",
            < 22 => $"体积提示：最小单包约 {minSize:F1} GiB，超过 8GB 显存但可在内存分担下尝试运行，速度取决于激活参数量。",
            _ => $"体积提示：最小单包约 {minSize:F1} GiB，主要靠内存/专家驻留运行，适合 MoE 或分层加载，不指望全部放进 8GB 显存。",
        });

        var notes = new List<string>();
        bool customFormat = Regex.IsMatch(r.Repo, "STQ|MORAX|Trellis|FITQ|GSQ|SpinQuant|SINQ|QTIP|HiFloat|MXFP6", RegexOptions.IgnoreCase)
                         || r.Tags.Any(t => t is "stq" or "trellis" or "pair1" or "morax");
        if (customFormat) notes.Add("兼容性提醒：仓库名或标签含 STQ / MORAX / Trellis / FITQ 等较新的量化格式。不同量化格式对 Basalt 引擎版本与补丁的要求不同，下载前请先确认仓库模型卡是否写明所需引擎版本。");
        var partFiles = r.Files.Where(f => Regex.IsMatch(f.Path, @"-0[123](?=\.basalt)|part0?1", RegexOptions.IgnoreCase)).ToList();
        if (partFiles.Count > 0) notes.Add("分卷提醒：检测到 -01 / -02 这类分卷文件。若模型卡要求多卷合用，必须把所有分卷下载到同一目录，不能只下一个文件。");
        bool externalPle = low.Contains("external-ple") || low.Contains("external ple");
        if (externalPle) notes.Add("PLE 提醒：仓库说明标注需要额外外部 PLE 嵌入表，下载权重之外还要按模型卡补齐对应文件。");
        notes.Add("数据范围：来自 Hugging Face 的 basalt 相关标签与关键词搜索结果，且已逐一核验仓库文件树中存在 .basalt 权重文件（不限时间窗口，避免遗漏经典热门模型）。列表排序以当前下拉菜单所选方式（按下载量 / 按最新 / 按星标）为准。");

        var packNotes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in r.Files)
        {
            var qi = Advisor.ParseQuant(f.Path, null);
            packNotes[f.Path] = $"{DescribeQuant(f.Path, qi)} · {SizeText(f.Size)}" + (r.UpdatedAt >= DateTimeOffset.UtcNow.Subtract(Window) ? " · 仓库近2天有更新" : "");
        }

        return new ModelIntro
        {
            Tagline = $"{kind} · {updatedShort} · {r.Files.Count} 个 Basalt 权重包 · 作者 {r.Repo.Split('/')[0]}",
            Summary = sb.ToString(),
            Highlights = highlights,
            Note = string.Join("\n", notes),
            ParamsB = baseIntro?.ParamsB ?? ParseParam(low, false),
            ActiveB = baseIntro?.ActiveB ?? ParseParam(low, true),
            PackNotes = packNotes,
        };
    }

    private static double ParseParam(string low, bool active)
    {
        var m = active
            ? Regex.Match(low, @"a(\d+(?:\.\d+)?)b")
            : Regex.Match(low, @"\b(\d+(?:\.\d+)?)b(?:-a\d+(?:\.\d+)?b)?");
        return m.Success && double.TryParse(m.Groups[1].Value, out var v) ? v : 0;
    }

    private static string DescribeQuant(string file, QuantInfo qi)
    {
        string upper = file.ToUpperInvariant();
        string label = qi.Name.Length > 0 ? qi.Name : "自定义 / 混合量化";
        var morax = Regex.Match(upper, @"MORAX-(\d+(?:\.\d+)?)");
        if (morax.Success && label.Contains("未标注")) label = $"MORAX {morax.Groups[1].Value} bpw";
        string extra = "";
        if (upper.Contains("NVFP4")) extra = "NVFP4 为 4-bit 浮点量化，Ada/Blackwell 路径适配较好，质量接近 4bit 上限";
        else if (upper.Contains("MXFP8")) extra = "MXFP8 8bit 浮点，精度更接近 BF16 但体积和内存占用较大";
        else if (upper.Contains("MXFP4")) extra = "MXFP4 为 4bit 浮点块量化，速度与体积均衡";
        else if (upper.Contains("FITQ")) extra = "FITQ 社区量化方案，需确认当前引擎是否支持对应量化类型";
        else if (upper.Contains("STQ") || upper.Contains("MORAX")) extra = "新型高压缩量化，需核对模型卡对 Basalt 版本与补丁的要求";
        else if (Regex.IsMatch(upper, @"IQ[1-4]_")) extra = "超低比特 IQ 量化，最省体积和内存，但低档位可能明显损失智力与细节";
        else if (upper.Contains("Q8_0")) extra = "Q8_0 8bit 整数，质量高但体积较大";
        else if (upper.Contains("Q6_K")) extra = "Q6_K 6bit 量化，质量接近原模型";
        else if (upper.Contains("Q4_K")) extra = "Q4_K 4bit 常用均衡档，通常兼顾质量与体积";
        else if (upper.Contains("BPW")) extra = "按 bits-per-weight 位宽命名的量化档，数值越小越省内存、精度损失越大";
        return string.IsNullOrEmpty(extra) ? label : $"{label}（{extra}）";
    }

    private static string SizeText(long b)
    {
        if (b <= 0) return "大小未知";
        return $"{b / (1024.0 * 1024 * 1024):F2} GiB";
    }
}
