using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace BasaltDesktop.Services;

/// <summary>本机硬件画像：显存 / 内存 / 磁盘 / 带宽估算，用于给出“能不能跑、跑多快”的量化建议。</summary>
public sealed class MachineProfile
{
    public string GpuName { get; set; } = "";
    public double VramGb { get; set; }            // 显存总量（GiB）
    public double RamGb { get; set; }             // 物理内存总量（GiB）
    public double DiskFreeGb { get; set; }        // 模型目录所在盘剩余（GiB）
    public double GpuBw { get; set; } = 250;      // 显存理论带宽估算（GB/s）
    public double RamBw { get; set; } = 55;       // 双通道 DDR5 有效内存带宽估算（GB/s）

    /// <summary>可放权重的显存：扣掉桌面占用、KV 与运行时缓冲约 1.1 GiB。</summary>
    public double VramUsable => Math.Max(0.5, VramGb > 0 ? VramGb - 1.1 : 0);

    /// <summary>可用内存：给系统与其它程序预留 12 GiB。</summary>
    public double RamUsable => RamGb > 0 ? Math.Max(1.0, RamGb - 12.0) : 0;

    public string GpuShort
    {
        get
        {
            var n = GpuName.Replace("NVIDIA ", "", StringComparison.OrdinalIgnoreCase).Replace("GeForce ", "", StringComparison.OrdinalIgnoreCase).Trim();
            return n.Length > 0 ? n : "未知显卡";
        }
    }
}

public sealed class QuantInfo
{
    public string Name = "";
    public double Bits;
    public string Tier = "";
    public string Detail = "";
    public string QualityLine => string.IsNullOrEmpty(Detail) ? $"{Name}（{Tier}）" : $"{Name} · {Tier} —— {Detail}";
}

public enum FitKind { Pending, Good, Slow, TooBig, NoDisk, Best }

public sealed class PackAdvice
{
    public FitKind Kind = FitKind.Pending;
    public string Badge = "";
    public string BadgeFg = "#AEB9C9";
    public string BadgeBg = "#1B222D";
    public string Headline = "";
    public string Resource = "";
    public string Speed = "";
    public string Quality = "";
    public string Tip = "";
    public double Score = double.NegativeInfinity;
    public double TokLow, TokHigh;
    public double WeightGiB;
    public bool CanRun => Kind is FitKind.Good or FitKind.Slow or FitKind.Best;
}

public sealed class ModelAdvice
{
    public string MachineLine = "";
    public string Badge = "";
    public string BadgeFg = "#AEB9C9";
    public string BadgeBg = "#1B222D";
    public string Headline = "";
    public string Detail = "";
    public string? BestFile;
}

/// <summary>
/// 模型/量化档建议引擎。思路：
/// 1) 先判断“放不放得下”：权重 ≤ 可用显存 → 全量驻留显存；否则放不进显存的部分走内存（MoE 专家可驻留内存，稠密模型是部分卸载）。
/// 2) 再估计解码速度：显存内按显存带宽、显存外按内存带宽；MoE 只看每 token 激活的权重，稠密模型每 token 要读全部权重。
///    系数用本机实测锚点标定：Qwen4-35B-A3B-Unbound NVFP4（32 GiB，3B/35B 激活，专家驻留内存）≈ 75–94 tok/s。
/// 3) 质量按量化位宽评估，4 bit 以上按边际收益递减折算（4 bit 是公认甜点）。
/// 4) 综合分 = 质量分 + 速度分，用于挑出“本机首选”。
/// 所有数值均为估算区间，仅用于选档参考。
/// </summary>
public static class Advisor
{
    private static readonly object Gate = new();
    private static (string Name, double VramGb, double Bw)? _gpuCache;

    // ------------------------------------------------------------------ 硬件检测

    public static async Task<MachineProfile> DetectMachineAsync()
    {
        var mp = new MachineProfile();
        if (_gpuCache == null)
        {
            try
            {
                var g = await GpuMonitor.QueryGpuAsync().ConfigureAwait(false);
                if (g is { Valid: true })
                {
                    double vram = g.MemTotalMiB / 1024.0;
                    if (vram > 0) _gpuCache = (g.Name, vram, EstimateGpuBw(g.Name));
                }
            }
            catch { /* ignore */ }
        }
        if (_gpuCache is { } gc) { mp.GpuName = gc.Name; mp.VramGb = gc.VramGb; mp.GpuBw = gc.Bw; }
        try { mp.RamGb = GpuMonitor.QueryRam().TotalMiB / 1024.0; } catch { }
        mp.DiskFreeGb = GetDiskFreeGb();
        return mp;
    }

    public static double GetDiskFreeGb()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ModelsDir);
            var root = Path.GetPathRoot(Path.GetFullPath(AppPaths.ModelsDir)) ?? "D:\\";
            return new DriveInfo(root).AvailableFreeSpace / 1073741824.0;
        }
        catch { return 0; }
    }

    public static string ModelsDriveLetter()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(AppPaths.ModelsDir)) ?? "D:\\";
            return root.TrimEnd('\\').TrimEnd(':');   // "D:"
        }
        catch { return "D"; }
    }

    /// <summary>按显卡型号粗估显存带宽（GB/s，理论值）。仅用于速度量级估计。</summary>
    public static double EstimateGpuBw(string name)
    {
        var n = name.ToUpperInvariant();
        bool laptop = n.Contains("LAPTOP") || n.Contains("NOTEBOOK") || n.Contains("MOBILE");
        var m = Regex.Match(n, @"RTX\s*(\d{4})(\s*TI)?");
        if (!m.Success) return 250;
        string num = m.Groups[1].Value;
        bool ti = m.Groups[2].Success;
        double bw = num switch
        {
            "5090" => laptop ? 1400 : 1792,
            "5080" => laptop ? 960 : 960,
            "5070" => ti ? 896 : 672,
            "5060" => ti ? 448 : 448,
            "5050" => 320,
            "4090" => laptop ? 576 : 1008,
            "4080" => laptop ? 432 : 717,
            "4070" => laptop ? 392 : (ti ? 504 : 504),
            "4060" => laptop ? 256 : 272,
            "4050" => 192,
            "3090" => 936,
            "3080" => laptop ? 448 : 760,
            "3070" => 448,
            "3060" => laptop ? 336 : 360,
            "3050" => 224,
            "2080" => 448,
            "2070" => 448,
            "2060" => 336,
            "1660" => 192,
            _ => 250,
        };
        return bw;
    }

    // ------------------------------------------------------------------ 量化解析

    private static readonly Regex ReStq = new(@"STQ-(\d+(?:\.\d+)?)bpw(?:-(\d+)GB)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReExl3 = new(@"EXL3-(\d+(?:\.\d+)?)BPW", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ReFitq = new(@"FITQ2?-(\d+(?:\.\d+)?)BPW", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static QuantInfo ParseQuant(string file, string? note = null)
    {
        string u = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
        var qi = new QuantInfo();

        var sm = ReStq.Match(u);
        if (sm.Success)
        {
            double bpw = double.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture);
            qi.Bits = bpw + 0.3; // 加上嵌入 / 注意力等固定开销后的等效位宽
            qi.Name = $"STQ {bpw:0.###} bpw" + (sm.Groups[2].Success ? $"（{sm.Groups[2].Value}GB 显存档）" : "");
            qi.Detail = sm.Groups[2].Success
                ? $"社区 STQ 分级量化，按 {sm.Groups[2].Value} GB 显存调过档：同体积下质量 / 速度平衡较好"
                : "社区 STQ 分级量化";
            return Finish(qi);
        }

        var em = ReExl3.Match(u);
        if (em.Success)
        {
            double bpw = double.Parse(em.Groups[1].Value, CultureInfo.InvariantCulture);
            qi.Bits = Math.Max(2.0, bpw);
            qi.Name = $"EXL3 {bpw:0.##} bpw";
            qi.Detail = "EXL3 混合精度量化（社区单文件封装，需 Basalt 版本支持 EXL3 权重）";
            return Finish(qi);
        }

        var fm = ReFitq.Match(u);
        if (fm.Success)
        {
            double bpw = double.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);
            qi.Bits = Math.Max(2.0, bpw);
            qi.Name = $"FITQ2 {bpw:0.##} bpw";
            qi.Detail = "FITQ 二阶段（Heretic 等模型常用）低比特混合精度量化：位宽按文件名标注，同 bpw 下质量通常好于朴素 IQ 量化";
            return Finish(qi);
        }

        // 顺序很重要：更具体的先匹配（例如 NVFP4-PLE-BF16 要先于 NVFP4，NVFP4-Q8PLE 要先于 NVFP4）
        (string Key, double Bits, string Name, string Detail)[] rules =
        {
            ("ABLITERATED-01", 4.3, "Abliterated · 原生 MXFP4 分卷 1/2", "去审查版的原生 MXFP4 分卷：与 -02 两卷必须放在同一目录并加载 -01"),
            ("ABLITERATED-02", 4.3, "Abliterated · 原生 MXFP4 分卷 2/2", "去审查版的原生 MXFP4 分卷：与 -01 配套使用"),
            ("UNBOUND-GSQ-RCO-IQ1", 1.85, "Unbound · GSQ-RCO IQ1 分卷（1/2）", "Unbound 极限 IQ1 档 + GSQ-RCO：必须把 -01 / -02 两分卷放在同一目录使用"),
            ("UNBOUND-IQ1", 1.85, "Unbound · IQ1 分卷（1/2）", "Unbound 极限 IQ1 档：必须把 -01 / -02 两分卷放在同一目录使用"),
            ("HYBRID-25L-Q4_K-16L-Q3_K", 3.8, "混合精度：25 层 Q4_K + 16 层 Q3_K", "按层数混搭 K-quant 的社区混合精度：约 3.8 bit 等效"),
            ("HYBRID-25L-Q5_K-16L-Q4_K", 4.6, "混合精度：25 层 Q5_K + 16 层 Q4_K", "按层数混搭 K-quant 的社区混合精度：约 4.6 bit 等效"),
            ("HYBRID-Q6_K-NVFP4", 6.2, "混合精度：Q6_K + NVFP4", "部分层 Q6_K、部分层 NVFP4 的社区混合精度：约 6 bit 等效"),
            ("QUANTWISE", 4.2, "QuantWise 社区量化", "QuantWise 社区混合精度量化（文件名未标注位宽，按 4 bit 级估算）"),
            ("GYRO-S", 2.0, "Gyro-S（小档）", "社区 Gyro 压缩量化小档（约 58 GiB，按 2 bit 级估算）"),
            ("GYRO-M", 4.0, "Gyro-M（中档）", "社区 Gyro 压缩量化中档（约 89 GiB，按 4 bit 级估算）"),
            ("SPITTAKE-58GB", 4.3, "SpitTake 58Gb 档", "SpitTake 衍生版 58Gb 档（文件名未标注量化，按 4 bit 级估算）"),
            ("GSQ-RCO-CODER", 3.0, "GSQ-RCO-Coder（≈3.0 bit，按体积估算）", "GSQ-RCO-Coder 混合精度量化：单文件约 57 GiB，与 IQ3_XXS 档体积相当，按 3.0 bit 估算"),
            ("-FP8", 8.2, "FP8（8 bit）", "8 bit 浮点：接近无损，体积大"),
            ("Q5KM", 5.0, "Q5_K_M（≈5.0 bit）", "K-quant 5 bit 中等块：保真较高，体积比 4 bit 大约 1/4（文件名简写 q5km）"),
            ("Q4KM", 4.7, "Q4_K_M（≈4.7 bit）", "K-quant 4 bit 中等块：体积与质量平衡好（文件名简写 q4km）"),
            ("Q3KM", 3.8, "Q3_K_M（≈3.8 bit）", "K-quant 3 bit：介于 IQ3 与 Q4 之间（文件名简写 q3km）"),
            ("Q2KM", 2.9, "Q2_K_M（≈2.9 bit）", "K-quant 2 bit：体积小、质量损失明显（文件名简写 q2km）"),
            ("UBTREE", 4.5, "UBTree（社区树状压缩量化）", "社区 UBTree 压缩量化：文件名未标注位宽，按 4 bit 级估算"),
            ("QUATT", 4.5, "QUATt（社区量化）", "社区 QUATt 量化封装：文件名未标注位宽，按 4 bit 级估算"),
            ("VISION-DSPARK", 4.2, "Vision · 4 bit 档", "带视觉能力的社区 4 bit 档（文件名未标注量化，按 4 bit 级估算）"),
            ("UNBOUND-V3.1-DFLASH2", 4.4, "Unbound v3.1 · NVFP4 + MXFP8（按体积估算）", "体积（18.25 GiB）与 Inkling NVFP4-MX8 版一致，按 4.4 bit 估算"),
            ("SWIFT-INKLING-2-MINI-UNCENSORED", 4.4, "Swift · NVFP4 + MXFP8（按体积估算）", "体积（18.25 GiB）与 Inkling NVFP4-MX8 版一致，按 4.4 bit 估算"),
            ("HERETIC-UNCENSORED-TURBO", 4.4, "Heretic Uncensored · NVFP4 + MXFP8（按体积估算）", "体积与 Inkling NVFP4-MX8 版接近，按 4.4 bit 估算"),
            ("GEMMA4-26B-A4B-UNCENSORED", 4.4, "NVFP4 + FP8（按体积估算）", "体积（17.16 GiB）与 Gemma-4-26B-A4B 官方 NVFP4-F8 版一致，按 4.4 bit 估算"),
            ("GEMMA4-31B-UNCENSORED", 4.4, "NVFP4 + FP8（按体积估算）", "体积（24.33 GiB）与 Gemma-4-31B 官方 NVFP4-F8 版一致，按 4.4 bit 估算"),
            ("GEMMA-4-31B-IT-UNCENSORED-HERETIC-V2", 4.4, "NVFP4 + FP8（按体积估算）", "体积与 Gemma-4-31B 官方 NVFP4-F8 版一致，按 4.4 bit 估算"),
            ("RPBIZKIT-26B-A4B", 4.4, "NVFP4 + FP8（按体积估算）", "体积与 Gemma-4-26B-A4B 官方 NVFP4-F8 版一致，按 4.4 bit 估算"),
            ("MUSE-GLIMMER-1.5-30B-UNCENSORED-HAUHAUCS", 4.3, "社区混合量化（按体积估算）", "Uncensored 30B 档：文件名未标注量化，按 4 bit 级估算"),
            ("Q4_K-Q5_1", 4.8, "Q4_K + Q5_1 混合", "Q4_K 与 Q5_1 混搭的社区量化：约 4.8 bit 等效"),
            ("Q2_K_XL", 2.9, "UD-Q2_K_XL（≈2.9 bit）", "2 bit 档里质量较好的大块量化：明显有损，适合内存极紧"),
            ("Q2_K", 3.0, "Q2_K（≈3.0 bit）", "Q2_K 低比特量化：体积小、质量损失明显"),
            ("Q3_K", 3.8, "Q3_K（≈3.8 bit）", "K-quant 3 bit：介于 IQ3 与 Q4 之间"),
            ("Q4_K_S", 4.5, "Q4_K_S（≈4.5 bit）", "K-quant 4 bit 小块：比 Q4_K_M 略小、略损"),
            ("Q5_1", 5.1, "Q5_1（≈5.1 bit）", "老式 5 bit 量化：保真中等"),
            ("IQ3XXS", 3.0, "IQ3_XXS（≈3.0 bit）", "3 bit 档：日常对话可用，难题与 4 bit 有差距"),
            ("IQ2XXS", 2.1, "IQ2_XXS（≈2.1 bit）", "2 bit 档：体积小，质量明显低于 4 bit"),
            ("IQ1M", 1.8, "IQ1_M（≈1.8 bit）", "极限压缩档：质量损失最明显"),
            ("NVFP4-PLE-BF16", 4.6, "NVFP4 + BF16 PLE", "专家 NVFP4、PLE（n-gram 嵌入表）保留完整 BF16：嵌入精度最高，体积也最大"),
            ("NVFP4-MXFP8L6", 4.6, "NVFP4 + MXFP8L6 + Q8D", "GPTQ 校准的 NVFP4 专家 + 6 层 MXFP8 + Q8 密集层：4 bit 档里质量偏高"),
            ("NVFP4-MXFP8L4", 4.4, "NVFP4 + MXFP8L4", "GPTQ 校准的 NVFP4 专家 + 4 层 MXFP8 提升：同体积下比纯 NVFP4 略好"),
            ("NVFP4-MXFP8", 4.4, "NVFP4 + MXFP8 + Q8", "NVFP4 专家 + Swift 注意力权重 + MXFP8 / Q8 混合：4 bit 档里质量较好的选择"),
            ("NVFP4-MX8", 4.4, "NVFP4 + MXFP8", "专家 NVFP4、注意力等层 8 bit 微缩放的混合精度：4 bit 档里质量较好的选择"),
            ("NVFP4-Q8PLE", 4.5, "NVFP4 + Q8_0 PLE", "专家 NVFP4、PLE 嵌入表 Q8_0：嵌入更准，体积比纯 NVFP4 大约 8–10 GiB"),
            ("NVFP4-Q8_PLE", 4.5, "NVFP4 + Q8_0 PLE", "专家 NVFP4、PLE 嵌入表 Q8_0：嵌入更准，体积比纯 NVFP4 大约 8–10 GiB"),
            ("NVFP4-PLE-Q8", 4.5, "NVFP4 + Q8_0 PLE", "专家 NVFP4、PLE 嵌入表 Q8_0：嵌入更准，体积比纯 NVFP4 大约 8–10 GiB"),
            ("NVFP4-SSR", 4.6, "NVFP4-SSR（社区混合精度）", "社区打包的 NVFP4-SSR 档：比纯 NVFP4 更保真，体积约 43.6 GiB"),
            ("NVFP4-DQ8", 4.7, "NVFP4-DQ8", "专家 NVFP4、注意力与投影 DQ8（更高精度）：比纯 NVFP4 保真更好，体积略大"),
            ("NVFP4-DQ6_K", 4.5, "NVFP4-DQ6_K", "专家 NVFP4、密集层 DQ6_K：质量介于纯 NVFP4 与 8 bit 之间"),
            ("NVFP4-F8", 4.4, "NVFP4 + FP8", "专家 NVFP4、注意力 / MLP FP8 的官方混合精度单文件：4 bit 档里质量较好的选择"),
            ("NVFP4-IQ4_NL", 4.3, "NVFP4 + IQ4_NL PLE", "专家 NVFP4、PLE 嵌入表 IQ4_NL：比 Q8 PLE 更省内存"),
            ("NVFP4-Q8", 4.5, "NVFP4 + Q8 高精度层", "NVFP4 专家 + Q8 高精度层（ThinkingCap 衍生版），体积约 43 GiB"),
            ("MXFP8-IQ4PLE", 4.8, "混合 MXFP8 + NVFP4 + IQ4 PLE", "最敏感专家层保留 MXFP8、中间层 NVFP4（实验性混合精度）：介于 4 bit 与 8 bit 之间"),
            ("HYBRID10", 4.6, "Nybrid 混合精度（Hybrid10）", "社区混合精度方案：介于 NVFP4（32 GiB）与 MXFP8（46 GiB）之间，按 4.6 bit 级估算"),
            ("QB2-MXFP6", 3.6, "QB2 + MXFP6", "社区 QB2 量化配合 MXFP6：方案较新，按 3.6 bit 级估算"),
            ("QB2-AMPERE", 4.3, "QB2（Ampere 专用）", "面向 RTX 30 系（Ampere）优化的 QB2 包，按 4 bit 级估算"),
            ("QB2", 4.3, "QB2（社区量化）", "社区 QB2 量化包，按 4 bit 级估算"),
            ("MXFP6", 6.3, "MXFP6（6 bit）", "6 bit 微缩放浮点：精度介于 4 bit 与 8 bit 之间"),
            ("NVFP4", 4.2, "NVFP4（4 bit 浮点）", "4 bit 微缩放浮点量化：质量接近原版，Ada / Blackwell 硬件原生加速"),
            ("MXFP8", 8.2, "MXFP8（8 bit）", "8 bit 微缩放浮点：接近无损，体积与带宽占用最大"),
            ("-F8", 8.2, "FP8（8 bit）", "8 bit 浮点：接近无损，体积大（12B 约 13.4 GiB）"),
            ("MXFP4", 4.3, "MXFP4（原生 4 bit）", "发布方原生 4 bit 浮点，未二次量化：最接近原版设计的 4 bit 档"),
            ("EXL3", 4.5, "EXL3（社区混合量化）", "EXL3 量化封装，位宽未在文件名标注，按 4.5 bit 级估算"),
            ("IQ1_S", 1.6, "UD-IQ1_S（≈1.6 bit）", "Unsloth 动态量化极限档：体积最小，但质量损失最明显"),
            ("IQ1_M", 1.8, "UD-IQ1_M（≈1.8 bit）", "极限压缩里稍好的档：仍然明显有损"),
            ("IQ2_XXS", 2.1, "UD-IQ2_XXS（≈2.1 bit）", "2 bit 档：体积小，质量明显低于 4 bit"),
            ("IQ2_XS", 2.3, "UD-IQ2_XS（≈2.3 bit）", "2 bit 档里稍好的一个：内存紧张时选它"),
            ("IQ2_S", 2.5, "UD-IQ2_S（≈2.5 bit）", "2.5 bit 档：低比特折中"),
            ("IQ3_XXS", 3.0, "UD-IQ3_XXS（≈3.0 bit）", "3 bit 档：日常对话可用，难题与 4 bit 有差距"),
            ("IQ3_XS", 3.2, "UD-IQ3_XS（≈3.2 bit）", "3 bit 档：日常对话可用，难题与 4 bit 有差距"),
            ("IQ3_S", 3.3, "IQ3_S（≈3.3 bit）", "3 bit 档：体积比 4 bit 小约 20%，质量有损但可接受"),
            ("IQ3-S", 3.3, "IQ3_S（≈3.3 bit）", "3 bit 档：体积比 4 bit 小约 20%，质量有损但可接受"),
            ("IQ4_XS", 4.0, "UD-IQ4_XS（≈4.0 bit）", "4 bit 档：质量与体积平衡好"),
            ("Q4_K_M", 4.7, "Q4_K_M（≈4.8 bit）", "K-quant 4 bit 中等块：体积与质量平衡好"),
            ("Q4_K_XL", 4.5, "UD-Q4_K_XL（≈4.5 bit）", "K-quant 4 bit 大块：质量稳定、接近原版"),
            ("Q5_K_M", 5.3, "Q5_K_M（≈5.3 bit）", "K-quant 5 bit 中等块：保真较高，体积比 4 bit 大约 1/4"),
            ("Q5_K_XL", 5.5, "UD-Q5_K_XL（≈5.5 bit）", "5 bit 档：保真高，体积比 4 bit 大约 25%"),
            ("Q6_K_XL", 6.5, "UD-Q6_K_XL（≈6.5 bit）", "6.5 bit 档：接近无损"),
            ("Q6_K", 6.5, "Q6_K（≈6.5 bit）", "K-quant 6 bit：接近无损"),
            ("Q8_0", 8.3, "Q8_0（8 bit）", "8 bit：几乎无损，体积最大"),
        };
        foreach (var r in rules)
        {
            if (u.Contains(r.Key, StringComparison.Ordinal))
            {
                qi.Bits = r.Bits; qi.Name = r.Name; qi.Detail = r.Detail;
                return Finish(qi);
            }
        }
        var morax = Regex.Match(u, @"MORAX-(\d+(?:\.\d+)?)");
        if (morax.Success)
        {
            double bpw = double.Parse(morax.Groups[1].Value, CultureInfo.InvariantCulture);
            qi.Bits = Math.Max(2.2, bpw * 1.55); // 专家位宽 + 非专家层与嵌入开销的近似等效位宽
            qi.Name = $"MORAX {bpw:0.##} bpw";
            qi.Detail = $"MORAX 专家权重压缩 {bpw:0.##} bpw（专家平均位宽；整模型还需计入注意力和嵌入层，且须引擎支持 MORAX 解码）";
            return Finish(qi);
        }

        if (u.Contains("STQ"))
        {
            qi.Bits = 3.0;
            qi.Name = "STQ 社区量化";
            qi.Detail = "STQ 分级量化（文件名未标注具体 bpw，按 3.0 bit 估算）";
            return Finish(qi);
        }
        if (!string.IsNullOrEmpty(note))
        {
            var nu = note!.ToUpperInvariant();
            if (nu.Contains("MXFP4")) { qi.Bits = 4.3; qi.Name = "MXFP4（原生 4 bit）"; qi.Detail = "原生 4 bit 浮点，未二次量化"; return Finish(qi); }
            if (nu.Contains("NVFP4")) { qi.Bits = 4.2; qi.Name = "NVFP4（4 bit 浮点）"; qi.Detail = "4 bit 微缩放浮点量化"; return Finish(qi); }
        }
        qi.Bits = 4.5; qi.Name = "量化格式未标注"; qi.Detail = "文件名未包含量化标识，按 4 bit 级估算";
        return Finish(qi);
    }

    private static QuantInfo Finish(QuantInfo qi)
    {
        qi.Tier = qi.Bits switch
        {
            < 2.2 => "极限压缩",
            < 2.8 => "低比特",
            < 3.8 => "中低比特",
            < 4.8 => "4 bit 甜点档",
            < 6.2 => "5 bit 高保真",
            < 7.4 => "6.5 bit 接近无损",
            _ => "8 bit 近乎无损",
        };
        return qi;
    }

    // ------------------------------------------------------------------ 单档评估

    public static PackAdvice AssessPack(CatalogModel m, ModelIntro? intro, PackEntry p, long? sizeBytes, MachineProfile mc, bool installed)
    {
        var a = new PackAdvice();
        var qi = ParseQuant(p.File, p.Note);
        a.Quality = qi.QualityLine;

        bool moe = m.Type.Equals("moe", StringComparison.OrdinalIgnoreCase) || m.Type.Equals("hybrid", StringComparison.OrdinalIgnoreCase);
        double vU = mc.VramUsable, rU = mc.RamUsable, usable = vU + rU;

        var tips = new List<string>();
        string note = p.Note ?? "";
        if (note.Contains("纯文本")) tips.Add("此包为纯文本版本，不含图像 / 视频输入");
        else if (note.Contains("视觉") || note.Contains("Vision", StringComparison.OrdinalIgnoreCase)) tips.Add("包含视觉输入（图像 / 视频）支持");
        if (note.Contains("分卷") || note.Contains("配套")) tips.Add("这是两分卷包的一部分，必须把另一分卷也下载到同一目录才能使用");
        if (p.Group == "unbound" || note.Contains("Uncensored", StringComparison.OrdinalIgnoreCase) || note.Contains("无审查")
            || note.Contains("Heretic", StringComparison.OrdinalIgnoreCase) || note.Contains("Abliterated", StringComparison.OrdinalIgnoreCase)
            || note.Contains("LiberShift", StringComparison.OrdinalIgnoreCase) || note.Contains("去审查") || note.Contains("去安全对齐"))
            tips.Add("社区去审查（Heretic / Abliterated / Unbound / LiberShift 等）微调版，移除了部分拒答限制，内容风格更开放");
        if (note.Contains("Ampere")) tips.Add("作者标注为 RTX 30 系（Ampere）专用构建，RTX 40 系（Ada）能否直接加载请先实测");
        if (note.Contains("Basalt-Ada")) tips.Add("由 Basalt-Ada（RTX 40 系分支引擎）构建，官方 Basalt 能否直接加载请先实测");
        if (note.Contains("GPTQ")) tips.Add("专家权重经过 GPTQ 校准：同一位宽下质量通常优于直接舍入版本");
        if (installed) tips.Add("已下载到本机：到「引擎」页点「模型配置」→「＋ 使用 …」自动创建配置并切换，再点「启动」即可");
        if (m.IsDeprecated) tips.Add($"官方已弃用，建议改用 {m.Successor}");

        string Tip() => string.Join("；", tips);

        if (sizeBytes is not > 0)
        {
            a.Kind = FitKind.Pending;
            a.Badge = "获取大小中…";
            a.Headline = "正在从 Hugging Face 获取文件大小，拿到后自动给出本机适配评估。";
            a.Resource = "—"; a.Speed = "—"; a.Tip = Tip();
            return a;
        }

        double W = sizeBytes!.Value / 1073741824.0;
        a.WeightGiB = W;
        string drive = ModelsDriveLetter();

        if (W > mc.DiskFreeGb - 2)
        {
            a.Kind = FitKind.NoDisk;
            a.Badge = "不能下载 · 磁盘不足";
            a.BadgeFg = "#FF8179"; a.BadgeBg = "#2A1414";
            a.Headline = $"不建议下载：文件 {W:F1} GiB，{drive} 盘只剩 {mc.DiskFreeGb:F0} GiB。";
            a.Resource = $"需要 {W:F1} GiB 磁盘，可用 {Math.Max(0, mc.DiskFreeGb):F0} GiB";
            a.Speed = "—";
            a.Tip = Tip();
            return a;
        }

        if (W > usable)
        {
            a.Kind = FitKind.TooBig;
            a.Badge = "不能跑 · 内存不足";
            a.BadgeFg = "#FF8179"; a.BadgeBg = "#2A1414";
            a.Headline = $"不能跑：权重 {W:F1} GiB 超过本机可用显存 + 内存（≈ {usable:F0} GiB = 显存 {vU:F1} + 内存 {rU:F0}）。";
            a.Resource = $"权重 {W:F1} GiB ＞ 可用 {usable:F0} GiB（本机显存 {mc.VramGb:F1} GB / 内存 {mc.RamGb:F0} GB）";
            a.Speed = "—";
            a.Tip = Tip();
            return a;
        }

        bool fullVram = W <= vU;
        double vramPart = fullVram ? W : vU;
        double ramPart = Math.Max(0, W - vramPart);

        double ratio = 1;
        bool ratioAssumed = false;
        if (moe)
        {
            if (intro != null && intro.ParamsB > 0 && intro.ActiveB > 0) ratio = Math.Clamp(intro.ActiveB / intro.ParamsB, 0.01, 1.0);
            else { ratio = 0.10; ratioAssumed = true; }
        }

        // 速度估算（tok/s）
        double v;
        if (fullVram)
            v = moe ? 0.85 * mc.GpuBw / Math.Max(0.05, W * ratio) : 0.75 * mc.GpuBw / W;
        else
            v = moe ? 85.0 * 2.74 / Math.Max(0.05, W * ratio) : 0.65 * mc.RamBw / Math.Max(0.1, ramPart);
        v = Math.Clamp(v, 0.3, 140);
        a.TokLow = v >= 10 ? Math.Max(1, Math.Floor(v * 0.62)) : Math.Round(v * 0.62 * 2) / 2;
        a.TokHigh = v >= 10 ? Math.Ceiling(v * 1.35) : Math.Round(v * 1.35 * 2) / 2;
        if (a.TokHigh <= a.TokLow) a.TokHigh = a.TokLow + (v >= 10 ? 2 : 0.5);
        string range = $"{FmtTok(a.TokLow)}–{FmtTok(a.TokHigh)} tok/s";

        // 综合分：质量（4 bit 甜点以上按 0.12/bit 边际递减，体现 8-bit 的半速换来的小幅保真提升不划算）+ 速度（对数）
        double qs = qi.Bits <= 4.5 ? qi.Bits : 4.5 + 0.12 * (qi.Bits - 4.5);
        double ss = Math.Clamp(1.8 * Math.Log(Math.Max(v, 0.5) / 25.0), -3.0, 2.2);
        a.Score = qs + ss;

        bool tight = !fullVram && ramPart > rU * 0.90;

        if (fullVram)
        {
            a.Kind = FitKind.Good;
            a.Badge = "能跑 · 全量进显存";
            a.BadgeFg = "#58A6FF"; a.BadgeBg = "#13202E";
            a.Headline = $"能跑，而且整包可以放进显存（{W:F1} GiB ≤ 可用 {vU:F1} GiB），这是最快的情形。";
            a.Resource = $"权重 {W:F1} GiB → 全部驻留显存（本机 {mc.VramGb:F1} GB 显存，扣掉约 1.1 GiB 桌面与 KV 预留）";
            a.Speed = $"预计约 {range}（估算）：权重在显存里，受显存带宽（约 {mc.GpuBw:F0} GB/s）限制";
        }
        else if (moe)
        {
            a.Kind = v >= 25 && !tight ? FitKind.Good : FitKind.Slow;
            a.Badge = tight ? "能跑 · 内存很紧" : v >= 25 ? "能跑 · 专家驻留内存" : "能跑但较慢";
            a.BadgeFg = a.Kind == FitKind.Slow ? "#E3A83A" : "#58A6FF";
            a.BadgeBg = a.Kind == FitKind.Slow ? "#2A2110" : "#13202E";
            a.Headline = tight
                ? $"能跑，但内存余量不多了：显存放 {vramPart:F1} GiB，其余 {ramPart:F1} GiB 专家驻留内存（可用 {rU:F0} GiB，关掉其它占内存的程序更稳）。"
                : $"能跑：显存放 {vramPart:F1} GiB，其余 {ramPart:F1} GiB 专家驻留系统内存（MoE 每 token 只读激活的专家）。";
            a.Resource = $"权重 {W:F1} GiB → 显存 ≈ {vramPart:F1} GiB + 内存 ≈ {ramPart:F1} GiB（本机可用：显存 {vU:F1} GiB、内存 {rU:F0} GiB）";
            a.Speed = $"预计约 {range}（估算）· " + (ratioAssumed
                ? "激活参数占比未知，按典型 MoE ≈10% 粗估"
                : $"每 token 约读 {W * ratio:F1} GB 激活权重，参照本机实测 Qwen4-35B-A3B-NVFP4 75–94 tok/s 标定");
        }
        else
        {
            a.Kind = FitKind.Slow;
            a.Badge = "能跑但慢";
            a.BadgeFg = "#E3A83A"; a.BadgeBg = "#2A2110";
            a.Headline = $"能跑，但显存放不下整包：约 {ramPart:F1} GiB 权重只能放内存，稠密模型每个 token 都要把它们全部读一遍，速度会明显变慢。";
            a.Resource = $"权重 {W:F1} GiB → 显存 ≈ {vramPart:F1} GiB + 内存 ≈ {ramPart:F1} GiB（本机可用：显存 {vU:F1} GiB、内存 {rU:F0} GiB）";
            a.Speed = $"预计约 {range}（估算，未实测）：每 token 都要从内存读约 {ramPart:F1} GiB，内存有效带宽按约 {mc.RamBw:F0} GB/s 计";
        }

        a.Tip = Tip();
        return a;
    }

    private static string FmtTok(double x) => x >= 10 ? x.ToString("0") : x.ToString("0.#");

    // ------------------------------------------------------------------ 整模型评估

    public static ModelAdvice AssessModel(
        CatalogModel m,
        ModelIntro? intro,
        IReadOnlyList<PackEntry> packs,
        Func<PackEntry, long?> sizeOf,
        MachineProfile mc,
        Func<PackEntry, bool> installed,
        out Dictionary<string, PackAdvice> map)
    {
        map = new Dictionary<string, PackAdvice>(StringComparer.OrdinalIgnoreCase);
        var list = new List<(PackEntry Entry, PackAdvice A)>();
        foreach (var p in packs)
        {
            var a = AssessPack(m, intro, p, sizeOf(p), mc, installed(p));
            map[p.File] = a;
            list.Add((p, a));
        }

        string drive = ModelsDriveLetter();
        var ma = new ModelAdvice
        {
            MachineLine = $"本机：{mc.GpuShort}（{mc.VramGb:F1} GB 显存）· {mc.RamGb:F0} GB 内存 · {drive} 盘剩余 {mc.DiskFreeGb:F0} GiB",
        };
        double usable = mc.VramUsable + mc.RamUsable;
        string basis = $"评估依据：显存 {mc.VramGb:F1} GB → 可用于权重约 {mc.VramUsable:F1} GiB（扣桌面与 KV 预留 1.1 GiB）；内存 {mc.RamGb:F0} GB → 可用约 {mc.RamUsable:F0} GiB（预留 12 GiB）；{drive} 盘剩余 {mc.DiskFreeGb:F0} GiB。速度按显存 / 内存带宽模型估算，以本机实测 Qwen4-35B-A3B-NVFP4（32 GiB，3B/35B 激活，专家驻留内存）75–94 tok/s 标定，仅代表解码量级，实际随上下文长度与草稿命中率浮动。";

        var known = list.Where(x => x.A.Kind != FitKind.Pending).ToList();
        int pending = list.Count - known.Count;
        if (known.Count == 0)
        {
            ma.Badge = "评估中…";
            ma.Headline = "正在获取模型文件大小，稍后给出本机适配评估。";
            ma.Detail = basis;
            return ma;
        }

        var runnable = known.Where(x => x.A.CanRun).ToList();
        if (runnable.Count == 0)
        {
            ma.Badge = "本机跑不动";
            ma.BadgeFg = "#FF8179"; ma.BadgeBg = "#2A1414";
            bool anyDisk = known.Any(x => x.A.Kind == FitKind.NoDisk);
            if (known.Count == 1)
            {
                var only = known[0].A;
                ma.Headline = $"本机无法运行：该包体积 {only.WeightGiB:F1} GiB，超过可用显存 + 内存（≈ {usable:F0} GiB）" +
                              (only.Kind == FitKind.NoDisk ? $"，并且超出 {drive} 盘剩余空间（{mc.DiskFreeGb:F0} GiB）" : "") +
                              "，不建议在本机下载。";
            }
            else
            {
                ma.Headline = $"本机无法运行：{known.Count} 个包的体积都超过可用显存 + 内存（≈ {usable:F0} GiB）{(anyDisk ? "，有的还超出磁盘剩余空间" : "")}，不建议在本机下载。";
            }
            ma.Detail = basis + (pending > 0 ? $" 另有 {pending} 个包大小仍在获取中。" : "");
            return ma;
        }

        // 综合首选：可运行档里综合分最高（质量 4bit 甜点以上边际递减 + 速度对数分）；同分取体积小的
        var best = runnable.OrderByDescending(x => x.A.Score).ThenBy(x => x.A.WeightGiB).First();
        best.A.Kind = FitKind.Best;
        best.A.Badge = "推荐 · 本机首选";
        best.A.BadgeFg = "#4CD06A"; best.A.BadgeBg = "#12261A";
        ma.BestFile = best.Entry.File;

        var slow = runnable.Where(x => x.A.Kind == FitKind.Slow).ToList();
        int tooBig = known.Count(x => x.A.Kind == FitKind.TooBig);
        int noDisk = known.Count(x => x.A.Kind == FitKind.NoDisk);
        string bestTok = $"{FmtTok(best.A.TokLow)}–{FmtTok(best.A.TokHigh)} tok/s";
        string bestQ = ParseQuant(best.Entry.File, best.Entry.Note).Tier;

        if (slow.Count == runnable.Count)
        {
            ma.Badge = "能跑，但会比较慢";
            ma.BadgeFg = "#E3A83A"; ma.BadgeBg = "#2A2110";
            ma.Headline = (known.Count == 1 ? "这个包能跑" : $"{known.Count} 个包都能跑") +
                          $"，但都要把大量权重放内存，速度偏慢；综合首选 {best.Entry.File}（{bestQ}，预计约 {bestTok}）。";
        }
        else
        {
            ma.Badge = "本机可运行";
            ma.BadgeFg = "#4CD06A"; ma.BadgeBg = "#12261A";
            var okPart = known.Count == 1 ? "该模型唯一的包能在本机运行"
                : runnable.Count == known.Count ? $"{known.Count} 个包都能在本机运行"
                : $"{known.Count} 个包里有 {runnable.Count} 个能在本机运行";
            var tail = new List<string>();
            if (slow.Count > 0 && slow.Count < runnable.Count) tail.Add($"另有 {slow.Count} 档较慢");
            if (tooBig > 0) tail.Add($"{tooBig} 档超出内存跑不动");
            if (noDisk > 0) tail.Add($"{noDisk} 档超出磁盘剩余");
            if (pending > 0) tail.Add($"{pending} 档大小获取中");
            ma.Headline = $"{okPart}；综合首选 {best.Entry.File}（{bestQ}，预计约 {bestTok}）" +
                          (tail.Count > 0 ? "，" + string.Join("，", tail) + "。" : "。");
        }
        ma.Detail = basis;
        return ma;
    }
}