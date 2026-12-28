# Security Policy

## Local Loopback Bridge Boundary
- `AgentBridgeServer` binds exclusively to `127.0.0.1` (loopback only, never `0.0.0.0`).
- Every `POST /rpc` request requires a per-session random 32-hex token (`X-UPC-Token` or `Authorization: Bearer <token>`) compared in constant time.
- The discovery manifest (`Library/UnityProfilerCli/AgentBridge/bridge.json`) is written strictly under `Library/` (gitignored) and removed on assembly reload / editor quit.
- Concurrent bridge connections are capped at 16, HTTP headers are capped at 32 KB, and request bodies are capped at 4 MB.
- The bridge never starts in `-batchmode`.

## Non-Read-Only Operations & `--invoke` Guardrail
While the core profiler and telemetry collectors are read-only and write runtime artifacts solely under `Library/UnityProfilerCli/`, four explicitly invoked capabilities mutate project or editor state:
1. `init`: atomically adds the UPM dependency to `Packages/manifest.json`.
2. `refresh`: calls `AssetDatabase.Refresh()` to import and recompile edited scripts.
3. `--scene <path>`: switches the active Editor scene (strictly rejects `..`/root escape, PlayMode, active capture, and dirty unsaved scenes).
4. `--invoke <Namespace.Type.Method>`: invokes a parameterless `public static` method after PlayMode warmup. Because this executes arbitrary project C# code, it is **blocked by default** on both the CLI and Unity C# side and requires explicit opt-in via `--allow-invoke` (batchmode CLI) or setting `UPC_ALLOW_INVOKE=1` in the Unity Editor environment.

## Reporting a Vulnerability
Please open a private security advisory on GitHub (`YounShin1224/unity-profiler-cli`) rather than posting exploit details in a public issue.
