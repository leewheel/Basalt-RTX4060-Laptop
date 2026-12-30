# Basalt-RTX40 本地部署说明（RTX 4060 Laptop 8GB · v0.4.7-mb + 桌面控制台）

本目录部署了 **Basalt-RTX40 v0.4.7-mb**（`marcellobarile/Basalt-RTX40` 维护的 Ada `sm_89` 适配分支，原生支持 RTX 4060 Laptop GPU），主力模型为破限（uncensored / abliterated）模型 **Qwen4-35B-A3B-Unbound v1.4**，另配 **Swift-Qwen4-35B-A3B-Heretic** 作为第二配置。
2026-12-28 新增 **Basalt 桌面**（WPF + WebView2 图形界面），带「模型」页可以在线浏览模型、阅读介绍并直接下载 `.basalt` 权重包。

## 本机配置与适配要点

| 项目 | 本机情况 | 部署选择 |
|---|---|---|
| GPU | NVIDIA GeForce RTX 4060 Laptop GPU, 8 GB VRAM | Basalt-RTX40 社区版（官方 Basalt 只支持 Blackwell，本机是 Ada `sm_89`） |
| 内存 | 96 GB | `resident-experts: true` + `ple-io: ram`，把 GPU 放不下的专家权重和约 10.7 GB 的 n-gram 表都放在内存里，避免读盘 |
| CPU | Intel i9-14900HX (24 核 / 32 线程) | `pool-workers` 保持自动（混合核自动选择） |
| 系统 | Windows 11 x64 | Windows 构建 + CUDA 13.3 运行库（已复制到 `basalt/bin`） |
| 显存策略 | 8 GB 显存，桌面占用约 0.4 GB | `kv: nvfp4`（比 int8 再省一点 KV 显存，速度同级），`max-context: 262144`（社区 8 GB 甜点值，KV 弹性增长、不用不占显存），`vram-reserve-mib: 700`（Windows 最低安全值） |
| 模型 | 必须破限 | **Qwen4-35B-A3B-Unbound-NVFP4.basalt (v1.4)**，约 34.38 GB，nokeepai 发布的无审查/abliterated 版本，含视觉塔、MTP 与 DFlash 2 推测解码 |
| 图像输入 | Qwen4 多模态 | `vision: dynamic`（按需借用专家缓存槽，不常驻显存；不需要可在配置里改成 `off`） |

## 目录结构

```
D:\0.Basalt\
├─ BasaltDesktop\                 桌面图形界面（WPF + WebView2）源码工程
│  ├─ app\BasaltDesktop.exe       发布的单文件程序（直接双击运行）
│  └─ app\data\                   运行数据：settings.json / conversations.json / 模型卡缓存 / webview2
├─ basalt\                        Basalt-RTX40 v0.4.7-mb（社区版 Windows x64 发行包 + .venv + CUDA DLL）
│  ├─ bin\basalt.exe              引擎主程序
│  └─ docs\models\                模型目录 models.json 与各模型官方技术指南
├─ models\                        模型权重目录（下载的 .basalt 文件也放这里）
│  ├─ unbound-1.4\                Qwen4-35B-A3B-Unbound-NVFP4.basalt
│  └─ swift-heretic\              Swift-Qwen4-35B-A3B-Heretic.basalt
├─ basalt_config.json             主力配置（alias `unbound`，端口 8090）
├─ basalt_config_swift.json       第二配置（alias `swift`，端口 8090，注意同一时间只能跑一个）
├─ api_key.txt                    API 密钥（Bearer）
├─ start_basalt.bat / start_basalt_swift.bat / Stop.bat   批处理启动/停止脚本
└─ README-部署说明.md
```

## 启动方式

### 方式一：桌面控制台（推荐）

双击 `D:\0.Basalt\BasaltDesktop\app\BasaltDesktop.exe`（可自行发送快捷方式到桌面）。

- 程序启动后会先探测本机 `127.0.0.1:8090`：已有外部引擎在跑就直接接管；没有就按当前配置自动启动引擎（设置里可关闭）。
- 关闭窗口默认最小化到系统托盘，引擎继续工作；托盘右键「退出」才会真正退出（并停止由桌面程序启动的引擎）。
- 界面顶部显示引擎版本、端口、显存占用与实时解码速度；左下角状态卡可一键启动/停止/重启引擎。

左侧 6 个页面：

| 页面 | 功能 |
|---|---|
| 对话 | 多会话聊天：流式输出、可折叠「思考过程」、Markdown（标题/列表/代码块/表格）、温度 / top-p / 最大长度 / 系统提示词、token 与 tok/s 统计、停止生成 |
| 模型 | **模型商店**：左侧模型目录（可搜索、可在线刷新），右侧中文介绍、规格标签、可下载量化包列表 + 进度/暂停/继续/取消/删除；下方是「Hugging Face 模型卡」与「Basalt 官方指南」两个文档标签页 |
| 控制台 | 内嵌引擎自带 Web 控制台（自动免登录、中文化） |
| 引擎 | 运行状态、6 个资源卡片（GPU/显存/温度/内存/速度/KV）、最近请求表、启动/重启/停止、切换配置 |
| 日志 | 引擎日志（外部引擎时轮询 `/api/logs`）、复制/打开日志文件/清空 |
| 设置 | 自动启动引擎、退出时停止引擎、关闭到托盘、默认深度思考；**模型下载源与网络代理**；路径与关于 |

### 方式二：批处理 / Web 控制台

双击 `start_basalt.bat`（或 `start_basalt_swift.bat`），看到 `/health` 返回 `"loaded": true` 后即可使用：

- Web 控制台：http://127.0.0.1:8090/
- 健康检查：http://127.0.0.1:8090/health
- OpenAI 兼容接口：`http://127.0.0.1:8090/v1/chat/completions`（模型名 `unbound` / `swift`）
- Anthropic 兼容接口：`http://127.0.0.1:8090/v1/messages`

## 模型下载（「模型」页）

1. 左侧列出模型目录（14 个模型，来源 `basalt\docs\models\models.json`；点「刷新目录」会从 `FahadAlAlawi/Basalt-RTX40` 仓库在线拉取最新 `models.json` 并缓存到 `data\models-online.json`）。
2. 每个模型都有中文简介、规格（架构 / 上下文 / 输入模态 / 多卡 / 专家驻留 / 推荐 `--kv` 与上下文 / 包数量）、核心亮点和本机适配提示；本地已有该模型的包会显示「✓ 已下载」，正在用的配置会显示「★ 当前配置在用」。
3. 「模型文件」列出全部可下载的 `.basalt` 包（官方面包 + 社区补充包，例如 Qwen4 的 5 档 STQ、Muse Glimmer 的 IQ3_S / 无审查版），大小来自 Hugging Face 仓库的真实文件列表。每行都有 **下载 / 暂停 / 继续 / 取消 / 删除 / 打开位置** 按钮。
4. 「详细介绍」下方可切换查看：**Hugging Face 模型卡**（自动抓取并缓存到 `data\model-cards\`，已清洗徽章图片与 HTML）和 **Basalt 官方指南**（本地 `basalt\docs\models\*.md`）。
5. 下载行为：
   - 12 段并行 HTTP Range 下载，自动重试；文件先按总大小预分配，再并发写入不同区段；
   - 断点状态保存在同目录的 `<文件名>.download.json` 边车文件（每秒落盘），暂停 / 关闭程序 / 断电后重新打开都能「继续」；续传只补未完成的分段（实测暂停后重启恢复、续传成功，最终文件 SHA-256 与 Hugging Face 仓库一致）；
   - 可以同时下载多个模型（每个任务独立并发，任务面板汇总总速度）；
   - 取消会弹确认框，确认后删除已下载的部分数据并移除任务；
   - 开始前会检查目标盘剩余空间，空间不足会提示确认；
   - 完成后托盘会弹出气泡通知，列表徽章变为「✓ 已下载」。
6. 下载位置：`models\<HF 仓库名>\<文件名>`。下载完成后要启用它：把 `basalt_config*.json` 中 `models[0].model` 改成相对路径（例如 `models/Qwen3.8-27B-Basalt/Qwen3.8-27B-QUASAR-NVFP4.basalt`），再到「引擎」页点「重启引擎」。
7. 下载源与代理（「设置」页 → 模型下载卡片）：
   - 下载源：`自动（huggingface.co → hf-mirror.com）`（默认，官方源失败自动回退国内镜像）/ `仅 huggingface.co` / `仅 hf-mirror.com`；
   - 网络代理：留空 = 跟随 Windows 系统代理；也可以填 `http://127.0.0.1:7897` 这样的地址（回车或失焦即生效）。聊天和引擎接口始终直连 `127.0.0.1`，不走代理。

> 提示：8 GB 显存的 RTX 4060 Laptop 适合的包：Qwen4-35B-A3B NVFP4 32 GiB（当前主力）、Qwen4 STQ 2.0/2.5bpw（22.8 / 24.7 GiB）、Muse Glimmer IQ3_S（13.4 / 15.0 GiB）、Gemma 4 12B（13.4 GiB）、Inkling 2 Mini（18.3 GiB）、Qwen3.8-27B（19.7 GiB）；DeepSeek-V4.1-Flash、Hy4-flash、ERNIE-5.5-Flash、Mistral-5-Nano、Qwen3.8-Flash-Next 等 55–511 GB 的巨型包本机不适用。

## 关键配置说明（`basalt_config.json`）

- `model`: `models/unbound-1.4/Qwen4-35B-A3B-Unbound-NVFP4.basalt`（相对配置文件路径）
- `kv: nvfp4`: 比 int8 再省一点 KV 显存，把更多显存留给专家缓存（长上下文时尤其有用）
- `max-context: 262144`: 社区在 8 GB 卡上实测的甜点值（elastic KV 只在对话变长时按需占用显存）；不建议在 8 GB 上开到 400K
- `vision: dynamic`: 支持图片/视频输入，显存空闲时才临时借用缓存槽；纯文本可改 `off` 换取更稳定的显存余量
- `resident-experts: true` + `ple-io: ram`: 96 GB 内存机器上的最优选择（专家与 n-gram 全在内存，不读 SSD）
- `vram-reserve-mib: 700`: Windows/WSL2 上 Qwen4 的最低安全保留（v0.3.18 修复了低保留导致解码崩溃的问题）
- `ram-reserve-mib: 4096`: 给系统留 4 GB 空闲内存
- 单槽位（未设置 `max-running`）：单卡专家部分在内存时并发收益为负，保持默认 1 最佳

## 如果加载失败或显存不足

1. 关闭占用显存的程序（浏览器硬件加速、游戏、其它 AI 工具），确认 `nvidia-smi` 中空闲显存约 7.5 GB。
2. 把 `max-context` 降到 `32768`，把 `vision` 改为 `off`，再启动。
3. 若提示 commit（提交内存）不足：Windows 把页锁定内存计入提交内存，可在“系统属性 → 高级 → 性能 → 虚拟内存”把页面文件调大（例如 32–64 GB）。
4. 查看引擎日志：桌面程序「日志」页；或 `%USERPROFILE%\.cache\basalt\<模型ID>\engine.log`（启动时控制台会打印 `engine log: 路径`）。
5. 如果长时间思考或加载卡住，可将注册表 `HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\TdrDelay` 保持为 10 或更高（当前已是 10）。
6. 桌面程序异常时看 `BasaltDesktop\app\data\error.log`；桌面程序设置与对话记录在 `BasaltDesktop\app\data\settings.json`、`conversations.json`（可直接删除重置）。

## 版本记录

- **v0.4.7-mb（2026-12-30）**：从 `marcellobarile/Basalt-RTX40` 合并最新发行包 `Basalt-RTX40-v0.4.7-mb`（`basalt-rtx40-v0.4.7-mb-windows-x64.zip`，SHA-256 `4683d525…fa00b` 校验通过），跨过 `v0.4.0-mb.1 / v0.4.2-mb / v0.4.6-mb / v0.4.7-mb` 共 77 个上游提交。替换前确认本地相对 v0.3.20 仅有 `uv.lock` 与 bin 下 3 个 CUDA 13 DLL 的差异，无自定义代码；已备份旧版到 `basalt.bak-v0.3.20\`，保留 `.venv` 与 CUDA DLL，合并 427 个文件哈希全部一致；`pyproject.toml` 未变，无需 `uv sync`。三条现有配置 `config check` 均 exit 0；经 GUI 启动加载 Swift-Qwen4-35B-A3B-LiberShift 成功（`/health` loaded=true，ctx=262144），`/v1/models`、`/metrics`（新增 `short_read` 段）、`/v1/chat/completions` 实测正常，新版 Web 控制台（双主题、v0.4.7-mb）在桌面「控制台」页正常渲染。
- **v0.3.18 → v0.3.20（2026-12-28）**：更新 `basalt\` 引擎发行包（新增 `jsonschema==4.26.0` 依赖并已 `uv sync`），保留原有 CUDA 13 DLL 与 `.venv`；旧版备份在 `basalt.bak-v0.3.18\`。更新后 `/health`、`/v1/models`、`/metrics`、`/api/logs`、流式对话均验证正常（解码约 75–94 tok/s）。
- **桌面控制台 1.0.0（2026-12-28）**：新增 `BasaltDesktop\`（WPF net8.0 + WebView2），实现对话 / 模型（含模型下载）/ 控制台 / 引擎 / 日志 / 设置 6 个页面。已实测：对话流式输出与 Markdown 渲染、模型目录在线刷新、包大小在线获取、12 段并发下载、暂停 / 继续 / 进程重启后断点恢复、取消（确认框 + 清理残留）、已下载模型 SHA-256 校验、下载源切换与代理设置、日志页远程日志。

## 本次更新实测记录（2026-12-28）

- 引擎：`basalt.exe serve --config basalt_config.json --api-key-file api_key.txt`，`/health` 返回 `loaded=true, model=unbound, max_context=262144, images=true`；流式对话解码 75–94 tok/s（Qwen4-35B-A3B-Unbound-NVFP4，8 GB 显存）。
- 下载：通过桌面程序下载 Gemma 4 12B（`models\Gemma-4-Basalt\Gemma-4-12B-it-F8.basalt`，14,386,134,288 字节），中途暂停 / 重启程序 / 继续，最终完成并校验 SHA-256 = `d6d9f4bcf403670d2de631fb151ddc48d4d4dc3308c34c98248938675188d2b8`，与 Hugging Face 仓库一致；速度约 7–20 MB/s（12 段并发，系统代理）。

## 模型来源与校验

- 主力模型仓库：`nokeepai/Qwen4-35B-A3B-Unbound-Basalt`，tag `v1.4`；文件 `Qwen4-35B-A3B-Unbound-NVFP4.basalt`（34,384,265,959 字节），SHA-256 `5cbfb2aba314fc95888a42e55f51942cabee3f11578f1cbbf7d2b26c0bf7f6ec`
- 引擎：`marcellobarile/Basalt-RTX40`（fork，自 v0.4.0-mb.1 起独立发版），release `Basalt-RTX40-v0.4.7-mb`（`bin\basalt.exe --version` 输出 `Basalt-RTX40-v0.4.7-mb`，commit `57793b3f5c`）；旧版来自 `FahadAlAlawi/Basalt-RTX40` 的 `v0.3.20`
- 模型目录：`basalt\docs\models\models.json`（14 个模型，官方仓库持续更新）

> 提示：Unbound / Heretic / Uncensored 等属于破限模型，可能输出敏感或有害内容，请自行评估使用场景。

## 模型页更新（2026-12-28 晚）

- **本机已安装模型**：启动时扫描 `models\` 下全部 `*.basalt`，目录未单独收录的社区模型（如 `swift-heretic\Swift-Qwen4-35B-A3B-Heretic.basalt`、`unbound-1.4\Qwen4-35B-A3B-Unbound-NVFP4.basalt`）置顶显示，并标注「★ 当前配置在用 / 配置 xxx 引用」。
- **本机适配评估（科学建议）**：`Services\ModelAdvisor.cs` 读取显卡显存、内存、D 盘剩余与显存带宽，对每个量化包给出「能不能跑（全量进显存 / 专家驻留内存 / 内存很紧 / 超内存 / 磁盘不足）、预计 tok/s 区间、量化质量档、提示」，并挑出综合首选；速度以本机实测 Qwen4-35B-A3B-NVFP4 75–94 tok/s 标定。点击任意一行或右侧「适配建议」展开内联评估。
- **Qwen4 35B A3B 社区家族收全**：通过 Hugging Face `filter=basalt` 检索 51 个 Swift / Unbound 相关仓库并逐个核对文件树，Qwen4 页现共 67 个可下载包，按分组展示：
  - 官方 2 档（NVFP4 32.02 GiB、MXFP8 57.62 GiB）
  - STQ 社区量化 5 档（22.8–30.3 GiB）
  - Unbound 家族 21 档：nokeepai 原作 4 档 + sandpies 校准 3、KokoAdvice PLE-BF16 1、tuhoiisa Mako-Pro ThinkingCap 2、loetmacht 1、L3Digital 2、ajgazin 2、BaireDon 2、Cloudy-Boom 1、jdmsadfS 1、ncls-p EXL3 1、SiriusFW 1
  - Swift 家族 39 档：ukisai 原版 2、johnlockejrr Heretic 1、CreeJee 多语言修复 3 仓库 × 5、KokoAdvice SSR 1、loetmacht 1、geoffsym（OS-Software）2、akumaburn LiberShift 2、alruma 1、Baisyu 1、bleachht 3、dmitryko 1、fritskarl 1、NumaroQ 5、troed 1、ubm 2
  - 去重 / 排除：同文件社区镜像（Hunterx、sososo12345、FahadAlAlawi、geoffsym/ukisai、knosence）只保留原始仓库；ZeroYeanyi / kpetzr / Malte-Code 无 `.basalt` 文件、JRamirez-UAB 两包需额外 41 GB 外部 PLE 表与引擎补丁、Swiftfly2 属另一条微调线，均未列入。
- **下载器**：支持仓库子目录路径（如 `bleachht` 仓库的 `IQ3_S/xxx.basalt` 等，下载链接按路径分段转义）。
## 模型页更新（2026-12-28 晚 · 二）：其他模型社区包收全 + 发布时间

- **其余 12 个模型的社区包全部收录**：用 Hugging Face `filter=basalt` 对全部 821 个仓库做了文件树核对（371 个仓库确实含 `.basalt`，共 506 个文件），把与目录模型对应、非官方目录已有的社区量化 / 微调包去重后写进 `BasaltDesktop\Services\ModelCatalog.Community.g.cs`（`MergeCommunityExtras`，自动生成，生成脚本 `D:\tmp\advisor-test\gen-community.ps1`）。Qwen4 保持此前认可的 67 包不变。各页可下载包数（官方 + 社区）：Qwen3.8 Flash-Next 43、DeepSeek V4.1 Flash 48、Qwen3.8 27B 16、Qwen3.6 35B A3B 1（无社区包）、Hy4-flash 7、Inkling 2 Mini 23、ERNIE 5.5 Flash 4、Gemma 4 26B A4B 18、Gemma 4 31B 10、Gemma 4 12B 7、GLM-5.3-Flash 4、Mistral 5 Nano 2、Muse Glimmer 1.5 29。
- **按家族分组**：官方包一组；社区包再接「STQ 社区量化 / 去审查·无审查微调家族 / 社区量化档·同款基座模型 / 其他社区微调衍生」分组标题（带包数 chip 与说明），每组内包可逐档展开适配建议。
- **量化识别规则扩充**：`ModelAdvisor.ParseQuant` 新增 FITQ2 正则、GSQ-RCO-Coder、Q2_K_XL / Q2_K / Q3_K / Q4_K_S / Q5_1、IQ3XXS / IQ2XXS / IQ1M、混合精度 HYBRID-25L-*、Gyro-S/M、STQ 兜底、UBTree / QUATt、QuantWise、Abliterated / Unbound 分卷等规则；仍无法判断的 4 个包如实显示「量化格式未标注 · 按 4 bit 级估算」。
- **显示发布时间**：`Services\ModelCatalog.Dates.g.cs`（自动生成，脚本 `D:\tmp\advisor-test\gen-dates2.ps1`，数据来自 Hugging Face API `createdAt` / `lastModified`，189 个仓库）为每个下载包副标题追加「发布 yyyy-MM-dd · 更新 yyyy-MM-dd」，左侧模型列表与详情页标题也显示官方仓库发布日期；本机已安装社区模型页的来源仓库同样显示日期。
- **验证**：发布 `app\BasaltDesktop.exe`（2026-12-28 20:05）后逐页点选 14 个模型，所有包行 100% 带发布日期，分组标题正常，无崩溃。

## 引擎页更新（2026-12-29）：已下载模型自动出现在「模型配置」下拉

- `AppPaths.DiscoverUnconfiguredModels` 扫描 `models\` 下所有下载完整的 `.basalt`（带 `.download.json` 边车的视为未下完），列出还没有任何 `basalt_config*.json` 引用的模型。
- 引擎页「模型配置」按钮菜单：真实配置之后追加「已下载 · 尚未配置的模型（N）」，每条「＋ 使用 <alias> · <文件>」点击即生成最小配置 `basalt_config_<alias>.json`（只含 model / alias / server 端口，KV 等模型相关项交给引擎默认，已用 `basalt.exe config check` 验证通过）并切换过去；菜单最下方「↻ 刷新配置与模型列表」重新扫描并重开菜单；切换到引擎页或下载完成时也会自动重扫。
- 模型页里「没有配置引用它」的提示同步改为引导到「引擎」页「模型配置 → ＋ 使用 …」。

## 引擎页 & 设置页更新（2026-12-29）：API 接入卡片显示 API Key 并可一键复制

- 引擎页新增「API 接入」卡片：接口地址 `http://127.0.0.1:<端口>/v1`、完整 API Key（从 `api_key.txt` 读取，等宽字体显示，未设置时提示无密钥模式）、OpenAI/Anthropic 兼容端点与请求头说明；按钮「复制地址」「复制 Key」「复制 curl 示例（OpenAI）」「复制 地址 + Key」，复制后给出「已复制 ✓」反馈。引擎就绪时右上角显示「密钥校验已开启 / 无密钥模式」。
- 设置页「API 密钥」一行改为显示完整 Key（不再打码），并增加「复制 Key」按钮。

## 引擎上游更新（2026-12-30）：合并 marcellobarile/Basalt-RTX40 v0.4.7-mb

来源：`https://github.com/marcellobarile/Basalt-RTX40`（FahadAlAlawi 仓库最新仍为 v0.3.20；本 fork 自 2026-12-28 起发布 `v0.4.0-mb.1 → v0.4.2-mb → v0.4.6-mb → v0.4.7-mb`，跨越 77 个提交，全部已随发行包合入）。

- **Web 控制台重设计（Ada Lithograph Web Console）**：`serve/web` 双主题（浅色默认 / 深色）、顶部模型切换与实时指标、请求/统计/槽位/硬件/日志标签页、分享卡片、i18n，新增 `tools/test_web_theme.cjs` 测试；新版控制台已在桌面「控制台」页实测。
- **自适应短读遥测（Adaptive short-read telemetry）**：新增 SREAD 协议、`--short-read auto|N`、自适应后缀复制与 short-read cutoff；`/metrics` 新增 `short_read` 段与 `basalt_short_read_*` Prometheus 指标；本机默认 `short_read: 64`。
- **性能优化**：
  - `f41047ca2`（fork #1）`sm_89` Qwen4-35B-A3B GPU 解码路径：16 字节 `cp.async.cg.L2::cache_hint` 2 级 MXFP8 MoE tile + 100 KB SMEM carveout、`mid_chain_ada`、`skip_quant`、`hc_fused_a3b` 等（正是本机 Qwen4 35B A3B 的架构）。
  - `ac427067d` 混合 CPU MXFP8 expert miss 调度优化（pool.cpp，+0.3~0.8% 吞吐，bit-exact）。
  - `6ef6fb515` CPU MoE 内存优化：共享 MXFP8 激活预处理、1 KB L1 tile、多专家 `CpuWarm`（最多 4 专家/16 MiB）、AVX2 稀疏 `W_down` 寄存器分块——本机 `resident-experts` 用内存跑 CPU 专家，直接受益。
- **合入上游 FahadAlAlawi v0.3.21 及后续 PR**：Ada int8 MXFP8/MXFP4、core VMM、Muse Glimmer（PR #133/#134，含 Ada 2a STQ prompt GEMM 优化）、Mistral 5、NVFP4 decode/prefill（PR #123/#124，来自 goodbadwolf）、ds41 peer slots VMM（PR #126）、Muse sampled drafts / tool tags（PR #129/#130）、spec 推测解码改进。
- **修复**：surrogate 安全（#5186）、进程退出互斥（#5163）、多会话槽位（#5145）、Mistral preserve_reasoning（#5130）、Qwen4 空工具参数（#5125）、Windows 启动诊断（#4961）、Ada ≤64 SM CUDA 修复、PLE 导入 `--ple-gguf`、Philox 计数器、museglimmer prompt 分支与多项修复。
- **发行与安装**：新增 `install.ps1` / `Install-Basalt.bat` / `uninstall.ps1` / `Uninstall-Basalt.bat` 与文档（install.md、release-manifest.md、minisign 签名 `release.json.minisig`）；README 重构。本机沿用原目录手工替换，未运行安装脚本，新增脚本仅随包放入 `basalt\` 备用。
- **未做的可选事项**：桌面 GUI「模型」页在线刷新模型目录仍抓 `FahadAlAlawi/Basalt-RTX40` 的 `models.json`；如需改为 marcellobarile fork 的目录可再调整。

## 桌面 GUI 更新（2026-12-30）：6 套整体配色主题 + 「近 2 天更新」模型栏

### 6 套配色主题（位置：「设置」→「外观主题」）
- 提供 6 套完整主题：**极夜橙**（默认）、**深海蓝**、**极光紫**、**翡翠绿**、**赤霞红**、**晨曦白**（浅色暖纸）。
- 选择后立即生效并持久化到 `BasaltDesktop\app\data\settings.json`（`ThemeId`）。切换时会用新调色板重建主窗口及全部页面资源，所有卡片、侧边栏、输入框、按钮、开关、聊天气泡、表格与代码块统一换色；不中断后台 Basalt 引擎进程。
- 内嵌 Web 控制台同步注入当前主题的 CSS 变量与 `color-scheme`，并在桌面内嵌视图隐藏 Web 控制台自带的「浅色 / 深色」切换按钮（外部浏览器直接访问 `http://127.0.0.1:8090/` 的页面文件未改动）。
- 已逐套启动及连续切换实测 6 套主题，并验证深海蓝 / 晨曦白下内嵌 Web 控制台的文字与背景可读性。

### 「模型」页新增「近 2 天更新」栏
- 位置：「模型」→ 搜索框下方「全部模型 / 近 2 天更新」。
- 数据来源：Hugging Face 最近 **滚动 48 小时**内有提交的 Basalt 相关仓库（按 `lastModified` 倒序，支持官方源失败自动回退 `hf-mirror.com`）。
- 严格核验：拉取候选仓库文件树 `api/models/{repo}/tree/main?recursive=true`，**只保留真实包含 `.basalt` 权重文件的仓库**，剔除只打 `basalt` 标签却没有权重的仓库。实测首轮 154 个候选中核验出 96 个真实权重仓库。
- 区分「48 小时内新建仓库」和「近 48 小时更新的既有仓库」，明确提示 HF `lastModified` 可能只是 README/配置变更，不一定代表权重更新或新模型首发。
- 每个仓库生成详细中文介绍（作者、首次创建/最后更新时间、多久前更新、下载/点赞、标签、同系列基座与模态、新量化格式 MORAX/STQ/Trellis/FITQ 兼容提醒、权重体积范围、8GB 显存 + 96GB 内存建议），下方提供真实 `.basalt` 下载行、逐文件「本机适配评估 / 预计速度 / 量化质量」以及原始 HF 模型卡。
- 支持搜索仓库名/介绍/标签；缓存保存在 `BasaltDesktop\app\data\recent-models.json`，20 分钟内优先展示缓存，点「刷新近期」强制重新抓取并核验。抓取失败时明确标注回退缓存，不冒充实时结果。

## 桌面 GUI 更新（2026-12-30 补充）：对比当前运行模型 + 权重来源标签修正

- 「模型」详情页在介绍卡和「本机适配评估」之间新增「对比当前运行模型：更强还是更弱」卡片：
  - 自动读取当前引擎 `/health` 与当前生效配置，基准包括当前模型、量化位宽（当前 MXFP8 等效约 8.2 bit）、配置文件实际上下文（当前为 262,144，区别于基座原生 1,048,576）与输入模态。
  - 给出明确结论徽标（比当前强 / 略强于当前 / 互有胜负 / 与当前大致相当 / 略弱于当前 / 比当前弱 / 当前机器跑不动 · 不如当前 / 当前正在使用）和一句话结论，并列出能力规模、量化精度、本机预计速度、权重体积与内存压力、上下文与输入模态五方面依据；不伪造 benchmark 分数，速度标明为本机带宽模型估算。
  - 每个 `.basalt` 权重档的建议区新增「相对当前」一行，说明相对当前模型的量化精度变化、预计速度差异与取舍；当前权重文件本身直接说明“即为当前基准，不存在强弱差异”。
  - 引擎换模型、切换配置或模型加载状态变化时自动刷新对比基准。
- 权重来源标签修正：彻底移除误写的「官方面包」，并按真实来源分为三类：
  - 内置模型目录主列表中的包：`官方目录收录`（仅表示被 Basalt 目录收录，不代表上传者是官方组织；若映射到社区仓库仍如实显示仓库名）。
  - 社区微调/社区补充权重（Extras）：`社区补充收录`。
  - 「近 2 天更新」在线抓取到的社区仓库文件：`HF 仓库实测文件`（不冒充官方目录收录）。
- 量化识别补充 MORAX 标签展示与等效位宽估算；近 2 天超长简介按语义分段并尽量继承同基座参数规模。
- 验证：在隔离测试副本中断言当前模型上下文 262,144、自身权重对比文案、349 GiB 超大模型「当前机器跑不动 · 不如当前」与「HF 仓库实测文件」标签全部通过后部署正式 `app\BasaltDesktop.exe`；部署过程不重启后台 Basalt 引擎，主题保持极光紫。

## 桌面 GUI 修复（2026-12-30）：对话占位提示与空回复问题

- 对话输入框与模型搜索框提示文字：原先仅依赖 `TextChanged` 且仅按 `Text` 是否为空判断，中文输入法组合态/焦点切换时提示层可能叠在输入内容上。现改为输入框聚焦或进入文本组合输入时立即隐藏，仅在“内容为空且失去焦点”时恢复显示；拼音未上屏时按 Enter 交给输入法选字，不触发发送。
- 聊天“回复卡片空白、只显示用时 0.0s”：存档记录显示当时三次请求在 0.008~0.03s 内以 HTTP 成功状态结束、收到 0 token、无 finish_reason，客户端把空流/非 data 响应静默当成正常空回复。
- `BasaltApi.StreamChatAsync` 加固：流式请求显式发送 `Connection: close`、`Accept: text/event-stream`（避免 HTTP/1.1 池化连接对接 HTTP/1.0 响应流提前 EOF）；若服务端返回 `application/json` 普通 JSON 而非 SSE，自动解析 `choices[].message`/`delta` 或 `error.message`；SSE 循环同时捕获混入的非标准错误 JSON 行；若流结束且正文、思考、completion_tokens、finish_reason 全部为空，返回带行数、data 事件数、`[DONE]` 状态和现场片段的明确错误提示。兼容 `content` 为文本分片数组的格式。
- `MessageView.RefreshFinal`：正文为空时不再留一张空白卡片，显示“只有思考内容请展开思考过程”或具体结束原因说明。
- 验证：隔离副本与正式窗口均通过真实流式收发，多轮上下文正常，正文、思考折叠和 token/耗时统计完整显示。

---

## 上游合并与 `leewheel` 品牌改名（2026-12-30 晚间）

- **品牌名称**：项目名统一为 `leewheel-RTX4060Laptop`（`BasaltServer.BrandName` 常量）。
  - 桌面 GUI 右上角徽标固定显示 **`leewheel-RTX4060Laptop · :8090`**，不拼引擎 `--version` 串；悬浮提示显示项目名与引擎版本，监控页显示 `leewheel-RTX4060Laptop · 引擎 v0.4.7-mb · 端口 ...`，设置页显示 `项目：leewheel-RTX4060Laptop · 引擎版本：...`。
  - 引擎自身 `--version` 输出为 `leewheel-v0.4.7-mb`（仅作引擎内部版本标识，GUI 通过 `FormatEngineVersion` 提取出 `v0.4.7-mb` 作为引擎版本号展示）。侧边栏 `BASALT` 标识与 HF 模型仓库名保留。
- **合并路线与实测排除过程**：
  - 当前运行引擎属 `marcellobarile/Basalt-RTX40` 分支线（`v0.4.7-mb` = `57793b3f5`）。
  - `marcello` 在 `v0.4.7-mb` 之后唯一新提交为 `cd4bb5b7f feat: inspect reasoning and token probabilities in Chat and Requests`（为 Web 控制台 Chat/Requests 增加思考过程与 token 概率分布查看器，纯 Python `serve/` 与 Web 前端，零 C++/CUDA 改动）。已合入并在 API 实测 `logprobs` 正常返回 token 概率。
  - 同时评估了 `FahadAlAlawi` 上游 `main`（0.12.0 代码线，wave1/wave2/wave3 PR #145–#147）与 marcello 线差异（双向分叉：上游独有 846+ 提交、marcello 独有 44 提交、预演合并约 80 个核心文件冲突）。本机实机编译 `d0ace0743`（含 wave3）后发现 Qwen4exp 推理严重回归：同一模型文件与同一组英文 token ID 下，原生二进制贪心输出全为 token 24（字符 `9`），而旧 `v0.4.7-mb` 正常输出 Paris；排除 `spec=0`、`kv=fp16`、`resident-experts=false` 均无效。因此**不采用 0.12.0 主线作为运行引擎**（保留实验分支 `test-leewheel-0.12.0-wave3` 供后续上游修复后参考）。
- **最终落地代码**：
  - 源码仓 `D:\0.Basalt\Basalt40-Origin\Basalt-RTX40`：当前分支 `leewheel`（基线 `marcello/main` = `cd4bb5b7f` + 本地品牌提交 `d9176115f`），本地 `main` 保持跟踪 `origin/main`（未推送 GitHub，推送由用户在 GitHub Desktop 自行确认）。
  - 运行目录 `D:\0.Basalt\basalt`：`serve`、`tools`、`data`、`docs` 已与新源码树精确同步；`bin` 为新编译 exe（保留 cuBLAS/cuDART DLL）；原 `.venv` 与 `pyproject.toml`/`uv.lock` 完全匹配未重建。
- **回滚备份**：升级前的完整旧运行目录保留在 `D:\0.Basalt\basalt.bak-v0.4.7-mb`（另有更早的 `basalt.bak-v0.3.20` 未动）。
- **验收记录**：
  - `config check` 主力配置退出码 0；`/health` 返回 `loaded=true, model=Swift-Qwen4-35B-A3B-LiberShift, max_context=262144`。
  - API 非流式中文回复“我是千问……2 + 3 = **5**”（`finish=stop`）；流式 SSE 回复“在的”。
  - 正式 GUI 实发“只回复两个字：在的”，窗口正常显示回复“在的”、思考过程与 token 统计，徽标 `leewheel-v0.4.7-mb · :8090`，主题保持 `aurora`。

## 桌面 GUI 新增：远程连接信息卡片（2026-12-30 晚）

- 「引擎」页原「API 接入」卡片扩展为完整连接面板：保留本机地址（`http://127.0.0.1:8090/v1`）外，新增**局域网地址**（默认 Wi-Fi `http://192.168.254.170:8090/v1`，旁边下拉框可切 ZeroTier 异地组网地址 `172.23.37.219` 或本机回环，自动排除 VMware / DriveSim 等虚拟网卡和 169.254 自分配 IP）、**端口**（附带实时监听地址状态与防火墙放行状态）、**模型名称**（自动取当前运行模型 `/health.model`，如 `Qwen4-35B-A3B-Unbound`，换模型自动跟随）、明文 API Key 与逐项复制按钮。
- 新增「一键复制全部连接信息」（主按钮）、「复制 curl 示例」「复制 Python 示例」（OpenAI SDK 可直接运行格式），均使用当前选中的地址与真实模型名。
- 「设置」页「路径」与「关于」之间同步新增「远程连接（局域网 / 异地组网）」卡片，包含网卡来源下拉、OpenAI 接口地址、端口、Anthropic 根地址、模型名称、API Key、监听/防火墙状态与一键复制。
- 若切到某个仅绑定 `127.0.0.1` 的配置，卡片会自动出现「开启局域网监听 (0.0.0.0)」按钮（写入配置 `server.host=0.0.0.0` 并提示重启引擎生效）；「放行防火墙」按钮可调用管理员权限创建/启用对应端口的 Windows 入站允许规则。当前配置已是 `0.0.0.0` 且规则 `Basalt LAN TCP 8090` 已覆盖 Private+Public。
- 共享逻辑位于 `BasaltDesktop\Services\LanConnectHelper.cs`；已实测局域网地址真实推理请求、UIA 复制按钮剪贴板内容与下拉切换。
