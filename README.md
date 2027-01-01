# Basalt-RTX4060-Laptop

面向 **NVIDIA GeForce RTX 4060 Laptop GPU（8 GB 显存，Ada 架构 `sm_89`）** 定制的本地大模型推理引擎与桌面工作台，包含本机编译的推理引擎和 **BasaltDesktop** 桌面客户端（WPF + WebView2）。

![BasaltDesktop 桌面版](Desktop.png)

## 核心特性

- **RTX 4060 Laptop 专属引擎**：以 `CMAKE_CUDA_ARCHITECTURES=89` 针对本卡架构编译，针对 8GB 小显存与混合核 CPU 的 MoE 专家驻留、KV 量化与调度做专属适配和优化。
- **模型工作台**：
  - 列表支持「全部 / 已安装 / 按下载量 / 按最新 / 按星标」切换，以及从 Hugging Face 实时动态归纳的「模型家族」筛选。
  - 支持本机已安装模型扫描与下载目录交叉校验，不漏收本地模型。
  - 每个量化版本给出本机 8GB 显存适配评估（能否运行、显存/内存占用、预计速度、质量档位），并支持与当前运行模型做横向对比。
  - 模型介绍基于真实模型卡整理并附中文介绍。
- **开箱即用的 OpenAI / Anthropic 兼容服务**：
  - 监听 `0.0.0.0:8090`，提供 `/v1/chat/completions`、`/v1/messages`、`/v1/models`、`/stats`、`/metrics`、`/health`。
  - 支持多模态图片输入（内置同源码编译的 `basalt-vision.exe`）与推测解码。
  - 内置 API Key 鉴权，GUI 远程连接卡片一键复制局域网地址、端口、模型名与密钥。
- **局域网与代理共存**：内置局域网代理绕过修复脚本，处理开启系统代理后局域网其他设备无法访问服务的问题；模型源在直连 `huggingface.co` 不可达时自动回退可用镜像。
- **启动自动检测 CUDA 环境**：桌面端启动时检测显卡驱动支持的 CUDA 版本与引擎 CUDA 运行库完整性；运行库缺失时自动从本机工具链或官方 redist 包下载补齐（带 SHA-256 校验），驱动版本过低时给出提示并一键直达官方驱动下载页。「引擎」页提供「运行环境」状态卡与手动重检/修复按钮。

## 上游与版本号

- 上游项目：[`FahadAlAlawi/Basalt-RTX40`](https://github.com/FahadAlAlawi/Basalt-RTX40)
- 本项目发行版本号规则：`v<上游版本>.4060laptop`（例如上游 `v0.3.21` 对应本项目的 `v0.3.21.4060laptop`）。

## 快速开始（Release 整合包）

在 [Releases](https://github.com/leewheel/Basalt-RTX4060-Laptop/releases) 下载最新版本的 `Basalt-RTX4060-Laptop-<版本>-win-x64.zip`。

**包内已内置本机编译的引擎二进制、CUDA 运行库以及预装好全部依赖的便携 Python 运行时，无需安装 Python / .NET / CUDA，也无需下载任何其他组件。**

1. 将 zip 解压到本地目录（建议路径简短，例如 `D:\Basalt4060Laptop`）。
2. 把 `.basalt` 模型文件放到包内 `models\` 目录下的子文件夹中（也可以在 GUI「模型」页在线挑选下载模型权重）。
3. 双击 `启动图形界面.bat`（或直接运行 `BasaltDesktop\app\BasaltDesktop.exe`），在 GUI 中选择模型并点击「启动引擎」。

也可以使用包内 `启动服务命令行.bat` 直接以命令行方式启动服务（读取包根目录 `basalt_config.json`）。

### 局域网访问

- 本机地址：`http://127.0.0.1:8090`
- 局域网其他设备访问：`http://<本机局域网IP>:8090/v1`
- 如首次在局域网内连接不通，可右键以管理员身份运行包内 `开放局域网端口防火墙.bat` 放行 TCP 8090；若本机开启系统代理导致局域网访问异常，可运行 `tools\fix-proxy-lan.ps1` 添加局域网绕过规则。

## 目录说明

- `BasaltDesktop/`：桌面客户端源码（WPF + WebView2）。
- `basalt/`：推理引擎运行目录（`bin/` 为引擎二进制与 CUDA 库，`serve/` 为 API 服务层，`tools/` 为模型工具，`data/` 为运行配置数据，`docs/` 为模型指南）。
- `tools/`：辅助脚本。
- 详细使用说明见 [README-部署说明.md](README-部署说明.md)。

## 许可

引擎与服务代码遵循上游项目的 MIT License（见 `basalt/LICENSE` 与 `basalt/THIRD_PARTY_LICENSES`）。模型权重遵循各自模型发布者的许可协议。
