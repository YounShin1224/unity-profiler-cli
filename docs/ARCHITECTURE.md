# Architecture Overview

`unity-profiler-cli` is a zero-UI, headless Unity Editor runtime profiler for external AI coding agents. It splits responsibilities cleanly: **Node CLI handles offline local reads/slicing/diffing/setup without cold-starting Unity**, while **Unity C# (20 minimal Editor files)** handles only what requires the live or `-batchmode` Unity engine.

## Layers & Data Flow

```mermaid
flowchart TD
  A[External AI Coding Agent] --> B["upm/Tools~/cli/cli.mjs (0-dep Node ESM)"]
  B -->|Offline local: init / scenes / snapshots / slice / diff| L["upm/Tools~/cli/local-store.mjs"]
  L <--> G["Library/UnityProfilerCli/Snapshots/ & ProjectSettings/"]
  B -->|Unity GUI open: 127.0.0.1 + X-UPC-Token| C[AgentBridgeServer]
  B -->|Unity GUI closed: auto-discovered Unity.exe -batchmode| D[AgentHeadlessCli]
  C --> E[AgentPerfService]
  D --> E
  E --> F[Read-Only Unity Collectors]
  F --> F1["RuntimeProfilerCollector + RuntimeCaptureHelpers + ProfilerFrameInspector"]
  F --> F2[SpikeAttribution: GcCallstackResolver / UiEventTagger]
  F --> F3[RuntimeLoadedAssetSampler + Console Error Capture]
  F --> F4[LuaRuntimeProbeClient + Optional Samples~/LuaRuntimeProbe]
  F --> F5[SceneHierarchyScanner + AssetAuditScanner]
  E --> G
```

## Core Components

| Layer | Responsibility |
| :--- | :--- |
| CLI & Offline Local Store (`upm/Tools~/cli/`) | Zero-dependency Node 18+ ESM CLI: `init`, `scenes`, `snapshots`, `slice`, and `diff` (with `comparabilityWarnings` & Top CPU/GC hotspot diffs) execute locally from disk without cold-starting Unity; `bridge-client.mjs` auto-discovers matching `Unity.exe`, guards against `Temp/UnityLockfile` collisions, extracts structured batchmode log errors, handles Domain Reload retries, and kills full Windows process trees on timeout. |
| Transport (`Editor/AgentApi/`) | Authenticated `127.0.0.1` loopback HTTP bridge (`AgentBridgeServer`, `X-UPC-Token`, buffered reader, max 16 concurrent connections, atomic `bridge.json`) when Unity GUI is live; `-batchmode -executeMethod` (`AgentHeadlessCli`) when GUI is closed, with guaranteed non-zero exit on snapshot finalization failure. |
| Telemetry Facade (`AgentPerfService`) | RPC dispatcher for `status`, `refresh_assets`, `capture_*`, and `job_status`; persists cross-Domain-Reload PlayMode jobs (atomic writes) and compiler errors; enforces `UPC_ALLOW_INVOKE=1` opt-in gate for `--invoke`. |
| Runtime & Spike Collectors (`Editor/Collectors/`) | PlayerLoop-isolated timings via `HierarchyFrameDataView`, multi-frame hotspot aggregation (P50/P75/P90/P95/Max), `SamplingConditionGuard` (VSync/FPS/GC-callstacks/DeepProfile isolation), merged-sample GC managed callstacks, deduplicated PlayMode Console errors, Top 15 runtime-loaded memory assets, interactive UI click tagging (`UiEventTagger`), and 6-framework Lua VM runtime probe. |
| Engine Introspection (`SceneHierarchyScanner`, `AssetAuditScanner`) | Unity serialized scene inspection (Canvas/Raycast/Batching, SkinnedMesh/Sprite/Particle counts, mounted `sceneScriptPaths`) and active-platform `TextureImporter`/`ModelImporter`/`AudioImporter` auditing with scan count/time guards. |

## Versioning Semantics

- **Package version (`0.1.0`)**: SemVer release version in root `package.json` and `upm/package.json` (Git tag `v0.1.0`).
- **API version (`apiVersion: "2.0"`)**: Unified across `/health`, `/rpc`, `AgentHeadlessCli`, and Node CLI envelopes ([rpc-response.schema.json](schemas/rpc-response.schema.json)).
- **Snapshot schema version (`schemaVersion: "3.1"`)**: Persisted `PerfSnapshotPayload` JSON format under `Library/UnityProfilerCli/Snapshots/` ([snapshot.schema.json](schemas/snapshot.schema.json)).

## Engineering & Security Constraints

- **Strict C# 8.0 subset**: compiles with 0 errors and 0 warnings (verified on Unity `6000.0.50f1`; designed for Unity `2020.3 LTS - Unity 6.6`, Built-in / URP / HDRP).
- **Minimal dependencies**: UPM depends only on `com.unity.nuget.newtonsoft-json` and `com.unity.ugui`; CLI depends only on Node.js built-ins.
- **State isolation & explicit mutation list**: profiling core writes solely to `Library/UnityProfilerCli/` (atomic writes + 50-snapshot retention cap). Non-read-only commands (`init`, `refresh`, `--scene`, opt-in `--invoke`) are documented in [SECURITY.md](../SECURITY.md).
- **Scope**: Editor PlayMode only (no standalone/mobile build profiler attachment; no GPU overdraw or per-pass GPU timings).
