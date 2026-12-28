# Unity Profiler CLI (`com.younshin.unity-profiler-cli`)

Zero-UI headless Unity Editor runtime profiler CLI for external AI coding agents.

## Capabilities

- PlayerLoop-isolated runtime timings via `HierarchyFrameDataView` (avg / median / P95 / max), multi-frame hotspot aggregation, optional `--deep-profile`, and opt-in `--invoke` (`UPC_ALLOW_INVOKE=1` / `--allow-invoke`)
- Merged-sample GC managed allocation callstacks, deduplicated PlayMode Console errors/exceptions, and Top 15 runtime-loaded memory assets
- Spike attribution including interactive UI click & manual context tagging (`capture interactive`)
- Unity serialized scene & asset importer introspection (active platform texture overrides with bpp estimates, Canvas/Raycast/Batching, SkinnedMesh/Sprite/Particle counts, mounted `sceneScriptPaths`)
- 6-framework Lua runtime telemetry via optional `Samples~/LuaRuntimeProbe` (xLua, ToLua, SLua, NLua, Lua-CSharp, MoonSharp)
- Offline local Node CLI for `init`, `scenes`, `snapshots`, `slice`, and `diff` (with `comparabilityWarnings` & hotspot diffs) plus automatic `Unity.exe` discovery

## Compatibility & Scope

Verified on Unity `6000.0.50f1` (Unity 6.0 LTS); designed in strict C# 8.0 subset for Unity `2020.3 LTS` through `Unity 6.6` (Built-in / URP / HDRP). **Editor PlayMode only** (no standalone/device profiler attachment or GPU overdraw/pass timings). UPM dependencies are strictly limited to `com.unity.nuget.newtonsoft-json` and `com.unity.ugui`.

## Quick Start

```bash
npx github:YounShin1224/unity-profiler-cli init --project /path/to/UnityProject --compact
npx github:YounShin1224/unity-profiler-cli capture runtime --project /path/to/UnityProject --compact
```

Or run the bundled CLI directly from `Library/PackageCache/com.younshin.unity-profiler-cli@*/Tools~/cli/cli.mjs`.

## Commands

Primary: `init`, `status`, `refresh`, `capture <static|runtime|interactive>`, `slice <CpuGc|RenderUi|Asset|Spikes|Lua>`, `diff`.

Secondary: `scenes`, `snapshots`, `job`.
