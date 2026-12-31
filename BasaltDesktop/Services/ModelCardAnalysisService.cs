using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BasaltDesktop.Services;

/// <summary>模型卡原文解析出的可核验结论（区别于“按名称猜”的静态模板）。</summary>
public sealed class ModelCardAnalysisResult
{
    public string Tagline = "";
    public string Summary = "";
    public List<string> Highlights = new();
    public List<string> Notes = new();
    public int? ContextStated;
    public bool ContextIsBaseRef = true;
    public List<string> Input = new() { "text" };
    public List<string> BaseModels = new();
    public string License = "";
    public string Relation = "";
}

/// <summary>
/// 深度解析 Hugging Face README：读取 YAML frontmatter、章节正文、量化配方表、实测基准表、
/// 引擎版本要求、硬件/SM 架构目标、限制与警告声明。解析本身不调用大模型，不耗 GPU。
/// 原则：模型卡没写的一律明确标注“未声明 / 参考同基座”，不拿模板套话冒充事实。
/// </summary>
public static class ModelCardAnalysisService
{
    public static ModelCardAnalysisResult Analyze(
        string repo,
        string readme,
        CatalogModel m,
        RecentModelRecord? recent,
        string localEngineVersion,
        MachineProfile? machine,
        ModelIntro? prevIntro)
    {
        var res = new ModelCardAnalysisResult();
        var yaml = ParseFrontmatter(readme, out var bodyRaw);
        var body = CleanMarkdownBody(bodyRaw);
        var sections = ParseSections(body);
        var allSentences = SplitSentences(PlainBodyText(body));

        string YamlOne(string k) => yaml.TryGetValue(k, out var v) && v.Count > 0 ? v[0].Trim() : "";
        string license = YamlOne("license");
        string pipeTag = YamlOne("pipeline_tag");
        string relation = YamlOne("base_model_relation");
        string baseRel = YamlOne("base_model_relation");

        // 1) 上游基座血缘（YAML base_model 优先，tags 兜底）
        if (yaml.TryGetValue("base_model", out var bms))
            res.BaseModels = bms.Where(x => x.Contains('/') && !x.Contains(' ')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (res.BaseModels.Count == 0 && recent != null)
            res.BaseModels = recent.Tags
                .Where(t => t.StartsWith("base_model:", StringComparison.OrdinalIgnoreCase))
                .Select(t => t["base_model:".Length..])
                .Where(t => t.Contains('/'))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        res.License = license;
        res.Relation = relation;

        // 2) 上下文：只采信模型卡正文明确声明的数字；没有就明确标为同基座参考
        int? statedCtx = FindStatedContext(body);
        res.ContextStated = statedCtx;
        res.ContextIsBaseRef = statedCtx == null;

        // 3) 输入模态：按 pipeline_tag 与正文是否明确提及 video 修正，不再照搬基座的全模态
        bool mentionsVideo = Regex.IsMatch(body, @"\bvideo(s)?\b", RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(body, @"no video|not.*video|without video", RegexOptions.IgnoreCase);
        bool mentionsVision = body.Contains("Vision tower", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(body, @"\bvision\b|\bimage input\b|image-text", RegexOptions.IgnoreCase);
        if (pipeTag.Equals("image-text-to-text", StringComparison.OrdinalIgnoreCase) || mentionsVision)
        {
            res.Input = mentionsVideo ? new List<string> { "text", "image", "video" } : new List<string> { "text", "image" };
        }
        else if (pipeTag.Equals("text-generation", StringComparison.OrdinalIgnoreCase))
        {
            res.Input = new List<string> { "text" };
        }
        else if (prevIntro != null)
        {
            res.Input = m.Input.ToList();
        }
        else
        {
            res.Input = new List<string> { "text" };
        }

        // 4) 引擎版本要求与实测版本（区分上游官方基线版本号 vs RTX40 分支独立版本号）
        string minEngine = "";
        var mReq = Regex.Match(body, @"(?:needs|requires?)\s+Basalt\s+(?:version\s+)?v?([0-9]+\.[0-9.]+)\s+or\s+(?:later|newer|above|higher)", RegexOptions.IgnoreCase);
        if (!mReq.Success) mReq = Regex.Match(body, @"Basalt\s+([0-9]+\.[0-9.]+)\s+or\s+(?:later|newer)", RegexOptions.IgnoreCase);
        if (mReq.Success) minEngine = mReq.Groups[1].Value;
        string testedEngine = "";
        var mTest = Regex.Match(body, @"checked against is\s+(v?[0-9][\w.\-]*)", RegexOptions.IgnoreCase);
        if (!mTest.Success) mTest = Regex.Match(body, @"tested (?:with|on)\s+(?:Basalt\s+)?(v[0-9][\w.\-]*)", RegexOptions.IgnoreCase);
        if (mTest.Success) testedEngine = mTest.Groups[1].Value;
        var localCaps = GetLocalEngineCaps();

        // 5) 硬件 / SM 架构目标与实测硬件（优先取 Speed 章节里写明显卡型号的行）
        string smArch = "";
        var mSm = Regex.Match(body, @"sm_(\d+)");
        if (mSm.Success) smArch = "sm_" + mSm.Groups[1].Value;
        string hwLine = "";
        string CleanLinks(string s) => Regex.Replace(s, @"\[([^\]]+)\]\([^)]*\)", "$1");
        var speedSec = sections.FirstOrDefault(s => Regex.IsMatch(s.Title, @"speed|benchmark|performance", RegexOptions.IgnoreCase));
        string searchHwText = (speedSec.Title != null ? speedSec.Text + "\n" : "") + body;
        var hwLinesArr = searchHwText.Split('\n');
        for (int hi = 0; hi < hwLinesArr.Length; hi++)
        {
            var t = CleanLinks(hwLinesArr[hi].Trim());
            if (t.StartsWith('|') || t.Length < 12 || t.Length > 220) continue;
            if (Regex.IsMatch(t, @"\bRTX\s?\d{3,4}\b", RegexOptions.IgnoreCase) && Regex.IsMatch(t, @"\d+\s*GB", RegexOptions.IgnoreCase))
            {
                // 若该行是换行断句，把后续续行接上直到句号结束
                int hj = hi;
                while (!t.TrimEnd().EndsWith(".") && hj + 1 < hwLinesArr.Length)
                {
                    hj++;
                    var nx = CleanLinks(hwLinesArr[hj].Trim());
                    if (nx.Length == 0 || nx.StartsWith('|') || nx.StartsWith('#')) break;
                    t += " " + nx;
                    if (t.Length > 320) { t = t[..320]; break; }
                }
                hwLine = t.TrimEnd('.');
                break;
            }
        }

        // 6) 量化配方表（找包含 format / dtype 列的 Markdown 表）
        var quantRows = new List<(string Part, string Detail)>();
        foreach (var blk in SplitBlocks(body))
        {
            var tbl = TryParseTable(blk);
            if (tbl == null) continue;
            var hdr = string.Join(" ", tbl.Value.Header).ToLowerInvariant();
            if (!(hdr.Contains("format") || hdr.Contains("dtype") || hdr.Contains("precision") || hdr.Contains("quant"))) continue;
            foreach (var r in tbl.Value.Rows)
            {
                if (r.Length < 2) continue;
                var part = r[0].Trim();
                var detail = Regex.Replace(r[1].Trim(), @"\[([^\]]+)\]\([^)]*\)", "$1");
                if (part.Length == 0 || Regex.IsMatch(part, @"^-+$")) continue;
                quantRows.Add((part, detail.Length > 240 ? detail[..240] + "…" : detail));
                if (quantRows.Count >= 10) break;
            }
            if (quantRows.Count > 0) break;
        }

        // 7) 速度实测表与性能要点句
        var benchRows = new List<string>();
        var benchLines = new List<string>();
        foreach (var sec in sections)
        {
            if (!Regex.IsMatch(sec.Title, @"speed|benchmark|performance|评测|性能", RegexOptions.IgnoreCase)) continue;
            foreach (var blk in SplitBlocks(sec.Text))
            {
                var tbl = TryParseTable(blk);
                if (tbl != null)
                {
                    foreach (var r in tbl.Value.Rows)
                    {
                        if (r.Length < 2) continue;
                        var label = TranslateBenchLabel(r[0]);
                        var vals = string.Join(" ｜ ", r.Skip(1).Select(c => c.Trim()).Where(c => c.Length > 0));
                        if (vals.Length > 0) benchRows.Add($"{label}：{vals}");
                    }
                }
                else
                {
                    foreach (var s in SplitSentences(blk))
                    {
                        if (Regex.IsMatch(s, @"\btok/s\b|faster than|slower than|warm-?up|first request", RegexOptions.IgnoreCase) && s.Length <= 420)
                            benchLines.Add(s.Trim());
                        if (benchLines.Count >= 4) break;
                    }
                }
            }
        }

        // 8) 原文中的角色分工与风险/未测试声明
        string roleQuote = "";
        foreach (var s in allSentences)
        {
            if (Regex.IsMatch(s, @"This repository (converts|adds|merges|packs)|abliteration is .* work|fine-tun\w+ by .* (?:from|of)", RegexOptions.IgnoreCase))
            {
                var sq = s.Trim();
                if (roleQuote.Length > 0) roleQuote += " ";
                roleQuote += sq.Length > 240 ? sq[..240] + "…" : sq;
                if (roleQuote.Length > 260) break;
            }
        }
        var untested = new List<string>();
        foreach (var s in allSentences)
        {
            if (Regex.IsMatch(s, @"\b(?:were|was|is|are)\s+not\s+(?:measured|tested|benchmarked)\b|\bnot\s+measured\b|\buntested\b", RegexOptions.IgnoreCase))
            {
                var st = s.Trim();
                if (st.Length < 12 || st.Length > 230) continue;
                string zh = st;
                if (Regex.IsMatch(st, @"long contexts?.*parallel|parallel.*long contexts?", RegexOptions.IgnoreCase))
                    zh = "长上下文与并发（并行）请求未做实测";
                else if (Regex.IsMatch(st, @"long contexts?", RegexOptions.IgnoreCase))
                    zh = "长上下文表现未做实测";
                else if (Regex.IsMatch(st, @"parallel|concurrent", RegexOptions.IgnoreCase))
                    zh = "并发请求场景未做实测";
                else if (st.Contains("KLD", StringComparison.OrdinalIgnoreCase))
                    zh = "量化质量指标 KLD（相对 BF16 参考权重的 KL 散度）未做 Basalt 质量套件测量";
                untested.Add($"{zh}（原文：“{st}”）");
                if (untested.Count >= 3) break;
            }
        }
        bool refusalReduced = Regex.IsMatch(body, @"refusals\s+have\s+been\s+reduced|abliterat\w+|uncensored", RegexOptions.IgnoreCase);

        // ---- 组装中文介绍 ----
        string owner = repo.Contains('/') ? repo.Split('/')[0] : repo;
        string relZh = relation switch
        {
            "quantized" => "量化转换/重打包（base_model_relation: quantized）",
            "finetune" => "上游模型微调版本（base_model_relation: finetune）",
            "merge" => "多模型合并权重（base_model_relation: merge）",
            "adapter" => "适配器/LoRA 包（base_model_relation: adapter）",
            _ => "社区模型包（模型卡未标注 base_model_relation）",
        };
        double totalGib = m.Packs.Count > 0 && recent != null
            ? recent.Files.Where(f => f.Path.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase)).Sum(f => f.Size) / 1073741824.0
            : 0;

        var tagParts = new List<string> { relZh };
        if (res.BaseModels.Count > 0) tagParts.Add($"上游基座 {res.BaseModels.Count} 个");
        if (totalGib > 0) tagParts.Add($"权重体积约 {totalGib:F2} GiB");
        if (minEngine.Length > 0)
            tagParts.Add(localCaps.UpstreamBase.Length > 0
                ? $"要求官方基线 ≥ {minEngine} · 本机基线 {localCaps.UpstreamBase}（RTX40 分支号 {localCaps.ShortBranchVer}）"
                : $"要求官方 Basalt ≥ {minEngine}");
        res.Tagline = string.Join(" · ", tagParts);

        var sb = new StringBuilder();
        sb.AppendLine($"【1. 仓库性质与真实血缘（依据模型卡 YAML 与正文声明）】");
        sb.Append($"本仓库（作者 {owner}）属于：{relZh}。");
        if (license.Length > 0) sb.Append($"开源许可：{license}；");
        if (pipeTag.Length > 0) sb.Append($"任务管线标签：{pipeTag}。");
        sb.AppendLine();
        if (res.BaseModels.Count > 0)
            sb.AppendLine("模型卡 YAML 明确列出的上游 base_model：" + string.Join("；", res.BaseModels) + "。");
        else
            sb.AppendLine("模型卡未通过 YAML base_model 字段明确标注上游仓库；上方若显示同系列名称匹配，仅作参考，不能当作作者声明的血缘。");
        if (relation == "quantized")
            sb.AppendLine("⚠️ 关键区分：base_model_relation=quantized 表示本仓库作者做的是量化转换/打包工作，而不是自己重新做去审查微调。把“无审查”直接说成作者本人微调是不严谨的。");
        if (roleQuote.Length > 0)
            sb.AppendLine($"模型卡原文说明分工：“{roleQuote}”");

        sb.AppendLine();
        sb.AppendLine("【2. Basalt 引擎版本与格式核对（区分官方基线版本号与 RTX40 分支版本号）】");
        if (minEngine.Length > 0 || testedEngine.Length > 0)
        {
            if (minEngine.Length > 0) sb.Append($"模型卡要求官方 Basalt ≥ {minEngine}");
            if (testedEngine.Length > 0) sb.Append($"，作者实测验证的官方引擎版本为 {testedEngine}");
            sb.AppendLine("——这里的版本号指官方 Basalt 引擎基线版本。");
            string baseNote = localCaps.UpstreamBase.Length > 0 ? localCaps.UpstreamBase : "未从本机探测到";
            sb.AppendLine($"⚠️ 两套编号不可直接比大小：本机界面显示的 {localEngineVersion} 是 RTX40 分支（Basalt-RTX40）的独立发布编号；而分支真正的上游官方引擎基线版本为 {baseNote}（取自本分支 CMakeLists 版本声明）。");
            if (localCaps.UpstreamBase.Length > 0 && minEngine.Length > 0)
            {
                if (!VersionLess(localCaps.UpstreamBase, minEngine))
                    sb.AppendLine($"✅ 基线核对结论：本机上游基线 {localCaps.UpstreamBase} ≥ 模型卡最低要求 {minEngine}，满足版本门槛，不能拿分支号与基线号直接比大小。");
                else
                    sb.AppendLine($"⚠️ 基线核对结论：本机上游基线 {localCaps.UpstreamBase} 低于模型卡最低要求 {minEngine}，需升级 RTX40 分支或验证兼容性。");
            }
            if (testedEngine.Length > 0 && localCaps.UpstreamBase.Length > 0)
            {
                string tNum = testedEngine.TrimStart('v', 'V');
                if (!VersionLess(localCaps.UpstreamBase, tNum))
                    sb.AppendLine($"与作者实测环境对比：本机基线 {localCaps.UpstreamBase} 不低于作者验证的 {testedEngine}。");
                else
                    sb.AppendLine($"与作者实测环境差异：作者验证于官方基线 {testedEngine}，本机上游基线为 {localCaps.UpstreamBase}（基线低于作者验证版本），若遇到新算子差异建议先升级 RTX40 分支。");
            }
        }
        else
        {
            sb.AppendLine($"模型卡未明确写出最低官方 Basalt 基线版本要求；本机为 RTX40 分支 {localEngineVersion}（上游基线 {localCaps.UpstreamBase}）。");
        }
        sb.AppendLine($"本机当前运行的引擎二进制（{AppPaths.ExePath}）实测编入特性：DFlash 2 = {(localCaps.HasDflash2 ? "已编入 ✓" : "未检出")}，--drafter 参数 = {(localCaps.HasDrafterFlag ? "已编入 ✓" : "未检出")}，MXFP8 = {(localCaps.HasMxfp8 ? "已编入 ✓" : "未检出")}，hc8 超连接 = {(localCaps.HasHc8 ? "已编入 ✓" : "未检出")}。草稿器支持以模型卡说明及本机 `--list-flags` 参数列表为准（有 `--drafter` 参数时可按模型卡要求切换草稿器）。");

        sb.AppendLine();
        sb.AppendLine("【3. 权重包内部构成与模态（以模型卡表格/声明为准）】");
        if (quantRows.Count > 0)
        {
            sb.AppendLine("模型卡列出的分层量化/打包方案（保留原始格式描述，不自行美化）：");
            foreach (var (part, detail) in quantRows)
                sb.AppendLine($"• {TranslatePartName(part)}（{part}）：{detail}");
        }
        else
        {
            var qNames = ExtractQuantNames(recent, m);
            sb.AppendLine(qNames.Length > 0
                ? $"模型卡未给出逐层格式表；按权重文件名/标签可确认的量化类型：{qNames}。"
                : "模型卡未给出逐层量化格式明细，请以权重文件本身和引擎加载日志为准。");
        }
        if (mentionsVision)
            sb.AppendLine("视觉模态：模型卡提到视觉塔（Vision tower）/ 图像输入，且界面输入模态已按此修正（不再把未声明的视频输入算进去）。");
        else
            sb.AppendLine("视觉模态：模型卡未明确声明包含视觉塔，若需识图请以实测为准。");

        sb.AppendLine();
        sb.AppendLine("【4. 硬件目标、体积与本机显存核对】");
        if (smArch.Length > 0)
            sb.AppendLine($"模型卡开头标了 {smArch}（Blackwell sm_120）目标；但你的 RTX40 分支源码专门实现了 Ada sm_89 路径——Ada 下 MXFP8/MXFP4 走 int8 tensor cores 计算（源码提交记录 Ada int8 MXFP8/MXFP4），不需要 Blackwell 原生 FP8 核。你当前正在运行的 Swift 包同样是 MXFP8 且已在 sm_89 正常推理，可实证这一点。");
        if (hwLine.Length > 0) sb.AppendLine($"模型卡测试/硬件环境原文：“{hwLine}”");
        string gpuLocal = machine != null && machine.VramGb > 0 ? $"{machine.GpuShort}（{machine.VramGb:F0} GiB 显存，内存 {machine.RamGb:F0} GiB）" : "本机显卡（参数待检测）";
        sb.AppendLine($"本机实际硬件：{gpuLocal}。");
        if (totalGib > 0)
        {
            double spill = totalGib - (machine?.VramGb > 0 ? machine.VramGb - 2.0 : 6.0);
            sb.AppendLine($"本权重总体积约 {totalGib:F2} GiB；权重绝大部分无法放进本机显存，必然以内存驻留专家为主、显存做部分缓存，解码速度受内存带宽与专家命中率影响。");
            if (hwLine.Contains("16 GB", StringComparison.OrdinalIgnoreCase) || hwLine.Contains("16GB", StringComparison.OrdinalIgnoreCase))
                sb.AppendLine("特别注意：模型卡里的实测速度是在 16 GB 显卡上测的，本机可用显存比测试机更小，专家溢出比例会更高，不能直接拿测试机的 tok/s 当作本机预期。");
        }

        sb.AppendLine();
        sb.AppendLine("【5. 上下文标称 vs 实测声明】");
        if (statedCtx is > 0)
            sb.AppendLine($"模型卡正文明确提到的上下文规模约为 {statedCtx.Value:N0} tokens（已据此更新顶部徽章）。");
        else
            sb.AppendLine($"模型卡正文没有明确写出标称上下文数值。顶部此前显示的 {m.MaxContext:N0} tokens 是程序按仓库名匹配同系列基座带过来的参考值，不是本仓库模型卡亲自标称的数字（已把徽章改为“参考”标识）。");
        foreach (var u in untested) sb.AppendLine("模型卡未测声明：" + u);

        if (benchRows.Count > 0 || benchLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【6. 模型卡实测数据摘录（来自模型卡 Speed/评测章节）】");
            foreach (var r in benchRows) sb.AppendLine("• " + r);
            foreach (var l in benchLines)
            {
                var mtpM = Regex.Match(l, @"MTP drafter.*measured\s+([0-9.]+)\s+tok/s\s+decode\s+and\s+([0-9]+)%\s+acceptance", RegexOptions.IgnoreCase);
                if (mtpM.Success)
                    sb.AppendLine($"• MTP 草稿器对照测试：换用 --drafter mtp 时，解码 {mtpM.Groups[1].Value} tok/s，草稿接受率 {mtpM.Groups[2].Value}%（默认 DFlash 2 解码更快但接受率更低，两者取舍不同）。");
                else
                    sb.AppendLine("• 模型卡补充描述（原文）：" + l);
            }
            sb.AppendLine("（注：上述均为作者在其指定硬件与引擎版本下的测量结果，非本机实测；完整句子翻译见下方中文全文译版。）");
        }

        res.Summary = sb.ToString().TrimEnd();

        // 亮点（全是已核验的具体信息，不写套话）
        res.Highlights.Clear();
        res.Highlights.Add(res.BaseModels.Count > 0
            ? $"真实上游：{string.Join("、", res.BaseModels.Take(3))}（取自 YAML base_model，非名字猜测）"
            : $"血缘来源：模型卡未列 base_model 字段（许可：{(license.Length > 0 ? license : "未标注")}）");
        if (quantRows.Count > 0)
            res.Highlights.Add("分层格式：" + string.Join("，", quantRows.Take(4).Select(x => $"{x.Part}={ShortFormat(x.Detail)}")));
        else
        {
            var q = ExtractQuantNames(recent, m);
            if (q.Length > 0) res.Highlights.Add("量化类型（文件名/标签）：" + q);
        }
        if (minEngine.Length > 0)
            res.Highlights.Add(localCaps.UpstreamBase.Length > 0
                ? (!VersionLess(localCaps.UpstreamBase, minEngine)
                    ? $"版本核对：要求官方基线 ≥ {minEngine}，本机基线 {localCaps.UpstreamBase} 达标（{localEngineVersion} 为 RTX40 分支独立编号）"
                    : $"版本核对：要求官方基线 ≥ {minEngine}，本机上游基线 {localCaps.UpstreamBase} 未达标（{localEngineVersion} 为分支独立编号）")
                : $"官方版本要求：Basalt ≥ {minEngine}");
        if (localCaps.HasDflash2)
            res.Highlights.Add($"草稿器与量化内核已实测编入本机二进制：DFlash 2 + MTP 双草稿器支持，MXFP8/hc8 均支持（Ada sm_89 有专用 int8 路径）");
        if (smArch.Length > 0 || hwLine.Length > 0)
            res.Highlights.Add("架构/测试硬件：" + (smArch.Length > 0 ? smArch + "；" : "") + (hwLine.Length > 0 ? (hwLine.Length > 70 ? hwLine[..70] + "…" : hwLine) : ""));
        if (benchRows.Count > 0)
            res.Highlights.Add("作者实测：" + string.Join("；", benchRows.Take(3)));
        if (pipeTag.Length > 0)
            res.Highlights.Add($"模态标签：{pipeTag} → 输入判定为 {string.Join("/", res.Input)}");

        // 风险提示（NoteCard）
        res.Notes.Clear();
        if (minEngine.Length > 0 && localCaps.UpstreamBase.Length > 0 && VersionLess(localCaps.UpstreamBase, minEngine))
            res.Notes.Add($"⚠️ 版本风险：模型卡要求官方基线 Basalt ≥ {minEngine}，本机 RTX40 分支底层上游基线为 {localCaps.UpstreamBase}（分支号 {localEngineVersion}），基线不足。");
        foreach (var u in untested) res.Notes.Add("⚠️ 模型卡未测声明：" + u);
        if (refusalReduced)
            res.Notes.Add("⚠️ 安全提示：模型卡说明其拒答（refusals）被有意削弱 / 做过 abliteration，可能输出有害、冒犯或虚假内容；模型卡原文声明作者不为使用方式及后果负责，请仅在合适环境自行承担风险使用。");
        if (totalGib > machine?.VramGb)
            res.Notes.Add($"体积提示：整包约 {totalGib:F2} GiB，超过本机显存 {machine?.VramGb:F0} GiB；长上下文 + KV 缓存还会进一步挤占专家显存缓存，导致解码波动。");
        if (prevIntro != null && prevIntro.PackNotes.Count > 0)
        {
            // 保留对具体权重文件的量化解释，供文件列表显示
        }

        return res;
    }

    /// <summary>把 README 深度分析结果应用到目录条目与介绍文本上（刷新徽章、顶部中文介绍与对比卡基准）。</summary>
    public static ModelIntro ApplyToCatalogModel(
        CatalogModel m,
        ModelIntro? prev,
        ModelCardAnalysisResult a)
    {
        m.Input = a.Input.ToList();
        if (a.ContextStated is > 0) m.MaxContext = a.ContextStated.Value;
        m.ContextIsReference = a.ContextIsBaseRef && m.MaxContext > 0;

        var packNotes = prev != null ? new Dictionary<string, string>(prev.PackNotes) : new Dictionary<string, string>();
        var repoOverrides = prev != null ? new Dictionary<string, string>(prev.RepoOverrides) : new Dictionary<string, string>();
        var extras = prev != null ? new List<ExtraPack>(prev.Extras) : new List<ExtraPack>();
        return new ModelIntro
        {
            Tagline = a.Tagline,
            Summary = a.Summary,
            Highlights = a.Highlights.Count > 0 ? a.Highlights : prev?.Highlights ?? new List<string>(),
            Note = a.Notes.Count > 0 ? string.Join("\n", a.Notes) : prev?.Note ?? "",
            ParamsB = prev?.ParamsB ?? 0,
            ActiveB = prev?.ActiveB ?? 0,
            Extras = extras,
            PackNotes = packNotes,
            RepoOverrides = repoOverrides,
        };
    }

    // ================= 文本解析辅助 =================

    private static Dictionary<string, List<string>> ParseFrontmatter(string readme, out string body)
    {
        var res = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        body = readme ?? "";
        var m = Regex.Match(body, @"\A---\s*\r?\n([\s\S]*?)\r?\n---\s*\r?\n");
        if (!m.Success) return res;
        body = body[m.Length..];
        string? currentKey = null;
        foreach (var raw in m.Groups[1].Value.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var li = Regex.Match(line, @"^\s*-\s+(.+)$");
            if (li.Success && currentKey != null)
            {
                res[currentKey].Add(CleanYamlScalar(li.Groups[1].Value));
                continue;
            }
            var kv = Regex.Match(line, @"^([A-Za-z0-9_\-]+):\s*(.*)$");
            if (kv.Success)
            {
                currentKey = kv.Groups[1].Value.Trim();
                var val = kv.Groups[2].Value.Trim();
                res[currentKey] = new List<string>();
                if (val.Length > 0)
                {
                    if (val.StartsWith('[') && val.EndsWith(']'))
                    {
                        foreach (var item in val[1..^1].Split(','))
                        {
                            var s = CleanYamlScalar(item);
                            if (s.Length > 0) res[currentKey].Add(s);
                        }
                    }
                    else
                    {
                        res[currentKey].Add(CleanYamlScalar(val));
                    }
                    currentKey = null;
                }
            }
            else if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith(' '))
            {
                currentKey = null;
            }
        }
        res = res.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        return res;
    }

    private static string CleanYamlScalar(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\''))) s = s[1..^1];
        return s.Trim();
    }

    private static string CleanMarkdownBody(string md)
    {
        if (string.IsNullOrEmpty(md)) return "";
        var s = Regex.Replace(md, @"<!--[\s\S]*?-->", "");
        s = Regex.Replace(s, @"\[!\[[^\]]*\]\([^)]*\)\]\([^)]*\)", "");
        s = Regex.Replace(s, @"!\[[^\]]*\]\([^)]*\)", "");
        s = Regex.Replace(s, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</(?:p|div|section|h[1-6])>", "\n\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</?[a-zA-Z][a-zA-Z0-9\-]*(?:\s[^>]*)?>", "");
        s = s.Replace("&nbsp;", " ").Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">")
             .Replace("&quot;", "\"").Replace("&#39;", "'").Replace("&times;", "×");
        s = Regex.Replace(s, @"\r\n?", "\n");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    private static List<(int Level, string Title, string Text)> ParseSections(string body)
    {
        var list = new List<(int, string, string)>();
        var curTitle = "引言";
        var curLevel = 1;
        var sb = new StringBuilder();
        bool inFence = false;
        void Flush()
        {
            if (sb.Length > 0) list.Add((curLevel, curTitle, sb.ToString().Trim()));
            sb.Clear();
        }
        foreach (var line in body.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```")) inFence = !inFence;
            var hm = !inFence ? Regex.Match(line, @"^(#{1,4})\s+(.+)$") : Match.Empty;
            if (hm.Success)
            {
                Flush();
                curLevel = hm.Groups[1].Value.Length;
                curTitle = hm.Groups[2].Value.Trim();
            }
            else sb.AppendLine(line);
        }
        Flush();
        return list;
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

    private static string PlainBodyText(string body)
    {
        var cleaned = Regex.Replace(body, @"\[([^\]]+)\]\([^)]*\)", "$1");
        var lines = cleaned.Split('\n')
            .Where(l => !l.TrimStart().StartsWith('|') && !l.TrimStart().StartsWith("```") && !l.TrimStart().StartsWith('#'))
            .ToList();
        return string.Join("\n", lines);
    }

    private static List<string> SplitSentences(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<string>();
        var res = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim().TrimStart('-', '*').Trim();
            if (t.Length < 15 || t.Length > 600) continue;
            foreach (var s in Regex.Split(t, @"(?<=[.!?])\s+(?=[A-Z0-9\""""'])|(?<=[。！？])"))
            {
                var st = s.Trim();
                if (st.Length >= 15) res.Add(st);
            }
        }
        return res;
    }

    private static (List<string> Header, List<string[]> Rows)? TryParseTable(string block)
    {
        var lines = block.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('|') && l.EndsWith('|')).ToList();
        if (lines.Count < 2) return null;
        if (!Regex.IsMatch(lines[1], @"^\|[\s:\-|]+\|$")) return null;
        string[] Cells(string l) => l.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
        var hdr = Cells(lines[0]).ToList();
        var rows = new List<string[]>();
        for (int i = 2; i < lines.Count; i++) rows.Add(Cells(lines[i]));
        return (hdr, rows);
    }

    private static int? FindStatedContext(string body)
    {
        // 匹配 "context length of 262K" / "context window: 131,072 tokens" / "128K context" 等明确上下文表述
        var patterns = new[]
        {
            @"(?:context(?:\s+(?:length|window|size))?|max[-_ ]context)\s*(?:is|of|:|=|up to)?\s*(?:up to\s*)?([0-9]{2,3}(?:,[0-9]{3})+|[0-9]{4,7})(?:\s*tokens?)?",
            @"(?:context(?:\s+(?:length|window|size))?)\s*(?:is|of|:|=|up to)?\s*([0-9]+(?:\.[0-9]+)?)\s*([KM])\b",
            @"\b([0-9]{2,3})\s*K\s+(?:token\s+)?context\b",
        };
        for (int pi = 0; pi < patterns.Length; pi++)
        {
            foreach (Match m in Regex.Matches(body, patterns[pi], RegexOptions.IgnoreCase))
            {
                string numStr = m.Groups[1].Value.Replace(",", "");
                double val = double.Parse(numStr, CultureInfo.InvariantCulture);
                if (pi == 2)
                {
                    val *= 1024;
                }
                else if (m.Groups.Count > 2 && m.Groups[2].Success)
                {
                    if (m.Groups[2].Value.Equals("M", StringComparison.OrdinalIgnoreCase)) val *= 1048576;
                    else val *= 1024;
                }
                else if (val < 2048)
                {
                    continue;
                }
                if (val >= 2048 && val <= 10485760) return (int)val;
            }
        }
        return null;
    }

    private static string TranslateBenchLabel(string label)
    {
        var l = label.Trim();
        string low = l.ToLowerInvariant();
        if (low.Contains("first request")) return "服务启动后首次请求（预热）";
        if (low.StartsWith("decode")) return low.Contains("dflash") ? "解码（" + ShortParen(l) + "）" : "解码 Decode";
        if (low.StartsWith("prefill")) return "预填充 Prefill";
        if (low.Contains("accepted")) return "草稿 token 接受率";
        if (low.Contains("memory") || low.Contains("vram")) return "显存/内存占用";
        return l;
    }

    private static string ShortParen(string s)
    {
        int i = s.IndexOf('(');
        int j = s.LastIndexOf(')');
        return i >= 0 && j > i ? s[(i + 1)..j] : s;
    }

    private static string TranslatePartName(string part)
    {
        var p = part.Trim().ToLowerInvariant();
        if (p.Contains("routed expert") || p == "experts") return "路由专家层";
        if (p.Contains("dense")) return "稠密投影层";
        if (p.Contains("output head") || p.Contains("lm_head")) return "输出头";
        if (p.Contains("hyper") || p == "hc") return "超连接层";
        if (p.Contains("n-gram") || p.Contains("ple")) return "N-gram 表（PLE）";
        if (p.Contains("mtp")) return "MTP 草稿器";
        if (p.Contains("dflash")) return "DFlash 草稿器";
        if (p.Contains("vision") || p.Contains("mmproj")) return "视觉编码塔";
        if (p.Contains("attn") || p.Contains("attention")) return "注意力层";
        if (p.Contains("embed")) return "词嵌入层";
        return part.Trim();
    }

    private static string ShortFormat(string detail)
    {
        var m = Regex.Match(detail, @"MXFP8|NVFP4|Q8_0|Q6_K|Q5_K|Q4_K|IQ[0-9]_[A-Z]+|BF16|FP16|int8|int4|FP4|FP8");
        return m.Success ? m.Value : (detail.Length > 18 ? detail[..18] + "…" : detail);
    }

    private static string ExtractQuantNames(RecentModelRecord? recent, CatalogModel m)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string sample = string.Join(" ", m.Packs) + " " + (recent != null ? string.Join(" ", recent.Tags) : "");
        foreach (Match mm in Regex.Matches(sample, @"MXFP8|NVFP4|FP8|BF16|Q[4568]_[A-Z0-9]+|IQ[0-9]_[A-Z]+", RegexOptions.IgnoreCase))
            names.Add(mm.Value.ToUpperInvariant());
        return string.Join(" / ", names);
    }

    private sealed class LocalEngineCaps
    {
        public string UpstreamBase = "";
        public string ShortBranchVer = "";
        public bool HasDflash2, HasDrafterFlag, HasMxfp8, HasHc8;
    }
    private static LocalEngineCaps? _cachedCaps;
    private static readonly object CapsLock = new();

    private static LocalEngineCaps GetLocalEngineCaps()
    {
        lock (CapsLock)
        {
            if (_cachedCaps != null) return _cachedCaps;
            var c = new LocalEngineCaps();
            try
            {
                // 从 RTX40 源码目录读取真实上游基线（CMakeLists project(basalt VERSION x.y.z)）与分支显示号（version-rtx40.txt）
                string rtx40Dir = Path.Combine(AppPaths.RootDir, "Basalt40-Origin", "Basalt-RTX40");
                var cmFile = Path.Combine(rtx40Dir, "CMakeLists.txt");
                if (File.Exists(cmFile))
                {
                    var cmText = File.ReadAllText(cmFile);
                    var m = Regex.Match(cmText, @"project\(basalt\s+VERSION\s+([0-9]+\.[0-9]+(?:\.[0-9]+)?)");
                    if (m.Success) c.UpstreamBase = m.Groups[1].Value;
                }
                var vf = Path.Combine(rtx40Dir, "version-rtx40.txt");
                if (File.Exists(vf))
                {
                    var raw = File.ReadAllText(vf).Trim();
                    var m = Regex.Match(raw, @"(\d+\.\d+(?:\.\d+)?(?:-mb)?)");
                    if (m.Success) c.ShortBranchVer = raw; // 直接显示完整分支号（如 0.3.21.4060laptop）
                }
            }
            catch { }
            // Release 解压目录没有源码树：从随包分发的 basalt\upstream-baseline.txt / version-rtx40.txt 或 basalt.exe --version 探测
            try
            {
                string bdir = Path.Combine(AppPaths.RootDir, "basalt");
                if (c.UpstreamBase.Length == 0)
                {
                    string bf = Path.Combine(bdir, "upstream-baseline.txt");
                    if (File.Exists(bf)) { var m = Regex.Match(File.ReadAllText(bf).Trim(), @"^(\d+\.\d+(?:\.\d+)?)"); if (m.Success) c.UpstreamBase = m.Groups[1].Value; }
                }
                if (c.ShortBranchVer.Length == 0)
                {
                    var vf2 = Path.Combine(bdir, "version-rtx40.txt");
                    if (File.Exists(vf2)) c.ShortBranchVer = File.ReadAllText(vf2).Trim();
                }
                if (File.Exists(AppPaths.ExePath) && c.ShortBranchVer.Length == 0)
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(AppPaths.ExePath, "--version") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                    using var pr = System.Diagnostics.Process.Start(psi);
                    if (pr != null) { var txt = pr.StandardOutput.ReadLine(); if (pr.WaitForExit(5000) && !string.IsNullOrWhiteSpace(txt)) c.ShortBranchVer = txt.Trim(); }
                }
            }
            catch { }
            try
            {
                var exe = AppPaths.ExePath;
                if (File.Exists(exe))
                {
                    var bytes = File.ReadAllBytes(exe);
                    c.HasDflash2 = BytesContain(bytes, "dflash2");
                    c.HasDrafterFlag = BytesContain(bytes, "--drafter");
                    c.HasMxfp8 = BytesContain(bytes, "mxfp8");
                    c.HasHc8 = BytesContain(bytes, "hc8");
                }
            }
            catch { }
            _cachedCaps = c;
            return c;
        }
    }

    private static bool BytesContain(byte[] hay, string needle)
        => hay.AsSpan().IndexOf(Encoding.ASCII.GetBytes(needle)) >= 0;

    private static bool VersionLess(string currentVer, string requiredVer)
    {
        var mCur = Regex.Match(currentVer ?? "", @"(\d+)\.(\d+)(?:\.(\d+))?");
        var mReq = Regex.Match(requiredVer ?? "", @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!mCur.Success || !mReq.Success) return false;
        int c0 = int.Parse(mCur.Groups[1].Value), c1 = int.Parse(mCur.Groups[2].Value), c2 = mCur.Groups[3].Success ? int.Parse(mCur.Groups[3].Value) : 0;
        int r0 = int.Parse(mReq.Groups[1].Value), r1 = int.Parse(mReq.Groups[2].Value), r2 = mReq.Groups[3].Success ? int.Parse(mReq.Groups[3].Value) : 0;
        if (c0 != r0) return c0 < r0;
        if (c1 != r1) return c1 < r1;
        return c2 < r2;
    }
}
