using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BasaltDesktop.Services;

/// <summary>docs/models/models.json 中的一个模型条目。</summary>
public sealed class CatalogModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";              // moe / dense / hybrid
    public int MaxContext { get; set; }
    [JsonIgnore]
    public bool ContextIsReference { get; set; }   // 上下文数字仅来自同系列基座参考，非本仓库模型卡声明
    public List<string> Input { get; set; } = new();    // text / image / audio / video
    public int MaxGpus { get; set; }
    public bool ExpertsInRam { get; set; }
    public string? Pack { get; set; }                   // Hugging Face 仓库链接
    public List<string> Packs { get; set; } = new();    // 可下载文件名
    public string? Guide { get; set; }                  // docs/models 下的指南文件名
    public string? Successor { get; set; }
    public CatalogRecommend? Recommend { get; set; }

    [JsonIgnore]
    public string Repo
    {
        get
        {
            var p = (Pack ?? "").Trim().TrimEnd('/');
            var i = p.IndexOf("huggingface.co/", StringComparison.OrdinalIgnoreCase);
            if (i >= 0) return p[(i + "huggingface.co/".Length)..];
            // 形如 owner/name
            return p.Count(c => c == '/') == 1 ? p : "";
        }
    }

    [JsonIgnore]
    public bool IsDeprecated => !string.IsNullOrWhiteSpace(Successor);
}

public sealed class CatalogRecommend
{
    public List<string> Kv { get; set; } = new();
    public int Context { get; set; }
}

/// <summary>社区/附加下载包（不属于官方模型目录，但属于该模型的可用量化版本）。</summary>
public sealed class ExtraPack
{
    public string Repo { get; init; } = "";
    public string File { get; init; } = "";
    public string Note { get; init; } = "";       // 如“纯文本版”“文本+视觉”
    public string Group { get; init; } = "";      // 分组键：stq / unbound / swift；空 = 不单列分组标题
}

/// <summary>手工整理的中文模型介绍。</summary>
public sealed class ModelIntro
{
    public string Tagline { get; init; } = "";
    public string Summary { get; init; } = "";
    public List<string> Highlights { get; init; } = new();
    public string Note { get; init; } = "";       // 显存 / 内存提示
    public double ParamsB { get; init; }          // 总参数量（十亿），0 = 未知
    public double ActiveB { get; init; }          // 每 token 激活参数量（十亿）；稠密模型 = 总参数
    public List<ExtraPack> Extras { get; init; } = new();
    public Dictionary<string, string> PackNotes { get; init; } = new();      // 文件名 -> 行内说明
    public Dictionary<string, string> RepoOverrides { get; init; } = new();  // 文件名 -> 实际仓库
}

public sealed record PackEntry(string Repo, string File, string Note, bool Official, bool Deprecated, string Group = "");

public static partial class ModelCatalog
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private const string STQRepo = "florian862-art/Qwen4-35B-A3B-STQ-Basalt";
    private const string MuseIqRepo = "FahadAlAlawi/Muse-Glimmer-1.5-30B-IQ3_S-Basalt-RTX40";
    private const string MuseUncRepo = "FahadAlAlawi/Muse-Glimmer-1.5-30B-Uncensored-IQ3_S-Basalt-RTX40";
    private const string UnboundRepo = "nokeepai/Qwen4-35B-A3B-Unbound-Basalt";
    private const string SwiftRepo = "ukisai/Swift-Qwen4-35B-A3B-Basalt";
    private const string SwiftHereticRepo = "johnlockejrr/Swift-Qwen4-35B-A3B-Heretic-Basalt";

    public static Dictionary<string, ModelIntro> Intros { get; } = BuildIntros();

    /// <summary>在线发现的社区/近期新模型介绍（内存中注册，模型卡片打开时读取）。</summary>
    public static Dictionary<string, ModelIntro> DynamicIntros { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static ModelIntro? GetIntro(string? modelId)
    {
        if (string.IsNullOrEmpty(modelId)) return null;
        if (DynamicIntros.TryGetValue(modelId, out var di)) return di;
        return Intros.TryGetValue(modelId, out var ii) ? ii : null;
    }

    /// <summary>读取本地模型目录：优先在线刷新过的缓存（data\models-online.json），否则用引擎自带的 docs\models\models.json。</summary>
    public static (List<CatalogModel> Models, bool FromOnlineCache) Load()
    {
        if (File.Exists(AppPaths.CatalogOnlineCache))
        {
            var online = TryRead(AppPaths.CatalogOnlineCache);
            if (online is { Count: > 0 }) return (online, true);
        }
        var local = TryRead(Path.Combine(AppPaths.DocsModelsDir, "models.json"));
        return (local ?? new List<CatalogModel>(), false);
    }

    public static List<CatalogModel>? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            JsonElement arr;
            if (doc.RootElement.ValueKind == JsonValueKind.Array) arr = doc.RootElement;
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                     && doc.RootElement.TryGetProperty("models", out var m)
                     && m.ValueKind == JsonValueKind.Array) arr = m;
            else return null;
            var list = arr.Deserialize<List<CatalogModel>>(JsonOpts);
            return list is { Count: > 0 } ? list : null;
        }
        catch { return null; }
    }

    public static List<CatalogModel>? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return Parse(File.ReadAllText(path));
        }
        catch { return null; }
    }

    /// <summary>该模型全部可下载的包：官方 packs + 额外/社区包。</summary>
    public static List<PackEntry> GetPacks(CatalogModel m)
    {
        var list = new List<PackEntry>();
        Intros.TryGetValue(m.Id, out var intro);
        if (intro == null) DynamicIntros.TryGetValue(m.Id, out intro);
        var repo = m.Repo;
        foreach (var f in m.Packs)
        {
            var r = intro != null && intro.RepoOverrides.TryGetValue(f, out var ov) ? ov : repo;
            var note = intro != null && intro.PackNotes.TryGetValue(f, out var n) ? n : "";
            list.Add(new PackEntry(r, f, note, true, m.IsDeprecated));
        }
        if (intro != null)
            foreach (var x in intro.Extras)
                if (!list.Any(p => p.File == x.File && p.Repo == x.Repo))
                    list.Add(new PackEntry(x.Repo, x.File, x.Note, false, false, x.Group));
        return list;
    }

    public static bool IsDynamicRepo(string repo) => DynamicRepos.Contains(repo);

    private static readonly HashSet<string> DynamicRepos = new(StringComparer.OrdinalIgnoreCase);

    public static void RegisterDynamicRepo(string repo)
    {
        if (!string.IsNullOrWhiteSpace(repo)) DynamicRepos.Add(repo);
    }

    public static string Modality(List<string> input)
    {
        var map = new Dictionary<string, string> { ["text"] = "文本", ["image"] = "图像", ["audio"] = "音频", ["video"] = "视频" };
        var parts = input.Select(i => map.TryGetValue(i.ToLowerInvariant(), out var s) ? s : i);
        return string.Join(" / ", parts);
    }

    public static string TypeLabel(string type) => type.ToLowerInvariant() switch
    {
        "moe" => "MoE 混合专家",
        "dense" => "稠密模型（dense）",
        "hybrid" => "混合架构",
        _ => type,
    };

    // ------------------------------------------------------------------ 中文介绍

    private static Dictionary<string, ModelIntro> BuildIntros()
    {
        var d = new Dictionary<string, ModelIntro>
    {
        ["Qwen3.8-Flash-Next"] = new ModelIntro
        {
            Tagline = "Qwen 新一代旗舰级 MoE，多模态 + 262K 上下文，面向多卡大显存玩家",
            Summary = "Qwen3.8-Flash-Next 是通义千问的新一代大型 MoE 模型，支持文本、图像与视频输入，原生上下文 262,144 tokens，并自带 MTP 草稿加速器与视觉编码器。Basalt 为它准备了从 UD-IQ1_S（约 65.6 GiB）到 Q8_0（179 GiB）的 11 档量化包，选不过来的显存会由系统内存兜底（专家驻留内存），最多支持 8 卡并行。",
            Highlights = new()
            {
                "输入模态：文本 / 图像 / 视频",
                "11 个官方包：UD-IQ1_S 65.6 GiB 最小，Q8_0 179 GiB 最接近原版精度",
                "官方参考配置：--kv int8 或 nvfp4，--max-context 262144",
                "体积大，适合 32GB 以上显存或多卡；8GB 显卡需要大内存兜底、速度较慢",
            },
            Note = "本机（RTX 4060 Laptop 8GB 显存 + 96GB 内存）可以尝试最小的 UD-IQ1_S / UD-IQ1_M，但大部分专家要放在内存里，解码速度会明显慢于小模型。",
        },

        ["DeepSeek-V4.1-Flash"] = new ModelIntro
        {
            Tagline = "DeepSeek 新一代超大 MoE，1M 上下文、文本 + 图像，动辄 240GB 起步",
            Summary = "DeepSeek-V4.1-Flash 是 DeepSeek 的超大 MoE 模型，支持 1,048,576 tokens 超长上下文与图像输入，包内含分词器、Engram 表、DSpark 草稿器与视觉投影器。官方提供两条路线：UD-IQ1_M 单文件（约 242 GiB，Unsloth 动态度量，Engram 表默认从磁盘读取），以及“原生 MXFP4”两分卷包（-01 约 269 GiB + -02 约 207 GiB，共 511 GB，权重不做二次量化、更接近原版）。另有 1017 旧版的 UD-IQ1_M / UD-IQ2_XXS / NVFP4 三档（242 ~ 399 GiB）。",
            Highlights = new()
            {
                "上下文最长 1,048,576 tokens，输入：文本 / 图像",
                "提供 4 个 UD 量化档（242 ~ 399 GiB）+ 原生 MXFP4 两分卷包（共 511 GB）",
                "原生 MXFP4 包必须两个分卷一起下载、放在同一目录，启动时打开 -01",
                "原版测试条件为 121 GiB 内存 + 两张卡；8GB 笔记本显卡基本无缘",
            },
            Note = "所有包都远超本机磁盘剩余空间（约 460 GiB），建议仅作了解；如在其他机器下载，请预留至少 520 GB 连续空间。",
            Extras = new()
            {
                new ExtraPack { Repo = "FahadAlAlawi/DeepSeek-V4.1-Flash-1214-Basalt-RTX40", File = "DeepSeek-V4.1-Flash-1214-01.basalt", Note = "原生 MXFP4 第 1 分卷（与 -02 配套，必须一起下载）" },
                new ExtraPack { Repo = "FahadAlAlawi/DeepSeek-V4.1-Flash-1214-Basalt-RTX40", File = "DeepSeek-V4.1-Flash-1214-02.basalt", Note = "原生 MXFP4 第 2 分卷（与 -01 配套，必须一起下载）" },
            },
            PackNotes = new()
            {
                ["DeepSeek-V4.1-Flash-1214-01.basalt"] = "原生 MXFP4 第 1 分卷（与 -02 配套，必须一起下载）",
                ["DeepSeek-V4.1-Flash-1214-02.basalt"] = "原生 MXFP4 第 2 分卷（与 -01 配套，必须一起下载）",
                ["DeepSeek-V4.1-Flash-1214-UD-IQ1_M.basalt"] = "单文件 UD 量化版，最小体积",
                ["DeepSeek-V4.1-Flash-1017-NVFP4.basalt"] = "1017 旧版原生 NVFP4（约 399 GiB）",
                ["DeepSeek-V4.1-Flash-1017-UD-IQ1_M.basalt"] = "1017 旧版 UD 量化",
                ["DeepSeek-V4.1-Flash-1017-UD-IQ2_XXS.basalt"] = "1017 旧版 UD 量化（质量略高于 IQ1_M）",
            },
            RepoOverrides = new()
            {
                ["DeepSeek-V4.1-Flash-1017-NVFP4.basalt"] = "jesdga/DeepSeek-V4.1-Flash-1017-Basalt",
                ["DeepSeek-V4.1-Flash-1017-UD-IQ1_M.basalt"] = "jesdga/DeepSeek-V4.1-Flash-1017-Basalt",
                ["DeepSeek-V4.1-Flash-1017-UD-IQ2_XXS.basalt"] = "jesdga/DeepSeek-V4.1-Flash-1017-Basalt",
            },
        },

        ["Qwen3.8-27B"] = new ModelIntro
        {
            ParamsB = 27, ActiveB = 27,
            Tagline = "27B 稠密模型 + NVFP4 量化感知训练，19.7 GiB 单文件，质量接近 BF16",
            Summary = "Qwen3.8-27B 是稠密的 27B 参数模型（64 层，每次前向全部参与计算）。QUASAR 量化感知训练的 NVFP4 版本把整模型压进 19.7 GiB 单文件：相对 BF16（PPL 6.74）困惑度 6.83、KLD 仅 0.0262、同 top-1 一致率 92.8%，同时保留文本、图像、视频输入与 262,144 上下文，内置 MTP 层与 DFlash 2 草稿块。",
            Highlights = new()
            {
                "稠密 27B / 19.7 GiB（三个 27B 方案里体积最小、质量最高的组合）",
                "官方配置示例：--kv int8、--max-context 262144、--vision dynamic",
                "自带 MTP + DFlash 2 草稿加速，单张 24GB+ 显卡可全量放进显存",
                "8GB 显卡无法全量驻留，可借 96GB 内存运行但速度会明显下降",
            },
            Note = "想要“小而精”的质量型对话，这是目录里最值得下载的单文件模型之一。",
        },

        ["Qwen4-35B-A3B"] = new ModelIntro
        {
            ParamsB = 35, ActiveB = 3,
            Tagline = "Qwen 第四代 35B 总参 / 3B 激活 MoE，1M 上下文，文本图像视频全能（你当前主力模型的官方原版）",
            Summary = "Qwen4-35B-A3B 是 Qwen 第四代 35B 总参、约 3B 激活的 MoE 模型，每层 256 个专家取 top-8，支持 1,048,576 tokens 上下文、文本 / 图像 / 视频输入、工具调用与多槽并发。Basalt 包由官方 BF16 检查点转换而来：NVFP4 版 32.0 GiB（推荐，内置视觉塔、MTP 与 RadixArk DFlash 2 草稿器），MXFP8 版 57.6 GiB（更接近 BF16 但更慢）。本机正在用的 swift-heretic 与 unbound-1.4 都来自 Qwen4-35B-A3B 的两大社区微调家族——Swift 家族（ukisai 的省 token 推理微调及其 Heretic / 多语言修复 / GSQ-RCO 等衍生）与 Unbound 家族（nokeepai 的无审查微调及其社区量化衍生），下图文件列表已把两大家族在 Hugging Face 上实际存在 .basalt 文件的仓库逐一核对后全部收齐（共 67 个包）。",
            Highlights = new()
            {
                "官方 2 档：NVFP4 32.0 GiB（16GB 以上单卡可全量进显存，8GB 卡专家自动回落内存，实测可用）/ MXFP8 57.6 GiB（更接近 BF16，速度较慢）",
                "STQ 社区量化 5 档（22.8 ~ 30.3 GiB）：专为 6 ~ 24GB 显存分级优化",
                "Unbound 家族 21 档：nokeepai 原作 4 档（NVFP4 / NVFP4-PLE-Q8_0 / MXFP8 / MXFP8-PLE-Q8_0）+ 社区衍生 17 档（GPTQ 校准 NVFP4、Q8_0 / Q6_K / Q5_K_M、EXL3 5.05bpw、QB2、混合精度等）",
                "Swift 家族 39 档：ukisai 原版 2 档（NVFP4 / MXFP8）+ Heretic 去审查（含本机已装的那一档）、Heretic-Cyber、多语言修复、LiberShift、Abliterated、GSQ-RCO 低比特（IQ2_S ~ IQ3_S）、NumaroQ 5 档、NVFP4-Q8PLE / NVFP4-SSR 等",
                "去重与排除规则：同一文件的社区镜像仓库（Hunterx / sososo12345 / FahadAlAlawi / geoffsym / knosence 等）只保留原始仓库；ZeroYeanyi、kpetzr、Malte-Code 虽打 basalt 标签但仓库内没有 .basalt 文件、JRamirez-UAB 两款 21 GiB 精简包需额外 41 GB 外部 PLE 表与引擎补丁、Swiftfly2 属于另一条微调线，均未列入",
            },
            Note = "本机 8GB 显存 + 96GB 内存：Swift / Unbound 家族的 NVFP4 32 GiB 档与 IQ3_S/IQ4_XS（29~31 GiB）最合适，实测 52–115 tok/s；Q8_0 / MXFP8 / EXL3 等 52~62 GiB 档会吃掉大部分内存、速度明显下降；Abliterated / Heretic / LiberShift 为社区去审查微调，回答限制更少。",
            Extras = new()
            {
                new ExtraPack { Group = "stq", Repo = STQRepo, File = "Qwen4-35B-A3B-STQ-2.000bpw-6GB-8GB.basalt", Note = "STQ 2.0bpw · 6–8GB 显存档（最省显存）" },
                new ExtraPack { Group = "stq", Repo = STQRepo, File = "Qwen4-35B-A3B-STQ-2.500bpw-8GB.basalt", Note = "STQ 2.5bpw · 8GB 显存档" },
                new ExtraPack { Group = "stq", Repo = STQRepo, File = "Qwen4-35B-A3B-STQ-2.750bpw-12GB.basalt", Note = "STQ 2.75bpw · 12GB 显存档" },
                new ExtraPack { Group = "stq", Repo = STQRepo, File = "Qwen4-35B-A3B-STQ-3.000bpw-16GB.basalt", Note = "STQ 3.0bpw · 16GB 显存档" },
                new ExtraPack { Group = "stq", Repo = STQRepo, File = "Qwen4-35B-A3B-STQ-4.000bpw-24GB.basalt", Note = "STQ 4.0bpw · 24GB 显存档（STQ 中质量最高）" },

                // ---------------- Unbound 家族（社区无审查微调，nokeepai 原作 + 社区衍生） ----------------
                new ExtraPack { Group = "unbound", Repo = UnboundRepo, File = "Qwen4-35B-A3B-Unbound-NVFP4.basalt", Note = "Unbound v2.0 无审查微调 · NVFP4 专家 + IQ4_NL PLE（本机 unbound-1.4 里就是它）" },
                new ExtraPack { Group = "unbound", Repo = UnboundRepo, File = "Qwen4-35B-A3B-Unbound-NVFP4-PLE-Q8_0.basalt", Note = "Unbound v2.0 无审查微调 · NVFP4 专家 + Q8_0 PLE（嵌入表精度更高，约 41.6 GiB）" },
                new ExtraPack { Group = "unbound", Repo = UnboundRepo, File = "Qwen4-35B-A3B-Unbound-MXFP8.basalt", Note = "Unbound v2.0 无审查微调 · MXFP8 8bit（接近无损，约 46.1 GiB）" },
                new ExtraPack { Group = "unbound", Repo = UnboundRepo, File = "Qwen4-35B-A3B-Unbound-MXFP8-PLE-Q8_0.basalt", Note = "Unbound v2.0 无审查微调 · MXFP8 + Q8_0 PLE（体积最大，约 55.6 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "sandpies/Qwen4-35B-A3B-Unbound-Calib-NVFP4-Basalt", File = "Qwen4-35B-A3B-Unbound-v1.2-GPTQ-NVFP4-DFlash2-v072.basalt", Note = "Unbound v1.2 · GPTQ 校准 NVFP4 + DFlash2（约 32 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "sandpies/Qwen4-35B-A3B-Unbound-Calib-NVFP4-Basalt", File = "Qwen4-35B-A3B-Unbound-v1.2-GPTQ-NVFP4-MXFP8L4-DFlash2-v072.basalt", Note = "Unbound v1.2 · GPTQ 校准 NVFP4 + 4 层 MXFP8 + DFlash2（约 33.4 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "sandpies/Qwen4-35B-A3B-Unbound-Calib-NVFP4-Basalt", File = "Qwen4-35B-A3B-Unbound-v1.4-GPTQ-NVFP4-MXFP8L6-Q8D-DFlash2-v073.basalt", Note = "Unbound v1.4 · GPTQ 校准 NVFP4 + 6 层 MXFP8 + Q8 密集层（约 36.2 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "KokoAdvice/Qwen4-35B-A3B-Unbound-v2.0-NVFP4-PLE-BF16-Basalt", File = "Qwen4-35B-A3B-Unbound-NVFP4-PLE-BF16.basalt", Note = "Unbound v2.0 · NVFP4 + 完整 BF16 PLE 嵌入表（约 59.4 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "tuhoiisa/Mako-Pro-ThinkingCap-Qwen4-35B-A3B-Unbound-NVFP4-Basalt", File = "Mako-Pro-ThinkingCap-Qwen4-35B-A3B-Unbound-NVFP4-IQ4_NL.basalt", Note = "Mako-Pro ThinkingCap 衍生 · NVFP4 + IQ4_NL PLE（约 33.6 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "tuhoiisa/Mako-Pro-ThinkingCap-Qwen4-35B-A3B-Unbound-NVFP4-Basalt", File = "Mako-Pro-ThinkingCap-Qwen4-35B-A3B-Unbound-NVFP4-Q8.basalt", Note = "Mako-Pro ThinkingCap 衍生 · NVFP4 + Q8 高精度层（约 43.1 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "loetmacht/Qwen4-35B-A3B-Unbound-Calib-Basalt-NVFP4-Q8PLE", File = "Qwen4-35B-A3B-Unbound-Calib-v1.4-GPTQ-NVFP4-Q8PLE.basalt", Note = "Unbound v1.4 Calib · GPTQ 校准 NVFP4 + Q8_0 PLE（约 45.7 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "L3Digital/Qwen4-35B-A3B-Unbound-v2-Q8_0-Basalt", File = "Qwen4-35B-A3B-Unbound-v2-Q8_0.basalt", Note = "Unbound v2.0 · Q8_0（约 58 GiB，接近无损）" },
                new ExtraPack { Group = "unbound", Repo = "L3Digital/Qwen4-35B-A3B-Unbound-v2-Q6_K-Basalt-Ada", File = "Qwen4-35B-A3B-Unbound-v2-Q6_K.basalt", Note = "Unbound v2.0 · Q6_K（Basalt-Ada 分支构建，约 52.5 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "ajgazin/Qwen4-35B-A3B-Unbound-Q8_0-Basalt", File = "Qwen4-35B-A3B-Unbound-Q8_0.basalt", Note = "Unbound v2.0 · Q8_0（专家也保留 8 bit，约 57.5 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "ajgazin/Qwen4-35B-A3B-Unbound-v1.4-Q8_0-Basalt", File = "Qwen4-35B-A3B-Unbound-v1.4-Q8_0.basalt", Note = "Unbound v1.4 · Q8_0（专家也保留 8 bit，约 57.5 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "BaireDon/Qwen4-35B-A3B-Unbound-QB2-Basalt", File = "Qwen4-35B-A3B-Unbound-QB2-Ampere.basalt", Note = "Unbound v1.3 · QB2（RTX 30 系 Ampere 优化，约 35.2 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "BaireDon/Qwen4-35B-A3B-Unbound-QB2-Basalt", File = "Qwen4-35B-A3B-Unbound-QB2-MXFP6.basalt", Note = "Unbound v1.3 · QB2 + MXFP6（约 34.1 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "Cloudy-Boom/Qwen4-35B-A3B-Unbound-v2-Hybrid-Basalt", File = "Qwen4-35B-A3B-Unbound-v2-Hybrid-L0-15-32-39-MXFP8-IQ4PLE.basalt", Note = "Unbound v2.0 · 实验性混合精度：最敏感专家层 MXFP8 + 中间层 NVFP4（约 40.5 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "jdmsadfS/Qwen4-35B-A3B-Unbound-v1.4-Q5-K-M-Basalt", File = "Unbound-v1.4-Q5_K_M-Paired-L4downQ8-Q8PLE-DFlash2.basalt", Note = "Unbound v1.4 · Q5_K_M + Q8 层 + Q8 PLE + DFlash2（约 49.2 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "ncls-p/Qwen4-35B-A3B-Unbound-EXL3-5.05bpw-Basalt", File = "Qwen4-35B-A3B-Unbound-v1.4-EXL3-5.05bpw-OneCopy-DFlash2.basalt", Note = "Unbound v1.4 · EXL3 5.05bpw OneCopy + DFlash2（约 61.5 GiB）" },
                new ExtraPack { Group = "unbound", Repo = "SiriusFW/Qwen4-35B-A3B-Unbound-Nybrid-Basalt", File = "Qwen4-35B-A3B-Unbound-Hybrid10-PLE-Q8_0.basalt", Note = "Unbound v2.0 · Nybrid 混合精度 Hybrid10 + Q8_0 PLE（约 45.1 GiB）" },

                // ---------------- Swift 家族（社区高效推理微调：本机 swift-heretic 同族全部量化） ----------------
                new ExtraPack { Group = "swift", Repo = SwiftRepo, File = "Swift-Qwen4-35B-A3B-NVFP4.basalt", Note = "Swift 原版（ukisai）· NVFP4 标准 4bit 档（约 32 GiB）" },
                new ExtraPack { Group = "swift", Repo = SwiftRepo, File = "Swift-Qwen4-35B-A3B-MXFP8.basalt", Note = "Swift 原版（ukisai）· MXFP8 8bit（接近无损，约 57.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = SwiftHereticRepo, File = "Swift-Qwen4-35B-A3B-Heretic.basalt", Note = "Swift + Heretic 去审查微调 · NVFP4 专家 + int8 密集层（本机 swift-heretic 里就是它）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Cyber-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-Cyber-GSQ-RCO-IQ3_S-Multilingual-Fix.basalt", Note = "Heretic-Cyber 去审查 + 多语言修复 · GSQ-RCO IQ3_S（约 30 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Cyber-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-Cyber-GSQ-RCO-IQ3_XXS-Multilingual-Fix.basalt", Note = "Heretic-Cyber 去审查 + 多语言修复 · GSQ-RCO IQ3_XXS（约 29.1 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Cyber-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-Cyber-MXFP8-Multilingual-Fix.basalt", Note = "Heretic-Cyber 去审查 + 多语言修复 · MXFP8 8bit（约 57.7 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Cyber-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-Cyber-NVFP4-Multilingual-Fix.basalt", Note = "Heretic-Cyber 去审查 + 多语言修复 · NVFP4（约 32.1 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Cyber-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-Cyber-NVFP4-Q8PLE-Multilingual-Fix.basalt", Note = "Heretic-Cyber 去审查 + 多语言修复 · NVFP4 + Q8_0 PLE（约 41.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-GSQ-RCO-IQ3_S-Multilingual-Fix.basalt", Note = "Heretic 去审查 + 多语言修复 · GSQ-RCO IQ3_S（约 30 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-GSQ-RCO-IQ3_XXS-Multilingual-Fix.basalt", Note = "Heretic 去审查 + 多语言修复 · GSQ-RCO IQ3_XXS（约 29.1 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-MXFP8-Multilingual-Fix.basalt", Note = "Heretic 去审查 + 多语言修复 · MXFP8 8bit（约 57.7 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-NVFP4-Multilingual-Fix.basalt", Note = "Heretic 去审查 + 多语言修复 · NVFP4（约 32.1 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Heretic-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-Heretic-NVFP4-Q8PLE-Multilingual-Fix.basalt", Note = "Heretic 去审查 + 多语言修复 · NVFP4 + Q8_0 PLE（约 41.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-GSQ-RCO-IQ3_S-Multilingual-Fix.basalt", Note = "多语言修复（原版 Swift）· GSQ-RCO IQ3_S（约 30 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-Multilingual-Fix.basalt", Note = "多语言修复（原版 Swift）· GSQ-RCO IQ3_XXS（约 29.1 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-MXFP8-Multilingual-Fix.basalt", Note = "多语言修复（原版 Swift）· MXFP8 8bit（约 57.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-NVFP4-Multilingual-Fix.basalt", Note = "多语言修复（原版 Swift）· NVFP4（约 32 GiB）" },
                new ExtraPack { Group = "swift", Repo = "CreeJee/Swift-Qwen4-35B-A3B-Multilingual-Fix-Basalt", File = "Swift-Qwen4-35B-A3B-NVFP4-Q8PLE-Multilingual-Fix.basalt", Note = "多语言修复（原版 Swift）· NVFP4 + Q8_0 PLE（约 41.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = "KokoAdvice/Qwen4-35B-A3B-Swift-Heretic-NVFP4-SSR-Basalt", File = "Qwen4-35B-A3B-Swift-Heretic-NVFP4-SSR.basalt", Note = "Swift-Heretic（OS-Software 去审查版）· NVFP4-SSR（约 43.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = "loetmacht/Swift-Qwen4-35B-A3B-Uncensored-Heretic-Basalt-UD-Q5_K_XL-Q8PLE", File = "Swift-Qwen4-35B-heretic-UD-Q5_K_XL-Q8PLE.basalt", Note = "Swift-Uncensored-Heretic（OS-Software）· UD-Q5_K_XL + Q8 PLE（约 48.3 GiB）" },
                new ExtraPack { Group = "swift", Repo = "geoffsym/OS-Software_Swift-Qwen4-35B-A3B-Uncensored-Heretic-basalt", File = "OS-Software_Swift-Qwen4-35B-A3B-Uncensored-Heretic-NVFP4.basalt", Note = "Swift-Uncensored-Heretic（OS-Software 去审查版）· NVFP4（约 32 GiB）" },
                new ExtraPack { Group = "swift", Repo = "geoffsym/OS-Software_Swift-Qwen4-35B-A3B-Uncensored-Heretic-basalt", File = "OS-Software_Swift-Qwen4-35B-A3B-Uncensored-Heretic-MXFP8.basalt", Note = "Swift-Uncensored-Heretic（OS-Software 去审查版）· MXFP8 8bit（约 57.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = "akumaburn/Swift-Qwen4-35B-A3B-LiberShift-Basalt", File = "Swift-Qwen4-35B-A3B-LiberShift-NVFP4.basalt", Note = "LiberShift 去安全对齐微调 · NVFP4（约 31.9 GiB）" },
                new ExtraPack { Group = "swift", Repo = "akumaburn/Swift-Qwen4-35B-A3B-LiberShift-Basalt", File = "Swift-Qwen4-35B-A3B-LiberShift-MXFP8.basalt", Note = "LiberShift 去安全对齐微调 · MXFP8 8bit（约 57.5 GiB）" },
                new ExtraPack { Group = "swift", Repo = "alruma/Swift-Qwen4-35B-A3B-Abliterated-Basalt-NVFP4", File = "Swift-Qwen4-35B-A3B-Abliterated-NVFP4.basalt", Note = "Abliterated 去审查微调（andrewting 基座）· NVFP4-Q8 档（约 42.3 GiB，ZeroYeanyi 同文件转存）" },
                new ExtraPack { Group = "swift", Repo = "Baisyu/Swift-Qwen4-35B-A3B-NVFP4-Q8-PLE-Basalt", File = "Swift-Qwen4-35B-A3B-NVFP4-Q8_PLE.basalt", Note = "Swift 原版 · NVFP4 + Q8_0 PLE（约 41.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = "bleachht/Swift-Qwen4-35B-A3B-abliterated-GSQ-RCO-TH-Wisp-Basalt", File = "IQ2_S/Swift-Qwen4-35B-A3B-GSQ-RCO-IQ2_S-abliterated-th-wisp37-Ada.basalt", Note = "Abliterated + 泰语输出头 · GSQ-RCO IQ2_S（约 26.5 GiB）" },
                new ExtraPack { Group = "swift", Repo = "bleachht/Swift-Qwen4-35B-A3B-abliterated-GSQ-RCO-TH-Wisp-Basalt", File = "IQ3_S/Swift-Qwen4-35B-A3B-GSQ-RCO-IQ3_S-abliterated-th-wisp37-Ada.basalt", Note = "Abliterated + 泰语输出头 · GSQ-RCO IQ3_S（约 29.5 GiB）" },
                new ExtraPack { Group = "swift", Repo = "bleachht/Swift-Qwen4-35B-A3B-abliterated-GSQ-RCO-TH-Wisp-Basalt", File = "IQ3_XXS/Swift-Qwen4-35B-A3B-GSQ-RCO-IQ3_XXS-abliterated-th-wisp37-Ada.basalt", Note = "Abliterated + 泰语输出头 · GSQ-RCO IQ3_XXS（约 28.5 GiB）" },
                new ExtraPack { Group = "swift", Repo = "dmitryko/Swift-Qwen4-35B-A3B-IQ3_S-IQ4NL-Basalt", File = "Swift-Qwen4-35B-A3B-IQ3_S-IQ4NL.basalt", Note = "Swift 原版 · IQ3_S + IQ4_NL 精简包（约 29.2 GiB，比同档小 48%）" },
                new ExtraPack { Group = "swift", Repo = "fritskarl/Swift-Qwen4-35B-A3B-NVFP4-MXFP8-Q8-basalt", File = "Swift-Qwen4-35B-A3B-NVFP4-MXFP8-Q8.basalt", Note = "Swift 注意力权重 + NVFP4 专家 + MXFP8/Q8 混合（mxfp0 融合版，约 32.1 GiB）" },
                new ExtraPack { Group = "swift", Repo = "Numaro/Swift-Qwen4-35B-A3B-NumaroQ-Basalt", File = "Swift-Qwen4-35B-A3B-NumaroQ-IQ2_S.basalt", Note = "Swift 原版 · NumaroQ IQ2_S（约 27.1 GiB）" },
                new ExtraPack { Group = "swift", Repo = "Numaro/Swift-Qwen4-35B-A3B-NumaroQ-Basalt", File = "Swift-Qwen4-35B-A3B-NumaroQ-IQ3_S.basalt", Note = "Swift 原版 · NumaroQ IQ3_S（约 29.2 GiB）" },
                new ExtraPack { Group = "swift", Repo = "Numaro/Swift-Qwen4-35B-A3B-NumaroQ-Basalt", File = "Swift-Qwen4-35B-A3B-NumaroQ-IQ4_XS.basalt", Note = "Swift 原版 · NumaroQ IQ4_XS（约 31.4 GiB）" },
                new ExtraPack { Group = "swift", Repo = "Numaro/Swift-Qwen4-35B-A3B-NumaroQ-Basalt", File = "Swift-Qwen4-35B-A3B-NumaroQ-NVFP4.basalt", Note = "Swift 原版 · NumaroQ NVFP4（约 31.9 GiB）" },
                new ExtraPack { Group = "swift", Repo = "Numaro/Swift-Qwen4-35B-A3B-NumaroQ-Basalt", File = "Swift-Qwen4-35B-A3B-NumaroQ-Q4_K_M.basalt", Note = "Swift 原版 · NumaroQ Q4_K_M（约 32.4 GiB）" },
                new ExtraPack { Group = "swift", Repo = "troed/Swift-Qwen4-35B-A3B-Q8PLE-DBlaze", File = "Swift-Qwen4-35B-A3B-NVFP4-Q8PLE-DBlaze.basalt", Note = "Swift 原版 · NVFP4 + Q8_0 PLE + DBlaze（约 41.6 GiB）" },
                new ExtraPack { Group = "swift", Repo = "ubm/Swift-Qwen4-35B-A3B-GSQ-RCO-IQ3_S-Basalt-Ampere", File = "Swift-Qwen4-35B-A3B-GSQ-RCO-IQ3-S.basalt", Note = "Swift GSQ-RCO · IQ3_S（RTX 30 系 Ampere 构建，约 29.2 GiB）" },
                new ExtraPack { Group = "swift", Repo = "ubm/Swift-Qwen4-35B-A3B-IQ3_XXS-Basalt-Ampere", File = "Swift-Qwen4-35B-A3B-IQ3_XXS-Vision.basalt", Note = "Swift GSQ-RCO · IQ3_XXS + 视觉编码器（RTX 30 系 Ampere 构建，约 28.2 GiB）" },
            },
        },

        ["Qwen3.6-35B-A3B"] = new ModelIntro
        {
            ParamsB = 35, ActiveB = 3,
            Tagline = "上一代 35B MoE，21 GiB 单卡全量装下；官方已标记弃用，建议改用 Qwen4-35B-A3B",
            Summary = "Qwen3.6-35B-A3B 是上一代 35B MoE 模型，NVFP4 单文件 21.1 GiB，单卡即可把全部权重放进显存，质量 KLD 0.0119、top-1 一致率 96.8%。官方目录已把它标为弃用（后继者 Qwen4-35B-A3B），并且默认构建已不再包含它；如无特殊原因请直接选择 Qwen4-35B-A3B。",
            Highlights = new()
            {
                "单卡方案：21.1 GiB 单文件，16GB 以上显存可全量驻留",
                "已弃用（successor: Qwen4-35B-A3B），默认构建不加载",
                "支持 262,144 上下文，文本 / 图像 / 视频输入",
            },
            Note = "不推荐新下载，仅保留供已有用户参考。",
        },

        ["Hy4-flash"] = new ModelIntro
        {
            Tagline = "腾讯混元 Hy4-flash：42 层混合注意力 + Engram 表，147.8 GiB NVFP4 单文件",
            Summary = "Hy4-flash 是腾讯混元的新一代 MoE 模型，由官方 BF16 检查点一次性舍入为 NVFP4：42 层混合注意力（12 层稀疏 MLA + 30 层滑窗）、每层 512 专家 top-16，另带 63.4GB 的 Engram 表、SigLIP2 视觉编码器与 DFly2 草稿器。单文件即可推理，最长 1,048,576 tokens 上下文，推荐 --kv fp8 / fp16。",
            Highlights = new()
            {
                "147.8 GiB 单文件（含 63.4GB Engram 表），需要多卡或“大内存 + 多卡 peer”",
                "输入模态：文本 / 图像（--vision dynamic）",
                "DFly2 草稿加速默认开启，输出经过校验不改变模型结果",
                "1M 上下文：--kv fp8 可让缓存减半（约 8.4 GiB）",
            },
            Note = "远超 8GB 显存笔记本的承载范围；96GB 内存也不足以完整缓存，仅供了解。",
        },

        ["Inkling-2-Mini"] = new ModelIntro
        {
            Tagline = "Thinking Machines Lab 出品的 18.3 GiB 轻量 MoE，KLD 0.00297 几乎无损",
            Summary = "Inkling 2 Mini 来自 Thinking Machines Lab，24 次“访问”48 个块、128 专家 top-8，官方发布就是 NVFP4 / MXFP8 混合精度，Basalt 原样搬入单文件（19.6 GB / 18.26 GiB），几乎没有二次量化损失（KLD 0.00297，top-1 97.83%）。支持图像输入、1,048,576 上下文、DSpark 草稿器，以及模板内的推理强度分级与工具调用。",
            Highlights = new()
            {
                "18.3 GiB 的体积在 96GB 内存的本机上很友好，是除 Qwen4 外最值得一试的 MoE",
                "KLD 0.00297 / top-1 97.83%，官方权重原样保留",
                "输入：文本 / 图像；上下文 1M，专家可部分回落到内存",
                "支持 inference effort 分级与工具调用",
            },
            Note = "8GB 显存下需要把一部分专家放到内存，速度和 Qwen4-Unbound 接近或略慢。",
        },

        ["ERNIE-5.5-Flash"] = new ModelIntro
        {
            Tagline = "百度 ERNIE 5.5 Flash 预览版，155 GiB 原生 MXFP4 纯文本大模型",
            Summary = "ERNIE-5.5-Flash-Preview 的社区原生 MXFP4 包：路由专家保留上游 MXFP4 位级数据，主干为 Q8_0 / BF16 / F32，自带三阶段 DSpark 草稿器。纯文本模型，43 层、每层 512 专家 top-10、1M 上下文。官方建议 192GB 系统内存 + 1~2 张 16–32GB 显卡，属于工作站级模型。",
            Highlights = new()
            {
                "155.3 GiB 单文件，仅文本输入（不含视觉）",
                "原生 MXFP4 专家不失真；Q8_0 主干",
                "官方建议：192GB 内存 + Blackwell 16–32GB 显卡",
            },
            Note = "本机内存 96GB 低于作者建议的 192GB，且文件超出剩余磁盘空间，仅供了解。",
        },

        ["Gemma-4-26B-A4B"] = new ModelIntro
        {
            ParamsB = 26, ActiveB = 4,
            Tagline = "Google Gemma 4 的 MoE 版本（26B 总参 / 4B 激活），18.4 GB 单文件，支持图像",
            Summary = "Gemma-4-26B-A4B-it 是 Google Gemma 4 的 MoE 指令模型：128 个专家取 top-8，NVFP4 专家 + FP8 注意力 / MLP，单文件 18.4 GB，单卡（权重放显存、token 嵌入放内存）即可运行，8GB 显卡也在支持范围。支持图像输入（每张图最多 280 tokens）、262,144 上下文，并附带 Google 的 assistant 草稿器。",
            Highlights = new()
            {
                "18.4 GB 单文件，单卡可跑，8GB 显卡可用",
                "输入：文本 / 图像（--vision dynamic，每图最多 280 tokens）",
                "MoE 架构里比较省资源的一档，适合 8–16GB 显卡体验 Gemma 4",
                "默认 --max-context 8192，可按需调大到 262144",
            },
        },

        ["Gemma-4-31B"] = new ModelIntro
        {
            ParamsB = 31, ActiveB = 31,
            Tagline = "Google Gemma 4 的 31B 稠密版，24.3 GiB 单文件，支持图像",
            Summary = "Gemma-4-31B-it 是 Gemma 4 的 31B 稠密指令模型：NVFP4 MLP + FP8 注意力，单文件 24.3 GiB，单卡可跑（权重放显存、token 嵌入放内存）。支持图像输入（每图最多 280 tokens）、262,144 上下文与内置 assistant 草稿器。相比 26B-A4B，稠密版每 token 参与计算的参数更多、质量更高，但速度更慢。",
            Highlights = new()
            {
                "24.3 GiB 单文件，单卡可跑；8GB 显卡需要内存兜底",
                "输入：文本 / 图像；上下文 262,144",
                "稠密 31B：质量优先于速度",
            },
        },

        ["Gemma-4-12B"] = new ModelIntro
        {
            ParamsB = 12, ActiveB = 12,
            Tagline = "Google Gemma 4 的 12B 稠密版，13.4 GiB，纯文本，目录中体积最小的一档",
            Summary = "Gemma-4-12B-it 是 Gemma 4 的 12B 稠密指令模型，FP8 量化单文件仅 13.4 GiB，是模型目录里体积最小的一个（适合 12–16GB 以上显卡本地体验 Gemma 4）。注意它是纯文本版本，不支持图像 / 音频输入；上下文最长 262,144。",
            Highlights = new()
            {
                "13.4 GiB 单文件，本机 8GB 显存需要部分权重走内存",
                "仅文本输入（无视觉）",
                "体积小、下载快，适合先体验 Gemma 4 的风格",
            },
        },

        ["GLM-5.3-Flash"] = new ModelIntro
        {
            Tagline = "智谱 GLM-5.3-Flash：目录中有介绍与指南，但官方暂未发布可下载的 .basalt 包",
            Summary = "GLM-5.3-Flash 是智谱的新一代 MoE 模型（288 专家 top-8，1M 上下文），在 Basalt 上需要自行把 Unsloth 的 GGUF 权重转换打包（官方指南给出了详细步骤）。当前模型目录里它的 packs 列表为空：既没有官方 .basalt 包，也没有社区包，因此本页无法直接在线下载。",
            Highlights = new()
            {
                "目前无已发布的可下载包，仅供查看规格与官方指南",
                "输入：纯文本；上下文最长 1,048,576",
                "官方指南中提供了从 GGUF 自行转换的方法",
            },
            Note = "如果你之后发布了 .basalt 包，刷新模型目录后会自动出现在这里。",
        },

        ["Mistral-5-Nano"] = new ModelIntro
        {
            ParamsB = 95, ActiveB = 7,
            Tagline = "Mistral 5 Nano Preview：95B 总参 / 7B 激活，MXFP4 原样保留，55.2 GiB",
            Summary = "Mistral 5 Nano Preview 是 Mistral 的新一代 MoE 模型：95B 总参、约 7B 激活，72 个块中混合了 DeltaProduct 混合器、稀疏注意力、MoE 与稠密 MLP，并带 MTP 草稿块。路由专家直接使用官方发布的 MXFP4 位，其余部分最多从 BF16 舍入一次，单文件 59.2 GB / 55.15 GiB，支持文本、图像与工具调用。",
            Highlights = new()
            {
                "55.2 GiB 单文件，官方测试平台为 64GB 内存整机，8GB 显卡带不动",
                "输入：文本 / 图像；上下文最长 1,048,576",
                "自带 MTP 草稿器；原生 MXFP4 专家",
            },
            Note = "本机磁盘放得下，但 8GB 显存的 RTX 4060 Laptop 不适合运行，不建议下载。",
        },

        ["Muse-Glimmer-1.5-30B"] = new ModelIntro
        {
            ParamsB = 30, ActiveB = 30,
            Tagline = "Meta Muse Glimmer 1.5 30B 稠密模型，支持文本 / 图像 / 视频与工具调用",
            Summary = "Muse Glimmer 1.5 30B 是 Meta 的 30B 稠密模型，支持文本、图像、视频输入与工具调用，自带 DFlash 2 草稿器。官方 NVFP4 包 17.98 GiB（与 Meta 发布逐字节一致，29 个块、上下文 1M）。另有社区 IQ3_S 包（纯文本 13.42 GiB / 文本+视觉 15.04 GiB）以及同尺寸的 Uncensored（无审查）版本，对小显存更友好，也更适合本地自由对话。",
            Highlights = new()
            {
                "NVFP4 原版 17.98 GiB：质量最接近原始发布，适合 16GB+ 显存",
                "社区 IQ3_S 13.4 / 15.0 GiB：体积更小，8GB 显卡更容易跑",
                "输入：文本 / 图像 / 视频；上下文最长 1,048,576",
                "Uncensored 版本为社区移除拒答限制的微调，内容风格更开放",
            },
            Note = "本机 8GB 显存建议选 IQ3_S（文本 13.4 GiB）或 IQ3_S-Vision（15.0 GiB）。",
            Extras = new()
            {
                new ExtraPack { Repo = MuseIqRepo, File = "Muse-Glimmer-1.5-30B-IQ3_S-Basalt-RTX40.basalt", Note = "社区 IQ3_S · 纯文本版（13.42 GiB）" },
                new ExtraPack { Repo = MuseIqRepo, File = "Muse-Glimmer-1.5-30B-IQ3_S-Vision-Basalt-RTX40.basalt", Note = "社区 IQ3_S · 文本 + 视觉（15.04 GiB）" },
                new ExtraPack { Repo = MuseUncRepo, File = "Muse-Glimmer-1.5-30B-Uncensored-IQ3_S-Basalt-RTX40.basalt", Note = "Uncensored 无审查版 · IQ3_S 纯文本（13.42 GiB）" },
                new ExtraPack { Repo = MuseUncRepo, File = "Muse-Glimmer-1.5-30B-Uncensored-IQ3_S-Vision-Basalt-RTX40.basalt", Note = "Uncensored 无审查版 · IQ3_S 文本 + 视觉（15.04 GiB）" },
            },
        },
    };
        MergeCommunityExtras(d);
        return d;
    }
}