# Basalt-RTX4060-Laptop v1.0.0

面向 **NVIDIA GeForce RTX 4060 Laptop GPU（8 GB 显存，Ada `sm_89`）** 的本地大模型推理部署包，内置自研 **Basalt 桌面工作台**（`BasaltDesktop`，WPF .NET 8 自包含单文件程序）。

## 版本基线说明

- **推理引擎与 Python 服务栈基线**：上游 **[marcellobarile/Basalt-RTX40](https://github.com/marcellobarile/Basalt-Ada-LTS)** 的 **Ada / RTX 40 系维护分支 `Basalt-RTX40-v0.4.7-mb`**（对应官方发行包 `basalt-rtx40-v0.4.7-mb-windows-x64.zip`）。
- **版本号体系提醒**：上游 RTX 40 系分支的版本号（如 `0.4.7-mb`）与官方 Basalt 面向 RTX 50 系主线的版本号（如 `0.11.x`）属于**两套独立维护的版本序列**，不能仅凭版本数字大小判断功能新旧或互相替换引擎二进制。本项目所有配置与桌面端均针对 `v0.4.7-mb`（`sm_89`）实测适配。
- 代码谱系：`jesdga95/basalt` → `FahadAlAlawi/Basalt-RTX40` → `marcellobarile/Basalt-RTX40`（Ada-LTS 仓库）→ 本仓库的本地适配与桌面端扩展。上游引擎遵循 MIT 许可证（见包内 `basalt/LICENSE` 与 `basalt/THIRD_PARTY_LICENSES`）。

## 下载哪个文件？

| 文件 | 说明 |
|---|---|
| **`Basalt-RTX4060-Laptop-v1.0.0-win-x64.zip`** | **推荐下载**：完整部署包，含已编译好的自包含单文件 `BasaltDesktop\app\BasaltDesktop.exe`（无需安装 .NET 运行时）、Python 服务栈与数据、模型配置、脚本和全部源码。 |
| Source code (zip / tar.gz) | GitHub 根据 tag `v1.0.0`（提交 `93042c7`）自动打包的纯源码，**不含**已编译的 `BasaltDesktop.exe`。 |

## 压缩包内包含什么 / 不包含什么

### 已包含
- `BasaltDesktop/app/BasaltDesktop.exe`：本版本新编译的单文件自包含桌面程序（内含代理共存修复、远程连接卡片、模型刷新按钮、模型卡中文翻译与当前运行模型对比等全部功能）。
- `basalt/serve/`、`basalt/tools/`、`basalt/docs/`、`basalt/data/`：Python 服务栈（OpenAI / Anthropic 兼容 API、Web 控制台）与配套数据，含本项目对聊天与流式请求处理的本地修复。
- `BasaltDesktop/` 全部 C# / XAML 源码工程文件。
- 根目录 `basalt_config*.json`、`start_basalt*.bat` / `*.ps1`、`tools/fast_download.py`、`tools/fix-proxy-lan.ps1` 与说明文档。

### 未包含（需按下面「快速开始」单独获取，避免泄露隐私或重复分发大二进制）
1. **C++/CUDA 预编译引擎与运行库 `basalt/bin/`**（`basalt.exe`、`basalt-vision.exe`、`cublasLt64_13.dll` 等，解压后约 760 MB）——请从上游官方 Release 下载。
2. **模型权重 `.basalt` 文件**（数十 GB）——请从 Hugging Face 下载放入 `models/` 目录。
3. **个人 API Key 与运行数据**——`api_key.txt`、`BasaltDesktop/app/data/`（个人设置、历史对话、WebView2 缓存）和日志**均未打包**，每个用户首次使用时生成/配置自己的密钥。

## 快速开始（全新电脑部署）

### 环境要求
- Windows 10 / 11 x64
- NVIDIA GeForce RTX 4060 Laptop 8 GB（或其它 Ada `sm_89` 显卡；若用于其它 Ada 显卡需自行调整显存/KV 参数）
- 较新的 NVIDIA 显卡驱动
- Microsoft Edge WebView2 Runtime（Windows 11 与多数 Windows 10 已预装；没有的话从微软官网免费安装）
- 充足的系统内存（实测 96 GB 内存可流畅运行 `Qwen4-35B-A3B` 级 MoE 模型的 MXFP8 版本并开启 200K+ 长上下文）

### 步骤 1：解压本发布包
把 `Basalt-RTX4060-Laptop-v1.0.0-win-x64.zip` 解压到一个不含特殊权限限制的位置（例如 `D:\Basalt-RTX4060-Laptop\`），解压后目录内第一层为 `Basalt-RTX4060-Laptop` 文件夹，其中包含 `basalt_config.json`、`basalt\`、`BasaltDesktop\` 等。

### 步骤 2：补入上游官方引擎二进制（必需）
1. 打开上游官方发行页并下载 Windows 版压缩包（约 105 MB）：
   - 发行页：<https://github.com/marcellobarile/Basalt-Ada-LTS/releases/tag/Basalt-RTX40-v0.4.7-mb>
   - 直接下载：<https://github.com/marcellobarile/Basalt-Ada-LTS/releases/download/Basalt-RTX40-v0.4.7-mb/basalt-rtx40-v0.4.7-mb-windows-x64.zip>
2. 解压该官方包，把其中的 **`bin/` 文件夹**（含 `basalt.exe`、`basalt-vision.exe`、`cublas*.dll` 等）完整复制到本项目的 `basalt/bin/` 下。
   - 完成后应存在：`basalt/bin/basalt.exe`。

### 步骤 3：下载模型权重并核对配置
- 把下载好的 `.basalt` 模型文件放入根目录 `models/`（可使用包内 `tools/fast_download.py` 做分段并行下载）。
- 打开根目录的 `basalt_config*.json`，检查其中的模型文件路径指向你实际下载的 `.basalt` 文件。
- 引擎加载、视觉输入（`--vision`）与上下文长度都在对应的 `basalt_config*.json` 中配置；模型若支持图像输入，需在启动配置中开启 vision（具体以模型卡与上游说明为准）。

### 步骤 4：设置 API Key（可选但建议局域网开启）
- 如需启用 API Key 鉴权，在项目根目录新建文本文件 `api_key.txt`，内容填入一段随机字符串（例如 48 位十六进制字符串），保存为纯文本。
- 桌面端启动时会自动读取该文件；如果不创建该文件，引擎将以**无密钥模式**运行（仅限可信网络环境使用）。
- **请勿把自己的 `api_key.txt` 上传到公开仓库或转发给他人。**

### 步骤 5：启动桌面工作台
- 双击运行：`BasaltDesktop\app\BasaltDesktop.exe`。
- 程序会自动向上查找包含 `basalt_config.json` 的项目根目录，并把个人设置/对话记录保存在 exe 同级的 `data\` 目录中。
- 在「模型」或「引擎」页选择对应的 `basalt_config*.json`，点击「启动」即可加载模型；「对话」页可直接聊天，「控制台」页可打开引擎自带 Web 控制台。

## 本版本主要功能与修复

### 1. Basalt 桌面工作台
- 完整桌面页面：对话、模型（商店/本机扫描）、控制台（内嵌 WebView2 并自动跟随主题与密钥）、引擎、日志、配置、设置，支持 8 套主题配色实时切换。
- **远程连接快速复制信息卡**：引擎页「API 接入」与设置页远程连接卡片均直接展示 **局域网 IP（可切换网卡）、OpenAI `/v1` 与 Anthropic 根地址、端口、当前模型名称、API Key**，支持一键复制地址/端口/模型名/Key、一键复制全部连接信息以及 curl / Python 调用示例。
- **模型列表刷新按钮**：模型页顶部新增醒目的「⟳ 刷新模型列表」与「⟳ 刷新近期」按钮，「近 2 天更新」模式支持每 6 秒自动刷新并显示进度。
- **严谨的模型介绍与选型对比**：模型卡区分官方 Basalt 与 RTX40 分支版本基线，基于 Hugging Face 原始 README 生成说明并支持把 HF 原始模型卡全文翻译成中文；每个模型及量化档位支持与本机当前运行的模型做强弱/速度/取舍对比。
- 修复了聊天输入框提示文字重叠、模型回复不显示/空回复等早期问题。

### 2. 代理服务与局域网访问共存（本版本重点）
新增「**代理共存修复**」按钮（位于「引擎 → API 接入」端口行，以及「设置 → 远程连接」区域），同时提供可独立运行的脚本 `tools/fix-proxy-lan.ps1`。它会：
- **放行防火墙端口**：确保 TCP 8090（或当前配置端口）入站允许，覆盖「专用」与「公用」网络配置文件（笔记本连公共/公司 Wi-Fi 被归为公用网络时也能连）。
- **系统代理（WinINet）绕过局域网**：向系统代理的 `ProxyOverride` 合并 `localhost`、`127.0.0.1`、`192.168.*`、`10.*`、`172.16.*`–`172.31.*`、`<local>` 等绕过规则并立即刷新，**不会关闭你的代理软件，不影响正常科学上网**。
- **合并 `NO_PROXY` / `no_proxy`**：把本机回环与各网卡局域网 IPv4 写入用户级环境变量，使新启动的 Python、Node、curl 等客户端访问本机服务时不走代理。
- **防止 Clash TUN 劫持局域网回程流量**：向 Clash Verge 的全局 `Merge.yaml` 与基础 `config.yaml` 写入 `tun.route-exclude-address`（覆盖 `10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`、`100.64.0.0/10`、`169.254.0.0/16`、`127.0.0.0/8`），写入前自动备份（`.bak-basalt-lan`），避免开启 TUN 虚拟网卡后局域网数据包被劫进隧道。

**桌面端自身的网络与进程隔离加固**：
- GUI 访问本地引擎的所有 HTTP 客户端均设置 `UseProxy = false`，不受系统代理开关影响。
- GUI 启动引擎改为**日志文件重定向 + 独立脚本启动**（`logs\run-gui-serve.cmd`、`logs\gui-serve-stdout.log`、`logs\gui-serve-stderr.log`），GUI 侧再读取日志文件显示到日志面板。即使 GUI 被任务管理器强杀或异常崩溃，也不会因 stdout 管道断开导致服务抛 `BrokenPipe` 崩溃、进而造成局域网对话中途断流。
- `Dispose()` 现在严格尊重「退出时停止由本程序启动的引擎」开关，不再无条件杀掉整个引擎进程树；端口上已存在的外部启动服务由 GUI 接管监控时，正常退出 GUI 不会关闭外部引擎（已实测重启 GUI 不中断外部客户端正在进行的推理会话）。

## 局域网 + 代理使用注意事项

1. **本机（服务端）开代理**：运行一次「代理共存修复」（或 `powershell -ExecutionPolicy Bypass -File tools/fix-proxy-lan.ps1 -Port 8090`）即可。若修复结果提示当前 TUN 正在启用，请在 Clash Verge 里把 **TUN 模式关闭再开启一次**（或重启 Clash），让新的 `route-exclude-address` 生效。
2. **局域网另一台电脑（客户端）也开着代理**：客户端访问 `http://<服务端局域网IP>:8090` 时，流量是否绕过代理由**客户端自己的系统代理设置**决定！请在**客户端电脑**上也把服务端局域网 IP（例如 `192.168.x.x`）加入它系统代理的「不使用代理的地址 / 绕过列表」，或在其 `NO_PROXY` 环境变量中加入该 IP。也可以在客户端电脑上直接运行包内的 `tools/fix-proxy-lan.ps1`（它会把本机所有局域网网段加入绕过）。
3. 配置文件中的 `server.host` 需为 `0.0.0.0`（引擎页与设置页在检测到仅监听 `127.0.0.1` 时会显示「开启局域网监听」按钮，点击后重启引擎即可）。

## 构建信息
- 提交：`93042c725e138c24ca5e88a8aab623c7d4995c66`（分支 `RTX4060Laptop`）
- GUI 构建：`dotnet publish BasaltDesktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true`

---

## 附件完整性校验（SHA-256）

- Basalt-RTX4060-Laptop-v1.0.0-win-x64.zip
  SHA256: 8915dd80992ea258dc40875d9d9d7cf6c7428c44c3234eee7dfa65f12546dae9
