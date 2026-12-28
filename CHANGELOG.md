# Changelog

All notable changes to `unity-profiler-cli` will be documented in this file.

## [0.1.0] - 2026-12-28

### Added
- Headless Unity Editor runtime profiler UPM package (`com.younshin.unity-profiler-cli`, strict C# 8.0 subset).
- Zero-dependency Node 18+ ESM CLI (`upm/Tools~/cli/cli.mjs`) and Agent Skill (`skills/unity-profiler-cli/SKILL.md`).
- Dual transport: authenticated `127.0.0.1` loopback HTTP bridge (`X-UPC-Token`, buffered reader, concurrent connection cap) and automatic `-batchmode` fallback with `ProjectVersion.txt` + Unity Hub auto-discovery, `Temp/UnityLockfile` collision guard, and Windows process-tree timeout cleanup.
- PlayMode runtime telemetry surviving Domain Reloads: PlayerLoop-isolated timings via `HierarchyFrameDataView`, multi-frame hotspot aggregation, merged-sample GC managed allocation callstack resolution, interactive UI click/manual context tagging (`capture interactive`), deduplicated PlayMode Console errors/exceptions, top runtime-loaded memory assets, optional `--deep-profile`, and opt-in `--invoke` gated by `UPC_ALLOW_INVOKE=1` / `--allow-invoke`.
- Objective Unity scene & asset importer introspection (active build target platform texture overrides with bpp estimates, scan count/time caps, mounted `sceneScriptPaths`, SkinnedMesh/Sprite/Particle counts).
- Optional zero-dependency 6-framework Lua runtime probe sample (`upm/Samples~/LuaRuntimeProbe`) covering xLua, ToLua, SLua, NLua, Lua-CSharp, and MoonSharp.
- Offline local Node CLI commands (`init`, `scenes`, `snapshots`, `slice`, `diff`) with `comparabilityWarnings` and Top CPU/GC hotspot diffs.
- Atomic file persistence with snapshot retention pruning (50 retained snapshots).
