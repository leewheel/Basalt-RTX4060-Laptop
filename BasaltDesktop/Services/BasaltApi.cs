using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BasaltDesktop.Models;

namespace BasaltDesktop.Services;

public sealed class ChatRequest
{
    public string Model { get; set; } = "";
    public List<(string Role, string Content)> Messages { get; set; } = new();
    public bool Think { get; set; } = true;
    public double Temperature { get; set; } = 1.0;
    public double TopP { get; set; } = 0.95;
    public int MaxTokens { get; set; } = 0;
}

public sealed class ChatDelta
{
    public string? Content { get; set; }
    public string? Reasoning { get; set; }
}

public sealed class ChatResult
{
    public string Content { get; set; } = "";
    public string Reasoning { get; set; } = "";
    public string? FinishReason { get; set; }
    public string? Error { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int ReasoningTokens { get; set; }
    public double PredictedPerSec { get; set; }
    public double PromptPerSec { get; set; }
    public double PredictedMs { get; set; }
    public double PromptMs { get; set; }
    public double TtftSec { get; set; }
    public double TotalSec { get; set; }
}

public sealed class BasaltApi
{
    private readonly HttpClient _quick;
    private readonly HttpClient _ctrl;
    private readonly HttpClient _stream;

    public int Port { get; set; } = 8090;
    public string ApiKey { get; set; } = "";

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public BasaltApi()
    {
        _quick = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromMilliseconds(900), PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            Timeout = TimeSpan.FromSeconds(2.5),
        };
        _ctrl = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2), PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        _stream = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3), PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path, HttpContent? content = null, string? key = null)
    {
        var req = new HttpRequestMessage(method, BaseUrl + path) { Content = content };
        var k = key ?? ApiKey;
        if (!string.IsNullOrEmpty(k)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", k);
        return req;
    }

    // ------------------------------------------------------------------ health / models / props

    public async Task<HealthInfo?> GetHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _quick.GetAsync(BaseUrl + "/health", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            var r = doc.RootElement;
            var h = new HealthInfo
            {
                Ok = true,
                Status = Str(r, "status"),
                Model = Str(r, "model"),
                Loaded = Bool(r, "loaded"),
                Loading = Bool(r, "loading"),
                MaxContext = Int(r, "max_context"),
                Images = Bool(r, "images"),
                ApiKey = Bool(r, "api_key"),
            };
            if (r.TryGetProperty("percent", out var p) && p.ValueKind == JsonValueKind.Number) h.Percent = p.GetDouble();
            return h;
        }
        catch { return null; }
    }

    public async Task<List<ModelInfo>> GetModelsAsync(CancellationToken ct = default)
    {
        var list = new List<ModelInfo>();
        try
        {
            using var req = NewRequest(HttpMethod.Get, "/v1/models");
            using var resp = await _ctrl.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return list;
            var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in data.EnumerateArray())
                {
                    var mi = new ModelInfo
                    {
                        Id = Str(m, "id") ?? "",
                        ContextLength = Int(m, "context_length"),
                        Asleep = Bool(m, "asleep"),
                    };
                    if (m.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object) mi.Status = Str(st, "value") ?? "";
                    if (m.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.Object &&
                        arch.TryGetProperty("input_modalities", out var mods) && mods.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var x in mods.EnumerateArray()) if (x.GetString() == "image") mi.Vision = true;
                    }
                    list.Add(mi);
                }
            }
        }
        catch { /* ignore */ }
        return list;
    }

    public async Task<(string? version, string? alias, string? patch, bool vision, int ctx)> GetPropsAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = NewRequest(HttpMethod.Get, "/props");
            using var resp = await _ctrl.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, null, null, false, 0);
            var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            var r = doc.RootElement;
            string? ver = null, alias = Str(r, "model_alias"), path = Str(r, "model_path");
            bool vision = false;
            int ctx = 0;
            if (r.TryGetProperty("default_generation_settings", out var dg) && dg.ValueKind == JsonValueKind.Object) ctx = Int(dg, "n_ctx");
            if (r.TryGetProperty("modalities", out var mod) && mod.ValueKind == JsonValueKind.Object) vision = Bool(mod, "vision");
            if (r.TryGetProperty("basalt", out var b) && b.ValueKind == JsonValueKind.Object) ver = Str(b, "version");
            if (ver == null) ver = Str(r, "build_info");
            return (ver, alias, path, vision, ctx);
        }
        catch { return (null, null, null, false, 0); }
    }

    // ------------------------------------------------------------------ metrics / monitor / logs

    public async Task<EngineMetrics> GetMetricsAsync(CancellationToken ct = default)
    {
        var m = new EngineMetrics();
        try
        {
            using var req = NewRequest(HttpMethod.Get, "/metrics");
            using var resp = await _ctrl.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return m;
            var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            var r = doc.RootElement;
            m.Available = true;
            if (r.TryGetProperty("engine", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                m.Engine = Str(e, "engine") ?? "";
                m.Model = Str(e, "model") ?? "";
                m.Kv = Str(e, "kv") ?? "";
                m.Quant = Str(e, "quant") ?? "";
                m.MaxContext = Int(e, "max_context");
                m.ExpertCacheMiB = Dbl(e, "expert_cache_mib");
                m.VramFreeMiB = Dbl(e, "vram_free_mib");
                m.ArenaMiB = Dbl(e, "arena_mib");
                m.ExpertSlots = Int(e, "expert_slots");
                m.ExpertTotal = Int(e, "expert_total");
            }
            if (r.TryGetProperty("live", out var l) && l.ValueKind == JsonValueKind.Object)
            {
                m.LiveState = Str(l, "state") ?? "";
                m.LiveTokPerSec = OptDbl(l, "tok_s");
                m.LivePromptTokPerSec = OptDbl(l, "prefill_tok_s_mean");
                m.LivePromptTokens = l.TryGetProperty("prompt_tokens", out var pt) && pt.ValueKind == JsonValueKind.Number ? pt.GetInt32() : 0;
                m.LiveGenerated = l.TryGetProperty("generated", out var gn) && gn.ValueKind == JsonValueKind.Number ? gn.GetInt32() : 0;
                m.Queued = Int(l, "queued");
                if (l.TryGetProperty("kv", out var kv) && kv.ValueKind == JsonValueKind.Object)
                {
                    m.KvUsedTokens = Int(kv, "used_tokens");
                    m.KvCapacityTokens = Int(kv, "capacity_tokens");
                }
                if (l.TryGetProperty("slots", out var sl) && sl.ValueKind == JsonValueKind.Object)
                {
                    m.SlotsTotal = Int(sl, "total");
                    m.SlotsActive = Int(sl, "active");
                }
            }
        }
        catch { m.Available = false; }
        return m;
    }

    public async Task<List<RequestRecord>> GetMonitorAsync(CancellationToken ct = default)
    {
        var list = new List<RequestRecord>();
        try
        {
            using var req = NewRequest(HttpMethod.Get, "/api/monitor");
            using var resp = await _ctrl.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return list;
            var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            if (doc.RootElement.TryGetProperty("requests", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in arr.EnumerateArray())
                {
                    var rr = new RequestRecord
                    {
                        Model = Str(x, "model") ?? "",
                        Path = Str(x, "path") ?? "",
                        State = Str(x, "state") ?? "",
                        WallSec = Dbl(x, "wallclock_s"),
                        FirstTokenSec = Dbl(x, "first_token_s"),
                    };
                    if (x.TryGetProperty("started_at", out var sa) && sa.ValueKind == JsonValueKind.Number)
                        rr.StartedAt = DateTimeOffset.FromUnixTimeMilliseconds((long)(sa.GetDouble() * 1000)).ToLocalTime();
                    if (x.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    {
                        rr.PromptTokens = Int(u, "prompt_tokens");
                        rr.CompletionTokens = Int(u, "completion_tokens");
                    }
                    if (x.TryGetProperty("timings", out var t) && t.ValueKind == JsonValueKind.Object)
                        rr.DecodeTokPerSec = Dbl(t, "predicted_per_second");
                    list.Add(rr);
                }
            }
        }
        catch { /* ignore */ }
        return list;
    }

    public async Task<List<LogEntry>> GetLogsAsync(CancellationToken ct = default)
    {
        var list = new List<LogEntry>();
        try
        {
            using var req = NewRequest(HttpMethod.Get, "/api/logs");
            using var resp = await _ctrl.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return list;
            var txt = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            if (doc.RootElement.TryGetProperty("lines", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in arr.EnumerateArray())
                {
                    list.Add(new LogEntry
                    {
                        Time = Dbl(x, "t"),
                        Src = Str(x, "src"),
                        Lvl = Str(x, "lvl"),
                        Msg = Str(x, "msg") ?? "",
                    });
                }
            }
        }
        catch { /* ignore */ }
        return list;
    }

    // ------------------------------------------------------------------ control

    public async Task<(bool ok, string body)> PostControlAsync(string path, string json, CancellationToken ct = default)
    {
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var req = NewRequest(HttpMethod.Post, path, content);
            // 引擎的 own_page 校验要求 Origin 与 Host 一致（仅浏览器同源页面可通过）：
            // 桌面端是运行在本机的控制端，这里带上与目标地址一致的 Origin，
            // 否则 /shutdown、/v1/load、/v1/unload 等控制接口会返回 403。
            req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = await _ctrl.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, body);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public Task<(bool ok, string body)> ShutdownAsync() => PostControlAsync("/shutdown", "{}");

    public Task<(bool ok, string body)> UnloadModelAsync(string model) =>
        PostControlAsync("/v1/unload", JsonSerializer.Serialize(new { model }));

    public Task<(bool ok, string body)> LoadModelAsync(string model) =>
        PostControlAsync("/v1/load", JsonSerializer.Serialize(new { model }));

    // ------------------------------------------------------------------ chat streaming

    public async Task<ChatResult> StreamChatAsync(ChatRequest req, Action<ChatDelta>? onDelta, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = req.Model,
            ["stream"] = true,
            ["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true },
            ["messages"] = req.Messages.Select(m => new Dictionary<string, object?> { ["role"] = m.Role, ["content"] = m.Content }).ToList(),
            ["chat_template_kwargs"] = new Dictionary<string, object?> { ["enable_thinking"] = req.Think },
            ["temperature"] = req.Temperature,
            ["top_p"] = req.TopP,
        };
        if (!req.Think) payload["reasoning_effort"] = "none";
        if (req.MaxTokens > 0) payload["max_tokens"] = req.MaxTokens;

        var json = JsonSerializer.Serialize(payload);
        var result = new ChatResult();
        var sw = Stopwatch.StartNew();
        bool first = false;

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var request = NewRequest(HttpMethod.Post, "/v1/chat/completions", content);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // 服务端响应为 HTTP/1.0 流式关闭连接；不复用池化连接，避免拿到响应头后立刻 EOF 的竞态。
        request.Headers.ConnectionClose = true;
        request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");

        using var resp = await _stream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            var errBody = "";
            try { errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { }
            string msg = $"HTTP {(int)resp.StatusCode}";
            try
            {
                using var ed = JsonDocument.Parse(errBody);
                msg = ExtractErrorMessage(ed.RootElement, msg);
            }
            catch { if (!string.IsNullOrWhiteSpace(errBody)) msg += " " + errBody.Trim(); }
            result.Error = msg;
            result.TotalSec = sw.Elapsed.TotalSeconds;
            return result;
        }

        string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
        string reqId = resp.Headers.TryGetValues("X-Request-Id", out var ridVals) ? string.Join(",", ridVals) : "";

        // 兼容服务端未按 text/event-stream 返回、而是直接返回普通 JSON 的情况（旧客户端会跳过所有非 data: 行导致空回复）。
        if (!mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            string rawBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            result.TotalSec = sw.Elapsed.TotalSeconds;
            try
            {
                using var doc = JsonDocument.Parse(rawBody);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out _))
                {
                    result.Error = ExtractErrorMessage(root, "HTTP 200 返回了错误 JSON");
                    return result;
                }
                ParseUsageAndTimings(root, result);
                string contentText = "", reasonText = "";
                if (root.TryGetProperty("choices", out var chs) && chs.ValueKind == JsonValueKind.Array && chs.GetArrayLength() > 0)
                {
                    var ch = chs[0];
                    if (ch.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String) result.FinishReason = fr.GetString();
                    if (ch.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.Object)
                    {
                        contentText = ExtractText(msgEl, "content");
                        reasonText = ExtractReason(msgEl);
                    }
                    else if (ch.TryGetProperty("delta", out var dEl) && dEl.ValueKind == JsonValueKind.Object)
                    {
                        contentText = ExtractText(dEl, "content");
                        reasonText = ExtractReason(dEl);
                    }
                    else if (ch.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                    {
                        contentText = tEl.GetString() ?? "";
                    }
                }
                if (contentText.Length > 0 || reasonText.Length > 0)
                {
                    result.Content = contentText;
                    result.Reasoning = reasonText;
                    result.TtftSec = sw.Elapsed.TotalSeconds;
                    onDelta?.Invoke(new ChatDelta { Content = contentText.Length > 0 ? contentText : null, Reasoning = reasonText.Length > 0 ? reasonText : null });
                    return result;
                }
            }
            catch (JsonException) { }
            result.Error = $"引擎返回了非流式响应（Content-Type={mediaType}，HTTP {(int)resp.StatusCode}），但未包含可用回复内容。响应片段：{Snippet(rawBody)}";
            return result;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var sbContent = new StringBuilder();
        var sbReason = new StringBuilder();
        var otherLines = new StringBuilder();
        int lineCount = 0, dataCount = 0;
        bool sawDone = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string? line;
            try { line = await reader.ReadLineAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { result.Error = ex.Message; break; }
            if (line == null) break;
            lineCount++;
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(":")) continue;   // 空行 / SSE 注释心跳
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal))
            {
                if (otherLines.Length < 1200) otherLines.AppendLine(trimmed);
                // 个别实现会把 error JSON 混在非 data: 行里发出来，尝试接住
                if (trimmed.StartsWith("{", StringComparison.Ordinal) && trimmed.Contains("\"error\"", StringComparison.Ordinal))
                {
                    try
                    {
                        using var ed = JsonDocument.Parse(trimmed);
                        result.Error = ExtractErrorMessage(ed.RootElement, "流内返回了错误 JSON");
                        break;
                    }
                    catch (JsonException) { }
                }
                continue;
            }
            var data = trimmed.Substring(5).Trim();
            if (data == "[DONE]") { sawDone = true; break; }
            if (data.Length == 0) continue;
            dataCount++;

            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                if (root.TryGetProperty("error", out var errProp))
                {
                    result.Error = ExtractErrorMessage(root, errProp.ToString());
                    break;
                }

                ParseUsageAndTimings(root, result);

                if (root.TryGetProperty("choices", out var chs) && chs.ValueKind == JsonValueKind.Array && chs.GetArrayLength() > 0)
                {
                    var ch = chs[0];
                    if (ch.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                        result.FinishReason = fr.GetString();
                    if (ch.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Object)
                    {
                        string c = ExtractText(d, "content");
                        string r = ExtractReason(d);

                        bool hasC = c.Length > 0;
                        bool hasR = r.Length > 0;
                        if (hasC) sbContent.Append(c);
                        if (hasR) sbReason.Append(r);
                        if (hasC || hasR)
                        {
                            if (!first) { first = true; result.TtftSec = sw.Elapsed.TotalSeconds; }
                            onDelta?.Invoke(new ChatDelta { Content = hasC ? c : null, Reasoning = hasR ? r : null });
                        }
                    }
                    else if (ch.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.Object)
                    {
                        string c = ExtractText(mEl, "content");
                        string r = ExtractReason(mEl);
                        if (c.Length > 0 || r.Length > 0)
                        {
                            sbContent.Append(c);
                            sbReason.Append(r);
                            if (!first) { first = true; result.TtftSec = sw.Elapsed.TotalSeconds; }
                            onDelta?.Invoke(new ChatDelta { Content = c.Length > 0 ? c : null, Reasoning = r.Length > 0 ? r : null });
                        }
                    }
                }
            }
            catch (JsonException) { /* 忽略单块解析错误 */ }
            catch (OperationCanceledException) { throw; }
        }

        result.Content = sbContent.ToString();
        result.Reasoning = sbReason.ToString();
        result.TotalSec = sw.Elapsed.TotalSeconds;
        if (string.IsNullOrEmpty(result.Error) && sbContent.Length == 0 && sbReason.Length == 0 &&
            result.CompletionTokens == 0 && string.IsNullOrEmpty(result.FinishReason))
        {
            string info = $"HTTP {(int)resp.StatusCode}，共读取 {lineCount} 行（data 事件 {dataCount} 个），收到 [DONE]={sawDone}，用时 {result.TotalSec:F2}s";
            if (!string.IsNullOrEmpty(reqId)) info += $"，请求ID={reqId}";
            string extra = otherLines.Length > 0 ? $" 非 data 内容：{Snippet(otherLines.ToString())}" : "";
            result.Error = $"服务端连接已结束，但没有返回任何回复内容（{info}）。可能是引擎流提前关闭、请求被中断或引擎正在重启/切模型；请重试一次，若反复出现请把下方信息发我排查。{extra}";
        }
        return result;
    }

    private static string ExtractText(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return "";
        if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
        if (v.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in v.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
                else if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    sb.Append(t.GetString());
            }
            return sb.ToString();
        }
        return "";
    }

    private static string ExtractReason(JsonElement obj)
    {
        string r = ExtractText(obj, "reasoning_content");
        if (r.Length > 0) return r;
        return ExtractText(obj, "reasoning");
    }

    private static string ExtractErrorMessage(JsonElement root, string fallback)
    {
        if (root.TryGetProperty("error", out var e))
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                return m.GetString() ?? fallback;
            if (e.ValueKind == JsonValueKind.String) return e.GetString() ?? fallback;
            return e.ToString();
        }
        if (root.TryGetProperty("message", out var topM) && topM.ValueKind == JsonValueKind.String) return topM.GetString() ?? fallback;
        return fallback;
    }

    private static string Snippet(string s)
    {
        s = (s ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');
        return s.Length > 500 ? s[..500] + "…" : s;
    }

    private static void ParseUsageAndTimings(JsonElement root, ChatResult result)
    {
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            if (u.TryGetProperty("prompt_tokens", out var pt) && pt.ValueKind == JsonValueKind.Number) result.PromptTokens = pt.GetInt32();
            if (u.TryGetProperty("completion_tokens", out var ctk) && ctk.ValueKind == JsonValueKind.Number) result.CompletionTokens = ctk.GetInt32();
            if (u.TryGetProperty("completion_tokens_details", out var cd) && cd.ValueKind == JsonValueKind.Object &&
                cd.TryGetProperty("reasoning_tokens", out var rt) && rt.ValueKind == JsonValueKind.Number)
                result.ReasoningTokens = rt.GetInt32();
        }
        if (root.TryGetProperty("timings", out var tm) && tm.ValueKind == JsonValueKind.Object)
        {
            result.PredictedPerSec = Dbl(tm, "predicted_per_second");
            result.PromptPerSec = Dbl(tm, "prompt_per_second");
            result.PredictedMs = Dbl(tm, "predicted_ms");
            result.PromptMs = Dbl(tm, "prompt_ms");
        }
    }

    // ------------------------------------------------------------------ tiny json helpers

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) && v.GetBoolean();

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private static double Dbl(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    private static double? OptDbl(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        return null;
    }
}