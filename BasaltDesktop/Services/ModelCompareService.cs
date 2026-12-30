using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BasaltDesktop.Services;

public enum CompareLevel
{
    Current,
    Stronger,
    SlightlyStronger,
    Mixed,
    AboutSame,
    SlightlyWeaker,
    Weaker,
    Unrunnable,
}

public sealed class ModelCompareResult
{
    public CompareLevel Level;
    public string Badge = "";
    public string BadgeFg = "#AEB9C9";
    public string BadgeBg = "#1B222D";
    public string Headline = "";
    public List<(string Label, string Value, string Fg)> Rows = new();
    public string Footnote = "";

    public string Signature()
    {
        var h = new System.Text.StringBuilder(Badge).Append('|').Append(Headline);
        foreach (var r in Rows) h.Append('|').Append(r.Label).Append(':').Append(r.Value);
        return h.ToString();
    }
}

public sealed class CurrentModelBaseline
{
    public string Alias = "";
    public string ConfigFile = "";
    public string File = "";
    public string FullPath = "";
    public string QuantName = "";
    public string BaseId = "";
    public string Type = "dense";
    public double ParamsB, ActiveB, Bits, WeightGiB;
    public int ConfiguredContext, NativeContext;
    public List<string> Input = new() { "text" };
    public bool Loaded, CanRun = true;
    public double TokLow, TokHigh;
    public PackAdvice? Advice;

    public string SpeedText => TokHigh > 0 ? $"{Fmt(TokLow)}–{Fmt(TokHigh)} tok/s（估算）" : "暂无估算";
    public string InputText => ModelCatalog.Modality(Input);

    internal static string Fmt(double v) => v >= 10 ? v.ToString("0") : v.ToString("0.0");
}

/// <summary>
/// 将候选模型 / 量化档与当前运行模型逐项比较。
/// 能力部分只用可解释指标（基座、参数与激活规模、量化位宽、上下文、输入模态、微调定位），不伪造 benchmark 分数；
/// 速度部分用与「本机适配评估」完全相同的带宽模型估算，并明确标注为估算。
/// </summary>
public static class ModelCompareService
{
    private const string FgText = "#C9D2DE";
    private const string FgGood = "#4CD06A";
    private const string FgWarn = "#E3A83A";
    private const string FgBad = "#FF8179";
    private const string FgInfo = "#58A6FF";

    public static CurrentModelBaseline BuildBaseline(IReadOnlyList<CatalogModel> catalog, MachineProfile? mc)
    {
        var b = new CurrentModelBaseline();
        var health = App.Server?.Health;
        b.Loaded = health is { Loaded: true };
        if (b.Loaded) b.Alias = health!.Model;

        var cfg = App.Configs.FirstOrDefault(c =>
            (health is { Loaded: true } && c.Alias.Equals(health.Model, StringComparison.OrdinalIgnoreCase)) ||
            (c.FileName.Equals(App.Settings.ConfigFile, StringComparison.OrdinalIgnoreCase)));
        if (cfg == null) cfg = App.Server?.CurrentConfig;

        string modelRel = "", alias = "";
        int ctx = health is { MaxContext: > 0 } ? health.MaxContext : 0;
        if (cfg != null)
        {
            b.ConfigFile = cfg.FileName;
            if (string.IsNullOrEmpty(b.Alias)) b.Alias = cfg.Alias;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfg.FullPath));
                if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                {
                    var m0 = arr[0];
                    modelRel = m0.TryGetProperty("model", out var mp) ? mp.GetString() ?? "" : "";
                    if (m0.TryGetProperty("alias", out var ap)) alias = ap.GetString() ?? "";
                    if (m0.TryGetProperty("max-context", out var cp) && cp.ValueKind == JsonValueKind.Number)
                        ctx = cp.GetInt32();
                }
            }
            catch { }
        }
        if (string.IsNullOrEmpty(b.Alias)) b.Alias = alias.Length > 0 ? alias : "当前配置模型";

        string modelName = Path.GetFileName(modelRel.Replace('/', '\\'));
        if (string.IsNullOrEmpty(modelName)) modelName = b.Alias + ".basalt";
        b.File = modelName;
        b.QuantName = Advisor.ParseQuant(modelName).Name;
        b.Bits = Advisor.ParseQuant(modelName).Bits;

        string full = "";
        if (modelRel.Length > 0)
        {
            string norm = modelRel.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            full = Path.IsPathRooted(norm) ? norm : Path.GetFullPath(Path.Combine(AppPaths.RootDir, norm));
        }
        if (full.Length == 0 || !File.Exists(full))
        {
            try
            {
                full = Directory.EnumerateFiles(AppPaths.ModelsDir, modelName, SearchOption.AllDirectories).FirstOrDefault() ?? full;
            }
            catch { }
        }
        b.FullPath = full;
        long size = 0;
        try { if (File.Exists(full)) size = new FileInfo(full).Length; } catch { }

        var baseM = MatchBase(catalog, modelName) ?? MatchBase(catalog, b.Alias);
        b.BaseId = baseM?.Id ?? "";
        b.Type = baseM?.Type ?? (modelName.Contains("A3B", StringComparison.OrdinalIgnoreCase) ? "moe" : "dense");
        if (baseM != null)
        {
            b.NativeContext = baseM.MaxContext;
            b.Input = new List<string>(baseM.Input);
            ModelCatalog.Intros.TryGetValue(baseM.Id, out var bi);
            b.ParamsB = bi?.ParamsB ?? ParseParam(modelName, false);
            b.ActiveB = bi?.ActiveB ?? ParseParam(modelName, true);
            var synthetic = new CatalogModel
            {
                Id = "baseline:" + b.BaseId, Name = b.Alias, Type = b.Type, Input = b.Input,
                MaxContext = b.NativeContext, ExpertsInRam = baseM.ExpertsInRam,
            };
            var intro = new ModelIntro { ParamsB = b.ParamsB, ActiveB = b.ActiveB };
            var advice = Advisor.AssessPack(synthetic, intro, new PackEntry("本机", modelName, "", true, false), size > 0 ? size : null, mc ?? DefaultMc(), true);
            b.Advice = advice;
            b.WeightGiB = advice.WeightGiB;
            b.TokLow = advice.TokLow; b.TokHigh = advice.TokHigh;
            b.CanRun = advice.CanRun;
        }
        else
        {
            b.WeightGiB = size > 0 ? size / 1073741824.0 : 0;
            b.ActiveB = ParseParam(modelName, true); b.ParamsB = ParseParam(modelName, false);
        }

        b.ConfiguredContext = ctx > 0 ? ctx : b.NativeContext;
        if (b.Input.Count == 0) b.Input.Add("text");
        return b;
    }

    private static MachineProfile DefaultMc() => new() { GpuName = "RTX 4060 Laptop GPU", VramGb = 8, RamGb = 96, GpuBw = 272, RamBw = 60 };

    public static ModelCompareResult CompareModel(
        CurrentModelBaseline b, CatalogModel m, ModelIntro? intro, PackEntry? bestPack, PackAdvice? bestAdvice,
        IReadOnlyList<CatalogModel> catalog, bool isThisCurrent)
    {
        var res = new ModelCompareResult();
        string targetName = string.IsNullOrEmpty(m.Name) ? m.Id : m.Name;
        string tLabel = bestPack?.File ?? targetName;
        var qi = bestPack != null ? Advisor.ParseQuant(bestPack.File, bestPack.Note) : new QuantInfo { Name = "权重格式待定", Bits = 4.5, Tier = "量化待定" };

        string tBaseId = ResolveFamilyId(m, catalog);
        bool sameBase = tBaseId.Length > 0 && tBaseId.Equals(b.BaseId, StringComparison.OrdinalIgnoreCase);
        double tp = intro?.ParamsB ?? ParseParam(m.Id + " " + m.Name, false);
        double ta = intro?.ActiveB ?? ParseParam(m.Id + " " + m.Name, true);
        int tCtx = m.MaxContext;
        var tInput = m.Input != null && m.Input.Count > 0 ? m.Input : new List<string> { "text" };

        // 各维度得分（仅作透明综合判断，不冒充外部跑分）
        double capQ = 0, speedS = 0, ctxS = 0, modS = 0;
        bool canRun = bestAdvice?.CanRun ?? true;
        double ratio = 1;

        // 1) 架构与参数规模 + 微调定位
        if (isThisCurrent)
        {
            res.Level = CompareLevel.Current;
            res.Badge = "当前正在使用";
            SetColors(res, FgInfo);
            res.Headline = "这就是你当前正在运行的模型文件，能力与速度就是现状基准。";
            res.Rows.Add(("当前基准", $"{b.Alias} · {b.QuantName} · 权重 {b.WeightGiB:F1} GiB · 运行上下文 {b.ConfiguredContext:N0} tokens", FgText));
            res.Rows.Add(("一致性", $"当前引擎{(b.Loaded ? "已加载" : "配置选中")}此文件：{b.File}", FgText));
            res.Rows.Add(("微调与用途", "若你想体验同模型的其它量化版本，可展开下方不同量化档查看「相对当前」的速度与精度取舍。", FgText));
            res.Footnote = BaselineFootnote(b);
            return res;
        }

        var tFeatures = FeatureTags(m.Id + " " + m.Name + " " + m.Repo);
        var bFeatures = FeatureTags(b.File + " " + b.Alias);
        var fineNotes = CompareFineTune(bFeatures, tFeatures);
        string scaleText;
        if (sameBase)
        {
            scaleText = $"与当前同属基座「{b.BaseId}」，基础模型规模相同";
            if (tp > 0) scaleText += $"（总参数约 {tp:0.#}B" + (ta > 0 ? $"，激活约 {ta:0.#}B" : "") + "）";
        }
        else if (tp <= 0 || b.ParamsB <= 0)
        {
            scaleText = tp > 0
                ? $"目标模型参数约 {tp:0.#}B" + (ta > 0 ? $" / 激活 {ta:0.#}B" : "") + "，当前基准的准确参数量未收录，不能仅凭体积判定强弱"
                : "目标与当前缺少可靠的参数量数据，不按模型名字硬猜能力强弱";
        }
        else
        {
            double rTot = tp / b.ParamsB;
            double rAct = ta > 0 && b.ActiveB > 0 ? ta / b.ActiveB : rTot;
            double scaleSig = 0.5 * Clamp(Math.Log(rTot, 2), -1.5, 1.5) + 0.5 * Clamp(Math.Log(rAct, 2), -1.5, 1.5);
            capQ += scaleSig >= 0.5 ? 1.2 : scaleSig >= 0.2 ? 0.5 : scaleSig <= -0.5 ? -1.2 : scaleSig <= -0.2 ? -0.5 : 0;
            string cmp = scaleSig >= 0.5 ? "模型/激活规模明显大于当前" : scaleSig >= 0.2 ? "模型规模略大于当前"
                : scaleSig <= -0.5 ? "模型/激活规模明显小于当前" : scaleSig <= -0.2 ? "模型规模略小于当前" : "参数规模与当前接近";
            scaleText = $"{cmp}：目标约 {tp:0.#}B" + (ta > 0 ? $"（激活 {ta:0.#}B）" : "") +
                        $"，当前基座约 {b.ParamsB:0.#}B" + (b.ActiveB > 0 ? $"（激活 {b.ActiveB:0.#}B）" : "") + "。参数量只是上限参考，训练数据与后训练同样影响实际效果";
        }
        res.Rows.Add(("模型能力与规模", scaleText + "。" + string.Join(" ", fineNotes), capQ > 0.4 ? FgGood : capQ < -0.4 ? FgBad : FgText));

        // 2) 量化精度（模型卡以最推荐的可运行包为代表；单档结论见下方每个权重行）
        double qd = CompareQuantBits(qi.Bits, b.Bits, out string qText, out string qShort, out int qPenalty);
        capQ -= qPenalty;
        string qNote = bestPack != null
            ? $"以下精度/速度结论以当前综合首选包「{tLabel}」（{qi.Name}）为代表；下方每个权重档也都有各自的「相对当前」结论。"
            : "权重文件大小尚未全部拿到，暂按代表量化格式比较；大小到位后下方会自动刷新。";
        res.Rows.Add(("量化与精度", $"{qText}。当前为 {b.QuantName}（等效 {b.Bits:0.#} bit）；代表包为 {qi.Name}（{qi.Tier}）。{qNote}", capQ >= 0 && qd >= -0.2 ? FgGood : qd <= -1 ? FgBad : qd < -0.2 ? FgWarn : FgText));

        // 3) 预计速度与可运行性
        string speedLine;
        if (bestAdvice != null)
        {
            if (!bestAdvice.CanRun)
            {
                speedS = -2;
                speedLine = $"代表包在本机跑不动：{bestAdvice.Headline} 当前模型{ (b.CanRun ? "正在本机正常运行" : "配置可运行") }，这一项明显弱于当前。";
            }
            else
            {
                double cm = (b.TokLow + b.TokHigh) / 2, tm = (bestAdvice.TokLow + bestAdvice.TokHigh) / 2;
                ratio = cm > 0.1 ? tm / cm : 1;
                speedS = ratio >= 1.4 ? 1.3 : ratio >= 1.12 ? 0.6 : ratio <= 0.6 ? -1.3 : ratio <= 0.85 ? -0.6 : 0;
                string rel = ratio >= 1.12 ? $"预计解码比当前快约 {(ratio - 1) * 100:0}%" : ratio <= 0.88 ? $"预计解码比当前慢约 {(1 - ratio) * 100:0}%" : "预计解码速度与当前接近";
                speedLine = $"代表包预计 {CurrentModelBaseline.Fmt(bestAdvice.TokLow)}–{CurrentModelBaseline.Fmt(bestAdvice.TokHigh)} tok/s，当前模型预计 {b.SpeedText}；{rel}。两者都用同一套本机显存/内存带宽模型估算，非实测承诺。";
            }
        }
        else speedLine = "代表包大小还在获取中，暂时无法计算相对当前的速度差；同基座原生上下文与模态可先看下面两项。";
        res.Rows.Add(("本机速度与可用性", speedLine, !canRun ? FgBad : speedS > 0 ? FgGood : speedS < 0 ? FgWarn : FgText));

        // 4) 资源占用
        string memLine;
        if (bestAdvice != null && bestAdvice.WeightGiB > 0)
        {
            double diff = b.WeightGiB - bestAdvice.WeightGiB;
            string diffTxt = diff >= 0.5 ? $"权重比当前小 {diff:F1} GiB，内存/显存压力更小" : diff <= -0.5 ? $"权重比当前大 {-diff:F1} GiB，占用更高" : "权重大小与当前基本相同";
            memLine = $"代表包权重 {bestAdvice.WeightGiB:F1} GiB（{bestAdvice.Resource}），当前权重 {b.WeightGiB:F1} GiB；{diffTxt}。";
        }
        else memLine = $"当前模型权重 {b.WeightGiB:F1} GiB；目标包权重大小获取后会自动给出内存压力对比。";
        res.Rows.Add(("显存 / 内存占用", memLine, FgText));

        // 5) 上下文窗口与模态
        int curWin = b.ConfiguredContext > 0 ? b.ConfiguredContext : b.NativeContext;
        string ctxRel;
        if (tCtx <= 0 || curWin <= 0)
        {
            ctxRel = "上下文窗口缺少可核对数据";
        }
        else if (tCtx >= curWin * 2)
        {
            ctxS = 0.6; ctxRel = $"原生上下文 {tCtx:N0} 高于当前运行窗口 {curWin:N0}（长文档余量更大；实际还需 KV 显存/内存预算，当前基座原生上限为 {b.NativeContext:N0}）";
        }
        else if (tCtx >= curWin * 0.9)
        {
            ctxRel = $"原生上下文 {tCtx:N0} 与当前运行窗口 {curWin:N0} 基本同档（当前基座原生上限 {b.NativeContext:N0}，只是当前配置设为 {curWin:N0}）";
        }
        else
        {
            ctxS = -0.6; ctxRel = $"原生上下文 {tCtx:N0} 低于当前运行窗口 {curWin:N0}，超长文本能力弱于当前配置";
        }

        var added = tInput.Where(x => !b.Input.Any(y => y.Equals(x, StringComparison.OrdinalIgnoreCase))).ToList();
        var missing = b.Input.Where(x => !tInput.Any(y => y.Equals(x, StringComparison.OrdinalIgnoreCase))).ToList();
        modS = Math.Clamp(added.Count * 0.5, 0, 1) - Math.Clamp(missing.Count * 0.5, 0, 1);
        string modRel = (added.Count == 0 && missing.Count == 0)
            ? $"输入模态相同（{ModelCatalog.Modality(tInput)}）"
            : $"输入为 {ModelCatalog.Modality(tInput)}" + (added.Count > 0 ? $"，比当前多出 {ModelCatalog.Modality(added)}" : "") + (missing.Count > 0 ? $"，但比当前少了 {ModelCatalog.Modality(missing)}（这是明确短板）" : "");
        res.Rows.Add(("上下文与输入模态", $"{ctxRel}；{modRel}。", !missing.Any() && ctxS >= 0 ? FgGood : missing.Any() || ctxS < 0 ? FgWarn : FgText));

        // 综合结论：能力/质量与速度同向时给明确强弱，反向时明确写互有胜负
        double overall = capQ * 1.35 + speedS + ctxS * 0.6 + modS * 0.7;
        string reasonShort = $"{qShort}{(speedS > 0.3 ? "、速度更快" : speedS < -0.3 ? "、速度更慢" : "")}";
        if (isThisCurrent) { }
        else if (!canRun)
        {
            res.Level = CompareLevel.Unrunnable;
            res.Badge = "当前机器跑不动 · 不如当前";
            SetColors(res, FgBad);
            res.Headline = $"不建议替换当前模型：以现有代表包体积在你的机器上跑不起来，而当前模型可以正常服务。";
        }
        else if ((capQ >= 0.7 && speedS <= -0.5) || (capQ <= -0.7 && speedS >= 0.5) || (modS > 0.2 && overall < 0.5) || (modS < -0.2 && overall > -0.5))
        {
            res.Level = CompareLevel.Mixed;
            res.Badge = "互有胜负";
            SetColors(res, FgInfo);
            res.Headline = BuildMixedHeadline(capQ, speedS, qShort);
        }
        else if (overall >= 2.0)
        {
            res.Level = CompareLevel.Stronger;
            res.Badge = "比当前强";
            SetColors(res, FgGood);
            res.Headline = $"综合判断：比当前模型更强（{reasonShort}）。适合在保留现有体验的同时升级能力或本机表现。";
        }
        else if (overall >= 1.0)
        {
            res.Level = CompareLevel.SlightlyStronger;
            res.Badge = "略强于当前";
            SetColors(res, FgGood);
            res.Headline = $"综合判断：略强于当前模型（{reasonShort}），优势不算悬殊，是否更换取决于下面提到的微调风格是否符合你的用途。";
        }
        else if (overall <= -2.0)
        {
            res.Level = CompareLevel.Weaker;
            res.Badge = "比当前弱";
            SetColors(res, FgBad);
            res.Headline = $"综合判断：比当前模型偏弱（{reasonShort}）。除非你需要它特定的微调风格或更低资源占用，否则不建议换它替代当前模型。";
        }
        else if (overall <= -1.0)
        {
            res.Level = CompareLevel.SlightlyWeaker;
            res.Badge = "略弱于当前";
            SetColors(res, FgWarn);
            res.Headline = $"综合判断：略弱于当前模型（{reasonShort}）。主要差距见上方「量化与精度」和「本机速度与可用性」。";
        }
        else
        {
            res.Level = CompareLevel.AboutSame;
            res.Badge = "与当前大致相当";
            SetColors(res, FgInfo);
            res.Headline = sameBase
                ? $"综合判断：与当前模型大致同档（同一基座、能力底子接近），主要差别是微调定位和所选量化档，而不是谁绝对碾压谁。"
                : $"综合判断：整体表现与当前大致相当（{reasonShort}），没有形成明显优势或短板。";
        }

        if (isThisCurrent)
        {
            res.Level = CompareLevel.Current; res.Badge = "当前正在使用"; SetColors(res, FgInfo);
            res.Headline = "这就是当前模型对应的模型目录页。";
        }
        res.Footnote = BaselineFootnote(b) + " 判断口径：能力看基座与参数/激活规模、量化位宽、上下文与输入模态、微调定位（不伪造统一 benchmark 分）；速度用与本页适配评估一致的带宽模型估算，受上下文长度、KV 精度和推测解码命中率影响。";
        return res;
    }

    public static string ComparePackLine(CurrentModelBaseline b, CatalogModel m, ModelIntro? intro, PackEntry e, PackAdvice a)
    {
        if (e.File.Equals(b.File, StringComparison.OrdinalIgnoreCase))
            return "对当前模型：这就是当前运行的权重文件本身，量化质量、资源占用和速度即为当前基准，不存在强弱差异。";
        var qi = Advisor.ParseQuant(e.File, e.Note);
        CompareQuantBits(qi.Bits, b.Bits, out _, out string qShort, out int qPen);
        if (!a.CanRun)
            return $"对当前模型：本档在当前机器跑不起来（权重 {a.WeightGiB:F1} GiB 超出可用资源），当前模型可正常运行，实用性明显弱于当前。";

        double cm = (b.TokLow + b.TokHigh) / 2, tm = (a.TokLow + a.TokHigh) / 2;
        double r = cm > 0.1 ? tm / cm : 1;
        string speedTxt = r >= 1.15 ? $"预计速度比当前快约 {(r - 1) * 100:0}%" : r <= 0.87 ? $"预计速度比当前慢约 {(1 - r) * 100:0}%" : "预计速度与当前接近";

        bool sameFamily = b.BaseId.Length > 0 && (m.Id.Equals(b.BaseId, StringComparison.OrdinalIgnoreCase) || (m.Repo ?? "").Contains(b.BaseId, StringComparison.OrdinalIgnoreCase));
        string s = $"对当前模型：{qShort}，{speedTxt}（本档 {CurrentModelBaseline.Fmt(a.TokLow)}–{CurrentModelBaseline.Fmt(a.TokHigh)} tok/s vs 当前 {b.SpeedText}）。";
        if (qPen <= 0.3 && r >= 1.12) return s + " 此档在保持接近当前精度的同时本机更快，适合优先试。";
        if (qPen >= 0.8 && r >= 1.15) return s + " 属于「用一点量化质量换速度」，日常对话可尝试，复杂推理不如当前稳。";
        if (qPen <= 0.3 && r < 0.88) return s + " 精度接近当前但比当前慢，不建议为了同档质量降级速度。";
        if (qPen >= 0.8 && r < 0.88) return s + " 又慢又有更明显量化损失，明显不如当前档位划算。";
        return s + (sameFamily ? " 与当前同基座，主要差别就是量化位宽与微调版本。" : " 另需注意模型基座和微调定位差异，见上方「对比当前运行模型」。");
    }

    private static string BuildMixedHeadline(double capQ, double speedS, string qShort)
    {
        if (capQ >= 0.7 && speedS <= -0.5)
            return $"互有胜负：模型规模/能力上限强于当前，但{qShort}且本机预计速度更慢——追求能力上限可选它，追求响应速度留在当前。";
        if (capQ <= -0.7 && speedS >= 0.5)
            return $"互有胜负：本机预计速度比当前快，但模型规模或量化精度比当前低——更偏向「快而轻」，纯论质量上限弱于当前。";
        if (capQ <= -0.3)
            return $"互有胜负：速度或部分功能有优势，但{qShort}、综合能力未必超过当前；看你更在意速度还是回答质量。";
        return $"互有胜负：部分能力/上下文/模态超过当前，但存在速度或其它规格上的让步，属于取向差异而非单方面碾压。";
    }

    private static void SetColors(ModelCompareResult r, string fg)
    {
        r.BadgeFg = fg;
        r.BadgeBg = fg == FgGood ? "#12261A" : fg == FgBad ? "#2A1414" : fg == FgWarn ? "#2A2110" : "#13202E";
    }

    private static double CompareQuantBits(double tBits, double bBits, out string text, out string shortLabel, out int penalty)
    {
        penalty = 0;
        double d = tBits - bBits;
        if (d >= -0.6)
        {
            shortLabel = "量化质量接近当前";
            text = tBits >= 6.5 ? "量化质量接近当前的高精度档" : "量化质量接近当前档";
            return 0;
        }
        if (tBits >= 4.2)
        {
            penalty = 1; // 仍属甜点档，损失小
            shortLabel = "量化精度略低于当前";
            text = "量化精度略低于当前的 8 bit 级高精度档，属于 4 bit 甜点区间，日常对话差距通常较小，极限细节和长链路推理可能略逊";
            return -0.3;
        }
        if (tBits >= 3.2)
        {
            penalty = 2;
            shortLabel = "量化精度低于当前";
            text = "属于 3 bit 级中低比特量化，量化损失比当前明显，复杂推理、代码细节和长上下文准确性更容易受影响";
            return -0.8;
        }
        penalty = 3;
        shortLabel = "量化精度明显低于当前";
        text = "属于超低比特量化，体积更小但量化损失较大，复杂任务稳定性大概率不如当前高精度版本";
        return -1.5;
    }

    private static List<string> FeatureTags(string text)
    {
        string u = text.ToUpperInvariant();
        var list = new List<string>();
        void Add(bool cond, string s) { if (cond && !list.Contains(s)) list.Add(s); }
        Add(u.Contains("SWIFT"), "swift");
        Add(u.Contains("LIBERSHIFT"), "libershift");
        Add(u.Contains("UNBOUND"), "unbound");
        Add(u.Contains("HERETIC"), "heretic");
        Add(u.Contains("ABLITERATED"), "abliterated");
        Add(u.Contains("UNCENSORED"), "uncensored");
        Add(u.Contains("CODER") || u.Contains("CODE"), "coder");
        Add(u.Contains("THINK") || u.Contains("REASON"), "think");
        Add(u.Contains("RP") || u.Contains("ROLEPLAY"), "rp");
        return list;
    }

    private static List<string> CompareFineTune(List<string> b, List<string> t)
    {
        var notes = new List<string>();
        bool bs = b.Contains("swift"), ts = t.Contains("swift");
        if (ts && !bs) notes.Add("它属于 Swift 省思考 token 微调：响应更直接、推理开销更低，但超难推理题可能不如长思考版本充分。");
        else if (!ts && bs) notes.Add("它不带当前 Swift 的省思考 token 定位：思考链可能更长，复杂题思考更充分，但首字与总耗时会增加。");

        bool curUn = b.Any(x => x is "unbound" or "heretic" or "abliterated" or "uncensored" or "libershift");
        bool tgtUn = t.Any(x => x is "unbound" or "heretic" or "abliterated" or "uncensored" or "libershift");
        if (tgtUn && !curUn) notes.Add("带无审查 / 去审查微调，拒答限制更少，但这只改变回答边界，不代表基础智力变强。");
        else if (curUn && !tgtUn) notes.Add("它更偏常规对齐版本，敏感/边界问题可能更容易拒答，而当前版本限制更少。");
        if (t.Contains("coder")) notes.Add("文件名/标签偏代码向微调，代码场景更对口，通用写作未必全面优于当前。");
        if (t.Contains("rp") && !b.Contains("rp")) notes.Add("偏角色扮演/文风向微调，聊天创作风格可能更合适，但不等于推理能力增强。");
        return notes;
    }

    private static string BaselineFootnote(CurrentModelBaseline b) =>
        $"对比基准：当前运行模型「{b.Alias}」（文件 {b.File}，量化 {b.QuantName}，权重约 {b.WeightGiB:F1} GiB，当前配置上下文 {b.ConfiguredContext:N0} tokens，输入 {b.InputText}，当前配置估算速度 {b.SpeedText}）。";

    private static string ResolveFamilyId(CatalogModel m, IReadOnlyList<CatalogModel> catalog)
    {
        if (!m.Id.StartsWith("local:", StringComparison.Ordinal) && !m.Id.StartsWith("hf:", StringComparison.Ordinal)) return m.Id;
        return MatchBase(catalog, m.Repo + " " + m.Name)?.Id ?? m.Id;
    }

    private static CatalogModel? MatchBase(IReadOnlyList<CatalogModel> all, string text)
    {
        string norm = Regex.Replace(text, "[-_. ]", "").ToLowerInvariant();
        CatalogModel? best = null; int bestLen = 0;
        foreach (var m in all)
        {
            if (m.Id.StartsWith("local:", StringComparison.Ordinal) || m.Id.StartsWith("hf:", StringComparison.Ordinal)) continue;
            string idn = Regex.Replace(m.Id, "[-_. ]", "").ToLowerInvariant();
            if (idn.Length >= 4 && norm.Contains(idn, StringComparison.Ordinal) && idn.Length > bestLen) { best = m; bestLen = idn.Length; }
        }
        return best;
    }

    private static double ParseParam(string text, bool active)
    {
        var m = active
            ? Regex.Match(text.ToLowerInvariant(), @"a(\d+(?:\.\d+)?)b")
            : Regex.Match(text.ToLowerInvariant(), @"\b(\d+(?:\.\d+)?)b(?:-a\d+(?:\.\d+)?b)?");
        return m.Success && double.TryParse(m.Groups[1].Value, out var v) ? v : 0;
    }

    private static double Clamp(double v, double a, double b) => Math.Max(a, Math.Min(b, v));
}
