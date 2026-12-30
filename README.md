# Basalt-RTX40 本地部署（RTX 4060 Laptop 8GB）+ BasaltDesktop

面向 **NVIDIA GeForce RTX 4060 Laptop GPU（8 GB 显存，Ada `sm_89`）** 的本地大模型推理部署工程，包含：

- **Basalt-RTX40 推理引擎与服务栈**（`basalt/`）
- **BasaltDesktop 桌面控制台**（`BasaltDesktop/`，WPF + WebView2）
- 本机模型配置、启动/停止脚本与模型下载工具（`basalt_config*.json`、`*.bat`、`*.ps1`、`tools/`）

更详细的本机部署说明、模型适配、更新记录请看 [README-部署说明.md](README-部署说明.md)。

---

## 项目代码来源

本仓库是在开源项目基础上做的本机部署与桌面端扩展，各部分来源如下：

| 部分 | 位置 | 来源与说明 |
|---|---|---|
| 推理引擎服务源码（Python 服务栈、工具链、Web 控制台、文档） | `basalt/`（`serve/`、`tools/`、`docs/`、`data/` 等） | 来自 **[marcellobarile/Basalt-RTX40](https://github.com/marcellobarile/Basalt-RTX40)** 的 Ada `sm_89` 维护分支，发行版 `v0.4.7-mb`（对应官方 Release 压缩包 `basalt-rtx40-v0.4.7-mb-windows-x64.zip`），本地未改动其源码。其上游依次为 **[FahadAlAlawi/Basalt-RTX40](https://github.com/FahadAlAlawi/Basalt-RTX40)**（`v0.3.20` 及更早）与最初的 **[jesdga95/basalt](https://github.com/jesdga95/basalt)**。许可证为 MIT，见 `basalt/LICENSE` 与 `basalt/THIRD_PARTY_LICENSES`。 |
| 引擎预编译二进制（C++/CUDA） | `basalt/bin/`（`basalt.exe`、`basalt-vision.exe`、`cublas*.dll` 等） | 来自上述项目的官方 Windows x64 Release 发行包，属于编译产物/大文件，**不入库**（已在 `.gitignore` 中忽略）。 |
| 桌面控制台（图形界面） | `BasaltDesktop/` | 本项目自行开发的 **WPF (.NET 8) + WebView2** 桌面端源码，通过本地 HTTP API 调用 Basalt 引擎，提供对话、模型商店/下载、控制台、引擎状态、日志、设置 6 个页面及多套配色主题。 |
| 模型下载 / 基准测试脚本 | `tools/fast_download.py`、`basalt/Basalt-RTX40-offline-bench-v1.ps1` 等 | 本项目本地工具脚本；其中离线基准脚本随上游发行包附带。 |
| 模型权重（`.basalt`） | `models/`（不入库） | 从 Hugging Face 各模型仓库下载，例如 `nokeepai/Qwen4-35B-A3B-Unbound-Basalt`（`Qwen4-35B-A3B-Unbound-NVFP4.basalt`，34.38 GB）等。模型权重版权与许可遵循各自 Hugging Face 仓库的说明，**不随本仓库分发**。 |

> 简而言之：**`basalt/` 的代码与引擎来自 marcellobarile/Basalt-RTX40（上游 FahadAlAlawi/Basalt-RTX40 → jesdga95/basalt）；`BasaltDesktop/` 是本项目自建的桌面端代码；模型权重来自各 Hugging Face 模型仓库。**

---

## 目录结构

```
.
├─ basalt/                     Basalt-RTX40 v0.4.7-mb 发行包
│  ├─ serve/                   Python 推理服务源码（OpenAI/Anthropic 兼容 API + Web 控制台）
│  ├─ tools/                   模型转换/量化/验证工具源码
│  ├─ docs/                    上游文档与模型目录 models.json
│  ├─ data/                    profiles / draft-vocab / flags.toml 等运行数据
│  ├─ bin/                     预编译引擎与 CUDA 运行库（.gitignore 忽略）
│  └─ .venv/                   Python 虚拟环境（.gitignore 忽略）
├─ BasaltDesktop/              桌面控制台源码工程（WPF net8.0-windows + WebView2）
│  ├─ Views/ Controls/ Models/ Services/ Themes/   源码
│  └─ app/ bin/ obj/ publish_test/                  构建/发布产物与运行数据（忽略）
├─ models/                     模型权重目录（.gitignore 忽略）
├─ tools/fast_download.py      分段并行下载脚本
├─ basalt_config*.json         各模型启动配置（端口 8090）
├─ start_basalt.bat / start_basalt_swift.bat / Stop.bat
├─ allow_vm_firewall.bat
├─ README.md                   本文件
└─ README-部署说明.md           完整部署说明与更新记录
```

---

## 快速开始

1. **准备引擎运行环境**（首次）
   - 从 [marcellobarile/Basalt-RTX40 Releases](https://github.com/marcellobarile/Basalt-RTX40/releases) 获取对应发行包，将 `bin/` 与 `.venv/` 放回 `basalt/`；或运行 `basalt/Install-Basalt.bat` 按官方脚本安装依赖。
   - 准备 `api_key.txt`（写入自定义 Bearer 密钥；该文件已被 `.gitignore` 忽略，不会提交）。
2. **准备模型权重**
   - 将 `.basalt` 权重放到 `models/<仓库名>/` 下，并保证 `basalt_config*.json` 中的 `models[0].model` 路径正确；也可通过桌面端「模型」页下载。
3. **启动**
   - 桌面端：运行 `BasaltDesktop/app/BasaltDesktop.exe`（需本地构建或发布）。
   - 命令行：运行 `start_basalt.bat`（或 `start_basalt_swift.bat`），等待 `http://127.0.0.1:8090/health` 返回 `"loaded": true`。
   - Web 控制台：<http://127.0.0.1:8090/>；OpenAI 兼容接口：`http://127.0.0.1:8090/v1/chat/completions`。

> 当前主力配置：`Qwen4-35B-A3B-Unbound-NVFP4`（8 GB 显存下 `resident-experts: true` + `ple-io: ram`，`kv: nvfp4`，`max-context: 262144`）。

---

## Git 忽略策略（防止大文件上传 GitHub）

仓库根目录的 `.gitignore` 保证**模型与大文件不入库、源代码全部保留**：

- **忽略**：`models/` 与所有模型权重格式（`.basalt`、`.gguf`、`.safetensors` 等）、下载临时文件（`.download.json` / `.incomplete` / `.parts`）、`basalt/.venv/`、`basalt/bin/` 预编译二进制与 CUDA DLL、`BasaltDesktop/{app,bin,obj,publish_test}/` 构建与发布产物、`__pycache__/`、`*.pyc`、日志（`*.log` / `*.err`）、压缩包、备份（`*.bak*`）、运行统计（`*.totals.json`）、本机密钥（`api_key.txt`、`.env` 等）以及桌面端运行数据（对话记录、WebView2 缓存等）。
- **保留**：`basalt/serve/`、`basalt/tools/`、`basalt/docs/` 等 Python/前端/文档源码，`BasaltDesktop/` 下全部 `.cs` / `.xaml` / `.csproj` / 清单与资源源码，根目录配置模板、启动脚本与说明文档。

> GitHub 单文件硬上限为 100 MB，模型权重通常数十 GB，因此永远不要 `git add -f` 提交 `models/`、`basalt/bin/` 或 `.venv/`；重新克隆后按上文「快速开始」重新下载/放置即可。

---

## 许可与声明

- `basalt/` 引擎与服务代码：MIT License（见 `basalt/LICENSE`、`basalt/THIRD_PARTY_LICENSES`），版权归上游作者所有。
- `BasaltDesktop/` 桌面端代码：本项目自建。
- 模型权重：遵循各自 Hugging Face 仓库许可证；Unbound / Heretic / Uncensored 等破限模型可能输出敏感或有害内容，请自行评估使用场景。
