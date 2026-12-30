using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BasaltDesktop.Services;

/// <summary>
/// 把 Hugging Face README 正文完整翻译成简体中文。
/// - 按 Markdown 块分段（代码块原样保留不送译，不拆坏表格与段落）
/// - 每段按内容哈希缓存在本地磁盘，下次打开同一模型秒开、重翻只补缺失段
/// - 自动后台模式仅在引擎空闲（无在途/排队请求）时翻译单段，避免抢占用户 Agent 的长上下文槽位
/// - 手动模式（点“立即翻译全文”）不受空闲限制
/// </summary>
public static class ModelCardTranslator
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly object FileLock = new();
    private const int MaxChunkChars = 1500;

    private static HttpClient CreateHttp()
    {
        var h = new HttpClientHandler { UseProxy = false };
        return new HttpClient(h) { Timeout = TimeSpan.FromMinutes(8) };
    }

    private static string CacheDir
    {
        get
        {
            var dir = Path.Combine(AppPaths.DataDir, "readme-zh");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>清洗 README 正文（去 YAML frontmatter、徽章、图片、HTML 标签），保留 Markdown 标题、表格与代码块。</summary>
    public static string CleanReadmeMarkdown(string readme)
    {
        if (string.IsNullOrEmpty(readme)) return "";
        var s = Regex.Replace(readme, @"\A---\s*\r?\n[\s\S]*?\r?\n---\s*\r?\n", "");
        s = Regex.Replace(s, @"<!--[\s\S]*?-->", "");
        s = Regex.Replace(s, @"\[!\[[^\]]*\]\([^)]*\)\]\([^)]*\)", "");
        s = Regex.Replace(s, @"!\[[^\]]*\]\([^)]*\)", "");
        s = Regex.Replace(s, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</(?:p|div|section|h[1-6]|li)>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</?[a-zA-Z][a-zA-Z0-9\-]*(?:\s[^>]*)?>", "");
        s = s.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">")
             .Replace("&quot;", "\"").Replace("&#39;", "'");
        s = Regex.Replace(s, @"\r\n?", "\n");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    /// <summary>把清洗后的正文按 Markdown 块切分为 ≤MaxChunkChars 的翻译段；纯代码段标记为无需翻译。</summary>
    public static List<string> BuildChunks(string cleanMarkdown)
    {
        var blocks = SplitBlocks(cleanMarkdown);
        var chunks = new List<string>();
        var sb = new StringBuilder();

        void Flush()
        {
            if (sb.Length > 0) { chunks.Add(sb.ToString().Trim()); sb.Clear(); }
        }

        foreach (var b in blocks)
        {
            bool isCode = b.TrimStart().StartsWith("```");
            // 代码块独立成段，原文保留
            if (isCode)
            {
                Flush();
                chunks.Add(b.Trim());
                continue;
            }
            // 标题行尝试与后面的第一段合并，保证语境连贯
            bool isHeading = b.StartsWith('#');
            int projected = sb.Length + (sb.Length > 0 ? 2 : 0) + b.Length;
            if (projected > MaxChunkChars && sb.Length > 0)
            {
                Flush();
                sb.Append(b);
            }
            else
            {
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(b);
            }
            // 标题不要孤零零落在段尾：下一块若是普通段落且还能放下，由下一轮合并
            if (sb.Length >= MaxChunkChars && !isHeading) Flush();
        }
        Flush();
        return chunks;
    }

    /// <summary>获取前 N 段连续已翻译（或无需翻译的代码段）的中文文本与总体进度。</summary>
    public static (string Text, int DoneCount, int TotalCount, bool AllDone) GetCachedProgress(List<string> chunks)
    {
        var doneFlags = new bool[chunks.Count];
        for (int i = 0; i < chunks.Count; i++)
            doneFlags[i] = TryReadChunkCache(chunks[i], out _);

        var sb = new StringBuilder();
        int contiguous = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            if (!doneFlags[i]) break;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(FormatCodeOrText(chunks[i], true));
            contiguous++;
        }
        int doneCount = doneFlags.Count(x => x);
        bool allDone = doneCount == chunks.Count;
        if (!allDone && sb.Length > 0)
            sb.Append("\n\n*（下文继续翻译中，每完成一段会自动更新；也可点右上角按钮立即翻译。）*");
        return (sb.ToString(), doneCount, chunks.Count, allDone);
    }

    public static async Task<bool> IsEngineIdleAsync(int port, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/monitor");
            AddAuth(req);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            int inFlight = root.TryGetProperty("in_flight", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt32() : 0;
            if (inFlight > 0) return false;
            if (root.TryGetProperty("requests", out var reqs) && reqs.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in reqs.EnumerateArray())
                {
                    string st = r.TryGetProperty("state", out var se) ? se.GetString() ?? "" : "";
                    if (!st.Equals("completed", StringComparison.OrdinalIgnoreCase) &&
                        !st.Equals("error", StringComparison.OrdinalIgnoreCase) &&
                        !st.Equals("failed", StringComparison.OrdinalIgnoreCase) &&
                        !st.Equals("cancelled", StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    public static async Task<bool> IsEngineLoadedAsync(int port, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync($"http://127.0.0.1:{port}/health", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return doc.RootElement.TryGetProperty("loaded", out var l) && l.ValueKind == JsonValueKind.True;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private static async Task<string?> ResolveModelIdAsync(int port, CancellationToken ct)
    {
        var cur = App.Server?.Health?.Model;
        if (!string.IsNullOrWhiteSpace(cur)) return cur;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/models");
            AddAuth(req);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                return data.EnumerateArray().FirstOrDefault().TryGetProperty("id", out var id) ? id.GetString() : null;
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return null;
    }

    private static void AddAuth(HttpRequestMessage req)
    {
        var key = AppPaths.ReadApiKey();
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    /// <summary>
    /// 翻译循环：auto 模式会先等引擎空闲再翻下一段；allowBusy=true 时立即翻。
    /// onProgress(中文Markdown, 状态文字, 已完成段数, 总段数, 是否全部完成)
    /// </summary>
    public static async Task RunTranslationAsync(
        string repo,
        string readme,
        bool allowBusy,
        Func<string, string, int, int, bool, Task> onProgress,
        CancellationToken ct)
    {
        var clean = CleanReadmeMarkdown(readme);
        if (string.IsNullOrWhiteSpace(clean))
        {
            await onProgress("", "该仓库 README 内容为空（只有 frontmatter 或没有正文），无可翻译文本。", 0, 0, true).ConfigureAwait(false);
            return;
        }

        var chunks = BuildChunks(clean);
        int port = App.Api?.Port ?? 8090;
        var (initialText, initialDone, total, initialAll) = GetCachedProgress(chunks);
        await onProgress(initialText, initialAll
            ? $"中文全文译版已完成并缓存（共 {total} 段）。切回本页可直接秒开。"
            : $"已加载本地缓存译文 {initialDone}/{total} 段，剩余段落准备翻译…", initialDone, total, initialAll).ConfigureAwait(false);
        if (initialAll) return;

        if (!await IsEngineLoadedAsync(port, ct).ConfigureAwait(false))
        {
            await onProgress(initialText, $"本机推理引擎当前未就绪（端口 {port} 未加载模型）。上方已显示缓存译文；引擎启动后可点「立即翻译全文」继续。", initialDone, total, false).ConfigureAwait(false);
            return;
        }

        string? modelId = await ResolveModelIdAsync(port, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(modelId))
        {
            await onProgress(initialText, "未能获取当前引擎模型名称，翻译未启动。请确认引擎已加载完成后重试。", initialDone, total, false).ConfigureAwait(false);
            return;
        }

        var idleDeadline = DateTime.UtcNow.AddMinutes(8);
        // 记录未成功段，单段失败不中止整篇，最后统一汇总以便断点续翻
        var failedIdx = new List<int>();
        for (int i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (TryReadChunkCache(chunks[i], out _)) continue;

            // 代码块无需模型翻译
            if (chunks[i].TrimStart().StartsWith("```")) continue;

            if (!allowBusy)
            {
                while (!await IsEngineIdleAsync(port, ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    var (pText, pDone, pTotal, _) = GetCachedProgress(chunks);
                    await onProgress(pText,
                        $"引擎正在处理你的 Agent / 对话请求。为了不抢推理槽位、不打断长上下文缓存，剩余段落（已完成 {pDone}/{pTotal}）正在等空闲窗口自动继续…（也可点右上角按钮立即翻译）",
                        pDone, pTotal, false).ConfigureAwait(false);
                    if (DateTime.UtcNow > idleDeadline)
                    {
                        await onProgress(pText, $"引擎持续繁忙，后台自动翻译已暂停（已完成 {pDone}/{pTotal} 段并保存）。空闲后点击按钮可继续。", pDone, pTotal, false).ConfigureAwait(false);
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                }
            }

            // 翻译当前段（最多尝试 3 次，流式接收避免排队期间连接空闲被掐断）
            string? translated = null;
            string lastErr = "";
            for (int attempt = 0; attempt < 3 && translated == null; attempt++)
            {
                try
                {
                    var (t, err) = await TranslateOneChunkStreamAsync(port, modelId!, chunks[i], ct).ConfigureAwait(false);
                    if (t != null) translated = t;
                    else lastErr = err ?? "未知错误";
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { lastErr = ex.InnerException != null ? $"{ex.Message}（{ex.InnerException.Message}）" : ex.Message; }
                if (translated == null && attempt < 2)
                    await Task.Delay(TimeSpan.FromSeconds(4 * (attempt + 1)), ct).ConfigureAwait(false);
            }

            if (translated != null)
                WriteChunkCache(chunks[i], translated);
            else
            {
                failedIdx.Add(i);
            }

            var (nText, nDone, nTotal, nAll) = GetCachedProgress(chunks);
            await onProgress(nText, nAll
                ? $"✅ 模型卡全文中文译版已完成（共 {nTotal} 段，已缓存到本机）。"
                : $"正在逐段翻译模型卡… 已完成 {nDone}/{nTotal} 段（{modelId}）{(failedIdx.Count > 0 ? $"，{failedIdx.Count} 段暂未成功" : "")}", nDone, nTotal, nAll).ConfigureAwait(false);
        }

        var (fText, fDone, fTotal, fAll) = GetCachedProgress(chunks);
        await onProgress(fText, fAll
            ? $"✅ 模型卡全文中文译版已完成（共 {fTotal} 段，全部缓存在本机，下次点开秒加载）。"
            : $"本轮完成 {fDone}/{fTotal} 段译文并已缓存；仍有 {failedIdx.Count} 段在引擎高负载下未成功，点「继续翻译」只补这些缺失段。", fDone, fTotal, fAll).ConfigureAwait(false);
    }

    private static async Task<(string? Text, string? Error)> TranslateOneChunkStreamAsync(int port, string modelId, string chunk, CancellationToken ct)
    {
        int maxTokens = Math.Clamp((int)(chunk.Length * 2.3) + 300, 700, 3200);
        var payload = new
        {
            model = modelId,
            stream = true,
            max_tokens = maxTokens,
            temperature = 0.2,
            chat_template_kwargs = new { enable_thinking = false },
            messages = new object[]
            {
                new
                {
                    role = "system",
                    content = "你是资深大模型推理框架技术文档翻译员。任务：把用户给出的英文模型卡片段完整、忠实地翻译成简体中文。严格要求：1) 不总结、不省略任何句子或表格行、不添加前言/后记/评论；2) 保留 Markdown 标题层级（#、##、###）与表格竖线 | 结构，标题文字与表头文字翻译成中文；3) 行内代码（反引号包围的命令、参数、路径、变量名）、模型仓库名（如 org/name）、版本号、URL、量化格式名（MXFP8、NVFP4、Q8_0 等）、基准测试指标名与数字原样保留不译；4) 专业术语准确（prefill=预填充，decode=解码，drafter=草稿器，routed experts=路由专家，abliteration=消融去审查，refusals=拒答），只输出译文正文。"
                },
                new { role = "user", content = chunk }
            }
        };
        var json = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        AddAuth(req);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string eb = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return (null, $"HTTP {(int)resp.StatusCode}：{eb[..Math.Min(120, eb.Length)]}");
        }

        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sb = new StringBuilder();
        string finishReason = "";
        while (true)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;
            try
            {
                using var d = JsonDocument.Parse(data);
                if (!d.RootElement.TryGetProperty("choices", out var ch) || ch.GetArrayLength() == 0) continue;
                var c0 = ch[0];
                if (c0.TryGetProperty("delta", out var del) && del.ValueKind == JsonValueKind.Object &&
                    del.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    sb.Append(c.GetString());
                }
                if (c0.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    finishReason = fr.GetString() ?? "";
            }
            catch { }
        }

        string content = Regex.Replace(sb.ToString(), @"<think>[\s\S]*?</think>", "").Trim();
        content = Regex.Replace(content, @"^(?:中文)?(?:译文|翻译结果)\s*[:：]\s*\n?", "");
        if (finishReason.Length == 0)
            return (null, "流式连接在结束前中断（未收到 finish_reason），将重试");

        if (!chunk.TrimStart().StartsWith("```"))
        {
            var wrap = Regex.Match(content, @"\A```(?:markdown|md)?\s*\n([\s\S]*?)\n```\z");
            if (wrap.Success) content = wrap.Groups[1].Value.Trim();
        }
        return content.Length < 2 ? (null, "译文过短") : (content, null);
    }

    private static string FormatCodeOrText(string src, bool fromCache)
    {
        if (src.TrimStart().StartsWith("```")) return src.Trim();
        return fromCache ? src : src;
    }

    private static string ChunkKey(string chunk)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("basalt-zh-readme-v1\n" + chunk));
        return Convert.ToHexString(bytes)[..40].ToLowerInvariant();
    }

    private static bool TryReadChunkCache(string chunk, out string text)
    {
        text = "";
        if (chunk.TrimStart().StartsWith("```")) { text = chunk.Trim(); return true; }
        var path = Path.Combine(CacheDir, ChunkKey(chunk) + ".zh.txt");
        try
        {
            if (!File.Exists(path)) return false;
            lock (FileLock)
            {
                if (!File.Exists(path)) return false;
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            return text.Trim().Length > 1;
        }
        catch { return false; }
    }

    private static void WriteChunkCache(string chunk, string translated)
    {
        try
        {
            var path = Path.Combine(CacheDir, ChunkKey(chunk) + ".zh.txt");
            var tmp = path + ".tmp";
            lock (FileLock)
            {
                File.WriteAllText(tmp, translated, Encoding.UTF8);
                File.Move(tmp, path, true);
            }
        }
        catch { }
    }

    private static List<string> SplitBlocks(string text)
    {
        var blocks = new List<string>();
        var sb = new StringBuilder();
        bool inFence = false;
        foreach (var line in text.Split('\n'))
        {
            bool fenceLine = line.TrimStart().StartsWith("```");
            if (!inFence && !fenceLine && string.IsNullOrWhiteSpace(line))
            {
                if (sb.Length > 0) { blocks.Add(sb.ToString().Trim()); sb.Clear(); }
                continue;
            }
            sb.AppendLine(line);
            if (fenceLine)
            {
                if (inFence) { blocks.Add(sb.ToString().Trim()); sb.Clear(); }
                inFence = !inFence;
            }
        }
        if (sb.Length > 0) blocks.Add(sb.ToString().Trim());
        return blocks;
    }
}
