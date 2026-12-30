using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BasaltDesktop.Models;

namespace BasaltDesktop.Services;

public static class AppPaths
{
    public static string AppDir => AppContext.BaseDirectory.TrimEnd('\\', '/');

    public static string RootDir { get; } = ResolveRoot();

    public static string DataDir => Path.Combine(AppDir, "data");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string ConversationsFile => Path.Combine(DataDir, "conversations.json");
    public static string WebViewDir => Path.Combine(DataDir, "webview2");
    public static string ExePath => Path.Combine(RootDir, "basalt", "bin", "basalt.exe");
    public static string ApiKeyFile => Path.Combine(RootDir, "api_key.txt");
    public static string ModelsDir => Path.Combine(RootDir, "models");
    public static string DocsModelsDir => Path.Combine(RootDir, "basalt", "docs", "models");
    public static string ModelCardsDir => Path.Combine(DataDir, "model-cards");
    public static string PackSizesFile => Path.Combine(DataDir, "pack-sizes.json");
    public static string CatalogOnlineCache => Path.Combine(DataDir, "models-online.json");

    private static string ResolveRoot()
    {
        try
        {
            var d = new DirectoryInfo(AppDir);
            for (int i = 0; i < 5 && d != null; i++, d = d.Parent)
            {
                if (File.Exists(Path.Combine(d.FullName, "basalt_config.json"))) return d.FullName;
            }
        }
        catch { /* ignore */ }
        return @"D:\0.Basalt";
    }

    public static string ReadApiKey()
    {
        try
        {
            if (File.Exists(ApiKeyFile)) return File.ReadAllText(ApiKeyFile).Trim();
        }
        catch { /* ignore */ }
        return "";
    }

    public static List<ConfigOption> DiscoverConfigs()
    {
        var list = new List<ConfigOption>();
        try
        {
            if (!Directory.Exists(RootDir)) return list;
            foreach (var path in Directory.GetFiles(RootDir, "basalt_config*.json"))
            {
                var name = Path.GetFileName(path);
                if (name.Contains(".totals.", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Contains(".bak", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Contains(".prev.", StringComparison.OrdinalIgnoreCase)) continue;
                var opt = new ConfigOption { FileName = name, FullPath = path };
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array && models.GetArrayLength() > 0)
                    {
                        var m0 = models[0];
                        if (m0.TryGetProperty("alias", out var al) && al.ValueKind == JsonValueKind.String) opt.Alias = al.GetString() ?? "";
                        if (m0.TryGetProperty("model", out var mf) && mf.ValueKind == JsonValueKind.String)
                            opt.ModelFile = Path.GetFileNameWithoutExtension((mf.GetString() ?? "").Replace('/', '\\').Split('\\').Last());
                    }
                    if (root.TryGetProperty("server", out var srv) && srv.ValueKind == JsonValueKind.Object &&
                        srv.TryGetProperty("port", out var port) && port.ValueKind == JsonValueKind.Number)
                        opt.Port = port.GetInt32();
                }
                catch { /* keep defaults */ }
                if (string.IsNullOrEmpty(opt.Alias)) opt.Alias = Path.GetFileNameWithoutExtension(name);
                list.Add(opt);
            }
        }
        catch { /* ignore */ }
        list.Sort((a, b) =>
        {
            bool aMain = a.FileName.Equals("basalt_config.json", StringComparison.OrdinalIgnoreCase);
            bool bMain = b.FileName.Equals("basalt_config.json", StringComparison.OrdinalIgnoreCase);
            if (aMain != bMain) return aMain ? -1 : 1;
            return string.Compare(a.FileName, b.FileName, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    /// <summary>扫描 models 目录，找出已下载完整但还没有被任何 basalt_config*.json 引用的 .basalt 模型。</summary>
    public static List<ConfigOption> DiscoverUnconfiguredModels(List<ConfigOption> configs)
    {
        var list = new List<ConfigOption>();
        try
        {
            if (!Directory.Exists(ModelsDir)) return list;
            var configured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in configs)
                if (!string.IsNullOrEmpty(c.ModelFile)) configured.Add(c.ModelFile + ".basalt");
            string root = Path.GetFullPath(ModelsDir).TrimEnd('\\') + "\\";
            foreach (var path in Directory.EnumerateFiles(ModelsDir, "*.basalt", SearchOption.AllDirectories))
            {
                if (File.Exists(path + ".download.json")) continue;   // 还没下载完
                var fn = Path.GetFileName(path);
                if (configured.Contains(fn)) continue;
                var full = Path.GetFullPath(path);
                var rel = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full[root.Length..] : Path.GetFileName(full);
                var relSlash = "models/" + rel.Replace('\\', '/');
                var folder = rel.Contains('\\') ? rel[..rel.LastIndexOf('\\')] : Path.GetFileNameWithoutExtension(fn);
                list.Add(new ConfigOption
                {
                    IsModelOnly = true,
                    Alias = MakeModelAlias(folder, fn),
                    ModelFile = Path.GetFileNameWithoutExtension(fn),
                    ModelRelPath = relSlash,
                    Port = 8090,
                });
            }
        }
        catch { /* ignore */ }
        list.Sort((a, b) => string.Compare(a.Alias, b.Alias, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    private static string MakeModelAlias(string folder, string fileName)
    {
        string s = string.IsNullOrWhiteSpace(folder) ? Path.GetFileNameWithoutExtension(fileName) : folder;
        if (s.Equals("models", StringComparison.OrdinalIgnoreCase)) s = Path.GetFileNameWithoutExtension(fileName);
        foreach (var suf in new[] { "-Basalt", "_Basalt", "-basalt", "-BASALT" })
            if (s.EndsWith(suf, StringComparison.OrdinalIgnoreCase) && s.Length > suf.Length) { s = s[..^suf.Length]; break; }
        s = s.Trim(' ', '-', '_');
        if (s.Length == 0) s = Path.GetFileNameWithoutExtension(fileName);
        if (s.Length > 48) s = s[..48].TrimEnd('-', '_');
        return s;
    }

    private static string SlugAlias(string alias)
    {
        var sb = new StringBuilder();
        bool lastUnderscore = false;
        foreach (char ch in alias.ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                if (sb.Length >= 32) break;
                sb.Append(ch); lastUnderscore = false;
            }
            else if (!lastUnderscore && sb.Length > 0)
            {
                sb.Append('_'); lastUnderscore = true;
            }
        }
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? "model" : s;
    }

    /// <summary>为已下载但未配置的模型生成一个最小可用配置（只写 model / alias 和端口，量化与 KV 等模型相关选项交给引擎默认），并返回新配置项。</summary>
    public static ConfigOption? CreateConfigForModel(ConfigOption opt)
    {
        try
        {
            if (opt == null || string.IsNullOrEmpty(opt.ModelRelPath)) return null;
            string slug = SlugAlias(opt.Alias);
            string file = $"basalt_config_{slug}.json";
            int n = 2;
            while (File.Exists(Path.Combine(RootDir, file))) file = $"basalt_config_{slug}_{n++}.json";
            int port = 8090;
            try
            {
                var mainCfg = Path.Combine(RootDir, "basalt_config.json");
                if (File.Exists(mainCfg))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(mainCfg));
                    if (doc.RootElement.TryGetProperty("server", out var srv) && srv.ValueKind == JsonValueKind.Object &&
                        srv.TryGetProperty("port", out var pt) && pt.ValueKind == JsonValueKind.Number)
                        port = pt.GetInt32();
                }
            }
            catch { /* keep 8090 */ }
            var modelObj = new JsonObject
            {
                ["model"] = opt.ModelRelPath,
                ["alias"] = opt.Alias,
            };
            var root = new JsonObject
            {
                ["version"] = 2,
                ["models"] = new JsonArray(modelObj),
                ["server"] = new JsonObject { ["host"] = "0.0.0.0", ["port"] = port },
            };
            var full = Path.Combine(RootDir, file);
            var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            File.WriteAllText(full, json + "\n", new UTF8Encoding(false));
            return new ConfigOption { FileName = file, FullPath = full, Alias = opt.Alias, ModelFile = opt.ModelFile, Port = port };
        }
        catch { return null; }
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    public AppSettings Current { get; private set; } = new();

    public void Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOpts);
                if (s != null) Current = s;
            }
        }
        catch { Current = new AppSettings(); }
        if (Current.Temperature < 0 || Current.Temperature > 2) Current.Temperature = 1.0;
        if (Current.TopP <= 0 || Current.TopP > 1) Current.TopP = 0.95;
        if (Current.MaxTokens < 0) Current.MaxTokens = 0;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(Current, JsonOpts), new UTF8Encoding(false));
        }
        catch { /* ignore */ }
    }
}

public sealed class ConversationStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    public List<Conversation> Conversations { get; private set; } = new();

    public void Load()
    {
        try
        {
            if (File.Exists(AppPaths.ConversationsFile))
            {
                var list = JsonSerializer.Deserialize<List<Conversation>>(File.ReadAllText(AppPaths.ConversationsFile), JsonOpts);
                if (list != null) Conversations = list;
            }
        }
        catch { Conversations = new List<Conversation>(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            // 只保留最近 200 个会话
            if (Conversations.Count > 200)
            {
                Conversations.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
                Conversations.RemoveRange(200, Conversations.Count - 200);
            }
            File.WriteAllText(AppPaths.ConversationsFile, JsonSerializer.Serialize(Conversations, JsonOpts), new UTF8Encoding(false));
        }
        catch { /* ignore */ }
    }
}