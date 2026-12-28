# AGENTS.md — unity-profiler-cli Repository Guide

`unity-profiler-cli` (`com.younshin.unity-profiler-cli`) is a zero-UI headless Unity Editor runtime profiler CLI for external AI coding agents.

## Layout

- **UPM Package**: `upm/` (`?path=/upm#v0.1.0` install target)
- **Single CLI source of truth**: `upm/Tools~/cli/cli.mjs` (exposed as `bin` in root `package.json`; offline local reads in `upm/Tools~/cli/local-store.mjs`)
- **Unity facade**: `upm/Editor/AgentApi/AgentPerfService.cs`
- **Transport**: loopback `upm/Editor/AgentApi/AgentBridgeServer.cs` (`127.0.0.1`, `X-UPC-Token`, `apiVersion: "2.0"`, manifest at `Library/UnityProfilerCli/AgentBridge/bridge.json`) and batchmode fallback `upm/Editor/AgentApi/AgentHeadlessCli.cs` (`-executeMethod YounShin.UnityProfilerCli.Editor.AgentApi.AgentHeadlessCli.Execute`)
- **Skill**: `skills/unity-profiler-cli/SKILL.md` and byte-identical package copy `upm/Skills~/unity-profiler-cli/SKILL.md`

## Hard Engineering Constraints

- **C# 8.0 subset only**: compile with 0 errors and 0 warnings on Unity `2020.3 LTS` through `Unity 6.6` (verified on `6000.0.50f1`). No C# 9+ syntax (`record`, target-typed `new()`, `init`, `is not`, file-scoped namespaces).
- **Targets**: Unity Editor PlayMode (Built-in / URP / HDRP; C# and 6 Lua frameworks via optional `upm/Samples~/LuaRuntimeProbe`). Not standalone/device builds.
- **Minimal dependencies**: UPM depends only on `com.unity.nuget.newtonsoft-json` and `com.unity.ugui`. Keep the CLI strictly zero-dependency Node.js built-ins.
- **Meta files**: every folder, `.cs`, and `.asmdef` file under `upm/` (outside `Tools~/`, `Skills~/`, `Samples~/`) needs a matching `.meta` with a unique 32-hex GUID; never create `.meta` files under `Tools~/`, `Skills~/`, or `Samples~/`.
- **State isolation & mutation boundaries**: profiling artifacts live solely under `Library/UnityProfilerCli/` (atomic writes + retention cap), never `Assets/`. Explicit non-read-only commands (`init`, `refresh`, `--scene`, opt-in `--invoke` gated by `UPC_ALLOW_INVOKE=1`) must preserve safety checks.
- **Bridge security**: bind only `127.0.0.1`, require `X-UPC-Token` on `/rpc`, cap concurrent connections (16), stop cleanly on assembly reload/quit, and never auto-start in `-batchmode`.

## Verification Commands

```bash
npm test
npm run verify
"<Unity.exe>" -batchmode -projectPath "<HostProject>" -runTests -testPlatform EditMode -testResults "results.xml" -logFile "editor_test.log"
```
