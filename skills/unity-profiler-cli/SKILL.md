---
name: unity-profiler-cli
description: Headless Unity Editor runtime profiler CLI to extract real PlayerLoop timings, multi-frame hotspots, GC managed callstacks, runtime Console errors, top loaded memory assets, spike attribution, scene/asset introspection, and 6-framework Lua runtime telemetry.
---

# unity-profiler-cli Agent Skill

Headless Unity Editor runtime profiler for external AI coding agents. Its profiling and telemetry core is read-only (all snapshots, bridge state, and jobs live strictly under `Library/UnityProfilerCli/`); it embeds no opinionated diagnosis verdicts so you analyze raw telemetry and decide optimizations yourself.

## Non-Read-Only Operations (Explicit Exceptions)
- `init`: atomically adds the UPM dependency to `Packages/manifest.json`.
- `refresh`: calls `AssetDatabase.Refresh()` to import and compile script edits.
- `--scene <path>`: switches the active Editor scene (rejects `..`, PlayMode, active capture, and dirty unsaved scenes).
- `--invoke <Namespace.Type.Method>`: invokes a parameterless `public static` method after PlayMode warmup; **blocked by default** and requires explicit opt-in via `--allow-invoke` (batchmode CLI) or `UPC_ALLOW_INVOKE=1` in the Unity Editor environment.

## Setup
1. Run `init` (offline local; defaults to pinned tag `#v0.1.0`, override with `--ref <tag|branch>` or `--package-url <url>`):
   ```bash
   npx github:YounShin1224/unity-profiler-cli init --project <UnityProjectRoot> --compact
   ```
   Or add one line manually to `Packages/manifest.json` under `"dependencies"`:
   ```json
   "com.younshin.unity-profiler-cli": "https://github.com/YounShin1224/unity-profiler-cli.git?path=/upm#v0.1.0"
   ```
2. Transport (`--mode auto|live|batchmode`):
   - **Unity GUI closed**: `Unity.exe` is auto-discovered from `ProjectSettings/ProjectVersion.txt` + Unity Hub install roots (override with `--unity-exe` or `UPC_UNITY_EXE` / `UNITY_EXE`) and runs `-batchmode`.
   - **Unity GUI open**: on first package install only, ask the user to focus Unity once so `[InitializeOnLoad]` starts the `127.0.0.1` loopback bridge (`Library/UnityProfilerCli/AgentBridge/bridge.json`). If `Temp/UnityLockfile` exists without an active bridge, the CLI fails fast with `project_locked` instead of colliding in batchmode.
3. Run via `node "Library/PackageCache/com.younshin.unity-profiler-cli@*/Tools~/cli/cli.mjs" <cmd>` or `npx github:YounShin1224/unity-profiler-cli <cmd>`.

## Profiling Loop (6 Primary Commands)
All commands emit pure JSON on stdout (`--compact` for single line, `--verbose` for stderr trace, `--no-wait` for async). Commands marked **[offline local]** read directly from disk without cold-starting Unity.

1. `init` **[offline local]** — wire UPM dependency & verify Unity/bridge readiness.
2. `status` — inspect Unity version, render pipeline, active scene, `compileErrors`, Lua probe, and bridge readiness.
3. `capture <static|runtime|interactive>` — persist snapshot (`schemaVersion: "3.1"`) under `Library/UnityProfilerCli/Snapshots/` and return objective metrics, multi-frame top CPU/GC hotspots, PlayMode `runtimeErrors`, `topRuntimeMemoryAssets`, static counts, and mounted `sceneScriptPaths`.
   - When you need runtime data, call `capture runtime` directly (it automatically fuses static scene/asset introspection)—do not run `capture static` first.
   - `--deep-profile` enables `ProfilerDriver.deepProfiling` for un-instrumented C# call hierarchies (inflates absolute timings—relative ranking only).
   - `--invoke <Namespace.Type.Method> --allow-invoke` triggers an opt-in static driver right after warmup in headless PlayMode.
   - `capture interactive --action start|mark|stop|cancel` records live GUI user-reproduced hitches with UI click & manual context tags.
   - `--lua-deep-hook` enables `debug.sethook` on the optional Lua probe (inflates Lua CPU time—relative hotspot ranking only).
4. `slice <CpuGc|RenderUi|Asset|Spikes|Lua>` **[offline local]** — pull a token-budgeted domain view (`--snapshot latest`, `--token-budget 4000`), or read `snapshotPath` directly.
5. Edit code/assets using your own tools, then run `refresh` and confirm `compileErrors` is empty. Use Git for version control and rollback.
6. `diff --before <id> --after latest [--noise-band 8]` **[offline local]** — objective Before/After scalar deltas, `topCpuHotspotDiff` / `topGcHotspotDiff`, and `comparabilityWarnings` (flags mismatched scene, pipeline, capture mode, Deep Profile, Lua hook, or frame count).

## Scope & Secondary Commands
- Secondary commands: `scenes` **[offline local]**, `snapshots` **[offline local]**, `job`.
- **Editor PlayMode only**: does not attach to standalone/mobile device builds and does not collect GPU overdraw or per-pass GPU timings.
- Compatibility: verified on Unity `6000.0.50f1` (Unity 6.0 LTS); designed for C# 8.0 API compatibility across Unity `2020.3 LTS - Unity 6.6` (Built-in / URP / HDRP; C# and 6 Lua frameworks via optional `Samples~/LuaRuntimeProbe`).
