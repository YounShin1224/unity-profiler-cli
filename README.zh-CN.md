# unity-profiler-cli

[English README](README.md) | [Agent Skill](skills/unity-profiler-cli/SKILL.md) | [Architecture](docs/ARCHITECTURE.md) | [Security](SECURITY.md)

**面向外部 AI 编码代理的无头 Unity Editor 运行时性能分析 CLI 与 Agent Skill。** 零自定义 UI、零内嵌 LLM、零写死诊断规则、零 npm 依赖——只负责把外部 AI 靠看源码拿不到的真实 Unity PlayMode 性能证据交给它，由大模型自己判断并优化。

## 核心能力

- **PlayerLoop 隔离耗时 + 多帧热点聚合**：通过 `HierarchyFrameDataView` 剔除 `EditorLoop` 与 VSync 干扰，输出 avg / median / P95 / max，并跨代表帧（P50/P75/P90/P95/Max）聚合 Top CPU/GC 热点以平滑单帧抖动；支持 `--deep-profile` 与受门禁保护的 `--invoke`。
- **GC 托管分配调用栈**：从 `HierarchyFrameDataView` 反解并去重合并多条同类样本的托管分配栈。
- **PlayMode 异常日志 + 运行时 Top 内存资产**：在 `-batchmode` 下捕获去重后的 `Error`/`Exception`/`Assert` 栈，并通过 `Profiler.GetRuntimeMemorySizeLong` 列出实时常驻内存 Top 15 的 Texture / RenderTexture / Mesh / AudioClip。
- **尖峰归因 + 交互式卡顿录制**：记录尖峰帧指标、CPU/GC 热点、GC 调用栈以及交互录制时的 UI 点击与手动上下文标记（`capture interactive`）。
- **6 框架 Lua 运行时遥测**：Unity Profiler Lua 桥接耗时 + 可选零依赖反射探针（`Samples~/LuaRuntimeProbe`），覆盖 **xLua / ToLua / SLua / NLua / Lua-CSharp / MoonSharp**。
- **Unity 序列化内省**：按当前激活构建目标读取 `TextureImporter` 平台覆写与 bpp 估算、Model/Audio 导入参数、Canvas/Raycast/Batching 与 SkinnedMesh/Sprite/Particle 统计及场景挂载脚本 `sceneScriptPaths`。
- **离线本地读取 + 自动找 `Unity.exe`**：`init` / `scenes` / `snapshots` / `slice` / `diff`（含 `comparabilityWarnings` 与热点前后对比）均在 Node 本地离线直读，不冷启动 Unity；无头采集时自动读 `ProjectVersion.txt` 匹配 Unity Hub 安装路径并内置 `Temp/UnityLockfile` 防撞锁检测。

## 兼容性、范围与非只读边界

- **已实测版本**：已在 Windows 本机 **Unity `6000.0.50f1`**（Unity 6.0 LTS）完成 EditMode / PlayMode 与无头 CLI 端到端实测；Node CLI 在 CI 的 Linux / Windows / macOS 矩阵运行。
- **兼容设计**：采用严格 C# 8.0 子集面向 Unity `2020.3 LTS ~ Unity 6.6`（Built-in / URP / HDRP），更早版本按兼容层 API 设计，暂未逐版本 CI 实跑。
- **范围限制**：**仅支持 Unity Editor PlayMode**，不支持连接真机/独立包，不含 GPU Overdraw 与细粒度 GPU Pass 耗时。
- **只读隔离与例外**：核心采集与持久化完全隔离在 `Library/UnityProfilerCli/`（绝不污染 `Assets/`）；显式非只读操作仅限 `init`（原子更新 `Packages/manifest.json`）、`refresh`（触发重导编译）、`--scene`（切场景，拒绝未保存脏场景）与 `--invoke`（默认拦截，需显式 `--allow-invoke` 或环境变量 `UPC_ALLOW_INVOKE=1` 放行）。
- **版本语义**：包版本 `0.1.0`；RPC/CLI 响应信封 `apiVersion: "2.0"`；持久化快照 `schemaVersion: "3.1"`。

## 快速接入

```bash
# 1. 一键写入锁定标签 (#v0.1.0) 的 UPM 依赖并检查本地 Unity / 桥接状态
npx github:YounShin1224/unity-profiler-cli init --project /path/to/UnityProject --compact

# 2. 可选安装 Agent Skill
npx skills add YounShin1224/unity-profiler-cli

# 3. 直接采集运行时数据（自动匹配 Unity.exe，且自动融合静态内省）
npx github:YounShin1224/unity-profiler-cli capture runtime --project /path/to/UnityProject --compact
```

## 6 条主命令（+ 3 条次级命令）

- `init`（离线本地）：原子写入 UPM 依赖（支持 `--ref` / `--package-url`）并探测 Unity 与桥接状态
- `status`（Unity）：检查版本、渲染管线、当前场景、`compileErrors`、Lua 探针与桥接状态
- `refresh`（Unity）：触发 `AssetDatabase.Refresh()` 并跨 Domain Reload 等编译结果
- `capture <static|runtime|interactive>`（Unity）：采集静态内省或真实 PlayMode 运行时数据
- `slice <CpuGc|RenderUi|Asset|Spikes|Lua>`（离线本地）：从磁盘按 `--token-budget` 拉取对应域遥测证据
- `diff`（离线本地）：Before/After 标量 + Top CPU/GC 热点前后对比与采集口径不可比告警（`comparabilityWarnings`）

次级命令：`scenes`（离线本地）、`snapshots`（离线本地）、`job`。完整输出样例见 [sample-snapshot-summary.json](docs/examples/sample-snapshot-summary.json) 与 [sample-diff.json](docs/examples/sample-diff.json)。

## 支持项目

如果 `unity-profiler-cli` 帮你和你的 AI 更快定位到了 Unity 性能瓶颈，欢迎随手点个 **Star** 支持一下！

## 维护说明

本项目作为功能闭环的开源工具，目前处于按需、低频维护状态。欢迎在 [MIT 许可](LICENSE) 下自由 **Fork** 进行二次开发或扩展（保留原版权声明即可）；如有聚焦的 PR，会在空闲时审阅。

## 许可

[MIT](LICENSE)
