# unity-profiler-cli

[中文文档](README.zh-CN.md) | [Agent Skill](skills/unity-profiler-cli/SKILL.md) | [Architecture](docs/ARCHITECTURE.md) | [Security](SECURITY.md) | [llms.txt](llms.txt)

**Headless Unity Editor runtime profiler CLI & AI agent skill.** Zero UI, zero embedded LLM calls, zero opinionated diagnosis rules, zero npm dependencies — built so external AI coding agents (Claude Code, Codex, Cursor, Antigravity, OpenCode) can extract real Unity PlayMode profiler telemetry and decide how to optimize on their own.

## Why This Exists

Generic Unity MCP servers and CLI tools can inspect files or trigger builds, but they cannot pull **real Unity runtime profiler data**. When an AI coding agent investigates a frame drop, GC hitch, memory spike, or Lua hotspot, guessing from static source code is unreliable.

`unity-profiler-cli` gives agents raw, hard Unity telemetry and stays out of the way:

- **PlayerLoop-isolated frame timing**: reads `HierarchyFrameDataView` (excluding `EditorLoop`) with VSync/FPS guard isolation, reporting avg / median / P95 / max frame time plus multi-frame hotspot aggregation across representative frames (P50/P75/P90/P95/Max).
- **GC managed allocation callstacks**: resolves managed allocation callstacks from `HierarchyFrameDataView` (aggregating distinct merged-sample callstacks when multiple allocation sites share a marker name).
- **PlayMode Console errors & top loaded memory assets**: captures deduplicated `Error`/`Exception`/`Assert` stacks during `-batchmode` runs and ranks the Top 15 runtime-loaded `Texture2D`/`RenderTexture`/`Mesh`/`AudioClip` consumers via `Profiler.GetRuntimeMemorySizeLong`.
- **Spike attribution & interactive recording**: captures spike frame metrics, `HierarchyFrameDataView` CPU/GC hotspots, GC callstacks, and interactive PlayMode UI click / manual context tags (`capture interactive`).
- **6-framework Lua runtime telemetry**: Profiler Lua bridge markers plus optional zero-dependency reflection probe (`Samples~/LuaRuntimeProbe`) for **xLua, ToLua, SLua, NLua, Lua-CSharp, and MoonSharp**.
- **Unity Editor serialized introspection**: reads active build target `TextureImporter` platform overrides (with bpp estimates), `ModelImporter` / `AudioImporter` properties, Canvas/Raycast/Batching + SkinnedMesh/Sprite/Particle counts, and mounted `sceneScriptPaths`.
- **Offline local `slice` / `diff` / `scenes` / `snapshots` + auto `Unity.exe` discovery**: reads persisted snapshots and scenes directly in Node without cold-starting Unity; `diff` includes Top CPU/GC hotspot deltas and `comparabilityWarnings`.

## Compatibility & Scope Boundaries

- **Verified**: tested end-to-end on **Unity `6000.0.50f1`** (Unity 6.0 LTS) on Windows; Node CLI tests run in CI across Linux, Windows, and macOS.
- **API compatibility design**: written in strict C# 8.0 subset targeting Unity `2020.3 LTS` through `Unity 6.6` (Built-in / URP / HDRP). Older Unity versions (`2020.3` / `2022.3` / `2023.2`) are designed via compatibility shims (`UnityVersionCompat.cs`) and not yet individually CI-tested.
- **Scope limits**: **Unity Editor PlayMode only** — does not attach to standalone/mobile device builds and does not collect GPU overdraw or per-pass GPU timings.
- **Dependencies**: UPM only requires `com.unity.nuget.newtonsoft-json` and `com.unity.ugui`; the CLI uses only Node.js built-ins (Node 18+).
- **Versioning**: Package `version` (`0.1.0`) tracks releases; RPC/CLI response envelopes use `apiVersion` (`"2.0"`); persisted snapshot JSON uses `schemaVersion` (`"3.1"`). See [snapshot.schema.json](docs/schemas/snapshot.schema.json) and [rpc-response.schema.json](docs/schemas/rpc-response.schema.json).

## Read-Only Isolation & Explicit Non-Read-Only Operations

All profiling collectors are read-only and write runtime artifacts strictly under `Library/UnityProfilerCli/` (never `Assets/`). The only explicitly invoked non-read-only operations are:
- `init`: atomically adds the UPM package entry to `Packages/manifest.json`.
- `refresh`: calls `AssetDatabase.Refresh()` to import and recompile edited scripts.
- `--scene <path>`: switches the active Editor scene (rejects `..`, PlayMode, active capture, and dirty unsaved scenes).
- `--invoke <Namespace.Type.Method>`: invokes a parameterless `public static` method after PlayMode warmup — **blocked by default** and requires explicit opt-in (`--allow-invoke` in batchmode CLI or `UPC_ALLOW_INVOKE=1` in the Unity Editor environment). See [SECURITY.md](SECURITY.md).

## Quick Start

### 1. Install the Agent Skill (Optional)

```bash
npx skills add YounShin1224/unity-profiler-cli
```

### 2. Initialize the Target Unity Project

```bash
npx github:YounShin1224/unity-profiler-cli init --project /path/to/UnityProject --compact
```

This atomically adds `"com.younshin.unity-profiler-cli": "https://github.com/YounShin1224/unity-profiler-cli.git?path=/upm#v0.1.0"` to `Packages/manifest.json` (override with `--ref <tag|branch>` or `--package-url <url>`), reads `ProjectSettings/ProjectVersion.txt`, auto-discovers the matching `Unity.exe`, and probes any live Editor bridge.

### 3. Run the CLI

Use either `npx github:YounShin1224/unity-profiler-cli <cmd>` or the CLI bundled inside Unity's PackageCache:

```bash
node "Library/PackageCache/com.younshin.unity-profiler-cli@*/Tools~/cli/cli.mjs" status --compact
```

**Transport modes (`--mode auto|live|batchmode`)**:
- **Headless `-batchmode` (Unity GUI closed)**: auto-discovers matching `Unity.exe` from `ProjectVersion.txt` + Unity Hub roots (override with `--unity-exe` or `UPC_UNITY_EXE` / `UNITY_EXE`), enters PlayMode across Domain Reloads, writes structured JSON, and exits cleanly (including full process-tree cleanup on timeout).
- **Live Editor loopback bridge (Unity GUI open)**: on first package install only, focus Unity once so `[InitializeOnLoad]` starts the `127.0.0.1` authenticated loopback server (`X-UPC-Token`, manifest at `Library/UnityProfilerCli/AgentBridge/bridge.json`). If `Temp/UnityLockfile` exists without an active bridge, the CLI fails fast with `project_locked` instead of colliding in batchmode.

## Commands (6 Primary + 3 Secondary)

All commands emit pure JSON on stdout, wait for convergence by default, and support `--compact`, `--verbose` (stderr trace), and `--no-wait`.

| Command | Execution | Purpose |
| :--- | :---: | :--- |
| `init` | Offline local | Atomically wire UPM package (`--ref` / `--package-url`) & check Unity/bridge readiness |
| `status` | Unity | Check Unity version, render pipeline, active scene, `compileErrors`, Lua probe & bridge |
| `refresh` | Unity | Call `AssetDatabase.Refresh()`, wait across Domain Reload, and return `compileErrors` |
| `capture <static\|runtime\|interactive>` | Unity | Capture static introspection or PlayMode telemetry (`--scene`, `--deep-profile`, `--invoke --allow-invoke`, `--lua-deep-hook`) |
| `slice <CpuGc\|RenderUi\|Asset\|Spikes\|Lua>` | Offline local | Fetch token-budgeted domain telemetry directly from disk (`--snapshot latest`, `--token-budget 4000`) |
| `diff` | Offline local | Objective Before/After scalar & Top CPU/GC hotspot diff + `comparabilityWarnings` (`--before`, `--after`, `--noise-band 8`) |

**Secondary commands**: `scenes` *(offline local)*, `snapshots` *(offline local)*, `job`.

### Example Headless Session

```bash
# 1. Wire UPM package & list scenes (offline local, no Unity cold start)
npx github:YounShin1224/unity-profiler-cli init --project ./MyGame --compact
npx github:YounShin1224/unity-profiler-cli scenes --project ./MyGame --compact

# 2. Capture PlayMode runtime telemetry directly (automatically fuses static introspection)
npx github:YounShin1224/unity-profiler-cli capture runtime \
  --project ./MyGame --scene Assets/Scenes/Battle.unity --frames 120 --warmup 30 --compact

# 3. Pull focused slices offline from disk without launching Unity
npx github:YounShin1224/unity-profiler-cli slice CpuGc --project ./MyGame --compact
npx github:YounShin1224/unity-profiler-cli slice Asset --project ./MyGame --compact

# 4. After editing code: compile check, recapture, and diff offline
npx github:YounShin1224/unity-profiler-cli refresh --project ./MyGame --compact
npx github:YounShin1224/unity-profiler-cli diff --project ./MyGame --before <snapA> --after <snapB> --compact
```

See real captured output samples in [docs/examples/sample-snapshot-summary.json](docs/examples/sample-snapshot-summary.json) and [docs/examples/sample-diff.json](docs/examples/sample-diff.json).

## Optional Multi-Framework Lua Runtime Probe

Import `Samples~/LuaRuntimeProbe` from the UPM package and attach your Lua VM with one line:

```csharp
YounShin.UnityProfilerCli.LuaProbe.LuaRuntimeBridge.Attach(myLuaVm);
```

Supports `XLua.LuaEnv`, `LuaInterface.LuaState`/`LuaClient` (ToLua), `SLua.LuaState`/`LuaSvr`, `NLua.Lua`, `Lua.LuaState` (Lua-CSharp), and `MoonSharp.Interpreter.Script` via zero-dependency reflection. Pass `--lua-deep-hook` on `capture runtime` / `capture interactive` for `debug.sethook` hotspot ranking (relative ranking only).

## Verification

```bash
npm test
npm run verify
```

Unity EditMode & PlayMode tests (`upm/Tests/Editor/`) run locally via `-batchmode -runTests -testPlatform EditMode`.

## Support

If `unity-profiler-cli` helped your AI coding agent catch a real Unity bottleneck faster, please consider giving the repository a **Star** on GitHub!

## Maintenance Status

This repository is maintained on a best-effort, low-frequency basis as a self-contained open-source tool. Feel free to **fork** it and build your own extensions under the [MIT License](LICENSE) (keeping the original copyright notice); focused PRs are also welcome as time permits.

## License

[MIT](LICENSE)
