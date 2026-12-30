using System.Text.Json.Serialization;

namespace BasaltDesktop.Models;

/// <summary>用户可调设置，保存在 data\settings.json。</summary>
public sealed class AppSettings
{
    public bool AutoStartServer { get; set; } = true;
    public bool StopServerOnExit { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>界面配色主题：amber / ocean / aurora / emerald / crimson / dawn。</summary>
    public string ThemeId { get; set; } = "amber";

    /// <summary>所选配置文件（相对根目录的文件名，例如 basalt_config.json）。</summary>
    public string ConfigFile { get; set; } = "basalt_config.json";

    // 对话默认参数
    public bool Think { get; set; } = true;
    public double Temperature { get; set; } = 1.0;
    public double TopP { get; set; } = 0.95;
    public int MaxTokens { get; set; } = 0;          // 0 = 不限制
    public string SystemPrompt { get; set; } = "";

    // 模型下载
    /// <summary>下载源：auto（优先 huggingface.co，失败回退 hf-mirror.com）/ hf / mirror。</summary>
    public string DownloadSource { get; set; } = "auto";
    /// <summary>HTTP 代理地址；留空 = 跟随系统代理（Windows 系统代理设置）。</summary>
    public string ProxyUrl { get; set; } = "";
}

public sealed class ConfigOption
{
    public string FileName { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string Alias { get; set; } = "";
    public string ModelFile { get; set; } = "";
    public int Port { get; set; } = 8090;

    /// <summary>true 表示这是 models 目录里已下载、但还没有任何 basalt_config*.json 引用的模型（不是真实配置文件）。</summary>
    [JsonIgnore]
    public bool IsModelOnly { get; set; }

    /// <summary>IsModelOnly 时该模型相对 RootDir 的路径（models/xxx/yyy.basalt，斜杠分隔）。</summary>
    [JsonIgnore]
    public string ModelRelPath { get; set; } = "";

    [JsonIgnore]
    public string Title => string.IsNullOrEmpty(Alias) ? FileName : Alias;

    [JsonIgnore]
    public string Subtitle => string.IsNullOrEmpty(ModelFile) ? FileName : ModelFile;

    [JsonIgnore]
    public string Display => string.IsNullOrEmpty(ModelFile) ? Title : $"{Title}  ·  {ModelFile}";
}

public sealed class MessageStats
{
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public int ReasoningTokens { get; set; }
    public double DecodeTokPerSec { get; set; }
    public double PromptTokPerSec { get; set; }
    public double TtftSec { get; set; }
    public double TotalSec { get; set; }
    public string? FinishReason { get; set; }
}

public sealed class ChatMessage
{
    public string Role { get; set; } = "user";      // user / assistant
    public string Content { get; set; } = "";
    public string? Reasoning { get; set; }
    public MessageStats? Stats { get; set; }
    public string? Error { get; set; }
    public bool Stopped { get; set; }
    public string? Model { get; set; }
    public DateTimeOffset Time { get; set; } = DateTimeOffset.Now;
}

public sealed class Conversation
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "新对话";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public List<ChatMessage> Messages { get; set; } = new();

    [JsonIgnore]
    public string Preview
    {
        get
        {
            var last = Messages.LastOrDefault(m => m.Role == "assistant" && !string.IsNullOrWhiteSpace(m.Content));
            var t = last?.Content ?? Messages.FirstOrDefault()?.Content ?? "";
            t = t.Replace('\n', ' ').Replace('\r', ' ').Trim();
            return t.Length > 34 ? t[..34] + "…" : t;
        }
    }
}

public sealed class HealthInfo
{
    public bool Ok { get; set; }
    public string? Status { get; set; }
    public string? Model { get; set; }
    public bool Loaded { get; set; }
    public bool Loading { get; set; }
    public int MaxContext { get; set; }
    public bool Images { get; set; }
    public bool ApiKey { get; set; }
    public double? Percent { get; set; }
}

public sealed class ModelInfo
{
    public string Id { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Asleep { get; set; }
    public int ContextLength { get; set; }
    public bool Vision { get; set; }
}

public sealed class EngineMetrics
{
    public bool Available { get; set; }
    public string Engine { get; set; } = "";
    public string Model { get; set; } = "";
    public string Kv { get; set; } = "";
    public string LiveState { get; set; } = "";
    public double? LiveTokPerSec { get; set; }
    public double? LivePromptTokPerSec { get; set; }
    public int LivePromptTokens { get; set; }
    public int LiveGenerated { get; set; }
    public int KvUsedTokens { get; set; }
    public int KvCapacityTokens { get; set; }
    public double ExpertCacheMiB { get; set; }
    public double VramFreeMiB { get; set; }
    public double ArenaMiB { get; set; }
    public int ExpertSlots { get; set; }
    public int ExpertTotal { get; set; }
    public int Queued { get; set; }
    public int SlotsTotal { get; set; }
    public int SlotsActive { get; set; }
    public string Quant { get; set; } = "";
    public int MaxContext { get; set; }
}

public sealed class RequestRecord
{
    public DateTimeOffset StartedAt { get; set; }
    public string Model { get; set; } = "";
    public string Path { get; set; } = "";
    public string State { get; set; } = "";
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public double DecodeTokPerSec { get; set; }
    public double FirstTokenSec { get; set; }
    public double WallSec { get; set; }
    public string ShortPath => Path.Contains("/chat/completions") ? "chat"
        : Path.Contains("/messages") ? "messages"
        : Path.Contains("/completions") ? "completions"
        : Path.TrimStart('/');
}

public sealed class LogEntry
{
    public double Time { get; set; }
    public string? Src { get; set; }
    public string? Lvl { get; set; }
    public string Msg { get; set; } = "";
}