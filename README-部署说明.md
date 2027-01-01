# Basalt-RTX4060-Laptop 部署说明（RTX 4060 Laptop 8GB）

本项目面向 **NVIDIA GeForce RTX 4060 Laptop GPU（8 GB，Ada `sm_89`）**。
上游：[`FahadAlAlawi/Basalt-RTX40`](https://github.com/FahadAlAlawi/Basalt-RTX40)。
版本号规则：`v<上游版本>.4060laptop`（当前 `v0.3.21.4060laptop`）。引擎二进制由本机源码编译，Release 整合包已包含全部运行时依赖。

## 硬件与运行参数参考

| 项目 | 配置 | 说明 |
|---|---|---|
| GPU | RTX 4060 Laptop GPU，8 GB VRAM，24 SM，L2 32 MiB | 以 `CMAKE_CUDA_ARCHITECTURES=89` 编译 |
| CPU | Intel 混合架构（P 核 + E 核，AVX2 / FMA3） | `pool-workers` 保持自动，引擎在线实测选择线程数 |
| 内存 | 32 GB 及以上（运行 35B 级 MoE 模型建议 64 GB 以上） | `resident-experts: true` + `ple-io: ram` 将显存放不下的专家放在内存 |
| KV 与上下文 | `kv: nvfp4`，`max-context: 262144` | 弹性 KV，按需占用显存 |
| 视觉输入 | `vision` 开启后使用 | 图片编码由 `basalt-vision.exe` 处理 |
| 显存预留 | `vram-reserve-mib`（推荐 700–1200） | 给计算图与运行时缓冲留安全余量 |

## 使用方式

### 桌面控制台

运行 `BasaltDesktop\app\BasaltDesktop.exe`（或双击 `启动图形界面.bat`）。

- 启动后自动探测 `127.0.0.1:8090`：已有服务则接管，没有则按当前配置自动启动引擎。
- 关闭窗口默认最小化到系统托盘继续提供服务；托盘右键「退出」才会停止引擎并退出。
- 页面说明：
  - **对话**：流式输出、思考过程折叠、Markdown 渲染、温度 / top-p / 最大长度设置与 tok/s 统计。
  - **模型**：排序/范围下拉（全部、已安装、按下载量、按最新、按星标）、模型家族下拉（动态归纳自 Hugging Face）、手动刷新；量化档 8GB 适配评估与对比；中文模型卡介绍。
  - **控制台**：内嵌引擎 Web 控制台，可实时查看解码速度、专家缓存分布与显存占用。
  - **引擎**：运行指标、启动/停止/重启、配置切换、局域网远程连接信息卡片，以及「运行环境（CUDA 与显卡驱动）」检测卡片（启动时自动检测；运行库缺失自动从本机工具链或官方 redist 下载补齐并校验 SHA-256；驱动过旧可一键打开官方驱动下载页）。
  - **日志**：引擎日志实时查看与导出。
  - **设置**：自启动、代理设置与局域网代理绕过修复、模型下载源等。

### 命令行与接口

- 双击 `启动服务命令行.bat`（使用包根目录 `basalt_config.json`）。
- 健康检查：`http://127.0.0.1:8090/health` 返回 `"loaded": true` 表示模型加载完成。
- 接口路径：
  - OpenAI 兼容：`POST /v1/chat/completions`、`GET /v1/models`
  - Anthropic 兼容：`POST /v1/messages`
  - 监控统计：`GET /metrics`、`GET /stats`
- 若配置了 API Key，请求头需带 `Authorization: Bearer <你的Key>`（GUI 会自动生成并展示 `api_key.txt`）。

## 局域网访问与代理问题

1. 服务默认监听 `0.0.0.0:8090`，局域网客户端请求 `http://<本机局域网IP>:8090/v1`。
2. 若本机开启代理后局域网客户端连不上，运行 `tools\fix-proxy-lan.ps1` 将私有网段加入系统代理绕过列表；若追求局域网长期稳定连接，也可直接关闭系统代理（GUI 模型列表在直连 Hugging Face 失败时会自动回退镜像源）。
3. 首次在其他电脑上部署，可右键管理员运行 `开放局域网端口防火墙.bat` 放行 TCP 8090 入站。
