using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BasaltDesktop.Services;

public sealed class ConfigCheckError
{
    public string? Path { get; set; }
    public string Message { get; set; } = "";
    public string Display => string.IsNullOrEmpty(Path) ? Message : $"{Path}: {Message}";
}

public sealed class ConfigValidationResult
{
    public bool Ok { get; init; }
    public List<ConfigCheckError> Errors { get; init; } = new();
    public string? RawOutput { get; init; }
}

/// <summary>
/// 读写一个 basalt_config*.json。用 JsonNode 保留未知字段与键顺序；
/// 修改只发生在内存中，Save 前先备份原文件，校验由引擎自带的 `basalt config check --json` 完成。
/// </summary>
public sealed class ConfigDocument
{
    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = false };
    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public string FilePath { get; private set; } = "";
    public JsonObject Root { get; private set; } = new();
    public bool Dirty { get; private set; }
    public string? LastBackupPath { get; private set; }

    public JsonArray? Models => Root["models"] as JsonArray;
    public int ModelCount => Models?.Count ?? 0;

    public static ConfigDocument Load(string path)
    {
        var text = File.ReadAllText(path);
        var doc = FromText(text);
        doc.FilePath = path;
        doc.Dirty = false;
        return doc;
    }

    public static ConfigDocument FromText(string text)
    {
        var node = JsonNode.Parse(text, NodeOptions, ReadOptions);
        if (node is not JsonObject obj)
            throw new InvalidDataException("配置文件根节点必须是一个 JSON 对象 { ... }");
        return new ConfigDocument { Root = obj, Dirty = false };
    }

    public string FileName => string.IsNullOrEmpty(FilePath) ? "" : System.IO.Path.GetFileName(FilePath);

    // ---------------------------------------------------------------- blocks

    public JsonObject? PeekContainer(string scope, int modelIndex)
    {
        if (scope == "entry")
        {
            var arr = Models;
            if (arr == null || modelIndex < 0 || modelIndex >= arr.Count) return null;
            return arr[modelIndex] as JsonObject;
        }
        return Root[scope] as JsonObject;
    }

    private JsonObject? EnsureContainer(string scope, int modelIndex)
    {
        if (scope == "entry") return PeekContainer(scope, modelIndex);
        if (Root[scope] is JsonObject obj) return obj;
        obj = new JsonObject();
        Root[scope] = obj;
        return obj;
    }

    public JsonNode? GetValue(string scope, int modelIndex, string key)
    {
        var c = PeekContainer(scope, modelIndex);
        if (c != null && c.TryGetPropertyValue(key, out var node)) return node;
        return null;
    }

    public bool IsSet(string scope, int modelIndex, string key) =>
        PeekContainer(scope, modelIndex)?.ContainsKey(key) == true;

    /// <summary>写入一个值；value 为 null 表示删除该键（回到默认）。返回是否发生了实际变化。</summary>
    public bool SetValue(string scope, int modelIndex, string key, JsonNode? value)
    {
        var c = EnsureContainer(scope, modelIndex);
        if (c == null) return false;

        if (value == null)
        {
            if (!c.ContainsKey(key)) return false;
            c.Remove(key);
            Dirty = true;
            return true;
        }

        // 同一节点不能有两个父节点：总是克隆一份再放入
        var clone = JsonNode.Parse(value.ToJsonString(), NodeOptions, ReadOptions);
        if (c.TryGetPropertyValue(key, out var old) && JsonNode.DeepEquals(old, clone)) return false;
        c[key] = clone;
        Dirty = true;
        return true;
    }

    public bool Remove(string scope, int modelIndex, string key) => SetValue(scope, modelIndex, key, null);

    public int AddModelEntry(JsonObject entry)
    {
        if (Root["models"] is not JsonArray arr)
        {
            arr = new JsonArray();
            Root["models"] = arr;
        }
        // 克隆一份，避免把带父节点的对象放进数组
        var clone = (JsonObject)JsonNode.Parse(entry.ToJsonString(), NodeOptions, ReadOptions)!;
        arr.Add(clone);
        Dirty = true;
        return arr.Count - 1;
    }

    public bool RemoveModelEntry(int index)
    {
        if (Root["models"] is not JsonArray arr || index < 0 || index >= arr.Count) return false;
        arr.RemoveAt(index);
        Dirty = true;
        return true;
    }

    public void MarkDirty() => Dirty = true;

    /// <summary>对比两份配置的差异项数量（用于显示“已修改 N 项”）。</summary>
    public static int CountDifferences(JsonNode? a, JsonNode? b)
    {
        if (a == null && b == null) return 0;
        if (a is JsonObject oa && b is JsonObject ob)
        {
            int n = 0;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in oa) keys.Add(kv.Key);
            foreach (var kv in ob) keys.Add(kv.Key);
            foreach (var k in keys)
            {
                oa.TryGetPropertyValue(k, out var va);
                ob.TryGetPropertyValue(k, out var vb);
                n += CountDifferences(va, vb);
            }
            return n;
        }
        if (a is JsonArray aa && b is JsonArray ab)
        {
            int n = 0;
            int max = Math.Max(aa.Count, ab.Count);
            for (int i = 0; i < max; i++)
                n += CountDifferences(i < aa.Count ? aa[i] : null, i < ab.Count ? ab[i] : null);
            return n;
        }
        if (JsonNode.DeepEquals(a, b)) return 0;
        if (a is JsonNode sa) return LeafCount(sa);
        if (b is JsonNode sb) return LeafCount(sb);
        return 1;
    }

    private static int LeafCount(JsonNode? node)
    {
        if (node == null) return 0;
        if (node is JsonObject o)
        {
            int n = 0;
            foreach (var kv in o) n += LeafCount(kv.Value);
            return n;
        }
        if (node is JsonArray a)
        {
            int n = 0;
            foreach (var item in a) n += LeafCount(item);
            return n;
        }
        return 1;
    }

    /// <summary>把值套用回 JsonObject：未知键和保留注释外的结构不动，仅重写已修改的键。</summary>
    public int UnknownKeyCount(string scope, int modelIndex, IEnumerable<string> knownKeys)
    {
        var c = PeekContainer(scope, modelIndex);
        if (c == null) return 0;
        var known = new HashSet<string>(knownKeys, StringComparer.Ordinal);
        int n = 0;
        foreach (var kv in c)
            if (!known.Contains(kv.Key)) n++;
        return n;
    }

    public IEnumerable<string> UnknownKeys(string scope, int modelIndex, IEnumerable<string> knownKeys)
    {
        var c = PeekContainer(scope, modelIndex);
        if (c == null) yield break;
        var known = new HashSet<string>(knownKeys, StringComparer.Ordinal);
        foreach (var kv in c)
            if (!known.Contains(kv.Key)) yield return kv.Key;
    }

    // ---------------------------------------------------------------- values <-> text

    public static string FormatValue(JsonNode? node)
    {
        if (node == null) return "";
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        return node.ToJsonString();
    }

    /// <summary>
    /// 把编辑框里的文本转换成 JSON 值：空 → null（删除键）；
    /// 能解析为 JSON 数字/布尔/数组/对象则按类型保存；否则按字符串保存。
    /// 想强制保存成字符串（例如字面量 "123"），用引号括起来。
    /// </summary>
    public static JsonNode? ParseValue(ConfigParamKind kind, string? text, out string? error)
    {
        error = null;
        string t = (text ?? "").Trim();
        if (t.Length == 0) return null;

        if (kind == ConfigParamKind.Bool)
        {
            if (bool.TryParse(t, out var b)) return JsonValue.Create(b);
            if (t.Equals("on", StringComparison.OrdinalIgnoreCase)) return JsonValue.Create(true);
            if (t.Equals("off", StringComparison.OrdinalIgnoreCase)) return JsonValue.Create(false);
            error = "布尔值只能是 true 或 false";
            return null;
        }

        try
        {
            var node = JsonNode.Parse(t, NodeOptions, ReadOptions);
            if (node == null) return null;          // 文本 "null"：按删除处理
            if (node is JsonValue) return node;
            if (kind is ConfigParamKind.List or ConfigParamKind.Text) return node;
            if (node is JsonArray or JsonObject)
            {
                error = "这里需要单个值，不能是数组或对象";
                return null;
            }
        }
        catch (JsonException)
        {
            // 不是合法 JSON：作为普通字符串
        }
        catch (Exception)
        {
            // 同上
        }

        if (kind == ConfigParamKind.Enum || kind == ConfigParamKind.Text || kind == ConfigParamKind.List)
            return JsonValue.Create(t);

        error = "无法解析该值";
        return null;
    }

    // ---------------------------------------------------------------- raw json

    public string ToJsonText() => Root.ToJsonString(WriteOptions);

    public string? ApplyJsonText(string text)
    {
        try
        {
            var node = JsonNode.Parse(text, NodeOptions, ReadOptions);
            if (node is not JsonObject obj) return "根节点必须是 JSON 对象 { ... }";
            Root = obj;
            Dirty = true;
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // ---------------------------------------------------------------- save / backup / validate

    public string Serialize() => Root.ToJsonString(WriteOptions) + "\n";

    public string? Backup()
    {
        LastBackupPath = null;
        if (string.IsNullOrEmpty(FilePath) || !File.Exists(FilePath)) return null;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string bak = $"{FilePath}.bak-{stamp}";
        int n = 2;
        while (File.Exists(bak)) bak = $"{FilePath}.bak-{stamp}-{n++}";
        File.Copy(FilePath, bak, overwrite: false);
        LastBackupPath = bak;
        return bak;
    }

    public void Save()
    {
        if (string.IsNullOrEmpty(FilePath)) throw new InvalidOperationException("未指定配置文件路径");
        Backup();
        string dir = System.IO.Path.GetDirectoryName(FilePath) ?? ".";
        string tmp = System.IO.Path.Combine(dir, "." + System.IO.Path.GetFileName(FilePath) + ".writing.tmp");
        File.WriteAllText(tmp, Serialize(), Utf8NoBom);
        File.Move(tmp, FilePath, overwrite: true);
        Dirty = false;
    }

    public static async Task<ConfigValidationResult> ValidateFileAsync(string exePath, string filePath, string workingDir, int timeoutMs = 40000)
    {
        if (!File.Exists(exePath))
            return Fail("找不到引擎可执行文件：" + exePath);
        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("config");
            psi.ArgumentList.Add("check");
            psi.ArgumentList.Add(filePath);
            psi.ArgumentList.Add("--json");

            using var p = Process.Start(psi);
            if (p == null) return Fail("无法启动引擎校验进程");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                return Fail("配置校验超时（" + timeoutMs / 1000 + " 秒）");
            }
            string stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            int code = p.ExitCode;

            try
            {
                using var doc = JsonDocument.Parse(stdout);
                var root = doc.RootElement;
                bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                var errors = new List<ConfigCheckError>();
                if (root.TryGetProperty("errors", out var errEl) && errEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in errEl.EnumerateArray())
                    {
                        string? path = e.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
                        string msg = e.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";
                        errors.Add(new ConfigCheckError { Path = path, Message = msg });
                    }
                }
                if (!ok && errors.Count == 0)
                    errors.Add(new ConfigCheckError { Message = (stderr + " " + stdout).Trim() is { Length: > 0 } raw ? raw : "配置校验失败（退出码 " + code + "）" });
                return new ConfigValidationResult { Ok = ok && errors.Count == 0, Errors = errors, RawOutput = (stdout + "\n" + stderr).Trim() };
            }
            catch (JsonException)
            {
                string raw = (stdout + "\n" + stderr).Trim();
                return Fail(string.IsNullOrEmpty(raw) ? "配置校验失败（退出码 " + code + "）" : raw);
            }
        }
        catch (Exception ex)
        {
            return Fail("调用引擎校验失败：" + ex.Message);
        }

        static ConfigValidationResult Fail(string message) => new()
        {
            Ok = false,
            RawOutput = message,
            Errors = new List<ConfigCheckError> { new() { Message = message } },
        };
    }

    /// <summary>用配置目录下的临时文件校验内存中的文本（不触碰正式文件）。</summary>
    public static async Task<ConfigValidationResult> ValidateTextAsync(string exePath, string configPath, string text, string workingDir, int timeoutMs = 40000)
    {
        string dir = System.IO.Path.GetDirectoryName(configPath) ?? ".";
        string name = System.IO.Path.GetFileName(configPath);
        string tmp = System.IO.Path.Combine(dir, $".check-{name}-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp.json");
        try
        {
            File.WriteAllText(tmp, text, Utf8NoBom);
            return await ValidateFileAsync(exePath, tmp, workingDir, timeoutMs).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new ConfigValidationResult
            {
                Ok = false,
                Errors = new List<ConfigCheckError> { new() { Message = "写入临时校验文件失败：" + ex.Message } },
            };
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
